using System;
using System.Collections.Generic;

namespace Pieced.Tracking
{
    /// <summary>
    /// Settings for <see cref="FistFusionFilter"/>. Defaults match tools/cv/fusion.py, where they were tuned against
    /// a side camera (tools/cv/benchmark_depth.py). Camera geometry is filled in by calibration.
    /// </summary>
    [Serializable]
    public sealed class FistFusionParams
    {
        public double accelNoise = 0.2;          // m/s^2/sqrt(Hz), phone acceleration error
        public double velocityTau = 0.5;         // s; velocity decays toward zero (0 = off)
        public double depthTau = 1.0;            // s; depth decays toward guard (0 = off)
        public double behindTau = 0.3;           // s; faster decay while behind guard (0 = depthTau)
        public double camSigma = 0.015;          // m, camera wrist noise at rest
        public double camSigmaPerSpeed = 0.03;   // m per (m/s)
        public double leakSide, leakUp;          // camera (side, up) shift per metre toward the camera
        public double gate = 13.8;               // chi-square (2 dof, 99.9%): more surprising frames are down-weighted
        public double stillAccel = 0.06;         // g
        public double stillGyro = 0.3;           // rad/s
        public int stillSamples = 8;             // 80 ms at 100 Hz
        public double zuptSigma = 0.05;          // m/s
        public double guardSigma = 0.05;         // m
        public double guardRadius = 0.10;        // m, how close to the guard spot counts as "at guard"
        public bool guardCheckPixel = true;      // judge "at guard" from the camera's wrist pixel (false: the filter's side/up)
        public double guardPxAge = 0.3;          // s; older camera pixels don't count for the guard check
        public double reach = 0.55;              // m in front of guard
        public double behind = 0.20;             // m behind guard
        // perspective camera geometry
        public double fx = 907, cx = 640, cy = 360;
        public double guardU = 640, guardV = 360; // pixel where the phone fist's wrist sits in guard
        public double guardZ = 2.0;               // m from the camera to the guard spot

        public FistFusionParams Clone() => (FistFusionParams)MemberwiseClone();
    }

    /// <summary>
    /// Kalman filter for the fist holding the phone: a port of tools/cv/fusion.py (FistFilter). Keep the two in step;
    /// FistFusionParityTests runs both on the same recording.
    ///
    /// Frame: camera-aligned, fixed in the room. side (+ = your right), up, fwd (toward the camera), metres; origin =
    /// guard. State: position (3), velocity (3). (The Python filter has an optional accelerometer-bias state that is
    /// off by default; with it off the bias stays exactly zero, so it's left out here.)
    /// </summary>
    public sealed class FistFusionFilter
    {
        public const int N = 6;
        public readonly double[] x = new double[N];
        public double[,] P = new double[N, N];
        public FistFusionParams Params { get; }

        public FistFusionFilter(FistFusionParams prm)
        {
            Params = prm;
            double[] d = { 0.02, 0.02, 0.05, 0.1, 0.1, 0.1 };
            for (int i = 0; i < N; i++) P[i, i] = d[i] * d[i];
        }

        public void Restore(double[] xs, double[,] ps)
        {
            Array.Copy(xs, x, N);
            P = (double[,])ps.Clone();
        }

