using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>Smooth speeds from the scan to the curve, on fans that move like real ones.</summary>
    public class SmoothTests
    {
        private static SimLaptop Latitude() => new SimLaptop(1) { Listed = new[] { 0, 2400, 4000, 4000 }, BiosTarget = t => 1985 }.Sluggish();
        private static SimLaptop Inspiron() => new SimLaptop { Listed = new[] { 0, 2500, 4900, 6600 } }.Sluggish();

        private sealed class Rig
        {
            public readonly SimLaptop Sim;
            public readonly ScanResult Scan;
            public readonly FanHardware Hw;
            public readonly FanController Control;
            public readonly List<string> Log = new List<string>();
            public readonly List<double> Speeds = new List<double>();

            public Rig(SimLaptop sim)
            {
                Sim = sim;
                Scan = new ScanRig(sim, smooth: true).Finish();
                sim.Writes.Clear();
                Hw = new FanHardware(sim, sim.Switch);
                Control = new FanController(Hw, Scan, Log.Add);
            }

            public Rig Ask(float? percent, params int[] fans)
            {
                foreach (int f in fans.Length > 0 ? fans : Enumerable.Range(0, Hw.Fans.Count).ToArray())
                    Control.Request(Hw.Fans[f], percent);
                return this;
            }

            public Rig Run(int seconds, Action each = null)
            {
                Speeds.Clear();
                for (int i = 0; i < seconds; i++)
                {
                    Sim.Step(1);
                    Hw.Poll();
                    Control.Tick(Sim.Time);
                    Speeds.Add(Sim.Rpm(0));
                    each?.Invoke();
                }
                return this;
            }

            public double Average => Speeds.Average();
        }

        // ---- scan ----------------------------------------------------------------

        /// <summary>The first real laptop it ran on. Its fan is less even than the simulated one, but good enough.</summary>
        [Fact]
        public void Real_latitude_gets_smooth_speeds()
        {
            var scan = ScanText.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "reports", "latitude-5540-1.33.0-smooth.txt")));
            Assert.Equal(new[] { 2, 2 }, new[] { scan.Fans[0].Glides.Count, scan.Fans[0].Glides.Count(g => g.Works) });
            var level = Assert.Single(LevelPlan.From(scan.Fans[0]).Levels, l => l.Smooth);
            Assert.InRange(level.MinRpm, 2500, 2600);
            Assert.InRange(level.MaxRpm, 3750, 3850);
        }

        [Fact]
        public void Scan_learns_how_the_fan_moves()
        {
            var scan = new ScanRig(Latitude(), smooth: true).Finish();
            Assert.True(scan.SmoothTested);
            Assert.Equal(new[] { 3200, 2700 }, scan.Fans[0].Glides.Select(g => (int)Math.Round(g.Aimed / 100) * 100));
            var glide = scan.Fans[0].Glides[0];
            Assert.Equal((1, 2), (glide.Low, glide.High));
            Assert.InRange(glide.Motion.Lag, 1, 3);
            Assert.InRange(glide.Motion.Up, 100, 160);
            Assert.InRange(glide.Motion.Down, 50, 100);
            Assert.All(scan.Fans[0].Glides, g => Assert.True(g.Works && Math.Abs(g.Average.Value - g.Aimed) < 100));
            Assert.Single(scan.Fans[0].SmoothGaps());
        }

        [Fact]
        public void Every_wide_gap_is_tried()
        {
            var scan = new ScanRig(Inspiron(), smooth: true).Finish();
            foreach (var fan in scan.Fans)
                Assert.Equal(new[] { (1, 2), (2, 3) }, fan.SmoothGaps().Select(g => (g.Low, g.High)).OrderBy(g => g.Low));
            Assert.InRange(scan.Trace.Last().Second, 60, 480);
        }

        [Fact]
        public void Without_being_asked_nothing_changes()
        {
            var scan = new ScanRig(Latitude()).Finish();
            Assert.False(scan.SmoothTested);
            Assert.Empty(scan.Fans[0].Glides);
            Assert.DoesNotContain("smooth", ScanText.Write(scan));
            Assert.DoesNotContain("glide", ScanText.Write(scan));
        }

        [Fact]
        public void Quick_fans_that_would_howl_are_turned_down()
        {
            var scan = new ScanRig(new SimLaptop(), smooth: true).Finish(); // 1100 RPM per second
            Assert.True(scan.SmoothTested);
            Assert.NotEmpty(scan.Fans[0].Glides);
            Assert.DoesNotContain(scan.Fans[0].Glides, g => g.Works);
            Assert.DoesNotContain(LevelPlan.From(scan.Fans[0]).Levels, l => l.Smooth);
        }

        [Fact]
        public void Speed_held_by_the_bios_is_still_looked_for_where_gliding_fails()
        {
            var fan = new ScanRig(new SimLaptop { OnTake = OnTake.KeepSpeed }, smooth: true).Finish().Fans[0];
            Assert.DoesNotContain(fan.Glides, g => g.Works);
            Assert.Contains(LevelPlan.From(fan).Levels, l => l.Held);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(2)]
        public void Works_on_laptops_with_a_stage_that_hands_back(int stages)
        {
            var sim = new SimLaptop { Listed = new[] { 0, 2500, 4900, 6600 }.Take(stages + 1).ToArray(), HandBackStage = 3, BiosTarget = t => 0 }.Sluggish();
            Assert.Equal((1, 2), Assert.Single(new ScanRig(sim, smooth: true).Finish().Fans[0].SmoothGaps().Select(g => (g.Low, g.High))));
        }

        [Fact]
        public void Heat_while_gliding_in_the_scan_gives_the_fans_back_at_once()
        {
            bool hot = false;
            var sim = Latitude();
            sim.Cpu = t => hot ? 86 : 50;
            var rig = new ScanRig(sim, smooth: true);
            rig.RunUntil(() => rig.Checkpoints.Any(c => c.StartsWith("Gliding")));
            for (int i = 0; i < 30; i++)
                rig.Tick();
            Assert.False(sim.BiosInControl);
            hot = true;
            rig.Tick();
            Assert.True(sim.BiosInControl);
            Assert.Equal(ScanState.Waiting, rig.Scanner.State);
        }

        // ---- text ----------------------------------------------------------------

        [Fact]
        public void Survives_saving()
        {
            foreach (var sim in new[] { Latitude(), Inspiron(), new SimLaptop() })
            {
                string text = ScanText.Write(ScanTextTests.Scan(new ScanRig(sim, smooth: true).Finish()));
                Assert.Contains("smooth speeds: tested", text);
                var back = ScanText.Parse(text);
                Assert.Equal(text, ScanText.Write(back));
                Assert.True(back.SmoothTested);
            }
        }

        [Theory]
        [InlineData("lag ", "lag 9")]
        [InlineData("up ", "up -")]
        [InlineData("glide between 1 and 2", "glide between 2 and 1")]
        [InlineData("glide between 1 and 2", "glide between 1 and 5")]
        [InlineData("smooth speeds: tested", "smooth speeds: maybe")]
        public void Damaged_file_is_refused(string from, string to)
        {
            string text = ScanText.Write(ScanTextTests.Scan(new ScanRig(Latitude(), smooth: true).Finish()));
            Assert.Contains(from, text);
            Assert.Throws<FormatException>(() => ScanText.Parse(text.Replace(from, to)));
        }

        // ---- plan ----------------------------------------------------------------

        [Fact]
        public void Percentages_between_the_stages_follow_the_curve()
        {
            var plan = LevelPlan.From(new ScanRig(Latitude(), smooth: true).Finish().Fans[0]);
            Assert.Equal(0, plan.Pick(10).Stage);
            Assert.False(plan.Pick(60).Smooth);
            Assert.Equal(1, plan.Pick(60).Stage);
            foreach (float percent in new float[] { 66, 70, 75, 80, 85, 90, 94 })
            {
                Assert.True(plan.Pick(percent).Smooth, percent + "%");
                Assert.Equal(percent * 40, plan.AimFor(percent, plan.Pick(percent)), 60.0);
            }
            Assert.Equal(2, plan.Pick(100).Stage);
            Assert.False(plan.Pick(100).Smooth);
            Assert.Contains("smoothly", plan.Describe());
        }

        // ---- control -------------------------------------------------------------

        [Theory]
        [InlineData(68)]
        [InlineData(75)]
        [InlineData(82)]
        [InlineData(92)]
        public void Latitude_runs_at_the_percentage_the_curve_asks_for(float percent)
        {
            var rig = new Rig(Latitude()).Ask(percent).Run(40).Run(300);
            Assert.InRange(rig.Average, percent * 40 * 0.97, percent * 40 * 1.03);
            Assert.True(rig.Speeds.Max() - rig.Speeds.Min() < 350);
            Assert.Empty(rig.Log);
            Assert.Single(rig.Sim.Writes, w => w == "take");
        }

        [Fact]
        public void Inspiron_from_issue_1_gets_its_3200_rpm()
        {
            var rig = new Rig(Inspiron()).Ask(100f * 3200 / 6600).Run(40).Run(300);
            Assert.InRange(rig.Average, 3100, 3300);
            Assert.InRange(rig.Sim.Rpm(1), 2950, 3450);
        }

        [Fact]
        public void Two_fans_can_run_at_different_speeds()
        {
            var rig = new Rig(Inspiron()).Ask(50, 0).Ask(85, 1).Run(60).Run(200);
            Assert.InRange(rig.Average, 3200, 3400);
            Assert.InRange(rig.Sim.Rpm(1), 5300, 5900);
        }

        [Fact]
        public void Curve_that_wanders_never_restarts_anything()
        {
            var rig = new Rig(Latitude()).Ask(70).Run(30);
            for (int i = 0; i < 300; i++)
                rig.Ask((float)(80 + 12 * Math.Sin(i / 20.0))).Run(1);
            Assert.Empty(rig.Log);
            Assert.Single(rig.Sim.Writes, w => w == "take");
        }

        [Theory]
        [InlineData(0, 0)]
        [InlineData(60, 2400)]
        [InlineData(100, 4000)]
        public void Real_stages_still_run_without_any_switching(float percent, double rpm)
        {
            var rig = new Rig(Latitude()).Ask(75).Run(60).Ask(percent).Run(90);
            Assert.Equal(rpm, rig.Sim.Rpm(0), 30.0);
            int writes = rig.Sim.Writes.Count;
            rig.Run(300);
            Assert.Equal(writes, rig.Sim.Writes.Count);
        }

        [Fact]
        public void Emergency_goes_straight_to_full_speed()
        {
            double cpu = 60;
            var sim = Latitude();
            sim.Cpu = t => cpu;
            var rig = new Rig(sim).Ask(70).Run(60);
            cpu = 96;
            rig.Run(2);
            Assert.Equal("fan0=2", sim.Writes.Last());
            int writes = sim.Writes.Count;
            rig.Run(60);
            Assert.InRange(sim.Writes.Count, writes, writes + 3); // the BIOS had one chance to do better, and did not
            Assert.Equal(4000, sim.Rpm(0), 30.0);
        }

        [Fact]
        public void Bios_that_grabs_the_fans_every_two_minutes_is_answered_each_time()
        {
            // What a real Latitude 5540 does: about 25 times an hour.
            var rig = new Rig(Latitude()).Ask(80).Run(60);
            int seconds = 0, off = 0;
            for (int grab = 0; grab < 30; grab++)
            {
                rig.Sim.BiosInControl = true;
                rig.Run(144, () => { seconds++; off += Math.Abs(rig.Sim.Rpm(0) - 3200) > 350 ? 1 : 0; });
                Assert.False(rig.Sim.BiosInControl);
                Assert.InRange(rig.Sim.Rpm(0), 2900, 3500);
            }
            Assert.InRange((double)off / seconds, 0, 0.25);
        }

        [Fact]
        public void Crawling_close_to_a_stage_is_not_mistaken_for_being_lost()
        {
            foreach (float percent in new float[] { 42, 43, 44, 70, 71, 77, 78, 79, 96, 97 })
            {
                var rig = new Rig(Inspiron()).Ask(percent).Run(400);
                Assert.True(rig.Log.Count == 0, percent + "%: " + string.Join(" / ", rig.Log));
            }
        }

        [Theory]
        [InlineData(3000)]
        [InlineData(3400)]
        [InlineData(3600)]
        [InlineData(4000)]
        public void Bios_speed_close_to_the_wanted_one_is_not_mistaken_for_following(double bios)
        {
            var rig = new Rig(Inspiron()).Ask(100f * 3700 / 6600).Run(60);
            rig.Sim.BiosTarget = t => bios;
            rig.Sim.BiosInControl = true;
            rig.Run(120);
            Assert.False(rig.Sim.BiosInControl);
            Assert.InRange(rig.Sim.Rpm(0), 3400, 4000);
        }

        [Theory]
        [InlineData(2900)]
        [InlineData(3500)]
        public void Laptop_that_stops_listening_near_the_wanted_speed_is_not_pestered(double bios)
        {
            var rig = new Rig(Latitude()).Ask(80).Run(60);
            rig.Sim.BiosTarget = t => bios;
            rig.Sim.IgnoresStages = true;
            rig.Run(600); // it insists for a few minutes...
            Assert.InRange(rig.Sim.Writes.Count(w => w == "take"), 1, 110);
            rig.Sim.Writes.Clear();
            rig.Run(3600); // ...and then takes no for an answer
            Assert.InRange(rig.Sim.Writes.Count(w => w == "take"), 0, 120);
            rig.Sim.Writes.Clear();
            rig.Run(4 * 3600);
            Assert.InRange(rig.Sim.Writes.Count(w => w == "take"), 0, 240);
            Assert.InRange(rig.Log.Count, 1, 30);
        }

        [Fact]
        public void Fan_that_stops_following_gets_the_faster_stage_and_another_chance_later()
        {
            var rig = new Rig(Latitude()).Ask(80).Run(60);
            rig.Sim.IgnoresStages = true; // it is the BIOS's speed from now on, whatever we send
            rig.Run(120);
            Assert.Contains(rig.Log, l => l.Contains("faster stage"));
            int writes = rig.Sim.Writes.Count;
            rig.Run(60);
            Assert.InRange(rig.Sim.Writes.Count - writes, 0, 62); // twice every two seconds, but only for a few minutes
            rig.Sim.IgnoresStages = false;
            rig.Run(60);
            Assert.Equal(4000, rig.Sim.Rpm(0), 60.0);
            rig.Run(660);
            Assert.InRange(rig.Sim.Rpm(0), 2900, 3500);
        }

        [Fact]
        public void Handing_back_works_from_the_middle_of_it()
        {
            var rig = new Rig(Latitude()).Ask(80).Run(61).Ask(null).Run(1);
            Assert.True(rig.Sim.BiosInControl);
            int writes = rig.Sim.Writes.Count;
            rig.Run(60);
            Assert.Equal(writes, rig.Sim.Writes.Count);
        }

        [Fact]
        public void Random_requests_heat_and_grabs_always_end_up_right()
        {
            for (int seed = 0; seed < 60; seed++)
            {
                var random = new Random(seed);
                double cpu = 60;
                var sim = Inspiron();
                sim.Cpu = t => cpu;
                var rig = new Rig(sim);
                sim.BiosStage = 9; // tells BIOS control apart from every stage
                var events = new List<string>();
                for (int round = 0; round < 8; round++)
                {
                    for (int n = random.Next(1, 6); n > 0; n--)
                    {
                        int what = random.Next(6);
                        if (what == 0)
                            sim.BiosInControl = true;
                        else if (what == 1)
                            cpu = cpu > 90 ? 60 : 96;
                        else
                            rig.Ask(random.Next(4) == 0 ? (float?)null : random.Next(101), random.Next(2));
                        events.Add(what == 0 ? "bios" : what == 1 ? "cpu=" + cpu : string.Join("/", rig.Hw.Fans.Select(rig.Control.RequestedFor)));
                        rig.Run(random.Next(25));
                    }
                    rig.Run(180);

                    string context = "seed " + seed + ": " + string.Join(" ", events.Skip(Math.Max(0, events.Count - 10)));
                    var asked = rig.Hw.Fans.Select(rig.Control.RequestedFor).ToList();
                    if (asked.All(p => p == null))
                    {
                        Assert.True(sim.BiosInControl, context);
                        continue;
                    }
                    foreach (var fan in rig.Hw.Fans)
                    {
                        var plan = rig.Control.PlanFor(fan);
                        float percent = asked[fan.Index] ?? asked.Max(p => p ?? 0);
                        var level = cpu > 90 ? plan.Top : plan.Pick(percent);
                        if (asked[fan.Index] == null && level.Stage == 0)
                            level = plan.Levels[1];
                        double goal = level.Smooth ? plan.AimFor(percent, level) : level.Rpm;
                        Assert.True(Math.Abs(sim.Rpm(fan.Index) - goal) < 330, "fan" + fan.Index + " at " + sim.Rpm(fan.Index).ToString("0") + " instead of " + goal.ToString("0") + ", " + context);
                    }
                }
            }
        }
    }
}
