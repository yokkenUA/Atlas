namespace Atlas
{
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameOffsets.Natives;
    using ImGuiNET;
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Numerics;

    // Remembered atlas (per character, config/atlasmemory_<character>.json).
    // The client keeps only part of the atlas: it loads nodes piece by piece as you pan, and it
    // drops the content of loaded nodes that are far from the view (re-findings §2.10.8b/c). Every
    // node seen is remembered with its last observed content, so
    //  - a loaded node whose content was culled shows the remembered content (labels, icons, search);
    //  - nodes the client no longer has at all still count in Maps content and can be navigated to.
    // Content names are stored in the map-name language they were read in; on a language switch
    // the remembered content is dropped (positions stay) and re-learned.
    public sealed partial class Atlas
    {
        private sealed class RememberedNode
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public byte Biome { get; set; }
            public int State { get; set; }
            public string[] Contents { get; set; }
            public int[] Links { get; set; }       // connected grids, flattened x,y pairs
            public int[] Mods { get; set; }        // rolled map modifiers, flattened stat,value pairs
            public string HoOwner { get; set; }    // player hideout: owner + reward (the game unloads far nodes)
            public string HoReward { get; set; }
            public int? HoKey { get; set; }
            public string HoSeen { get; set; }     // "owner|reward" once listed in the opened Hideouts panel
            public int? RecruitRow { get; set; }   // recruitment outpost: recruit row byte + units left
            public int? RecruitUnits { get; set; }

            public RememberedNode Clone() => (RememberedNode)this.MemberwiseClone();
        }

        private sealed class AtlasMemoryFile
        {
            public int Version { get; set; }
            public string Language { get; set; }
            public Dictionary<string, RememberedNode> Nodes { get; set; }
        }

        private const int AtlasMemoryVersion = 1;
        private static readonly long MemorySaveTicks = Stopwatch.Frequency * 15;

        private readonly Dictionary<(int X, int Y), RememberedNode> memNodes = new();
        private readonly HashSet<(int X, int Y)> memLoaded = new();   // grids present in nodeCache
        private string memCharacter = string.Empty;
        private string memLanguage;
        private bool memDirty;
        private long memNextSave;
        private string memError;
        private int memAbsent;                       // remembered maps the game has not loaded now
        private System.Threading.Tasks.Task memSaveTask;

        // Stamp for the views derived from the whole node pool (Maps content counts, Content list,
        // castles): follows nodeCacheStamp, but at most every ViewStampMs, so panning over a big atlas
        // (the loaded set changes every refresh) doesn't rebuild them three times a second.
        private const long ViewStampMs = 750;
        private int viewStamp;
        private int viewStampSrc = int.MinValue;
        private long viewStampAt;

        // Version of the remembered FACTS (a node first seen, its state / content / links / recruit /
        // hideout reward). The game loading or unloading nodes while you pan changes none of them, so
        // the views built on it (Maps content counts, the Content list and its routes, hideout
        // distances, castles) are not rebuilt by panning at all: only when the atlas really changed.
        private int memVersion;

        private void MemChanged()
        {
            memDirty = true;
            memVersion++;
        }

        // What the whole-pool views follow: the memory version, or the live cache stamp when the
        // atlas is not remembered (then the loaded set is all there is). Throttled to ViewStampMs:
        // exploring new ground adds nodes on every refresh.
        private int ViewSource => Settings.RememberAtlas && memCharacter.Length > 0 ? memVersion : -1 - nodeCacheStamp;

        private int ViewStamp
        {
            get
            {
                long now = Environment.TickCount64;
                int src = this.ViewSource;
                if (viewStampSrc != src && now - viewStampAt >= ViewStampMs)
                {
                    viewStampSrc = src;
                    viewStampAt = now;
                    viewStamp++;
                }

                return viewStamp;
            }
        }

        // Is this grid loaded by the game now (checked when drawn, so panning needs no rebuild).
        private bool GridLoaded(StdTuple2D<int> g) => !Settings.RememberAtlas || memLoaded.Contains((g.X, g.Y));

        // Routes over the whole known atlas: one multi-source BFS from every accessible map (loaded or
        // remembered) over the live + remembered links, rebuilt once per ViewStamp. A completed map
        // moves the frontier and so can change many routes at once; a full BFS over the pool is one
        // cheap pass per real change, cheaper and safer than patching the tree.
        private int poolRouteStamp = -1;
        private Dictionary<StdTuple2D<int>, StdTuple2D<int>> poolCameFrom = new(GridEq);
        private HashSet<StdTuple2D<int>> poolSources = new(GridEq);

        private (Dictionary<StdTuple2D<int>, StdTuple2D<int>> CameFrom, HashSet<StdTuple2D<int>> Sources) PoolRouteTree()
        {
            int vs = this.ViewStamp;
            if (vs == poolRouteStamp)
                return (poolCameFrom, poolSources);
            poolRouteStamp = vs;
            var live = diagAtlasPanelAddr != IntPtr.Zero ? GetConnectionGraph(diagAtlasPanelAddr) : null;
            var graph = this.MergedGraph(live);
            var sources = new HashSet<StdTuple2D<int>>(GridEq);
            var blocked = new HashSet<StdTuple2D<int>>(GridEq);
            var noTransit = new HashSet<StdTuple2D<int>>(GridEq);
            foreach (var (nd, loaded) in PoolNodes())
            {
                if (loaded ? nd.RouteNoTransit : IsRouteNoTransit(false, nd.State, nd.InternalId))
                    noTransit.Add(nd.GridPosition);
                if (nd.State == AtlasNodeState.AccessibleNow)
                    sources.Add(nd.GridPosition);
                else if (nd.State == AtlasNodeState.Failed)
                    blocked.Add(nd.GridPosition);
            }

            poolCameFrom = MultiSourceBfs(graph, sources, blocked, noTransit);
            poolSources = sources;
            return (poolCameFrom, poolSources);
        }

        private string MemoryPath(string character)
        {
            var name = string.Concat(character.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            return Path.Join(DllDirectory, "config", "atlasmemory_" + name + ".json");
        }

        // The atlas is shared by every character of an account within one league, so memory is kept
        // per league. The league name is the third line of the zone info panel (top right, under the
        // zone name): GameUi -> [i][2][0][3], e.g. "Conquerors of Wraeclast League". The GameUi index
        // moves between builds ([6] on 2026-12-26, [5] on 2026-12-29), so the panel is found by shape
        // (zone [0], league [3], realm [5] texts) and the index cached.
        private const int ZoneInfoLeagueIndex = 3;
        private static int zoneInfoIndex = -1;

        // League of the logged-in character as the game stores it: a std::wstring in the ServerData
        // object ("Conquerors of Wraeclast"; live 1.0.1, 2026-12-29: the only wstring of that length in
        // ServerData). Memory files keep the zone panel's name ("<league> League", MapOverlayLeague
        // "{0} League"), so " League" is appended. The zone panel stays as a fallback.
        private const int ServerDataLeagueOffset = 0x22E0;

        private static string ReadLeagueName() => ReadServerLeagueName() ?? ReadUiLeagueName();

        private static string ReadServerLeagueName()
        {
            try
            {
                var sd = Core.States.InGameStateObject?.CurrentAreaInstance?.ServerDataObject?.Address ?? IntPtr.Zero;
                if (sd == IntPtr.Zero)
                    return null;
                var name = ReadGameWString(IntPtr.Add(sd, ServerDataLeagueOffset));
                if (string.IsNullOrWhiteSpace(name) || name.Length < 2 || name.Length > 64
                    || name.Any(char.IsControl) || !name.Any(char.IsLetter))
                    return null;
                name = name.Trim();
                return name.EndsWith(" League", StringComparison.Ordinal) ? name : name + " League";
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ReadUiLeagueName()
        {
            try
            {
                var gameUi = Core.States.InGameStateObject.GameUi.Address;
                if (gameUi == IntPtr.Zero)
                    return null;
                var root = Read<UiElement>(gameUi);
                if (root.Length < 1 || root.Length > 1000)
                    return null;
                if (zoneInfoIndex >= 0 && zoneInfoIndex < root.Length
                    && ZoneInfoLeague(root.GetChildAddress(zoneInfoIndex)) is { } cached)
                    return cached;
                for (int i = 0; i < root.Length && i < 64; i++)
                    if (ZoneInfoLeague(root.GetChildAddress(i)) is { } league)
                    {
                        zoneInfoIndex = i;
                        return league;
                    }
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // League line of a GameUi child shaped like the zone info panel ([2][0] = zone, ..., league,
        // ..., realm), or null.
        private static string ZoneInfoLeague(IntPtr child)
        {
            if (child == IntPtr.Zero)
                return null;
            var c = Read<UiElement>(child);
            if (c.Length < 3 || c.Length > 16)
                return null;
            var a = Read<UiElement>(c.GetChildAddress(2));
            if (a.Length < 1 || a.Length > 16)
                return null;
            var addr = a.GetChildAddress(0);
            if (addr == IntPtr.Zero)
                return null;
            var panel = Read<UiElement>(addr);
            if (panel.Length < 6 || panel.Length > 16)
                return null;
            string Text(int k) => ReadGameWString(IntPtr.Add(panel.GetChildAddress(k), TextElementTextOffset));
            var zone = Text(0);
            var league = Text(ZoneInfoLeagueIndex);
            var realm = Text(5);
            if (string.IsNullOrWhiteSpace(zone) || string.IsNullOrWhiteSpace(league) || string.IsNullOrWhiteSpace(realm)
                || league.Length > 80 || zone.Length > 80 || realm.Length > 80)
                return null;
            return league.Trim();
        }

        private static string ReadCharacterName()
        {
            try
            {
                var player = Core.States.InGameStateObject.CurrentAreaInstance.Player;
                if (player.TryGetComponent<Player>(out var p) && !string.IsNullOrEmpty(p.Name))
                    return p.Name;
            }
            catch (Exception)
            {
            }

            return null;
        }

        private void MemoryEnsureCharacter()
        {
            // Until the league line is readable, keep whatever memory is loaded.
            var name = ReadLeagueName();
            if (string.IsNullOrEmpty(name) || name == memCharacter)
                return;
            this.MemorySave(force: true);
            memNodes.Clear();
            memLoaded.Clear();
            memCharacter = name;
            memLanguage = EffectiveLanguage;
            memDirty = false;
            memError = null;
            try
            {
                var path = MemoryPath(name);
                if (!File.Exists(path))
                {
                    // Not saved under this name yet: the zone panel's (localized) league name, then
                    // this character's old per-character file.
                    var ui = ReadUiLeagueName();
                    var ch = ReadCharacterName();
                    path = ui != null && ui != name && File.Exists(MemoryPath(ui)) ? MemoryPath(ui)
                        : ch != null && File.Exists(MemoryPath(ch)) ? MemoryPath(ch) : null;
                    if (path == null)
                        return;
                    memDirty = true;   // write it out under the league name (no fact changed)
                }

                var file = JsonConvert.DeserializeObject<AtlasMemoryFile>(File.ReadAllText(path));
                if (file?.Nodes == null || file.Version != AtlasMemoryVersion)
                    return;
                bool sameLang = string.Equals(file.Language, memLanguage, StringComparison.OrdinalIgnoreCase);
                foreach (var kv in file.Nodes)
                {
                    var parts = kv.Key.Split(',');
                    if (parts.Length != 2 || !int.TryParse(parts[0], out var x) || !int.TryParse(parts[1], out var y) || kv.Value == null)
                        continue;
                    if (!sameLang || kv.Value.Contents == null)
                        kv.Value.Contents = Array.Empty<string>();
                    memNodes[(x, y)] = kv.Value;
                }
            }
            catch (Exception ex)
            {
                memError = "load: " + ex.Message;
            }
        }

        // The JSON of a big atlas (15k+ maps) takes long enough to stall a frame, so it is written on
        // a worker thread from a snapshot (shallow copies: the arrays in a node are replaced, never
        // changed in place). One save at a time; `wait` (plugin disable) finishes it synchronously.
        private void MemorySave(bool force = false, bool wait = false)
        {
            if (!memDirty || memCharacter.Length == 0)
            {
                if (wait)
                    memSaveTask?.Wait();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (!force && now < memNextSave)
                return;
            if (memSaveTask is { IsCompleted: false })
            {
                if (!wait)
                    return;   // the next call saves the newer state
                memSaveTask.Wait();
            }

            memNextSave = now + MemorySaveTicks;
            var file = new AtlasMemoryFile
            {
                Version = AtlasMemoryVersion,
                Language = memLanguage,
                Nodes = new Dictionary<string, RememberedNode>(memNodes.Count),
            };
            foreach (var kv in memNodes)
                file.Nodes[kv.Key.X.ToString(System.Globalization.CultureInfo.InvariantCulture) + ","
                    + kv.Key.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)] = kv.Value.Clone();
            var path = MemoryPath(memCharacter);
            memDirty = false;
            memSaveTask = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var tmp = path + ".tmp";
                    using (var sw = new StreamWriter(tmp, false, new System.Text.UTF8Encoding(false)))
                        JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }).Serialize(sw, file);
                    File.Move(tmp, path, overwrite: true);
                    memError = null;
                }
                catch (Exception ex)
                {
                    memError = "save: " + ex.Message;
                    memDirty = true;
                }
            });
            if (wait)
                memSaveTask.Wait();
        }

        // After every node-cache rebuild: learn what is visible, fill culled content from memory.
        private void MemoryAfterRefresh()
        {
            this.MemoryEnsureCharacter();
            if (memCharacter.Length == 0)
                return;
            var lang = EffectiveLanguage;
            if (!string.Equals(lang, memLanguage, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var m in memNodes.Values)
                    m.Contents = Array.Empty<string>();
                memLanguage = lang;
                this.MemChanged();
            }

            memLoaded.Clear();
            for (int i = 0; i < nodeCache.Count; i++)
            {
                var nd = nodeCache[i];
                if (string.IsNullOrEmpty(nd.InternalId))
                    continue;
                var key = (nd.GridPosition.X, nd.GridPosition.Y);
                memLoaded.Add(key);
                if (!memNodes.TryGetValue(key, out var m) || m.Id != nd.InternalId)
                {
                    m = new RememberedNode { Id = nd.InternalId, Contents = Array.Empty<string>() };
                    memNodes[key] = m;
                    this.MemChanged();
                }

                if (m.Name != nd.MapName || m.Biome != nd.BiomeId || m.State != (int)nd.State)
                {
                    m.Name = nd.MapName;
                    m.Biome = nd.BiomeId;
                    m.State = (int)nd.State;
                    this.MemChanged();
                }

                // The client culls a far node's content PIECE BY PIECE: the token vector (Breach,
                // Ritual, mercenaries...) and the UI badges go, the raw badge vector and the map-type
                // content stay. So a non-empty live list can still be partial: it is merged into the
                // remembered one, never written over it. Content only leaves a map when it is completed.
                var names = nd.ContentNames ?? Array.Empty<string>();
                if (nd.State == AtlasNodeState.CompletedBase)
                {
                    if (!names.AsSpan().SequenceEqual(m.Contents))
                    {
                        m.Contents = names.Length == 0 ? Array.Empty<string>() : names.ToArray();
                        this.MemChanged();
                    }
                }
                else if (names.Length > 0 || m.Contents.Length > 0)
                {
                    var merged = MergeContents(m.Contents, names);
                    // Corruption is a bit of the node's status byte, which the client never culls:
                    // on a loaded node the live value is the truth (a corruption can also be cleansed).
                    if (Array.Exists(merged, c => IsCorruptionContent(c) && Array.IndexOf(names, c) < 0))
                        merged = Array.FindAll(merged, c => !IsCorruptionContent(c) || Array.IndexOf(names, c) >= 0);
                    if (!ReferenceEquals(merged, m.Contents))
                    {
                        m.Contents = merged;
                        this.MemChanged();
                    }

                    if (Settings.RememberAtlas && merged.Length > names.Length)
                    {
                        nd.ContentNames = merged;
                        nd.ContentRemembered = true;
                        nodeCache[i] = nd;
                    }
                }

                // Rolled map modifiers: culled with the content on far nodes (same vector).
                if (nd.ModStats is { Length: > 0 } mods)
                {
                    var flat = new int[mods.Length * 2];
                    for (int k = 0; k < mods.Length; k++)
                    {
                        flat[k * 2] = (int)mods[k].Stat;
                        flat[(k * 2) + 1] = mods[k].Value;
                    }

                    if (m.Mods == null || !m.Mods.AsSpan().SequenceEqual(flat))
                    {
                        m.Mods = flat;
                        this.MemChanged();
                    }
                }
                else if (Settings.RememberAtlas && m.Mods is { Length: >= 2 } && nd.State != AtlasNodeState.CompletedBase)
                {
                    nd.ModStats = RememberedMods(m);
                    nodeCache[i] = nd;
                }
            }

            memAbsent = Math.Max(0, memNodes.Count - memLoaded.Count);
            this.MemorySave();
        }

        // Remembered content plus whatever the live read has that memory lacks. Returns the
        // remembered array itself when nothing is new (no allocation on the common path).
        private static string[] MergeContents(string[] remembered, string[] live)
        {
            int extra = 0;
            foreach (var n in live)
                if (Array.IndexOf(remembered, n) < 0)
                    extra++;
            if (extra == 0)
                return remembered;
            var r = new string[remembered.Length + extra];
            remembered.CopyTo(r, 0);
            int k = remembered.Length;
            foreach (var n in live)
                if (Array.IndexOf(remembered, n) < 0)
                    r[k++] = n;
            return r;
        }

        // The live connection graph plus every remembered link, both directions. The live edge list
        // only holds edges between loaded nodes, so a loaded node's live neighbours never include the
        // unloaded side of the atlas: the remembered links (of loaded nodes too) are what connects the
        // loaded area to the remembered one, and a link stored on one end must work from the other.
        private Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> MergedGraph(Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> live)
        {
            var graph = new Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>>(GridEq);
            if (live != null)
                foreach (var kv in live)
                    graph[kv.Key] = new List<StdTuple2D<int>>(kv.Value);
            if (!Settings.RememberAtlas)
                return graph;
            foreach (var kv in memNodes)
            {
                if (kv.Value.Links is not { Length: >= 2 } links)
                    continue;
                var a = new StdTuple2D<int>(kv.Key.X, kv.Key.Y);
                for (int i = 0; i + 1 < links.Length; i += 2)
                {
                    var b = new StdTuple2D<int>(links[i], links[i + 1]);
                    if (a.X == b.X && a.Y == b.Y)
                        continue;
                    AddEdge(graph, a, b);
                    AddEdge(graph, b, a);
                }
            }

            return graph;
        }

        private static (uint Stat, int Value)[] RememberedMods(RememberedNode m)
        {
            if (m.Mods is not { Length: >= 2 } f)
                return null;
            var r = new (uint, int)[f.Length / 2];
            for (int k = 0; k < r.Length; k++)
                r[k] = ((uint)f[k * 2], f[(k * 2) + 1]);
            return r;
        }

        // Every node to consider for targets: the loaded ones as read, then remembered nodes the
        // client no longer has, rebuilt as NodeData stubs (no address: never drawn, only listed).
        private IEnumerable<(NodeData Nd, bool Loaded)> PoolNodes()
        {
            foreach (var nd in nodeCache)
                yield return (nd, true);
            if (!Settings.RememberAtlas)
                yield break;
            foreach (var kv in memNodes)
            {
                if (memLoaded.Contains(kv.Key))
                    continue;
                var m = kv.Value;
                yield return (new NodeData
                {
                    InternalId = m.Id,
                    MapName = m.Name,
                    Drawable = !string.IsNullOrWhiteSpace(m.Name),
                    MapInfo = GetMapInfo(m.Id),
                    BiomeId = m.Biome,
                    State = (AtlasNodeState)m.State,
                    ContentNames = m.Contents,
                    ModStats = RememberedMods(m),
                    GridPosition = new StdTuple2D<int>(kv.Key.X, kv.Key.Y),
                    ContentRemembered = true,
                }, false);
            }
        }

        private void MemoryClear()
        {
            memNodes.Clear();
            this.MemChanged();
            this.MemorySave(force: true);
            InvalidateNodeCache();
        }

        // Maps content / navigation pool: the loaded nodes, then remembered nodes the client no
        // longer has.
        private IEnumerable<(StdTuple2D<int> Grid, string Name, string[] Contents, byte Biome, AtlasNodeState State, bool Drawable, bool Loaded)> FindPool()
        {
            foreach (var nd in nodeCache)
                yield return (nd.GridPosition, nd.MapName, nd.ContentNames, nd.BiomeId, nd.State, nd.Drawable, true);
            if (!Settings.RememberAtlas)
                yield break;
            foreach (var kv in memNodes)
            {
                if (memLoaded.Contains(kv.Key))
                    continue;
                var m = kv.Value;
                yield return (new StdTuple2D<int>(kv.Key.X, kv.Key.Y), m.Name, m.Contents, m.Biome, (AtlasNodeState)m.State,
                    !string.IsNullOrWhiteSpace(m.Name), false);
            }
        }

        // ── Maps content: navigation + memory rows ───────────────────────────────────────
        private readonly List<(StdTuple2D<int> Grid, string Name, bool Loaded, string[] Contents, byte Biome)> navOrder = new();
        private string navOrderKey;
        private int navPos = -1;
        private long memClearArmedUntil;

        private void BuildNavOrder()
        {
            var vc = this.ScreenToGrid(ImGui.GetIO().DisplaySize * 0.5f) ?? Vector2.Zero;
            navOrder.Clear();
            navOrder.AddRange(findTargets.OrderBy(t => Vector2.DistanceSquared(new Vector2(t.Grid.X, t.Grid.Y), vc)));
            navOrderKey = findFoundKey;
            navPos = 0;
        }

        private void NavGo()
        {
            if (navPos < 0 || navPos >= navOrder.Count)
                return;
            var t = navOrder[navPos];
            this.PanTo(t.Grid, t.Name);
        }

        private void DrawFindNav()
        {
            if (findTargets.Count == 0)
                return;
            if (panTarget.HasValue)
            {
                if (ImGui.Button(this.L("atlas.nav_stop", "Stop") + "##navstop"))
                    this.PanStop(null);
                ImGui.SameLine();
                ImGui.TextUnformatted(this.LF("atlas.nav_going", "Going to {0}...", panTargetName));
                return;
            }

            if (ImGui.Button(this.L("atlas.nav_nearest", "Go to the nearest") + "##navnear"))
            {
                this.BuildNavOrder();
                this.NavGo();
            }

            ImGui.SameLine();
            if (ImGui.Button(this.L("atlas.nav_next", "Next") + "##navnext"))
            {
                if (navOrderKey != findFoundKey || navOrder.Count == 0)
                    this.BuildNavOrder();
                else
                    navPos = (navPos + 1) % navOrder.Count;
                this.NavGo();
            }

            if (navOrderKey == findFoundKey && navPos >= 0 && navPos < navOrder.Count)
            {
                ImGui.SameLine();
                var t = navOrder[navPos];
                ImGui.TextUnformatted(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}/{1}: {2}{3}",
                    navPos + 1, navOrder.Count, t.Name,
                    this.GridLoaded(t.Grid) ? string.Empty : " (" + this.L("atlas.nav_remembered", "remembered") + ")"));
            }

            if (!string.IsNullOrEmpty(panStatus))
                ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), panStatus);
            Hint("atlas.nav_hint", "Pans the atlas to the matching maps, nearest to the middle of the screen first; Next goes on to the following one. Maps the game has unloaded are reached from memory. Don't move the mouse over the game while it pans.");
        }

        private void DrawMemoryRow()
        {
            if (ImGui.Checkbox(this.L("atlas.remember", "Remember the atlas") + "##remember", ref Settings.RememberAtlas))
                InvalidateNodeCache();
            if (!Settings.RememberAtlas)
                return;
            ImGui.SameLine();
            ImGui.TextDisabled(this.LF("atlas.remember_count", "{0} maps remembered, {1} of them not loaded by the game now",
                memNodes.Count, memAbsent));
            ImGui.SameLine();
            long now = Stopwatch.GetTimestamp();
            bool armed = now < memClearArmedUntil;
            if (ImGui.SmallButton((armed ? this.L("atlas.remember_clear_confirm", "Click again to clear") : this.L("atlas.remember_clear", "Clear")) + "##memclear"))
            {
                if (armed)
                {
                    memClearArmedUntil = 0;
                    this.MemoryClear();
                }
                else
                    memClearArmedUntil = now + (Stopwatch.Frequency * 3);
            }

            if (memError != null)
                ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), memError);
            Hint("atlas.remember_hint", "The game keeps only part of the atlas and forgets the content of far-away maps. Every map you pan over is remembered per character, so its content still shows, counts and can be navigated to.");
        }
    }
}
