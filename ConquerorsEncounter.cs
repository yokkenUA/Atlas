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

    internal sealed class ConqCounterResult
    {
        public int[] Members = Array.Empty<int>();      // pool indices of the counter-pick army
        public int[] Marks = Array.Empty<int>();        // pool indices the army window aims at (current army when it is kept)
        public ConqStackAt[] Layout = Array.Empty<ConqStackAt>();
        public long Power;                               // sum of count x power of Members
        public ConqSimResult Sim;
        public bool Found;                               // a composition wins with the safety margin
        public bool CurrentFits;                         // the army as it stands wins and reaches Required
        public bool KeepCurrent;                         // the current army is light enough: no change advised
        public long CurrentPower;
        public ConqSimResult CurrentSim;
        public bool Done;                                // false = only the current-army verdict is filled
        public double Ms;

        public ConqCounterResult Snapshot() => (ConqCounterResult)MemberwiseClone();
    }

    // Counter-pick search (pure logic): the lightest army that still wins against the enemy with a
    // safety margin and reaches Required. Limits: 4 columns, no siege slot (the atlas battle's siege
    // cell is not known before entering).
    internal static class ConqCounterPick
    {
        public const int BudgetMs = 2000;
        public const int MaxStacks = 8;
        // Any extra power raises the next battlefields (average of the last 5 entries), so a fitting army is
        // kept only when it is not heavier than the lightest winner.
        public const double KeepTolerance = 1.0;

        public static ConqStackAt[] ScaleEnemy(ConqStackAt[] enemy, double margin)
        {
            var r = (ConqStackAt[])enemy.Clone();
            for (int i = 0; i < r.Length; i++)
                r[i].Count = (int)Math.Ceiling(r[i].Count * (1.0 + margin) - 1e-9);
            return r;
        }

        // Greedy layout only (NeverRemoved first into row 1, then by power into the preferred slot).
        public static ConqStackAt[] QuickLayout(ConqRosterStack[] pool, IReadOnlyList<int> members, int cols) =>
            ConqTeamBuilder.QuickLayout(members.Select(i => pool[i]).ToArray(), cols);

        private static long PowerOf(ConqRosterStack[] pool, IEnumerable<int> members) => members.Sum(i => pool[i].TotalPower);

        private static bool Wins(ConqRosterStack[] pool, IReadOnlyList<int> members, ConqStackAt[] es, long required, int cols)
        {
            if (members.Count == 0 || PowerOf(pool, members) < required)
                return false;
            return ConqModel.Simulate(QuickLayout(pool, members, cols), es, cols, null).Win;
        }

        // Final placement of a member set: the enemy-aware planner; when it loses but the greedy or the
        // team-builder layout wins, that win is kept.
        private static void Finish(ConqRosterStack[] pool, IReadOnlyList<int> members, ConqStackAt[] es, int cols,
            CancellationToken ct, out ConqStackAt[] layout, out ConqSimResult sim)
        {
            var stacks = members.Select(i => pool[i]).ToArray();
            var plan = ConqPlanner.Plan(stacks, es, cols, -1, ct);
            layout = plan.Placement.ToArray();
            sim = plan.Sim;
            if (sim.Win)
                return;
            var ql = ConqTeamBuilder.QuickLayout(stacks, cols);
            var qs = ConqModel.Simulate(ql, es, cols, null);
            if (qs.Win) { layout = ql; sim = qs; return; }
            ConqTeamBuilder.BestLayout(stacks, cols, out var bl);
            var bs = ConqModel.Simulate(bl, es, cols, null);
            if (bs.Win) { layout = bl; sim = bs; }
        }

        // armyCount = leading pool entries that are the current army. `early` receives the current-army
        // verdict before the search starts.
        public static ConqCounterResult Run(ConqRosterStack[] pool, int armyCount, ConqStackAt[] enemy, long required,
            double margin, int cols, Action<ConqCounterResult> early, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var es = ScaleEnemy(enemy, margin);
            var res = new ConqCounterResult();
            var cur = Enumerable.Range(0, Math.Clamp(armyCount, 0, Math.Min(pool.Length, MaxStacks))).ToList();
            res.CurrentPower = PowerOf(pool, cur);
            if (cur.Count > 0)
            {
                ConqTeamBuilder.BestLayout(cur.Select(i => pool[i]).ToArray(), cols, out var cl);
                res.CurrentSim = ConqModel.Simulate(cl, es, cols, null);
                res.CurrentFits = res.CurrentSim.Win && res.CurrentPower >= required;
            }
            res.Members = cur.ToArray();
            res.Marks = res.Members;
            res.Power = res.CurrentPower;
            early?.Invoke(res.Snapshot());

            var forced = Enumerable.Range(0, pool.Length).Where(i => pool[i].T.NeverRemoved)
                .OrderByDescending(i => pool[i].TotalPower).Take(MaxStacks).ToList();
            List<int> members;
            bool ok;
            if (res.CurrentFits)
            {
                members = new List<int>(cur);
                ok = true;
                // NeverRemoved stacks waiting in reserve replace the weakest other members when that still wins.
                var missing = forced.Where(i => !cur.Contains(i)).ToList();
                if (missing.Count > 0)
                {
                    var aug = new List<int>(cur);
                    foreach (int m in missing)
                    {
                        if (aug.Count < MaxStacks) { aug.Add(m); continue; }
                        int victim = aug.Where(i => !forced.Contains(i)).OrderBy(i => pool[i].TotalPower).DefaultIfEmpty(-1).First();
                        if (victim < 0) break;
                        aug[aug.IndexOf(victim)] = m;
                    }
                    if (Wins(pool, aug, es, required, cols))
                        members = aug;
                }
            }
            else
            {
                members = forced.Concat(Enumerable.Range(0, pool.Length).Where(i => !pool[i].T.NeverRemoved)
                    .OrderByDescending(i => pool[i].TotalPower)).Take(MaxStacks).ToList();
                ok = Wins(pool, members, es, required, cols);
                if (!ok && members.Count > 0 && PowerOf(pool, members) >= required)
                {
                    Finish(pool, members, es, cols, ct, out _, out var s0);
                    ok = s0.Win;
                }
            }

            if (ok)
            {
                // First-improvement hill-climb: drop a member, else swap one for a lighter non-member.
                bool moved = true;
                while (moved && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < BudgetMs)
                {
                    moved = false;
                    foreach (int m in members.Where(i => !forced.Contains(i)).OrderByDescending(i => pool[i].TotalPower).ToList())
                    {
                        if (ct.IsCancellationRequested || sw.ElapsedMilliseconds >= BudgetMs) break;
                        var without = members.Where(i => i != m).ToList();
                        if (Wins(pool, without, es, required, cols)) { members = without; moved = true; break; }
                    }
                    if (moved) continue;
                    foreach (int m in members.Where(i => !forced.Contains(i)).OrderByDescending(i => pool[i].TotalPower).ToList())
                    {
                        var lighter = Enumerable.Range(0, pool.Length)
                            .Where(i => !members.Contains(i) && !pool[i].T.NeverRemoved && pool[i].TotalPower < pool[m].TotalPower)
                            .OrderBy(i => pool[i].TotalPower).ToList();
                        foreach (int c in lighter)
                        {
                            if (ct.IsCancellationRequested || sw.ElapsedMilliseconds >= BudgetMs) break;
                            var swapped = members.Select(i => i == m ? c : i).ToList();
                            if (Wins(pool, swapped, es, required, cols)) { members = swapped; moved = true; break; }
                        }
                        if (moved || ct.IsCancellationRequested || sw.ElapsedMilliseconds >= BudgetMs) break;
                    }
                }
            }

            res.Members = members.ToArray();
            res.Power = PowerOf(pool, members);
            res.Found = ok;
            if (members.Count > 0)
            {
                Finish(pool, members, es, cols, ct, out var layout, out var sim);
                res.Layout = layout;
                res.Sim = sim;
            }
            res.KeepCurrent = ok && res.CurrentFits && res.CurrentPower <= res.Power * KeepTolerance
                && forced.All(cur.Contains);
            res.Marks = res.KeepCurrent ? cur.ToArray() : res.Members;
            res.Done = true;
            res.Ms = sw.Elapsed.TotalMilliseconds;
            return res;
        }
    }

    // Atlas attack window (Conquerors encounter, live 1.0.1 2026-12-26: GameUi[23][20][1]): zone name,
    // Enemy Power / Required texts, 8 enemy slot cards. The notice next to it tells whether the army
    // fits; the army window follows the counter-pick for the last encounter read.
    public sealed partial class Atlas
    {
        private sealed class ConqEncounter
        {
            public string Zone;
            public long EnemyPower, Required;
            public ConqStackAt[] Enemy = Array.Empty<ConqStackAt>();
            public int[] Slots = Array.Empty<int>();   // window slot index of each Enemy entry
            public DateTime ReadAt;
            public string Sig;
        }

        // Window slot i -> model cell. Assumption (verified by encMapLog): slots 0..3 = screen top row
        // (back, row 0), 4..7 = bottom row (front, row 1); model col 0 = rightmost on screen.
        private static readonly int[] EncounterSlotRow = { 0, 0, 0, 0, 1, 1, 1, 1 };
        private static readonly int[] EncounterSlotCol = { 3, 2, 1, 0, 3, 2, 1, 0 };

        private const int EncounterChildMax = 64;
        private const double EncounterExpiryMinutes = 20;
        private static readonly long EncounterPollTicks = Stopwatch.Frequency / 4;

        private ConqEncounter conqEncounter, conqEncounterConsumed;
        private int encA = -1, encB = -1, encC = -1;          // cached path GameUi[a][b][c]
        private IntPtr encW, encMid, encX;
        // Army bar under an OPENED attack window (GameUi[a][bar][3]: [0] army button, [1] 8 army cards,
        // live 1.0: [23][16][3]). Hover tooltips show the window without it: no encounter is stored then.
        private int encBarB = -1;
        private IntPtr encBar, encBarButton;
        // Counter-pick (lightest winning army vs an atlas battle) is switched off for the release until the
        // battle model is calibrated (it advised a losing army live, 2026-12-27). Flip to re-enable.
        private const bool CounterPickFeature = false;
        private bool CounterPickOn => CounterPickFeature && Settings.ConquerorsCounterPick;
        private bool teamReserveKnown;                         // the castle army window was read this session
        // Attack preparation: the army window opened within EncPrepTicks after an opened attack window was seen
        // (the attack window may close when the army window opens, or stay under it). Held while it stays open.
        private long encOpenedAt;
        private bool cpPrep, teamWasVisible;
        private static readonly long EncPrepTicks = Stopwatch.Frequency * 3;
        private long encNextPoll, encNextFind;
        private bool encWindowVisible;
        private string encWindowPath = "none", encFail = "never polled", encLastRead = "-";
        private bool encInBattle;
        private string encBattleKey;
        private readonly List<string> encMapLog = new();
        private string encMapLoggedKey;

        // Counter-pick job state (published under cpLock; results are valid for cpResultSig only).
        private readonly object cpLock = new();
        private ConqCounterResult cpResult;
        private ConqTeamResult[] cpAlly;
        private string cpResultSig, cpJobSig, cpWantSig;
        private long cpWantSince;
        private CancellationTokenSource cpCts;
        private volatile string cpJobError;

        // Called every frame (after the army window code), independent of the atlas.
        private void DrawConquerorsEncounter()
        {
            try
            {
                if (!CounterPickOn || ConqPluginIsEnabled())
                {
                    encWindowVisible = false;
                    return;
                }
                if (ConqInBattleArea())
                {
                    EncounterBattleEntered();
                    encWindowVisible = false;
                    return;
                }
                encInBattle = false;
                if (!ConqEnsureData())
                    return;
                EncounterPoll();
                if (encWindowVisible)
                    encOpenedAt = Stopwatch.GetTimestamp();
                if (encWindowVisible && !teamWindowVisible)   // the army window covers the notice
                    DrawEncounterNotice();
            }
            catch (Exception ex)
            {
                cpJobError = "draw: " + ex.GetType().Name + ": " + ex.Message;
                ConqWarnOnce("encdraw:" + ex.GetType().Name, "Conquerors counter-pick draw failed: " + ex.Message);
            }
        }

        // The encounter is consumed by entering a battle; the army snapshot is then stale.
        private void EncounterBattleEntered()
        {
            string key = Core.States.InGameStateObject.CurrentAreaInstance.AreaHash;
            bool entered = !encInBattle || (!string.IsNullOrEmpty(key) && key != encBattleKey);
            encInBattle = true;
            if (!entered)
                return;
            encBattleKey = key;
            if (conqEncounter != null)
            {
                // Army power at entry (current army as last read from the atlas army bar / castle window).
                var cards = teamCards;
                if (cards != null && teamArmyCount > 0)
                {
                    long p = cards.Take(teamArmyCount).Sum(c => (long)c.Count * c.T.Power);
                    var hist = BattlePowerHistory(true);
                    hist.Add(p);
                    while (hist.Count > 5)
                        hist.RemoveAt(0);
                }
                conqEncounterConsumed = conqEncounter;
                conqEncounter = null;
            }
            teamCardsStale = true;
            cpCts?.Cancel();
            lock (cpLock)
            {
                cpResult = null;
                cpAlly = null;
                cpResultSig = null;
            }
            cpJobSig = cpWantSig = null;
        }

        private List<long> BattlePowerHistory(bool create)
        {
            string league = memCharacter.Length > 0 ? memCharacter : ReadLeagueName() ?? string.Empty;
            if (league.Length == 0)
                league = "?";
            Settings.ConquerorsBattlePowers ??= new();
            if (!Settings.ConquerorsBattlePowers.TryGetValue(league, out var list))
            {
                list = new List<long>();
                if (create)
                    Settings.ConquerorsBattlePowers[league] = list;
            }
            return list;
        }

        // Average of the last 5 entries if the next one had `power` (the oldest of 5 drops out).
        private static long NextLevel(List<long> hist, long power)
        {
            var l = hist.Skip(Math.Max(0, hist.Count - 4)).Append(power).ToList();
            return (long)Math.Round(l.Average());
        }

        private ConqEncounter EncounterActive()
        {
            var e = conqEncounter;
            if (e != null && (DateTime.UtcNow - e.ReadAt).TotalMinutes > EncounterExpiryMinutes)
            {
                conqEncounter = null;
                return null;
            }
            return e;
        }

        private static bool EncIsVisible(IntPtr a) => a != IntPtr.Zero && Read<UiElement>(a).IsVisible;

        // Opened (clicked) attack window = it has the map-device block [27] (slots + Attack button); the
        // hover tooltip is the same window without it (27 children, live 1.0). The army bar under the
        // atlas is shown in both cases, so it cannot tell them apart.
        private bool EncOpened(IntPtr x) =>
            x != IntPtr.Zero && Read<UiElement>(x).Length > 27 && EncIsVisible(ConqWalk(x, 27));

        // Cached path: per frame a visibility read of the three elements; every 250 ms the shape is
        // re-read. Not found: a shape search over GameUi[a][b][c] once a second.
        private void EncounterPoll()
        {
            var gameUi = Core.States.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
            if (gameUi == IntPtr.Zero)
            {
                encWindowVisible = false;
                encFail = "GameUi address is 0";
                return;
            }
            long now = Stopwatch.GetTimestamp();
            if (encA >= 0 && now < encNextPoll)
            {
                encWindowVisible = EncIsVisible(encW) && EncIsVisible(encMid) && EncIsVisible(encX) && EncIsVisible(ConqWalk(encX, 25))
                    && EncOpened(encX);
                return;
            }
            var root = Read<UiElement>(gameUi);
            int n = root.Length;
            if (n < 1 || n > 1000)
            {
                encWindowVisible = false;
                encFail = "GameUi child count out of range: " + n;
                return;
            }
            // Cached window first. Several instances of the window exist (live 1.0: [23][20][1] and
            // [23][21][1]); a hidden / hover / non-battle cached one falls through to the search.
            string why = null;
            if (encA >= 0)
            {
                encNextPoll = now + EncounterPollTicks;
                var w = encA < n ? root.GetChildAddress(encA) : IntPtr.Zero;
                var b = ConqWalk(w, encB);
                var x = ConqWalk(b, encC);
                encWindowVisible = false;
                if (x == IntPtr.Zero)
                    encA = -1;   // index reused
                else if (!(EncIsVisible(w) && EncIsVisible(b) && EncIsVisible(x)))
                    why = null;
                else if (!EncIsVisible(ConqWalk(x, 25)))
                    why = "not a battle map (enemy block [25] hidden)";
                else if (!EncOpened(x))
                    why = "attack window shown on hover (not opened)";
                else if (EncRead(x, out var enc))
                {
                    encW = w; encMid = b; encX = x;
                    encWindowVisible = true;
                    if (!teamWindowVisible)   // castle army window open: it is the fresher source
                        EncBarRead();
                    EncStore(enc);
                    return;
                }
            }

            if (now < encNextFind)
            {
                encWindowVisible = false;
                if (why != null)
                    encFail = why;
                return;
            }
            encNextFind = now + Stopwatch.Frequency;
            encWindowVisible = false;
            int visible = 0;
            for (int a = 0; a < n; a++)
            {
                var w = root.GetChildAddress(a);
                if (w == IntPtr.Zero)
                    continue;
                var we = Read<UiElement>(w);
                if (!we.IsVisible || we.Length < 1 || we.Length > EncounterChildMax)
                    continue;
                visible++;
                for (int b = 0; b < we.Length; b++)
                {
                    var ba = we.GetChildAddress(b);
                    if (ba == IntPtr.Zero)
                        continue;
                    var be = Read<UiElement>(ba);
                    if (!be.IsVisible || be.Length < 1 || be.Length > EncounterChildMax)
                        continue;
                    for (int c = 0; c < be.Length; c++)
                    {
                        var xa = be.GetChildAddress(c);
                        if (xa == IntPtr.Zero)
                            continue;
                        var xe = Read<UiElement>(xa);
                        if (!xe.IsVisible || xe.Length < 26 || xe.Length > EncounterChildMax)
                            continue;
                        if (!EncRead(xa, out var enc))
                            continue;
                        if (!EncOpened(xa))
                        {
                            why = "attack window shown on hover (not opened)";
                            continue;   // keep looking: another instance may be the opened one
                        }
                        encA = a; encB = b; encC = c;
                        encW = w; encMid = ba; encX = xa;
                        encNextPoll = now + EncounterPollTicks;
                        encWindowVisible = true;
                        encWindowPath = string.Format(CultureInfo.InvariantCulture, "GameUi[{0}][{1}][{2}]", a, b, c);
                        if (!teamWindowVisible)
                            EncBarRead();
                        EncStore(enc);
                        return;
                    }
                }
            }
            if (why != null)
            {
                encFail = why;
                return;
            }
            encFail = "attack window not found: " + visible + "/" + n + " GameUi children visible";
        }

        // Finds the army bar next to the attack window (sibling under GameUi[a]) and refreshes the current
        // army from its cards; reserve and allied armies stay from the last castle snapshot.
        private bool EncBarRead()
        {
            encBar = encBarButton = IntPtr.Zero;
            if (encW == IntPtr.Zero)
                return false;
            var we = Read<UiElement>(encW);
            IntPtr cardsAddr = IntPtr.Zero;
            for (int pass = 0; pass < 2 && cardsAddr == IntPtr.Zero; pass++)
            {
                for (int k = 0; k < we.Length && k < EncounterChildMax; k++)
                {
                    int b = pass == 0 ? encBarB : k;
                    if (b < 0 || b >= we.Length)
                        break;
                    var bar = ConqWalk(we.GetChildAddress(b), 3);
                    var btn = ConqWalk(bar, 0);
                    var cards = ConqWalk(bar, 1);
                    if (EncIsVisible(bar) && EncIsVisible(btn) && cards != IntPtr.Zero && Read<UiElement>(cards).Length == TeamSize
                        && EncIsVisible(cards) && TeamReadCard(Read<UiElement>(cards).GetChildAddress(0), 1) != null)
                    {
                        encBarB = b;
                        encBar = bar;
                        encBarButton = btn;
                        cardsAddr = cards;
                        break;
                    }
                    if (pass == 0)
                        break;
                }
            }
            if (cardsAddr == IntPtr.Zero)
            {
                encFail = "army bar not found under the atlas (current army not refreshed)";
                return false;
            }
            var ce = Read<UiElement>(cardsAddr);
            var army = new List<TeamCard>(TeamSize);
            for (int i = 0; i < ce.Length && i < TeamSize; i++)
                if (TeamReadCard(ce.GetChildAddress(i), 1) is { } c)
                    army.Add(c);
            var rest = teamCards?.Where(c => c.Army != 1).ToList() ?? new List<TeamCard>();
            var merged = army.Concat(rest).ToList();
            int allies = teamCards == null ? 0 : teamAllyCounts.Length;
            string sig = "A" + allies.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(",", merged.Select(c => c.Army + "" + c.T.Row + ":" + c.Count));
            // Always take the bar cards: with an unchanged sig the old entries would still point at the
            // (closed) castle window's cards and marks would be drawn there.
            teamCards = merged;
            teamArmyCount = army.Count;
            teamPoolSig = sig;
            teamCardsStale = false;
            return true;
        }

        private void EncStore(ConqEncounter enc)
        {
            var cur = conqEncounter;
            if (cur != null && cur.Sig == enc.Sig)
            {
                cur.ReadAt = enc.ReadAt;
                cur.EnemyPower = enc.EnemyPower;
                cur.Required = enc.Required;
            }
            else
                conqEncounter = enc;
            encFail = null;
            encLastRead = string.Format(CultureInfo.InvariantCulture, "{0:HH:mm:ss} {1}: enemy power {2}, required {3}, {4} stacks",
                DateTime.Now, enc.Zone, enc.EnemyPower, enc.Required, enc.Enemy.Length);
        }

        // Digits only: handles NBSP / narrow NBSP / comma / dot / space grouping.
        private static bool EncParseNumber(IntPtr textElement, out long value)
        {
            value = 0;
            if (textElement == IntPtr.Zero)
                return false;
            var text = ReadGameWString(IntPtr.Add(textElement, TextElementTextOffset));
            var digits = new string(text.Where(char.IsDigit).ToArray());
            return digits.Length > 0 && digits.Length < 16 && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        // Reads and validates the window shape at x: 8 enemy slot cards, a Required number.
        private bool EncRead(IntPtr x, out ConqEncounter enc)
        {
            enc = null;
            // Ordinary maps use the same window with the army block [25] hidden (its cards keep the
            // last battle's data): only a visible block is an encounter.
            if (!EncIsVisible(ConqWalk(x, 25)))
            {
                encFail = "not a battle map (enemy block [25] hidden)";
                return false;
            }
            var cards = ConqWalk(x, 25, 2, 0);
            if (cards == IntPtr.Zero)
            {
                encFail = "no enemy card node at [25][2][0]";
                return false;
            }
            var ce = Read<UiElement>(cards);
            if (ce.Length != 8)
            {
                encFail = "enemy card node has " + ce.Length + " children";
                return false;
            }
            var list = new List<ConqStackAt>();
            var slots = new List<int>();
            for (int i = 0; i < 8; i++)
            {
                var portrait = ConqWalk(ce.GetChildAddress(i), 0);
                if (portrait == IntPtr.Zero)
                    continue;
                var data = IntPtr.Add(portrait, ConqPortraitDataOffset);
                var rowPtr = Read<IntPtr>(data);
                int count = Read<int>(IntPtr.Add(data, 0x10));
                if (rowPtr == IntPtr.Zero || count < 1 || count > 1000000)
                    continue;
                var idPtr = Read<IntPtr>(rowPtr);
                var id = idPtr == IntPtr.Zero ? string.Empty : ReadWideString(idPtr, 128);
                if (string.IsNullOrEmpty(id) || !conqById.TryGetValue(id, out var t))
                {
                    ConqNoteUnknownId(id, "encounter");
                    continue;
                }
                list.Add(new ConqStackAt { T = t, Count = count, Row = EncounterSlotRow[i], Col = EncounterSlotCol[i] });
                slots.Add(i);
            }
            if (list.Count == 0)
            {
                encFail = "no known enemy troop in the 8 slots";
                return false;
            }
            EncParseNumber(ConqWalk(x, 25, 1, 0, 0, 2), out long power);
            // Required items [25][3][2][k] = {icon, number}: army power alone, or Supplies first and army
            // power after it (live 1.0). Army power = the item closest to 2/3 of Enemy Power (observed
            // Required = floor(2/3 Enemy Power)); without Enemy Power the last item.
            long required = 0;
            var reqList = ConqWalk(x, 25, 3, 2);
            int reqN = reqList == IntPtr.Zero ? 0 : Math.Min(Read<UiElement>(reqList).Length, 8);
            double want = power * 2.0 / 3.0;
            for (int k = 0; k < reqN; k++)
            {
                var item = ConqWalk(reqList, k);
                if (!EncIsVisible(item) || !EncParseNumber(ConqWalk(item, 1), out long v) || v <= 0)
                    continue;
                if (required == 0 || power <= 0 || Math.Abs(v - want) <= Math.Abs(required - want))
                    required = v;
            }
            if (required <= 0)
            {
                encFail = "no Required number under [25][3][2]";
                return false;
            }
            var zoneEl = ConqWalk(x, 0);
            var zone = zoneEl == IntPtr.Zero ? string.Empty : ReadGameWString(IntPtr.Add(zoneEl, TextElementTextOffset)).Trim();
            if (zone.Length == 0 || zone.Length > 80)
                zone = "?";
            var sig = zone + "|" + string.Join(",", list.Select(s => s.Row.ToString(CultureInfo.InvariantCulture) + "." + s.Col.ToString(CultureInfo.InvariantCulture)
                + ":" + s.T.Id + ":" + s.Count.ToString(CultureInfo.InvariantCulture)).OrderBy(s => s, StringComparer.Ordinal));
            enc = new ConqEncounter
            {
                Zone = zone, EnemyPower = power, Required = required, Enemy = list.ToArray(), Slots = slots.ToArray(),
                ReadAt = DateTime.UtcNow, Sig = sig,
            };
            return true;
        }

        // Signature of everything the counter-pick depends on; null = nothing to compute.
        private string EncounterWantSig(out ConqEncounter enc)
        {
            enc = EncounterActive();
            var cards = teamCards;
            if (enc == null || cards == null || cards.Count == 0)
                return null;
            return enc.Sig + "|" + teamPoolSig + "|" + Math.Clamp(Settings.ConquerorsCounterMarginPct, 0, 50).ToString(CultureInfo.InvariantCulture);
        }

        // Starts the search once the inputs have been unchanged for 750 ms; stale results are dropped.
        private void EncounterEnsureCounter()
        {
            string want = EncounterWantSig(out var enc);
            if (want == null)
                return;
            long now = Stopwatch.GetTimestamp();
            if (want != cpWantSig)
            {
                cpWantSig = want;
                cpWantSince = now;
            }
            if (want == cpJobSig || now - cpWantSince < Stopwatch.Frequency * 3 / 4)
                return;
            cpJobSig = want;
            cpCts?.Cancel();
            cpCts?.Dispose();
            cpCts = CancellationTokenSource.CreateLinkedTokenSource(DisableToken);
            var ct = cpCts.Token;
            var pool = teamCards.Select(c => new ConqRosterStack { T = c.T, Count = c.Count }).ToArray();
            int armyCount = teamArmyCount;
            var allyCounts = teamAllyCounts;
            var enemy = enc.Enemy;
            long required = enc.Required;
            double margin = Math.Clamp(Settings.ConquerorsCounterMarginPct, 0, 50) / 100.0;
            Task.Run(() =>
            {
                try
                {
                    var res = ConqCounterPick.Run(pool, armyCount, enemy, required, margin, ConqTuning.TeamCols, early =>
                    {
                        if (ct.IsCancellationRequested)
                            return;
                        lock (cpLock)
                        {
                            cpResult = early;
                            cpAlly = null;
                            cpResultSig = want;
                        }
                    }, ct);
                    if (ct.IsCancellationRequested)
                        return;
                    // Allied armies from what the counter-pick army leaves (window order).
                    var ra = new ConqTeamResult[0];   // attack preparation: your army only (user), no allied advice
                    var taken = new HashSet<int>(res.Marks);
                    int start = armyCount;
                    for (int k = 0; k < ra.Length; k++)
                    {
                        ra[k] = BuildAllyTeam(pool, taken, start, allyCounts[k], ct);
                        if (ct.IsCancellationRequested)
                            return;
                        if (ra[k] != null)
                            taken.UnionWith(ra[k].Members);
                        start += allyCounts[k];
                    }
                    lock (cpLock)
                    {
                        cpResult = res;
                        cpAlly = ra;
                        cpResultSig = want;
                    }
                }
                catch (Exception ex)
                {
                    cpJobError = ex.GetType().Name + ": " + ex.Message;
                    ConqWarnOnce("cp:" + ex.GetType().Name, "Conquerors counter-pick failed: " + ex.Message);
                }
            }, ct);
        }

        // Result for the current inputs; includeEarly also returns the current-army-only partial.
        private ConqCounterResult EncounterResult(bool includeEarly, out ConqTeamResult[] allies, out ConqEncounter enc)
        {
            allies = null;
            string want = EncounterWantSig(out enc);
            if (want == null || !CounterPickOn)
                return null;
            lock (cpLock)
            {
                if (cpResult == null || cpResultSig != want || (!cpResult.Done && !includeEarly))
                    return null;
                allies = cpAlly;
                return cpResult;
            }
        }

        // Finished result for the army window (null while computing / no encounter / feature off).
        private ConqCounterResult EncounterCurrentResult(out ConqTeamResult[] allies, out ConqEncounter enc) =>
            EncounterResult(false, out allies, out enc);

        private static readonly Vector4 EncAmber = new(1f, 0.8f, 0.3f, 1f);

        // Splits text into lines no wider than maxW.
        private static void EncWrap(string text, float maxW, uint color, List<(string Text, uint Color)> into)
        {
            var cur = string.Empty;
            foreach (var word in text.Split(' '))
            {
                var test = cur.Length == 0 ? word : cur + " " + word;
                if (cur.Length > 0 && ImGui.CalcTextSize(test).X > maxW)
                {
                    into.Add((cur, color));
                    cur = word;
                }
                else
                    cur = test;
            }
            if (cur.Length > 0)
                into.Add((cur, color));
        }

        // "Label: a ×n, b ×n" wrapped to at most two lines, ellipsis when cut.
        private static void EncWrapList(string label, List<string> items, float maxW, uint color, List<(string Text, uint Color)> into)
        {
            if (items.Count == 0)
                return;
            var tmp = new List<(string Text, uint Color)>();
            EncWrap(label + ": " + string.Join(", ", items), maxW, color, tmp);
            if (tmp.Count > 2)
            {
                tmp.RemoveRange(2, tmp.Count - 2);
                tmp[1] = (tmp[1].Text + " …", color);
            }
            into.AddRange(tmp);
        }

        private void DrawEncounterNotice()
        {
            var enc = EncounterActive();
            if (enc == null || !TeamElementRect(encX, out var wp, out var ws))
                return;
            var cards = teamCards;
            var nfi = new NumberFormatInfo { NumberGroupSeparator = " " };
            string F(long v) => v.ToString("#,0", nfi);
            const float maxW = 400f;
            uint white = 0xFFFFFFFFu;
            uint amber = ImGui.GetColorU32(EncAmber);
            uint green = ImGui.GetColorU32(TeamTakeColor);
            uint red = ImGui.GetColorU32(TeamDropColor);
            uint dim = ImGui.GetColorU32(new Vector4(0.6f, 0.6f, 0.6f, 1f));
            var lines = new List<(string Text, uint Color)>();
            int pct = Math.Clamp(Settings.ConquerorsCounterMarginPct, 0, 50);
            string pctText = pct.ToString(CultureInfo.InvariantCulture);

            EncWrap(this.LF("atlas.cp_title", "Counter-pick: {0}", enc.Zone), maxW, amber, lines);
            long armyPower = cards == null ? -1 : cards.Take(teamArmyCount).Sum(c => (long)c.Count * c.T.Power);
            EncWrap(this.LF("atlas.cp_required_line", "Required {0} · your army {1}", F(enc.Required), armyPower < 0 ? "?" : F(armyPower)), maxW, white, lines);

            if (cards == null)
                EncWrap(this.L("atlas.cp_no_snapshot", "Open your castle army once so the counter-pick knows your troops."), maxW, amber, lines);
            else
            {
                if (!teamReserveKnown)
                    EncWrap(this.L("atlas.cp_no_reserve", "Reserve unknown: open the castle army window once so it is included."), maxW, amber, lines);
                if (teamCardsStale)
                    EncWrap(this.L("atlas.cp_stale", "Army data is from before your last battle — open the castle army window to refresh."), maxW, amber, lines);
                var done = EncounterResult(false, out _, out _);
                if (done == null)
                {
                    EncWrap(this.L("atlas.cp_calculating", "Calculating…"), maxW, white, lines);
                    var early = EncounterResult(true, out _, out _);
                    if (early != null)
                        EncWrap(early.CurrentFits
                            ? this.L("atlas.cp_now_wins", "Your current army wins in the model.")
                            : this.L("atlas.cp_now_loses", "Your current army does not win in the model."), maxW, dim, lines);
                }
                else if (done.CurrentFits)
                {
                    if (done.CurrentPower <= done.Power * ConqCounterPick.KeepTolerance)
                        EncWrap(this.L("atlas.cp_fits", "Your army fits."), maxW, green, lines);
                    else
                        EncWrap(this.LF("atlas.cp_heavier", "Your army wins, but a lighter one does too: {0} instead of {1}. Change it in the castle.",
                            F(done.Power), F(done.CurrentPower)), maxW, amber, lines);
                }
                else if (done.Found)
                {
                    var remove = new List<string>();
                    var add = new List<string>();
                    for (int i = 0; i < cards.Count && i < teamArmyCount; i++)
                        if (Array.IndexOf(done.Members, i) < 0)
                            remove.Add(RecruitTroopName(cards[i].T) + " ×" + F(cards[i].Count));
                    foreach (int i in done.Members)
                        if (i >= teamArmyCount && i < cards.Count)
                            add.Add(RecruitTroopName(cards[i].T) + " ×" + F(cards[i].Count));
                    EncWrap(this.LF("atlas.cp_change", "Change your army in the castle before attacking: remove {0}, add {1} (power {2}).",
                        remove.Count, add.Count, F(done.Power)), maxW, red, lines);
                    EncWrapList(this.L("atlas.cp_remove", "Remove"), remove, maxW, red, lines);
                    EncWrapList(this.L("atlas.cp_add", "Add"), add, maxW, green, lines);
                }
                else
                    EncWrap(this.LF("atlas.cp_none", "No composition wins against this enemy (with +{0}% safety).", pctText), maxW, red, lines);
            }
            // New battlefields = average army power of the last 5 battle entries (game rule).
            var hist = BattlePowerHistory(false);
            if (armyPower >= 0)
            {
                var fin = EncounterResult(false, out _, out _);
                if (hist.Count == 0)
                    EncWrap(this.L("atlas.cp_level_none", "Next battlefields = average army power of your last 5 battles (recorded from now on)."), maxW, dim, lines);
                else
                {
                    string lvl = this.LF("atlas.cp_level", "Next battlefields: {0} now → {1} with your army",
                        F((long)Math.Round(hist.Skip(Math.Max(0, hist.Count - 5)).Average())), F(NextLevel(hist, armyPower)));
                    if (fin != null && fin.Found && fin.Power != armyPower && !fin.KeepCurrent)
                        lvl += this.LF("atlas.cp_level_best", ", {0} with the suggested one", F(NextLevel(hist, fin.Power)));
                    EncWrap(lvl, maxW, white, lines);
                }
            }
            EncWrap(this.LF("atlas.cp_footer", "Model estimate; margin +{0}%.", pctText), maxW, dim, lines);

            float lh = ImGui.GetTextLineHeightWithSpacing();
            float w = 0f;
            foreach (var l in lines)
                w = MathF.Max(w, ImGui.CalcTextSize(l.Text).X);
            var boxSize = new Vector2(w, lh * lines.Count - (lh - ImGui.GetTextLineHeight()));
            float x = wp.X + ws.X + 14f;
            if (x + boxSize.X + 8f > ImGui.GetIO().DisplaySize.X)
                x = wp.X - 14f - boxSize.X;
            var tp = new Vector2(MathF.Max(x, 8f), wp.Y + 4f);
            // Opened window: left of the army button at the bottom ("adjust your army" sits next to it).
            if (TeamElementRect(encBarButton, out var bp, out var bs))
                tp = new Vector2(MathF.Max(bp.X - 20f - boxSize.X, 8f), bp.Y + bs.Y - boxSize.Y - 4f);
            var fg = ImGui.GetForegroundDrawList();
            var box1 = tp + boxSize;
            fg.AddRectFilled(tp - new Vector2(8f, 4f), box1 + new Vector2(8f, 4f), ImGui.GetColorU32(new Vector4(0.05f, 0.05f, 0.06f, 0.92f)), 5f);
            fg.AddRect(tp - new Vector2(8f, 4f), box1 + new Vector2(8f, 4f), amber, 5f);
            for (int k = 0; k < lines.Count; k++)
                fg.AddText(tp + new Vector2(0f, lh * k), lines[k].Color, lines[k].Text);

            // Army bar cards to remove: red frame + cross (same style as the castle army window).
            var res = EncounterResult(false, out _, out _);
            if (res != null && res.Found && !res.KeepCurrent && cards != null && encBar != IntPtr.Zero)
            {
                uint dark = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.8f));
                for (int i = 0; i < teamArmyCount && i < cards.Count; i++)
                {
                    if (Array.IndexOf(res.Members, i) >= 0 || !TeamElementRect(cards[i].Address, out var cp, out var cs))
                        continue;
                    fg.AddRect(cp, cp + cs, dark, 3f, ImDrawFlags.None, 5f);
                    fg.AddRect(cp, cp + cs, red, 3f, ImDrawFlags.None, 3f);
                    var center = cp + new Vector2(cs.X - 12f, 12f);
                    var s = new Vector2(6f, 6f);
                    fg.AddCircleFilled(center, 10f, red, 20);
                    fg.AddLine(center - s, center + s, 0xFFFFFFFFu, 2.5f);
                    fg.AddLine(center + new Vector2(-6f, 6f), center + new Vector2(6f, -6f), 0xFFFFFFFFu, 2.5f);
                }
            }
        }

        // C7: while the deployment window is open, match the consumed encounter's window slots against the
        // battle's enemy stacks (same id:count) and log which window slot each battle cell came from.
        private void EncounterMapLog(ConqBattle state)
        {
            var ce = conqEncounterConsumed;
            if (ce == null || state.Enemy.Count == 0 || !CounterPickOn)
                return;
            if ((DateTime.UtcNow - ce.ReadAt).TotalMinutes > 10)
                return;
            string key = Core.States.InGameStateObject.CurrentAreaInstance.AreaHash ?? string.Empty;
            if (key == encMapLoggedKey)
                return;
            string K(string id, int count) => id + ":" + count.ToString(CultureInfo.InvariantCulture);
            var battle = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var e in state.Enemy)
            {
                var k = K(e.Id, e.Count);
                battle[k] = battle.TryGetValue(k, out int v) ? v + 1 : 1;
            }
            var window = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var e in ce.Enemy)
            {
                var k = K(e.T.Id, e.Count);
                window[k] = window.TryGetValue(k, out int v) ? v + 1 : 1;
            }
            foreach (var kv in window)
                if (!battle.TryGetValue(kv.Key, out int have) || have < kv.Value)
                    return;   // not the same encounter
            encMapLoggedKey = key;
            encMapLog.Add(string.Format(CultureInfo.InvariantCulture, "{0:HH:mm:ss} battle {1}: encounter '{2}' ({3} window stacks, {4} battle stacks)",
                DateTime.Now, key, ce.Zone, ce.Enemy.Length, state.Enemy.Count));
            foreach (var e in state.Enemy)
            {
                var hits = new List<string>();
                for (int i = 0; i < ce.Enemy.Length; i++)
                    if (ce.Enemy[i].T.Id == e.Id && ce.Enemy[i].Count == e.Count)
                        hits.Add(string.Format(CultureInfo.InvariantCulture, "slot {0} (assumed r{1}c{2})", ce.Slots[i], ce.Enemy[i].Row, ce.Enemy[i].Col));
                encMapLog.Add(string.Format(CultureInfo.InvariantCulture, "  battle r{0}c{1} {2} x{3} <- {4}",
                    e.Row, e.Col, e.Id, e.Count, hits.Count > 0 ? string.Join(", ", hits) : "no window slot"));
            }
            if (encMapLog.Count > 64)
                encMapLog.RemoveRange(0, encMapLog.Count - 64);
        }
    }
}
