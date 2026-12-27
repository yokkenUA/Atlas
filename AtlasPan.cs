namespace Atlas
{
    using GameHelper;
    using GameOffsets.Natives;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Drawing;
    using System.Linq;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using System.Threading.Tasks;

    // Atlas navigation: pan the atlas to a node by emulated mouse drags (user-approved 2026-12-26).
    // The drag is posted as window messages to the game (WM_LBUTTONDOWN / WM_MOUSEMOVE / WM_LBUTTONUP,
    // the way AutoHotKeyTrigger sends its key-ups): the real cursor never moves and no other window
    // can be hit. Measured live: a 300 px drag moves the atlas ~283 px, so the loop re-measures
    // after every drag. Target position: the node itself once it is loaded, otherwise extrapolated
    // from a least-squares grid -> screen fit over all loaded nodes (the atlas is a linear grid).
    public sealed partial class Atlas
    {
        private const int WmMouseMove = 0x0200, WmLButtonDown = 0x0201, WmLButtonUp = 0x0202, MkLButton = 0x0001;
        private const int PanMaxSteps = 250;
        private static readonly long PanSettleTicks = Stopwatch.Frequency / 5;
        private static readonly long PanFlashTicks = Stopwatch.Frequency * 4;

        private StdTuple2D<int>? panTarget;
        private string panTargetName;
        private int panSteps, panStalls;
        private volatile bool panBusy;
        private long panNextStep, panLastTick, panFlashUntil;
        private StdTuple2D<int> panFlashGrid;
        private Vector2 panLastTargetScreen, panLastDrag;
        private bool panLastExact;
        private float panGain = 0.8f;   // atlas movement per mouse travel, learnt while panning
        private bool panLastSingle;
        private float panLastMouse;
        private string panStatus;
        private readonly Random panRng = new();
        private PanPoint panCursor;                    // real cursor at the start: any change = the user took over
        private volatile bool panCursorMoved;
        private readonly List<string> panLog = new();  // last navigation, one line per step (gh-bridge diagnostics)

        [StructLayout(LayoutKind.Sequential)]
        private struct PanPoint
        {
            public int X, Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out PanPoint p);

        // The user takes over once the real cursor is more than PanCancelPx away from where it was at
        // the start (straight-line distance): a nudge of the hand does not stop the navigation.
        private const int PanCancelPx = 15;

        private bool CursorMovedSincePanStart()
        {
            if (!GetCursorPos(out var p))
                return false;
            long dx = p.X - panCursor.X, dy = p.Y - panCursor.Y;
            return (dx * dx) + (dy * dy) > PanCancelPx * PanCancelPx;
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private static IntPtr PanLParam(Vector2 p) =>
            (IntPtr)((((int)p.Y & 0xFFFF) << 16) | ((int)p.X & 0xFFFF));

        private static IntPtr GameWindowHandle()
        {
            try
            {
                return Process.GetProcessById((int)Core.Process.Pid).MainWindowHandle;
            }
            catch (Exception)
            {
                return IntPtr.Zero;
            }
        }

        private void PanTo(StdTuple2D<int> grid, string name)
        {
            panTarget = grid;
            panTargetName = name;
            panSteps = 0;
            panStalls = 0;
            panNextStep = 0;
            panLastDrag = Vector2.Zero;
            panLastTick = Stopwatch.GetTimestamp();
            panStatus = null;
            panCursorMoved = false;
            GetCursorPos(out panCursor);
            panLog.Clear();
            panLog.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "target {0} ({1},{2})", name, grid.X, grid.Y));
        }

        private void PanStop(string status)
        {
            if (panTarget.HasValue)
                panLog.Add("stop: " + (status ?? "arrived / stopped by the user"));
            panTarget = null;
            panStatus = status;
        }

        // Screen rects of the visible accessible nodes, padded, for picking an empty spot to press on.
        private List<RectangleF> PanNodeRects(Vector2 ds)
        {
            const float pad = 14f;
            var list = new List<RectangleF>(256);
            foreach (var nd in nodeCache)
            {
                // Only an accessible node opens its map window on a click; the rest ignore it.
                if (nd.State != AtlasNodeState.AccessibleNow)
                    continue;
                var ub = ReadBaseCached(nd.Address);
                if ((ub.Flags & IsVisibleMask) == 0)
                    continue;
                var sc = ComputeScalePair(in ub);
                var tl = GetLeafTopLeft(in ub);
                float w = ub.UnscaledSize.X * sc.X, h = ub.UnscaledSize.Y * sc.Y;
                if (!float.IsFinite(tl.X) || !float.IsFinite(tl.Y) || tl.X > ds.X || tl.Y > ds.Y || tl.X + w < 0f || tl.Y + h < 0f)
                    continue;
                list.Add(new RectangleF(tl.X - pad, tl.Y - pad, w + (2 * pad), h + (2 * pad)));
            }

            return list;
        }

        // Screen center of a loaded node (null when the grid is not in the node cache).
        private Vector2? NodeScreenCenter(StdTuple2D<int> grid)
        {
            foreach (var nd in nodeCache)
            {
                if (nd.GridPosition.X != grid.X || nd.GridPosition.Y != grid.Y)
                    continue;
                var ub = ReadBaseCached(nd.Address);
                var sc = ComputeScalePair(in ub);
                return GetLeafTopLeft(in ub) + (new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f);
            }

            return null;
        }

        // Least-squares affine fit screen = t + ax * grid.X + ay * grid.Y over the loaded nodes.
        // Only nodes placed on or next to the screen count, and of those not the ones the client
        // has parked: nodes of atlas pieces out of view keep stale positions, many of them stacked
        // on one spot near the panel origin (live 2026-12-26: such a stack pinned every fitted target
        // to (42,48) whatever the drag did). Stacks are dropped, then outliers of a first fit.
        private string panFitInfo;

        private bool AtlasGridFit(out Vector2 ax, out Vector2 ay, out Vector2 t)
        {
            ax = ay = t = default;
            var ds = ImGui.GetIO().DisplaySize;
            var screen = new RectangleF(0f, 0f, ds.X, ds.Y);
            var shown = new List<(double Gx, double Gy, double Sx, double Sy)>(512);
            var onScreen = new List<(double Gx, double Gy, double Sx, double Sy)>(1024);
            foreach (var nd in nodeCache)
            {
                var ub = ReadBaseCached(nd.Address);
                var sc = ComputeScalePair(in ub);
                var c = GetLeafTopLeft(in ub) + (new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y) * 0.5f);
                if (!float.IsFinite(c.X) || !float.IsFinite(c.Y) || !screen.Contains(c.X, c.Y))
                    continue;
                var p = ((double)nd.GridPosition.X, (double)nd.GridPosition.Y, (double)c.X, (double)c.Y);
                onScreen.Add(p);
                if ((ub.Flags & IsVisibleMask) != 0)
                    shown.Add(p);
            }

            // Parked atlas pieces leave many nodes stacked on one spot; a fit over a stack collapses
            // to a zero grid step. Drop every screen cell that holds more than one grid position.
            static List<(double Gx, double Gy, double Sx, double Sy)> Unstack(List<(double Gx, double Gy, double Sx, double Sy)> l) =>
                l.GroupBy(q => ((int)Math.Round(q.Sx / 4.0), (int)Math.Round(q.Sy / 4.0)))
                 .Where(g => g.Select(q => (q.Gx, q.Gy)).Distinct().Count() == 1)
                 .Select(g => g.First()).ToList();
            shown = Unstack(shown);
            onScreen = Unstack(onScreen);
            var cand = shown.Count >= 12 ? shown : onScreen;
            if (cand.Count < 12)
            {
                panFitInfo = string.Format(System.Globalization.CultureInfo.InvariantCulture, "fit failed: {0} on screen, {1} shown", onScreen.Count, shown.Count);
                return false;
            }

            // RANSAC: the largest set of nodes that agree on one grid -> screen mapping within 20 px.
            const float tol = 20f;
            List<(double Gx, double Gy, double Sx, double Sy)> best = null;
            var tri = new List<(double Gx, double Gy, double Sx, double Sy)>(3);
            for (int it = 0; it < 150; it++)
            {
                tri.Clear();
                for (int k = 0; k < 3; k++)
                    tri.Add(cand[panRng.Next(cand.Count)]);
                if (!SolveAffine(tri, out var a1, out var b1, out var t1, 3))
                    continue;
                var inl = cand.Where(q => Vector2.Distance(t1 + (a1 * (float)q.Gx) + (b1 * (float)q.Gy), new Vector2((float)q.Sx, (float)q.Sy)) <= tol).ToList();
                if (best == null || inl.Count > best.Count)
                    best = inl;
            }

            if (best == null || best.Count < 8 || !SolveAffine(best, out ax, out ay, out t, 8))
            {
                panFitInfo = string.Format(System.Globalization.CultureInfo.InvariantCulture, "fit failed: best consensus {0}/{1}", best?.Count ?? 0, cand.Count);
                return false;
            }

            // A real atlas grid step is tens of pixels and the two axes are not parallel.
            float cross = MathF.Abs((ax.X * ay.Y) - (ay.X * ax.Y));
            if (ax.Length() < 10f || ay.Length() < 10f || cross < 0.2f * ax.Length() * ay.Length())
            {
                panFitInfo = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "fit rejected: degenerate step x({0:0.0},{1:0.0}) y({2:0.0},{3:0.0}), {4}/{5} agree",
                    ax.X, ax.Y, ay.X, ay.Y, best.Count, cand.Count);
                ax = ay = t = default;
                return false;
            }

            var axv = ax;
            var ayv = ay;
            var tv = t;
            double rms = Math.Sqrt(best.Average(q =>
            {
                double r = Vector2.Distance(tv + (axv * (float)q.Gx) + (ayv * (float)q.Gy), new Vector2((float)q.Sx, (float)q.Sy));
                return r * r;
            }));
            panFitInfo = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "fit {0}/{1} agree ({2} on screen, {3} shown) rms {4:0.0}px, step x({5:0.0},{6:0.0}) y({7:0.0},{8:0.0})",
                best.Count, cand.Count, onScreen.Count, shown.Count, rms, ax.X, ax.Y, ay.X, ay.Y);
            return true;
        }

        private static bool SolveAffine(List<(double Gx, double Gy, double Sx, double Sy)> pts, out Vector2 ax, out Vector2 ay, out Vector2 t, int minPts = 12)
        {
            ax = ay = t = default;
            int n = pts.Count;
            if (n < minPts)
                return false;
            double mgx = 0, mgy = 0, msx = 0, msy = 0;
            foreach (var p in pts)
            {
                mgx += p.Gx;
                mgy += p.Gy;
                msx += p.Sx;
                msy += p.Sy;
            }

            mgx /= n;
            mgy /= n;
            msx /= n;
            msy /= n;
            double gxx = 0, gxy = 0, gyy = 0, xgx = 0, xgy = 0, ygx = 0, ygy = 0;
            foreach (var p in pts)
            {
                double gx = p.Gx - mgx, gy = p.Gy - mgy, sx = p.Sx - msx, sy = p.Sy - msy;
                gxx += gx * gx;
                gxy += gx * gy;
                gyy += gy * gy;
                xgx += sx * gx;
                xgy += sx * gy;
                ygx += sy * gx;
                ygy += sy * gy;
            }

            double det = (gxx * gyy) - (gxy * gxy);
            if (det <= 1e-9 * gxx * gyy)
                return false;
            double a = ((xgx * gyy) - (xgy * gxy)) / det, b = ((xgy * gxx) - (xgx * gxy)) / det;
            double c2 = ((ygx * gyy) - (ygy * gxy)) / det, d = ((ygy * gxx) - (ygx * gxy)) / det;
            ax = new Vector2((float)a, (float)c2);   // screen delta per +1 grid X
            ay = new Vector2((float)b, (float)d);    // screen delta per +1 grid Y
            t = new Vector2((float)(msx - (a * mgx) - (b * mgy)), (float)(msy - (c2 * mgx) - (d * mgy)));
            return true;
        }

        // Grid coordinate under a screen point (for "nearest to the view"); null without a fit.
        private Vector2? ScreenToGrid(Vector2 s)
        {
            if (!this.AtlasGridFit(out var ax, out var ay, out var t))
                return null;
            float det = (ax.X * ay.Y) - (ay.X * ax.Y);
            if (MathF.Abs(det) < 1e-6f)
                return null;
            var r = s - t;
            return new Vector2(((r.X * ay.Y) - (ay.X * r.Y)) / det, ((ax.X * r.Y) - (r.X * ax.Y)) / det);
        }

        // Per frame while the atlas is open (after the node cache refresh).
        private void PanTick()
        {
            long now = Stopwatch.GetTimestamp();
            this.DrawPanFlash(now);
            if (!panTarget.HasValue)
                return;
            panLastTick = now;
            if (panCursorMoved || this.CursorMovedSincePanStart())
            {
                if (!panBusy)
                    this.PanStop(this.L("atlas.nav_mouse", "Stopped: the mouse moved."));
                panCursorMoved = true;
                return;
            }

            if (panBusy || now < panNextStep)
                return;

            var grid = panTarget.Value;
            var ds = ImGui.GetIO().DisplaySize;
            var center = ds * 0.5f;
            Vector2 target;
            bool exact = false;
            // The node's own position counts only while it is on screen: a loaded node of a parked
            // atlas piece keeps a stale position (live: "exact" (-5761,2436) sent a 23k px drag).
            if (this.NodeScreenCenter(grid) is { } c && c.X >= 0f && c.Y >= 0f && c.X <= ds.X && c.Y <= ds.Y)
            {
                target = c;
                exact = true;
            }
            else if (this.AtlasGridFit(out var ax, out var ay, out var t))
                target = t + (ax * grid.X) + (ay * grid.Y);
            else
            {
                this.PanStop(this.L("atlas.nav_no_fit", "Not enough atlas nodes on screen to find the way."));
                return;
            }

            var d = center - target;
            panLog.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "step {0}: {1} target ({2:0},{3:0}) d ({4:0},{5:0}) |d| {6:0}, nodes {7}",
                panSteps, exact ? "exact" : "fit", target.X, target.Y, d.X, d.Y, d.Length(), nodeCache.Count));
            if (!exact)
                panLog.Add("  " + panFitInfo);
            if (panLog.Count > 400)
                panLog.RemoveRange(1, 100);
            // A target that is no node (an unseen castle's block center) ends once the fit puts it
            // near the middle of the screen.
            bool blockTarget = !exact && !nodeCache.Any(n => n.GridPosition.X == grid.X && n.GridPosition.Y == grid.Y)
                && !memNodes.ContainsKey((grid.X, grid.Y));
            if (blockTarget && d.Length() < 80f)
            {
                this.PanStop(null);
                return;
            }

            if (exact && d.Length() < 30f)
            {
                panFlashGrid = grid;
                panFlashUntil = now + PanFlashTicks;
                this.PanStop(null);
                return;
            }

            // How far did the last burst move the atlas, against what was commanded? Learn the gain
            // (live: 0.5..0.8 of the mouse travel for long drags); three bursts with almost no
            // effect = stuck.
            if (panSteps > 0 && panLastDrag != Vector2.Zero)
            {
                var movedV = target - panLastTargetScreen;
                float cmd = panLastDrag.Length();
                float along = Vector2.Dot(movedV, panLastDrag / cmd);
                // gain = atlas movement per mouse travel (cmd is the EXPECTED movement = travel * gain).
                if (exact == panLastExact && cmd > 60f && panLastMouse > 1f)
                    panGain = Math.Clamp((panGain * 0.5f) + (Math.Clamp(along / panLastMouse, 0.2f, 1.3f) * 0.5f), 0.3f, 1.2f);
                panStalls = along < cmd * 0.15f ? panStalls + 1 : 0;
                if (panStalls >= 3)
                {
                    this.PanStop(this.L("atlas.nav_stuck", "The atlas does not move (edge of the atlas, or a window is in the way)."));
                    return;
                }
            }

            if (++panSteps > PanMaxSteps)
            {
                this.PanStop(this.L("atlas.nav_too_far", "Stopped: too many steps."));
                return;
            }

            var hwnd = GameWindowHandle();
            if (hwnd == IntPtr.Zero)
            {
                this.PanStop(this.L("atlas.nav_no_window", "Game window not found."));
                return;
            }

            // Mouse travel wanted = remaining distance / gain, split into segments that fit the safe
            // middle of the screen (both ends away from the side tabs and the top bar). A burst runs
            // up to 4 segments back to back while the target is only extrapolated, then re-measures;
            // once the node itself is loaded, one segment at a time for the exact finish.
            var safe = new RectangleF(ds.X * 0.14f, ds.Y * 0.14f, ds.X * 0.72f, ds.Y * 0.72f);
            var dir = Vector2.Normalize(d);
            float segMax = MathF.Min(
                MathF.Abs(dir.X) > 1e-3f ? safe.Width / MathF.Abs(dir.X) : float.MaxValue,
                MathF.Abs(dir.Y) > 1e-3f ? safe.Height / MathF.Abs(dir.Y) : float.MaxValue);
            float travel = d.Length() / panGain;
            // The game keeps dragging when the cursor leaves the window (user-confirmed 2026-12-26), so
            // anything farther than one screen is one press dragged all the way.
            bool single = travel > segMax;
            int segCount, moves;
            float segLen;
            Vector2 from, to;
            if (single)
            {
                // One press, dragged all the way: from inside the safe area out past the window edge
                // (lParam carries signed 16-bit client coordinates).
                segCount = 1;
                segLen = MathF.Min(travel, 30000f);
                from = center - (dir * segMax * 0.5f);
                to = from + (dir * segLen);
                to = new Vector2(Math.Clamp(to.X, -32000f, 32000f), Math.Clamp(to.Y, -32000f, 32000f));
                moves = Math.Clamp((int)(segLen / 45f), 14, 700);
            }
            else
            {
                segCount = Math.Clamp((int)MathF.Ceiling(travel / segMax), 1, exact ? 1 : 4);
                segLen = MathF.Min(segMax, travel / segCount);
                var seg = dir * segLen;
                from = center - (seg * 0.5f);
                to = center + (seg * 0.5f);
                moves = 14 + panRng.Next(4);
            }

            // The press must land on empty atlas: a press on a node opens its map window. Every point
            // the press will grab (one per segment: the atlas under `from` shifts by one segment each
            // time) has to be clear of every visible node; shift the whole drag until it is.
            var nodeRects = this.PanNodeRects(ds);
            var grabStep = (to - from) * panGain;
            bool Clear(Vector2 off)
            {
                var f = from + off;
                if (!safe.Contains(f.X, f.Y) || (!single && !safe.Contains(to.X + off.X, to.Y + off.Y)))
                    return false;
                for (int k = 0; k < segCount; k++)
                {
                    var g = f + (grabStep * k);
                    foreach (var r in nodeRects)
                        if (r.Contains(g.X, g.Y))
                            return false;
                }

                return true;
            }

            Vector2? shift = null;
            for (int ring = 0; ring <= 12 && shift == null; ring++)
            {
                int n = ring == 0 ? 1 : ring * 8;
                for (int j = 0; j < n && shift == null; j++)
                {
                    float ang = (MathF.Tau * j / n) + ring;
                    var off = ring == 0 ? Vector2.Zero : new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * (ring * 22f);
                    if (Clear(off))
                        shift = off;
                }
            }

            if (shift == null)
            {
                this.PanStop(this.L("atlas.nav_no_room", "No empty spot on the atlas to grab."));
                return;
            }

            from += shift.Value;
            to += shift.Value;
            panLastTargetScreen = target;
            panLastDrag = dir * segLen * segCount * panGain;   // expected atlas movement
            panLastMouse = segLen * segCount;                  // mouse travel
            panLastExact = exact;
            panLastSingle = single;
            panLog.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "  {0} {1} x {2:0} px, gain {3:0.00}", single ? "single drag" : "burst", segCount, segLen, panGain));
            panBusy = true;
            var delays = new int[(segCount * (moves + 3)) + 1];
            for (int i = 0; i < delays.Length; i++)
                delays[i] = 9 + panRng.Next(6);
            Task.Run(async () =>
            {
                int di = 0;
                try
                {
                    for (int sgi = 0; sgi < segCount && !panCursorMoved; sgi++)
                    {
                        PostMessage(hwnd, WmMouseMove, IntPtr.Zero, PanLParam(from));
                        await Task.Delay(delays[di++]);
                        PostMessage(hwnd, WmLButtonDown, (IntPtr)MkLButton, PanLParam(from));
                        await Task.Delay(delays[di++]);
                        var last = from;
                        for (int i = 1; i <= moves; i++)
                        {
                            await Task.Delay(delays[di++]);
                            if (this.CursorMovedSincePanStart())
                            {
                                panCursorMoved = true;   // the user grabbed the mouse: let go right here
                                break;
                            }

                            last = Vector2.Lerp(from, to, i / (float)moves);
                            PostMessage(hwnd, WmMouseMove, (IntPtr)MkLButton, PanLParam(last));
                        }

                        await Task.Delay(delays[di++]);
                        PostMessage(hwnd, WmLButtonUp, IntPtr.Zero, PanLParam(last));
                        await Task.Delay(30);
                    }
                }
                finally
                {
                    panNextStep = Stopwatch.GetTimestamp() + PanSettleTicks;
                    panLastTick = Stopwatch.GetTimestamp();   // the closed-atlas timeout counts from here
                    cacheFrameCounter = CacheRefreshFrames;   // re-read the nodes the drag brought in
                    panBusy = false;
                }
            });
        }

        // Called while the atlas is not drawn: a navigation in progress is abandoned once the
        // atlas has been closed for a moment.
        private void PanAtlasClosed()
        {
            // The game hides its node list for up to ~1.5 s at times (more often while a far drag
            // loads new atlas pieces), so only a longer absence counts as the atlas being closed.
            if (panTarget.HasValue && !panBusy && Stopwatch.GetTimestamp() - panLastTick > 4 * Stopwatch.Frequency)
                this.PanStop(this.L("atlas.nav_closed", "Stopped: the atlas was closed."));
        }

        private void DrawPanFlash(long now)
        {
            if (now >= panFlashUntil || this.NodeScreenCenter(panFlashGrid) is not { } c)
                return;
            float phase = (float)((panFlashUntil - now) / (double)Stopwatch.Frequency);
            float r = 26f + (8f * MathF.Abs(MathF.Sin(phase * 4f)));
            var fg = ImGui.GetForegroundDrawList();
            fg.AddCircle(c, r + 2f, 0xC0000000, 48, 6f);
            fg.AddCircle(c, r, ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.2f, 1f)), 48, 3.5f);
        }
    }
}
