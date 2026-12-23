using System;
using System.IO;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// While a laptop sleeps, nothing looks after its fans. Newer ones never really switch off: Windows only stops the
    /// programs, in the middle of whatever they were doing.
    /// </summary>
    public class SleepTests
    {
        private static double Idle(int second) => 8;

        private static Desk Driving(float percent)
        {
            var d = new Desk(new SimLaptop(2)).NoScan();
            d.Start();
            d.Run(30, Idle, () => percent);
            Assert.False(d.Sim.BiosInControl);
            return d;
        }

        [Fact]
        public void Bios_gets_its_fans_before_the_laptop_sleeps_and_keeps_them()
        {
            using (var d = Driving(0))
            {
                d.Sleep(true);
                Assert.True(d.Sim.BiosInControl);
                d.Run(5, Idle, () => 0); // Windows takes a few seconds to stop everything
                Assert.True(d.Sim.BiosInControl);
                Assert.Empty(Directory.GetFiles(d.Folder, "*.taken"));
            }
        }

        [Fact]
        public void Curve_goes_on_a_few_seconds_after_waking_up()
        {
            using (var d = Driving(100))
            {
                d.Sleep(true);
                d.Sim.Step(3600);
                d.Sleep(false);
                d.Run(3, Idle, () => 100);
                Assert.True(d.Sim.BiosInControl);
                d.Run(20, Idle, () => 100);
                Assert.False(d.Sim.BiosInControl);
                Assert.Equal(4900, d.Sim.Rpm(0), 1.0);
            }
        }

        [Fact]
        public void Fans_that_wake_up_in_any_state_are_set_afresh_even_without_word_from_windows()
        {
            using (var d = Driving(100))
            {
                d.Sim.Step(3600);
                d.Sim.Knock(0, 0); // the BIOS still reports stage 2, but nothing turns
                d.Sim.Knock(1, 0);
                d.Sim.Step(20);
                d.Sim.Writes.Clear();
                d.Run(1, Idle, () => 100);
                Assert.Equal(new[] { "give" }, d.Sim.Writes);
                d.Run(30, Idle, () => 100);
                Assert.Equal(4900, d.Sim.Rpm(0), 1.0);
                Assert.Equal(4900, d.Sim.Rpm(1), 1.0);
            }
        }

        [Fact]
        public void Bios_keeps_its_fans_while_windows_only_runs_the_plugin_now_and_then()
        {
            using (var d = Driving(0))
            {
                for (int i = 0; i < 100; i++)
                {
                    d.Sim.Step(20);
                    d.Run(1, Idle, () => 0);
                    Assert.True(d.Sim.BiosInControl, "after " + i);
                }
                Assert.InRange(d.Sim.Writes.Count(w => w == "take"), 1, 1);
                d.Run(20, Idle, () => 100);
                Assert.False(d.Sim.BiosInControl);
            }
        }

        [Fact]
        public void Sleep_that_was_called_off_does_not_end_fan_control()
        {
            using (var d = Driving(100))
            {
                d.Sleep(true); // and then nothing
                d.Run(100, Idle, () => 100);
                Assert.False(d.Sim.BiosInControl);
                Assert.Equal(4900, d.Sim.Rpm(0), 1.0);
            }
        }

        [Fact]
        public void Curve_changed_while_asleep_does_not_wake_the_plugin()
        {
            using (var d = Driving(100))
            {
                d.Sleep(true);
                d.ControlSensors[0].Set(100);
                Assert.True(d.Sim.BiosInControl);
            }
        }

        [Fact]
        public void Scan_is_put_off_when_the_laptop_goes_to_sleep()
        {
            using (var d = new Desk(new SimLaptop(1)))
            {
                d.Start();
                while (!d.Sim.Writes.Contains("fan0=2"))
                    d.Run(1, Idle);
                d.Sleep(true);
                Assert.True(d.Sim.BiosInControl);
                d.Run(3, Idle);
                Assert.True(d.Sim.BiosInControl);
                Assert.Empty(Directory.GetFiles(d.Folder, "*.running"));
                d.Sim.Step(3600);
                d.Run(900, Idle);
                Assert.True(File.Exists(Path.Combine(d.Folder, "DellWmi.scan.txt")));
            }
        }

        [Fact]
        public void Closing_ends_the_agreement_with_windows()
        {
            using (var d = Driving(100))
            {
                Assert.NotNull(d.Sleep);
                d.Close();
                Assert.Null(d.Sleep);
            }
        }

        [Fact]
        public void Windows_accepts_the_request_to_be_told()
        {
            using (var notice = SleepNotice.Open(asleep => { }))
                Assert.NotNull(notice);
        }
    }
}