        /// <summary>aDev: true acceleration in the device frame (m/s²); M: device → camera-frame rotation.</summary>
        public void Predict(double[] aDev, double[,] M, double dt)
        {
            var prm = Params;
            var a = new double[3];
            for (int i = 0; i < 3; i++) a[i] = M[i, 0] * aDev[0] + M[i, 1] * aDev[1] + M[i, 2] * aDev[2];
            double decay = prm.velocityTau > 0 ? Math.Exp(-dt / prm.velocityTau) : 1.0;
            for (int i = 0; i < 3; i++)
            {
                x[i] += x[3 + i] * dt + 0.5 * a[i] * dt * dt;
                x[3 + i] = x[3 + i] * decay + a[i] * dt;
            }
            var F = Mat.Identity(N);
            for (int i = 0; i < 3; i++) { F[i, 3 + i] = dt; F[3 + i, 3 + i] = decay; }
            if (prm.depthTau > 0) // pull depth back toward guard: an accelerometer bias can't run away
            {
                double tau = prm.behindTau > 0 && x[2] < 0 ? prm.behindTau : prm.depthTau;
                double k = Math.Exp(-dt / tau);
                x[2] *= k;
                for (int j = 0; j < N; j++) F[2, j] *= k;
            }
            // Q = G G^T q^2 / dt with G = [0.5 dt^2 I; dt I]
            double q = prm.accelNoise * prm.accelNoise / dt, g0 = 0.5 * dt * dt, g1 = dt;
            P = Mat.Mul(Mat.Mul(F, P), Mat.T(F));
            for (int i = 0; i < 3; i++)
            {
                P[i, i] += g0 * g0 * q;
                P[i, 3 + i] += g0 * g1 * q;
                P[3 + i, i] += g1 * g0 * q;
                P[3 + i, 3 + i] += g1 * g1 * q;
            }
        }

        /// <summary>y = innovation (measurement − prediction). Returns (NIS, accepted).</summary>
        public (double nis, bool accepted) Update(double[] y, double[,] H, double[,] R, double gate = double.NaN)
        {
            var Ht = Mat.T(H);
            var PHt = Mat.Mul(P, Ht);
            var S = Mat.Add(Mat.Mul(H, PHt), R);
            var Si = Mat.Inverse(S);
            double nis = Mat.Dot(y, Mat.Mul(Si, y));
            bool accepted = true;
            if (!double.IsNaN(gate) && nis > gate)
            {
                // Soft gate: inflate the noise so the reading counts only as much as it's plausible.
                R = Mat.Scale(R, nis / gate);
                S = Mat.Add(Mat.Mul(H, PHt), R);
                Si = Mat.Inverse(S);
                accepted = false;
            }
            var K = Mat.Mul(PHt, Si);
            var Ky = Mat.Mul(K, y);
            for (int i = 0; i < N; i++) x[i] += Ky[i];
            var IKH = Mat.Sub(Mat.Identity(N), Mat.Mul(K, H));
            P = Mat.Add(Mat.Mul(Mat.Mul(IKH, P), Mat.T(IKH)), Mat.Mul(Mat.Mul(K, R), Mat.T(K))); // Joseph form
            return (nis, accepted);
        }

        /// <summary>Pixel (u, v) of the fist and its 2×3 Jacobian w.r.t. (side, up, fwd).</summary>
        public static (double u, double v, double[,] J) Project(FistFusionParams prm, double[] x)
        {
            double side = x[0], up = x[1], fwd = x[2], ls = prm.leakSide, lu = prm.leakUp;
            double s = side + ls * fwd, u_ = up + lu * fwd;
            double zg = prm.guardZ;
            double Xg = (prm.guardU - prm.cx) / prm.fx * zg, Yg = (prm.guardV - prm.cy) / prm.fx * zg;
            double X = Xg - s, Y = Yg - u_, Z = Math.Max(zg - fwd, 0.3); // your right = image left; fwd = closer
            var J = new double[2, 3];
            J[0, 0] = -prm.fx / Z; J[0, 2] = prm.fx * (-ls / Z + X / (Z * Z));
            J[1, 1] = -prm.fx / Z; J[1, 2] = prm.fx * (-lu / Z + Y / (Z * Z));
            return (prm.cx + prm.fx * X / Z, prm.cy + prm.fx * Y / Z, J);
        }

        public static double PxPerM(FistFusionParams prm, double[] x) => prm.fx / Math.Max(prm.guardZ - x[2], 0.3);

        public (double nis, bool accepted) CameraUpdate(double u, double v)
        {
            var (hu, hv, J) = Project(Params, x);
            var H = new double[2, N];
            for (int i = 0; i < 2; i++) for (int j = 0; j < 3; j++) H[i, j] = J[i, j];
            double speed = Math.Sqrt(x[3] * x[3] + x[4] * x[4] + x[5] * x[5]);
            double sigma = (Params.camSigma + Params.camSigmaPerSpeed * speed) * PxPerM(Params, x);
            var R = new double[2, 2];
            R[0, 0] = R[1, 1] = sigma * sigma;
            return Update(new[] { u - hu, v - hv }, H, R, Params.gate);
        }

