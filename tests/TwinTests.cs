using System;
using System.IO;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// Keeps the simulator honest: it gets the same commands as a real laptop did, and has to move its fan the same way.
    /// Anything that depends on how fans move is only as good as this.
    /// </summary>
    public class TwinTests
    {
        [Theory]
        [InlineData("Stage 2", 2, 27)]
        [InlineData("Back to stage 1", 1, 40)]
        public void Simulated_fan_moves_like_the_recorded_one(string step, int stage, int seconds)
        {
            var real = ScanText.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "reports", "latitude-5540-1.33.0.txt")));
            int first = real.Trace.FindIndex(p => p.Step == step);
            var recorded = real.Trace.Skip(first).Take(seconds).Select(p => (double)p.Rpm[0].Value).ToList();

            var sim = new SimLaptop(1) { Listed = new[] { 0, (int)real.Fans[0].Stage(1).Measured, (int)real.Fans[0].Stage(2).Measured } }.Sluggish();
            uint unused;
            sim.TryCall(sim.Switch.Off, 0, out unused, out unused);
            sim.TryCall(DellSmm.SetFanState, (uint)(3 - stage) << 8, out unused, out unused);
            sim.Step(120);
            sim.StartAt(0, recorded[0]);
            sim.TryCall(DellSmm.SetFanState, (uint)stage << 8, out unused, out unused);

            var simulated = recorded.Select((r, i) => { if (i > 0) sim.Step(1); return sim.Rpm(0); }).ToList();
            var off = recorded.Zip(simulated, (r, s) => Math.Abs(r - s)).ToList();
            string side = string.Join(" ", recorded.Zip(simulated, (r, s) => r.ToString("0") + "/" + s.ToString("0")));
            Assert.True(off.Max() <= 110 && off.Average() <= 45, "worst " + off.Max().ToString("0") + ", average " + off.Average().ToString("0") + " RPM off. recorded/simulated: " + side);
        }
    }
}
