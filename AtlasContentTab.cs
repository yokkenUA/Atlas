namespace Atlas
{
    using GameOffsets.Natives;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;
    using System.Text.RegularExpressions;

    // "Content" tab under the Hideouts tab on the atlas side panel: the maps matching the current
    // Maps content selection / search (loaded and remembered), with biome, content icons and the
    // distance in maps from the accessible frontier; sorted by that distance. Clicking a row pans
    // the atlas to that map (AtlasPan). Hops run over the live connection graph plus the remembered
    // links, so remembered maps the client no longer has get a distance too.
    public sealed partial class Atlas
    {
        private bool ctPanelOpen;
        private bool ctGameWasOpen;
        private string ctHopsKey;
        private readonly Dictionary<(int X, int Y), int> ctHops = new();
        private readonly List<(StdTuple2D<int> Grid, string Name, bool Loaded, string[] Contents, byte Biome, int Hops, string Why, Vector4 WhyColor)> ctRows = new();
        // Content column filter (dropdown in its header): only rows holding this content; null = all.
        private string ctContentFilter;
        private string ctTargetFilter;   // Target column filter (its dropdown header), by the shown label
        private readonly SortedDictionary<string, (int Count, Vector4 Color)> ctTargetCounts = new(StringComparer.Ordinal);
        private readonly List<int> ctView = new();
        private readonly SortedDictionary<string, int> ctContentCounts = new(StringComparer.Ordinal);
        // Map column filter (text box in its header): a case-insensitive regex on the map name, so
        // "bluff|mesa" lists both; text that is not a valid regex matches as plain text.
        private string ctNameFilter = string.Empty;
        private string ctNameFilterText;
        private Regex ctNameRegex;
        private bool ctNameRegexBad;

        // The tab lists every map the overlay routes to: Maps content / search hits plus the targets
        // of the other tabs (content groups, unique / lineage / arbiter maps, ticked recruits).
        private bool ContentTabWanted => FindActive || !string.IsNullOrWhiteSpace(Settings.SearchQuery)
            || Settings.DrawLinesToUniqueMaps || Settings.PathToLineageMaps || Settings.PathToArbiterMaps
            || recruitWantedNodes.Count > 0 || recruitWantedRemembered.Count > 0
            || (Settings.ContentGroups?.Exists(g => g.DrawPaths && g.Contents is { Count: > 0 } && g.Contents.Exists(e => e.DrawPath)) ?? false);

        private static Vector4 ColorFromU32(uint c) =>
            new((c & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, ((c >> 16) & 0xFF) / 255f, 1f);

        // Why a node is a target (same precedence as the overlay's route colour), null = not a target.
        private (string Why, Vector4 Color)? TargetReason(in NodeData nd, bool filtering, List<string> terms)
        {
            if (!nd.Drawable || nd.State == AtlasNodeState.CompletedBase)
                return null;
            bool content = this.MatchContentRoute(in nd, out var entry, out var grp);
            if (filtering && (terms.Count == 0 || NodeMatchesTerms(nd.MapName, nd.ContentNames, terms)) && MatchesFind(nd.ContentNames, nd.BiomeId))
                return (this.L("atlas.content_why_search", "Maps content"), content ? entry.LineColor : ColorFromU32(SearchLineColor));
            if (content)
            {
                // Same label as the settings list: localized map name / map-mod text / content name.
                string label = entry != null ? this.ContentEntryDisplayName(entry) : null;
                return (!string.IsNullOrEmpty(label) ? label : grp?.Name ?? "?", entry?.LineColor ?? ColorFromU32(SearchLineColor));
            }
            if (Settings.DrawLinesToUniqueMaps && string.Equals(nd.MapInfo?.Type, "unique", StringComparison.OrdinalIgnoreCase))
                return (this.L("atlas.content_why_unique", "Unique map"), ColorFromU32(UniqueLineColor));
            if (Settings.PathToLineageMaps && (nd.MapInfo?.HasTag("lineage") ?? false))
                return (this.L("atlas.content_why_lineage", "Lineage"), ColorFromU32(LineageLineColor));
            if (Settings.PathToArbiterMaps && (nd.MapInfo?.HasTag("arbiter") ?? false))
                return (this.L("atlas.content_why_arbiter", "Arbiter"), ColorFromU32(ArbiterLineColor));
            if (recruitWantedGrids.Contains((nd.GridPosition.X, nd.GridPosition.Y)))
                return (this.L("atlas.content_why_recruit", "Recruit"), RecruitWantedColor);
            return null;
        }

        // Remember the live links of every loaded node (for distances to unloaded maps). MERGED into the
        // remembered ones, never written over them: a node at the edge of the loaded area gets only
        // its edges to other loaded nodes from the game. Runs once per new live graph (cache stamp).
        private Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> learnedGraph;

        private void MemoryLearnEdges(Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> graph)
        {
            if (graph == null || !Settings.RememberAtlas || ReferenceEquals(graph, learnedGraph))
                return;
            learnedGraph = graph;
            foreach (var kv in graph)
            {
                if (!memNodes.TryGetValue((kv.Key.X, kv.Key.Y), out var m))
                    continue;
                var old = m.Links ?? Array.Empty<int>();
                int extra = 0;
                foreach (var n in kv.Value)
                    if (!HasLink(old, n.X, n.Y))
                        extra++;
                if (extra == 0)
                    continue;
                var links = new int[old.Length + (extra * 2)];
                old.CopyTo(links, 0);
                int k = old.Length;
                foreach (var n in kv.Value)
                    if (!HasLink(old, n.X, n.Y))
                    {
                        links[k++] = n.X;
                        links[k++] = n.Y;
                    }

                m.Links = links;
                this.MemChanged();
            }
        }

        private static bool HasLink(int[] links, int x, int y)
        {
            for (int i = 0; i + 1 < links.Length; i += 2)
                if (links[i] == x && links[i + 1] == y)
                    return true;
            return false;
        }

        private void RefreshContentRows()
        {
            this.RefreshFindCounts();
            // Rebuilt when the remembered facts change (ViewStamp), not when panning loads nodes.
            string key = findFoundKey + "|" + this.ViewStamp.ToString(CultureInfo.InvariantCulture) + "|"
                + Settings.DrawLinesToUniqueMaps + Settings.PathToLineageMaps + Settings.PathToArbiterMaps
                + "|" + string.Join(",", Settings.RecruitWanted ?? new List<string>())
                + "|" + string.Join(",", Settings.RecruitWantedAbilities ?? new List<string>())
                + "|" + this.RecruitWantedKey();
            if (key == ctHopsKey)
                return;
            ctHopsKey = key;

            var (cameFrom, sources) = this.PoolRouteTree();
            var vc = this.ScreenToGrid(ImGui.GetIO().DisplaySize * 0.5f) ?? Vector2.Zero;
            ctRows.Clear();
            bool filtering = FindActive || !string.IsNullOrWhiteSpace(Settings.SearchQuery);
            var terms = SearchTerms();
            foreach (var (nd, loaded) in PoolNodes())
            {
                if (this.TargetReason(in nd, filtering, terms) is not { } why)
                    continue;
                var path = PathFromAccessible(nd.GridPosition, cameFrom, sources);
                if (path == null)
                    continue;   // no known route: beyond the explored atlas, the pan has nothing to aim by
                ctRows.Add((nd.GridPosition, nd.MapName, loaded, nd.ContentNames, nd.BiomeId, path == null ? -1 : path.Count - 1, why.Why, why.Color));
            }

            ctRows.Sort((a, b) =>
            {
                int ha = a.Hops < 0 ? int.MaxValue : a.Hops, hb = b.Hops < 0 ? int.MaxValue : b.Hops;
                if (ha != hb)
                    return ha.CompareTo(hb);
                return Vector2.DistanceSquared(new Vector2(a.Grid.X, a.Grid.Y), vc)
                    .CompareTo(Vector2.DistanceSquared(new Vector2(b.Grid.X, b.Grid.Y), vc));
            });
        }

        // Drawn after the Hideouts tab (DrawUI, atlas open, castle list closed).
        private void DrawContentWindow()
        {
            if (!this.ContentTabWanted)
            {
                ctPanelOpen = false;
                return;
            }

            if (!this.TryGetSidePanel(out var panel, out var tabs, out float tabW))
            {
                return;
            }

            bool gameOpen = panel.Width > tabW * 3f;
            if (gameOpen)
            {
                hoGameOpenSize = new Vector2(tabs.X - panel.X, panel.Height);
                if (!ctGameWasOpen)
                    ctPanelOpen = false;
            }

            ctGameWasOpen = gameOpen;
            this.RefreshContentRows();

            float gap = tabW * 0.04f;
            var btnSize = new Vector2(tabW, tabW * 0.72f);
            var btnPos = new Vector2(tabs.X, tabs.Bottom + gap);
            if (Settings.ShowHideoutRewardsWindow)
                btnPos.Y += btnSize.Y + gap;
            int loaded = ctRows.Count(t => this.GridLoaded(t.Grid));
            if (this.DrawSideTab("##AtlasContentTab", btnPos, btnSize, tabW, this.L("atlas.content_tab", "Content"),
                    ctRows.Count.ToString(CultureInfo.InvariantCulture),
                    ctRows.Count > 0 ? new Vector4(0.45f, 0.85f, 1f, 1f) : new Vector4(0.6f, 0.6f, 0.6f, 1f), null, ctPanelOpen,
                    this.LF("atlas.content_tab_hint2", "Maps the overlay routes to (Maps content and the other tabs): {0} ({1} loaded by the game now). Click to open the list.",
                        ctRows.Count, loaded)))
            {
                ctPanelOpen = !ctPanelOpen;
                if (ctPanelOpen)
                    hoPanelOpen = false;
            }

            if (!ctPanelOpen)
            {
                return;
            }

            bool began = this.BeginSidePanel("##AtlasContentPanel", panel, tabs, tabW, gameOpen, this.L("atlas.content_title", "Maps with content"), ref ctPanelOpen);
            if (began)
                this.DrawContentBody();
            ImGui.End();
        }

        private void DrawContentBody()
        {
            if (panTarget.HasValue)
            {
                if (ImGui.Button(this.L("atlas.nav_stop", "Stop") + "##ctstop"))
                    this.PanStop(null);
                ImGui.SameLine();
                ImGui.TextUnformatted(this.LF("atlas.nav_going", "Going to {0}...", panTargetName));
            }
            else if (!string.IsNullOrEmpty(panStatus))
                ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), panStatus);
            else
                ImGui.TextDisabled(this.L("atlas.content_hint", "Click a map to move the atlas to it."));

            float iconH = ImGui.GetTextLineHeight();

            // Contents present in the table (pickable ones, as the column shows them) + the filtered view.
            // Each dropdown lists what the table holds; a filter whose value left the table resets.
            ctContentCounts.Clear();
            ctTargetCounts.Clear();
            foreach (var r in ctRows)
            {
                if (r.Contents != null)
                    foreach (var c in r.Contents.Distinct())
                        if (IsPickableContent(c))
                            ctContentCounts[c] = ctContentCounts.TryGetValue(c, out int n) ? n + 1 : 1;
                ctTargetCounts[r.Why ?? "?"] = ctTargetCounts.TryGetValue(r.Why ?? "?", out var t) ? (t.Count + 1, t.Color) : (1, r.WhyColor);
            }
            if (ctContentFilter != null && !ctContentCounts.ContainsKey(ctContentFilter))
                ctContentFilter = null;
            if (ctTargetFilter != null && !ctTargetCounts.ContainsKey(ctTargetFilter))
                ctTargetFilter = null;
            this.UpdateNameFilter();
            ctView.Clear();
            for (int i = 0; i < ctRows.Count; i++)
            {
                var r = ctRows[i];
                if (!this.NameFilterMatches(r.Name))
                    continue;
                if (ctContentFilter != null && (r.Contents == null || Array.IndexOf(r.Contents, ctContentFilter) < 0))
                    continue;
                if (ctTargetFilter != null && (r.Why ?? "?") != ctTargetFilter)
                    continue;
                ctView.Add(i);
            }

            if (!ImGui.BeginTable("##ctmaps", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY))
                return;
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(this.L("atlas.content_col_map", "Map"), ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_biome", "Biome"), ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_content", "Content"), ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_why", "Target"), ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_away", "Maps away"), ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Maps away").X + 8f);

            // Header row by hand: the Content header is a dropdown filter.
            ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
            for (int col = 0; col < 5; col++)
            {
                if (!ImGui.TableSetColumnIndex(col))
                    continue;
                if (col == 0)
                    this.DrawNameFilterHeader();
                else if (col == 2)
                    this.DrawContentFilterHeader(iconH);
                else if (col == 3)
                    this.DrawTargetFilterHeader();
                else
                    ImGui.TableHeader(ImGui.TableGetColumnName(col));
            }

            var clipper = new ImGuiListClipper();
            unsafe
            {
                var cp = new ImGuiListClipperPtr(&clipper);
                cp.Begin(ctView.Count);
                while (cp.Step())
                    for (int i = cp.DisplayStart; i < cp.DisplayEnd; i++)
                        this.DrawContentRow(ctView[i], iconH);
                cp.End();
            }

            ImGui.EndTable();
        }

        private void UpdateNameFilter()
        {
            if (ctNameFilter == ctNameFilterText)
                return;
            ctNameFilterText = ctNameFilter;
            ctNameRegex = null;
            ctNameRegexBad = false;
            string text = ctNameFilter.Trim();
            if (text.Length == 0)
                return;
            try
            {
                ctNameRegex = new Regex(text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
            }
            catch (ArgumentException)
            {
                ctNameRegexBad = true;   // half-typed pattern like "(blu": match it as plain text meanwhile
            }
        }

        private bool NameFilterMatches(string name)
        {
            string text = ctNameFilterText?.Trim();
            if (string.IsNullOrEmpty(text))
                return true;
            name ??= string.Empty;
            if (ctNameRegex == null)
                return name.Contains(text, StringComparison.OrdinalIgnoreCase);
            try
            {
                return ctNameRegex.IsMatch(name);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        // Map column header: its name and a text box filling the rest of the cell.
        private void DrawNameFilterHeader()
        {
            ImGui.TextUnformatted(ImGui.TableGetColumnName(0));
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1f);
            bool on = ctNameFilter.Length > 0;
            ImGui.PushStyleColor(ImGuiCol.FrameBg, on ? new Vector4(0.10f, 0.25f, 0.35f, 1f) : new Vector4(0.20f, 0.17f, 0.10f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Border, ctNameRegexBad ? new Vector4(0.9f, 0.35f, 0.3f, 1f) : new Vector4(0.62f, 0.50f, 0.28f, 1f));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4f, 1f));
            ImGui.InputTextWithHint("##ctname", this.L("atlas.content_name_filter_hint", "filter"), ref ctNameFilter, 256);
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(2);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(this.L("atlas.content_name_filter_tip",
                    "Show only maps whose name matches. Case does not matter; | separates alternatives (bluff|mesa); "
                    + "regular expressions work (^the, tower$)."));
        }

        // Content column header: a combo listing the contents in the table (icon, name, maps).
        private void DrawContentFilterHeader(float iconH)
        {
            string all = this.L("atlas.content_col_content", "Content");
            string preview = ctContentFilter == null ? all : LocalizedName(ctContentFilter);
            if (!BeginFilterCombo("##ctfilter", preview, ctContentFilter != null))
            {
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(this.L("atlas.content_filter_hint", "Show only maps with one content"));
                return;
            }

            if (ImGui.Selectable(this.LF("atlas.content_filter_all", "All ({0})", ctRows.Count), ctContentFilter == null))
                ctContentFilter = null;
            foreach (var kv in ctContentCounts.OrderBy(k => LocalizedName(k.Key), StringComparer.CurrentCultureIgnoreCase))
            {
                ImGui.PushID(kv.Key);
                if (!this.DrawContentIconInline(kv.Key, iconH))
                    ImGui.Dummy(new Vector2(iconH, iconH));
                ImGui.SameLine(0f, 4f);
                if (ImGui.Selectable(LocalizedName(kv.Key) + "  (" + kv.Value.ToString(CultureInfo.InvariantCulture) + ")", ctContentFilter == kv.Key))
                    ctContentFilter = kv.Key;
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }

        // Target column header: a combo listing the targets in the table (in their route colour).
        private void DrawTargetFilterHeader()
        {
            string all = this.L("atlas.content_col_why", "Target");
            if (!BeginFilterCombo("##cttarget", ctTargetFilter ?? all, ctTargetFilter != null))
            {
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(this.L("atlas.content_target_filter_hint", "Show only maps of one target"));
                return;
            }

            if (ImGui.Selectable(this.LF("atlas.content_filter_all", "All ({0})", ctRows.Count) + "##tall", ctTargetFilter == null))
                ctTargetFilter = null;
            foreach (var kv in ctTargetCounts.OrderBy(k => k.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                ImGui.PushID("t" + kv.Key);
                ImGui.PushStyleColor(ImGuiCol.Text, kv.Value.Color);
                if (ImGui.Selectable(kv.Key + "  (" + kv.Value.Count.ToString(CultureInfo.InvariantCulture) + ")", ctTargetFilter == kv.Key))
                    ctTargetFilter = kv.Key;
                ImGui.PopStyleColor();
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }

        // A header dropdown that reads as a control: framed, ImGui's arrow button, gold border;
        // blue text and background while a filter is set. Caller ends the combo when true.
        private static bool BeginFilterCombo(string id, string preview, bool on)
        {
            ImGui.SetNextItemWidth(-1f);
            ImGui.PushStyleColor(ImGuiCol.FrameBg, on ? new Vector4(0.10f, 0.25f, 0.35f, 1f) : new Vector4(0.20f, 0.17f, 0.10f, 1f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(0.30f, 0.25f, 0.14f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.62f, 0.50f, 0.28f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.80f, 0.65f, 0.35f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.62f, 0.50f, 0.28f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text, on ? new Vector4(0.45f, 0.85f, 1f, 1f) : new Vector4(0.95f, 0.88f, 0.70f, 1f));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4f, 1f));
            bool open = ImGui.BeginCombo(id, preview, ImGuiComboFlags.HeightLarge);
            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(6);
            return open;
        }

        private void DrawContentRow(int i, float iconH)
        {
            var r = ctRows[i];
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            bool sel = panTarget is { } pt && pt.X == r.Grid.X && pt.Y == r.Grid.Y;
            string name = string.IsNullOrEmpty(r.Name) ? "?" : r.Name;
            if (ImGui.Selectable(name + "##ct" + r.Grid.X.ToString(CultureInfo.InvariantCulture) + "_" + r.Grid.Y.ToString(CultureInfo.InvariantCulture),
                    sel, ImGuiSelectableFlags.SpanAllColumns))
                this.PanTo(r.Grid, name);
            if (!this.GridLoaded(r.Grid) && ImGui.IsItemHovered())
                ImGui.SetTooltip(this.L("atlas.content_remembered_hint", "Remembered: the game has unloaded this part of the atlas; the plugin finds the way from memory."));

            ImGui.TableNextColumn();
            if (Biomes.TryGetValue(r.Biome, out var biome) && biome.BorderColor is { Length: >= 3 } bc)
            {
                var p = ImGui.GetCursorScreenPos();
                float s = iconH * 0.7f;
                var col = new Vector4(bc[0], bc[1], bc[2], 1f);
                if (col.X > 1f || col.Y > 1f || col.Z > 1f)
                    col = new Vector4(col.X / 255f, col.Y / 255f, col.Z / 255f, 1f);
                ImGui.GetWindowDrawList().AddRectFilled(p + new Vector2(0f, (iconH - s) * 0.5f), p + new Vector2(s, ((iconH - s) * 0.5f) + s),
                    ImGui.GetColorU32(col), 2f);
                ImGui.Dummy(new Vector2(s, iconH));
                ImGui.SameLine();
            }

            ImGui.TextUnformatted(this.LocalizedBiome(r.Biome));

            ImGui.TableNextColumn();
            if (r.Contents != null)
            {
                bool first = true;
                foreach (var c in r.Contents)
                {
                    if (!IsPickableContent(c))
                        continue;
                    if (!first)
                        ImGui.SameLine(0f, 3f);
                    if (!this.DrawContentIconInline(c, iconH))
                    {
                        if (!first)
                            continue;
                        ImGui.TextDisabled("•");
                    }

                    first = false;
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(LocalizedName(c));
                }
            }

            ImGui.TableNextColumn();
            ImGui.TextColored(r.WhyColor, r.Why);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(r.Why);   // long labels are cut by the column width

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(r.Hops < 0 ? "—" : r.Hops.ToString(CultureInfo.InvariantCulture));
        }
    }
}
