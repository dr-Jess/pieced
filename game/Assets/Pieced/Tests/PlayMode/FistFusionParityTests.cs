using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace Pieced.Tests
{
    /// <summary>
    /// The C# fusion filter (Tracking/FistFusion.cs) must match the Python prototype it was ported from
    /// (tools/cv/fusion.py), which is the one the side-camera benchmark measures. The fixture is a slice of a real
    /// recording with Python's live output; regenerate it with tools/cv/export_fusion_fixture.py after changing the filter.
    /// </summary>
    public class FistFusionParityTests
    {
        [Test]
        public void CSharpFilter_MatchesPythonPrototype_OnRecordedSession()
        {
            var path = Path.Combine(Application.dataPath, "Pieced/Tests/PlayMode/Fixtures/fusion_parity.txt");
            var r = FusionParityFixture.Run(path);
            Assert.That(r.PhoneSamples, Is.GreaterThan(1000));
            Assert.That(r.CamerasApplied, Is.EqualTo(r.CameraFrames), "every camera frame should be applied");
            Assert.That(r.StillMismatches, Is.Zero, "still detection differs from Python");
            Assert.That(r.MaxPositionError, Is.LessThan(1e-6), $"position differs from Python (worst at sample {r.WorstSample})");
            Assert.That(r.MaxVelocityError, Is.LessThan(1e-5));
            Assert.That(r.DepthMax, Is.GreaterThan(0.3), "the slice should contain real punches");
        }
    }
}