        public void StillUpdate(bool nearGuard)
        {
            var H = new double[3, N];
            for (int i = 0; i < 3; i++) H[i, 3 + i] = 1;
            double z2 = Params.zuptSigma * Params.zuptSigma;
            Update(new[] { -x[3], -x[4], -x[5] }, H, new double[,] { { z2, 0, 0 }, { 0, z2, 0 }, { 0, 0, z2 } });
            if (nearGuard)
            {
                var Hg = new double[1, N]; Hg[0, 2] = 1;
                Update(new[] { -x[2] }, Hg, new double[,] { { Params.guardSigma * Params.guardSigma } });
            }
        }

        public void ReachUpdate()
        {
            double z = x[2];
            double limit = z > Params.reach ? Params.reach : z < -Params.behind ? -Params.behind : double.NaN;
            if (double.IsNaN(limit)) return;
            var H = new double[1, N]; H[0, 2] = 1;
            Update(new[] { limit - z }, H, new double[,] { { 0.03 * 0.03 } });
        }

        /// <summary>Is the fist at its guard spot? Judged from the newest camera pixel when there's a recent one.</summary>
        public static bool NearGuard(FistFusionParams prm, double[] x, bool hasPx, double pxTime, double u, double v, double t)
        {
            if (prm.guardCheckPixel && hasPx && t - pxTime <= prm.guardPxAge)
            {
                double k = prm.fx / prm.guardZ; // px per metre at the guard spot
                return Hypot(u - prm.guardU, v - prm.guardV) < prm.guardRadius * k;
            }
            return Hypot(x[0], x[1]) < prm.guardRadius;
        }

