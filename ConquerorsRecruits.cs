namespace Atlas
{
    using GameHelper;
    using GameOffsets.Natives;
    using GameHelper.Utils;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Numerics;

    // Atlas "Recruitment Outpost" nodes (MapId Conquerors_Endgame_Recruit): which troop each one
    // hires out, how many and how much power. RE (PoE2 1.0, Ghidra 140cfe040 = the outpost's map-pin
    // popup): the offered troop is ConquerorsAtlasRecruits[ byte node+0x367 ] (row stride 0x41,
    // row -> ConquerorsTroopTypes + gold cost), the unit count is the node's own mod-vector stat
    // 0x716C map_num_recruits_remaining. The count only exists while the outpost is open for hire
    // (AccessibleNow); locked outposts still carry the troop row, so the troop is known atlas-wide
    // (live 2026-12-21: fogged outposts read real, varied rows).
    //
    // Factions table: one row per troop (all tiers), expandable into tiers (Regular / Veteran / Elite)
    // and then into the single outposts. Ticking a troop or a tier marks its not-yet-done outposts on
    // the atlas: a ring on each, and each one becomes a route target like a content-route match
    // (route, hop pill, off-screen pointer — drawn by the main node pass in Atlas.cs).
    public sealed partial class Atlas
    {
        private const int RecruitRowByteOffset = 0x369; // 1.0.1: 0x367 -> 0x369 (AtlasNode_ctor +2 block)
        private const uint StatRecruitsRemaining = 0x7171;
        private static readonly long RecruitRefreshTicks = Stopwatch.Frequency / 2;
        private static readonly Vector4 RecruitWantedColor = new(1f, 0.82f, 0.15f, 1f);
        private static readonly Vector4 RecruitPickedColor = new(1f, 0.55f, 0.1f, 1f);
        private sealed class ConqRecruitRow
        {
            public int Row { get; init; }
            public int Troop { get; init; }      // ConquerorsTroopTypes row
            public int Cost { get; init; }       // gold per unit
        }

        private sealed class RecruitOutpost
        {
            public IntPtr Address;
            public StdTuple2D<int> Grid;
            public AtlasNodeState State;
            public ConqTroop Troop;   // null if the row is unknown to conquerors.json
            public int Cost;
            public int Units;         // -1 = unknown (outpost not open for hire)
            public int Away = -1;     // maps away, as in the Content list; -1 = no known route
            public long TotalPower => Units > 0 && Troop != null ? (long)Units * Troop.Power : -1;
            public long TotalGold => Units > 0 ? (long)Units * Cost : -1;   // the whole stack is hired at once
            public double TeamGain = -1;   // % team-strength gain for the recommended army (team builder), -1 = none
            public string Replaces;        // army/reserve stack it would replace
        }

        // One tier (one ConquerorsTroopTypes row) of a troop in the table, with its outposts.
        private sealed class RecruitTier
        {
            public ConqTroop Troop;   // null = outposts whose row is unknown to conquerors.json
            public readonly List<RecruitOutpost> Outposts = new();
            public RecruitAgg Agg;
        }

        // One troop (all tiers sharing a name) in the table.
        private sealed class RecruitGroup
        {
            public string Name;
            public readonly List<RecruitTier> Tiers = new();
            public readonly List<RecruitOutpost> Outposts = new();
            public RecruitAgg Agg;
        }

        // Column values of a group/tier row, folded over its outposts.
        private sealed class RecruitAgg
        {
            public int Count, Open, Locked;
            public long Units = -1, BestTotal = -1, MinGold = -1;
            public int PowerMin = int.MaxValue, PowerMax;
            public double Gain = -1;
            public string Replaces;

            public static RecruitAgg Of(List<RecruitOutpost> outposts, IEnumerable<ConqTroop> troops)
            {
                var a = new RecruitAgg();
                foreach (var t in troops)
                    if (t != null)
                    {
                        a.PowerMin = Math.Min(a.PowerMin, t.Power);
                        a.PowerMax = Math.Max(a.PowerMax, t.Power);
                    }
                foreach (var o in outposts)
                {
                    a.Count++;
                    if (o.State == AtlasNodeState.AccessibleNow)
                        a.Open++;
                    else if (o.State != AtlasNodeState.CompletedBase)
                        a.Locked++;
                    if (o.Units > 0)
                        a.Units = Math.Max(a.Units, 0) + o.Units;
                    a.BestTotal = Math.Max(a.BestTotal, o.TotalPower);
                    if (o.TotalGold >= 0)
                        a.MinGold = a.MinGold < 0 ? o.TotalGold : Math.Min(a.MinGold, o.TotalGold);
                    if (o.TeamGain > a.Gain)
                    {
                        a.Gain = o.TeamGain;
                        a.Replaces = o.Replaces;
                    }
                }
                return a;
            }
        }

        private Dictionary<int, ConqRecruitRow> conqRecruitByRow;
        private readonly List<RecruitOutpost> recruitOutposts = new();
        private readonly Dictionary<IntPtr, string> recruitLabels = new();
        // Compact pill: name without the tier suffix (the tier is a star), and the troop's veterancy.
        private readonly Dictionary<IntPtr, string> recruitShortLabels = new();
        private readonly Dictionary<IntPtr, int> recruitTiers = new();
        // The game's world-map "hire" button (Art/2DArt/UIImages/InGame/Conquerors/WorldMapHireButtonNormal).
        private const string RecruitIconName = "WorldMapHireButtonNormal";
        // Not-yet-done outposts whose troop is ticked: never culled by the hide filters (Atlas.cs).
        private readonly HashSet<IntPtr> recruitWantedNodes = new();
        // Hidden bugged outposts (open, 0 units): their atlas labels are left out too (Atlas.cs).
        private readonly HashSet<IntPtr> recruitEmptyNodes = new();
        // Wanted outposts the game has unloaded (remembered row byte; per league memory).
        private readonly HashSet<(int X, int Y)> recruitWantedRemembered = new();
        // Every wanted, not-done outpost by grid, loaded or remembered (the Content tab's target test,
        // which must not depend on what the game has loaded right now).
        private readonly HashSet<(int X, int Y)> recruitWantedGrids = new();
        // Every tier ConquerorsAtlasRecruits can offer, by troop name / by Id (built once).
        private Dictionary<string, List<ConqTroop>> recruitTiersByName;
        private Dictionary<string, ConqTroop> recruitTroopById;
        private long recruitNextRefresh;
        private int recruitStamp = -1;
        private StdTuple2D<int>? recruitSelected;   // grid of the single outpost picked in the table
        private int recruitSortCol = 4;
        private bool recruitSortAsc;
        // Diagnostics of the last RefreshRecruitOutposts run.
        private long recruitDiagTicks;
        private int recruitDiagNodes, recruitDiagConqNodes, recruitDiagTroopOk, recruitDiagUnitsKnown, recruitDiagEmpty;
        private readonly SortedSet<string> recruitDiagIds = new(StringComparer.Ordinal);
        private readonly SortedSet<string> recruitDiagBadRows = new(StringComparer.Ordinal);
        private string recruitDiagSkip = "never ran (atlas draw pass not reached)";

        private static bool IsRecruitOutpost(string internalId) =>
            internalId != null
            && internalId.StartsWith("Conquerors", StringComparison.OrdinalIgnoreCase)
            && internalId.Contains("Recruit", StringComparison.OrdinalIgnoreCase);

        // Label shown on the atlas instead of "Recruitment Outpost" (also what the map search matches).
        private string RecruitLabelOr(in NodeData nd, string fallback) =>
            Settings.RecruitMapLabels && recruitLabels.TryGetValue(nd.Address, out var l) ? l : fallback;

        private string RecruitTroopName(ConqTroop t)
        {
            if (t == null)
                return "?";
            return t.Veterancy switch
            {
                1 => t.Name + " (" + this.L("atlas.recruit_veteran", "Veteran") + ")",
                2 => t.Name + " (" + this.L("atlas.recruit_elite", "Elite") + ")",
                _ => t.Name,
            };
        }

        private string RecruitTierName(ConqTroop t) => t?.Veterancy switch
        {
            null => "?",
            1 => this.L("atlas.recruit_veteran", "Veteran"),
            2 => this.L("atlas.recruit_elite", "Elite"),
            _ => this.L("atlas.recruit_regular", "Regular"),
        };

        private bool IsRecruitWanted(ConqTroop t) =>
            t != null && Settings.RecruitWanted is { Count: > 0 } w && w.Contains(t.Id);

        private void SetRecruitWanted(ConqTroop t, bool on)
        {
            if (t == null)
                return;
            Settings.RecruitWanted ??= new List<string>();
            Settings.RecruitWanted.RemoveAll(id => string.Equals(id, t.Id, StringComparison.Ordinal));
            if (on)
                Settings.RecruitWanted.Add(t.Id);
            recruitNextRefresh = 0;   // re-mark the atlas now, not on the next half-second tick
        }

        // Most maps away an outpost of this troop may be to get marked; -1 = any distance.
        private int RecruitMaxAwayOf(ConqTroop t) =>
            t != null && Settings.RecruitMaxAway != null && Settings.RecruitMaxAway.TryGetValue(t.Id, out int max) ? max : -1;

        private void SetRecruitMaxAway(ConqTroop t, int max)
        {
            if (t == null)
                return;
            Settings.RecruitMaxAway ??= new Dictionary<string, int>();
            if (max < 0)
                Settings.RecruitMaxAway.Remove(t.Id);
            else
                Settings.RecruitMaxAway[t.Id] = max;
            recruitNextRefresh = 0;
        }

        private bool RecruitAwayOk(RecruitOutpost o)
        {
            int max = RecruitMaxAwayOf(o.Troop);
            return max < 0 || (o.Away >= 0 && o.Away <= max);
        }

        // Ticked (troop or ability), not hired yet and within the troop's distance limit.
        private bool IsOutpostWanted(RecruitOutpost o) =>
            o.State != AtlasNodeState.CompletedBase
            && (IsRecruitWanted(o.Troop) || HasWantedAbility(o.Troop))
            && RecruitAwayOk(o);

        // Changes with the set of marked outposts: a map run can bring one within its limit.
        private string RecruitWantedKey()
        {
            int hash = 0;
            foreach (var g in recruitWantedGrids)
                hash ^= HashCode.Combine(g.X, g.Y);
            return recruitWantedGrids.Count.ToString(CultureInfo.InvariantCulture) + ":" + hash.ToString(CultureInfo.InvariantCulture);
        }

        // Open with nobody to hire: a game bug. Such outposts are left out everywhere.
        private static bool IsEmptyOutpost(AtlasNodeState state, int units) =>
            state == AtlasNodeState.AccessibleNow && units == 0;

        private void EnsureRecruitTiers()
        {
            if (recruitTiersByName != null || conqRecruitByRow == null || conqByRow == null)
                return;
            var byName = new Dictionary<string, List<ConqTroop>>(StringComparer.Ordinal);
            var byId = new Dictionary<string, ConqTroop>(StringComparer.Ordinal);
            foreach (var rec in conqRecruitByRow.Values)
            {
                if (!conqByRow.TryGetValue(rec.Troop, out var t) || t?.Name == null || byId.ContainsKey(t.Id))
                    continue;
                byId[t.Id] = t;
                if (!byName.TryGetValue(t.Name, out var list))
                    byName[t.Name] = list = new List<ConqTroop>();
                list.Add(t);
            }
            foreach (var list in byName.Values)
                list.Sort((x, y) => x.Veterancy.CompareTo(y.Veterancy));
            recruitTiersByName = byName;
            recruitTroopById = byId;
        }

        // Rebuilt from nodeCache twice a second (one byte read per outpost) and after a cache refresh;
        // runs from the atlas draw pass, so the Factions table shows the last atlas seen.
        private void RefreshRecruitOutposts()
        {
            long now = Stopwatch.GetTimestamp();
            if (now < recruitNextRefresh && recruitStamp == nodeCacheStamp)
                return;
            recruitNextRefresh = now + RecruitRefreshTicks;
            recruitStamp = nodeCacheStamp;
            recruitOutposts.Clear();
            recruitLabels.Clear();
            recruitShortLabels.Clear();
            recruitTiers.Clear();
            recruitWantedNodes.Clear();
            recruitEmptyNodes.Clear();
            recruitWantedRemembered.Clear();
            recruitWantedGrids.Clear();
            recruitDiagTicks = now;
            recruitDiagNodes = nodeCache.Count;
            recruitDiagConqNodes = recruitDiagUnitsKnown = recruitDiagTroopOk = recruitDiagEmpty = 0;
            recruitDiagIds.Clear();
            recruitDiagBadRows.Clear();
            if (!ConqEnsureData() || conqRecruitByRow == null)
            {
                recruitDiagSkip = "troop data (conquerors.json) not loaded";
                return;
            }
            recruitDiagSkip = null;
            EnsureRecruitTiers();
            var (cameFrom, sources) = this.PoolRouteTree();

            var nfi = new NumberFormatInfo { NumberGroupSeparator = " " };
            foreach (var nd in nodeCache)
            {
                if (nd.InternalId != null && nd.InternalId.StartsWith("Conquerors", StringComparison.OrdinalIgnoreCase))
                {
                    recruitDiagConqNodes++;
                    if (recruitDiagIds.Count < 8)
                        recruitDiagIds.Add(nd.InternalId);
                }
                if (!IsRecruitOutpost(nd.InternalId))
                    continue;
                int row = Read<byte>(IntPtr.Add(nd.Address, RecruitRowByteOffset));
                conqRecruitByRow.TryGetValue(row, out var rec);
                ConqTroop troop = null;
                if (rec != null)
                    conqByRow.TryGetValue(rec.Troop, out troop);
                if (troop != null)
                    recruitDiagTroopOk++;
                else if (recruitDiagBadRows.Count < 12)
                    recruitDiagBadRows.Add(rec == null ? "row " + row : "row " + row + "→troop " + rec.Troop);
                int units = -1;
                if (nd.ModStats != null)
                    foreach (var (stat, value) in nd.ModStats)
                        if (stat == StatRecruitsRemaining)
                        {
                            units = value;
                            break;
                        }
                memNodes.TryGetValue((nd.GridPosition.X, nd.GridPosition.Y), out var mem);
                // Open without the stat = 0 units (the hire panel shows 0), unless a count was seen before.
                if (units < 0 && nd.State == AtlasNodeState.AccessibleNow)
                    units = mem?.RecruitUnits ?? 0;
                if (units > 0)
                    recruitDiagUnitsKnown++;
                if (mem != null
                    && (mem.RecruitRow != row || (units >= 0 && mem.RecruitUnits != units)))
                {
                    mem.RecruitRow = row;
                    if (units >= 0)
                        mem.RecruitUnits = units;
                    this.MemChanged();
                }
                if (IsEmptyOutpost(nd.State, units))
                {
                    recruitDiagEmpty++;
                    recruitEmptyNodes.Add(nd.Address);
                    continue;
                }
                var o = new RecruitOutpost
                {
                    Address = nd.Address,
                    Grid = nd.GridPosition,
                    State = nd.State,
                    Troop = troop,
                    Cost = rec?.Cost ?? 0,
                    Units = units,
                    Away = HopsFromAccessible(nd.GridPosition, cameFrom, sources),
                };
                recruitOutposts.Add(o);
                if (troop != null)
                {
                    string count = units > 0 ? " ×" + units.ToString("#,0", nfi) : string.Empty;
                    recruitLabels[nd.Address] = RecruitTroopName(troop) + count;
                    recruitShortLabels[nd.Address] = troop.Name + count;
                    recruitTiers[nd.Address] = troop.Veterancy;
                }
                if (IsOutpostWanted(o))
                {
                    recruitWantedNodes.Add(nd.Address);
                    recruitWantedGrids.Add((nd.GridPosition.X, nd.GridPosition.Y));
                }
            }

            // Outposts out of the loaded area: their remembered recruit row. They join the list (no
            // address: counted, listed and navigable, never drawn), so the Factions tables count the
            // same outposts the Content tab routes to.
            if (!Settings.RememberAtlas)
                return;
            foreach (var kv in memNodes)
            {
                var m = kv.Value;
                if (m.RecruitRow is not { } r || memLoaded.Contains(kv.Key))
                    continue;
                if (!conqRecruitByRow.TryGetValue(r, out var rec) || !conqByRow.TryGetValue(rec.Troop, out var troop))
                    continue;
                // Remembered as open without a count = seen open without the stat: 0 units, as above.
                int memUnits = m.RecruitUnits ?? (m.State == (int)AtlasNodeState.AccessibleNow ? 0 : -1);
                if (IsEmptyOutpost((AtlasNodeState)m.State, memUnits))
                    continue;
                var grid = new StdTuple2D<int>(kv.Key.X, kv.Key.Y);
                var o = new RecruitOutpost
                {
                    Grid = grid,
                    State = (AtlasNodeState)m.State,
                    Troop = troop,
                    Cost = rec.Cost,
                    Units = memUnits,
                    Away = HopsFromAccessible(grid, cameFrom, sources),
                };
                recruitOutposts.Add(o);
                if (IsOutpostWanted(o))
                {
                    recruitWantedRemembered.Add(kv.Key);
                    recruitWantedGrids.Add(kv.Key);
                }
            }
        }

        private static string RecruitStateText(Atlas a, AtlasNodeState s) => s switch
        {
            AtlasNodeState.AccessibleNow => a.L("atlas.recruit_state_open", "open"),
            AtlasNodeState.CompletedBase => a.L("atlas.recruit_state_done", "done"),
            _ => a.L("atlas.recruit_state_locked", "locked"),
        };

        private static int RecruitStateRank(AtlasNodeState s) =>
            s == AtlasNodeState.AccessibleNow ? 0 : s == AtlasNodeState.CompletedBase ? 2 : 1;

        private int RecruitCompare(RecruitOutpost x, RecruitOutpost y)
        {
            // Offers that improve the recommended army always lead, best gain first.
            if ((x.TeamGain > 0) != (y.TeamGain > 0))
                return x.TeamGain > 0 ? -1 : 1;
            if (x.TeamGain > 0 && x.TeamGain != y.TeamGain)
                return y.TeamGain.CompareTo(x.TeamGain);
            int c = recruitSortCol switch
            {
                2 => x.Units.CompareTo(y.Units),
                3 or 4 => x.TotalPower.CompareTo(y.TotalPower),
                5 => x.TotalGold.CompareTo(y.TotalGold),
                6 => RecruitStateRank(y.State).CompareTo(RecruitStateRank(x.State)),
                _ => 0,
            };
            if (!recruitSortAsc)
                c = -c;
            if (c == 0)   // stable-ish tie-break: open first, best stack, then grid
            {
                c = RecruitStateRank(x.State).CompareTo(RecruitStateRank(y.State));
                if (c == 0)
                    c = y.TotalPower.CompareTo(x.TotalPower);
                if (c == 0)
                    c = x.Grid.X != y.Grid.X ? x.Grid.X.CompareTo(y.Grid.X) : x.Grid.Y.CompareTo(y.Grid.Y);
            }
            return c;
        }

        private int RecruitGroupCompare(RecruitGroup x, RecruitGroup y)
        {
            var a = x.Agg;
            var b = y.Agg;
            if ((a.Gain > 0) != (b.Gain > 0))
                return a.Gain > 0 ? -1 : 1;
            if (a.Gain > 0 && a.Gain != b.Gain)
                return b.Gain.CompareTo(a.Gain);
            int c = recruitSortCol switch
            {
                0 => string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase),
                1 => a.Count.CompareTo(b.Count),
                2 => a.Units.CompareTo(b.Units),
                3 => a.PowerMax.CompareTo(b.PowerMax),
                4 => a.BestTotal.CompareTo(b.BestTotal),
                5 => a.MinGold.CompareTo(b.MinGold),
                6 => a.Open.CompareTo(b.Open),
                _ => 0,
            };
            if (!recruitSortAsc)
                c = -c;
            if (c == 0)   // tie-break: troops on the atlas first, then strongest, then name
            {
                c = (b.Count > 0).CompareTo(a.Count > 0);
                if (c == 0)
                    c = b.PowerMax.CompareTo(a.PowerMax);
                if (c == 0)
                    c = string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
            }
            return c;
        }

        // Outposts grouped by troop name, then by tier. A troop is listed when one of its outposts is on
        // the atlas (or open, with "open only") or one of its tiers is ticked; a listed troop shows every
        // tier the atlas can offer, so a tier that is not on the atlas yet can be ticked in advance.
        private List<RecruitGroup> BuildRecruitGroups()
        {
            var byName = new Dictionary<string, RecruitGroup>(StringComparer.Ordinal);
            RecruitGroup GroupFor(ConqTroop t)
            {
                string key = t?.Name ?? "?";
                if (!byName.TryGetValue(key, out var g))
                    byName[key] = g = new RecruitGroup { Name = key };
                return g;
            }
            static RecruitTier TierFor(RecruitGroup g, ConqTroop t)
            {
                foreach (var tr in g.Tiers)
                    if (ReferenceEquals(tr.Troop, t))
                        return tr;
                var n = new RecruitTier { Troop = t };
                g.Tiers.Add(n);
                return n;
            }

            // Tier filter (Regular / Veteran / Elite); a troop row unknown to conquerors.json always shows.
            // No tier ticked = all tiers, so the table is never empty because of the filter.
            int tierMask = (Settings.RecruitTierMask & 7) == 0 ? 7 : Settings.RecruitTierMask;
            bool TierOk(ConqTroop t) => t == null || (tierMask & (1 << Math.Clamp(t.Veterancy, 0, 2))) != 0;
            foreach (var o in recruitOutposts)
            {
                if (Settings.RecruitOpenOnly && o.State != AtlasNodeState.AccessibleNow)
                    continue;
                if (!TierOk(o.Troop))
                    continue;
                var g = GroupFor(o.Troop);
                TierFor(g, o.Troop).Outposts.Add(o);
                g.Outposts.Add(o);
            }
            if (recruitTroopById != null && Settings.RecruitWanted != null)
                foreach (var id in Settings.RecruitWanted)
                    if (recruitTroopById.TryGetValue(id, out var t) && TierOk(t))
                        TierFor(GroupFor(t), t);
            var groups = new List<RecruitGroup>(byName.Values);
            foreach (var g in groups)
            {
                if (recruitTiersByName != null && recruitTiersByName.TryGetValue(g.Name, out var all))
                    foreach (var t in all)
                        if (TierOk(t))
                            TierFor(g, t);
                g.Tiers.Sort((x, y) => (x.Troop?.Veterancy ?? 99).CompareTo(y.Troop?.Veterancy ?? 99));
                foreach (var tr in g.Tiers)
                {
                    tr.Outposts.Sort(RecruitCompare);
                    tr.Agg = RecruitAgg.Of(tr.Outposts, new[] { tr.Troop });
                }
                g.Outposts.Sort(RecruitCompare);
                g.Agg = RecruitAgg.Of(g.Outposts, g.Tiers.ConvertAll(tr => tr.Troop));
            }
            groups.Sort(RecruitGroupCompare);
            return groups;
        }

        // Factions tab: troops on the atlas, expandable into tiers and outposts. Ticks mark outposts on
        // the atlas; clicking a single outpost routes to it (click again = off).
        private void DrawRecruitTable()
        {
            ImGui.Separator();
            ImGui.TextUnformatted(this.L("atlas.recruit_title", "Recruitment outposts"));
            ImGui.Checkbox(this.L("atlas.recruit_labels", "Label recruitment outposts with their troop"), ref Settings.RecruitMapLabels);
            ImGui.SameLine();
            ImGui.Checkbox(this.L("atlas.recruit_open_only", "Open for hire only"), ref Settings.RecruitOpenOnly);
            ImGui.TextUnformatted(this.L("atlas.recruit_tiers", "Tiers:"));
            for (int b = 0; b < 3; b++)
            {
                ImGui.SameLine();
                bool on = (Settings.RecruitTierMask & (1 << b)) != 0;
                var tc = RecruitTierColor(b);
                ImGui.PushStyleColor(ImGuiCol.Text, tc);
                string name = b switch
                {
                    0 => this.L("atlas.recruit_regular", "Regular"),
                    1 => this.L("atlas.recruit_veteran", "Veteran"),
                    _ => this.L("atlas.recruit_elite", "Elite"),
                };
                if (ImGui.Checkbox(name + "##tier" + b.ToString(CultureInfo.InvariantCulture), ref on))
                    Settings.RecruitTierMask = on ? Settings.RecruitTierMask | (1 << b) : Settings.RecruitTierMask & ~(1 << b);
                ImGui.PopStyleColor();
            }
            Hint("atlas.recruit_hint", "Tick a troop (or expand it and tick one tier) to mark its outposts on the atlas: a ring and a route to each, with the hop count and a pointer when off-screen. Expand a tier to see its outposts; click one to route to it. Units and total power are known once an outpost is open for hire.");

            int openCount = 0;
            foreach (var o in recruitOutposts)
                if (o.State == AtlasNodeState.AccessibleNow)
                    openCount++;
            ImGui.TextDisabled(this.L("atlas.recruit_count", "Outposts:") + " " + recruitOutposts.Count.ToString(CultureInfo.InvariantCulture)
                + " · " + this.L("atlas.recruit_state_open", "open") + " " + openCount.ToString(CultureInfo.InvariantCulture));
            if (Settings.RecruitWanted is { Count: > 0 } || Settings.RecruitWantedAbilities is { Count: > 0 })
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(this.L("atlas.recruit_clear_wanted", "Untick all")))
                {
                    Settings.RecruitWanted?.Clear();
                    Settings.RecruitWantedAbilities?.Clear();
                    recruitNextRefresh = 0;
                }
            }
            if (recruitSelected.HasValue)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(this.L("atlas.recruit_clear_route", "Clear route")))
                    recruitSelected = null;
            }

            if (recruitOutposts.Count == 0 && Settings.RecruitWanted is not { Count: > 0 })
                ImGui.TextDisabled(this.L("atlas.recruit_none", "No recruitment outposts found (open the atlas)."));

            // Troops table | Abilities (tick an ability = mark every outpost whose troop has it).
            if (!ImGui.BeginTabBar("##recruit_tabs"))
                return;
            if (ImGui.BeginTabItem(this.L("atlas.recruit_tab_troops", "Troops")))
            {
                if (recruitOutposts.Count > 0 || Settings.RecruitWanted is { Count: > 0 })
                    DrawRecruitTroopTable();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem(this.L("atlas.recruit_tab_abilities", "Abilities")))
            {
                DrawAbilityTable();
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }

        private void DrawRecruitTroopTable()
        {

            float fs = ImGui.GetFontSize();
            var tflags = ImGuiTableFlags.Sortable | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV
                | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;
            // New id whenever the column layout changes: ImGui restores saved widths/order by table id.
            if (!ImGui.BeginTable("##recruits_v3", 8, tflags, new Vector2(0f, fs * 20f)))
                return;
            ImGui.TableSetupScrollFreeze(0, 1);
            // "On atlas" leads, so a rare tier (2 Veterans among 10 Regulars) is the first thing seen.
            string countHeader = this.L("atlas.recruit_col_count", "On atlas");
            ImGui.TableSetupColumn(countHeader, ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending,
                ImGui.CalcTextSize(countHeader).X + fs * 1.2f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_troop", "Troop"), ImGuiTableColumnFlags.WidthStretch, 3.2f);
            string awayHeader = this.L("atlas.content_col_away", "Maps away");
            ImGui.TableSetupColumn(awayHeader, ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort,
                ImGui.CalcTextSize(awayHeader).X + fs * 0.5f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_units", "Units"), ImGuiTableColumnFlags.PreferSortDescending, 1f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_power", "Power"), ImGuiTableColumnFlags.PreferSortDescending, 0.9f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_total", "Total power"),
                ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending, 1.2f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_gold", "Gold"), ImGuiTableColumnFlags.None, 1.1f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_status", "Status"), ImGuiTableColumnFlags.PreferSortDescending, 1f);
            ImGui.TableHeadersRow();

            var specs = ImGui.TableGetSortSpecs();
            if (specs.SpecsCount > 0)
            {
                // Internal sort keys keep 0 = troop, 1 = on atlas (the two columns are shown swapped) and
                // don't count the unsortable "maps away" column (2).
                int ci = specs.Specs.ColumnIndex;
                recruitSortCol = ci == 0 ? 1 : ci == 1 ? 0 : ci - 1;
                recruitSortAsc = specs.Specs.SortDirection == ImGuiSortDirection.Ascending;
                specs.SpecsDirty = false;
            }
            foreach (var o in recruitOutposts)
            {
                var g = TeamRecruitGain(o.Troop, o.Units);
                o.TeamGain = g?.GainPct ?? -1;
                o.Replaces = g?.Replaces;
            }

            var nfi = new NumberFormatInfo { NumberGroupSeparator = " " };
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(2f, 0f));
            foreach (var g in BuildRecruitGroups())
                DrawRecruitGroupRow(g, nfi);
            ImGui.PopStyleVar();
            ImGui.EndTable();
        }

        private void DrawRecruitGroupRow(RecruitGroup g, NumberFormatInfo nfi)
        {
            // A troop with a single tier skips the tier level: its outposts sit right under it.
            bool single = g.Tiers.Count == 1;
            bool hasChildren = single ? g.Outposts.Count > 0 : g.Tiers.Count > 0;
            ImGui.TableNextRow();
            DrawRecruitCountCell(g.Agg);
            ImGui.TableNextColumn();
            ImGui.PushID("g:" + g.Name);
            DrawRecruitWantedBox(g.Tiers);
            ImGui.SameLine();
            bool open = DrawRecruitTreeLabel(g.Name, g.Agg, hasChildren);
            DrawRecruitMaxAwayCell(g.Tiers);
            DrawRecruitAggCells(g.Agg, nfi);
            if (open)
            {
                if (single)
                    foreach (var o in g.Outposts)
                        DrawRecruitOutpostRow(o, nfi, 1);
                else
                    foreach (var tr in g.Tiers)
                        DrawRecruitTierRow(tr, nfi);
            }
            ImGui.PopID();
        }

        private void DrawRecruitTierRow(RecruitTier tr, NumberFormatInfo nfi)
        {
            ImGui.TableNextRow();
            DrawRecruitCountCell(tr.Agg);
            ImGui.TableNextColumn();
            ImGui.PushID("t:" + (tr.Troop?.Id ?? "?"));
            float indent = RecruitTreeIndent(1);
            ImGui.Indent(indent);
            DrawRecruitWantedBox(new List<RecruitTier> { tr });
            ImGui.SameLine();
            bool open = DrawRecruitTreeLabel(RecruitTierName(tr.Troop), tr.Agg, tr.Outposts.Count > 0);
            ImGui.Unindent(indent);
            DrawRecruitMaxAwayCell(new List<RecruitTier> { tr });
            DrawRecruitAggCells(tr.Agg, nfi);
            if (open)
                foreach (var o in tr.Outposts)
                    DrawRecruitOutpostRow(o, nfi, 2);
            ImGui.PopID();
        }

        // Tick box in a table row. The default box is barely darker than the rows: lighter fill and a border.
        private static bool TableCheckbox(string id, ref bool v)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.55f, 0.58f, 0.65f, 0.9f));
            ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.24f, 0.26f, 0.31f, 1f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(0.32f, 0.35f, 0.42f, 1f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgActive, new Vector4(0.38f, 0.41f, 0.50f, 1f));
            bool changed = ImGui.Checkbox(id, ref v);
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar();
            return changed;
        }

        // Tick box for a troop (all its tiers) or one tier; partly ticked troop = mixed box.
        private void DrawRecruitWantedBox(List<RecruitTier> tiers)
        {
            int n = 0, on = 0;
            foreach (var tr in tiers)
                if (tr.Troop != null)
                {
                    n++;
                    if (IsRecruitWanted(tr.Troop))
                        on++;
                }
            bool v = n > 0 && on == n;
            bool mixed = on > 0 && on < n;
            ImGui.BeginDisabled(n == 0);
            bool changed = TableCheckbox("##w", ref v);
            if (mixed)
            {
                // "Partly ticked": a filled square inside the empty box, as ImGui draws MixedValue.
                var min = ImGui.GetItemRectMin();
                float sz = ImGui.GetFrameHeight();
                float pad = MathF.Max(1f, MathF.Floor(sz / 3.6f));
                ImGui.GetWindowDrawList().AddRectFilled(min + new Vector2(pad, pad), min + new Vector2(sz - pad, sz - pad),
                    ImGui.GetColorU32(ImGuiCol.CheckMark), ImGui.GetStyle().FrameRounding);
            }
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(this.L("atlas.recruit_wanted_tip", "Mark on the atlas"));
            if (changed)
                foreach (var tr in tiers)
                    SetRecruitWanted(tr.Troop, v);
        }

        // Distance limit of a troop (all its tiers) or one tier: "Any" or the most maps away.
        private void DrawRecruitMaxAwayCell(List<RecruitTier> tiers)
        {
            ImGui.TableNextColumn();
            int max = -1;
            bool any = false, mixed = false;
            foreach (var tr in tiers)
            {
                if (tr.Troop == null)
                    continue;
                int m = RecruitMaxAwayOf(tr.Troop);
                mixed |= any && m != max;
                max = any ? Math.Max(max, m) : m;
                any = true;
            }
            if (!any)
                return;
            string format = mixed ? this.L("atlas.recruit_away_mixed", "mixed")
                : max < 0 ? this.L("atlas.recruit_away_any", "Any") : "%d";
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.DragInt("##away", ref max, 0.1f, -1, 999, format))
                foreach (var tr in tiers)
                    SetRecruitMaxAway(tr.Troop, max);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(this.L("atlas.recruit_away_tip",
                    "Mark only outposts at most this many maps away.\nDrag, or Ctrl+click to type: 0 = only those open now, -1 = any distance."));
        }

        // In a table ImGui applies the tree indent to the first column only ("On atlas"), so the tree
        // never pushes and each row indents its Troop cell by its depth itself.
        private static float RecruitTreeIndent(int depth) => depth * ImGui.GetStyle().IndentSpacing;

        // Tree label of a group/tier row; blue with the gain when an open outpost improves the army.
        private bool DrawRecruitTreeLabel(string name, RecruitAgg agg, bool hasChildren)
        {
            bool fits = agg.Gain > 0;
            string label = fits ? name + string.Format(CultureInfo.InvariantCulture, "  +{0:0.#}%", agg.Gain) : name;
            var flags = ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.NoTreePushOnOpen;
            if (!hasChildren)
                flags |= ImGuiTreeNodeFlags.Leaf;
            if (fits)
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.45f, 0.80f, 1f, 1f));
            else if (agg.Count == 0)
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.6f, 0.6f, 0.62f, 1f));
            // "###n": the visible label changes with the gain, the tree id must not (or it collapses).
            bool open = ImGui.TreeNodeEx(label + "###n", flags);
            if (fits || agg.Count == 0)
                ImGui.PopStyleColor();
            if (fits && ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Format(CultureInfo.InvariantCulture, this.L("atlas.recruit_team_gain",
                        "Recommended army: team strength +{0:0.#}%"), agg.Gain)
                    + (agg.Replaces != null ? "\n" + this.L("atlas.recruit_team_replaces", "replaces") + ": " + agg.Replaces : string.Empty));
            return open && hasChildren;
        }

        // First column: outposts of this troop / tier on the atlas right now.
        private static void DrawRecruitCountCell(RecruitAgg a)
        {
            ImGui.TableNextColumn();
            if (a.Count > 0)
                ImGui.TextUnformatted(a.Count.ToString(CultureInfo.InvariantCulture));
            else
                ImGui.TextColored(new Vector4(0.6f, 0.6f, 0.62f, 1f), "0");
        }

        private void DrawRecruitAggCells(RecruitAgg a, NumberFormatInfo nfi)
        {
            var dim = new Vector4(0.6f, 0.6f, 0.62f, 1f);
            ImGui.TableNextColumn();
            if (a.Units >= 0) ImGui.TextUnformatted(a.Units.ToString("#,0", nfi)); else ImGui.TextColored(dim, "—");
            ImGui.TableNextColumn();
            if (a.PowerMax <= 0) ImGui.TextColored(dim, "?");
            else ImGui.TextUnformatted(a.PowerMin == a.PowerMax
                ? a.PowerMax.ToString(CultureInfo.InvariantCulture)
                : a.PowerMin.ToString(CultureInfo.InvariantCulture) + "–" + a.PowerMax.ToString(CultureInfo.InvariantCulture));
            ImGui.TableNextColumn();
            if (a.BestTotal >= 0) ImGui.TextUnformatted(a.BestTotal.ToString("#,0", nfi)); else ImGui.TextColored(dim, "—");
            ImGui.TableNextColumn();
            if (a.MinGold >= 0) ImGui.TextUnformatted(a.MinGold.ToString("#,0", nfi)); else ImGui.TextColored(dim, "—");
            ImGui.TableNextColumn();
            if (a.Open > 0)
                ImGui.TextColored(new Vector4(0.55f, 0.85f, 0.45f, 1f),
                    this.L("atlas.recruit_state_open", "open") + " " + a.Open.ToString(CultureInfo.InvariantCulture));
            else if (a.Locked > 0)
                ImGui.TextColored(dim, this.L("atlas.recruit_state_locked", "locked"));
            else if (a.Count > 0)
                ImGui.TextColored(dim, this.L("atlas.recruit_state_done", "done"));
            else
                ImGui.TextColored(dim, "—");
        }

        // One outpost under its tier: click = route to it (click again = off).
        private void DrawRecruitOutpostRow(RecruitOutpost o, NumberFormatInfo nfi, int depth)
        {
            var dim = new Vector4(0.6f, 0.6f, 0.62f, 1f);
            bool sel = recruitSelected is { } s && s.Equals(o.Grid);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();   // "On atlas" — n/a for a single outpost
            ImGui.TableNextColumn();
            ImGui.PushID(o.Grid.X * 100003 + o.Grid.Y);
            bool fits = o.TeamGain > 0;
            string label = string.Format(CultureInfo.InvariantCulture, "{0} ({1}, {2})",
                this.L("atlas.recruit_grid", "Grid"), o.Grid.X, o.Grid.Y);
            if (fits)
            {
                label += string.Format(CultureInfo.InvariantCulture, "  +{0:0.#}%", o.TeamGain);
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.45f, 0.80f, 1f, 1f));
            }
            // Where a tree label at this depth would start: past the tick box and the arrow, so the
            // outposts sit visibly under their tier's name.
            var st = ImGui.GetStyle();
            float indent = RecruitTreeIndent(depth) + ImGui.GetFrameHeight() + st.ItemSpacing.X
                + ImGui.GetFontSize() + st.FramePadding.X * 2f;
            ImGui.Indent(indent);
            if (o.Address == IntPtr.Zero)
                label += "  (" + this.L("atlas.nav_remembered", "remembered") + ")";
            if (ImGui.Selectable(label, sel, ImGuiSelectableFlags.SpanAllColumns))
            {
                recruitSelected = sel ? null : o.Grid;
                if (!sel && o.Address == IntPtr.Zero)
                    this.PanTo(o.Grid, RecruitTroopName(o.Troop));   // unloaded: bring it on screen first
            }
            ImGui.Unindent(indent);
            if (fits)
                ImGui.PopStyleColor();
            if (ImGui.IsItemHovered())
            {
                string tip = RecruitTroopName(o.Troop);
                if (fits)
                    tip += "\n" + string.Format(CultureInfo.InvariantCulture, this.L("atlas.recruit_team_gain",
                        "Recommended army: team strength +{0:0.#}%"), o.TeamGain)
                        + (o.Replaces != null ? "\n" + this.L("atlas.recruit_team_replaces", "replaces") + ": " + o.Replaces : string.Empty);
                ImGui.SetTooltip(tip);
            }
            ImGui.PopID();
            ImGui.TableNextColumn();   // dimmed = beyond the troop's limit
            string away = o.Away >= 0 ? o.Away.ToString(CultureInfo.InvariantCulture) : "—";
            if (o.Away >= 0 && RecruitAwayOk(o)) ImGui.TextUnformatted(away); else ImGui.TextColored(dim, away);
            ImGui.TableNextColumn();
            if (o.Units >= 0) ImGui.TextUnformatted(o.Units.ToString("#,0", nfi)); else ImGui.TextColored(dim, "—");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(o.Troop != null ? o.Troop.Power.ToString(CultureInfo.InvariantCulture) : "?");
            ImGui.TableNextColumn();
            if (o.TotalPower >= 0) ImGui.TextUnformatted(o.TotalPower.ToString("#,0", nfi)); else ImGui.TextColored(dim, "—");
            ImGui.TableNextColumn();
            if (o.TotalGold >= 0) ImGui.TextUnformatted(o.TotalGold.ToString("#,0", nfi)); else ImGui.TextColored(dim, "—");
            if (o.Cost > 0 && ImGui.IsItemHovered())
                ImGui.SetTooltip(o.Cost.ToString(CultureInfo.InvariantCulture) + " " + this.L("atlas.recruit_gold_per_unit", "gold per unit"));
            ImGui.TableNextColumn();
            ImGui.TextColored(o.State == AtlasNodeState.AccessibleNow ? new Vector4(0.55f, 0.85f, 0.45f, 1f) : dim,
                RecruitStateText(this, o.State));
        }

        // Atlas overlay for the recruitment table:
        //  - ticked troops: a ring on every not-yet-done outpost of a ticked tier (routes come from
        //    the main node pass);
        //  - the single outpost clicked in the table: route + double ring + ray, as before.
        private void DrawRecruitRoute(
            List<(List<StdTuple2D<int>> path, uint color, float thickness)> pendingRoutes,
            bool routeReady,
            Dictionary<StdTuple2D<int>, StdTuple2D<int>> cameFrom,
            HashSet<StdTuple2D<int>> sources,
            ImDrawListPtr drawList,
            Vector2 playerLocation,
            float uiScale)
        {
            float th = MathF.Max(1.5f, uiScale * Settings.PathLineThickness * 2f);
            float rayTh = MathF.Max(2f, 2.5f * uiScale);
            var disp = ImGui.GetIO().DisplaySize;
            bool canRoute = routeReady && cameFrom != null && sources != null;

            // Ticked troops: a ring on each of their outposts. Their routes, hop pills and off-screen
            // pointers come from the main node pass (Atlas.cs, targetRecruit), like content targets.
            if (recruitWantedNodes.Count > 0)
            {
                var col = ImGuiHelper.Color(RecruitWantedColor);
                drawList.ChannelsSetCurrent(ChannelLines);
                foreach (var o in recruitOutposts)
                    if (recruitWantedNodes.Contains(o.Address))
                        drawList.AddCircle(NodeCenterAt(o.Address), 16f * uiScale, col, 0, rayTh);
            }

            if (recruitSelected is not { } target)
                return;
            if (!TryGetNodeCenter(target, out var targetC))
            {
                if (!memNodes.ContainsKey((target.X, target.Y)))
                    recruitSelected = null;   // outpost no longer on the atlas (a remembered one stays picked)
                return;
            }
            var pcol = ImGuiHelper.Color(RecruitPickedColor);
            drawList.ChannelsSetCurrent(ChannelLines);
            var ppath = canRoute ? PathFromAccessible(target, cameFrom, sources) : null;
            DrawRecruitTarget(pendingRoutes, drawList, playerLocation, disp, pcol, th, rayTh, uiScale, targetC, ppath);
            drawList.AddCircle(targetC, 16f * uiScale, pcol, 0, rayTh);
            drawList.AddCircle(targetC, 21f * uiScale, pcol, 0, MathF.Max(1f, rayTh * 0.5f));
        }

        // Route (+ entry ring) to one outpost and a ray from the player when the target is off-screen
        // (or when only the entry node is off-screen while the target is visible).
        private void DrawRecruitTarget(
            List<(List<StdTuple2D<int>> path, uint color, float thickness)> pendingRoutes,
            ImDrawListPtr drawList, Vector2 playerLocation, Vector2 disp, uint col, float th, float rayTh,
            float uiScale, Vector2 targetC, List<StdTuple2D<int>> path)
        {
            static bool Off(Vector2 p, Vector2 d) => p.X < 0 || p.Y < 0 || p.X > d.X || p.Y > d.Y;
            if (path != null && path.Count >= 2)
            {
                pendingRoutes.Add((path, col, th));
                if (TryGetNodeCenter(path[0], out var startC))
                {
                    if (Off(startC, disp) && !Off(targetC, disp))
                        drawList.AddLine(playerLocation, startC, col, rayTh);
                    drawList.AddCircle(startC, 16f * uiScale, ImGuiHelper.Color(new Vector4(0.2f, 1f, 0.2f, 1f)), 0, rayTh);
                }
            }
            if (Off(targetC, disp))
                drawList.AddLine(playerLocation, targetC, col, rayTh);
        }
    }
}
