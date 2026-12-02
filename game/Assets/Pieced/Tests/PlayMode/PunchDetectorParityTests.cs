using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using NUnit.Framework;
using Pieced.Input;
using Pieced.Tracking;
using UnityEngine;

namespace Pieced.Tests
{
    /// <summary>
    /// The C# punch detector (Tracking/PunchDetector.cs) must fire the same punches as the Python rules it mirrors
    /// (tools/cv/punch_detect.py), which benchmark_punches.py scores on recordings. Replays the fusion parity
    /// fixture through the C# filter and detector; expected events come from tools/cv/export_punch_fixture.py.
    /// </summary>
    public class PunchDetectorParityTests
    {
        private static string Fixture(string name) => Path.Combine(Application.dataPath, "Pieced/Tests/PlayMode/Fixtures", name);

        [Test]
        public void CSharpDetector_MatchesPythonRules_OnRecordedSession()
        {
            var r = Run(Fixture("fusion_parity.txt"), Fixture("punch_parity.txt"));
            Assert.That(r.expected.Count, Is.GreaterThan(3), "the slice should contain punches");
            Assert.That(r.actual.Count, Is.EqualTo(r.expected.Count), $"fired {Describe(r.actual)}, Python fired {Describe(r.expected)}");
            for (int i = 0; i < r.expected.Count; i++)
            {
                Assert.That(r.actual[i].time, Is.EqualTo(r.expected[i].time).Within(1e-4), $"punch {i} time");
                Assert.That(r.actual[i].type, Is.EqualTo(r.expected[i].type), $"punch {i} type");
                Assert.That(r.actual[i].intensity, Is.EqualTo(r.expected[i].intensity).Within(1e-3), $"punch {i} intensity");
            }
        }

        /// <summary>The labelled recording (straights, hooks and uppercuts on cue), peak rule: same punches, same types.</summary>
        [Test]
        public void PeakRule_MatchesPython_OnLabelledPunches()
        {
            var r = Run(Fixture("fusion_labelled.txt"), Fixture("punch_labelled_peak.txt"));
            Assert.That(r.expected.Count, Is.GreaterThan(5), "the slice should contain punches");
            Assert.That(r.expected.Exists(e => e.type == PunchType.Hook) && r.expected.Exists(e => e.type == PunchType.Uppercut),
                "the slice should contain hooks and uppercuts");
            Assert.That(r.actual.Count, Is.EqualTo(r.expected.Count), $"fired {Describe(r.actual)}, Python fired {Describe(r.expected)}");
            for (int i = 0; i < r.expected.Count; i++)
            {
                Assert.That(r.actual[i].time, Is.EqualTo(r.expected[i].time).Within(1e-4), $"punch {i} time");
                Assert.That(r.actual[i].type, Is.EqualTo(r.expected[i].type), $"punch {i} type");
                Assert.That(r.actual[i].intensity, Is.EqualTo(r.expected[i].intensity).Within(1e-3), $"punch {i} intensity");
            }
        }

        [Test]
        public void RetractionAfterAStraight_DoesNotFire()
        {
            var detector = new PunchDetector(new PunchDetectorParams { decide = PunchDecision.Onset }, PunchHand.Right);
            int fired = 0;
            var w = new double[3];
            // 0.1 s pushing toward the camera at 30 m/s², then 0.2 s pulling back at the same rate
            double vz = 0;
            for (int k = 0; k < 60; k++)
            {
                double t = k * 0.01, az = k < 10 ? 30 : k < 30 ? -30 : 0;
                vz += az * 0.01;
                if (detector.Step(t, new[] { 0, 0, vz }, new[] { 0, 0, az }, w, out var punch))
                {
                    fired++;
                    Assert.That(punch.type, Is.EqualTo(PunchType.Straight));
                    Assert.That(t, Is.LessThan(0.05), "should fire within ~50 ms of the push starting");
                }
            }
            Assert.That(fired, Is.EqualTo(1));
        }

        private static string Describe(List<(double time, PunchType type, float intensity)> events) =>
            string.Join(", ", events.ConvertAll(e => $"{e.type}@{e.time:0.00}"));

        private sealed class Outcome
        {
            public readonly List<(double time, PunchType type, float intensity)> expected = new List<(double, PunchType, float)>();
            public readonly List<(double time, PunchType type, float intensity)> actual = new List<(double, PunchType, float)>();
        }

        private static Outcome Run(string fusionPath, string punchPath)
        {
            var outcome = new Outcome();
            var prm = new PunchDetectorParams { decide = PunchDecision.Onset }; // older fixtures have no decide line: onset
            var hand = PunchHand.Right;
            foreach (var line in File.ReadLines(punchPath))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                var f = line.Split('\t');
                switch (f[0])
                {
                    case "hand": hand = f[1] == "left" ? PunchHand.Left : PunchHand.Right; break;
                    case "param":
                        var field = typeof(PunchDetectorParams).GetField(f[1]) ?? throw new InvalidDataException($"unknown param {f[1]}");
                        if (field.FieldType.IsEnum) field.SetValue(prm, Enum.Parse(field.FieldType, f[2], ignoreCase: true));
                        else field.SetValue(prm, D(f[2]));
                        break;
                    case "E": outcome.expected.Add((D(f[1]), Parse(f[2]), (float)D(f[3]))); break;
                }
            }

            var detector = new PunchDetector(prm, hand);
            FusionParityFixture.Run(fusionPath, (p, M, runner) =>
            {
                var a = Mul(M, PhoneInputs.DeviceAcceleration(p[1], p[2], p[3]));
                var w = Mul(M, new[] { p[4], p[5], p[6] });
                var x = runner.State;
                if (detector.Step(p[0], new[] { x[3], x[4], x[5] }, a, w, out var punch))
                    outcome.actual.Add((punch.time, punch.type, punch.intensity));
            });
            return outcome;
        }

        private static PunchType Parse(string s) => s switch
        {
            "hook" => PunchType.Hook,
            "uppercut" => PunchType.Uppercut,
            _ => PunchType.Straight,
        };

        private static double[] Mul(double[,] m, double[] v)
        {
            var r = new double[3];
            for (int i = 0; i < 3; i++) r[i] = m[i, 0] * v[0] + m[i, 1] * v[1] + m[i, 2] * v[2];
            return r;
        }

        private static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