        private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);
    }

    /// <summary>
    /// Runs <see cref="FistFusionFilter"/> live, as tools/cv/fusion.py's run() does: phone samples in order, and each
    /// camera frame applied at its CAPTURE time though it arrives later. On a camera frame the filter rewinds to the
    /// phone sample before the capture, applies it, and replays the phone samples since.
    /// </summary>
    public sealed class FistFusionRunner
    {
        private sealed class Entry
        {
            public double t, dt;
            public bool predict, still;
            public double[] aDev;
            public double[,] M;
            public readonly List<(double captureTime, double u, double v)> frames = new List<(double, double, double)>();
            public double[] x;
            public double[,] P;
            public bool hasPx;
            public double pxTime, pxU, pxV;
            public bool nearGuard;
        }

        private readonly FistFusionFilter filter;
        private readonly List<Entry> history = new List<Entry>();
        private readonly int capacity;
        private bool hasPx;
        private double pxTime, pxU, pxV;
        private long count; // phone samples ever added (history may have dropped the oldest)

        /// <param name="capacity">Phone samples kept for rewinding (200 = 2 s at 100 Hz; frames older than that are dropped).</param>
        public FistFusionRunner(FistFusionParams prm, int capacity = 200)
        {
            filter = new FistFusionFilter(prm);
            this.capacity = Math.Max(capacity, 2);
        }

        public FistFusionParams Params => filter.Params;
        /// <summary>Current estimate: side, up, fwd (m), then velocity (m/s), camera frame, origin = guard.</summary>
        public double[] State => filter.x;
        public double LastTime => history.Count > 0 ? history[history.Count - 1].t : double.NaN;
        public bool NearGuard => history.Count > 0 && history[history.Count - 1].nearGuard;
        public long CamerasApplied { get; private set; }
        public long CamerasDropped { get; private set; }

        /// <summary>One phone sample: time (s), true device acceleration (m/s²), device → camera rotation, still flag.</summary>
        public void AddPhone(double t, double[] aDev, double[,] M, bool still)
        {
            var e = new Entry { t = t, aDev = (double[])aDev.Clone(), M = (double[,])M.Clone(), still = still };
            if (count > 0)
            {
                e.predict = true;
                e.dt = Math.Min(Math.Max(t - history[history.Count - 1].t, 1e-4), 0.05);
            }
            count++;
            history.Add(e);
            if (history.Count > capacity) history.RemoveAt(0);
            Step(e);
        }

        /// <summary>
        /// A camera frame (wrist pixel) captured at <paramref name="captureTime"/> on the phone samples' clock.
        /// Returns false if it's older than the history (or older than the first phone sample).
        /// </summary>
        public bool AddCamera(double captureTime, double u, double v)
        {
            if (double.IsNaN(u) || double.IsNaN(v) || history.Count == 0) return false;
            int kc = history.FindLastIndex(e => e.t <= captureTime);
            // as fusion.py: the frame attaches to the last phone sample at or before its capture, and needs the state
            // from the sample before that to rewind to
            long absolute = count - history.Count + kc;
            if (kc < 1 || absolute < 1) { CamerasDropped++; return false; }
            history[kc].frames.Add((captureTime, u, v));
            var prev = history[kc - 1];
            filter.Restore(prev.x, prev.P);
            (hasPx, pxTime, pxU, pxV) = (prev.hasPx, prev.pxTime, prev.pxU, prev.pxV);
            for (int k = kc; k < history.Count; k++) Step(history[k]);
            CamerasApplied++;
            return true;
        }

        private void Step(Entry e)
        {
            var prm = filter.Params;
            if (e.predict) filter.Predict(e.aDev, e.M, e.dt);
            e.nearGuard = FistFusionFilter.NearGuard(prm, filter.x, hasPx, pxTime, pxU, pxV, e.t);
            if (e.still) filter.StillUpdate(e.nearGuard);
            filter.ReachUpdate();
            foreach (var f in e.frames)
            {
                filter.CameraUpdate(f.u, f.v);
                (hasPx, pxTime, pxU, pxV) = (true, f.captureTime, f.u, f.v);
            }
            e.x = (double[])filter.x.Clone();
            e.P = (double[,])filter.P.Clone();
            (e.hasPx, e.pxTime, e.pxU, e.pxV) = (hasPx, pxTime, pxU, pxV);
        }
    }

    /// <summary>Phone samples → filter inputs, as tools/cv/fuse_session.py's load() prepares them.</summary>
    public static class PhoneInputs
    {
        public const double G = 9.80665;

        /// <summary>
        /// Rotation matrix of a CoreMotion attitude quaternion (x, y, z, w), device → CoreMotion world (z up). Pass
        /// <paramref name="inverse"/> if the attitude maps the other way (see <see cref="GravityError"/>).
        /// </summary>
        public static double[,] Rotation(double qx, double qy, double qz, double qw, bool inverse = false)
        {
            if (inverse) { qx = -qx; qy = -qy; qz = -qz; }
            double x = qx, y = qy, z = qz, w = qw;
            return new[,]
            {
                { 1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w) },
                { 2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w) },
                { 2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y) },
            };
        }

        /// <summary>How far (in g) the attitude puts measured gravity from straight down; 0 = consistent.</summary>
        public static double GravityError(double[,] R, double gx, double gy, double gz)
        {
            double wx = R[0, 0] * gx + R[0, 1] * gy + R[0, 2] * gz;
            double wy = R[1, 0] * gx + R[1, 1] * gy + R[1, 2] * gz;
            double wz = R[2, 0] * gx + R[2, 1] * gy + R[2, 2] * gz;
            return Math.Sqrt(wx * wx + wy * wy + (wz + 1) * (wz + 1));
        }

        /// <summary>
        /// Device → camera-frame rotation: CoreMotion world rotation R, then the heading calibration (the camera's
        /// sideways axis, + = your right, as a unit vector in CoreMotion's horizontal plane).
        /// </summary>
        public static double[,] ToCamera(double[,] R, double sideX, double sideY)
        {
            double fwdX = -sideY, fwdY = sideX; // forward = up × side (toward the camera)
            var C = new[,] { { sideX, sideY, 0 }, { 0, 0, 1 }, { fwdX, fwdY, 0 } };
            return Mat.Mul(C, R);
        }

        /// <summary>CoreMotion userAcceleration (g) → true device acceleration (m/s²): it points opposite to motion.</summary>
        public static double[] DeviceAcceleration(double ax, double ay, double az) => new[] { -ax * G, -ay * G, -az * G };
    }

    /// <summary>The phone is "still" once acceleration and rotation have stayed small for a few samples in a row.</summary>
    public sealed class StillDetector
    {
        private int run;
        public bool Add(FistFusionParams prm, double ax, double ay, double az, double gx, double gy, double gz)
        {
            bool calm = Math.Sqrt(ax * ax + ay * ay + az * az) < prm.stillAccel && Math.Sqrt(gx * gx + gy * gy + gz * gz) < prm.stillGyro;
            run = calm ? run + 1 : 0;
            return run >= prm.stillSamples;
        }
        public void Reset() => run = 0;
    }

    /// <summary>Small dense matrix helpers (row-major double[,]).</summary>
    internal static class Mat
    {
        public static double[,] Identity(int n) { var m = new double[n, n]; for (int i = 0; i < n; i++) m[i, i] = 1; return m; }

        public static double[,] T(double[,] a)
        {
            int r = a.GetLength(0), c = a.GetLength(1);
            var m = new double[c, r];
            for (int i = 0; i < r; i++) for (int j = 0; j < c; j++) m[j, i] = a[i, j];
            return m;
        }

        public static double[,] Mul(double[,] a, double[,] b)
        {
            int r = a.GetLength(0), n = a.GetLength(1), c = b.GetLength(1);
            var m = new double[r, c];
            for (int i = 0; i < r; i++)
                for (int j = 0; j < c; j++)
                {
                    double s = 0;
                    for (int k = 0; k < n; k++) s += a[i, k] * b[k, j];
                    m[i, j] = s;
                }
            return m;
        }

        public static double[] Mul(double[,] a, double[] v)
        {
            int r = a.GetLength(0), n = a.GetLength(1);
            var m = new double[r];
            for (int i = 0; i < r; i++) { double s = 0; for (int k = 0; k < n; k++) s += a[i, k] * v[k]; m[i] = s; }
            return m;
        }

        public static double Dot(double[] a, double[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }

        public static double[,] Add(double[,] a, double[,] b)
        {
            var m = (double[,])a.Clone();
            for (int i = 0; i < a.GetLength(0); i++) for (int j = 0; j < a.GetLength(1); j++) m[i, j] += b[i, j];
            return m;
        }

        public static double[,] Sub(double[,] a, double[,] b)
        {
            var m = (double[,])a.Clone();
            for (int i = 0; i < a.GetLength(0); i++) for (int j = 0; j < a.GetLength(1); j++) m[i, j] -= b[i, j];
            return m;
        }

        public static double[,] Scale(double[,] a, double s)
        {
            var m = (double[,])a.Clone();
            for (int i = 0; i < a.GetLength(0); i++) for (int j = 0; j < a.GetLength(1); j++) m[i, j] *= s;
            return m;
        }

        /// <summary>Inverse of a small square matrix (Gauss-Jordan with partial pivoting).</summary>
        public static double[,] Inverse(double[,] a)
        {
            int n = a.GetLength(0);
            var m = (double[,])a.Clone();
            var inv = Identity(n);
            for (int c = 0; c < n; c++)
            {
                int p = c;
                for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
                if (p != c)
                    for (int j = 0; j < n; j++)
                    {
                        (m[c, j], m[p, j]) = (m[p, j], m[c, j]);
                        (inv[c, j], inv[p, j]) = (inv[p, j], inv[c, j]);
                    }
                double d = m[c, c];
                for (int j = 0; j < n; j++) { m[c, j] /= d; inv[c, j] /= d; }
                for (int r = 0; r < n; r++)
                {
                    if (r == c) continue;
                    double f = m[r, c];
                    if (f == 0) continue;
                    for (int j = 0; j < n; j++) { m[r, j] -= f * m[c, j]; inv[r, j] -= f * inv[c, j]; }
                }
            }
            return inv;
        }
    }
}
