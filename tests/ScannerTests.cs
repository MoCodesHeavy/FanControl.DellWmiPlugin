using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>Scans a simulated laptop, one update per second, as FanControl would.</summary>
    internal sealed class ScanRig
    {
        public readonly SimLaptop Sim;
        public readonly FanHardware Hw;
        public readonly FanScanner Scanner;
        public readonly List<string> Checkpoints = new List<string>();
        public readonly List<string> Log = new List<string>();

        public ScanRig(SimLaptop sim, bool smooth = false)
        {
            Sim = sim;
            Hw = new FanHardware(sim, sim.Switch);
            Scanner = new FanScanner(Hw, () => true, Checkpoints.Add, Log.Add, smooth);
        }

        public ScanState Tick(double seconds = 1)
        {
            Sim.Step(seconds);
            Hw.Poll();
            return Scanner.Tick(Sim.Time);
        }

        public ScanRig RunUntil(Func<bool> done, int limit = 600)
        {
            for (int i = 0; i < limit && !done(); i++)
                Tick();
            Assert.True(done(), "Still " + Scanner.State + " after " + limit + " s. " + string.Join(" / ", Log));
            return this;
        }

        public ScanResult Finish()
        {
            RunUntil(() => Scanner.State == ScanState.Finished);
            Assert.True(Sim.BiosInControl, "the BIOS must have its fans back");
            return Scanner.Result;
        }
    }

    public class ScannerTests
    {
        private static string Levels(FanScan scan)
        {
            var plan = LevelPlan.From(scan);
            return plan == null ? "none" : string.Join(" ", plan.Levels.Select(l => l.Held ? "held" : (Math.Round(l.Rpm / 100) * 100).ToString()));
        }

        /// <summary>Every BIOS behaviour we know of. {0}: name, {1}: laptop, {2}: levels the plugin should end up with.</summary>
        public static IEnumerable<object[]> Laptops()
        {
            object[] Row(string name, string levels, SimLaptop sim) { sim.Name = name; return new object[] { name, levels, sim }; }
            var threeStages = new[] { 0, 2400, 4000, 4000 };

            yield return Row("Latitude 5540: stage 3 repeats stage 2", "0 2400 4000", new SimLaptop(1) { Listed = threeStages });
            yield return Row("Real fourth stage", "0 2500 4900 6600", new SimLaptop());
            yield return Row("Stage 3 hands back to the BIOS", "0 2500 4900", new SimLaptop { HandBackStage = 3 });
            yield return Row("Stage 3 hands back, BIOS fan off", "0 2500 4900", new SimLaptop { HandBackStage = 3, BiosTarget = t => 0 });
            yield return Row("Stage 3 hands back, BIOS fan fast", "0 2500 4900", new SimLaptop { HandBackStage = 3, BiosTarget = t => 5700 });
            yield return Row("BIOS keeps any speed it is taken at", "0 2500 held 4900 6600", new SimLaptop { OnTake = OnTake.KeepSpeed });
            yield return Row("BIOS keeps speeds, one small fan", "0 2400 held 4000", new SimLaptop(1) { Listed = threeStages, OnTake = OnTake.KeepSpeed });
            yield return Row("BIOS keeps a speed only after it had control", "0 2500 held 4900 6600", new SimLaptop { OnTake = OnTake.KeepSpeedAfterAMoment });
            yield return Row("BIOS keeps steering until a stage is set", "0 2500 4900 6600", new SimLaptop { OnTake = OnTake.BiosCarriesOn });
            yield return Row("BIOS ignores the stages", "none", new SimLaptop { IgnoresStages = true });
            yield return Row("BIOS lists no speeds", "0 2500 4900", new SimLaptop { ListsNothing = true });
            yield return Row("Old model counting in units of 30", "0 2400 4500", new SimLaptop { Listed = new[] { 0, 2400, 4500 }, Units = 30 });
            yield return Row("List is a quarter too high", "0 1900 3700 5000", new SimLaptop { Real = new[] { 0, 1900, 3700, 5000 } });
            yield return Row("List is right except for stage 2", "0 2500 4200 6600", new SimLaptop { Real = new[] { 0, 2500, 4200, 6600 } });
            yield return Row("Stages 1 and 2 are the same", "0 2500 6600", new SimLaptop { Real = new[] { 0, 2500, 2500, 6600 } });
            yield return Row("Five stages", "0 1500 2500 3500 4500 5500", new SimLaptop { Listed = new[] { 0, 1500, 2500, 3500, 4500, 5500 } });
            yield return Row("Four fans", "0 2500 4900 6600", new SimLaptop(4));
            yield return Row("Fans off when the scan starts", "0 2500 4900 6600", new SimLaptop { BiosTarget = t => 0 });
            yield return Row("BIOS takes over again after 5 seconds", "0 2500 4900 6600", new SimLaptop { StealAfter = 5 });
            yield return Row("BIOS takes over again and hides it", "0 2500 4900 6600", new SimLaptop { StealAfter = 5, HidesTheft = true });
            yield return Row("Tower: five fans, with gaps in the numbers", "0 2500 4900 6600", new SimLaptop(5) { Numbers = new[] { 0, 2, 3, 5, 6 } });
            yield return Row("Alternate command pair", "0 2500 4900 6600", new SimLaptop { Switch = BiosSwitch.Alternate });
        }

        [Theory]
        [MemberData(nameof(Laptops))]
        internal void Finds_the_levels_of(string name, string levels, SimLaptop sim)
        {
            var result = new ScanRig(sim).Finish();
            Assert.True(result.SwitchAccepted);
            Assert.All(result.Fans, fan => Assert.Equal(name + ": " + levels, name + ": " + Levels(fan)));
            Assert.InRange(result.Trace.Last().Second, 20, sim.StealAfter.HasValue || levels == "none" ? 300 : 180);
        }

        [Theory]
        [InlineData(3200, 0.0)]
        [InlineData(3700, 0.0)]  // the BIOS happens to run exactly where we would have aimed
        [InlineData(0, 0.0)]
        [InlineData(3200, 0.5)]
        [InlineData(3200, 0.9)]
        public void Held_speed_lands_in_the_middle_half_of_the_gap(double bios, double phase)
        {
            var sim = new SimLaptop { OnTake = OnTake.KeepSpeed, BiosTarget = t => bios };
            sim.Step(phase);
            var held = LevelPlan.From(new ScanRig(sim).Finish().Fans[0]).Levels.Single(l => l.Held);
            Assert.InRange(held.Rpm, 3100, 4300);
            Assert.Equal(1, held.Stage);
            Assert.Equal(2, held.HighStage);
        }

        [Fact]
        public void Sluggish_fans_are_measured_at_the_speed_they_end_up_at()
        {
            var fan = new ScanRig(new SimLaptop(1) { Listed = new[] { 0, 2400, 4000, 4000 } }.Sluggish()).Finish().Fans[0];
            Assert.InRange(fan.Stage(1).Measured.Value, 0.97f * 2400, 1.03f * 2400);
            Assert.InRange(fan.Stage(2).Measured.Value, 0.97f * 4000, 1.03f * 4000);
        }

        [Theory]
        [InlineData(OnTake.LastStage, "0 2500 4900 6600")]
        [InlineData(OnTake.KeepSpeed, "0 2500 held 4900 6600")]
        public void Sluggish_fans_get_the_same_levels_as_quick_ones(OnTake onTake, string levels)
        {
            var plan = LevelPlan.From(new ScanRig(new SimLaptop { OnTake = onTake }.Sluggish()).Finish().Fans[0]);
            Assert.Equal(levels.Split(' ').Select(l => l == "held"), plan.Levels.Select(l => l.Held));
        }

        [Fact]
        public void One_dead_fan_does_not_hide_the_working_one()
        {
            var sim = new SimLaptop();
            sim.DeadFans.Add(1);
            var result = new ScanRig(sim).Finish();
            Assert.Equal("0 2500 4900 6600", Levels(result.Fans[0]));
            Assert.Equal("none", Levels(result.Fans[1]));
        }

        [Fact]
        public void Bios_that_refuses_the_switch_is_left_alone()
        {
            var sim = new SimLaptop { RejectsSwitch = true };
            var rig = new ScanRig(sim).RunUntil(() => sim.Writes.Count > 0).RunUntil(() => true);
            Assert.False(rig.Finish().SwitchAccepted);
            Assert.DoesNotContain(sim.Writes, w => w.StartsWith("fan"));
            Assert.Equal(new[] { 0, 1, 2, 3 }, rig.Scanner.Result.Fans[0].Stages.Select(s => s.Stage));
        }

        [Fact]
        public void Only_listed_stages_are_ever_sent()
        {
            var sim = new SimLaptop(1) { Listed = new[] { 0, 2400, 4000, 4000 }, AnswersAnyStage = true };
            new ScanRig(sim).Finish();
            Assert.Equal(new[] { "fan0=1", "fan0=2" }, sim.Writes.Where(w => w.StartsWith("fan")).Distinct().OrderBy(w => w));
        }

        [Fact]
        public void Notes_whether_the_bios_speed_itself_could_be_held()
        {
            Assert.InRange(new ScanRig(new SimLaptop { OnTake = OnTake.KeepSpeed }).Finish().Fans[0].BiosRpmHeld.Value, 3100, 3300);
            Assert.InRange(new ScanRig(new SimLaptop()).Finish().Fans[0].BiosRpmHeld.Value, 2400, 2600);
            Assert.Null(new ScanRig(new SimLaptop { BiosTarget = t => 2500 }).Finish().Fans[0].BiosRpmHeld);
        }

        [Fact]
        public void Hand_back_stage_is_not_mistaken_for_a_level_on_a_laptop_that_got_busy()
        {
            // The CPU warms up just as stage 3 is tried, and the BIOS answers with nearly full speed.
            double busyFrom = double.MaxValue, busyTo = double.MaxValue;
            var sim = new SimLaptop { HandBackStage = 3 };
            sim.Cpu = t => t > busyFrom && t < busyTo ? 82 : 55;
            sim.BiosTarget = t => t > busyFrom && t < busyTo ? 6400 : 3200;
            sim.BeforeCall = (eax, ebx) =>
            {
                if (eax != DellSmm.SetFanState || ebx >> 8 != 3 || busyFrom < double.MaxValue)
                    return;
                busyFrom = sim.Time;
                busyTo = busyFrom + 60;
            };
            var rig = new ScanRig(sim).RunUntil(() => sim.Time > busyTo);
            Assert.Equal(ScanState.Waiting, rig.Scanner.State);
            rig.RunUntil(() => rig.Scanner.State == ScanState.Finished, 1000);
            Assert.Equal("0 2500 4900", Levels(rig.Scanner.Result.Fans[0]));
        }

        [Fact]
        public void Waits_for_a_cool_laptop()
        {
            var sim = new SimLaptop { Cpu = t => t < 100 ? 78 : 55 };
            var rig = new ScanRig(sim);
            for (int i = 0; i < 100; i++)
                Assert.Equal(ScanState.Waiting, rig.Tick());
            Assert.Empty(sim.Writes);
            rig.Finish();
        }

        [Fact]
        public void Never_starts_without_a_cpu_temperature()
        {
            var sim = new SimLaptop { Cpu = t => 0 };
            var rig = new ScanRig(sim);
            for (int i = 0; i < 200; i++)
                rig.Tick();
            Assert.Equal(ScanState.Waiting, rig.Scanner.State);
            Assert.Empty(sim.Writes);
        }

        // Every second of the scan is a second it can go wrong in, so try them all.
        [Fact]
        public void Heat_at_any_moment_gives_the_fans_back_at_once()
        {
            int length = (int)new ScanRig(new SimLaptop { OnTake = OnTake.KeepSpeed }).Finish().Trace.Last().Second;
            for (int moment = 0; moment < length; moment++)
            {
                double hotFrom = 16 + moment;
                var sim = new SimLaptop { OnTake = OnTake.KeepSpeed, Cpu = t => t >= hotFrom ? 86 : 50 };
                var rig = new ScanRig(sim);
                while (sim.Time < hotFrom + 1)
                    rig.Tick();
                Assert.True(sim.BiosInControl, "still in control when hot at " + hotFrom);
                Assert.Equal(ScanState.Waiting, rig.Scanner.State);
                int writes = sim.Writes.Count;
                rig.Tick(); rig.Tick();
                Assert.Equal(writes, sim.Writes.Count);
            }
        }

        [Fact]
        public void Tries_again_later_and_gives_up_after_three()
        {
            var sim = new SimLaptop();
            var rig = new ScanRig(sim);
            sim.Cpu = t => rig.Scanner.State == ScanState.Running && rig.Scanner.Result.Trace.Count > 20 ? 90 : 50;
            rig.RunUntil(() => rig.Scanner.State == ScanState.GaveUp, 3000);
            Assert.True(sim.BiosInControl);
            Assert.InRange(sim.Time, 1200, 1500);
            Assert.Equal(3, rig.Log.Count(l => l.Contains("reached")));
        }

        [Fact]
        public void Sleep_during_the_scan_stops_it()
        {
            var sim = new SimLaptop();
            var rig = new ScanRig(sim).RunUntil(() => sim.Writes.Count > 3);
            rig.Tick(3600);
            Assert.True(sim.BiosInControl);
            Assert.Equal(ScanState.Waiting, rig.Scanner.State);
        }

        [Fact]
        public void Losing_the_cpu_reading_stops_it()
        {
            var sim = new SimLaptop();
            var rig = new ScanRig(sim).RunUntil(() => sim.Writes.Count > 3);
            sim.Cpu = t => 0;
            rig.Tick(); rig.Tick(); rig.Tick();
            Assert.True(sim.BiosInControl);
        }

        [Fact]
        public void Each_step_is_noted_before_it_is_taken()
        {
            var sim = new SimLaptop();
            var rig = new ScanRig(sim);
            sim.BeforeCall = (eax, ebx) =>
            {
                if (eax == DellSmm.SetFanState)
                    Assert.True(rig.Checkpoints.Last() == "Stage " + (ebx >> 8) || rig.Checkpoints.Last().Contains("tage 1") || rig.Checkpoints.Last().StartsWith("Holding"),
                        "stage " + (ebx >> 8) + " sent during " + rig.Checkpoints.Last());
                if (eax == sim.Switch.Off)
                    Assert.NotNull(rig.Checkpoints.LastOrDefault());
            };
            rig.Finish();
        }
    }
}
