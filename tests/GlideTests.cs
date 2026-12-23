using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>One fan kept between two stages by switching gently between them.</summary>
    public class GlideTests
    {
        private const float Low = 2400, High = 4000;

        /// <summary>What a scan of the simulated Latitude finds.</summary>
        private static FanMotion Latitude() => new FanMotion { Lag = 2, Up = 130, Down = 72 };

        private sealed class Rig
        {
            public readonly SimLaptop Sim;
            public readonly FanHardware Hw;
            public readonly SpeedGlide Glide;
            public readonly List<double> Speeds = new List<double>();

            public Rig(float aim, FanMotion motion = null, double from = Low, SimLaptop sim = null)
            {
                Sim = sim ?? new SimLaptop(1) { Listed = new[] { 0, (int)Low, (int)High, (int)High } }.Sluggish();
                Hw = new FanHardware(Sim, Sim.Switch);
                Hw.TakeFromBios();
                Hw.SetStage(Hw.Fans[0], 1);
                Sim.StartAt(0, from);
                Hw.Poll();
                Glide = new SpeedGlide(Hw, Hw.Fans[0], 1, 2, Low, High, motion ?? Latitude()) { Aim = aim };
            }

            public Rig Run(int seconds, Action each = null)
            {
                Speeds.Clear();
                for (int i = 0; i < seconds; i++)
                {
                    Sim.Step(1);
                    Hw.Poll();
                    Glide.Tick(Sim.Time);
                    Speeds.Add(Sim.Rpm(0));
                    each?.Invoke();
                }
                return this;
            }

            public string Report => "average " + Speeds.Average().ToString("0") + ", from " + Speeds.Min().ToString("0") + " to " + Speeds.Max().ToString("0") + ", " + Glide.Switches + " switches";
        }

        [Theory]
        [InlineData(2640)]
        [InlineData(2800)]
        [InlineData(3000)]
        [InlineData(3200)]
        [InlineData(3400)]
        [InlineData(3600)]
        [InlineData(3760)]
        public void Real_fan_can_be_kept_at_any_speed_between_its_stages(float aim)
        {
            var rig = new Rig(aim).Run(40);
            int before = rig.Glide.Switches;
            rig.Run(300);
            Assert.True(Math.Abs(rig.Speeds.Average() - aim) <= 0.02 * aim, rig.Report);
            Assert.True(rig.Speeds.Max() - rig.Speeds.Min() <= 0.08 * aim, rig.Report);
            Assert.True(rig.Glide.Switches - before <= 200, rig.Report); // 40 a minute
            Assert.False(rig.Glide.Lost);
        }

        [Theory]
        [InlineData(0, 0.6f)]
        [InlineData(0, 1.6f)]
        [InlineData(1, 1)]
        [InlineData(3, 1)]
        [InlineData(3, 1.6f)]
        public void Motion_need_not_be_measured_exactly(float lag, float factor)
        {
            var rough = new FanMotion { Lag = lag, Up = 130 * factor, Down = 72 * factor };
            var rig = new Rig(3200, rough).Run(60).Run(300);
            Assert.True(Math.Abs(rig.Speeds.Average() - 3200) <= 0.03 * 3200, rig.Report);
            Assert.True(rig.Speeds.Max() - rig.Speeds.Min() <= 0.18 * 3200, rig.Report);
        }

        [Theory]
        [InlineData(2, 2700)]
        [InlineData(2, 3500)]
        [InlineData(3, 2700)]
        [InlineData(3, 3000)]
        [InlineData(3, 3500)]
        public void Readings_that_are_seconds_old_are_seen_through(double refresh, float aim)
        {
            var sim = new SimLaptop(1) { Listed = new[] { 0, (int)Low, (int)High, (int)High }, RefreshSeconds = refresh }.Sluggish();
            var rig = new Rig(aim, sim: sim).Run(60).Run(600);
            Assert.True(Math.Abs(rig.Speeds.Average() - aim) <= 0.03 * aim, rig.Report);
            Assert.True(rig.Speeds.Max() - rig.Speeds.Min() <= 0.09 * aim, rig.Report);
        }

        [Fact]
        public void Follows_a_curve_that_keeps_moving()
        {
            var rig = new Rig(2700).Run(30);
            for (int i = 0; i < 100; i++)
            {
                rig.Glide.Aim = 2700 + 10 * i;
                rig.Run(1);
                Assert.InRange(rig.Sim.Rpm(0), rig.Glide.Aim - 250, rig.Glide.Aim + 250);
                Assert.False(rig.Glide.Lost);
            }
        }

        [Fact]
        public void Arrives_without_shooting_far_past()
        {
            foreach (double from in new[] { 0, 1200, 2400, 4000, 6000 })
            {
                var rig = new Rig(3200, from: from);
                rig.Run(60);
                var after = rig.Speeds.SkipWhile(s => Math.Abs(s - 3200) > 100).ToList();
                Assert.NotEmpty(after);
                Assert.True(after.All(s => Math.Abs(s - 3200) <= 250), "from " + from + ": " + rig.Report);
                Assert.False(rig.Glide.Lost);
            }
        }

        [Fact]
        public void Notices_within_seconds_that_the_bios_took_the_fan_back()
        {
            var rig = new Rig(3200).Run(60);
            Assert.False(rig.Glide.Lost);
            rig.Sim.BiosTarget = t => 1985;
            rig.Sim.BiosInControl = true;
            int after = 0;
            rig.Run(40, () => after += rig.Glide.Lost ? 0 : 1);
            Assert.True(rig.Glide.Lost);
            Assert.InRange(after, 5, 25);
        }

        [Fact]
        public void Refused_stage_is_reported_and_tried_again()
        {
            var rig = new Rig(3200);
            bool refuse = true, said = false;
            rig.Sim.Refuse = (eax, ebx) => refuse && eax == DellSmm.SetFanState;
            for (int i = 0; i < 5; i++)
            {
                rig.Sim.Step(1);
                rig.Hw.Poll();
                said |= !rig.Glide.Tick(rig.Sim.Time);
            }
            Assert.True(said);
            refuse = false;
            rig.Run(60).Run(60);
            Assert.True(Math.Abs(rig.Speeds.Average() - 3200) <= 100, rig.Report);
        }

        [Fact]
        public void Fan_whose_speed_cannot_be_read_is_not_left_slow()
        {
            var rig = new Rig(2700).Run(40);
            rig.Sim.Refuse = (eax, ebx) => eax == DellSmm.GetFanSpeed;
            rig.Run(60);
            Assert.Equal("fan0=2", rig.Sim.Writes.Last());
            Assert.Equal(High, rig.Sim.Rpm(0), 60.0);
            int writes = rig.Sim.Writes.Count;
            rig.Run(60);
            Assert.Equal(writes, rig.Sim.Writes.Count);
            rig.Sim.Refuse = (eax, ebx) => false;
            rig.Run(60).Run(120);
            Assert.InRange(rig.Speeds.Average(), 2600, 2800);
        }

        [Fact]
        public void Fan_that_never_gave_a_reading_gets_the_faster_stage()
        {
            var sim = new SimLaptop(1) { Listed = new[] { 0, (int)Low, (int)High } }.Sluggish();
            sim.Refuse = (eax, ebx) => eax == DellSmm.GetFanSpeed;
            var rig = new Rig(2700, sim: sim).Run(20);
            Assert.Equal("fan0=2", sim.Writes.Last());
        }

        [Fact]
        public void Missing_reading_changes_nothing()
        {
            var rig = new Rig(3200).Run(40);
            int writes = rig.Sim.Writes.Count;
            rig.Sim.Refuse = (eax, ebx) => eax == DellSmm.GetFanSpeed;
            rig.Run(3);
            Assert.Equal(writes, rig.Sim.Writes.Count);
        }
    }
}
