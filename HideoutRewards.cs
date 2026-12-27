namespace Atlas
{
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Drawing;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;

    // Player-hideout rewards (0.5.5h). Another player's hideout shows on the atlas as a map node with
    // MapId "PlayerAtlasHideout"; the owner picked a reward from EndgamePlayerHideoutRewards.dat and a
    // mod set for the maps around it. Verified live (obsidian poe2/PlayerHideoutRewards.md):
    //   node +0x3B0  std::wstring  owner BattleTag ("Name#1234")
    //   node +0x3D0  row*          EndgamePlayerHideoutRewards row (row+0x08 i16 key, row+0x1E wchar* name)
    // The client only holds hideouts of the atlas region it has streamed in (they unload when you
    // scroll far away and come back with a different child index — everything here is keyed by grid).
    public sealed partial class Atlas
    {
        private const string PlayerHideoutMapId = "PlayerAtlasHideout";
        private const int HideoutOwnerOffset = 0x3E0;      // 1.0.1: 0x3D8 -> 0x3E0; // 1.0: 0x3B0 -> 0x3D8
        private const int HideoutRewardRowOffset = 0x400;  // 1.0.1: 0x3F8 -> 0x400; // 1.0: 0x3D0 -> 0x3F8 (row fields +0x08/+0x1E: live-check)
        private const int HideoutRewardKeyOffset = 0x08;
        private const int HideoutRewardNameOffset = 0x1E;

        private sealed class HideoutEntry
        {
            public StdTuple2D<int> Grid;
            public IntPtr Address;
            public string Owner;
            public string Reward;
            public int RewardKey;
            public int Hops = -1;          // maps away from the accessible frontier; -1 = unreachable/unknown
            public bool Alert;             // reward is on the alert list (Settings.HideoutAlerts)
        }

        // Reward keys (EndgamePlayerHideoutRewards col1, read at row+0x08) of the shipped alert
        // entries, so they match on every client language. From game_dat 1.0.x.
        private static readonly Dictionary<string, int> HideoutAlertKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            ["10x Divine Orb"] = 47,
            ["Hinekora's Lock"] = 53,
            ["Mirror of Kalandra"] = 54,
            ["Headhunter"] = 1154,
            ["Mageblood"] = 1240,
        };

        private bool IsAlertReward(string reward, int key)
        {
            if (!Settings.HideoutAlertsEnabled || Settings.HideoutAlerts == null)
                return false;
            foreach (var e in Settings.HideoutAlerts)
            {
                if (string.IsNullOrWhiteSpace(e))
                    continue;
                if (!string.IsNullOrEmpty(reward) && reward.Contains(e.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
                if (key > 0 && HideoutAlertKeys.TryGetValue(e.Trim(), out int k) && k == key)
                    return true;
            }
            return false;
        }

        private readonly List<HideoutEntry> hideoutCache = new();
        private StdTuple2D<int>? hideoutSelected;   // grid of the hideout whose route is drawn
        private string hideoutFilter = string.Empty;

        private bool HideoutFeatureOn => Settings.ShowHideoutRewardsWindow || Settings.ShowHideoutRewardLabels;

        // 1.0c hideout bug (player report, not verified by us): a hideout reward placed on one of the
        // maps added in the 1.0.3c patch (maps.json tag "1.0c_ho_bug") is never granted when that map
        // is completed. On the plain atlas such maps next to a not-completed player hideout are
        // flagged; in the reward-placement mode every eligible one is. Flagged maps get a red outline
        // and a red "BUGGED" pill, and the hideout window shows how many each hideout has around it.
        private const string HideoutBugTag = "1.0c_ho_bug";
        private static readonly Vector4 HideoutBugColor = new(1f, 0.2f, 0.15f, 1f);
        private readonly HashSet<IntPtr> hoBugNodes = new();
        private readonly Dictionary<StdTuple2D<int>, int> hoBugByHideout = new(GridEq);
        private int hoBugStamp = -1;
        private IntPtr hoBugPanel;
        private IntPtr hoBugPickBegin, hoBugPickEnd;

        // Hideout-reward placement mode (live 2026-12-23): the atlas panel byte after the ritual
        // line (+0x687) / single-pick (+0x688) flags is 1 while the player picks the map for a
        // hideout reward, 0 on the plain atlas. In that mode the panel's pending grid vector
        // (+0x698, the ritual line's valid-start set) holds every map the reward may go on — any
        // revealed, not completed map, not only the hideout's neighbours (729 entries live).
        private const int PanelHideoutPickModeOffset = 0x6D9; // 1.0.1: 0x689 -> 0x6D9

        // The click (AtlasPanel_onNodeClick_pickModes, packet 0x311 {grid}) leaves the spread to the
        // server: it modifies the clicked map plus more maps reached through the graph ("3 to 5
        // Maps" for every EndgamePlayerHideoutApplyMods row; 5 in the one observed case, depth 2,
        // fogged maps included) and the reward needs ALL of them completed. So the pick to make is
        // the clickable map whose surroundings hold the most well-rated maps.
        // Hops scored around a pick: 1 = the pick + its direct neighbours, i.e. a "3 maps" spread
        // (the minimum of 3..5) that stays next to the click — user call, 2026-12-23.
        private const int HideoutPickRadius = 1;
        private const int HideoutShowRadius = 3;          // hops of surroundings shown around each shown pick
        private const int HideoutGoodRating = 3;          // rating 0..3 counts as a good map (0 best, 10 worst)
        private static readonly Vector4 HideoutPickColor = new(0.3f, 1f, 0.4f, 1f);
        private bool hoPickActive;                        // placement mode with a best pick found
        private IntPtr hoPickClick;                       // the map to click
        private readonly HashSet<IntPtr> hoPickCluster = new();   // the pick + its scored surroundings
        private int hoPickGood;                           // good maps in the cluster
        private float hoPickAvg;                          // mean rating of the cluster's rated maps
        // Every clickable pick -> good maps around it (the "all variants" view); counts for the summary.
        private readonly Dictionary<IntPtr, int> hoPickScores = new();
        private int hoPickEligible, hoPickClickable;
        private string hoPickBestName;

        // One byte per frame: is the atlas in the hideout-reward placement mode?
        private static bool IsHideoutPickMode(IntPtr atlasPanelAddr) =>
            Read<byte>(IntPtr.Add(atlasPanelAddr, PanelHideoutPickModeOffset)) == 1;

        private void RebuildHideoutBugNodes(IntPtr atlasPanelAddr)
        {
            // Pick mode is checked every frame (one byte + the vector's two pointers); the rebuild
            // itself runs only when the mode, the eligible set or the node cache changes.
            IntPtr pickBegin = IntPtr.Zero, pickEnd = IntPtr.Zero;
            if (IsHideoutPickMode(atlasPanelAddr))
            {
                var vec = Read<StdVector>(IntPtr.Add(atlasPanelAddr, PanelPendingVecOffset));
                pickBegin = vec.First;
                pickEnd = vec.Last;
            }
            if (hoBugStamp == nodeCacheStamp && hoBugPanel == atlasPanelAddr
                && hoBugPickBegin == pickBegin && hoBugPickEnd == pickEnd)
                return;
            hoBugStamp = nodeCacheStamp;
            hoBugPanel = atlasPanelAddr;
            hoBugPickBegin = pickBegin;
            hoBugPickEnd = pickEnd;
            hoBugNodes.Clear();
            hoBugByHideout.Clear();
            hoPickActive = false;
            hoPickClick = IntPtr.Zero;
            hoPickCluster.Clear();
            hoPickScores.Clear();
            hoPickEligible = hoPickClickable = 0;
            hoPickBestName = null;

            // Placement mode: find the best pick; its cluster is all the atlas shows.
            var eligible = ReadPickGrids(pickBegin, pickEnd);
            if (eligible != null)
            {
                this.BuildHideoutPick(atlasPanelAddr, eligible);
                return;
            }

            Dictionary<StdTuple2D<int>, int> byGrid = null;
            Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> graph = null;
            for (int i = 0; i < nodeCache.Count; i++)
            {
                var hn = nodeCache[i];
                if (!string.Equals(hn.InternalId, PlayerHideoutMapId, StringComparison.Ordinal)
                    || hn.State == AtlasNodeState.CompletedBase)
                    continue;
                if (graph == null)
                {
                    graph = GetConnectionGraph(atlasPanelAddr);
                    byGrid = new Dictionary<StdTuple2D<int>, int>(nodeCache.Count, GridEq);
                    for (int j = 0; j < nodeCache.Count; j++)
                        byGrid[nodeCache[j].GridPosition] = j;
                }
                if (!graph.TryGetValue(hn.GridPosition, out var nbrs))
                    continue;
                int count = 0;
                foreach (var g in nbrs)
                {
                    if (!byGrid.TryGetValue(g, out int k))
                        continue;
                    var nb = nodeCache[k];
                    if (nb.State == AtlasNodeState.CompletedBase || !(nb.MapInfo?.HasTag(HideoutBugTag) ?? false))
                        continue;
                    hoBugNodes.Add(nb.Address);
                    count++;
                }
                if (count > 0)
                    hoBugByHideout[hn.GridPosition] = count;
            }
        }

        // Scores every clickable pick by the maps within HideoutPickRadius hops of it over the
        // graph restricted to eligible maps (the spread only lands on maps the reward may modify,
        // fogged ones included): most good maps (rating <= HideoutGoodRating) first, then the lower
        // mean rating. Clickable = eligible and accessible now: the eligible set also holds fogged
        // maps, which the game lists but the player cannot click. 1.0c-bugged maps are never the pick and
        // never count as good.
        private void BuildHideoutPick(IntPtr atlasPanelAddr, HashSet<StdTuple2D<int>> eligible)
        {
            var byGrid = new Dictionary<StdTuple2D<int>, int>(nodeCache.Count, GridEq);
            for (int i = 0; i < nodeCache.Count; i++)
                byGrid[nodeCache[i].GridPosition] = i;

            // Undirected adjacency: the connection lists aren't guaranteed to be symmetric.
            var graph = GetConnectionGraph(atlasPanelAddr);
            var adj = new Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>>(GridEq);
            void Link(StdTuple2D<int> a, StdTuple2D<int> b)
            {
                if (!adj.TryGetValue(a, out var l))
                    adj[a] = l = new List<StdTuple2D<int>>(6);
                if (!l.Contains(b, GridEq))
                    l.Add(b);
            }
            foreach (var kv in graph)
            {
                if (!eligible.Contains(kv.Key))
                    continue;
                foreach (var b in kv.Value)
                {
                    if (!eligible.Contains(b))
                        continue;
                    Link(kv.Key, b);
                    Link(b, kv.Key);
                }
            }

            bool IsBugged(in NodeData nd) => nd.MapInfo?.HasTag(HideoutBugTag) ?? false;
            hoPickEligible = eligible.Count;

            int bestGood = -1;
            float bestAvg = float.MaxValue;
            StdTuple2D<int> bestGrid = default;
            List<StdTuple2D<int>> bestSet = null;
            var seen = new HashSet<StdTuple2D<int>>(GridEq);
            var layer = new List<StdTuple2D<int>>();
            var next = new List<StdTuple2D<int>>();
            foreach (var g in eligible)
            {
                if (!byGrid.TryGetValue(g, out int ci))
                    continue;
                var cn = nodeCache[ci];
                if (cn.State == AtlasNodeState.CompletedBase || IsBugged(in cn))
                    continue;
                // Only maps the player can run now: the widget IsVisible bit is NOT a fog test here
                // (live 2026-12-23: a fogged Rustbowl kept it set and became the "best" pick).
                if (cn.State != AtlasNodeState.AccessibleNow)
                    continue;
                hoPickClickable++;

                seen.Clear();
                layer.Clear();
                seen.Add(g);
                layer.Add(g);
                for (int d = 0; d < HideoutPickRadius && layer.Count > 0; d++)
                {
                    next.Clear();
                    foreach (var x in layer)
                        if (adj.TryGetValue(x, out var nb))
                            foreach (var y in nb)
                                if (seen.Add(y))
                                    next.Add(y);
                    (layer, next) = (next, layer);
                }

                int good = 0, rated = 0, sum = 0;
                foreach (var x in seen)
                {
                    if (!byGrid.TryGetValue(x, out int k))
                        continue;
                    var n = nodeCache[k];
                    if (n.Rating < 0)
                        continue;
                    rated++;
                    sum += n.Rating;
                    if (n.Rating <= HideoutGoodRating && !IsBugged(in n))
                        good++;
                }
                float avg = rated > 0 ? (float)sum / rated : float.MaxValue;
                hoPickScores[cn.Address] = good;
                if (good > bestGood || (good == bestGood && avg < bestAvg))
                {
                    bestGood = good;
                    bestAvg = avg;
                    bestGrid = g;
                    bestSet = new List<StdTuple2D<int>>(seen);
                }
            }

            if (bestSet == null)
                return;
            hoPickActive = true;
            hoPickGood = bestGood;
            hoPickAvg = bestAvg;
            hoPickClick = nodeCache[byGrid[bestGrid]].Address;
            hoPickBestName = nodeCache[byGrid[bestGrid]].MapName;
            // Only the top two scores stay on the atlas (best = green, one below = yellow-green);
            // every other map label is hidden in this mode.
            // ...plus every map within HideoutShowRadius hops of each of them (over the same
            // eligible-map graph the spread walks), so the surroundings can be judged by eye.
            var gridOf = new Dictionary<IntPtr, StdTuple2D<int>>();
            for (int i = 0; i < nodeCache.Count; i++)
                gridOf[nodeCache[i].Address] = nodeCache[i].GridPosition;
            foreach (var kv in hoPickScores)
            {
                if (kv.Value <= 0 || kv.Value < bestGood - 1 || !gridOf.TryGetValue(kv.Key, out var start))
                    continue;
                hoPickCluster.Add(kv.Key);
                seen.Clear();
                layer.Clear();
                seen.Add(start);
                layer.Add(start);
                for (int d = 0; d < HideoutShowRadius && layer.Count > 0; d++)
                {
                    next.Clear();
                    foreach (var x in layer)
                        if (adj.TryGetValue(x, out var nb))
                            foreach (var y in nb)
                                if (seen.Add(y))
                                {
                                    next.Add(y);
                                    if (byGrid.TryGetValue(y, out int k))
                                    {
                                        var n = nodeCache[k];
                                        hoPickCluster.Add(n.Address);
                                        if (IsBugged(in n))
                                            hoBugNodes.Add(n.Address);
                                    }
                                }
                    (layer, next) = (next, layer);
                }
            }
            foreach (var x in bestSet)
            {
                if (!byGrid.TryGetValue(x, out int k))
                    continue;
                var n = nodeCache[k];
                hoPickCluster.Add(n.Address);
                if (IsBugged(in n))
                    hoBugNodes.Add(n.Address);
            }
        }

        // Green "CLICK · good N" pill + outline on the best pick.
        private void DrawHideoutPickMark(ImDrawListPtr drawList, Vector2 bgPos, Vector2 bgSize, float uiScale)
        {
            float th = MathF.Max(2f, 3f * uiScale);
            var off = new Vector2(th * 1.5f, th * 1.5f);
            drawList.AddRect(bgPos - off, bgPos + bgSize + off, ImGuiHelper.Color(HideoutPickColor),
                3f * uiScale + th * 1.5f, ImDrawFlags.RoundCornersAll, th);
            string text = this.LF("atlas.hideout_pick", "CLICK · {0} good maps around", hoPickGood);
            var ts = ImGui.CalcTextSize(text);
            var pad = new Vector2(5f * uiScale, 1f * uiScale);
            var size = ts + pad * 2f;
            var pos = new Vector2(bgPos.X + (bgSize.X - size.X) * 0.5f, bgPos.Y - size.Y - 3f * uiScale - off.Y);
            drawList.AddRectFilled(pos, pos + size, ImGuiHelper.Color(HideoutPickColor), MathF.Min(size.Y * 0.5f, 7f * uiScale));
            drawList.AddText(pos + pad, 0xFF000000u, text);
        }

        // Score pill above a non-best pick: good maps around it. Green for the best score, yellow-green
        // one below it, grey for the rest.
        private void DrawHideoutPickScore(ImDrawListPtr drawList, Vector2 bgPos, Vector2 bgSize, float uiScale, int good)
        {
            var col = good >= hoPickGood ? HideoutPickColor : new Vector4(0.8f, 0.9f, 0.3f, 1f);
            string text = this.LF("atlas.hideout_pick_alt", "pick · {0} good around", good);
            var ts = ImGui.CalcTextSize(text);
            var pad = new Vector2(5f * uiScale, 1f * uiScale);
            var size = ts + pad * 2f;
            var pos = new Vector2(bgPos.X + (bgSize.X - size.X) * 0.5f, bgPos.Y - size.Y - 3f * uiScale);
            drawList.AddRectFilled(pos, pos + size, ImGuiHelper.Color(col), MathF.Min(size.Y * 0.5f, 7f * uiScale));
            drawList.AddText(pos + pad, 0xFF000000u, text);
        }

        // One summary line at the atlas panel's top-left while placing a hideout reward, so an empty
        // result is visibly empty (and says which step found nothing).
        private void DrawHideoutPickSummary(ImDrawListPtr drawList, in RectangleF panelRect, float uiScale)
        {
            string text = hoPickActive
                ? this.LF("atlas.hideout_pick_summary", "Hideout reward: {0} eligible, {1} clickable. Best: {2} ({3} good maps around)",
                    hoPickEligible, hoPickClickable, hoPickBestName ?? "?", hoPickGood)
                : this.LF("atlas.hideout_pick_none", "Hideout reward: {0} eligible, {1} clickable, no pick found", hoPickEligible, hoPickClickable);
            var pos = new Vector2(panelRect.X + 20f * uiScale, panelRect.Y + 60f * uiScale);
            var ts = ImGui.CalcTextSize(text);
            var pad = new Vector2(6f * uiScale, 3f * uiScale);
            drawList.AddRectFilled(pos - pad, pos + ts + pad, 0xCC000000u, 4f * uiScale);
            drawList.AddText(pos, ImGuiHelper.Color(HideoutPickColor), text);
        }

        // The placement mode's eligible grids as a set; null when not in that mode or unreadable.
        private HashSet<StdTuple2D<int>> ReadPickGrids(IntPtr begin, IntPtr end)
        {
            if (begin == IntPtr.Zero || end == IntPtr.Zero)
                return null;
            long bytes = end.ToInt64() - begin.ToInt64();
            if (bytes <= 0 || bytes % 8 != 0 || bytes > 8 * 16384)
                return null;
            EnsureProcessHandle();
            var buf = new byte[bytes];
            if (!ProcessMemoryUtilities.Managed.NativeWrapper.ReadProcessMemoryArray(Handle, begin, buf))
                return null;
            var set = new HashSet<StdTuple2D<int>>((int)(bytes / 8), GridEq);
            for (int o = 0; o < bytes; o += 8)
                set.Add(new StdTuple2D<int> { X = BitConverter.ToInt32(buf, o), Y = BitConverter.ToInt32(buf, o + 4) });
            return set;
        }

        // Red "BUGGED" pill centred above a flagged map's label.
        private void DrawHideoutBugPill(ImDrawListPtr drawList, Vector2 bgPos, Vector2 bgSize, float uiScale)
        {
            string text = this.L("atlas.hideout_bugged", "BUGGED");
            var ts = ImGui.CalcTextSize(text);
            var pad = new Vector2(5f * uiScale, 1f * uiScale);
            var size = ts + pad * 2f;
            var pos = new Vector2(bgPos.X + (bgSize.X - size.X) * 0.5f, bgPos.Y - size.Y - 3f * uiScale);
            drawList.AddRectFilled(pos, pos + size, ImGuiHelper.Color(HideoutBugColor), MathF.Min(size.Y * 0.5f, 7f * uiScale));
            drawList.AddText(pos + pad, 0xFFFFFFFFu, text);
        }

        // Runs on the node-cache interval. Only the (few) hideout nodes are read; the BFS for the
        // "maps away" column is done only while the window is open.
        private string hoRefreshKey;
        private long hoRefreshAt;

        private void RefreshHideoutCache(IntPtr atlasPanelAddr)
        {
            // Re-read only when the atlas (cache stamp) or what shapes the list changed; a slow timer
            // still catches anything else. A big atlas has hundreds of hideouts, several reads each.
            string key = string.Concat(nodeCacheStamp.ToString(System.Globalization.CultureInfo.InvariantCulture), "|",
                atlasPanelAddr.ToString(), "|", Settings.ShowHideoutRewardsWindow ? "w" : "-", Settings.ShowHideoutRewardLabels ? "l" : "-",
                Settings.RememberAtlas ? "m" : "-", Settings.HideoutAlertsEnabled ? "a" : "-", string.Join("\u0001", Settings.HideoutAlerts ?? new List<string>()));
            long now = Environment.TickCount64;
            if (key == hoRefreshKey && now - hoRefreshAt < 10_000)
                return;
            hoRefreshKey = key;
            hoRefreshAt = now;
            hideoutCache.Clear();
            if (!this.HideoutFeatureOn)
                return;

            foreach (var nd in nodeCache)
            {
                if (!string.Equals(nd.InternalId, PlayerHideoutMapId, StringComparison.Ordinal))
                    continue;
                // A completed hideout's reward is already claimed: leave it out of the window and labels.
                if (nd.State == AtlasNodeState.CompletedBase)
                    continue;

                var entry = new HideoutEntry
                {
                    Grid = nd.GridPosition,
                    Address = nd.Address,
                    Owner = ReadGameWString(IntPtr.Add(nd.Address, HideoutOwnerOffset)),
                };

                var row = Read<IntPtr>(IntPtr.Add(nd.Address, HideoutRewardRowOffset));
                if (row != IntPtr.Zero)
                {
                    entry.RewardKey = Read<short>(IntPtr.Add(row, HideoutRewardKeyOffset));
                    var namePtr = Read<IntPtr>(IntPtr.Add(row, HideoutRewardNameOffset));
                    entry.Reward = namePtr == IntPtr.Zero ? string.Empty : ReadWideString(namePtr, 96);
                }

                if (string.IsNullOrWhiteSpace(entry.Reward))
                    entry.Reward = "?";
                entry.Alert = this.IsAlertReward(entry.Reward, entry.RewardKey);
                hideoutCache.Add(entry);
                if (entry.Reward != "?" && memNodes.TryGetValue((nd.GridPosition.X, nd.GridPosition.Y), out var mem)
                    && (mem.HoOwner != entry.Owner || mem.HoReward != entry.Reward || mem.HoKey != entry.RewardKey))
                {
                    (mem.HoOwner, mem.HoReward, mem.HoKey) = (entry.Owner, entry.Reward, entry.RewardKey);
                    this.MemChanged();
                }
            }

            // Hideouts the game has unloaded (a tower / far panning moves the loaded area): from memory.
            // No address: listed, counted and navigable, but never drawn.
            if (Settings.RememberAtlas)
                foreach (var kv in memNodes)
                {
                    var m = kv.Value;
                    if (m.HoReward == null || memLoaded.Contains(kv.Key) || m.State == (int)AtlasNodeState.CompletedBase
                        || !string.Equals(m.Id, PlayerHideoutMapId, StringComparison.Ordinal))
                        continue;
                    hideoutCache.Add(new HideoutEntry
                    {
                        Grid = new StdTuple2D<int>(kv.Key.X, kv.Key.Y),
                        Owner = m.HoOwner,
                        Reward = m.HoReward,
                        RewardKey = m.HoKey ?? 0,
                        Alert = this.IsAlertReward(m.HoReward, m.HoKey ?? 0),
                    });
                }

            if (hideoutCache.Count == 0 || !Settings.ShowHideoutRewardsWindow)
                return;

            // Same whole-atlas route tree as the Content tab (rebuilt only when the atlas changed).
            var (cameFrom, sources) = this.PoolRouteTree();
            foreach (var h in hideoutCache)
            {
                var path = PathFromAccessible(h.Grid, cameFrom, sources);
                h.Hops = path == null ? -1 : path.Count - 1;
            }
        }

        // Route to the selected hideout, appended to the frame's pending routes (same chevron style
        // as search/content routes). Needs the per-frame route data, so DrawUI forces wantRoute on.
        private void AddHideoutRoute(
            List<(List<StdTuple2D<int>> path, uint color, float thickness)> pendingRoutes,
            Dictionary<StdTuple2D<int>, StdTuple2D<int>> cameFrom,
            HashSet<StdTuple2D<int>> sources,
            ImDrawListPtr drawList,
            Vector2 playerLocation,
            float uiScale)
        {
            if (hideoutSelected is not { } target || cameFrom == null || sources == null)
                return;
            var path = PathFromAccessible(target, cameFrom, sources);
            if (path == null || path.Count < 2)
                return;
            var col = ImGuiHelper.Color(new Vector4(1f, 0.8f, 0.2f, 1f));
            float th = MathF.Max(1.5f, uiScale * Settings.PathLineThickness * 2f);
            pendingRoutes.Add((path, col, th));

            // The route only draws between on-screen nodes, so when the entry node (path[0]) is
            // off-screen nothing shows where to scroll. Same fix as the "Head of the King" planner:
            // a ray from the player to the entry node (its centre is valid off-screen too) plus a
            // ring on it. Near entries skip the ray -- the route itself is already in view.
            if (!TryGetNodeCenter(path[0], out var startC))
                return;
            drawList.ChannelsSetCurrent(ChannelLines);
            var disp = ImGui.GetIO().DisplaySize;
            float rayMinLen = 0.7f * MathF.Min(disp.X, disp.Y);
            bool offScreen = startC.X < 0 || startC.Y < 0 || startC.X > disp.X || startC.Y > disp.Y;
            float rayTh = MathF.Max(2f, 2.5f * uiScale);
            if (offScreen || Vector2.Distance(playerLocation, startC) >= rayMinLen)
                drawList.AddLine(playerLocation, startC, col, rayTh);
            drawList.AddCircle(startC, 16f * uiScale, col, 0, rayTh);
            drawList.AddCircle(startC, 20f * uiScale, col, 0, MathF.Max(1f, rayTh * 0.5f));
        }

        // Screen centre of the node at `grid`, read from the node cache (works for off-screen nodes,
        // unlike the frame's routeCenters, which keeps only nodes inside the panel).
        private bool TryGetNodeCenter(StdTuple2D<int> grid, out Vector2 center)
        {
            foreach (var nd in nodeCache)
            {
                if (!nd.GridPosition.Equals(grid))
                    continue;
                center = NodeCenterAt(nd.Address);
                return true;
            }
            center = default;
            return false;
        }

        // Screen centre of the node widget at `address` (valid for off-screen nodes too).
        private Vector2 NodeCenterAt(IntPtr address)
        {
            var ub = Read<UiElementBaseOffset>(address);
            var sc = ComputeScalePair(in ub);
            return GetLeafTopLeft(in ub) + new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f;
        }

        // Reward label above every on-screen hideout node.
        private void DrawHideoutLabels(ImDrawListPtr drawList, in RectangleF panelRect, float uiScale)
        {
            if (!Settings.ShowHideoutRewardLabels || hideoutCache.Count == 0)
                return;

            drawList.ChannelsSetCurrent(ChannelLabels);
            foreach (var h in hideoutCache)
            {
                if (h.Address == IntPtr.Zero)
                    continue;   // remembered, not loaded
                var ub = Read<UiElementBaseOffset>(h.Address);
                var sc = ComputeScalePair(in ub);
                var tl = GetLeafTopLeft(in ub);
                var sz = new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
                var center = tl + sz * 0.5f;
                if (!panelRect.Contains(center.X, center.Y))
                    continue;

                bool fresh = !this.IsHideoutSeen(h);
                string text = (fresh ? this.L("atlas.hideout_new", "NEW") + " ★ " : "★ ") + h.Reward;
                var ts = ImGui.CalcTextSize(text);
                var pos = new Vector2(center.X - ts.X * 0.5f, center.Y - sz.Y * 0.5f - ts.Y - 6f * uiScale);
                if (popupRects.Count > 0 && IsUnderPopup(new RectangleF(pos.X - 4, pos.Y - 2, ts.X + 8, ts.Y + 4)))
                    continue;
                bool sel = hideoutSelected is { } s && s.Equals(h.Grid);
                drawList.AddRectFilled(pos - new Vector2(4, 2), pos + ts + new Vector2(4, 2),
                    ImGuiHelper.Color(sel ? new Vector4(0.45f, 0.3f, 0f, 0.92f) : new Vector4(0.1f, 0.08f, 0.02f, 0.88f)), 3f);
                drawList.AddRect(pos - new Vector2(4, 2), pos + ts + new Vector2(4, 2),
                    ImGuiHelper.Color(fresh ? HideoutNewColor : new Vector4(1f, 0.8f, 0.2f, 1f)), 3f, ImDrawFlags.None, fresh ? 2f : 1f);
                drawList.AddText(pos, ImGuiHelper.Color(h.Alert ? HideoutAlertColor : new Vector4(1f, 0.9f, 0.6f, 1f)), text);
            }
        }

        // ── Docked to the atlas side tabs ──────────────────────────────────────────────────────
        // The atlas side panel (GameUi[23][12][1] in 1.0.1, live 2026-12-25) holds 7 children; [6] is
        // the column of square tab buttons (~100 px; two shown, one hidden). Collapsed the panel is
        // ~66 px wide; a clicked tab opens it to ~780x746 with the tab column moved to its right edge.
        // Our "Hideouts new/total" tab sits under the last shown game tab and opens a panel of the
        // same size: right of the tab column while the game panel is collapsed, over the game panel
        // while that one is open. Opening a game tab closes ours.
        private const int SidePanelChildCount = 7;
        private const int SidePanelTabsChild = 6;
        private IntPtr hoSidePanel;
        private long hoSideNextFind;
        private bool hoPanelOpen;
        private bool hoGameWasOpen;
        private Vector2 hoGameOpenSize;                    // last seen size of the game's open panel (left of its tabs)
        private readonly HashSet<string> hoSeen = new(StringComparer.Ordinal);   // hideouts shown in the open panel
        // Hideouts that were new when the panel was opened: they keep their NEW badge until it closes.
        private readonly HashSet<string> hoNewAtOpen = new(StringComparer.Ordinal);
        private bool hoListWasShown;
        private readonly HashSet<string> hoAlertDismissed = new(StringComparer.Ordinal);
        private static readonly Vector4 HideoutNewColor = new(0.35f, 1f, 0.40f, 1f);
        private static readonly Vector4 HideoutAlertColor = new(1f, 0.55f, 0.95f, 1f);

        private static string HideoutKey(HideoutEntry h) =>
            h.Owner + "|" + h.Grid.X.ToString(CultureInfo.InvariantCulture) + "," + h.Grid.Y.ToString(CultureInfo.InvariantCulture);

        private static string HideoutSeenTag(HideoutEntry h) => (h.Owner ?? string.Empty) + "|" + (h.Reward ?? string.Empty);

        // Seen = listed in the opened panel, this session or (remembered atlas) any earlier one.
        private bool IsHideoutSeen(HideoutEntry h) =>
            hoSeen.Contains(HideoutKey(h))
            || (memNodes.TryGetValue((h.Grid.X, h.Grid.Y), out var m) && m.HoSeen == HideoutSeenTag(h));

        private void MarkHideoutSeen(HideoutEntry h)
        {
            hoSeen.Add(HideoutKey(h));
            if (memNodes.TryGetValue((h.Grid.X, h.Grid.Y), out var m) && m.HoSeen != HideoutSeenTag(h))
            {
                m.HoSeen = HideoutSeenTag(h);
                memDirty = true;
            }
        }

        // Called while the list is drawn: on the first frame it is shown, remember which hideouts were
        // new; afterwards every listed hideout counts as seen.
        private void HideoutListShown(bool shown)
        {
            if (shown && !hoListWasShown)
            {
                hoNewAtOpen.Clear();
                foreach (var h in hideoutCache)
                    if (!this.IsHideoutSeen(h))
                        hoNewAtOpen.Add(HideoutKey(h));
            }
            else if (!shown && hoListWasShown)
                hoNewAtOpen.Clear();
            hoListWasShown = shown;
            if (shown)
                foreach (var h in hideoutCache)
                {
                    // A hideout that streams in while the list is open is new too.
                    if (!this.IsHideoutSeen(h))
                        hoNewAtOpen.Add(HideoutKey(h));
                    this.MarkHideoutSeen(h);
                }
        }

        private static RectangleF ElementScreenRect(IntPtr addr)
        {
            var ub = Read<UiElementBaseOffset>(addr);
            var sc = ComputeScalePair(in ub);
            var tl = GetFinalTopLeft(in ub);
            return new RectangleF(tl.X, tl.Y, ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
        }

        private static bool LooksLikeSidePanel(IntPtr p)
        {
            var el = Read<UiElement>(p);
            if (!el.IsVisible || el.Length != SidePanelChildCount)
                return false;
            var tabs = Read<UiElement>(el.GetChildAddress(SidePanelTabsChild));
            if (tabs.Length < 1 || tabs.Length > 8)
                return false;
            var first = Read<UiElementBaseOffset>(tabs.GetChildAddress(0)).UnscaledSize;
            return first.X > 10f && MathF.Abs(first.X - first.Y) < 1f;
        }

        // Uses atlasRootChildBuf as filled by ScanAtlasPopups this frame.
        private bool TryGetSidePanel(out RectangleF panel, out RectangleF tabs, out float tabW)
        {
            panel = tabs = default;
            tabW = 0f;
            if (hoSidePanel != IntPtr.Zero && !LooksLikeSidePanel(hoSidePanel))
                hoSidePanel = IntPtr.Zero;
            if (hoSidePanel == IntPtr.Zero)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (now < hoSideNextFind)
                    return false;
                hoSideNextFind = now + System.Diagnostics.Stopwatch.Frequency;
                foreach (var c in atlasRootChildBuf)
                {
                    if (c == IntPtr.Zero)
                        continue;
                    var el = Read<UiElement>(c);
                    if (!el.IsVisible || el.Length < 2 || el.Length > 8)
                        continue;
                    for (int i = 0; i < el.Length && hoSidePanel == IntPtr.Zero; i++)
                        if (LooksLikeSidePanel(el.GetChildAddress(i)))
                            hoSidePanel = el.GetChildAddress(i);
                    if (hoSidePanel != IntPtr.Zero)
                        break;
                }
                if (hoSidePanel == IntPtr.Zero)
                    return false;
            }

            panel = ElementScreenRect(hoSidePanel);
            var tabsEl = Read<UiElement>(Read<UiElement>(hoSidePanel).GetChildAddress(SidePanelTabsChild));
            float bottom = float.MinValue;
            for (int i = 0; i < tabsEl.Length; i++)
            {
                var t = tabsEl.GetChildAddress(i);
                if (!Read<UiElement>(t).IsVisible)
                    continue;
                var r = ElementScreenRect(t);
                if (tabs.Width <= 0f)
                    tabs = r;
                tabW = MathF.Max(tabW, r.Width);
                bottom = MathF.Max(bottom, r.Bottom);
            }
            if (tabW <= 4f || float.IsNaN(panel.X))
                return false;
            tabs = new RectangleF(tabs.X, tabs.Y, tabW, bottom - tabs.Y);
            return true;
        }

        private void DrawHideoutWindow()
        {
            if (!Settings.ShowHideoutRewardsWindow)
                return;
            if (!this.TryGetSidePanel(out var panel, out var tabs, out float tabW))
            {
                this.DrawHideoutFloatingWindow();
                return;
            }

            bool gameOpen = panel.Width > tabW * 3f;
            if (gameOpen)
            {
                hoGameOpenSize = new Vector2(tabs.X - panel.X, panel.Height);
                if (!hoGameWasOpen)
                {
                    hoPanelOpen = false;
                    ctPanelOpen = false;
                }
            }
            hoGameWasOpen = gameOpen;

            int total = hideoutCache.Count, fresh = 0;
            bool freshAlert = false;
            foreach (var h in hideoutCache)
                if (!this.IsHideoutSeen(h))
                {
                    fresh++;
                    freshAlert |= h.Alert;
                }
            this.DrawHideoutAlertBanner();

            // The tab button.
            var btnPos = new Vector2(tabs.X, tabs.Bottom + tabW * 0.04f);
            var btnSize = new Vector2(tabW, tabW * 0.72f);
            if (this.DrawSideTab("##AtlasHideoutTab", btnPos, btnSize, tabW, this.L("atlas.hideout_tab", "Hideouts"),
                    fresh.ToString(CultureInfo.InvariantCulture), freshAlert ? HideoutAlertColor : fresh > 0 ? HideoutNewColor : new Vector4(0.6f, 0.6f, 0.6f, 1f),
                    "/" + total.ToString(CultureInfo.InvariantCulture), hoPanelOpen,
                    this.L("atlas.hideout_tab_hint", "New / all hideouts in the loaded atlas area. Click to open the list; opening it marks them as seen.")))
            {
                hoPanelOpen = !hoPanelOpen;
                if (hoPanelOpen)
                    ctPanelOpen = false;
            }

            if (!hoPanelOpen)
            {
                this.HideoutListShown(false);
                return;
            }

            if (this.BeginSidePanel("##AtlasHideoutPanel", panel, tabs, tabW, gameOpen, this.L("atlas.hideout_title", "Hideout rewards"), ref hoPanelOpen))
            {
                this.HideoutListShown(true);
                this.DrawHideoutBody();
            }
            ImGui.End();
        }

        // Banner at the top of the screen while a not-yet-seen hideout offers an alert reward.
        // "Show" pans the atlas there and routes to it; × hides the banner for these hideouts.
        private void DrawHideoutAlertBanner()
        {
            if (!Settings.HideoutAlertsEnabled)
                return;
            List<HideoutEntry> hits = null;
            foreach (var h in hideoutCache)
                if (h.Alert && !this.IsHideoutSeen(h) && !hoAlertDismissed.Contains(HideoutKey(h)))
                    (hits ??= new List<HideoutEntry>()).Add(h);
            if (hits == null)
                return;
            hits.Sort((a, b) => HopsSortKey(a).CompareTo(HopsSortKey(b)));

            var disp = ImGui.GetIO().DisplaySize;
            ImGui.SetNextWindowPos(new Vector2(disp.X * 0.5f, disp.Y * 0.08f), ImGuiCond.Always, new Vector2(0.5f, 0f));
            ImGui.SetNextWindowBgAlpha(0.94f);
            ImGui.PushStyleColor(ImGuiCol.Border, HideoutAlertColor);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 2f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 5f);
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove
                | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav;
            bool vis = ImGui.Begin("##AtlasHideoutAlert", flags);
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor();
            if (vis)
            {
                this.SideCapture(ImGui.GetWindowPos(), ImGui.GetWindowSize());
                ImGui.TextColored(HideoutAlertColor, this.L("atlas.hideout_alert_title", "★ Valuable hideout reward found"));
                ImGui.SameLine();
                if (ImGui.SmallButton("×##hoalertclose"))
                    foreach (var h in hits)
                        hoAlertDismissed.Add(HideoutKey(h));
                int shown = 0;
                foreach (var h in hits)
                {
                    if (++shown > 4)
                    {
                        ImGui.TextDisabled(this.LF("atlas.hideout_alert_more", "... and {0} more", hits.Count - 4));
                        break;
                    }
                    ImGui.TextUnformatted(string.Format(CultureInfo.InvariantCulture, "{0}  ·  {1}  ·  {2}", h.Reward,
                        string.IsNullOrEmpty(h.Owner) ? "?" : h.Owner,
                        h.Hops < 0 ? "—" : this.LF("atlas.hideout_alert_away", "{0} maps away", h.Hops)));
                    ImGui.SameLine();
                    if (ImGui.SmallButton(this.L("atlas.hideout_alert_show", "Show") + "##hoal" + HideoutKey(h)))
                    {
                        hideoutSelected = h.Grid;
                        this.PanTo(h.Grid, (string.IsNullOrEmpty(h.Owner) ? "?" : h.Owner) + " - " + h.Reward);
                    }
                }
            }
            ImGui.End();
        }

        // Fallback when the atlas side panel isn't found: the old free-floating window.
        private void DrawHideoutFloatingWindow()
        {
            ImGui.SetNextWindowSize(new Vector2(420, 360), ImGuiCond.FirstUseEver);
            bool open = true;
            if (!ImGui.Begin(this.Loc.Title("atlas.hideout_title", "Hideout rewards", "AtlasHideoutRewards"), ref open))
            {
                ImGui.End();
                return;
            }

            if (!open)
                Settings.ShowHideoutRewardsWindow = false;
            this.HideoutListShown(true);
            this.DrawHideoutBody();
            ImGui.End();
        }

        // The list: one row per reward (count of hideouts offering it, nearest distance), expandable
        // to the individual hideouts; clicking a hideout draws a route to it.
        private void DrawHideoutBody()
        {
            ImGui.SetNextItemWidth(MathF.Max(120f, ImGui.GetContentRegionAvail().X - 90f));
            ImGui.InputTextWithHint("##hideoutFilter", this.L("atlas.hideout_filter", "filter reward / owner…"), ref hideoutFilter, 64);
            ImGui.SameLine();
            if (ImGui.Button(this.L("atlas.hideout_clear_route", "Clear route")))
                hideoutSelected = null;

            ImGui.TextDisabled(string.Format(CultureInfo.InvariantCulture,
                this.L("atlas.hideout_count2", "{0} hideouts, {1} of them remembered (not loaded by the game now)"),
                hideoutCache.Count, hideoutCache.Count(h => h.Address == IntPtr.Zero)));

            var filtered = hideoutCache.Where(h => string.IsNullOrWhiteSpace(hideoutFilter)
                || h.Reward.Contains(hideoutFilter, StringComparison.OrdinalIgnoreCase)
                || (h.Owner?.Contains(hideoutFilter, StringComparison.OrdinalIgnoreCase) ?? false));

            var groups = filtered
                .GroupBy(h => h.Reward)
                .Select(g => new { Reward = g.Key, Items = g.OrderBy(HopsSortKey).ToList() })
                .OrderBy(g => g.Items.Exists(h => hoNewAtOpen.Contains(HideoutKey(h))) ? 0 : 1)   // new ones on top
                .ThenBy(g => HopsSortKey(g.Items[0]))
                .ThenBy(g => g.Reward, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (ImGui.BeginTable("##hideouts", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY))
            {
                ImGui.TableSetupColumn(this.L("atlas.hideout_col_reward", "Reward"), ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn(this.L("atlas.hideout_col_count", "Hideouts"), ImGuiTableColumnFlags.WidthFixed, 70f);
                ImGui.TableSetupColumn(this.L("atlas.hideout_col_away", "Maps away"), ImGuiTableColumnFlags.WidthFixed, 80f);
                ImGui.TableHeadersRow();

                foreach (var g in groups)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    int gNew = g.Items.Count(h => hoNewAtOpen.Contains(HideoutKey(h)));
                    bool gAlert = g.Items.Exists(h => h.Alert);
                    if (gAlert)
                        ImGui.PushStyleColor(ImGuiCol.Text, HideoutAlertColor);
                    if (gNew > 0)
                        ImGui.SetNextItemOpen(true, ImGuiCond.Appearing);
                    bool expanded = ImGui.TreeNodeEx(g.Reward + "##" + g.Reward, ImGuiTreeNodeFlags.SpanFullWidth);
                    if (gAlert)
                        ImGui.PopStyleColor();
                    if (gNew > 0)
                    {
                        ImGui.SameLine();
                        ImGui.TextColored(HideoutNewColor, this.LF("atlas.hideout_new_count", "{0} new", gNew));
                    }
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(g.Items.Count.ToString(CultureInfo.InvariantCulture));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(HopsText(g.Items[0]));

                    if (!expanded)
                        continue;

                    foreach (var h in g.Items)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        bool sel = hideoutSelected is { } s && s.Equals(h.Grid);
                        string label = string.Format(CultureInfo.InvariantCulture, "{0}  ({1},{2})##ho{1}_{2}",
                            string.IsNullOrEmpty(h.Owner) ? "?" : h.Owner, h.Grid.X, h.Grid.Y);
                        if (ImGui.Selectable(label, sel, ImGuiSelectableFlags.SpanAllColumns))
                        {
                            // Select (route) and pan the atlas to the hideout, like a Content row.
                            hideoutSelected = h.Grid;
                            this.PanTo(h.Grid, (string.IsNullOrEmpty(h.Owner) ? "?" : h.Owner) + " - " + h.Reward);
                        }
                        if (hoNewAtOpen.Contains(HideoutKey(h)))
                        {
                            ImGui.SameLine();
                            ImGui.TextColored(HideoutNewColor, this.L("atlas.hideout_new", "NEW"));
                        }
                        if (hoBugByHideout.TryGetValue(h.Grid, out int bugN))
                        {
                            if (ImGui.IsItemHovered())
                                ImGui.SetTooltip(this.L("atlas.hideout_bug_hint",
                                    "Maps added in 1.0.3c next to this hideout (red outline on the atlas): a reward placed on them is reportedly never granted."));
                            ImGui.SameLine();
                            ImGui.TextColored(new Vector4(1f, 0.35f, 0.3f, 1f), string.Format(CultureInfo.InvariantCulture,
                                this.L("atlas.hideout_bug_count", "! {0} bugged"), bugN));
                        }
                        ImGui.TableNextColumn();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(HopsText(h));
                    }

                    ImGui.TreePop();
                }

                ImGui.EndTable();
            }
        }

        // Clicks on our side tabs / panels must not reach the atlas below. The overlay lets a click
        // through whenever ImGui doesn't claim the mouse that frame, which happened on frames where a
        // panel wasn't submitted (and between frames). So the rects drawn are remembered and the mouse
        // is claimed while it is over one of them -- also on frames that skip drawing, for 0.5 s.
        private readonly List<RectangleF> sideCaptureRects = new();
        private readonly List<RectangleF> sideCaptureNext = new();
        private long sideCaptureTicks;

        private void SideCapture(Vector2 pos, Vector2 size)
        {
            sideCaptureNext.Add(new RectangleF(pos.X, pos.Y, size.X, size.Y));
            this.ClaimMouseOverSide();
        }

        // Once per frame (DrawUI): publish this frame's rects, claim the mouse when over one.
        private void SideCaptureFrame()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (sideCaptureNext.Count > 0)
            {
                sideCaptureRects.Clear();
                sideCaptureRects.AddRange(sideCaptureNext);
                sideCaptureNext.Clear();
                sideCaptureTicks = now;
            }
            else if (now - sideCaptureTicks > System.Diagnostics.Stopwatch.Frequency / 2)
                sideCaptureRects.Clear();
            this.ClaimMouseOverSide();
        }

        private void ClaimMouseOverSide()
        {
            var m = ImGui.GetMousePos();
            foreach (var r in sideCaptureRects.Concat(sideCaptureNext))
                if (r.Contains(m.X, m.Y))
                {
                    ImGui.GetIO().WantCaptureMouse = true;
                    return;
                }
        }

        // One of our tabs under the game's atlas side tabs (same look as the Hideouts tab): title on
        // top, "a" (coloured) + "b" below. True when clicked.
        private bool DrawSideTab(string id, Vector2 btnPos, Vector2 btnSize, float tabW, string title, string a, Vector4 aColor, string b, bool open, string tooltip)
        {
            bool clicked = false;
            ImGui.SetNextWindowPos(btnPos, ImGuiCond.Always);
            ImGui.SetNextWindowSize(btnSize, ImGuiCond.Always);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
            const ImGuiWindowFlags tabFlags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav;
            bool tabVisible = ImGui.Begin(id, tabFlags);
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(3);
            this.SideCapture(btnPos, btnSize);
            if (tabVisible)
            {
                clicked = ImGui.InvisibleButton(id + "btn", btnSize);
                bool hov = ImGui.IsItemHovered();
                if (hov && !string.IsNullOrEmpty(tooltip))
                    ImGui.SetTooltip(tooltip);
                var dl = ImGui.GetWindowDrawList();
                var p1 = btnPos + btnSize;
                float rnd = tabW * 0.06f;
                var bg = open ? new Vector4(0.24f, 0.18f, 0.08f, 0.96f)
                    : hov ? new Vector4(0.16f, 0.13f, 0.08f, 0.96f) : new Vector4(0.09f, 0.08f, 0.06f, 0.94f);
                dl.AddRectFilled(btnPos, p1, ImGui.GetColorU32(bg), rnd);
                dl.AddRect(btnPos, p1, ImGui.GetColorU32(new Vector4(0.62f, 0.50f, 0.28f, 1f)), rnd, ImDrawFlags.None, MathF.Max(1f, tabW * 0.02f));

                var font = ImGui.GetFont();
                float fsTitle = ImGui.GetFontSize();
                var ts = ImGui.CalcTextSize(title);
                if (ts.X > btnSize.X * 0.9f)
                {
                    fsTitle *= btnSize.X * 0.9f / ts.X;
                    ts *= btnSize.X * 0.9f / ts.X;
                }
                dl.AddText(font, fsTitle, new Vector2(btnPos.X + (btnSize.X - ts.X) * 0.5f, btnPos.Y + btnSize.Y * 0.16f),
                    ImGui.GetColorU32(new Vector4(0.90f, 0.82f, 0.62f, 1f)), title);

                float fsNum = ImGui.GetFontSize() * 1.4f;
                float k = fsNum / ImGui.GetFontSize();
                var sa = ImGui.CalcTextSize(a) * k;
                var sb = ImGui.CalcTextSize(b ?? string.Empty) * k;
                var np = new Vector2(btnPos.X + (btnSize.X - sa.X - sb.X) * 0.5f, btnPos.Y + btnSize.Y * 0.80f - sa.Y);
                dl.AddText(font, fsNum, np, ImGui.GetColorU32(aColor), a);
                if (!string.IsNullOrEmpty(b))
                    dl.AddText(font, fsNum, np + new Vector2(sa.X, 0f), 0xFFFFFFFFu, b);
            }
            ImGui.End();
            return clicked;
        }

        // Our open panel: the size of the game's open side panel; over it while that one is open,
        // right of the tab column otherwise. Header with title and a close button. Caller ends it.
        private bool BeginSidePanel(string id, RectangleF panel, RectangleF tabs, float tabW, bool gameOpen, string title, ref bool open)
        {
            var size = hoGameOpenSize.X > 50f ? hoGameOpenSize : new Vector2(tabW * 7.4f, tabW * 7.5f);
            var pos = gameOpen ? new Vector2(panel.X, panel.Y) : new Vector2(tabs.Right + tabW * 0.05f, panel.Y);
            if (gameOpen)
                size = new Vector2(tabs.X - panel.X, panel.Height);
            ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
            ImGui.SetNextWindowSize(size, ImGuiCond.Always);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 4f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1.5f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 10f));
            ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.07f, 0.065f, 0.055f, 0.97f));
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.62f, 0.50f, 0.28f, 1f));
            const ImGuiWindowFlags panelFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollbar;
            bool panelVisible = ImGui.Begin(id, panelFlags);
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(3);
            this.SideCapture(pos, size);
            if (!panelVisible)
                return false;
            float big = ImGui.GetFontSize() * 1.35f;
            var tsz = ImGui.CalcTextSize(title) * 1.35f;
            var cur = ImGui.GetCursorScreenPos();
            float w = ImGui.GetContentRegionAvail().X;
            ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), big, new Vector2(cur.X + (w - tsz.X) * 0.5f, cur.Y),
                ImGui.GetColorU32(new Vector4(0.90f, 0.82f, 0.62f, 1f)), title);
            ImGui.SetCursorScreenPos(new Vector2(cur.X + w - ImGui.GetFrameHeight(), cur.Y));
            if (ImGui.Button("×" + id + "close", new Vector2(ImGui.GetFrameHeight(), ImGui.GetFrameHeight())))
                open = false;
            ImGui.SetCursorScreenPos(new Vector2(cur.X, cur.Y + MathF.Max(tsz.Y, ImGui.GetFrameHeight()) + 4f));
            ImGui.Separator();
            return true;
        }

        private static int HopsSortKey(HideoutEntry h) => h.Hops < 0 ? int.MaxValue : h.Hops;

        private static string HopsText(HideoutEntry h) =>
            h.Hops < 0 ? "—" : h.Hops.ToString(CultureInfo.InvariantCulture);
    }
}
