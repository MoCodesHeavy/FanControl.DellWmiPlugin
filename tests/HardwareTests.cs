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
            hw.Poll();
            Assert.InRange(hw.Fans[0].Rpm.Value, 3100, 3300);
        }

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
        [InlineData("Latitude 5540", "30A3/31A3")]
        [InlineData("Inspiron 13 5320", "30A3/31A3")]
        [InlineData(null, "30A3/31A3")]
        public void Alternate_switch_is_only_for_models_known_to_need_it(string model, string expected) =>
            Assert.Equal(expected, BiosSwitch.For(model).Name);
    }
}
