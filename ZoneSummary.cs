namespace Atlas
{
    using GameHelper.RemoteEnums;
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Numerics;

    // Zone summaries: at the farthest atlas zoom the map is a carpet of identical labels, because the
    // atlas is built from small same-biome patches whose maps carry much the same content. While
    // zoomed out, every patch (zone) of ordinary maps is drawn as ONE pill instead: map count + the
    // content of its maps with counts. Zoom in and the maps get their own labels again.
    //
    // Zoom = LocalScaleMultiplier (+0x118) of the atlas panel UiElement: 0.85 at the farthest,
    // +0.05 per wheel notch, 1.25 at the closest; the same for every screen (obsidian poe2/Atlas.md).
    public sealed partial class Atlas
    {
        private const float AtlasZoomFarthest = 0.85f;
        private const float AtlasZoomStep = 0.05f;
        private const float AtlasZoomClosest = 1.25f;

        private sealed class AtlasZone
        {
            public byte BiomeId;
            public int Total;              // ordinary maps folded into the zone
            public int Completed;
            public int Accessible;         // runnable right now
            public IntPtr RepAddress;      // member nearest the zone's grid centroid: the pill anchor
            public readonly List<(string Name, int Count)> Content = new();   // not-completed maps only
            // Per frame: on-screen extent of the members the node pass saw.
            public int Frame;
            public Vector2 VisMin, VisMax;
        }

        private readonly List<AtlasZone> zones = new();
        private readonly Dictionary<IntPtr, int> zoneOfNode = new();
        private readonly List<int> zonesVisible = new();
        private int zonesStamp = -1;
        private IntPtr zonesPanel;
        private int zonesMinMaps = -1;
        private int zoneFrame;

        // A map that folds into its zone: an ordinary map (maps.json type "normal", no tags). Uniques,
        // towers, hideouts, citadels, bosses, Conquerors nodes (not in maps.json)… keep their label.
        // Informational maps.json tags that don't make a map special: such a map still folds into
        // its zone pill (e.g. "1.0c_ho_bug" marks maps affected by the 1.0c hideout bug).
        private static readonly HashSet<string> ZoneNeutralTags = new(StringComparer.OrdinalIgnoreCase) { "1.0c_ho_bug" };

        private static bool IsZoneMap(in NodeData nd) =>
            nd.MapInfo != null
            && string.Equals(nd.MapInfo.Type, "normal", StringComparison.OrdinalIgnoreCase)
            && (nd.MapInfo.Tags == null || nd.MapInfo.Tags.TrueForAll(ZoneNeutralTags.Contains));

        // ResolveContentToken keeps an unknown token as its low16 hex ("5E32") for RE labeling; a
        // zone summary lists only content with a name.
        private static bool IsUnresolvedContent(string name) =>
            name.Length == 4 && Uri.IsHexDigit(name[0]) && Uri.IsHexDigit(name[1])
            && Uri.IsHexDigit(name[2]) && Uri.IsHexDigit(name[3]);

        private static float AtlasZoom(in UiElement atlasUi) => atlasUi.UiElementBase.LocalScaleMultiplier;

        // Wheel notches in from the farthest zoom (0 = farthest), or -1 when the value is not a zoom.
        private static int AtlasZoomNotch(float zoom) =>
            zoom >= AtlasZoomFarthest - 0.01f && zoom <= AtlasZoomClosest + 0.01f
                ? (int)MathF.Round((zoom - AtlasZoomFarthest) / AtlasZoomStep)
                : -1;

        private bool ZoneSummaryActive(in UiElement atlasUi)
        {
            if (!Settings.ZoneSummary)
                return false;
            int notch = AtlasZoomNotch(AtlasZoom(in atlasUi));
            return notch >= 0 && notch <= Settings.ZoneSummaryZoomSteps;
        }

        // Zones = connected groups of same-biome nodes over the atlas edges. Rebuilt per node-cache
        // refresh (static data only); positions are read per frame.
        private void RebuildZones(IntPtr atlasPanelAddr)
        {
            if (zonesStamp == nodeCacheStamp && zonesPanel == atlasPanelAddr && zonesMinMaps == Settings.ZoneSummaryMinMaps)
                return;
            zonesStamp = nodeCacheStamp;
            zonesPanel = atlasPanelAddr;
            zonesMinMaps = Settings.ZoneSummaryMinMaps;
            zones.Clear();
            zoneOfNode.Clear();

            var graph = GetConnectionGraph(atlasPanelAddr);
            int n = nodeCache.Count;
            var byGrid = new Dictionary<StdTuple2D<int>, int>(n, GridEq);
            for (int i = 0; i < n; i++)
                byGrid[nodeCache[i].GridPosition] = i;

            var seen = new bool[n];
            var stack = new Stack<int>();
            var members = new List<int>();
            var content = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < n; i++)
            {
                if (seen[i])
                    continue;
                seen[i] = true;
                byte biome = nodeCache[i].BiomeId;
                members.Clear();
                stack.Push(i);
                while (stack.Count > 0)
                {
                    int j = stack.Pop();
                    if (IsZoneMap(nodeCache[j]))
                        members.Add(j);
                    // Flood through every same-biome node (towers etc. too), so a tower inside a
                    // patch doesn't split it in two; only ordinary maps become members.
                    if (!graph.TryGetValue(nodeCache[j].GridPosition, out var nbrs))
                        continue;
                    foreach (var g in nbrs)
                    {
                        if (byGrid.TryGetValue(g, out int k) && !seen[k] && nodeCache[k].BiomeId == biome)
                        {
                            seen[k] = true;
                            stack.Push(k);
                        }
                    }
                }

                if (members.Count < Math.Max(2, Settings.ZoneSummaryMinMaps))
                    continue;

                var zone = new AtlasZone { BiomeId = biome, Frame = -1 };
                float cx = 0f, cy = 0f;
                content.Clear();
                foreach (int m in members)
                {
                    var nd = nodeCache[m];
                    cx += nd.GridPosition.X;
                    cy += nd.GridPosition.Y;
                    zone.Total++;
                    if (nd.State == AtlasNodeState.CompletedBase)
                    {
                        zone.Completed++;
                        continue;
                    }
                    if (nd.State == AtlasNodeState.AccessibleNow)
                        zone.Accessible++;
                    if (nd.ContentNames != null)
                        foreach (var cn in nd.ContentNames)
                            if (!IsUnresolvedContent(cn))
                                content[cn] = content.TryGetValue(cn, out int c) ? c + 1 : 1;
                }
                cx /= members.Count;
                cy /= members.Count;
                float best = float.MaxValue;
                foreach (int m in members)
                {
                    var gp = nodeCache[m].GridPosition;
                    float d = (gp.X - cx) * (gp.X - cx) + (gp.Y - cy) * (gp.Y - cy);
                    if (d < best)
                    {
                        best = d;
                        zone.RepAddress = nodeCache[m].Address;
                    }
                }
                foreach (var kv in content)
                    zone.Content.Add((kv.Key, kv.Value));
                zone.Content.Sort((a, b) => a.Count != b.Count ? b.Count.CompareTo(a.Count)
                    : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

                int zi = zones.Count;
                zones.Add(zone);
                foreach (int m in members)
                    zoneOfNode[nodeCache[m].Address] = zi;
            }
        }

        private void BeginZoneFrame()
        {
            zoneFrame++;
            zonesVisible.Clear();
        }

        // Node pass: a folded member seen near the screen marks its zone visible.
        private void TouchZone(int zi, Vector2 nodeCenter)
        {
            var z = zones[zi];
            if (z.Frame != zoneFrame)
            {
                z.Frame = zoneFrame;
                z.VisMin = z.VisMax = nodeCenter;
                zonesVisible.Add(zi);
                return;
            }
            z.VisMin = Vector2.Min(z.VisMin, nodeCenter);
            z.VisMax = Vector2.Max(z.VisMax, nodeCenter);
        }

        // One pill per visible zone: [open maps | biome name + content icons with counts].
        // Returns the zone under the cursor (-1 = none) for the tooltip.
        private int DrawZonePills(ImDrawListPtr drawList, in System.Drawing.RectangleF screen, float uiScale, Vector2 mousePos)
        {
            int hovered = -1;
            if (zonesVisible.Count == 0)
                return hovered;
            drawList.ChannelsSetCurrent(ChannelLabels);
            var padding = new Vector2(5, 2) * uiScale;
            float segPad = 5f * uiScale;
            uint fontCol = ImGuiHelper.Color(Settings.DefaultFontColor);
            uint bgCol = ImGuiHelper.Color(Settings.DefaultBackgroundColor);
            uint countCol = ImGuiHelper.Color(new Vector4(1f, 0.9f, 0.2f, 1f));
            uint openCol = ImGuiHelper.Color(new Vector4(0.35f, 1f, 0.35f, 1f));
            uint iconCountCol = ImGuiHelper.Color(new Vector4(0.92f, 0.92f, 0.92f, 1f));

            foreach (int zi in zonesVisible)
            {
                var z = zones[zi];
                // Anchor at the zone's central map, kept inside the part of the zone on screen so a
                // half-visible zone still shows its pill.
                var ub = ReadBaseCached(z.RepAddress);
                var sc = ComputeScalePair(in ub);
                var rep = GetLeafTopLeft(in ub) + new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f;
                var anchor = Vector2.Clamp(rep, z.VisMin, z.VisMax) + Settings.AnchorNudge;

                string name = LocalizedBiome(z.BiomeId);
                var nameSize = ImGui.CalcTextSize(name);
                int open = z.Total - z.Completed;
                string countText = open == z.Total
                    ? z.Total.ToString(CultureInfo.InvariantCulture)
                    : open.ToString(CultureInfo.InvariantCulture) + "/" + z.Total.ToString(CultureInfo.InvariantCulture);
                var countSize = ImGui.CalcTextSize(countText);
                float countSegW = countSize.X + segPad * 2f;

                float iconH = nameSize.Y + 2f * uiScale;
                float iconsW = 0f;
                var icons = ZoneIconScratch;
                icons.Clear();
                if (Settings.ShowContentIcons || Settings.ShowContentTokens)
                {
                    foreach (var (cn, cnt) in z.Content)
                    {
                        if (!NameToIcon.TryGetValue(cn, out var basename)
                            || !TryGetIcon(DllDirectory, basename, out var ip, out var iw, out var ih) || iw <= 0 || ih <= 0)
                            continue;
                        float w = iconH * iw / ih;
                        string ct = cnt > 1 ? cnt.ToString(CultureInfo.InvariantCulture) : null;
                        float ctW = ct == null ? 0f : ImGui.CalcTextSize(ct).X + 1f * uiScale;
                        icons.Add((ip, w, ct));
                        iconsW += w + ctW + 4f * uiScale;
                    }
                    if (icons.Count > 0)
                        iconsW += 2f * uiScale;
                }

                float bodyW = padding.X + nameSize.X + iconsW + padding.X;
                float totalW = countSegW + bodyW;
                float h = MathF.Max(nameSize.Y, iconH) + 2f * padding.Y;
                var bgPos = new Vector2(anchor.X - totalW * 0.5f, anchor.Y - h * 0.5f);
                var bgMax = bgPos + new Vector2(totalW, h);
                if (bgMax.X < screen.X || bgPos.X > screen.Right || bgMax.Y < screen.Y || bgPos.Y > screen.Bottom)
                    continue;
                if (popupRects.Count > 0 && IsUnderPopup(new System.Drawing.RectangleF(bgPos.X, bgPos.Y, totalW, h)))
                    continue;
                float rounding = MathF.Min(h * 0.5f, 7f * uiScale);
                float midY = bgPos.Y + h * 0.5f;

                if (Settings.ShowBiomeBorder && Biomes.TryGetValue(z.BiomeId, out var biome) && biome.Show)
                {
                    float th = MathF.Max(1.5f, uiScale * Settings.BiomeBorderThickness * 1.25f);
                    var half = new Vector2(th * 0.5f, th * 0.5f);
                    drawList.AddRect(bgPos - half, bgMax + half, ImGuiHelper.Color(biome.BdColor),
                        rounding + th * 0.5f, ImDrawFlags.RoundCornersAll, th);
                }
                drawList.AddRectFilled(bgPos, bgMax, bgCol, rounding);

                // Left segment: maps still to run (/ all maps of the zone once some are done); green
                // while one of them is runnable right now.
                drawList.AddRectFilled(bgPos, new Vector2(bgPos.X + countSegW, bgMax.Y),
                    ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 0.55f)), rounding, ImDrawFlags.RoundCornersLeft);
                drawList.AddText(new Vector2(bgPos.X + segPad, midY - countSize.Y * 0.5f),
                    z.Accessible > 0 ? openCol : countCol, countText);

                float x = bgPos.X + countSegW + padding.X;
                drawList.AddText(new Vector2(x, midY - nameSize.Y * 0.5f), fontCol, name);
                x += nameSize.X + 4f * uiScale;
                foreach (var (ip, w, ct) in icons)
                {
                    float iy = midY - iconH * 0.5f;
                    drawList.AddImageRounded(ip, new Vector2(x, iy), new Vector2(x + w, iy + iconH),
                        Vector2.Zero, Vector2.One, 0xFFFFFFFFu, MathF.Min(w, iconH) * 0.3f);
                    x += w + 1f * uiScale;
                    if (ct != null)
                    {
                        var cs = ImGui.CalcTextSize(ct);
                        drawList.AddText(new Vector2(x, midY - cs.Y * 0.5f), iconCountCol, ct);
                        x += cs.X;
                    }
                    x += 3f * uiScale;
                }

                if (mousePos.X >= bgPos.X && mousePos.X <= bgMax.X && mousePos.Y >= bgPos.Y && mousePos.Y <= bgMax.Y)
                    hovered = zi;
            }
            return hovered;
        }

        private static readonly List<(IntPtr Ptr, float W, string Count)> ZoneIconScratch = new();

        private void DrawZoneTooltip(int zi)
        {
            if (zi < 0 || zi >= zones.Count)
                return;
            var z = zones[zi];
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(LocalizedBiome(z.BiomeId));
            ImGui.Separator();
            ImGui.TextUnformatted(this.LF("atlas.zone.maps", "Maps: {0}", z.Total));
            if (z.Completed > 0)
                ImGui.TextUnformatted(this.LF("atlas.zone.completed", "Completed: {0}", z.Completed));
            if (z.Accessible > 0)
                ImGui.TextColored(new Vector4(0.35f, 1f, 0.35f, 1f), this.LF("atlas.zone.accessible", "Runnable now: {0}", z.Accessible));
            if (z.Content.Count > 0)
            {
                ImGui.Separator();
                foreach (var (cn, cnt) in z.Content)
                    ImGui.TextUnformatted(LocalizedName(cn) + "  x" + cnt.ToString(CultureInfo.InvariantCulture));
            }
            ImGui.Separator();
            ImGui.TextDisabled(this.L("atlas.zone.zoom_in", "Zoom in to see each map."));
            ImGui.EndTooltip();
        }
    }
}
