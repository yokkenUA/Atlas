namespace Atlas
{
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;

    // Tunable assumptions of the battle model in one place (verify live, see PLAN atlas-conquerors).
    internal static class ConqTuning
    {
        public const double Dt = 0.25;                // simulation step, seconds
        public const double MaxSeconds = 90.0;        // battle cut-off
        public const double LossWeight = 0.5;         // score: own power lost, per enemy start power (planner choice)
        public const double RegenPerSec = 0.02;       // Rejuvenation: fraction of max life per second (assumed)
        public const double RebirthFrac = 0.5;        // Rebirth: fraction of the starting count that returns (assumed)
        public const double DazeFactor = 0.5;         // actions of a dazed stack (assumed)
        public const double LifestealFrac = 0.15;     // Lifesteal: fraction of dealt damage healed (assumed)
        public const double VampiricPerStack = 0.2;   // +20% dmg and life per OTHER Vampiric stack (game text)
        public const double InvigoratedMult = 2.0;    // Invigorated: 100% more damage (game text)
        public const double InspiredMult = 1.5;       // Inspired: 50% more damage (game text)
        public const double EnduranceMult = 1.5;      // Endurance: 50% more life (game text)
        public const double SiphonedMult = 0.5;       // Siphoned: 50% less life (game text)
        public const double UnleashedMult = 2.0;      // Unleashed: 100% more damage and life (game text)
        public const double BlocksRangedMult = 0.25;  // 75% less damage from Ranged (game text)
        public const double SturdyMult = 0.5;         // 50% less physical damage (game text)
        public const double IntangibleMult = 0.1;     // 90% less physical damage (game text)
        public const double EffectiveMult = 2.0;      // 100% more damage vs tag (game text)
        public const double VulnerableMult = 2.0;     // 100% more damage vs Vulnerable (game text)
        public const double ResistantMult = 0.5;      // 50% less damage vs Resistant (game text)
        public const double DefaultAttackSec = 1.5;

        // Team builder (army composition, no enemy known): static value = count x power, scaled by the
        // ally effects the layout gives and by a position factor. Out-of-role factors are assumptions.
        public const int TeamCols = 4;                 // a full army: 8 stacks = 2 rows x 4 columns
        public const double TeamOffRowMelee = 0.5;     // melee in the back row only fights once the front falls
        public const double TeamOffRowRanged = 0.7;    // ranged in the front row soaks the first hits
        public const double TeamOffSide = 0.95;        // side/centre preference not met
        public const double TeamIntangibleGain = 1.3;  // granted Intangible (Spirit Guide)
        public const double TeamRegenGain = 1.1;       // granted Rejuvenation (Healing)
        public const double TeamRebirthGain = 1.15;    // granted Rebirth
        public const double TeamElementGain = 1.1;     // melee granted an extra element (Empowers*)
    }

    // One ConquerorsTroopTypes row as exported by gen_conquerors.py (json/conquerors.json).
    internal sealed class ConqTroop
    {
        public int Row { get; init; }
        public string Id { get; init; }
        public string Name { get; init; }
        public int Power { get; init; }
        public int Life { get; init; }
        public int Damage { get; init; }
        public int AttackMs { get; init; }
        public string[] Tags { get; init; } = Array.Empty<string>();
        public string[] Resists { get; init; } = Array.Empty<string>();
        public string[] Props { get; init; } = Array.Empty<string>();
        public string[] EffectiveVs { get; init; } = Array.Empty<string>();
        public int Location { get; init; }       // 0 FrontSides, 1 BackSides, 2 FrontCentre, 3 BackCentre
        public int Veterancy { get; init; }      // 0 Regular, 1 Veteran, 2 Elite

        // Element bits shared by damage and resistance masks.
        public const int Fire = 1, Cold = 2, Lightning = 4, Physical = 8;
        private static readonly string[] TagOrder = { "Ranged", "Melee", "Beast", "Undead", "Human", "Lightweight", "Gargantuan" };

        [JsonIgnore] public int TagMask, EffMask, ResistMask, VulnMask, ElemMask;
        [JsonIgnore] public bool IsRanged, IsMelee;   // effective roles: ThrownWeapon counts as Melee
        [JsonIgnore] public bool BlocksRanged, Intangible, Sturdy, HitsTwice, DazesFront, DazesRanged, Unstoppable,
            TargetsBack, UnholyMagic, ImmuneUndeadMagic, Lifesteal, ArmourBreaking, Siphoning, PreventsHealing,
            Rebirth, Healing, Vampiric, Unleashed, Invigorating, Inspiring, Motivating, Enduring, SpiritGuide,
            EmpowersFire, EmpowersLightning;
        [JsonIgnore] public bool NeverRemoved;   // the stack never shrinks on death (Execratus Poleaxe)
        [JsonIgnore] public double AttackSec = ConqTuning.DefaultAttackSec;

        private static int TagBit(string t)
        {
            int i = Array.IndexOf(TagOrder, t);
            return i < 0 ? 0 : 1 << i;
        }

        public void Prepare()
        {
            foreach (var t in Tags) TagMask |= TagBit(t);
            foreach (var t in EffectiveVs) EffMask |= TagBit(t);
            foreach (var r in Resists)
            {
                int e = r.StartsWith("Fire") ? Fire : r.StartsWith("Cold") ? Cold : r.StartsWith("Lightning") ? Lightning
                    : r.StartsWith("Physical") ? Physical : 0;
                if (r.EndsWith("Resistant")) ResistMask |= e;
                else if (r.EndsWith("Vulnerable")) VulnMask |= e;
            }
            foreach (var p in Props)
            {
                switch (p)
                {
                    case "BlocksRanged": BlocksRanged = true; break;
                    case "Intangible": Intangible = true; break;
                    case "Sturdy": Sturdy = true; break;
                    case "HitsTwice": HitsTwice = true; break;
                    case "DazesFrontline": DazesFront = true; break;
                    case "DazeRanged": DazesRanged = true; break;
                    case "Unstoppable": Unstoppable = true; break;
                    case "TargetsBackLine": TargetsBack = true; break;
                    case "UnholyMagic": UnholyMagic = true; break;
                    case "ImmunityUndeadMagic": ImmuneUndeadMagic = true; break;
                    case "Lifesteal": Lifesteal = true; break;
                    case "ArmourBreaking": ArmourBreaking = true; break;
                    case "SiphoningShot": Siphoning = true; break;
                    case "PreventsHealing": PreventsHealing = true; break;
                    case "Rebirth": Rebirth = true; break;
                    case "Healing": Healing = true; break;
                    case "Vampiric": Vampiric = true; break;
                    case "Unleashed": Unleashed = true; break;
                    case "BuffsAllies": Invigorating = true; break;
                    case "MotivatingPercent": Inspiring = true; break;
                    case "Motivating": Motivating = true; break;
                    case "BuffAlliedLife": Enduring = true; break;
                    case "AlliesIntangible": SpiritGuide = true; break;
                    case "EmpowersMeleeWithFire": EmpowersFire = true; break;
                    case "EmpowersWithLightning": EmpowersLightning = true; break;
                    case "NeverRemoved": NeverRemoved = true; break;
                    case "DamageFire": ElemMask |= Fire; break;
                    case "DamageCold": ElemMask |= Cold; break;
                    case "DamageLightning": ElemMask |= Lightning; break;
                }
            }
            bool thrown = Array.IndexOf(Props, "ThrownWeapon") >= 0;
            bool ranged = (TagMask & TagBit("Ranged")) != 0;
            IsRanged = ranged && !thrown;
            IsMelee = !IsRanged;
            AttackSec = AttackMs > 0 ? AttackMs / 1000.0 : ConqTuning.DefaultAttackSec;
        }

        public string RankSuffix => Veterancy == 1 ? " [V]" : Veterancy == 2 ? " [E]" : string.Empty;
    }

    internal struct ConqStackAt
    {
        public ConqTroop T;
        public int Count;
        public int Row;   // 0 back, 1 front
        public int Col;   // 0 = rightmost on screen
    }

    internal struct ConqSimResult
    {
        public double Score;
        public bool Win;
        public double OwnLeftFrac;
        public double EnemyLeftFrac;
    }

    // Deterministic stack-vs-stack battle model built from the game's troop rule texts. Pure logic.
    internal static class ConqModel
    {
        private sealed class U
        {
            public ConqTroop T;
            public int Row, Col, Count;
            public double D, L, Hp, MaxHp, Act = 1, Taken, Dealt;
            public int Elem;
            public bool Intang, NoHeal, NoBlock, Regen, CanRebirth, Reborn;
            public bool Invigorated, Inspired, Siphoned;
            public int Endurance;   // adjacent Enduring sources: each one stacks (user, live game knowledge)
            public double Motivation;
            public bool Alive => Hp > 0;
            public double Units => Hp > 0 ? Math.Ceiling(Hp / L - 1e-9) : 0;
        }

        // Neighbourhood assumptions (verify live): Adjacent = same row +-1 column or same column other row;
        // Aligned = same column; In front = same column, front row, for a back-row source.
        private static bool Adjacent(U s, U u) =>
            (s.Row == u.Row && Math.Abs(s.Col - u.Col) == 1) || (s.Col == u.Col && s.Row != u.Row);
        private static bool Aligned(U s, U u) => s.Col == u.Col && s.Row != u.Row;
        private static bool InFront(U s, U u) => s.Row == 0 && u.Row == 1 && s.Col == u.Col;

        // Enemy-targeted area effects use the facing column (own column c faces enemy column c).
        private static bool AlignedEnemy(U x, U t) => t.Col == x.Col;
        private static bool AdjacentEnemy(U x, U t) => t.Col == x.Col || (t.Row == 1 && Math.Abs(t.Col - x.Col) == 1);

        private static List<U> Build(ConqStackAt[] stacks, int cols)
        {
            var list = new List<U>(stacks.Length);
            var seen = new HashSet<int>();
            foreach (var s in stacks)
            {
                if (s.T == null || s.Count <= 0 || s.Row < 0 || s.Row > 1 || s.Col < 0 || s.Col >= cols)
                    continue;
                if (!seen.Add(s.Row * 16 + s.Col))
                    continue;
                list.Add(new U { T = s.T, Row = s.Row, Col = s.Col, Count = s.Count });
            }
            return list;
        }

        // Self and same-side ally effects: final per-unit life and damage, elements, statuses.
        private static void ApplyAllies(List<U> side)
        {
            foreach (var u in side)
            {
                var t = u.T;
                double self = 1.0;
                if (t.Vampiric)
                {
                    int k = 0;
                    foreach (var o in side) if (o != u && o.T.Vampiric) k++;
                    self *= 1.0 + ConqTuning.VampiricPerStack * k;
                }
                if (t.Unleashed)
                {
                    bool lonely = true;
                    foreach (var o in side) if (o != u && Adjacent(o, u)) { lonely = false; break; }
                    if (lonely) self *= ConqTuning.UnleashedMult;
                }
                u.Elem = t.ElemMask;
                u.Intang = t.Intangible;
                foreach (var s in side)
                {
                    if (s == u) continue;
                    var st = s.T;
                    if (st.Invigorating && InFront(s, u)) u.Invigorated = true;
                    if (st.Inspiring && Aligned(s, u)) u.Inspired = true;
                    if (st.Motivating && Aligned(s, u)) u.Motivation += st.Damage;
                    if (st.Enduring && Adjacent(s, u)) u.Endurance++;   // any stack size, even 1 unit, gives the full buff
                    if (st.SpiritGuide && InFront(s, u)) u.Intang = true;
                    if (t.IsMelee && Adjacent(s, u))
                    {
                        if (st.EmpowersFire) u.Elem |= ConqTroop.Fire;
                        if (st.EmpowersLightning) u.Elem |= ConqTroop.Lightning;
                    }
                    if (st.Healing && Adjacent(s, u)) u.Regen = true;
                    if (st.Rebirth && Adjacent(s, u)) u.CanRebirth = true;
                }
                // Motivating's flat damage is added before the percentage multipliers.
                u.D = (t.Damage * self + u.Motivation)
                    * (u.Invigorated ? ConqTuning.InvigoratedMult : 1.0)
                    * (u.Inspired ? ConqTuning.InspiredMult : 1.0);
                u.L = t.Life * self * Math.Pow(ConqTuning.EnduranceMult, u.Endurance);   // "more" multipliers multiply
            }
        }

        // Effects of side `att` on the facing units of side `def` (applied before life is pooled).
        private static void ApplyCross(List<U> att, List<U> def)
        {
            foreach (var x in att)
            {
                var xt = x.T;
                if (!xt.Siphoning && !xt.PreventsHealing && !xt.ArmourBreaking) continue;
                foreach (var t in def)
                {
                    if (AlignedEnemy(x, t))
                    {
                        if (xt.Siphoning) t.Siphoned = true;
                        if (xt.PreventsHealing) t.NoHeal = true;
                    }
                    if (xt.ArmourBreaking && AdjacentEnemy(x, t)) t.NoBlock = true;
                }
            }
        }

        private static void Finish(List<U> side)
        {
            foreach (var u in side)
            {
                if (u.Siphoned) u.L *= ConqTuning.SiphonedMult;
                if (u.L < 1e-6) u.L = 1e-6;
                u.MaxHp = u.Count * u.L;
                u.Hp = u.MaxHp;
            }
        }

        private static double ElemFactor(ConqTroop t, int e)
        {
            if ((t.VulnMask & e) != 0) return ConqTuning.VulnerableMult;
            if ((t.ResistMask & e) != 0) return ConqTuning.ResistantMult;
            return 1.0;
        }

        private static double HitMult(U x, U t)
        {
            double m = 1.0;
            var xt = x.T;
            int eff = xt.EffMask & t.T.TagMask;
            for (int b = 1; b <= 64; b <<= 1)
                if ((eff & b) != 0) m *= ConqTuning.EffectiveMult;
            if (xt.UnholyMagic)
            {
                if (t.T.ImmuneUndeadMagic) return 0.0;
            }
            else if (x.Elem != 0)
            {
                double sum = 0; int n = 0;
                for (int e = 1; e <= ConqTroop.Lightning; e <<= 1)
                    if ((x.Elem & e) != 0) { sum += ElemFactor(t.T, e); n++; }
                m *= sum / n;
            }
            else
            {
                m *= ElemFactor(t.T, ConqTroop.Physical);
                if (t.T.Sturdy) m *= ConqTuning.SturdyMult;
                if (t.Intang) m *= ConqTuning.IntangibleMult;
            }
            if (xt.IsRanged && t.T.BlocksRanged && !t.NoBlock) m *= ConqTuning.BlocksRangedMult;
            if (xt.HitsTwice) m *= 2.0;
            return m;
        }

        private static U PickTarget(U x, U[,] enemy, int cols)
        {
            // Melee prefers the front stack of the column, Ranged too (TargetsBackLine: back first);
            // when the column is empty the nearest column is used.
            int first = x.T.IsRanged && x.T.TargetsBack ? 0 : 1;
            for (int dist = 0; dist < cols; dist++)
            {
                for (int side = 0; side < 2; side++)
                {
                    int c = side == 0 ? x.Col - dist : x.Col + dist;
                    if (side == 1 && dist == 0) continue;
                    if (c < 0 || c >= cols) continue;
                    var a = enemy[first, c];
                    if (a != null && a.Alive) return a;
                    var b = enemy[1 - first, c];
                    if (b != null && b.Alive) return b;
                }
            }
            return null;
        }

        private static bool CanAct(U x, U[,] own)
        {
            if (x.T.IsRanged || x.Row == 1) return true;
            var front = own[1, x.Col];
            return front == null || !front.Alive;
        }

        private static U[,] Grid(List<U> side, int cols)
        {
            var g = new U[2, cols];
            foreach (var u in side) g[u.Row, u.Col] = u;
            return g;
        }

        private static double Power(List<U> side, bool start)
        {
            double p = 0;
            foreach (var u in side) p += (start ? u.Count : u.Units) * u.T.Power;
            return p;
        }

        // Power lost by the stacks that can shrink; NeverRemoved stacks return after the battle.
        private static double PowerLost(List<U> side)
        {
            double p = 0;
            foreach (var u in side)
                if (!u.T.NeverRemoved) p += (u.Count - u.Units) * u.T.Power;
            return p;
        }

        // `blocked` (siege slot) is accepted for API stability; the siege slot is not modelled in v1.
        // Static value of one laid-out side without an enemy (team builder): per stack count x power x
        // sqrt(damage gain x life gain) from ally effects, x granted-status gains, x position factor.
        public static double TeamValue(ConqStackAt[] stacks, int cols)
        {
            var side = Build(stacks, cols);
            ApplyAllies(side);
            double v = 0;
            foreach (var u in side)
            {
                var t = u.T;
                double dg = t.Damage > 0 ? u.D / t.Damage : 1.0;
                double lg = t.Life > 0 ? u.L / t.Life : 1.0;
                double g = Math.Sqrt(Math.Max(dg, 1e-6) * Math.Max(lg, 1e-6));
                if (u.Intang && !t.Intangible) g *= ConqTuning.TeamIntangibleGain;
                if (u.Regen) g *= ConqTuning.TeamRegenGain;
                if (u.CanRebirth && !t.Rebirth) g *= ConqTuning.TeamRebirthGain;
                if (u.Elem != t.ElemMask) g *= ConqTuning.TeamElementGain;
                v += (double)u.Count * t.Power * g * TeamPosFactor(t, u.Row, u.Col, cols);
            }
            return v;
        }

        public static double TeamPosFactor(ConqTroop t, int row, int col, int cols)
        {
            int loc = t.Location;
            int wantRow = loc == 0 || loc == 2 ? 1 : 0;
            bool wantSide = loc == 0 || loc == 1;
            bool side = col == 0 || col == cols - 1;
            double f = 1.0;
            if (row != wantRow)
                f *= row == 0 ? (t.IsRanged ? 1.0 : ConqTuning.TeamOffRowMelee) : (t.IsRanged ? ConqTuning.TeamOffRowRanged : 1.0);
            if (side != wantSide)
                f *= ConqTuning.TeamOffSide;
            return f;
        }

        public static ConqSimResult Simulate(ConqStackAt[] own, ConqStackAt[] enemy, int cols, (int, int)? blocked)
        {
            var a = Build(own, cols);
            var b = Build(enemy, cols);
            ApplyAllies(a); ApplyAllies(b);
            ApplyCross(a, b); ApplyCross(b, a);
            Finish(a); Finish(b);
            var ga = Grid(a, cols); var gb = Grid(b, cols);
            double aStart = Power(a, true), bStart = Power(b, true);

            var all = new List<U>(a.Count + b.Count);
            all.AddRange(a); all.AddRange(b);
            int steps = (int)(ConqTuning.MaxSeconds / ConqTuning.Dt);
            double dt = ConqTuning.Dt;
            for (int step = 0; step < steps; step++)
            {
                if (!AnyAlive(a) || !AnyAlive(b)) break;
                foreach (var u in all) { u.Act = 1; u.Taken = 0; u.Dealt = 0; }
                // Daze: front-line dazers slow the facing front stack, ranged dazers the facing back stack.
                foreach (var x in a) if (x.Alive) Daze(x, gb);
                foreach (var x in b) if (x.Alive) Daze(x, ga);
                foreach (var x in all)
                {
                    if (!x.Alive) continue;
                    bool isA = x.Row >= 0 && ga[x.Row, x.Col] == x;
                    if (!CanAct(x, isA ? ga : gb)) continue;
                    var t = PickTarget(x, isA ? gb : ga, cols);
                    if (t == null) continue;
                    double dmg = x.Units * x.D * HitMult(x, t) * dt / x.T.AttackSec * x.Act;
                    t.Taken += dmg;
                    x.Dealt += dmg;
                }
                foreach (var u in all)
                {
                    if (!u.Alive) continue;
                    u.Hp -= u.Taken;
                    if (u.Hp <= 0)
                    {
                        if (u.CanRebirth && !u.Reborn)
                        {
                            u.Reborn = true;
                            u.Hp = ConqTuning.RebirthFrac * u.Count * u.L;
                        }
                        else { u.Hp = 0; continue; }
                    }
                    if (!u.NoHeal)
                    {
                        double heal = 0;
                        if (u.T.Lifesteal) heal += ConqTuning.LifestealFrac * u.Dealt;
                        if (u.Regen) heal += ConqTuning.RegenPerSec * u.MaxHp * dt;
                        if (heal > 0) u.Hp = Math.Min(u.MaxHp, u.Hp + heal);
                    }
                }
            }
            double aLeft = Power(a, false), bLeft = Power(b, false);
            var r = new ConqSimResult
            {
                OwnLeftFrac = aStart > 0 ? aLeft / aStart : 0,
                EnemyLeftFrac = bStart > 0 ? bLeft / bStart : 0,
            };
            r.Win = !AnyAlive(b) && AnyAlive(a);
            // Win first, then enemy destroyed, minus own power LOST in absolute terms (per enemy start
            // power). A fraction of the deployed own power would reward leaving useful stacks in reserve.
            double ownLost = bStart > 0 ? PowerLost(a) / bStart : 0;
            r.Score = (r.Win ? 1.0 : 0.0) + (1.0 - r.EnemyLeftFrac) - ConqTuning.LossWeight * ownLost;
            return r;
        }

        private static void Daze(U x, U[,] enemy)
        {
            int c = x.Col;
            if (x.T.DazesFront) DazeCell(enemy[1, c]);
            if (x.T.DazesRanged) DazeCell(enemy[0, c]);
        }

        private static void DazeCell(U t)
        {
            if (t != null && t.Alive && !t.T.Unstoppable) t.Act = ConqTuning.DazeFactor;
        }

        private static bool AnyAlive(List<U> s)
        {
            foreach (var u in s) if (u.Alive) return true;
            return false;
        }
    }
}
