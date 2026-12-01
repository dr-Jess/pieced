using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Pieced.Tracking;

namespace Pieced.Tests
{
    /// <summary>
    /// Replays a fixture written by tools/cv/export_fusion_fixture.py through the C# filter, exactly as fusion.py's
    /// run() did, and compares with Python's live output. No Unity dependencies, so it also runs outside the editor.
    /// </summary>
    public static class FusionParityFixture
    {
        public sealed class Result
        {
            public int PhoneSamples, CameraFrames, CamerasApplied, StillMismatches;
            public double MaxPositionError, MaxVelocityError; // m, m/s
            public int WorstSample;
            public double DepthMin = double.PositiveInfinity, DepthMax = double.NegativeInfinity;
        }

        /// <param name="onSample">Called after each phone sample with the raw row (t, ax, ay, az, gx, gy, gz, ...), the
        /// device → camera rotation and the runner (live state), e.g. to drive the punch detector.</param>
        public static Result Run(string path, Action<double[], double[,], FistFusionRunner> onSample = null)
        {
            var prm = new FistFusionParams();
            double sideX = 1, sideY = 0;
            bool inverse = false;
            var phone = new List<double[]>();   // t, ax, ay, az, gx, gy, gz, qx, qy, qz, qw, still, x0..x5
            var camera = new List<double[]>();  // capture, arrival, u, v
            foreach (var line in File.ReadLines(path))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                var f = line.Split('\t');
                switch (f[0])
                {
                    case "param":
                        var field = typeof(FistFusionParams).GetField(f[1]) ?? throw new InvalidDataException($"unknown param {f[1]}");
                        double value = D(f[2]);
                        if (field.FieldType == typeof(bool)) field.SetValue(prm, value != 0);
                        else if (field.FieldType == typeof(int)) field.SetValue(prm, (int)value);
                        else field.SetValue(prm, value);
                        break;
                    case "heading": sideX = D(f[1]); sideY = D(f[2]); break;
                    case "attitude_inverse": inverse = f[1] == "1"; break;
                    case "P": phone.Add(f.Skip(1).Where(s => s != "|").Select(D).ToArray()); break;
                    case "C": camera.Add(f.Skip(1).Select(D).ToArray()); break;
                }
            }

            var runner = new FistFusionRunner(prm, capacity: int.MaxValue);
            var still = new StillDetector();
            var order = Enumerable.Range(0, camera.Count).OrderBy(j => camera[j][1]).ToList();
            var r = new Result { PhoneSamples = phone.Count, CameraFrames = camera.Count };
            int ci = 0;
            for (int k = 0; k < phone.Count; k++)
            {
                var p = phone[k];
                bool isStill = still.Add(prm, p[1], p[2], p[3], p[4], p[5], p[6]);
                if (isStill != (p[11] != 0)) r.StillMismatches++;
                var M = PhoneInputs.ToCamera(PhoneInputs.Rotation(p[7], p[8], p[9], p[10], inverse), sideX, sideY);
                runner.AddPhone(p[0], PhoneInputs.DeviceAcceleration(p[1], p[2], p[3]), M, isStill);
                while (ci < order.Count && camera[order[ci]][1] <= p[0])
                {
                    var c = camera[order[ci++]];
                    runner.AddCamera(c[0], c[2], c[3]);
                }
                onSample?.Invoke(p, M, runner);
                var x = runner.State;
                double pos = 0, vel = 0;
                for (int i = 0; i < 3; i++)
                {
                    pos = Math.Max(pos, Math.Abs(x[i] - p[12 + i]));
                    vel = Math.Max(vel, Math.Abs(x[3 + i] - p[15 + i]));
                }
                if (pos > r.MaxPositionError) { r.MaxPositionError = pos; r.WorstSample = k; }
                r.MaxVelocityError = Math.Max(r.MaxVelocityError, vel);
                r.DepthMin = Math.Min(r.DepthMin, x[2]);
                r.DepthMax = Math.Max(r.DepthMax, x[2]);
            }
            r.CamerasApplied = (int)runner.CamerasApplied;
            return r;
        }

        private static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
