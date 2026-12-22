using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    public class ControllerTests
    {
        private sealed class Rig
        {
            public readonly SimLaptop Sim;
            public readonly FanHardware Hw;
            public readonly FanController Control;
            public readonly List<string> Log = new List<string>();

            public Rig(SimLaptop sim, bool scan = true)
            {
                Sim = sim;
                ScanResult result = null;
                if (scan)
                {
                    result = new ScanRig(sim).Finish();
                    sim.Writes.Clear();
                }
                Hw = new FanHardware(sim, sim.Switch);
                Control = new FanController(Hw, result, Log.Add);
            }

            public Rig Ask(float? percent, params int[] fans)
            {
                foreach (int f in fans.Length > 0 ? fans : Enumerable.Range(0, Hw.Fans.Count).ToArray())
                    Control.Request(Hw.Fans[f], percent);
                return this;
            }

            public Rig Run(int seconds, Action each = null)
            {
                for (int i = 0; i < seconds; i++)
                {
                    Sim.Step(1);
                    Hw.Poll();
                    Control.Tick(Sim.Time);
                    each?.Invoke();
                }
                return this;
            }
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(38, 2500)]
        [InlineData(74, 4900)]
        [InlineData(100, 6600)]
        public void Curve_percentages_reach_the_measured_speeds(float percent, double rpm)
        {
            var rig = new Rig(new SimLaptop()).Ask(percent).Run(30);
            Assert.Equal(rpm, rig.Sim.Rpm(0), 1.0);
            Assert.Equal(rpm, rig.Sim.Rpm(1), 1.0);
        }

        [Fact]
        public void Without_a_scan_it_sends_what_v1_sent()
        {
            var rig = new Rig(new SimLaptop(), scan: false).Ask(100).Run(30);
            Assert.Equal(new[] { "take", "fan0=2", "fan1=2" }, rig.Sim.Writes);
        }

        [Fact]
        public void Steady_request_is_sent_once()
        {
            var rig = new Rig(new SimLaptop()).Ask(74).Run(300, null);
            Assert.Equal(new[] { "take", "fan0=2", "fan1=2" }, rig.Sim.Writes);
            Assert.Empty(rig.Log);
        }

        [Fact]
        public void In_between_speed_is_held_where_the_scan_saw_it_work()
        {
            var rig = new Rig(new SimLaptop { OnTake = OnTake.KeepSpeed }).Ask(56).Run(30);
            Assert.InRange(rig.Sim.Rpm(0), 3000, 4300);
            Assert.InRange(rig.Sim.Rpm(1), 3000, 4300);
            int writes = rig.Sim.Writes.Count;
            rig.Run(600);
            Assert.Equal(writes, rig.Sim.Writes.Count);
            Assert.Empty(rig.Log);
        }

        [Theory]
        [InlineData(38, 2500)]
        [InlineData(74, 4900)]
        public void In_between_speed_can_be_left_again(float percent, double rpm)
        {
            var rig = new Rig(new SimLaptop { OnTake = OnTake.KeepSpeed }).Ask(56).Run(30).Ask(percent).Run(30);
            Assert.Equal(rpm, rig.Sim.Rpm(0), 1.0);
        }

        [Fact]
        public void One_fan_can_be_in_between_while_the_other_runs_a_stage()
        {
            var rig = new Rig(new SimLaptop { OnTake = OnTake.KeepSpeed }).Ask(56, 0).Ask(100, 1).Run(40);
            Assert.InRange(rig.Sim.Rpm(0), 3000, 4300);
            Assert.Equal(6600, rig.Sim.Rpm(1), 1.0);
        }

        [Fact]
        public void Changing_your_mind_halfway_through_a_hold_is_fine()
        {
            for (int moment = 1; moment < 20; moment++)
            {
                var rig = new Rig(new SimLaptop { OnTake = OnTake.KeepSpeed }).Ask(56).Run(moment).Ask(100).Run(30);
                Assert.Equal(6600, rig.Sim.Rpm(0), 1.0);
                Assert.Equal(6600, rig.Sim.Rpm(1), 1.0);
            }
        }

        [Fact]
        public void Held_speed_that_drifts_is_caught_again()
        {
            var rig = new Rig(new SimLaptop { OnTake = OnTake.KeepSpeed }).Ask(56).Run(30);
            rig.Sim.Knock(0, 1500);
            rig.Run(60);
            Assert.InRange(rig.Sim.Rpm(0), 3000, 4300);
            Assert.InRange(rig.Sim.Rpm(1), 3000, 4300);
            Assert.Single(rig.Log);
        }

        [Fact]
        public void Hold_that_stops_working_falls_back_to_the_faster_stage()
        {
            var rig = new Rig(new SimLaptop { OnTake = OnTake.KeepSpeed });
            rig.Sim.OnTake = OnTake.LastStage;
            rig.Ask(56).Run(200);
            Assert.Equal(4900, rig.Sim.Rpm(0), 1.0);
            int writes = rig.Sim.Writes.Count;
            rig.Run(300);
            Assert.Equal(writes, rig.Sim.Writes.Count);
        }

        [Fact]
        public void Emergency_uses_the_real_top_stage_and_does_not_flap()
        {
            double cpu = 60;
            var sim = new SimLaptop { Cpu = t => cpu };
            var rig = new Rig(sim).Ask(20).Run(10);
            cpu = 95;
            rig.Run(1);
            Assert.Equal("fan1=3", sim.Writes.Last());
            int writes = sim.Writes.Count;
            for (int i = 0; i < 20; i++)
            {
                cpu = 93 + i % 3;
                rig.Run(1);
            }
            Assert.Equal(writes, sim.Writes.Count);
            cpu = 90;
            rig.Run(30);
            Assert.Equal(2500, sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Emergency_interrupts_a_hold_at_any_moment()
        {
            for (int moment = 0; moment < 20; moment++)
            {
                double cpu = 60;
                var rig = new Rig(new SimLaptop { OnTake = OnTake.KeepSpeed, Cpu = t => cpu }).Ask(56).Run(moment);
                cpu = 96;
                rig.Run(15);
                Assert.Equal(6600, rig.Sim.Rpm(0), 1.0);
            }
        }

        [Fact]
        public void Fan_without_a_control_follows_the_fastest_controlled_one()
        {
            var rig = new Rig(new SimLaptop()).Ask(100, 0).Run(30);
            Assert.Equal(6600, rig.Sim.Rpm(1), 1.0);
        }

        [Fact]
        public void Takes_control_again_after_sleep()
        {
            var rig = new Rig(new SimLaptop { BiosTarget = t => 0 }).Ask(74).Run(30);
            rig.Sim.BiosInControl = true; // the BIOS forgot about us
            rig.Run(60);
            Assert.False(rig.Sim.BiosInControl);
            Assert.Equal(4900, rig.Sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Releasing_every_control_gives_the_fans_back()
        {
            var rig = new Rig(new SimLaptop()).Ask(74).Run(10).Ask(null, 0).Run(3);
            Assert.False(rig.Sim.BiosInControl);
            rig.Ask(null).Run(1);
            Assert.True(rig.Sim.BiosInControl);
            int writes = rig.Sim.Writes.Count;
            rig.Run(30);
            Assert.Equal(writes, rig.Sim.Writes.Count);
        }
    }
}
