namespace Atlas
{
    using GameHelper;
    using GameHelper.RemoteEnums;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Reflection;
    using System.Text;

    // Factions diagnostics window (Settings → Factions → "Diagnostics window"): every stage the faction
    // window, the recruitment outposts, the army recommendation and the battle planner go through, each
    // line tagged OK / WARN / FAIL, so one screenshot (or "Copy") shows where the chain breaks.
    // Drawn early in DrawUIInner, before the atlas gates, so it is there on any screen.
    public sealed partial class Atlas
    {
        // ── state written by the pipeline ──────────────────────────────────────────────
        private string diagAtlasGate = "atlas pass never ran";
        private long diagAtlasGateTicks;
        private long diagFactionPanelTicks;
        private string factionDiagUrl;
        private DateTime? factionDiagAt;
        private int factionDiagAttempts;
        private string factionDiagHttp = "no request yet";
        private string factionDiagShape;
        private string factionDiagSnippet;

        private readonly StringBuilder diagText = new();
        private string diagLastText = string.Empty;

        private enum DiagLevel { Ok, Warn, Fail, Info }

        // null = the atlas pass reached the windows stage (faction window drawn this frame).
        private void DiagGate(string exitReason)
        {
            diagAtlasGate = exitReason;
            diagAtlasGateTicks = Stopwatch.GetTimestamp();
            // The last exit seen while the game was in front: alt-tabbing to report a problem
            // otherwise overwrites the reason with "not in foreground".
            if (exitReason != "game window not in foreground")
                diagAtlasGateFg = exitReason;
        }

        private string diagAtlasGateFg;
        private IntPtr diagAtlasPanelAddr;     // what GetAtlasPanelAddress resolved last frame
        private uint diagAtlasPanelFlags;
        private string diagLastException;      // last exception out of DrawUI (see Atlas.DrawUI)

        private static string Snip(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            s = s.Replace('\r', ' ').Replace('\n', ' ');
            return s.Length <= 200 ? s : s.Substring(0, 200) + "…";
        }

        private static string DiagAgo(long ticks) =>
            ticks == 0 ? "never" : Stopwatch.GetElapsedTime(ticks).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s ago";

        private static string DiagAgo(DateTime? utc) =>
            utc is { } t ? (DateTime.UtcNow - t).TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s ago" : "never";

        private void DiagHeader(string title)
        {
            ImGui.Spacing();
            ImGui.SeparatorText(title);
            diagText.Append("== ").AppendLine(title);
        }

        private void Diag(DiagLevel lv, string text)
        {
            var (tag, col) = lv switch
            {
                DiagLevel.Ok => ("OK  ", new Vector4(0.45f, 0.85f, 0.45f, 1f)),
                DiagLevel.Warn => ("WARN", new Vector4(1f, 0.78f, 0.3f, 1f)),
                DiagLevel.Fail => ("FAIL", new Vector4(1f, 0.35f, 0.3f, 1f)),
                _ => ("  · ", new Vector4(0.6f, 0.6f, 0.62f, 1f)),
            };
            ImGui.TextColored(col, tag);
            ImGui.SameLine();
            ImGui.TextUnformatted(text);
            diagText.Append(tag).Append(' ').AppendLine(text);
        }

        private static string YN(bool b) => b ? "yes" : "no";

        private void DrawFactionDiagnostics()
        {
            if (!Settings.FactionDiagnostics)
                return;
            diagText.Clear();
            float fs = ImGui.GetFontSize();
            ImGui.SetNextWindowSize(new Vector2(fs * 46f, fs * 40f), ImGuiCond.FirstUseEver);
            bool open = true;
            bool visible = ImGui.Begin("Atlas · Factions diagnostics###atlas_faction_diag", ref open, ImGuiWindowFlags.NoSavedSettings);
            if (!open)
                Settings.FactionDiagnostics = false;
            if (!visible)
            {
                ImGui.End();
                return;
            }
            if (ImGui.Button("Copy to clipboard"))
                ImGui.SetClipboardText(diagLastText);
            ImGui.SameLine();
            ImGui.TextDisabled("(screenshot with the atlas / army window open)");
            ImGui.PushTextWrapPos(0f);
            try
            {
                DiagSectionGeneral();
                DiagSectionAtlasGate();
                DiagSectionDetect();
                DiagSectionData();
                DiagSectionFactionApi();
                DiagSectionRecruits();
                DiagSectionTeam();
                DiagSectionBattle();
            }
            catch (Exception ex)
            {
                Diag(DiagLevel.Fail, "diagnostics itself threw " + ex.GetType().Name + ": " + ex.Message);
            }
            ImGui.PopTextWrapPos();
            diagLastText = diagText.ToString();
            ImGui.End();
        }

