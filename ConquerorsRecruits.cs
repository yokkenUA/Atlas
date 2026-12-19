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
    // (AccessibleNow); locked outposts still carry the troop row, so the troop is known atlas-wide.
    public sealed partial class Atlas
    {
        private const int RecruitRowByteOffset = 0x367;
        private const uint StatRecruitsRemaining = 0x716C;
        private static readonly long RecruitRefreshTicks = Stopwatch.Frequency / 2;

        private sealed class ConqRecruitRow
        {
            public int Row;
            public int Troop;      // ConquerorsTroopTypes row
            public int Cost;       // gold per unit
        }

        private sealed class RecruitOutpost
        {
            public IntPtr Address;
            public StdTuple2D<int> Grid;
            public AtlasNodeState State;
            public ConqTroop Troop;   // null if the row is unknown to conquerors.json
            public int Cost;
            public int Units;         // -1 = unknown (outpost not open for hire)
            public long TotalPower => Units > 0 && Troop != null ? (long)Units * Troop.Power : -1;
            public long TotalGold => Units > 0 ? (long)Units * Cost : -1;   // the whole stack is hired at once
            public double TeamGain = -1;   // % team-strength gain for the recommended army (team builder), -1 = none
            public string Replaces;        // army/reserve stack it would replace
        }

        private Dictionary<int, ConqRecruitRow> conqRecruitByRow;
        private readonly List<RecruitOutpost> recruitOutposts = new();
        private readonly Dictionary<IntPtr, string> recruitLabels = new();
        private long recruitNextRefresh;
        private int recruitStamp = -1;
        private StdTuple2D<int>? recruitSelected;   // grid of the outpost whose route is drawn
        private int recruitSortCol = 3;
        private bool recruitSortAsc;
        // Diagnostics of the last RefreshRecruitOutposts run.
        private long recruitDiagTicks;
        private int recruitDiagNodes, recruitDiagConqNodes, recruitDiagTroopOk, recruitDiagUnitsKnown;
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
            recruitDiagTicks = now;
            recruitDiagNodes = nodeCache.Count;
            recruitDiagConqNodes = recruitDiagUnitsKnown = recruitDiagTroopOk = 0;
            recruitDiagIds.Clear();
            recruitDiagBadRows.Clear();
            if (!ConqEnsureData() || conqRecruitByRow == null)
            {
                recruitDiagSkip = "troop data (conquerors.json) not loaded";
                return;
            }
            recruitDiagSkip = null;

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
                if (units > 0)
                    recruitDiagUnitsKnown++;
                var o = new RecruitOutpost
                {
                    Address = nd.Address,
                    Grid = nd.GridPosition,
                    State = nd.State,
                    Troop = troop,
                    Cost = rec?.Cost ?? 0,
                    Units = units,
                };
                recruitOutposts.Add(o);
                if (troop != null)
                    recruitLabels[nd.Address] = units > 0
                        ? RecruitTroopName(troop) + " ×" + units.ToString("#,0", nfi)
                        : RecruitTroopName(troop);
            }
        }

        private static string RecruitStateText(Atlas a, AtlasNodeState s) => s switch
        {
            AtlasNodeState.AccessibleNow => a.L("atlas.recruit_state_open", "open"),
            AtlasNodeState.CompletedBase => a.L("atlas.recruit_state_done", "done"),
            _ => a.L("atlas.recruit_state_locked", "locked"),
        };

        private int RecruitCompare(RecruitOutpost x, RecruitOutpost y)
        {
            // Offers that improve the recommended army always lead, best gain first.
            if ((x.TeamGain > 0) != (y.TeamGain > 0))
                return x.TeamGain > 0 ? -1 : 1;
            if (x.TeamGain > 0 && x.TeamGain != y.TeamGain)
                return y.TeamGain.CompareTo(x.TeamGain);
            int c = recruitSortCol switch
            {
                0 => string.Compare(x.Troop?.Name, y.Troop?.Name, StringComparison.OrdinalIgnoreCase),
                1 => x.Units.CompareTo(y.Units),
                2 => (x.Troop?.Power ?? 0).CompareTo(y.Troop?.Power ?? 0),
                3 => x.TotalPower.CompareTo(y.TotalPower),
                4 => x.TotalGold.CompareTo(y.TotalGold),
                5 => ((int)x.State == 1 ? 0 : (int)x.State == 0 ? 1 : 2).CompareTo((int)y.State == 1 ? 0 : (int)y.State == 0 ? 1 : 2),
                _ => 0,
            };
            if (!recruitSortAsc)
                c = -c;
            if (c == 0)   // stable-ish tie-break: best troop first, then grid
            {
                c = (y.Troop?.Power ?? 0).CompareTo(x.Troop?.Power ?? 0);
                if (c == 0)
                    c = x.Grid.X != y.Grid.X ? x.Grid.X.CompareTo(y.Grid.X) : x.Grid.Y.CompareTo(y.Grid.Y);
            }
            return c;
        }

        // Factions tab: every outpost on the atlas, sortable by troop / units / power per unit / total
        // power / gold / status. Clicking a row routes to that outpost on the atlas (click again = off).
        private void DrawRecruitTable()
        {
            ImGui.Separator();
            ImGui.TextUnformatted(this.L("atlas.recruit_title", "Recruitment outposts"));
            ImGui.Checkbox(this.L("atlas.recruit_labels", "Label recruitment outposts with their troop"), ref Settings.RecruitMapLabels);
            ImGui.SameLine();
            ImGui.Checkbox(this.L("atlas.recruit_open_only", "Open for hire only"), ref Settings.RecruitOpenOnly);
            Hint("atlas.recruit_hint", "Each Recruitment Outpost on the atlas hires out one troop type. Units and total power are known once the outpost is open for hire. Click a row to route to it.");

            int openCount = 0;
            foreach (var o in recruitOutposts)
                if (o.State == AtlasNodeState.AccessibleNow)
                    openCount++;
            ImGui.TextDisabled(this.L("atlas.recruit_count", "Outposts:") + " " + recruitOutposts.Count.ToString(CultureInfo.InvariantCulture)
                + " · " + this.L("atlas.recruit_state_open", "open") + " " + openCount.ToString(CultureInfo.InvariantCulture));
            if (recruitSelected is { } selG)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(this.L("atlas.recruit_clear_route", "Clear route")))
                    recruitSelected = null;
            }

            if (recruitOutposts.Count == 0)
            {
                ImGui.TextDisabled(this.L("atlas.recruit_none", "No recruitment outposts found (open the atlas)."));
                return;
            }

            float fs = ImGui.GetFontSize();
            var tflags = ImGuiTableFlags.Sortable | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV
                | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp;
            if (!ImGui.BeginTable("##recruits", 6, tflags, new Vector2(0f, fs * 20f)))
                return;
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_troop", "Troop"), ImGuiTableColumnFlags.WidthStretch, 3f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_units", "Units"), ImGuiTableColumnFlags.PreferSortDescending, 1f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_power", "Power"), ImGuiTableColumnFlags.PreferSortDescending, 1f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_total", "Total power"),
                ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending, 1.2f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_gold", "Gold"), ImGuiTableColumnFlags.None, 1.2f);
            ImGui.TableSetupColumn(this.L("atlas.recruit_col_status", "Status"), ImGuiTableColumnFlags.None, 1f);
            ImGui.TableHeadersRow();

            var specs = ImGui.TableGetSortSpecs();
            if (specs.SpecsCount > 0)
            {
                recruitSortCol = specs.Specs.ColumnIndex;
                recruitSortAsc = specs.Specs.SortDirection == ImGuiSortDirection.Ascending;
                specs.SpecsDirty = false;
            }
            foreach (var o in recruitOutposts)
            {
                var g = TeamRecruitGain(o.Troop, o.Units);
                o.TeamGain = g?.GainPct ?? -1;
                o.Replaces = g?.Replaces;
            }
            recruitOutposts.Sort(RecruitCompare);
            var teamCol = new Vector4(0.45f, 0.80f, 1f, 1f);

            var nfi = new NumberFormatInfo { NumberGroupSeparator = " " };
            var dim = new Vector4(0.6f, 0.6f, 0.62f, 1f);
            var openCol = new Vector4(0.55f, 0.85f, 0.45f, 1f);
            foreach (var o in recruitOutposts)
            {
                if (Settings.RecruitOpenOnly && o.State != AtlasNodeState.AccessibleNow)
                    continue;
                bool sel = recruitSelected is { } s && s.Equals(o.Grid);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.PushID(o.Grid.X * 100003 + o.Grid.Y);
                bool fits = o.TeamGain > 0;
                if (fits)
                    ImGui.PushStyleColor(ImGuiCol.Text, teamCol);
                string label = fits
                    ? RecruitTroopName(o.Troop) + string.Format(CultureInfo.InvariantCulture, "  +{0:0.#}%", o.TeamGain)
                    : RecruitTroopName(o.Troop);
                if (ImGui.Selectable(label, sel, ImGuiSelectableFlags.SpanAllColumns))
                    recruitSelected = sel ? null : o.Grid;
                if (fits)
                    ImGui.PopStyleColor();
                if (ImGui.IsItemHovered())
                {
                    string tip = string.Format(CultureInfo.InvariantCulture, "{0} ({1}, {2})",
                        this.L("atlas.recruit_grid", "Grid"), o.Grid.X, o.Grid.Y);
                    if (fits)
                        tip += "\n" + string.Format(CultureInfo.InvariantCulture, this.L("atlas.recruit_team_gain",
                            "Recommended army: team strength +{0:0.#}%"), o.TeamGain)
                            + (o.Replaces != null ? "\n" + this.L("atlas.recruit_team_replaces", "replaces") + ": " + o.Replaces : string.Empty);
                    ImGui.SetTooltip(tip);
                }
                ImGui.PopID();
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
                ImGui.TextColored(o.State == AtlasNodeState.AccessibleNow ? openCol : dim, RecruitStateText(this, o.State));
            }
            ImGui.EndTable();
        }

        // Route to the outpost picked in the table (same chevron route as search/hideout routes) plus
        // a ring on it; when the outpost is off-screen a ray from the player points at it.
        private void DrawRecruitRoute(
            List<(List<StdTuple2D<int>> path, uint color, float thickness)> pendingRoutes,
            bool routeReady,
            Dictionary<StdTuple2D<int>, StdTuple2D<int>> cameFrom,
            HashSet<StdTuple2D<int>> sources,
            ImDrawListPtr drawList,
            Vector2 playerLocation,
            float uiScale)
        {
            if (recruitSelected is not { } target)
                return;
            if (!TryGetNodeCenter(target, out var targetC))
            {
                recruitSelected = null;   // outpost no longer on the atlas
                return;
            }
            var col = ImGuiHelper.Color(new Vector4(1f, 0.55f, 0.1f, 1f));
            float th = MathF.Max(1.5f, uiScale * Settings.PathLineThickness * 2f);
            float rayTh = MathF.Max(2f, 2.5f * uiScale);
            var disp = ImGui.GetIO().DisplaySize;
            static bool Off(Vector2 p, Vector2 d) => p.X < 0 || p.Y < 0 || p.X > d.X || p.Y > d.Y;

            drawList.ChannelsSetCurrent(ChannelLines);
            if (routeReady && cameFrom != null && sources != null)
            {
                var path = PathFromAccessible(target, cameFrom, sources);
                if (path != null && path.Count >= 2)
                {
                    pendingRoutes.Add((path, col, th));
                    // Entry node (where the run starts): ring, and a ray when it is off-screen too.
                    if (TryGetNodeCenter(path[0], out var startC))
                    {
                        if (Off(startC, disp) && !Off(targetC, disp))
                            drawList.AddLine(playerLocation, startC, col, rayTh);
                        drawList.AddCircle(startC, 16f * uiScale, ImGuiHelper.Color(new Vector4(0.2f, 1f, 0.2f, 1f)), 0, rayTh);
                    }
                }
            }
            if (Off(targetC, disp))
                drawList.AddLine(playerLocation, targetC, col, rayTh);
            drawList.AddCircle(targetC, 16f * uiScale, col, 0, rayTh);
            drawList.AddCircle(targetC, 21f * uiScale, col, 0, MathF.Max(1f, rayTh * 0.5f));
        }
    }
}
