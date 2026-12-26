namespace Atlas
{
    using GameHelper;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Numerics;

    // Castle minimap: every castle of the league (GGG endgame-castles API, the same fetch as the
    // faction window) laid out like the website's Live Map, in a collapsible window just right of the
    // atlas close button. Zooming the atlas out is not enough to see them all.
    //
    // The API gives each castle its atlas block (block_x / block_y). Measured live 2026-12-26: our
    // castles sit at block = floor(node grid / 16), no rotation, no offset (39 of 39 matched). Other
    // players may see the atlas mirrored, so the block mapping is re-fitted from the castles we have
    // seen (8 orientations x integer offset, by votes) before it is trusted.
    //
    // A seen castle is the node next to its three "<faction> Castle Guards" nodes (content keys are
    // English). Unseen castles are known only to their 16 x 16 block.
    public sealed partial class Atlas
    {
        private sealed class CastleInfo
        {
            public int Index;
            public int Bx;
            public int By;
            public string Faction;
            public string Account;
            public double Strength;
            public long Commanders;
            public DateTime? Captured;
            public int[] Adjacent = Array.Empty<int>();
            public string[] Flags = Array.Empty<string>();
            public bool UnderAttack;
            public bool HasWeapon;
            public bool WeaponPreparing;
            public DateTime? WeaponReadyAt;
        }

        private const int AtlasBlockSize = 16;
        private static readonly int[] AtlasCloseButtonPath = { 23, 3, 0 };   // GameUi child path, live 2026-12-26

        private List<CastleInfo> factionCastles;   // under factionLock; null until the first fetch

        // Seen castles: our block -> castle node grid + map name.
        private readonly Dictionary<(int X, int Y), (StdTuple2D<int> Grid, string Name)> castleSeen = new();
        private int castleSeenStamp = -1;
        private int castleSeenMem = -1;

        // API block -> our block: ours = M * api + T (M orthogonal, integer).
        private int mmM00 = 1, mmM01, mmM10, mmM11 = 1, mmTx, mmTy;
        private int mmFitVotes;
        private int mmFitCastles = -1;
        private string mmFitInfo;

        // Atlas view outline in API block coordinates, refreshed every few frames (a grid fit is not free).
        private Vector2[] mmView;
        private int mmViewFrame;

        private static CastleInfo ParseCastle(JToken c)
        {
            var info = new CastleInfo
            {
                Index = (int?)c["index"] ?? -1,
                Bx = (int?)c["block_x"] ?? 0,
                By = (int?)c["block_y"] ?? 0,
                Faction = (string)c["faction"],
                Account = (string)c["account"],
                Strength = (double?)c["relative_strength"] ?? 0,
                Commanders = (long?)c["commanders"] ?? 0,
            };
            var cap = c["captured"];
            if (cap != null && cap.Type == JTokenType.Date)
                info.Captured = cap.ToObject<DateTime>().ToUniversalTime();
            else if (cap != null && DateTime.TryParse((string)cap, CultureInfo.InvariantCulture,
                         DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d))
                info.Captured = d;
            if (c["adjacent_castle_indices"] is JArray adj)
                info.Adjacent = adj.Select(a => (int?)a ?? -1).Where(a => a >= 0).ToArray();
            if (c["flags"] is JObject fl)
                info.Flags = fl.Properties()
                    .Where(p => p.Value.Type != JTokenType.Null && !(p.Value.Type == JTokenType.Boolean && !(bool)p.Value))
                    .Select(p => p.Name).ToArray();
            // Flags seen live 2026-12-26: UnderAttack, HasWeapon, WeaponPreparing (+ weapon_ready_at).
            info.UnderAttack = info.Flags.Contains("UnderAttack");
            info.HasWeapon = info.Flags.Contains("HasWeapon");
            info.WeaponPreparing = info.Flags.Contains("WeaponPreparing");
            var wr = c["weapon_ready_at"];
            if (wr != null && wr.Type == JTokenType.Date)
                info.WeaponReadyAt = wr.ToObject<DateTime>().ToUniversalTime();
            else if (wr != null && wr.Type == JTokenType.String && DateTime.TryParse((string)wr, CultureInfo.InvariantCulture,
                         DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var w))
                info.WeaponReadyAt = w;
            return info;
        }

        private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

        private static (int X, int Y) GridBlock(int x, int y) => (FloorDiv(x, AtlasBlockSize), FloorDiv(y, AtlasBlockSize));

        private static Vector4 LiveMapColor(string faction) => faction switch
        {
            "Ezomyte" => new Vector4(0.93f, 0.45f, 0.38f, 1f),    // the Live Map's colours
            "Maraketh" => new Vector4(0.95f, 0.70f, 0.26f, 1f),
            "Karui" => new Vector4(0.36f, 0.82f, 0.52f, 1f),
            _ => new Vector4(0.7f, 0.7f, 0.7f, 1f),
        };

        // Seen castles from the loaded + remembered nodes; rebuilt when either changes.
        private void RefreshCastleSeen()
        {
            if (castleSeenStamp == nodeCacheStamp && castleSeenMem == memNodes.Count)
                return;
            castleSeenStamp = nodeCacheStamp;
            castleSeenMem = memNodes.Count;
            castleSeen.Clear();

            var names = new Dictionary<(int X, int Y), string>();
            var guards = new HashSet<(int X, int Y)>();
            foreach (var p in FindPool())
            {
                var k = (p.Grid.X, p.Grid.Y);
                names[k] = p.Name;
                if (p.Contents != null && p.Contents.Any(c => c.EndsWith("Castle Guards", StringComparison.Ordinal)))
                    guards.Add(k);
            }

            if (guards.Count == 0)
                return;

            // Links: the live connection graph plus the remembered links of absent nodes.
            var links = new Dictionary<(int X, int Y), List<(int X, int Y)>>();
            void Link((int X, int Y) a, (int X, int Y) b)
            {
                if (!links.TryGetValue(a, out var l))
                    links[a] = l = new List<(int X, int Y)>(6);
                l.Add(b);
            }

            var live = diagAtlasPanelAddr != IntPtr.Zero ? GetConnectionGraph(diagAtlasPanelAddr) : null;
            if (live != null)
                foreach (var kv in live)
                    foreach (var n in kv.Value)
                    {
                        Link((kv.Key.X, kv.Key.Y), (n.X, n.Y));
                        Link((n.X, n.Y), (kv.Key.X, kv.Key.Y));
                    }

            foreach (var kv in memNodes)
                if (kv.Value.Links is { Length: >= 2 } ls)
                    for (int i = 0; i + 1 < ls.Length; i += 2)
                    {
                        Link(kv.Key, (ls[i], ls[i + 1]));
                        Link((ls[i], ls[i + 1]), kv.Key);
                    }

            // The castle is the non-guard node linked to the most guards (all three; a plain neighbour
            // may touch two).
            var cand = new Dictionary<(int X, int Y), int>();
            foreach (var g in guards)
                if (links.TryGetValue(g, out var nbs))
                    foreach (var n in nbs)
                        if (!guards.Contains(n) && !cand.ContainsKey(n) && links.TryGetValue(n, out var nn))
                            cand[n] = nn.Distinct().Count(guards.Contains);
            var claimed = new HashSet<(int X, int Y)>();
            foreach (var kv in cand.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value))
            {
                var n = kv.Key;
                if (claimed.Any(c => Math.Abs(c.X - n.X) <= 4 && Math.Abs(c.Y - n.Y) <= 4))
                    continue;   // this castle already has a better candidate
                claimed.Add(n);
                var b = GridBlock(n.X, n.Y);
                if (!castleSeen.ContainsKey(b))
                    castleSeen[b] = (new StdTuple2D<int>(n.X, n.Y), names.TryGetValue(n, out var nm) ? nm : null);
            }

            // Guards without link data: the guard cluster's own block, aimed at its first guard.
            foreach (var g in guards)
            {
                var b = GridBlock(g.X, g.Y);
                if (!castleSeen.ContainsKey(b) && !claimed.Any(c => Math.Abs(c.X - g.X) <= 4 && Math.Abs(c.Y - g.Y) <= 4))
                    castleSeen[b] = (new StdTuple2D<int>(g.X, g.Y), names.TryGetValue(g, out var nm) ? nm : null);
            }

            mmFitCastles = -1;   // re-fit the block mapping
        }

        // Orientation + offset that puts the most API castles onto seen castle blocks.
        private void FitCastleMapping(List<CastleInfo> castles)
        {
            if (mmFitCastles == castleSeen.Count || castles == null)
                return;
            mmFitCastles = castleSeen.Count;
            int[][] mats =
            {
                new[] { 1, 0, 0, 1 }, new[] { -1, 0, 0, 1 }, new[] { 1, 0, 0, -1 }, new[] { -1, 0, 0, -1 },
                new[] { 0, 1, 1, 0 }, new[] { 0, -1, 1, 0 }, new[] { 0, 1, -1, 0 }, new[] { 0, -1, -1, 0 },
            };
            int bestVotes = 0, bestM = 0, bestTx = 0, bestTy = 0;
            int identityVotes = castles.Count(c => castleSeen.ContainsKey((c.Bx, c.By)));
            for (int m = 0; m < mats.Length; m++)
            {
                var votes = new Dictionary<(int, int), int>();
                foreach (var c in castles)
                {
                    int rx = (mats[m][0] * c.Bx) + (mats[m][1] * c.By), ry = (mats[m][2] * c.Bx) + (mats[m][3] * c.By);
                    foreach (var s in castleSeen.Keys)
                    {
                        var t = (s.X - rx, s.Y - ry);
                        votes[t] = votes.TryGetValue(t, out var v) ? v + 1 : 1;
                    }
                }

                foreach (var kv in votes)
                    if (kv.Value > bestVotes)
                        (bestVotes, bestM, bestTx, bestTy) = (kv.Value, m, kv.Key.Item1, kv.Key.Item2);
            }

            // Keep the identity unless another mapping is clearly better (few seen castles vote noisily).
            if (identityVotes >= bestVotes || bestVotes < 3)
                (bestVotes, bestM, bestTx, bestTy) = (identityVotes, 0, 0, 0);
            (mmM00, mmM01, mmM10, mmM11) = (mats[bestM][0], mats[bestM][1], mats[bestM][2], mats[bestM][3]);
            (mmTx, mmTy) = (bestTx, bestTy);
            mmFitVotes = bestVotes;
            mmFitInfo = string.Format(CultureInfo.InvariantCulture, "{0}/{1} seen castles on API blocks, M({2},{3};{4},{5}) T({6},{7})",
                bestVotes, castleSeen.Count, mmM00, mmM01, mmM10, mmM11, mmTx, mmTy);
        }

        private (int X, int Y) ApiToOurBlock(int bx, int by) =>
            ((mmM00 * bx) + (mmM01 * by) + mmTx, (mmM10 * bx) + (mmM11 * by) + mmTy);

        // Inverse (M orthogonal: M^-1 = M^T), in fractional blocks.
        private Vector2 OurBlockToApi(Vector2 b)
        {
            float x = b.X - mmTx, y = b.Y - mmTy;
            return new Vector2((mmM00 * x) + (mmM10 * y), (mmM01 * x) + (mmM11 * y));
        }

        private void RefreshMinimapView()
        {
            if (++mmViewFrame < 12 && mmView != null)
                return;
            mmViewFrame = 0;
            mmView = null;
            if (!this.AtlasGridFit(out var ax, out var ay, out var t))
                return;
            float det = (ax.X * ay.Y) - (ay.X * ax.Y);
            if (MathF.Abs(det) < 1e-6f)
                return;
            var ds = ImGui.GetIO().DisplaySize;
            var corners = new[] { Vector2.Zero, new Vector2(ds.X, 0f), ds, new Vector2(0f, ds.Y) };
            mmView = new Vector2[4];
            for (int i = 0; i < 4; i++)
            {
                var r = corners[i] - t;
                var g = new Vector2(((r.X * ay.Y) - (ay.X * r.Y)) / det, ((ax.X * r.Y) - (r.X * ax.Y)) / det);
                mmView[i] = this.OurBlockToApi(g / AtlasBlockSize);
            }
        }

        private static bool TryGetCloseButtonRect(out Vector2 min, out Vector2 max)
        {
            min = max = default;
            var addr = Core.States.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
            if (addr == IntPtr.Zero)
                return false;
            foreach (var idx in AtlasCloseButtonPath)
            {
                var el = Read<UiElement>(addr);
                if (idx >= el.Length)
                    return false;
                addr = el.GetChildAddress(idx);
                if (addr == IntPtr.Zero)
                    return false;
            }

            var ub = Read<UiElementBaseOffset>(addr);
            if ((ub.Flags & IsVisibleMask) == 0 || !TeamElementRect(addr, out var pos, out var size))
                return false;
            if (size.X > 120f || size.Y > 120f)   // a small square button; anything else means the path drifted
                return false;
            (min, max) = (pos, pos + size);
            return true;
        }

        private static string AgoText(DateTime utc)
        {
            var d = DateTime.UtcNow - utc;
            if (d.TotalMinutes < 1)
                return "<1m";
            if (d.TotalHours < 1)
                return ((int)d.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m";
            if (d.TotalDays < 1)
                return ((int)d.TotalHours).ToString(CultureInfo.InvariantCulture) + "h " + d.Minutes.ToString(CultureInfo.InvariantCulture) + "m";
            return ((int)d.TotalDays).ToString(CultureInfo.InvariantCulture) + "d " + d.Hours.ToString(CultureInfo.InvariantCulture) + "h";
        }

        private void DrawCastleMinimap()
        {
            if (!Settings.ShowCastleMinimap)
                return;
            this.RequestFactionData();
            List<CastleInfo> castles;
            string error;
            lock (factionLock)
            {
                castles = factionCastles;
                error = factionError;
            }

            this.RefreshCastleSeen();
            this.FitCastleMapping(castles);

            var ds = ImGui.GetIO().DisplaySize;
            // Flush with the top-right corner of the screen (user request 2026-12-26).
            ImGui.SetNextWindowPos(new Vector2(ds.X, 0f), ImGuiCond.Always, new Vector2(1f, 0f));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f, 6f));
            ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.06f, 0.065f, 0.075f, 0.92f));
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.24f, 0.22f, 0.17f, 1f));
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse
                | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoMove;
            bool open = ImGui.Begin("##AtlasCastleMinimap", flags);
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(2);
            if (!open)
            {
                ImGui.End();
                return;
            }

            bool collapsed = Settings.CastleMinimapCollapsed;
            if (ImGui.ArrowButton("##mmToggle", collapsed ? ImGuiDir.Right : ImGuiDir.Down))
                Settings.CastleMinimapCollapsed = collapsed = !collapsed;
            ImGui.SameLine();
            ImGui.TextUnformatted(this.L("atlas.mm_title", "Castles"));
            if (castles != null)
                foreach (var f in FactionOrder)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(LiveMapColor(f), castles.Count(c => c.Faction == f).ToString(CultureInfo.InvariantCulture));
                }

            int attacked = castles?.Count(c => c.UnderAttack) ?? 0;
            if (attacked > 0)
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(1f, 0.4f, 0.3f, 1f), "  " + string.Format(CultureInfo.InvariantCulture,
                    this.L("atlas.mm_attacked_count", "{0} under attack"), attacked));
            }

            if (!collapsed)
            {
                if (castles == null || castles.Count == 0)
                    ImGui.TextDisabled(error != null
                        ? this.L("atlas.faction_error", "Couldn't load castles") + ": " + error
                        : this.L("atlas.mm_no_data", "No castle data yet."));
                else
                    this.DrawMinimapBody(castles, ds);
            }

            this.SideCapture(ImGui.GetWindowPos(), ImGui.GetWindowSize());
            ImGui.End();
        }

        private void DrawMinimapBody(List<CastleInfo> castles, Vector2 ds)
        {
            int minX = castles.Min(c => c.Bx), maxX = castles.Max(c => c.Bx);
            int minY = castles.Min(c => c.By), maxY = castles.Max(c => c.By);
            float w = Math.Clamp(ds.X * 0.30f, 320f, 860f);
            float cell = w / (maxX - minX + 2);
            var size = new Vector2(w, cell * (maxY - minY + 2));
            var o = ImGui.GetCursorScreenPos();
            ImGui.InvisibleButton("##mmMap", size);
            bool hovered = ImGui.IsItemHovered();
            bool clicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(o, o + size, ImGui.GetColorU32(new Vector4(0.10f, 0.11f, 0.12f, 1f)), 4f);

            // The Live Map draws north up: larger block_y is higher.
            Vector2 P(float bx, float by) => o + new Vector2((bx - minX + 1f) * cell, (maxY - by + 1f) * cell);
            var byIndex = castles.Where(c => c.Index >= 0).GroupBy(c => c.Index).ToDictionary(g => g.Key, g => g.First());

            foreach (var c in castles)
                dl.AddCircleFilled(P(c.Bx, c.By), cell * 1.05f, ImGui.GetColorU32(LiveMapColor(c.Faction) with { W = 0.16f }), 20);
            uint edge = ImGui.GetColorU32(new Vector4(0.75f, 0.75f, 0.75f, 0.35f));
            foreach (var c in castles)
                foreach (var a in c.Adjacent)
                    if (a > c.Index && byIndex.TryGetValue(a, out var n))
                        dl.AddLine(P(c.Bx, c.By), P(n.Bx, n.By), edge, 1f);

            this.RefreshMinimapView();
            if (mmView != null)
            {
                var v = mmView.Select(b => P(b.X - 0.5f, b.Y - 0.5f)).ToArray();
                dl.PushClipRect(o, o + size, true);
                dl.AddQuad(v[0], v[1], v[2], v[3], ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.85f)), 1.5f);
                dl.PopClipRect();
            }

            float r = MathF.Max(3f, cell * 0.36f);
            CastleInfo hover = null;
            float hoverD = cell * 0.7f;
            var mouse = ImGui.GetMousePos();
            foreach (var c in castles)
            {
                var p = P(c.Bx, c.By);
                bool seen = castleSeen.ContainsKey(this.ApiToOurBlock(c.Bx, c.By));
                dl.AddCircleFilled(p, r, ImGui.GetColorU32(LiveMapColor(c.Faction)), 16);
                dl.AddCircle(p, r, seen ? 0xFFFFFFFF : 0xC0000000, 16, seen ? 2f : 1f);
                if (c.HasWeapon || c.WeaponPreparing)
                    dl.AddCircle(p, r + 3f, ImGui.GetColorU32(new Vector4(0.72f, 0.45f, 1f, 1f)), 20, 2.5f);
                if (c.UnderAttack)
                {
                    // Pulsing red ring + two crossed swords above the castle.
                    float pulse = 0.55f + (0.45f * MathF.Abs(MathF.Sin((float)ImGui.GetTime() * 3f)));
                    uint red = ImGui.GetColorU32(new Vector4(1f, 0.25f, 0.2f, pulse));
                    dl.AddCircle(p, r + 5f, red, 20, 2.5f);
                    float s = MathF.Max(4f, r * 0.9f);
                    var q = p + new Vector2(-r * 1.4f, -r * 1.6f);
                    uint sw = ImGui.GetColorU32(new Vector4(1f, 0.3f, 0.25f, 1f));
                    dl.AddLine(q + new Vector2(-s, -s), q + new Vector2(s, s), 0xFF000000, 3.5f);
                    dl.AddLine(q + new Vector2(s, -s), q + new Vector2(-s, s), 0xFF000000, 3.5f);
                    dl.AddLine(q + new Vector2(-s, -s), q + new Vector2(s, s), sw, 2f);
                    dl.AddLine(q + new Vector2(s, -s), q + new Vector2(-s, s), sw, 2f);
                    dl.AddLine(q + new Vector2(-s * 0.9f, s * 0.3f), q + new Vector2(-s * 0.3f, s * 0.9f), sw, 2f);   // hilts
                    dl.AddLine(q + new Vector2(s * 0.9f, s * 0.3f), q + new Vector2(s * 0.3f, s * 0.9f), sw, 2f);
                }

                if (cell >= 13f)
                    dl.AddText(p + new Vector2(r * 0.8f, -r * 1.6f), 0xD0E0E0E0, c.Index.ToString(CultureInfo.InvariantCulture));
                float d = Vector2.Distance(mouse, p);
                if (hovered && d < hoverD)
                    (hover, hoverD) = (c, d);
            }

            if (hover == null)
                return;
            var hb = this.ApiToOurBlock(hover.Bx, hover.By);
            bool known = castleSeen.TryGetValue(hb, out var seenAt);
            dl.AddCircle(P(hover.Bx, hover.By), r + 3f, 0xFFFFFFFF, 20, 2f);
            ImGui.BeginTooltip();
            ImGui.TextColored(LiveMapColor(hover.Faction), "#" + hover.Index.ToString(CultureInfo.InvariantCulture) + "  " + (hover.Faction ?? "?"));
            if (!string.IsNullOrEmpty(hover.Account))
                ImGui.TextUnformatted(hover.Account);
            ImGui.TextUnformatted(string.Format(CultureInfo.InvariantCulture,
                this.L("atlas.mm_power", "Power {0:0}% · commanders {1}"), hover.Strength * 100.0, hover.Commanders));
            if (hover.UnderAttack)
                ImGui.TextColored(new Vector4(1f, 0.4f, 0.3f, 1f), this.L("atlas.mm_under_attack", "Under attack"));
            if (hover.HasWeapon || hover.WeaponPreparing)
            {
                var purple = new Vector4(0.78f, 0.55f, 1f, 1f);
                if (hover.WeaponReadyAt is { } wr && wr > DateTime.UtcNow)
                    ImGui.TextColored(purple, string.Format(CultureInfo.InvariantCulture,
                        this.L("atlas.mm_weapon_in", "Weapon ready in {0}"), AgoText(DateTime.UtcNow - (wr - DateTime.UtcNow))));
                else
                    ImGui.TextColored(purple, this.L("atlas.mm_weapon", "Has a weapon: whoever holds the castle can destroy another one"));
            }

            if (hover.Captured is { } cap)
                ImGui.TextDisabled(string.Format(CultureInfo.InvariantCulture, this.L("atlas.mm_held", "Held for {0}"), AgoText(cap)));
            var other = hover.Flags.Where(f => f is not ("UnderAttack" or "HasWeapon" or "WeaponPreparing")).ToArray();
            if (other.Length > 0)
                ImGui.TextColored(new Vector4(1f, 0.5f, 0.4f, 1f), string.Join(", ", other));
            ImGui.Separator();
            if (known)
            {
                ImGui.TextUnformatted(string.Format(CultureInfo.InvariantCulture, this.L("atlas.mm_seen", "On your atlas: {0}"), seenAt.Name ?? "?"));
                ImGui.TextDisabled(this.L("atlas.mm_click_go", "Click to go there."));
            }
            else
            {
                ImGui.TextDisabled(this.L("atlas.mm_unseen", "Not seen on your atlas yet."));
                ImGui.TextDisabled(this.L("atlas.mm_click_head", "Click to head that way (stops where the atlas is unexplored)."));
            }

            ImGui.EndTooltip();
            if (!clicked)
                return;
            string label = "#" + hover.Index.ToString(CultureInfo.InvariantCulture) + " " + (hover.Faction ?? string.Empty);
            if (known)
                this.PanTo(seenAt.Grid, seenAt.Name ?? label);
            else
                this.PanTo(new StdTuple2D<int>((hb.X * AtlasBlockSize) + (AtlasBlockSize / 2), (hb.Y * AtlasBlockSize) + (AtlasBlockSize / 2)), label);
        }
    }
}
