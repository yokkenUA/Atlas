namespace Atlas
{
    using GameHelper;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;
    using System.Threading;
    using System.Threading.Tasks;

    internal sealed class ConqTeamResult
    {
        public int[] Members = Array.Empty<int>();          // pool indices of the recommended team
        public ConqStackAt[] Layout = Array.Empty<ConqStackAt>();
        public double Value;                                 // team value of the recommendation
        public double CurrentValue;                          // team value of the army as it is
        public long Power, CurrentPower;                     // plain sum of count x power
        // Recruit gains: (troop row, units) -> (value gain over Value, pool index it replaces or -1).
        public Dictionary<(int Row, int Units), (double Gain, int Replaces)> Recruit = new();
        public double Ms;
    }

    // Army composition search (pure logic): pick `size` stacks out of the pool maximising
    // ConqModel.TeamValue of their best 2 x TeamCols layout. Swap hill-climb from the top-power start.
    internal static class ConqTeamBuilder
    {
        public static double BestLayout(ConqRosterStack[] team, int cols, out ConqStackAt[] layout)
        {
            int slots = 2 * cols;
            int n = Math.Min(team.Length, slots);
            var cell = new int[slots];
            Array.Fill(cell, -1);
            // Greedy start: strongest first into a slot matching its preferred row/side.
            foreach (int i in Enumerable.Range(0, n).OrderByDescending(i => team[i].TotalPower))
            {
                int best = -1;
                double bestF = -1;
                for (int s = 0; s < slots; s++)
                {
                    if (cell[s] != -1) continue;
                    double f = ConqModel.TeamPosFactor(team[i].T, s / cols, s % cols, cols);
                    if (f > bestF) { bestF = f; best = s; }
                }
                cell[best] = i;
            }
            double v = Eval(team, cell, cols);
            for (int pass = 0; pass < 6; pass++)
            {
                bool improved = false;
                for (int a = 0; a < slots; a++)
                    for (int b = a + 1; b < slots; b++)
                    {
                        if (cell[a] == -1 && cell[b] == -1) continue;
                        (cell[a], cell[b]) = (cell[b], cell[a]);
                        double nv = Eval(team, cell, cols);
                        if (nv > v + 1e-9) { v = nv; improved = true; }
                        else (cell[a], cell[b]) = (cell[b], cell[a]);
                    }
                if (!improved) break;
            }
            layout = ToStacks(team, cell, cols);
            return v;
        }

        private static ConqStackAt[] ToStacks(ConqRosterStack[] team, int[] cell, int cols)
        {
            var list = new List<ConqStackAt>(cell.Length);
            for (int s = 0; s < cell.Length; s++)
                if (cell[s] >= 0)
                    list.Add(new ConqStackAt { T = team[cell[s]].T, Count = team[cell[s]].Count, Row = s / cols, Col = s % cols });
            return list.ToArray();
        }

        private static double Eval(ConqRosterStack[] team, int[] cell, int cols) =>
            ConqModel.TeamValue(ToStacks(team, cell, cols), cols);

        private static double TeamOf(ConqRosterStack[] pool, List<int> members, int cols, out ConqStackAt[] layout) =>
            BestLayout(members.Select(i => pool[i]).ToArray(), cols, out layout);

        // armyCount = how many leading pool entries are the current army; recruits = (troop, units) offers.
        public static ConqTeamResult Build(ConqRosterStack[] pool, int armyCount, int size,
            IReadOnlyList<(ConqTroop T, int Units)> recruits, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            int cols = ConqTuning.TeamCols;
            var r = new ConqTeamResult();
            var army = Enumerable.Range(0, Math.Min(armyCount, pool.Length)).ToList();
            r.CurrentValue = army.Count > 0 ? TeamOf(pool, army, cols, out _) : 0;
            r.CurrentPower = army.Sum(i => pool[i].TotalPower);

            var team = Enumerable.Range(0, pool.Length).OrderByDescending(i => pool[i].TotalPower).Take(size).ToList();
            double v = TeamOf(pool, team, cols, out var layout);
            for (int pass = 0; pass < 8 && !ct.IsCancellationRequested; pass++)
            {
                double bestV = v;
                int bestK = -1, bestO = -1;
                ConqStackAt[] bestLayout = null;
                var outside = Enumerable.Range(0, pool.Length).Where(i => !team.Contains(i)).ToList();
                for (int k = 0; k < team.Count; k++)
                    foreach (int o in outside)
                    {
                        if (ct.IsCancellationRequested) break;
                        var cand = new List<int>(team) { [k] = o };
                        double nv = TeamOf(pool, cand, cols, out var nl);
                        if (nv > bestV + 1e-9) { bestV = nv; bestK = k; bestO = o; bestLayout = nl; }
                    }
                if (bestK < 0) break;
                team[bestK] = bestO;
                v = bestV;
                layout = bestLayout;
            }
            r.Members = team.ToArray();
            r.Layout = layout;
            r.Value = v;
            r.Power = team.Sum(i => pool[i].TotalPower);

            // Each recruit offer: best value when it replaces one member (or fills a free slot).
            var ext = pool.Concat(new[] { new ConqRosterStack() }).ToArray();
            int x = ext.Length - 1;
            foreach (var (t, units) in recruits)
            {
                if (ct.IsCancellationRequested) break;
                if (t == null || units <= 0 || r.Recruit.ContainsKey((t.Row, units))) continue;
                ext[x] = new ConqRosterStack { T = t, Count = units };
                double best = double.MinValue;
                int rep = -1;
                if (team.Count < size)
                {
                    best = TeamOf(ext, new List<int>(team) { x }, cols, out _);
                }
                for (int k = 0; k < team.Count; k++)
                {
                    var cand = new List<int>(team) { [k] = x };
                    double nv = TeamOf(ext, cand, cols, out _);
                    if (nv > best) { best = nv; rep = team[k]; }
                }
                r.Recruit[(t.Row, units)] = (best - v, rep);
            }
            r.Ms = sw.Elapsed.TotalMilliseconds;
            return r;
        }
    }

    // Army window (castle "Your Army" + "Reserve Troops"): read both card lists, recommend the best
    // 8 out of army + reserve, mark the cards to take / to drop. GameUi index found by shape:
    // W[0][0][1][0] = R; R[0][0][1][1][1] = army cards (1..8), R[1][1][1] = reserve cards (0..n).
    // An allied army (live 2026-12-23: "Althea's Army", after a story quest) adds R[0][1][0][1][1]
    // (another 8 slots) without moving the player's army; it is not read here.
    // Card portrait = card[0]; portrait+0x2D8 = {TroopTypes row*, ..., +0x10 count} (same as battle cards).
    public sealed partial class Atlas
    {
        private const int TeamSize = 8;
        private static readonly long TeamPollTicks = Stopwatch.Frequency / 2;

        private sealed class TeamCard
        {
            public IntPtr Address;
            public ConqTroop T;
            public int Count;
            public int Army;                        // 0 = reserve, 1 = your army, 2 = allied army
            public bool InArmy => Army == 1;
        }

        private int teamWindowIndex = -1;
        private long teamNextPoll, teamNextFind;
        private List<TeamCard> teamCards;          // your army, allied army, then reserve; last seen (kept when closed)
        private int teamArmyCount, teamAllyCount;
        private bool teamHasAlly;                  // the window shows an allied army (story quest, e.g. Althea)
        private ConqTeamResult teamAllyResult;     // under teamLock; Members are teamCards indices
        private IntPtr teamReserveView;            // reserve scroll viewport (clip rect)
        private IntPtr teamArmyPanel;
        private bool teamWindowVisible;
        private string teamPoolSig, teamJobSig;
        private readonly object teamLock = new();
        private ConqTeamResult teamResult;
        private string teamResultSig;
        private CancellationTokenSource teamCts;
        private string teamDiagFail = "never polled";
        private string teamDiagCards;
        private long teamDiagTicks;
        private int teamDiagRootCount;
        private volatile string teamDiagJobError;

        // depth = how far the shape matched (diagnostics): 1 root R with 2 children, 2 army + reserve
        // lists, 3 army count 1..8, 4 first army card names a known troop.
        private bool TeamLooksLikeWindow(IntPtr w, out IntPtr armyCards, out IntPtr reserveCards, out IntPtr reserveView, out int depth)
        {
            armyCards = reserveCards = reserveView = IntPtr.Zero;
            depth = 0;
            var r = ConqWalk(w, 0, 0, 1, 0);
            if (r == IntPtr.Zero || Read<UiElement>(r).Length != 2)
                return false;
            depth = 1;
            armyCards = ConqWalk(r, 0, 0, 1, 1, 1);
            reserveView = ConqWalk(r, 1, 1);
            reserveCards = reserveView == IntPtr.Zero ? IntPtr.Zero : ConqWalk(reserveView, 1);
            if (armyCards == IntPtr.Zero || reserveCards == IntPtr.Zero)
                return false;
            depth = 2;
            var ac = Read<UiElement>(armyCards);
            if (ac.Length < 1 || ac.Length > TeamSize)
                return false;
            depth = 3;
            // Any card with a known troop. Army slots the player emptied carry none, and the army
            // can be fully empty (all troops in reserve), so the reserve list counts too.
            for (int i = 0; i < ac.Length; i++)
                if (TeamReadCard(ac.GetChildAddress(i), true) != null)
                {
                    depth = 4;
                    return true;
                }
            var rc = Read<UiElement>(reserveCards);
            for (int i = 0; i < rc.Length && i < 8; i++)
                if (TeamReadCard(rc.GetChildAddress(i), false) != null)
                {
                    depth = 4;
                    return true;
                }
            return false;
        }

        // Screen rect with the game's scroll semantics (as RunecraftHelper): a child flagged ModifyPos is
        // translated by its PARENT's PositionModifier (+0x108) -- the scroll offset of a scroll viewport.
        // (The atlas helper adds an element's own modifier, which shifts the viewport itself instead.)
        private static bool TeamElementRect(IntPtr addr, out Vector2 pos, out Vector2 size)
        {
            pos = size = default;
            if (addr == IntPtr.Zero)
                return false;
            var leaf = Read<UiElementBaseOffset>(addr);
            var lsc = ComputeScalePair(in leaf);
            size = new Vector2(leaf.UnscaledSize.X * lsc.X, leaf.UnscaledSize.Y * lsc.Y);
            var cur = leaf;
            var p = Vector2.Zero;
            for (int guard = 0; guard < 64; guard++)
            {
                var sc = ComputeScalePair(in cur);
                p += new Vector2(cur.RelativePosition.X * sc.X, cur.RelativePosition.Y * sc.Y);
                if (cur.ParentPtr == IntPtr.Zero || cur.ParentPtr == cur.Self)
                    break;
                var parent = Read<UiElementBaseOffset>(cur.ParentPtr);
                if (UiElementBaseFuncs.ShouldModifyPos(cur.Flags))
                {
                    var psc = ComputeScalePair(in parent);
                    p += new Vector2(parent.PositionModifier.X * psc.X, parent.PositionModifier.Y * psc.Y);
                }
                cur = parent;
            }
            pos = p;
            return size.X > 4f && size.Y > 4f && !float.IsNaN(pos.X) && !float.IsNaN(pos.Y);
        }

        private TeamCard TeamReadCard(IntPtr cardAddr, bool inArmy) => TeamReadCard(cardAddr, inArmy ? 1 : 0);

        private TeamCard TeamReadCard(IntPtr cardAddr, int army)
        {
            bool inArmy = army != 0;
            if (cardAddr == IntPtr.Zero)
                return null;
            var portrait = Read<UiElement>(cardAddr).GetChildAddress(0);
            if (portrait == IntPtr.Zero)
                return null;
            var data = IntPtr.Add(portrait, ConqPortraitDataOffset);
            var rowPtr = Read<IntPtr>(data);
            int count = Read<int>(IntPtr.Add(data, 0x10));
            if (rowPtr == IntPtr.Zero || count < 1 || count > 1000000)
                return null;
            var idPtr = Read<IntPtr>(rowPtr);
            var id = idPtr == IntPtr.Zero ? string.Empty : ReadWideString(idPtr, 128);
            if (string.IsNullOrEmpty(id) || !conqById.TryGetValue(id, out var t))
            {
                ConqNoteUnknownId(id, inArmy ? "army-card" : "reserve-card");
                return null;
            }
            return new TeamCard { Address = cardAddr, T = t, Count = count, Army = army };
        }

        // Polls the army window twice a second (window search: once a second while not found).
        private void TeamPoll()
        {
            long now = Stopwatch.GetTimestamp();
            if (now < teamNextPoll)
                return;
            teamNextPoll = now + TeamPollTicks;
            teamDiagTicks = now;
            teamWindowVisible = false;
            if (!ConqEnsureData())
            {
                teamDiagFail = "troop data (conquerors.json) not loaded";
                return;
            }
            var gameUi = Core.States.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
            if (gameUi == IntPtr.Zero)
            {
                teamDiagFail = "GameUi address is 0";
                return;
            }
            var root = Read<UiElement>(gameUi);
            int n = root.Length;
            teamDiagRootCount = n;
            if (n < 1 || n > 1000)
            {
                teamDiagFail = "GameUi child count out of range: " + n;
                return;
            }

            IntPtr w = IntPtr.Zero, armyCards = IntPtr.Zero, reserveCards = IntPtr.Zero, reserveView = IntPtr.Zero;
            if (teamWindowIndex >= 0 && teamWindowIndex < n)
            {
                var c = root.GetChildAddress(teamWindowIndex);
                if (Read<UiElement>(c).IsVisible && TeamLooksLikeWindow(c, out armyCards, out reserveCards, out reserveView, out _))
                    w = c;
            }
            if (w == IntPtr.Zero)
            {
                if (now < teamNextFind)
                    return;
                teamNextFind = now + Stopwatch.Frequency;
                int visible = 0, bestDepth = -1, bestIdx = -1;
                for (int i = 0; i < n; i++)
                {
                    var c = root.GetChildAddress(i);
                    if (c == IntPtr.Zero || !Read<UiElement>(c).IsVisible)
                        continue;
                    visible++;
                    bool ok = TeamLooksLikeWindow(c, out armyCards, out reserveCards, out reserveView, out int depth);
                    if (depth > bestDepth)
                    {
                        bestDepth = depth;
                        bestIdx = i;
                    }
                    if (ok)
                    {
                        teamWindowIndex = i;
                        w = c;
                        break;
                    }
                }
                if (w == IntPtr.Zero)
                {
                    teamDiagFail = string.Format(CultureInfo.InvariantCulture,
                        "army window not found: {0}/{1} GameUi children visible, best shape match {2}/4 at [{3}]",
                        visible, n, bestDepth, bestIdx);
                    return;
                }
            }

            var cards = new List<TeamCard>();
            var ac = Read<UiElement>(armyCards);
            for (int i = 0; i < ac.Length && i < TeamSize; i++)
                if (TeamReadCard(ac.GetChildAddress(i), true) is { } c)
                    cards.Add(c);
            int armyCount = cards.Count;

            // Allied army (R[0][1], shown after a story quest): its 8 slots fill from the same reserve.
            var r0 = ConqWalk(w, 0, 0, 1, 0, 0);
            var allyBlock = ConqWalk(r0, 1);
            var allyCards = ConqWalk(allyBlock, 0, 1, 1);
            bool hasAlly = allyBlock != IntPtr.Zero && Read<UiElement>(allyBlock).IsVisible
                && allyCards != IntPtr.Zero && Read<UiElement>(allyCards).Length is >= 1 and <= TeamSize;
            int allyLen = 0;
            if (hasAlly)
            {
                var alc = Read<UiElement>(allyCards);
                allyLen = alc.Length;
                for (int i = 0; i < alc.Length; i++)
                    if (TeamReadCard(alc.GetChildAddress(i), 2) is { } c)
                        cards.Add(c);
            }
            int allyCount = cards.Count - armyCount;

            var rc = Read<UiElement>(reserveCards);
            for (int i = 0; i < rc.Length && i < 200; i++)
                if (TeamReadCard(rc.GetChildAddress(i), false) is { } c)
                    cards.Add(c);

            teamDiagFail = null;
            teamDiagCards = string.Format(CultureInfo.InvariantCulture,
                "window GameUi[{0}]; army cards read {1}/{2}, allied {3}/{4}, reserve cards read {5}/{6}",
                teamWindowIndex, armyCount, ac.Length, allyCount, hasAlly ? allyLen.ToString(CultureInfo.InvariantCulture) : "-",
                cards.Count - armyCount - allyCount, rc.Length);
            teamCards = cards;
            teamArmyCount = armyCount;
            teamAllyCount = allyCount;
            teamHasAlly = hasAlly;
            teamReserveView = reserveView;
            teamArmyPanel = ConqWalk(w, 0, 0, 1, 0, 0);
            teamWindowVisible = true;
            teamPoolSig = (hasAlly ? "A|" : "") + string.Join(",", cards.Select(c => c.Army + "" + c.T.Row + ":" + c.Count));
        }

        // Starts the background search when the pool or the open recruit offers change.
        private void TeamEnsureJob()
        {
            var cards = teamCards;
            if (cards == null || cards.Count == 0)
                return;
            var offers = recruitOutposts
                .Where(o => o.Troop != null && o.Units > 0)
                .Select(o => (o.Troop, o.Units))
                .Distinct()
                .ToList();
            string sig = teamPoolSig + "|" + string.Join(",", offers.Select(o => o.Troop.Row + ":" + o.Units).OrderBy(s => s, StringComparer.Ordinal));
            if (sig == teamJobSig)
                return;
            teamJobSig = sig;
            teamCts?.Cancel();
            teamCts?.Dispose();
            teamCts = CancellationTokenSource.CreateLinkedTokenSource(DisableToken);
            var ct = teamCts.Token;
            var pool = cards.Select(c => new ConqRosterStack { T = c.T, Count = c.Count }).ToArray();
            int armyCount = teamArmyCount;
            int allyCount = teamAllyCount;
            bool hasAlly = teamHasAlly;
            Task.Run(() =>
            {
                try
                {
                    var r = ConqTeamBuilder.Build(pool, armyCount, TeamSize, offers, ct);
                    if (ct.IsCancellationRequested)
                        return;
                    var ra = hasAlly ? BuildAllyTeam(pool, r, armyCount, allyCount, ct) : null;
                    if (ct.IsCancellationRequested)
                        return;
                    lock (teamLock)
                    {
                        teamResult = r;
                        teamAllyResult = ra;
                        teamResultSig = sig;
                    }
                }
                catch (Exception ex)
                {
                    teamDiagJobError = ex.GetType().Name + ": " + ex.Message;
                    ConqWarnOnce("team:" + ex.GetType().Name, "Conquerors team builder failed: " + ex.Message);
                }
            }, ct);
        }

        // Allied army: the best TeamSize stacks out of what your recommended army leaves (same reserve).
        // pool order = your army [0, armyCount), allied army [armyCount, armyCount + allyCount), reserve.
        // Members are mapped back to pool (= teamCards) indices; current value = the allied army as it is.
        private static ConqTeamResult BuildAllyTeam(ConqRosterStack[] pool, ConqTeamResult mine, int armyCount, int allyCount, CancellationToken ct)
        {
            var taken = new HashSet<int>(mine.Members);
            var allyNow = Enumerable.Range(armyCount, allyCount).ToList();
            // Allied cards your army doesn't take go first (Build treats the leading entries as "current").
            var map = allyNow.Where(i => !taken.Contains(i))
                .Concat(Enumerable.Range(0, pool.Length).Where(i => !taken.Contains(i) && (i < armyCount || i >= armyCount + allyCount)))
                .ToArray();
            if (map.Length == 0)
                return null;
            var sub = map.Select(i => pool[i]).ToArray();
            int lead = allyNow.Count(i => !taken.Contains(i));
            var ra = ConqTeamBuilder.Build(sub, lead, TeamSize, Array.Empty<(ConqTroop, int)>(), ct);
            ra.Members = ra.Members.Select(k => map[k]).ToArray();
            int cols = ConqTuning.TeamCols;
            ra.CurrentValue = allyNow.Count > 0 ? ConqTeamBuilder.BestLayout(allyNow.Select(i => pool[i]).ToArray(), cols, out _) : 0;
            ra.CurrentPower = allyNow.Sum(i => pool[i].TotalPower);
            return ra;
        }

        private ConqTeamResult TeamCurrentResult()
        {
            lock (teamLock)
                return teamResult != null && teamResultSig == teamJobSig ? teamResult : null;
        }

        private ConqTeamResult TeamAllyResult()
        {
            lock (teamLock)
                return teamResult != null && teamResultSig == teamJobSig ? teamAllyResult : null;
        }

        // True while the Conquerors army window is open. Per frame it is one visibility read of the
        // cached GameUi child (the window is a persistent child that is only shown/hidden); the
        // shape search runs at most once a second until the window has been seen once.
        private long armyOpenNextFind;

        private bool ArmyWindowOpen()
        {
            var gameUi = Core.States.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
            if (gameUi == IntPtr.Zero)
                return false;
            var root = Read<UiElement>(gameUi);
            int n = root.Length;
            if (n < 1 || n > 1000)
                return false;
            if (teamWindowIndex >= 0 && teamWindowIndex < n)
                return Read<UiElement>(root.GetChildAddress(teamWindowIndex)).IsVisible;
            long now = Stopwatch.GetTimestamp();
            if (now < armyOpenNextFind || !ConqEnsureData())
                return false;
            armyOpenNextFind = now + Stopwatch.Frequency;
            for (int i = 0; i < n; i++)
            {
                var c = root.GetChildAddress(i);
                if (c != IntPtr.Zero && Read<UiElement>(c).IsVisible && TeamLooksLikeWindow(c, out _, out _, out _, out _))
                {
                    teamWindowIndex = i;
                    return true;
                }
            }
            return false;
        }

        // Called early in DrawUIInner, independent of the atlas.
        private void DrawConquerorsTeam()
        {
            try
            {
                if (!Settings.ConquerorsTeam || !ConqPlannerAllowed() || ConqInBattleArea())
                {
                    teamWindowVisible = false;
                    return;
                }
                TeamPoll();
                TeamEnsureJob();
                if (teamWindowVisible)
                    DrawTeamMarks();
            }
            catch (Exception ex)
            {
                teamDiagJobError = "draw: " + ex.GetType().Name + ": " + ex.Message;
                ConqWarnOnce("teamdraw:" + ex.GetType().Name, "Conquerors team draw failed: " + ex.Message);
            }
        }

        private static readonly Vector4 TeamTakeColor = new(0.30f, 0.85f, 0.35f, 1f);
        private static readonly Vector4 TeamDropColor = new(0.90f, 0.30f, 0.30f, 1f);

        private static readonly Vector4 TeamAllyColor = new(0.35f, 0.70f, 1.00f, 1f);

        private void DrawTeamMarks()
        {
            var r = TeamCurrentResult();
            var cards = teamCards;
            if (r == null || cards == null)
                return;
            var ra = teamHasAlly ? TeamAllyResult() : null;
            frameBaseCache.Clear();
            parentOffsetCache.Clear();
            var fg = ImGui.GetForegroundDrawList();
            // Target army per card: 1 = yours, 2 = allied, 0 = reserve.
            var target = new int[cards.Count];
            foreach (int i in r.Members) if (i >= 0 && i < target.Length) target[i] = 1;
            if (ra != null)
                foreach (int i in ra.Members) if (i >= 0 && i < target.Length && target[i] == 0) target[i] = 2;
            bool clip = TeamElementRect(teamReserveView, out var vPos, out var vSize);
            var nfi = new NumberFormatInfo { NumberGroupSeparator = " " };
            var takeNo = new int[3];
            var dropNo = new int[3];
            var takeText = new[] { new List<string>(), new List<string>(), new List<string>() };
            for (int i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                int tgt = target[i];
                // Allied recommendation not ready / no ally: leave allied cards unmarked.
                if (c.Army == 2 && ra == null)
                    continue;
                if (c.Army == tgt)
                    continue;   // card already where it belongs: no mark
                bool take = tgt != 0;
                int no = take ? ++takeNo[tgt] : 0;
                if (!take)
                    dropNo[c.Army]++;
                string where = string.Empty;
                bool visible = TeamElementRect(c.Address, out var pos, out var size);
                if (visible && c.Army == 0 && clip)
                {
                    float cy = pos.Y + size.Y * 0.5f;
                    if (cy < vPos.Y) { visible = false; where = " (" + this.L("atlas.team_scroll_up", "scroll up") + ")"; }
                    else if (cy > vPos.Y + vSize.Y) { visible = false; where = " (" + this.L("atlas.team_scroll_down", "scroll down") + ")"; }
                }
                if (take)
                    takeText[tgt].Add(no.ToString(CultureInfo.InvariantCulture) + ". " + RecruitTroopName(c.T) + " ×"
                        + c.Count.ToString("#,0", nfi) + where);
                if (!visible)
                    continue;
                var col = !take ? TeamDropColor : tgt == 2 ? TeamAllyColor : TeamTakeColor;
                fg.AddRect(pos, pos + size, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.8f)), 3f, ImDrawFlags.None, 5f);
                fg.AddRect(pos, pos + size, ImGui.GetColorU32(col), 3f, ImDrawFlags.None, 3f);
                var center = pos + new Vector2(size.X - 12f, 12f);
                if (take)
                    DrawConqBadge(fg, center, no, col, false);
                else
                {
                    var s = new Vector2(6f, 6f);
                    fg.AddCircleFilled(center, 10f, ImGui.GetColorU32(col), 20);
                    fg.AddLine(center - s, center + s, 0xFFFFFFFFu, 2.5f);
                    fg.AddLine(center + new Vector2(-6f, 6f), center + new Vector2(6f, -6f), 0xFFFFFFFFu, 2.5f);
                }
            }

            // Summary under the army panel(s): power and team value now -> recommended, and what to take.
            if (!TeamElementRect(teamArmyPanel, out var ap, out var asz))
                return;
            var lines = new List<(string Text, uint Color)>();
            bool allBest = true;
            void Section(string header, ConqTeamResult res, int army, Vector4 takeCol)
            {
                if (header != null)
                    lines.Add((header, ImGui.GetColorU32(takeCol)));
                if (takeNo[army] == 0 && dropNo[army] == 0)
                {
                    lines.Add((this.L("atlas.team_best", "Army is already the best composition"), 0xFFFFFFFFu));
                    return;
                }
                allBest = false;
                double pct = res.CurrentValue > 0 ? (res.Value / res.CurrentValue - 1.0) * 100.0 : 0;
                lines.Add((string.Format(CultureInfo.InvariantCulture, "{0}: {1} -> {2}   {3}: +{4:0}%",
                    this.L("atlas.team_power", "Power"), res.CurrentPower.ToString("#,0", nfi), res.Power.ToString("#,0", nfi),
                    this.L("atlas.team_value", "Team strength"), pct), 0xFFFFFFFFu));
                if (takeText[army].Count > 0)
                    lines.Add((this.L("atlas.team_take", "Take from reserve") + ": " + string.Join(", ", takeText[army]), ImGui.GetColorU32(takeCol)));
            }
            bool showAlly = ra != null;
            Section(showAlly ? this.L("atlas.team_yours", "Your army") : null, r, 1, TeamTakeColor);
            if (showAlly)
                Section(this.L("atlas.team_ally", "Allied army"), ra, 2, TeamAllyColor);
            float lh = ImGui.GetTextLineHeightWithSpacing();
            float w = 0;
            foreach (var l in lines)
                w = MathF.Max(w, ImGui.CalcTextSize(l.Text).X);
            var tp = new Vector2(ap.X + 6f, ap.Y + asz.Y + 6f);
            var box1 = tp + new Vector2(w, lh * lines.Count - (lh - ImGui.GetTextLineHeight()));
            fg.AddRectFilled(tp - new Vector2(8f, 4f), box1 + new Vector2(8f, 4f), ImGui.GetColorU32(new Vector4(0.05f, 0.05f, 0.06f, 0.92f)), 5f);
            fg.AddRect(tp - new Vector2(8f, 4f), box1 + new Vector2(8f, 4f),
                ImGui.GetColorU32(allBest ? TeamTakeColor : new Vector4(1f, 0.8f, 0.3f, 1f)), 5f);
            for (int k = 0; k < lines.Count; k++)
                fg.AddText(tp + new Vector2(0f, lh * k), lines[k].Color, lines[k].Text);
        }

        // Recruit table support: gain of an open outpost's offer for the recommended team (null = none/unknown).
        private (double GainPct, string Replaces)? TeamRecruitGain(ConqTroop t, int units)
        {
            if (t == null || units <= 0)
                return null;
            var r = TeamCurrentResult();
            var cards = teamCards;
            if (r == null || cards == null || r.Value <= 0 || !r.Recruit.TryGetValue((t.Row, units), out var g) || g.Gain <= 1e-6)
                return null;
            string rep = g.Replaces >= 0 && g.Replaces < cards.Count
                ? RecruitTroopName(cards[g.Replaces].T) + " ×" + cards[g.Replaces].Count.ToString(CultureInfo.InvariantCulture)
                : null;
            return (g.Gain / r.Value * 100.0, rep);
        }
    }
}
