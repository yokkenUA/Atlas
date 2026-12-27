namespace Atlas
{
    using System;
    using System.Drawing;
    using System.Numerics;
    using GameOffsets.Natives;

    // Grid -> screen fit for the "near the view" scans.
    // Node positions are read live from each node element, one cross-process read per node. The
    // periodic scans that find the nodes within a panel of the view used to read EVERY node (15k on
    // a big atlas, ~60 ms). A node's screen centre is (close to) an affine function of its grid
    // position, so a least-squares fit over the nodes read in the last frame predicts where the rest
    // are, and the scans read only the nodes predicted near the view. The fit checks itself against
    // every node read: when the error grows past FitMaxErrorPx (zoom, a re-layout), it is dropped and
    // the scans read every node again until it re-fits.
    public sealed partial class Atlas
    {
        private const float FitMaxErrorPx = 400f;
        private float fitMargin = 64f;
        private const int FitMinSamples = 12;

        // Normal-equation sums: [gx, gy, 1] rows against screen x and y.
        private double fSxx, fSxy, fSx, fSyy, fSy, fN, fSxu, fSyu, fSu, fSxv, fSyv, fSv;
        private float fitMaxErr;
        private bool fitValid;
        private double fAx, fBx, fCx, fAy, fBy, fCy;   // u = fAx*gx + fBx*gy + fCx; v likewise

        // Samples of the frame being drawn (grid, screen centre); de-duplicated by the caller's flow
        // only loosely (a node read by two scans counts twice, harmless for the fit).
        private readonly System.Collections.Generic.List<(int X, int Y, Vector2 C)> fitSamples = new();
        private readonly System.Collections.Generic.List<float> fitErrs = new();

        // Called once per frame before the scans: fit the last frame's samples and check the residual
        // (a fresh fit each frame, so panning only lags it by a frame, which the margin covers).
        private void NearFitBeginFrame()
        {
            fitValid = false;
            if (fitSamples.Count >= FitMinSamples)
            {
                fSxx = fSxy = fSx = fSyy = fSy = fN = fSxu = fSyu = fSu = fSxv = fSyv = fSv = 0;
                foreach (var (gx, gy, c) in fitSamples)
                {
                    double x = gx, y = gy;
                    fSxx += x * x; fSxy += x * y; fSx += x; fSyy += y * y; fSy += y; fN += 1;
                    fSxu += x * c.X; fSyu += y * c.X; fSu += c.X;
                    fSxv += x * c.Y; fSyv += y * c.Y; fSv += c.Y;
                }

                if (this.SolveFit())
                {
                    // 98th percentile, so a stray element or two can't veto the fit.
                    fitErrs.Clear();
                    foreach (var (gx, gy, c) in fitSamples)
                    {
                        float eu = MathF.Abs((float)((fAx * gx) + (fBx * gy) + fCx) - c.X);
                        float ev = MathF.Abs((float)((fAy * gx) + (fBy * gy) + fCy) - c.Y);
                        fitErrs.Add(MathF.Max(eu, ev));
                    }

                    fitErrs.Sort();
                    fitMaxErr = fitErrs[(int)((fitErrs.Count - 1) * 0.98f)];

                    // Nodes are jittered around their cell, so the margin follows the measured error.
                    fitMargin = MathF.Max(64f, fitMaxErr * 1.5f);
                    fitValid = fitMaxErr <= FitMaxErrorPx;
                }
            }

            fitSamples.Clear();
        }

        // A node whose centre was read this frame.
        private void NearFitAdd(StdTuple2D<int> grid, Vector2 center)
        {
            if (grid.X is < -0x8000 or > 0x8000 || grid.Y is < -0x8000 or > 0x8000)
                return;
            if (fitSamples.Count < 20000)
                fitSamples.Add((grid.X, grid.Y, center));
        }

        // True when the node is predicted inside `near` (with the error margin), or when there is no fit.
        private bool NearFitMaybeIn(StdTuple2D<int> grid, in RectangleF near)
        {
            if (!fitValid)
                return true;
            float u = (float)((fAx * grid.X) + (fBx * grid.Y) + fCx);
            float v = (float)((fAy * grid.X) + (fBy * grid.Y) + fCy);
            return u >= near.Left - fitMargin && u <= near.Right + fitMargin
                && v >= near.Top - fitMargin && v <= near.Bottom + fitMargin;
        }

        private bool SolveFit()
        {
            // | Sxx Sxy Sx | |a|   |Sxu|
            // | Sxy Syy Sy | |b| = |Syu|
            // | Sx  Sy  N  | |c|   |Su |
            double m00 = fSxx, m01 = fSxy, m02 = fSx, m11 = fSyy, m12 = fSy, m22 = fN;
            double det = (m00 * ((m11 * m22) - (m12 * m12))) - (m01 * ((m01 * m22) - (m12 * m02))) + (m02 * ((m01 * m12) - (m11 * m02)));
            if (Math.Abs(det) < 1e-6)
                return false;
            (double, double, double) Solve(double r0, double r1, double r2)
            {
                double a = ((r0 * ((m11 * m22) - (m12 * m12))) - (m01 * ((r1 * m22) - (m12 * r2))) + (m02 * ((r1 * m12) - (m11 * r2)))) / det;
                double b = ((m00 * ((r1 * m22) - (m12 * r2))) - (r0 * ((m01 * m22) - (m12 * m02))) + (m02 * ((m01 * r2) - (r1 * m02)))) / det;
                double c = ((m00 * ((m11 * r2) - (r1 * m12))) - (m01 * ((m01 * r2) - (r1 * m02))) + (r0 * ((m01 * m12) - (m11 * m02)))) / det;
                return (a, b, c);
            }

            (fAx, fBx, fCx) = Solve(fSxu, fSyu, fSu);
            (fAy, fBy, fCy) = Solve(fSxv, fSyv, fSv);
            return !double.IsNaN(fAx) && !double.IsNaN(fAy);
        }
    }
}
