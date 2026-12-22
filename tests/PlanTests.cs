using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    public class PlanTests
    {
        private static FanScan Scan(int[] listed, params float?[] measured)
        {
            var scan = new FanScan { Number = 1 };
            for (int s = 0; s < (listed?.Length ?? 1 + measured.Length); s++)
                scan.Stages.Add(new StageScan { Stage = s, Listed = listed?[s], Measured = s > 0 && s <= measured.Length ? measured[s - 1] : null, State = s });
            return scan;
        }

        private static string Verdicts(FanScan scan) => string.Join(",", scan.Verdicts().Skip(1));
        private static string Levels(LevelPlan plan) => string.Join(" ", plan.Levels.Select(l => (l.Held ? "~" : "") + l.Rpm));

        [Theory]
        [InlineData(6570f, "Level,Level,Level", "0 2510 4880 6570")]             // a real fourth stage
        [InlineData(3230f, "Level,Level,HandsBack", "0 2510 4880")]              // placeholder, BIOS runs slower
        [InlineData(5600f, "Level,Level,HandsBack", "0 2510 4880")]              // placeholder, BIOS runs faster
        [InlineData(4900f, "Level,Level,SameAsLower", "0 2510 4880")]
        [InlineData(0f, "Level,Level,NoSpin", "0 2510 4880")]
        [InlineData(null, "Level,Level,NotMeasured", "0 2510 4880")]
        public void Stage_3_is_only_used_when_it_proves_itself(float? stage3, string verdicts, string levels)
        {
            var scan = Scan(new[] { 0, 2500, 4900, 6600 }, 2510, 4880, stage3);
            Assert.Equal(verdicts, Verdicts(scan));
            Assert.Equal(levels, Levels(LevelPlan.From(scan)));
        }

        [Fact]
        public void Real_stage_3_on_a_bios_whose_list_is_off_by_a_quarter() =>
            Assert.Equal("0 1900 3700 4950", Levels(LevelPlan.From(Scan(new[] { 0, 2500, 4900, 6600 }, 1900, 3700, 4950))));

        [Fact]
        public void Fan_that_ignored_every_stage_gets_no_plan() =>
            Assert.Null(LevelPlan.From(Scan(new[] { 0, 2500, 4900, 6600 }, 3200, 3230, 3190)));

        [Fact]
        public void Dead_fan_gets_no_plan() =>
            Assert.Null(LevelPlan.From(Scan(new[] { 0, 2500, 4900 }, 0, 0)));

        [Fact]
        public void Bios_without_a_list_still_gets_a_plan_from_what_was_measured() =>
            Assert.Equal("0 2300 4100", Levels(LevelPlan.From(Scan(null, 2300, 4100))));

        [Fact]
        public void Held_speed_becomes_a_level_between_its_neighbours()
        {
            var scan = Scan(new[] { 0, 2500, 4900 }, 2500, 4900);
            scan.Holds.Add(new BetweenScan { Low = 1, High = 2, Aimed = 3700, Held = 3650 });
            Assert.Equal("0 2500 ~3650 4900", Levels(LevelPlan.From(scan)));
        }

        [Theory]
        [InlineData(4900f)]   // went back to the stage
        [InlineData(2550f)]
        [InlineData(null)]
        public void Speed_that_was_not_held_is_not_offered(float? held)
        {
            var scan = Scan(new[] { 0, 2500, 4900 }, 2500, 4900);
            scan.Holds.Add(new BetweenScan { Low = 1, High = 2, Aimed = 3700, Held = held });
            Assert.Equal("0 2500 4900", Levels(LevelPlan.From(scan)));
        }

        [Fact]
        public void Speed_the_bios_was_choosing_anyway_is_not_offered()
        {
            var scan = Scan(new[] { 0, 2500, 4900 }, 2500, 4900);
            scan.BiosRpm = 3230;
            scan.Holds.Add(new BetweenScan { Low = 1, High = 2, Aimed = 3700, Held = 3215 });
            Assert.Equal(Verdict.HandsBack, scan.Holds[0].Judge(scan));
            Assert.Equal("0 2500 4900", Levels(LevelPlan.From(scan)));

            // ...unless an earlier try showed that taking control does stop the BIOS.
            scan.Holds.Insert(0, new BetweenScan { Low = 1, High = 2, Aimed = 3700, Held = 2510 });
            scan.Holds[1].BiosSeconds = 1;
            Assert.Equal(Verdict.Level, scan.Holds[1].Judge(scan));
        }

        [Fact]
        public void Percent_picks_the_nearest_share_of_top_speed()
        {
            var plan = LevelPlan.From(Scan(new[] { 0, 2500, 4900, 6600 }, 2500, 4900, 6600));
            Assert.Equal(new[] { 0, 1, 1, 2, 2, 3, 3 }, new[] { 18f, 20f, 56f, 57f, 87f, 88f, 100f }.Select(p => plan.Pick(p).Stage));
            Assert.Equal(0, plan.Pick(-5).Stage);
            Assert.Equal(3, plan.Pick(250).Stage);
            Assert.Equal(0, plan.Pick(float.NaN).Stage);
        }

        // The mapping v1.0 used, reproduced so an unscanned laptop cannot change behaviour.
        private static int V1(int[] nominal, float percent)
        {
            if (nominal == null)
                return percent < 33.34f ? 0 : percent < 66.67f ? 1 : 2;
            float target = percent / 100f * nominal[2], best = float.MaxValue;
            int pick = 0;
            for (int s = 0; s <= 2; s++)
            {
                float diff = System.Math.Abs(nominal[s] - target);
                if (diff < best) { best = diff; pick = s; }
            }
            return pick;
        }

        [Theory]
        [InlineData(new[] { 0, 2400, 4000, 4000 })]
        [InlineData(new[] { 0, 2500, 4900, 6600 })]
        [InlineData(null)]
        public void Without_a_scan_every_percentage_does_what_v1_did(int[] nominal)
        {
            var plan = LevelPlan.Unscanned(new FanChannel { NominalRpm = nominal });
            for (int p = 0; p <= 1000; p++)
                Assert.Equal(V1(nominal, p / 10f), plan.Pick(p / 10f).Stage);
        }
    }
}
