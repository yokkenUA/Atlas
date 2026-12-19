namespace Atlas
{
    using GameHelper;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Numerics;
    using System.Threading;
    using System.Threading.Tasks;

    // Battle planner UI: summary window, army-card labels, settings section, debug tree.
    public sealed partial class Atlas
    {
        private readonly object conqPlanLock = new();
        private CancellationTokenSource conqPlanCts;
        private string conqPlanSig;                 // signature the running/finished plan was started for
        private ConqPlanResult conqPlanResult;      // result for conqResultSig (published under conqPlanLock)
        private string conqResultSig;
        private string conqCurrentSig;
        private ConqSimResult? conqCurrent;
        private bool conqDragging;
        private int conqLastPlanPasses;
        private double conqLastPlanMs;

        // Whether the planner may run: enabled in settings and the Conquerors plugin is not enabled.
        private bool ConqPlannerAllowed() => Settings.ConquerorsPlanner && !ConqPluginIsEnabled();

        // Called early in DrawUIInner (before the atlas-visible exit) with its own cheap area check.
        private void DrawConquerorsPlanner()
        {
            try
            {
                if (!Settings.ConquerorsPlanner || !ConqInBattleArea())
                {
                    conqBattle = null;
                    return;
                }
                if (!ConqPlannerAllowed())
                    return;
                var state = ConqPoll();
                if (state == null)
                    return;

                ConqEnsurePlan(state);
                ConqEnsureCurrent(state);

                // The atlas per-frame UI caches are cleared later in the frame; clear them before rect math.
                frameBaseCache.Clear();
                parentOffsetCache.Clear();

                ConqPlanResult plan;
                lock (conqPlanLock)
                    plan = conqResultSig == conqPlanSig ? conqPlanResult : null;

                if (Settings.ConquerorsShowWindow)
                    DrawConqWindow(state, plan);
                if (Settings.ConquerorsCardLabels && state.Roster != null && plan != null)
                    DrawConqMarks(state, plan);
            }
            catch (Exception ex)
            {
                ConqWarnOnce("draw:" + ex.GetType().Name, "Conquerors planner draw failed: " + ex.Message);
            }
        }

        private static ConqStackAt[] ConqToStacks(List<ConqPlaced> placed) =>
            placed.Select(p => new ConqStackAt { T = p.T, Count = p.Count, Row = p.Row, Col = p.Col }).ToArray();

        // Restarts the background search whenever cols/enemy/roster change; stale results are dropped.
        private void ConqEnsurePlan(ConqBattle state)
        {
            if (state.Roster == null || state.Enemy.Count == 0)
            {
                conqPlanCts?.Cancel();
                conqPlanSig = null;
                return;
            }
            if (state.Sig == conqPlanSig)
                return;

            conqPlanCts?.Cancel();
            conqPlanCts?.Dispose();
            conqPlanCts = CancellationTokenSource.CreateLinkedTokenSource(DisableToken);
            var ct = conqPlanCts.Token;
            string sig = state.Sig;
            conqPlanSig = sig;
            // Immutable snapshot for the worker.
            var roster = state.Roster.Select(c => new ConqRosterStack { T = c.T, Count = c.Count }).ToArray();
            var enemy = ConqToStacks(state.Enemy);
            int cols = state.Cols;
            int blocked = state.SiegeSlot;
            Task.Run(() =>
            {
                try
                {
                    var r = ConqPlanner.Plan(roster, enemy, cols, blocked, ct);
                    if (ct.IsCancellationRequested)
                        return;
                    lock (conqPlanLock)
                    {
                        conqPlanResult = r;
                        conqResultSig = sig;
                        conqLastPlanPasses = r.Passes;
                        conqLastPlanMs = r.Ms;
                    }
                }
                catch (Exception ex)
                {
                    ConqWarnOnce("plan:" + ex.GetType().Name, "Conquerors planner failed: " + ex.Message);
                }
            }, ct);
        }

        // Model score of the placement the player currently has (cheap: one simulation per change).
        private void ConqEnsureCurrent(ConqBattle state)
        {
            if (state.Own.Count == 0 || state.Enemy.Count == 0)
            {
                conqCurrent = null;
                conqCurrentSig = null;
                return;
            }
            string sig = state.Sig + "#" + string.Join(",", state.Own.Select(o => $"{o.Row}.{o.Col}:{o.Id}:{o.Count}"));
            if (sig == conqCurrentSig)
                return;
            conqCurrentSig = sig;
            conqCurrent = ConqModel.Simulate(ConqToStacks(state.Own), ConqToStacks(state.Enemy), state.Cols, null);
        }

        private string ConqCellText(ConqTroop t, int count) =>
            string.IsNullOrEmpty(t.Name) ? t.Id : t.Name + t.RankSuffix + " ×" + count;

        // Grid: back row on top, columns left→right in screen order (column 0 is the rightmost).
        private void DrawConqGrid(string id, int cols, Func<int, int, string> cellText)
        {
            if (!ImGui.BeginTable(id, cols, ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit))
                return;
            for (int row = 0; row <= 1; row++)
            {
                ImGui.TableNextRow();
                for (int c = cols - 1; c >= 0; c--)
                {
                    ImGui.TableNextColumn();
                    var text = cellText(row, c);
                    if (text == null)
                        ImGui.TextDisabled(this.L("atlas.conq.empty", "—"));
                    else
                        ImGui.TextUnformatted(text);
                }
            }
            ImGui.EndTable();
        }

        private string ConqVerdict(ConqSimResult r) =>
            this.LF("atlas.conq.verdict", "{0}, {1}: {2:+0.00;-0.00;0.00}",
                r.Win ? this.L("atlas.conq.win", "win") : this.L("atlas.conq.lose", "lose"),
                this.L("atlas.conq.score", "score"), r.Score);

        private void DrawConqWindow(ConqBattle state, ConqPlanResult plan)
        {
            if (Settings.ConquerorsWindowPos is { } pos)
            {
                ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
            }
            else if (ConqElementRect(state.PanelAddress, out var pp, out var ps))
            {
                ImGui.SetNextWindowPos(new Vector2(pp.X + ps.X + 12f, pp.Y), ImGuiCond.Always);
            }
            else
            {
                ImGui.SetNextWindowPos(new Vector2(40f, 120f), ImGuiCond.Always);
            }

            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.07f, 0.075f, 0.085f, 0.94f));
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.24f, 0.22f, 0.17f, 1f));
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse
                | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings;
            bool visible = ImGui.Begin("###atlas_conq", flags);
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(2);
            // A drag pins the window where it was dropped (same pattern as the faction window).
            if (ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                conqDragging = true;
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                conqDragging = false;
            if (conqDragging && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 2f))
                Settings.ConquerorsWindowPos = ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta;
            if (!visible)
            {
                ImGui.End();
                return;
            }

            var gold = new Vector4(0.85f, 0.72f, 0.35f, 1f);
            int cols = state.Cols;

            ImGui.TextColored(gold, this.L("atlas.conq.title", "Battle planner"));
            ImGui.Separator();

            ImGui.TextUnformatted(this.L("atlas.conq.enemy", "Enemy"));
            var enemyAt = new Dictionary<(int, int), ConqPlaced>();
            foreach (var e in state.Enemy)
                enemyAt[(e.Row, e.Col)] = e;
            DrawConqGrid("##conqEnemy", cols, (r, c) =>
                enemyAt.TryGetValue((r, c), out var e) ? ConqCellText(e.T, e.Count) : null);

            ImGui.Spacing();
            ImGui.TextUnformatted(this.L("atlas.conq.suggested_grid", "Suggested placement"));
            if (state.Roster == null)
            {
                ImGui.TextDisabled(this.L("atlas.conq.no_army", "Army panel not found"));
            }
            else if (plan == null)
            {
                ImGui.TextDisabled(state.Enemy.Count == 0
                    ? this.L("atlas.conq.no_enemy", "No enemy deployment")
                    : this.L("atlas.conq.computing", "Calculating…"));
            }
            else
            {
                var sugAt = new Dictionary<(int, int), ConqStackAt>();
                foreach (var s in plan.Placement)
                    sugAt[(s.Row, s.Col)] = s;
                DrawConqGrid("##conqSug", cols, (r, c) =>
                    sugAt.TryGetValue((r, c), out var s) ? ConqCellText(s.T, s.Count) : null);
                ImGui.Spacing();
                ImGui.TextUnformatted(this.L("atlas.conq.suggested", "Suggested") + ": " + ConqVerdict(plan.Sim));
            }
            if (conqCurrent is { } cur)
                ImGui.TextUnformatted(this.L("atlas.conq.current", "Current placement") + ": " + ConqVerdict(cur));
            if (state.SiegeVisible)
                ImGui.TextDisabled(this.L("atlas.conq.siege", "Siege weapon slot is not modelled — keep its square free."));
            ImGui.End();
        }

        // Okabe-Ito colour-blind-safe palette (RGB); index k = stack number k+1.
        private static readonly Vector4[] ConqPalette =
        {
            new(0.902f, 0.624f, 0f, 1f),       // orange
            new(0.337f, 0.706f, 0.914f, 1f),   // sky blue
            new(0f, 0.620f, 0.451f, 1f),       // bluish green
            new(0.941f, 0.894f, 0.259f, 1f),   // yellow
            new(0f, 0.447f, 0.698f, 1f),       // blue
            new(0.835f, 0.369f, 0f, 1f),       // vermillion
            new(0.800f, 0.475f, 0.655f, 1f),   // reddish purple
            new(1f, 1f, 1f, 1f),               // white
        };

        // Numbered badge (white rim, fill = colour, number readable by luminance) plus an optional check mark.
        private static void DrawConqBadge(ImDrawListPtr dl, Vector2 center, int number, Vector4 color, bool done)
        {
            var text = number.ToString();
            var ts = ImGui.CalcTextSize(text);
            float r = MathF.Max(ts.X, ts.Y) * 0.5f + 5f;
            dl.AddCircleFilled(center, r + 1.5f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.95f)), 20);
            dl.AddCircleFilled(center, r, ImGui.GetColorU32(color), 20);
            float lum = 0.299f * color.X + 0.587f * color.Y + 0.114f * color.Z;
            var fg = lum > 0.5f ? new Vector4(0f, 0f, 0f, 1f) : new Vector4(1f, 1f, 1f, 1f);
            dl.AddText(center - ts * 0.5f, ImGui.GetColorU32(fg), text);
            if (done)
            {
                var c = center + new Vector2(r + 10f, 0f);
                var shadow = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.9f));
                var col = ImGui.GetColorU32(color);
                var p0 = c + new Vector2(-6f, 0f);
                var p1 = c + new Vector2(-2f, 5f);
                var p2 = c + new Vector2(7f, -6f);
                dl.AddLine(p0, p1, shadow, 6f);
                dl.AddLine(p1, p2, shadow, 6f);
                dl.AddLine(p0, p1, col, 3f);
                dl.AddLine(p1, p2, col, 3f);
            }
        }

        // Card outline + number (foreground list) and ground slot rectangle + number (background list).
        private void DrawConqMarks(ConqBattle state, ConqPlanResult plan)
        {
            // Cards <-> suggested stacks by (id,count), greedily; numbers follow card order.
            var free = new List<ConqStackAt>(plan.Placement);
            var fg = ImGui.GetForegroundDrawList();
            var bgl = ImGui.GetBackgroundDrawList();
            bool groundOk = state.GeometryOk && ConqUpdateCamera();
            for (int i = 0; i < state.Roster.Count && i < ConqPalette.Length; i++)
            {
                var card = state.Roster[i];
                int k = free.FindIndex(s => s.T.Id == card.Id && s.Count == card.Count);
                if (k < 0)
                    continue;
                var st = free[k];
                free.RemoveAt(k);
                var color = ConqPalette[i];
                var u32 = ImGui.GetColorU32(color);
                bool done = state.Own.Any(o => o.Row == st.Row && o.Col == st.Col && o.Id == card.Id && o.Count == card.Count);

                if (ConqElementRect(card.Address, out var pos, out var size))
                {
                    fg.AddRect(pos, pos + size, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.8f)), 3f, ImDrawFlags.None, 5f);
                    fg.AddRect(pos, pos + size, u32, 3f, ImDrawFlags.None, 3f);
                    DrawConqBadge(fg, pos + size * 0.5f, i + 1, color, done);   // centred: unambiguous between rows
                }

                if (!groundOk)
                    continue;
                var a = Vector2.Normalize(state.EnemyPt - state.OwnPt);
                var p = new Vector2(-a.Y, a.X);
                var c = ConqSlotGrid(state, true, st.Row, st.Col);
                var pl = a * (state.CellLen * 0.5f * ConqSquareAlongFrac);
                var pw = p * (state.CellWid * 0.5f * ConqSquareAcrossFrac);
                var corners = new[]
                {
                    ConqGridToScreen(c - pw - pl), ConqGridToScreen(c + pw - pl),
                    ConqGridToScreen(c + pw + pl), ConqGridToScreen(c - pw + pl),
                };
                bgl.AddPolyline(ref corners[0], 4, u32, ImDrawFlags.Closed, 3f);
                DrawConqBadge(bgl, ConqGridToScreen(c), i + 1, color, done);
            }
        }

        // Settings → Factions: no planner controls (all defaults on); only says why it is off, if it is.
        private void DrawConquerorsSettings()
        {
            if (!ConqPluginIsEnabled())
                return;
            ImGui.Spacing();
            Hint("atlas.conq.status_off", "Conquerors plugin is enabled — Atlas battle planner is off.");
            if (conqDetectSource == "none")
                Hint("atlas.conq.status_unknown", "Could not determine whether the Conquerors plugin is enabled — planner stays off.");
        }

        // Former settings Debug tree, kept for a quick re-enable while developing.
        private void DrawConquerorsDebug()
        {
            {
                var s = conqBattle;
                ImGui.TextUnformatted($"detect: {conqDetectSource} enabled={conqPluginEnabled}");
                ImGui.TextUnformatted($"planner: {conqLastPlanMs:0.0} ms, {conqLastPlanPasses} passes");
                if (s == null)
                {
                    ImGui.TextUnformatted("battle: none " + conqLastFail);
                }
                else
                {
                    ImGui.TextUnformatted($"cols={s.Cols} siege={s.SiegeVisible} siegeSlot={s.SiegeSlot} sig={s.Sig}");
                    ImGui.TextUnformatted($"ownPt={s.OwnPt} enemyPt={s.EnemyPt} cell={s.CellLen}x{s.CellWid} gap={s.GapRow}/{s.GapCol} geometryOk={s.GeometryOk}");
                    ImGui.TextUnformatted($"camera ok={conqCamOk} viewport={conqCamViewport}");
                    if (s.GeometryOk)
                    {
                        for (int r = 0; r <= 1; r++)
                            for (int c = 0; c < s.Cols; c++)
                                ImGui.TextUnformatted($"slot own r{r} c{c} = {ConqSlotGrid(s, true, r, c)}");
                    }
                    foreach (var e in s.Enemy)
                        ImGui.TextUnformatted($"enemy r{e.Row} c{e.Col} #{e.Index} {e.Id} x{e.Count}");
                    foreach (var e in s.Own)
                        ImGui.TextUnformatted($"own   r{e.Row} c{e.Col} #{e.Index} {e.Id} x{e.Count}");
                    if (s.Roster == null)
                        ImGui.TextUnformatted("roster: not found");
                    else
                        foreach (var c in s.Roster)
                            ImGui.TextUnformatted($"card {c.Id} x{c.Count} placed={c.Placed}");
                }
            }
        }
    }
}
