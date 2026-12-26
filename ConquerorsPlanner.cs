namespace Atlas
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Threading;

    internal sealed class ConqRosterStack
    {
        public ConqTroop T;
        public int Count;
        public long TotalPower => (long)Count * T.Power;
    }

    internal sealed class ConqPlanResult
    {
        public List<ConqStackAt> Placement = new();   // suggested own placement (unused stacks absent)
        public ConqSimResult Sim;
        public int Passes;                            // hill-climb sweeps
        public int Evaluations;                       // Simulate calls
        public double Ms;
    }

    // Assignment search: greedy start by preferred location, then swap/replace hill-climbing on the model.
    // Pure logic (no game reads, no ImGui): runs on a worker task over an immutable snapshot.
    internal static class ConqPlanner
    {
        public const int BudgetMs = 150;

        private static bool IsSide(int col, int cols) => col == 0 || col == cols - 1;

        private const int Blocked = -2;   // slot reserved by the game (siege weapon), never planned

        // NeverRemoved stacks stand in row 1 (front); row 0 only when every other row-1 slot is theirs
        // or reserved.
        private static bool NrRowOk(ConqRosterStack[] roster, int[] cell, int cols)
        {
            bool nrBack = false;
            for (int s = 0; s < cols && s < cell.Length; s++)
                if (cell[s] >= 0 && roster[cell[s]].T.NeverRemoved) { nrBack = true; break; }
            if (!nrBack)
                return true;
            for (int s = cols; s < cell.Length; s++)
                if (cell[s] != Blocked && (cell[s] < 0 || !roster[cell[s]].T.NeverRemoved))
                    return false;
            return true;
        }

        // blockedSlot = row * cols + col reserved for the siege weapon, or -1.
        public static ConqPlanResult Plan(ConqRosterStack[] roster, ConqStackAt[] enemy, int cols, int blockedSlot, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            int slots = 2 * cols;
            var cell = new int[slots];   // slot = row * cols + col -> roster index, -1 empty, Blocked reserved
            Array.Fill(cell, -1);
            if (blockedSlot >= 0 && blockedSlot < slots)
                cell[blockedSlot] = Blocked;

            // Greedy start: NeverRemoved stacks first (front row), then the strongest into the slot
            // matching their preferred location.
            var order = Enumerable.Range(0, roster.Length)
                .OrderByDescending(i => roster[i].T.NeverRemoved).ThenByDescending(i => roster[i].TotalPower).ToList();
            foreach (int i in order)
            {
                int loc = roster[i].T.Location;
                int wantRow = roster[i].T.NeverRemoved || loc == 0 || loc == 2 ? 1 : 0;
                bool wantSide = loc == 0 || loc == 1;
                int pick = -1;
                for (int pass = 0; pass < 3 && pick < 0; pass++)
                    for (int s = 0; s < slots && pick < 0; s++)
                    {
                        if (cell[s] != -1) continue;
                        int row = s / cols, col = s % cols;
                        bool rowOk = pass >= 2 || row == wantRow;
                        bool sideOk = pass >= 1 || IsSide(col, cols) == wantSide;
                        if (rowOk && sideOk) pick = s;
                    }
                if (pick >= 0) cell[pick] = i;
            }

            var res = new ConqPlanResult();
            double Eval(int[] c)
            {
                res.Evaluations++;
                return ConqModel.Simulate(ToStacks(roster, c, cols), enemy, cols, null).Score;
            }

            double best = Eval(cell);
            bool improved = true;
            while (improved && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < BudgetMs)
            {
                improved = false;
                res.Passes++;
                var placed = new HashSet<int>(cell.Where(x => x >= 0));
                var unplaced = Enumerable.Range(0, roster.Length).Where(i => !placed.Contains(i)).ToList();

                for (int a = 0; a < slots && !improved; a++)
                {
                    if (ct.IsCancellationRequested || sw.ElapsedMilliseconds >= BudgetMs) break;
                    if (cell[a] == Blocked) continue;
                    // swap two slots
                    for (int b = a + 1; b < slots && !improved; b++)
                    {
                        if (cell[b] == Blocked || cell[a] == cell[b]) continue;
                        (cell[a], cell[b]) = (cell[b], cell[a]);
                        double v = NrRowOk(roster, cell, cols) ? Eval(cell) : double.NegativeInfinity;
                        if (v > best + 1e-9) { best = v; improved = true; }
                        else (cell[a], cell[b]) = (cell[b], cell[a]);
                    }
                    if (improved) break;
                    // replace the slot's stack with an unplaced one (or drop it); NeverRemoved stays
                    int old = cell[a];
                    if (old >= 0 && roster[old].T.NeverRemoved)
                        continue;
                    foreach (int u in unplaced)
                    {
                        cell[a] = u;
                        double v = NrRowOk(roster, cell, cols) ? Eval(cell) : double.NegativeInfinity;
                        if (v > best + 1e-9) { best = v; improved = true; break; }
                    }
                    if (improved) break;
                    cell[a] = old;
                    if (old >= 0)
                    {
                        cell[a] = -1;
                        double v = NrRowOk(roster, cell, cols) ? Eval(cell) : double.NegativeInfinity;
                        if (v > best + 1e-9) { best = v; improved = true; }
                        else cell[a] = old;
                    }
                }
            }

            res.Placement = ToStacks(roster, cell, cols).ToList();
            res.Sim = ConqModel.Simulate(res.Placement.ToArray(), enemy, cols, null);
            res.Ms = sw.Elapsed.TotalMilliseconds;
            return res;
        }

        private static ConqStackAt[] ToStacks(ConqRosterStack[] roster, int[] cell, int cols)
        {
            var list = new List<ConqStackAt>(cell.Length);
            for (int s = 0; s < cell.Length; s++)
            {
                if (cell[s] < 0) continue;
                var r = roster[cell[s]];
                list.Add(new ConqStackAt { T = r.T, Count = r.Count, Row = s / cols, Col = s % cols });
            }
            return list.ToArray();
        }
    }
}
