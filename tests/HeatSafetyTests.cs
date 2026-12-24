using System;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>Heat that a curve on the processor's temperature knows nothing about.</summary>
    public class HeatSafetyTests
    {
        private static double Idle(int second) => 8;

        private static ControllerTests.Rig Scanned(SimLaptop sim) => new ControllerTests.Rig(sim) { Light = true };

        // ---- whatever the curve says ---------------------------------------------

        [Fact]
        public void Any_part_that_gets_too_hot_brings_full_speed()
        {
            double gpu = 55;
            var sim = new SimLaptop { Others = { [0] = t => gpu } };
            var rig = Scanned(sim).Ask(38).Run(30);
            for (; gpu < 96; gpu++)
                rig.Run(1);
            rig.Run(12);
            Assert.Equal(6600, sim.Rpm(0), 1.0);
            gpu = 92;
            rig.Run(30);
            Assert.Equal(6600, sim.Rpm(0), 1.0);
            gpu = 88;
            rig.Run(30);
            Assert.Equal(2500, sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Sensor_that_has_always_been_at_120_is_broken_and_not_hot()
        {
            var sim = new SimLaptop { Others = { [0] = t => 120 } };
            var rig = Scanned(sim).Ask(38).Run(60);
            Assert.Equal(2500, sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Part_that_is_hot_from_the_start_is_believed_until_it_proves_to_be_stuck()
        {
            var sim = new SimLaptop(1) { Others = { [0] = t => 101 } };
            var rig = Scanned(sim).Ask(38).Run(12);
            Assert.Equal(6600, sim.Rpm(0), 1.0);
            rig.Run(60);
            Assert.Equal(2500, sim.Rpm(0), 1.0);
        }

        // Seen on an XPS 9500: the fastest stage gives 4800 RPM, but the BIOS itself goes up to 5390.
        [Fact]
        public void Bios_that_can_blow_harder_gets_the_fans_when_full_speed_is_not_enough()
        {
            double cpu = 60;
            var sim = new SimLaptop { Cpu = t => cpu };
            var rig = Scanned(sim).Ask(38).Run(30);
            sim.BiosTarget = t => cpu > 86 ? 7400 : 3200;
            cpu = 97;
            rig.Run(12);
            Assert.Equal(6600, sim.Rpm(0), 1.0);
            rig.Run(20);
            Assert.True(sim.BiosInControl);
            Assert.Equal(7400, sim.Rpm(0), 1.0);
            cpu = 91; // not cool enough yet
            rig.Run(60);
            Assert.True(sim.BiosInControl);
            cpu = 80;
            rig.Run(30);
            Assert.False(sim.BiosInControl);
            Assert.Equal(2500, sim.Rpm(0), 1.0);
        }

        [Fact]
        public void Bios_that_blows_less_gets_a_few_seconds_and_no_more()
        {
            double cpu = 60;
            var sim = new SimLaptop { Cpu = t => cpu };
            var rig = Scanned(sim).Ask(38).Run(30);
            cpu = 97;
            rig.Run(12);
            int slow = 0, seconds = 1500;
            rig.Run(seconds, () => slow += sim.Rpm(0) < 0.95 * 6600 ? 1 : 0);
            Assert.InRange(slow, 0, 12);
            Assert.False(sim.BiosInControl);
            Assert.InRange(rig.Log.Count, 0, 3);
        }

        // ---- the autopilot -------------------------------------------------------

        [Theory]
        [InlineData("Quiet")]
        [InlineData("Balanced")]
        [InlineData("Cool")]
        [InlineData("Ultra")]
        public void Autopilot_also_looks_after_a_graphics_chip(string pilot)
        {
            double gpu = 45;
            var sim = new SimLaptop(1) { Others = { [0] = t => gpu } };
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                var sensor = d.Sensor("Dell Autopilot " + pilot + " (fan %)");
                d.Run(300, Idle, () => sensor.Value);
                float before = sensor.Value.Value;
                gpu = 60;
                d.Run(120, Idle, () => sensor.Value);
                Assert.InRange(sensor.Value.Value, 0, before + 3); // nothing special yet
                gpu = 78;
                d.Run(5, Idle, () => sensor.Value);
                Assert.InRange(sensor.Value.Value, 30, 100);
                gpu = 88;
                d.Run(5, Idle, () => sensor.Value);
                Assert.Equal(100, sensor.Value);
                gpu = 50;
                d.Run(900, Idle, () => sensor.Value);
                Assert.InRange(sensor.Value.Value, 0, before + 3);
            }
        }

        [Fact]
        public void Processor_sensor_that_got_stuck_is_not_trusted()
        {
            var sim = new SimLaptop(1);
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                var sensor = d.Sensor("Dell Autopilot Balanced (fan %)");
                d.Run(300, i => 8 + i % 100 / 4, () => sensor.Value);
                Assert.Empty(d.Dialogs);
                sim.Cpu = t => 55;
                d.Run(500, i => i % 200 < 100 ? 8 : 35, () => sensor.Value);
                Assert.Equal(100, sensor.Value);
                Assert.Contains("stuck", d.Said());
                sim.Cpu = t => 50 + t % 7;
                d.Run(600, Idle, () => sensor.Value);
                Assert.InRange(sensor.Value.Value, 0, 99);
                Assert.Single(d.Dialogs);
            }
        }

        [Fact]
        public void Steady_work_at_a_steady_temperature_is_no_stuck_sensor()
        {
            var sim = new SimLaptop(1);
            using (var d = new Desk(sim).NoScan())
            {
                sim.Cpu = t => 55;
                d.Start();
                d.Run(1800, i => 20 + i % 3, () => 50);
                Assert.Empty(d.Dialogs);
            }
        }

        [Fact]
        public void Fan_that_exists_only_on_paper_does_not_confuse_the_autopilot()
        {
            double[] temps = new double[2], asked = new double[2];
            for (int phantom = 0; phantom < 2; phantom++)
            {
                var sim = new SimLaptop(1 + phantom) { Listed = new[] { 0, 2400, 4000 } }.Sluggish();
                if (phantom == 1)
                    sim.DeadFans.Add(1);
                sim.Step(60); // the simulated one takes a moment to stop
                using (var d = new Desk(sim).NoScan())
                {
                    d.Start();
                    var sensor = d.Sensor("Dell Autopilot Balanced (fan %)");
                    d.Run(3600, i => i / 300 % 2 == 0 ? 10 : 28, () => sensor.Value);
                    d.Forget();
                    d.Run(3600, i => i / 300 % 2 == 0 ? 10 : 28, () => sensor.Value);
                    temps[phantom] = d.Temps.Average();
                    asked[phantom] = d.Asked.Average();
                }
            }
            Assert.InRange(temps[1], temps[0] - 0.1, temps[0] + 0.1);
            Assert.InRange(asked[1], asked[0] - 0.5, asked[0] + 0.5);
        }

        [Fact]
        public void Every_fan_of_a_tower_has_its_own_line_in_the_report()
        {
            var scan = new ScanResult { Model = "Precision 7920 Tower", Bios = "2.1", Plugin = "1.4.0", Date = "2026-12-23", Switch = "30A3/31A3", SwitchAccepted = true };
            foreach (int n in new[] { 1, 3, 4, 6, 7, 8 })
                scan.Fans.Add(new FanScan { Number = n, BiosRpm = 900 });
            string html = ReportHtml.Write(scan);
            foreach (var fan in scan.Fans)
                Assert.Matches(@"\.line\.f" + fan.Number + @" \{ stroke:var\(--f" + fan.Number + @"\)", html);
            Assert.Equal(16, System.Text.RegularExpressions.Regex.Matches(html, @"--f[1-8]:#").Count); // light and dark
        }

        // ---- being told ----------------------------------------------------------

        [Fact]
        public void User_hears_once_about_a_fan_that_died()
        {
            var sim = new SimLaptop(2);
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                d.Run(60, Idle, () => 100);
                sim.DeadFans.Add(1);
                d.Run(2 * 3600, Idle, () => 100);
                Assert.Contains("Fan 2", d.Said());
                Assert.Single(d.Dialogs);
            }
        }

        // Repeating everything all the time costs seconds of standstill there. No fan speed is worth that.
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public void Slow_bios_that_takes_its_fans_back_all_the_time_may_keep_them(int fans)
        {
            var sim = new SimLaptop(fans) { CallSeconds = 0.5, StealAfter = 11 };
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                d.Run(900, Idle, () => 100);
                Assert.Contains("does not let go", d.Said());
                double from = sim.Time;
                int calls = sim.Calls;
                d.Run(600, Idle, () => 100);
                Assert.True(sim.BiosInControl);
                Assert.InRange((sim.Calls - calls) * sim.CallSeconds / (sim.Time - from), 0, 0.3);
            }
        }

        [Fact]
        public void Slow_bios_that_keeps_the_switch_is_not_told_all_the_time_either()
        {
            var sim = new SimLaptop(6) { Numbers = new[] { 0, 2, 3, 4, 6, 7 }, CallSeconds = 0.5, RejectsSwitch = true, StageFromSpeed = true };
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                d.Run(300, Idle, () => 38);
                double from = sim.Time;
                int calls = sim.Calls;
                d.Run(600, Idle, () => 38);
                Assert.InRange((sim.Calls - calls) * sim.CallSeconds / (sim.Time - from), 0, 0.3);
            }
        }

        [Fact]
        public void Fan_that_is_not_there_is_no_reason_to_leave_the_others_to_a_slow_bios()
        {
            var sim = new SimLaptop(2) { CallSeconds = 0.5 };
            sim.DeadFans.Add(1);
            sim.StartAt(1, 0);
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                for (int i = 0; i < 15; i++)
                {
                    d.Run(60, Idle, () => 100);
                    Assert.False(sim.BiosInControl);
                }
                Assert.Equal(4900, sim.Rpm(0), 1.0); // without a scan, the faster stage it lists is not trusted
            }
        }

        [Fact]
        public void Slow_bios_is_asked_again_at_once_if_something_seems_too_hot()
        {
            double gpu = 60;
            var sim = new SimLaptop(1) { CallSeconds = 0.5, Others = { [0] = t => gpu } };
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                d.Run(120, Idle, () => 0);
                gpu = 97;
                double from = sim.Time;
                while (sim.Rpm(0) < 4000 && sim.Time - from < 100)
                    d.Run(1, Idle, () => 0);
                Assert.InRange(sim.Time - from, 0, 22); // up to 9 of it until this sensor has its turn
            }
        }

        [Fact]
        public void User_hears_once_that_the_bios_keeps_its_fans()
        {
            var sim = new SimLaptop(1) { StealAfter = 0.1 };
            using (var d = new Desk(sim).NoScan())
            {
                d.Start();
                d.Run(4 * 3600, Idle, () => 100);
                Assert.Contains("does not let go", d.Said());
                Assert.Single(d.Dialogs);
            }
        }
    }
}
