using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    public class HardwareTests
    {
        private static FanChannel First(SimLaptop sim) => new FanHardware(sim, BiosSwitch.Standard).Fans[0];

        [Fact]
        public void Finds_every_listed_stage()
        {
            var fan = First(new SimLaptop());
            Assert.Equal(new[] { 0, 2500, 4900, 6600 }, fan.NominalRpm);
            Assert.Equal(3, fan.TopStage);
        }

        [Fact]
        public void Stage_with_the_same_listed_rpm_is_not_worth_running() =>
            Assert.Equal(2, First(new SimLaptop { Listed = new[] { 0, 2400, 4000, 4000 } }).TopStage);

        [Fact]
        public void Bios_that_answers_for_made_up_stages_does_not_invent_any()
        {
            var fan = First(new SimLaptop { AnswersAnyStage = true });
            Assert.Equal(3, fan.TopStage);
            Assert.Equal(5, fan.NominalRpm.Length);
        }

        [Fact]
        public void Bios_that_lists_nothing_gets_the_three_classic_stages()
        {
            var fan = First(new SimLaptop { ListsNothing = true });
            Assert.Null(fan.NominalRpm);
            Assert.Equal(2, fan.TopStage);
        }

        [Fact]
        public void Old_models_report_rpm_divided_by_30()
        {
            var fan = First(new SimLaptop { Listed = new[] { 0, 2400, 4500 }, Units = 30 });
            Assert.Equal(30, fan.Multiplier);
            Assert.Equal(new[] { 0, 2400, 4500 }, fan.NominalRpm);
        }

        [Fact]
        public void Plain_rpm_is_recognised_without_a_list()
        {
            var hw = new FanHardware(new SimLaptop { ListsNothing = true }, BiosSwitch.Standard);
            for (int i = 0; i < 3; i++)
                hw.Poll();
            Assert.InRange(hw.Fans[0].Rpm.Value, 3100, 3300);
        }

        [Fact]
        public void One_absurd_reading_does_not_change_how_a_fan_is_read()
        {
            var sim = new SimLaptop { ListsNothing = true, Units = 30 };
            var hw = new FanHardware(sim, BiosSwitch.Standard);
            hw.Poll();
            Assert.InRange(hw.Fans[0].Rpm.Value, 3000, 3300);
            sim.Reading = i => 0x4000;
            hw.Poll();
            Assert.Null(hw.Fans[0].Rpm);
            sim.Reading = i => null;
            hw.Poll();
            Assert.InRange(hw.Fans[0].Rpm.Value, 3000, 3300);
        }

        [Fact]
        public void Impossible_speeds_are_not_shown()
        {
            var sim = new SimLaptop { Reading = i => i == 1 ? 40000 : (double?)null };
            var hw = new FanHardware(sim, BiosSwitch.Standard);
            for (int i = 0; i < 9; i++)
                hw.Poll();
            Assert.Null(hw.Fans[1].Rpm);
            Assert.NotNull(hw.Fans[0].Rpm);
        }

        [Fact]
        public void Towers_have_more_fans_and_skip_numbers()
        {
            var hw = new FanHardware(new SimLaptop(5) { Numbers = new[] { 0, 2, 3, 5, 6 } }, BiosSwitch.Standard);
            Assert.Equal(new[] { 0, 2, 3, 5, 6 }, hw.Fans.Select(f => f.Index));
        }

        [Fact]
        public void Bios_that_answers_for_any_fan_number_does_not_invent_more_than_four() =>
            Assert.InRange(new FanHardware(new SimLaptop(2) { AnswersAnyFan = true }, BiosSwitch.Standard).Fans.Count, 2, 4);

        [Fact]
        public void Reading_never_writes()
        {
            var sim = new SimLaptop();
            var hw = new FanHardware(sim, BiosSwitch.Standard);
            hw.Poll();
            hw.GiveToBios();
            Assert.Empty(sim.Writes);
            Assert.Equal(50, hw.CpuTemp.Value);
        }

        [Theory]
        [InlineData("XPS 13 7390", "34A3/35A3")]
        [InlineData("latitude 5480 ", "34A3/35A3")]
        [InlineData("Dell G5 5505", "34A3/35A3")]
        [InlineData("Latitude 5540", "30A3/31A3")]
        [InlineData("Inspiron 13 5320", "30A3/31A3")]
        [InlineData(null, "30A3/31A3")]
        public void Alternate_switch_is_only_for_models_known_to_need_it(string model, string expected) =>
            Assert.Equal(expected, BiosSwitch.For(model).Name);
    }
}
