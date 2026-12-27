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

        private string MemoryPath(string character)
        {
            var name = string.Concat(character.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            return Path.Join(DllDirectory, "config", "atlasmemory_" + name + ".json");
        }

        // The atlas is shared by every character of an account within one league, so memory is kept
        // per league. The league name is the third line of the zone info panel (top right, under the
        // zone name): GameUi -> [6][2][0][3], e.g. "Conquerors of Wraeclast League". Live 2026-12-26.
        private static readonly int[] ZoneInfoPanelPath = { 6, 2, 0 };
        private const int ZoneInfoLeagueIndex = 3;

        private static string ReadLeagueName()
        {
            try
            {
                var addr = Core.States.InGameStateObject.GameUi.Address;
                if (addr == IntPtr.Zero)
                    return null;
                foreach (var idx in ZoneInfoPanelPath)
                {
                    addr = Read<UiElement>(addr).GetChildAddress(idx);
                    if (addr == IntPtr.Zero)
                        return null;
                }

                var panel = Read<UiElement>(addr);
                if (panel.Length < 6)
                    return null;
                var zone = ReadGameWString(IntPtr.Add(panel.GetChildAddress(0), TextElementTextOffset));
                var league = ReadGameWString(IntPtr.Add(panel.GetChildAddress(ZoneInfoLeagueIndex), TextElementTextOffset));
                if (string.IsNullOrWhiteSpace(zone) || string.IsNullOrWhiteSpace(league) || league.Length > 80)
                    return null;
                return league.Trim();
            }
            catch (Exception)
            {
                return null;
            }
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
            this.MemorySave();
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
                    // First run with per-league memory: start from this character's old file, if any.
                    var ch = ReadCharacterName();
                    path = ch == null ? null : MemoryPath(ch);
                    if (path == null || !File.Exists(path))
                        return;
                    memDirty = true;   // write it out under the league name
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

        private void MemorySave(bool force = false)
        {
            if (!memDirty || memCharacter.Length == 0)
                return;
            long now = Stopwatch.GetTimestamp();
            if (!force && now < memNextSave)
                return;
            memNextSave = now + MemorySaveTicks;
            try
            {
                var file = new AtlasMemoryFile
                {
                    Version = AtlasMemoryVersion,
                    Language = memLanguage,
                    Nodes = memNodes.ToDictionary(kv => kv.Key.X + "," + kv.Key.Y, kv => kv.Value),
                };
                var path = MemoryPath(memCharacter);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(file, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                File.Move(tmp, path, overwrite: true);
                memDirty = false;
                memError = null;
            }
            catch (Exception ex)
            {
                memError = "save: " + ex.Message;
            }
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
                memDirty = true;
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
                    memDirty = true;
                }

                if (m.Name != nd.MapName || m.Biome != nd.BiomeId || m.State != (int)nd.State)
                {
                    m.Name = nd.MapName;
                    m.Biome = nd.BiomeId;
                    m.State = (int)nd.State;
                    memDirty = true;
                }

                var names = nd.ContentNames ?? Array.Empty<string>();
                if (names.Length > 0)
                {
                    if (!names.SequenceEqual(m.Contents))
                    {
                        m.Contents = names.ToArray();
                        memDirty = true;
                    }
                }
                else if (Settings.RememberAtlas && m.Contents.Length > 0 && nd.State != AtlasNodeState.CompletedBase)
                {
                    nd.ContentNames = m.Contents;
                    nd.ContentRemembered = true;
                    nodeCache[i] = nd;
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
                        memDirty = true;
                    }
                }
                else if (Settings.RememberAtlas && m.Mods is { Length: >= 2 } && nd.State != AtlasNodeState.CompletedBase)
                {
                    nd.ModStats = RememberedMods(m);
                    nodeCache[i] = nd;
                }
            }

            this.MemorySave();
        }

        // The live connection graph plus the remembered links of nodes the game has unloaded.
        private Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> MergedGraph(Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> live)
        {
            var graph = new Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>>(GridEq);
            if (live != null)
                foreach (var kv in live)
                    graph[kv.Key] = kv.Value;
            if (!Settings.RememberAtlas)
                return graph;
            foreach (var kv in memNodes)
            {
                if (kv.Value.Links is not { Length: >= 2 } links || memLoaded.Contains(kv.Key))
                    continue;
                var list = new List<StdTuple2D<int>>(links.Length / 2);
                for (int i = 0; i + 1 < links.Length; i += 2)
                    list.Add(new StdTuple2D<int>(links[i], links[i + 1]));
                graph[new StdTuple2D<int>(kv.Key.X, kv.Key.Y)] = list;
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
            memDirty = true;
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
                    t.Loaded ? string.Empty : " (" + this.L("atlas.nav_remembered", "remembered") + ")"));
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
            int absent = memNodes.Keys.Count(k => !memLoaded.Contains(k));
            ImGui.TextDisabled(this.LF("atlas.remember_count", "{0} maps remembered, {1} of them not loaded by the game now",
                memNodes.Count, absent));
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
