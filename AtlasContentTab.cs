namespace Atlas
{
    using GameOffsets.Natives;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;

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
                return (!string.IsNullOrEmpty(entry.ContentName) ? LocalizedName(entry.ContentName) : grp?.Name ?? "?", entry.LineColor);
            if (Settings.DrawLinesToUniqueMaps && string.Equals(nd.MapInfo?.Type, "unique", StringComparison.OrdinalIgnoreCase))
                return (this.L("atlas.content_why_unique", "Unique map"), ColorFromU32(UniqueLineColor));
            if (Settings.PathToLineageMaps && (nd.MapInfo?.HasTag("lineage") ?? false))
                return (this.L("atlas.content_why_lineage", "Lineage"), ColorFromU32(LineageLineColor));
            if (Settings.PathToArbiterMaps && (nd.MapInfo?.HasTag("arbiter") ?? false))
                return (this.L("atlas.content_why_arbiter", "Arbiter"), ColorFromU32(ArbiterLineColor));
            if (nd.Address != IntPtr.Zero ? recruitWantedNodes.Contains(nd.Address)
                    : recruitWantedRemembered.Contains((nd.GridPosition.X, nd.GridPosition.Y)))
                return (this.L("atlas.content_why_recruit", "Recruit"), RecruitWantedColor);
            return null;
        }

        // Remember the live links of every loaded node (for distances to unloaded maps).
        private void MemoryLearnEdges(Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> graph)
        {
            if (graph == null || !Settings.RememberAtlas)
                return;
            foreach (var kv in graph)
            {
                if (!memNodes.TryGetValue((kv.Key.X, kv.Key.Y), out var m))
                    continue;
                var links = new int[kv.Value.Count * 2];
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    links[i * 2] = kv.Value[i].X;
                    links[(i * 2) + 1] = kv.Value[i].Y;
                }

                if (m.Links == null || !m.Links.AsSpan().SequenceEqual(links))
                {
                    m.Links = links;
                    memDirty = true;
                }
            }
        }

        private void RefreshContentRows()
        {
            this.RefreshFindCounts();
            string key = findFoundKey + "|" + nodeCacheStamp.ToString(CultureInfo.InvariantCulture) + "|"
                + Settings.DrawLinesToUniqueMaps + Settings.PathToLineageMaps + Settings.PathToArbiterMaps + recruitWantedNodes.Count
                + "|" + recruitWantedRemembered.Count;
            if (key == ctHopsKey)
                return;
            ctHopsKey = key;

            var live = diagAtlasPanelAddr != IntPtr.Zero ? GetConnectionGraph(diagAtlasPanelAddr) : null;
            this.MemoryLearnEdges(live);
            var graph = this.MergedGraph(live);

            var sources = new HashSet<StdTuple2D<int>>(GridEq);
            var blocked = new HashSet<StdTuple2D<int>>(GridEq);
            var noTransit = new HashSet<StdTuple2D<int>>(GridEq);
            foreach (var nd in nodeCache)
                if (nd.RouteNoTransit)
                    noTransit.Add(nd.GridPosition);
            foreach (var nd in FindPool())
            {
                if (nd.State == AtlasNodeState.AccessibleNow)
                    sources.Add(nd.Grid);
                else if (nd.State == AtlasNodeState.Failed)
                    blocked.Add(nd.Grid);
            }

            var cameFrom = MultiSourceBfs(graph, sources, blocked, noTransit);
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
            int loaded = ctRows.Count(t => t.Loaded);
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
            if (!ImGui.BeginTable("##ctmaps", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY))
                return;
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn(this.L("atlas.content_col_map", "Map"), ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_biome", "Biome"), ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_content", "Content"), ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_why", "Target"), ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn(this.L("atlas.content_col_away", "Maps away"), ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Maps away").X + 8f);
            ImGui.TableHeadersRow();

            var clipper = new ImGuiListClipper();
            unsafe
            {
                var cp = new ImGuiListClipperPtr(&clipper);
                cp.Begin(ctRows.Count);
                while (cp.Step())
                    for (int i = cp.DisplayStart; i < cp.DisplayEnd; i++)
                        this.DrawContentRow(i, iconH);
                cp.End();
            }

            ImGui.EndTable();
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
            if (!r.Loaded && ImGui.IsItemHovered())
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

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(r.Hops < 0 ? "—" : r.Hops.ToString(CultureInfo.InvariantCulture));
        }
    }
}
