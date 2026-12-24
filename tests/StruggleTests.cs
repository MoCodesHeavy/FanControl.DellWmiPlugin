using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>BIOSes that hand over their fans and take them right back, and fans that do not do what they are told.</summary>
    public class StruggleTests
    {
        private static ControllerTests.Rig Scanned(SimLaptop sim) => new ControllerTests.Rig(sim) { Light = true };

        private static List<double> Speeds(ControllerTests.Rig rig, int seconds, int fan = 0)
        {
            var speeds = new List<double>();
            rig.Run(seconds, () => speeds.Add(rig.Sim.Rpm(fan)));
            return speeds;
        }

        // As found on an Inspiron 7559, and with the stage lying about it on an Inspiron 13 5320.
        [Theory]
        [InlineData(4, false)]
        [InlineData(6, false)]
        [InlineData(11, false)]
        [InlineData(60, false)]
        [InlineData(4, true)]
        [InlineData(11, true)]
        [InlineData(60, true)]
        public void Bios_that_keeps_taking_its_fans_back_is_answered_in_time(double seconds, bool hidden)
        {
            var rig = Scanned(new SimLaptop());
            rig.Sim.StealAfter = seconds;
            rig.Sim.HidesTheft = hidden;
            rig.Ask(100).Run(900);
            Assert.True(Speeds(rig, 1200).Average() > 0.95 * 6600);
            Assert.InRange(rig.Log.Count, 1, 3);
        }

        [Fact]
        public void Theft_the_bios_does_not_admit_is_noticed_by_the_speed()
        {
            var rig = Scanned(new SimLaptop()).Ask(38).Run(60);
            rig.Sim.BiosInControl = true; // 3200 RPM, and it reports stage 1 just like before
            rig.Run(100);
            Assert.False(rig.Sim.BiosInControl);
            Assert.Equal(2500, rig.Sim.Rpm(0), 1.0);
            Assert.Single(rig.Log);
        }

        [Fact]
        public void Bios_that_never_lets_go_is_left_alone_and_the_log_stays_short()
        {
            var rig = Scanned(new SimLaptop());
            rig.Sim.StealAfter = 0.1;
            rig.Ask(100).Run(1200);
            Assert.True(rig.Control.LeftAlone);
            Assert.True(rig.Sim.BiosInControl);
            int writes = rig.Sim.Writes.Count;
            rig.Run(300);
            Assert.Equal(writes, rig.Sim.Writes.Count);
            rig.Run(8 * 3600);
            Assert.InRange(rig.Log.Count, 1, 24);

            rig.Sim.StealAfter = null; // for example after a BIOS setting was changed
            rig.Run(5 * 3600);
            Assert.False(rig.Control.LeftAlone);
            Assert.Equal(6600, rig.Sim.Rpm(0), 1.0);
        }

        [Theory]
        [InlineData(3400, 6600)]  // the BIOS does not let it get that slow any more
        [InlineData(1700, 4600)]  // the fan is worn
        public void Fan_that_changed_since_the_scan_is_taken_as_it_is(int low, int high)
        {
            var rig = Scanned(new SimLaptop(1)).Ask(38).Run(60);
            rig.Sim.Real = new[] { 0, low, (low + high) / 2, high };
            rig.Ask(100).Run(1800).Ask(38).Run(1800);
            int writes = rig.Sim.Writes.Count;
            rig.Run(3600);
            Assert.Equal(writes, rig.Sim.Writes.Count);
            Assert.False(rig.Sim.BiosInControl);
            Assert.Equal(low, rig.Sim.Rpm(0), 1.0);
            Assert.InRange(rig.Log.Count, 1, 6);
        }

        [Fact]
        public void Fan_that_does_not_start_by_itself_gets_a_push()
        {
            var rig = Scanned(new SimLaptop(1)).Ask(0).Run(60);
            Assert.Equal(0, rig.Sim.Rpm(0));
            rig.Sim.StartsFrom = 4000;
            rig.Ask(38).Run(45);
            Assert.InRange(rig.Sim.Rpm(0), 2400, 6600);
            rig.Run(60);
            Assert.Equal(2500, rig.Sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Refused_stage_is_replaced_by_the_next_faster_one()
        {
            var sim = new SimLaptop(1);
            var rig = Scanned(sim).Ask(100).Run(20);
            sim.Refuse = (eax, ebx) => eax == DellSmm.SetFanState && ebx >> 8 == 0; // this BIOS does not switch fans off
            rig.Ask(0).Run(30);
            Assert.Equal(2500, sim.Rpm(0), 1.0);
            int calls = sim.Calls;
            rig.Run(300);
            Assert.InRange(sim.Calls - calls, 300, 1000);
        }

        // A real Latitude 5540 did this about 25 times an hour. Repeating things need not keep a BIOS from it.
        [Theory]
        [InlineData(144, false)]
        [InlineData(144, true)]
        [InlineData(75, false)]
        public void Bios_that_grabs_the_fans_all_day_long_never_wins(int every, bool hidden)
        {
            var rig = Scanned(new SimLaptop());
            rig.Sim.HidesTheft = hidden;
            rig.Ask(100).Run(60);
            int seconds = 0, slow = 0;
            for (int t = 0; t < 4 * 3600; t += every)
            {
                rig.Sim.BiosInControl = true;
                rig.Run(every, () => { seconds++; slow += rig.Sim.Rpm(0) < 6000 ? 1 : 0; });
                Assert.False(rig.Control.LeftAlone);
            }
            Assert.InRange((double)slow / seconds, 0, hidden ? 0.6 : 0.4);
            Assert.InRange(rig.Log.Count, 1, 6);
        }

        [Fact]
        public void Fan_that_dies_is_reported_and_does_not_cost_the_other_one_its_control()
        {
            var rig = Scanned(new SimLaptop()).Ask(74).Run(60);
            Assert.Null(rig.Control.Broken);
            rig.Sim.DeadFans.Add(1);
            rig.Run(1200);
            Assert.False(rig.Control.LeftAlone);
            Assert.Equal(4900, rig.Sim.Rpm(0), 1.0);
            Assert.Same(rig.Hw.Fans[1], rig.Control.Broken);
            int writes = rig.Sim.Writes.Count;
            rig.Run(1200);
            Assert.Equal(writes, rig.Sim.Writes.Count);
            Assert.InRange(rig.Log.Count, 1, 4);

            rig.Sim.DeadFans.Clear(); // somebody took the cable out of its way
            rig.Run(60);
            Assert.Null(rig.Control.Broken);
            Assert.Equal(4900, rig.Sim.Rpm(1), 1.0);
        }

        // Without the switch, the BIOS follows a stage only until it thinks of something else. That is still a lot better than nothing.
        [Theory]
        [InlineData(3)]
        [InlineData(6)]
        public void Bios_that_keeps_the_switch_but_follows_the_stages_is_told_all_the_time(double seconds)
        {
            var rig = new ControllerTests.Rig(new SimLaptop { RejectsSwitch = true, ListensFor = seconds }, scan: false) { Light = true };
            rig.Ask(100).Run(600);
            Assert.All(Speeds(rig, 1200), rpm => Assert.True(rpm > 4700));
            Assert.InRange(rig.Log.Count, 0, 3);
        }

        [Fact]
        public void Repeating_ends_once_it_is_no_longer_needed()
        {
            var rig = Scanned(new SimLaptop());
            rig.Sim.StealAfter = 5;
            rig.Ask(100).Run(600);
            Assert.NotEqual(0, WritesIn(rig, 60));
            rig.Sim.StealAfter = null;
            rig.Run(2 * 3600);
            Assert.Equal(0, WritesIn(rig, 600));
        }

        [Fact]
        public void Bios_that_needs_it_all_day_hardly_ever_gets_its_fans_back()
        {
            var rig = Scanned(new SimLaptop());
            rig.Sim.StealAfter = 5;
            rig.Ask(100).Run(600);
            Assert.True(Speeds(rig, 8 * 3600).Count(rpm => rpm < 6000) < 0.01 * 8 * 3600);
            Assert.InRange(rig.Log.Count, 1, 20);
        }

        private static int WritesIn(ControllerTests.Rig rig, int seconds)
        {
            int before = rig.Sim.Writes.Count;
            rig.Run(seconds);
            return rig.Sim.Writes.Count - before;
        }

        [Fact]
        public void Fan_that_exists_only_on_paper_does_not_cost_the_others_their_control()
        {
            var sim = new SimLaptop { StageFromSpeed = true };
            sim.DeadFans.Add(1);
            sim.Step(60);
            var rig = Scanned(sim).Ask(100).Run(1200);
            int writes = sim.Writes.Count;
            rig.Run(3600);
            Assert.False(rig.Control.LeftAlone);
            Assert.Equal(6600, sim.Rpm(0), 1.0);
            Assert.Equal(writes, sim.Writes.Count);
            Assert.InRange(rig.Log.Count, 1, 4);
        }

        [Fact]
        public void Sleepy_night_with_one_theft_an_hour_is_nothing_special()
        {
            var rig = Scanned(new SimLaptop()).Ask(74).Run(60);
            for (int hour = 0; hour < 12; hour++)
            {
                rig.Sim.BiosInControl = true;
                rig.Run(3600);
                Assert.Equal(4900, rig.Sim.Rpm(0), 1.0);
            }
            Assert.InRange(rig.Log.Count, 1, 12);
            int writes = rig.Sim.Writes.Count;
            rig.Run(600);
            Assert.Equal(writes, rig.Sim.Writes.Count); // no need to repeat anything all the time
        }
    }
}