        private void DiagSectionGeneral()
        {
            var ver = typeof(Atlas).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
            DiagHeader("0. General");
            Diag(DiagLevel.Info, "Atlas " + ver + " · " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC");
            var states = Core.States;
            string area = "?";
            try { area = states.InGameStateObject?.CurrentWorldInstance?.AreaDetails.Id ?? "(null)"; } catch { }
            Diag(states.GameCurrentState == GameStateTypes.InGameState ? DiagLevel.Ok : DiagLevel.Warn,
                "game state " + states.GameCurrentState + ", area '" + area + "'");
            var gameUi = states.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
            Diag(gameUi != IntPtr.Zero ? DiagLevel.Ok : DiagLevel.Fail, "GameUi address " + (gameUi != IntPtr.Zero ? "set" : "is 0"));
        }

        private void DiagSectionAtlasGate()
        {
            DiagHeader("1. Atlas pass (faction window + outposts are drawn from it)");
            if (ConqInBattleArea())
                Diag(DiagLevel.Info, "you are in a Conquerors battle area: the atlas can't be opened here, so this section always reads \"closed\" — "
                    + "check sections 6-7 here; for the faction window / outposts, open the atlas outside the battle");
            if (diagAtlasGate == null)
                Diag(DiagLevel.Ok, "reached the windows stage (" + DiagAgo(diagAtlasGateTicks) + ")");
            else
                Diag(DiagLevel.Info, "stopped early: " + diagAtlasGate + " (" + DiagAgo(diagAtlasGateTicks) + ") — normal when the atlas is closed");
            if (Settings.ShowFactionPanel)
                Diag(diagFactionPanelTicks != 0 ? DiagLevel.Ok : DiagLevel.Warn, "faction window last drawn: " + DiagAgo(diagFactionPanelTicks));
            Diag(DiagLevel.Info, "nodes in cache " + nodeCache.Count + ", cache stamp " + nodeCacheStamp);

            DiagAtlasWalk();
            foreach (var (lv, text) in diagWalk)
                Diag(lv, text);
        }

        // ── atlas panel resolution trace (re-run every 2 s while the window is open) ──────────
        private long diagWalkNext;
        private List<(DiagLevel, string)> diagWalk = new();

        private static string DiagFp(uint flags) =>
            "0x" + (flags & ~IsVisibleMask).ToString("X", CultureInfo.InvariantCulture) + ((flags & IsVisibleMask) != 0 ? "V" : "h");

        // Leaf → GameUi as "GameUi[i][j]..." with each element's fp (V visible / h hidden).
        private static string DiagAncestry(IntPtr addr, IntPtr gameUi, out bool allVisible)
        {
            allVisible = true;
            var parts = new List<string>();
            var cur = addr;
            for (int guard = 0; guard < 16 && cur != IntPtr.Zero && cur != gameUi; guard++)
            {
                var b = Read<GameOffsets.Objects.UiElement.UiElementBaseOffset>(cur);
                if ((b.Flags & IsVisibleMask) == 0)
                    allVisible = false;
                int idx = -1;
                if (b.ParentPtr != IntPtr.Zero)
                {
                    var p = Read<UiElement>(b.ParentPtr);
                    for (int i = 0, n = Math.Min(p.Length, 100000); i < n; i++)
                        if (p.GetChildAddress(i) == cur)
                        {
                            idx = i;
                            break;
                        }
                }
                parts.Add("[" + idx.ToString(CultureInfo.InvariantCulture) + "]" + DiagFp(b.Flags));
                if (b.ParentPtr == cur)
                    break;
                cur = b.ParentPtr;
            }
            parts.Reverse();
            return (cur == gameUi ? "GameUi" : "?(" + cur.ToString("X") + ")") + string.Concat(parts);
        }

        private void DiagAtlasWalk()
        {
            long now = Stopwatch.GetTimestamp();
            if (now < diagWalkNext)
                return;
            diagWalkNext = now + Stopwatch.Frequency * 2;
            var res = new List<(DiagLevel, string)>();
            try
            {
                var gameUi = Core.States.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
                if (gameUi == IntPtr.Zero)
                {
                    res.Add((DiagLevel.Fail, "atlas walk: GameUi is 0"));
                    diagWalk = res;
                    return;
                }
                var root = Read<UiElement>(gameUi);
                res.Add((DiagLevel.Info, $"input: GH controller mode={YN(Core.GHSettings.EnableControllerMode)}, Atlas controller mode={YN(Settings.ControllerMode)}; GameUi {DiagFp(root.Flags)} with {root.Length} children (fp shown without the 0x800 visible bit: V visible, h hidden)"));

                var resolved = GetAtlasPanelAddress();
                string resolvedPath = null;
                if (resolved == IntPtr.Zero)
                    res.Add((DiagLevel.Warn, "resolved node list: none"));
                else
                {
                    resolvedPath = DiagAncestry(resolved, gameUi, out bool rv);
                    res.Add((rv ? DiagLevel.Ok : DiagLevel.Warn, "resolved node list: " + resolvedPath + (rv ? "" : "  (hidden element on the path)")));
                }

                DiagChain("mouse chain", KbMouseChain, KbMouseGateStep, gameUi, res);
                DiagChain("controller chain", ControllerChain, ControllerGateStep, gameUi, res);
                DiagScanNodeLists(gameUi, resolvedPath, res);
            }
            catch (Exception ex)
            {
                res.Add((DiagLevel.Fail, "atlas walk threw " + ex.GetType().Name + ": " + ex.Message));
            }
            diagWalk = res;
        }

        // The map/mist node fps are shared by unrelated widgets, so "has one such child" (the plugin's
        // own leaf check) is too weak for a whole-tree scan: the real atlas list holds hundreds.
        private const int DiagMinAtlasNodes = 50;

        private static int DiagCountAtlasNodes(IntPtr containerAddr)
        {
            var container = Read<UiElement>(containerAddr);
            int n = Math.Min(container.Length, 100000), count = 0;
            for (int i = 0; i < n; i++)
            {
                var c = container.GetChildAddress(i);
                if (c == IntPtr.Zero)
                    continue;
                uint f = Read<uint>(IntPtr.Add(c, NodeFlagsOffset)) & ~IsVisibleMask;
                if (f == (AtlasMapNodeFp & ~IsVisibleMask) || f == (AtlasMistNodeFp & ~IsVisibleMask))
                    count++;
            }
            return count;
        }

        // Breadth-first replay of WalkFp: per step how many children carry the expected fp, visible / hidden.
        private void DiagChain(string name, uint[] fps, int gateStep, IntPtr gameUi, List<(DiagLevel, string)> res)
        {
            var sb = new StringBuilder(name + ":");
            var parents = new List<IntPtr> { gameUi };
            for (int step = 0; step < fps.Length; step++)
            {
                uint target = fps[step] & ~IsVisibleMask;
                int vis = 0, hid = 0;
                var next = new List<IntPtr>();
                foreach (var p in parents)
                {
                    var el = Read<UiElement>(p);
                    int n = el.Length;
                    if (n <= 0 || n > 5000)
                        continue;
                    for (int i = 0; i < n; i++)
                    {
                        var c = el.GetChildAddress(i);
                        if (c == IntPtr.Zero)
                            continue;
                        uint f = Read<uint>(IntPtr.Add(c, NodeFlagsOffset));
                        if ((f & ~IsVisibleMask) != target)
                            continue;
                        bool v = (f & IsVisibleMask) != 0;
                        if (v) vis++; else hid++;
                        if (step == gateStep && !v)
                            continue;   // WalkFp requires a visible gate
                        if (next.Count < 4096)
                            next.Add(c);
                    }
                }
                sb.Append(CultureInfo.InvariantCulture, $" {step + 1}:0x{target:X}={vis}V/{hid}h");
                parents = next;
                if (parents.Count == 0)
                {
                    sb.Append(" → dead end");
                    res.Add((DiagLevel.Info, sb.ToString()));
                    return;
                }
            }
            int lists = 0, visLists = 0, maxNodes = 0;
            foreach (var p in parents)
            {
                int nodes = DiagCountAtlasNodes(p);
                maxNodes = Math.Max(maxNodes, nodes);
                if (nodes < DiagMinAtlasNodes)
                    continue;
                lists++;
                if ((Read<uint>(IntPtr.Add(p, NodeFlagsOffset)) & IsVisibleMask) != 0)
                    visLists++;
            }
            sb.Append(CultureInfo.InvariantCulture,
                $" → {parents.Count} leaves, atlas node lists (≥{DiagMinAtlasNodes} nodes) {lists}, visible {visLists}, max nodes in a leaf {maxNodes}");
            res.Add((DiagLevel.Info, sb.ToString()));
        }

        // Independent of the fingerprints: every container under GameUi that holds atlas map nodes,
        // with its full index path + fp chain, so a changed fp / layout shows up directly.
        private void DiagScanNodeLists(IntPtr gameUi, string resolvedPath, List<(DiagLevel, string)> res)
        {
            var queue = new Queue<(IntPtr Addr, int Depth)>();
            queue.Enqueue((gameUi, 0));
            int visited = 0, found = 0, foundVisible = 0;
            bool resolvedSeenVisible = false;
            while (queue.Count > 0 && visited < 20000 && found < 6)
            {
                var (addr, depth) = queue.Dequeue();
                visited++;
                var el = Read<UiElement>(addr);
                int n = el.Length;
                if (n <= 0 || n > 100000)
                    continue;
                int nodes = depth > 0 ? DiagCountAtlasNodes(addr) : 0;
                if (nodes >= DiagMinAtlasNodes)
                {
                    found++;
                    var path = DiagAncestry(addr, gameUi, out bool allVis);
                    if (allVis)
                        foundVisible++;
                    if (allVis && path == resolvedPath)
                        resolvedSeenVisible = true;
                    res.Add((allVis ? DiagLevel.Ok : DiagLevel.Info,
                        $"node list found by scan ({nodes} atlas nodes of {n} children, {(allVis ? "VISIBLE" : "hidden")}"
                        + (path == resolvedPath ? ", = resolved" : string.Empty) + "): " + path));
                    continue;
                }
                if (n > 400 || depth >= 8)
                    continue;
                // Only what can be on screen: a hidden element hides its whole subtree.
                for (int i = 0; i < n; i++)
                {
                    var c = el.GetChildAddress(i);
                    if (c != IntPtr.Zero && (Read<uint>(IntPtr.Add(c, NodeFlagsOffset)) & IsVisibleMask) != 0)
                        queue.Enqueue((c, depth + 1));
                }
            }
            res.Add((DiagLevel.Info, $"scan of visible UI: {visited} elements checked{(queue.Count > 0 && found < 6 ? " (element limit hit, scan incomplete)" : string.Empty)}"));
            if (found == 0 || foundVisible == 0)
                res.Add((DiagLevel.Info, "scan: no VISIBLE atlas node list on screen — atlas closed? (open the atlas and look again)"));
            else if (!resolvedSeenVisible)
                res.Add((DiagLevel.Fail, "scan: a VISIBLE node list exists but the plugin resolved a different one — fingerprint chain mismatch, compare the fp chains above"));
            else
                res.Add((DiagLevel.Ok, "scan: the resolved node list is the visible one"));
        }

        private void DiagSectionDetect()
        {
            DiagHeader("2. Settings + Conquerors plugin detection");
            Diag(DiagLevel.Info, $"settings: faction window={YN(Settings.ShowFactionPanel)} compact={YN(Settings.FactionPanelCompact)}, " +
                $"planner={YN(Settings.ConquerorsPlanner)} (window={YN(Settings.ConquerorsShowWindow)} card labels={YN(Settings.ConquerorsCardLabels)}), " +
                $"army recommendation={YN(Settings.ConquerorsTeam)}, outpost labels={YN(Settings.RecruitMapLabels)}");
            bool enabled = ConqPluginIsEnabled();
            var lv = conqDetectSource == "none" ? DiagLevel.Fail : enabled ? DiagLevel.Warn : DiagLevel.Ok;
            Diag(lv, $"Conquerors plugin enabled={YN(enabled)} via {conqDetectSource} (reflection broken={YN(conqReflectionBroken)}, file={conqFileSource})"
                + (enabled ? " → planner AND army recommendation are OFF" : string.Empty));
            try
            {
                var dir = Path.Join(Path.GetDirectoryName(DllDirectory.TrimEnd('\\', '/')), ConqPluginName);
                Diag(DiagLevel.Info, "Plugins/" + ConqPluginName + " folder exists: " + YN(Directory.Exists(dir)));
            }
            catch { }
        }

        private void DiagSectionData()
        {
            DiagHeader("3. Troop data (json/conquerors.json)");
            var path = Path.Join(DllDirectory, "json", "conquerors.json");
            bool exists = File.Exists(path);
            Diag(exists ? DiagLevel.Ok : DiagLevel.Fail, "file " + (exists ? "found, " + new FileInfo(path).Length + " bytes" : "MISSING: " + path));
            if (conqByRow != null)
                Diag(DiagLevel.Ok, $"loaded: {conqByRow.Count} troops, {conqById.Count} ids, {conqRecruitByRow?.Count ?? 0} recruit rows");
            else if (conqDataTried)
                Diag(DiagLevel.Fail, "load failed (not retried until restart): " + (conqDataError ?? "?"));
            else
                Diag(DiagLevel.Info, "not loaded yet (loads on first atlas / army / battle use)");
            if (conqUnknownIds.Count > 0)
                Diag(DiagLevel.Fail, "troop ids in game memory unknown to the json (json stale?): " + string.Join(", ", conqUnknownIds));
            else
                Diag(DiagLevel.Ok, "no unknown troop ids seen");
        }

        private void DiagSectionFactionApi()
        {
            DiagHeader("4. Faction standings (web API)");
            if (!Settings.ShowFactionPanel)
            {
                Diag(DiagLevel.Info, "faction window is switched off — no requests");
                return;
            }
            string url, http, shape, snippet, error, leagueFetched;
            DateTime? at, lastUpd;
            int attempts, total;
            Dictionary<string, FactionStat> stats;
            lock (factionLock)
            {
                url = factionDiagUrl;
                http = factionDiagHttp;
                shape = factionDiagShape;
                snippet = factionDiagSnippet;
                error = factionError;
                at = factionDiagAt;
                attempts = factionDiagAttempts;
                stats = factionStats;
                total = factionTotalCastles;
                lastUpd = factionLastUpdate;
                leagueFetched = factionLeagueFetched;
            }
            var league = (Settings.FactionLeague ?? string.Empty).Trim();
            Diag(league.Length > 0 ? DiagLevel.Ok : DiagLevel.Fail, "league setting '" + league + "'" + (leagueFetched != null && leagueFetched != league ? ", last fetched '" + leagueFetched + "'" : string.Empty));
            Diag(DiagLevel.Info, "url " + (url ?? "(none yet)"));
            Diag(attempts > 0 ? DiagLevel.Info : DiagLevel.Warn,
                $"requests {attempts}, last {DiagAgo(at)}, in flight={YN(factionFetching)}, next in "
                + Math.Max(0, (factionNextFetch - DateTime.UtcNow).TotalSeconds).ToString("0", CultureInfo.InvariantCulture) + " s"
                + (attempts == 0 ? " — requests only start while the atlas pass reaches the windows stage (section 1)" : string.Empty));
            Diag(error != null ? DiagLevel.Fail : http.StartsWith("HTTP 200", StringComparison.Ordinal) ? DiagLevel.Ok : DiagLevel.Info, http);
            if (error != null)
                Diag(DiagLevel.Fail, "error: " + error);
            if (shape != null)
                Diag(DiagLevel.Info, shape);
            if (snippet != null)
                Diag(DiagLevel.Warn, "body: " + snippet);
            if (stats == null)
            {
                Diag(DiagLevel.Warn, "no parsed standings yet");
                return;
            }
            var parts = stats.OrderByDescending(kv => kv.Value.Castles)
                .Select(kv => kv.Key + "=" + kv.Value.Castles).ToList();
            Diag(total > 0 ? DiagLevel.Ok : DiagLevel.Fail, $"castles {total}: " + (parts.Count > 0 ? string.Join(", ", parts) : "(none)"));
            var unknown = stats.Keys.Where(k => Array.IndexOf(FactionOrder, k) < 0).ToList();
            if (unknown.Count > 0)
                Diag(DiagLevel.Warn, "faction names the window doesn't know (shown as 0): " + string.Join(", ", unknown));
            Diag(DiagLevel.Info, "server last_update " + (lastUpd?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "(missing)"));
        }

        private void DiagSectionRecruits()
        {
            DiagHeader("5. Recruitment outposts (atlas nodes)");
            Diag(recruitDiagTicks != 0 ? DiagLevel.Info : DiagLevel.Warn, "last refresh " + DiagAgo(recruitDiagTicks) + ", nodes scanned " + recruitDiagNodes);
            if (recruitDiagSkip != null)
            {
                Diag(recruitDiagTicks == 0 ? DiagLevel.Warn : DiagLevel.Fail, recruitDiagSkip);
                return;
            }
            Diag(recruitDiagConqNodes > 0 ? DiagLevel.Ok : DiagLevel.Warn,
                $"nodes with a Conquerors* MapId: {recruitDiagConqNodes}" + (recruitDiagIds.Count > 0 ? " (" + string.Join(", ", recruitDiagIds) + ")" : string.Empty));
            int n = recruitOutposts.Count;
            Diag(n > 0 ? DiagLevel.Ok : recruitDiagConqNodes > 0 ? DiagLevel.Fail : DiagLevel.Warn,
                $"matched as outposts (MapId Conquerors*Recruit*): {n}");
            if (n > 0)
            {
                Diag(recruitDiagTroopOk == n ? DiagLevel.Ok : DiagLevel.Fail,
                    $"troop resolved {recruitDiagTroopOk}/{n} (row byte @+0x{RecruitRowByteOffset:X})"
                    + (recruitDiagBadRows.Count > 0 ? "; unresolved: " + string.Join(", ", recruitDiagBadRows) : string.Empty));
                int open = recruitOutposts.Count(o => o.State == AtlasNodeState.AccessibleNow);
                Diag(open == 0 || recruitDiagUnitsKnown > 0 ? DiagLevel.Ok : DiagLevel.Warn,
                    $"open for hire {open}, with unit count (stat 0x{StatRecruitsRemaining:X}) {recruitDiagUnitsKnown}");
            }
        }

        private void DiagSectionTeam()
        {
            DiagHeader("6. Army window (best-8 recommendation)");
            if (!Settings.ConquerorsTeam)
            {
                Diag(DiagLevel.Info, "switched off in settings");
                return;
            }
            if (!ConqPlannerAllowed())
            {
                Diag(DiagLevel.Warn, "blocked: Conquerors plugin enabled (or undetermined) — see section 2");
                return;
            }
            if (ConqInBattleArea())
                Diag(DiagLevel.Info, "in a battle area — the army window check is paused");
            Diag(DiagLevel.Info, $"last poll {DiagAgo(teamDiagTicks)}, GameUi children {teamDiagRootCount}, cached window index {teamWindowIndex}");
            if (teamDiagFail != null)
                Diag(DiagLevel.Warn, teamDiagFail + (teamDiagFail.StartsWith("army window not found", StringComparison.Ordinal)
                    ? " (expected while the army window is closed; shape steps 1=root 2 children, 2=army+reserve lists, 3=1..8 army cards, 4=an army card is a known troop)"
                    : string.Empty));
            else
                Diag(DiagLevel.Ok, "army window found and visible: " + teamDiagCards);
            var cards = teamCards;
            if (cards == null)
            {
                Diag(DiagLevel.Info, "no cards read yet");
            }
            else
            {
                Diag(cards.Count > 0 ? DiagLevel.Ok : DiagLevel.Fail, $"pool: {teamArmyCount} army + {(teamAllyCounts.Length > 0 ? string.Join("+", teamAllyCounts) + " allied + " : "")}{cards.Count - teamArmyCount - teamAllyCounts.Sum()} reserve stacks (last seen)");
                var r = TeamCurrentResult();
                if (r != null)
                    Diag(DiagLevel.Ok, string.Format(CultureInfo.InvariantCulture,
                        "recommendation: value {0:0.0} → {1:0.0}, power {2} → {3}, {4} recruit offers rated, {5:0} ms",
                        r.CurrentValue, r.Value, r.CurrentPower, r.Power, r.Recruit.Count, r.Ms));
                else
                    Diag(teamJobSig != null ? DiagLevel.Info : DiagLevel.Warn, teamJobSig != null ? "recommendation computing…" : "no recommendation job started");
            }
            if (teamDiagJobError != null)
                Diag(DiagLevel.Fail, teamDiagJobError);
        }

        private void DiagSectionBattle()
        {
            DiagHeader("7. Battle planner (Conquerors battle areas)");
            if (!ConqInBattleArea())
            {
                Diag(DiagLevel.Info, "not in a Conquerors_* area");
                if (conqDiagError != null)
                    Diag(DiagLevel.Fail, "last error: " + conqDiagError);
                return;
            }
            Diag(DiagLevel.Info, $"planner: {conqLastPlanMs:0.0} ms, {conqLastPlanPasses} passes, deployment window index {conqWindowIndex}");
            if (conqDiagError != null)
                Diag(DiagLevel.Fail, "last error: " + conqDiagError);
            var s = conqBattle;
            if (s == null)
            {
                Diag(string.IsNullOrEmpty(conqLastFail) ? DiagLevel.Info : DiagLevel.Warn, "battle: none — " + conqLastFail);
                return;
            }
            Diag(DiagLevel.Ok, $"grid {s.Rows}x{s.Cols}, siege visible={YN(s.SiegeVisible)} slot={s.SiegeSlot}");
            Diag(s.GeometryOk ? DiagLevel.Ok : DiagLevel.Warn,
                $"ownPt={s.OwnPt} enemyPt={s.EnemyPt} cell={s.CellLen}x{s.CellWid} gap={s.GapRow}/{s.GapCol} geometryOk={YN(s.GeometryOk)}");
            Diag(conqCamOk ? DiagLevel.Ok : DiagLevel.Info, conqCamOk
                ? $"battle camera ok, viewport={conqCamViewport}"
                : "battle camera not read yet (read only when ground marks are drawn, i.e. once there is a suggestion)");
            Diag(s.Enemy.Count > 0 ? DiagLevel.Ok : DiagLevel.Warn, "enemy stacks " + s.Enemy.Count + ": "
                + string.Join("; ", s.Enemy.Select(e => $"r{e.Row}c{e.Col} {e.Id}×{e.Count}")));
            Diag(DiagLevel.Info, "own placed " + s.Own.Count + ": " + string.Join("; ", s.Own.Select(e => $"r{e.Row}c{e.Col} {e.Id}×{e.Count}")));
            if (s.Roster == null)
                Diag(DiagLevel.Fail, "roster (army panel) not read: " + (conqRosterFail ?? "?"));
            else
                Diag(DiagLevel.Ok, "roster " + s.Roster.Count + " (+" + conqRosterEmptySlots + " empty slots): " + string.Join("; ", s.Roster.Select(c => $"{c.Id}×{c.Count}{(c.Placed ? " placed" : string.Empty)}")));
            ConqPlanResult plan;
            lock (conqPlanLock)
                plan = conqResultSig == conqPlanSig ? conqPlanResult : null;
            Diag(plan != null ? DiagLevel.Ok : DiagLevel.Info, plan != null ? "suggestion: " + ConqVerdict(plan.Sim) : "no suggestion yet");
        }
    }
}
