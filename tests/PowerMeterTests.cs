using System.Threading;
using Xunit;
using Xunit.Abstractions;

namespace FanControl.DellWmiPlugin.Tests
{
    public class PowerMeterTests
    {
        private readonly ITestOutputHelper _output;
        public PowerMeterTests(ITestOutputHelper output) { _output = output; }

        /// <summary>Runs on whatever machine this is, so all it can ask for is a sensible answer or none.</summary>
        [Fact]
        public void Gives_plausible_watts_or_nothing()
        {
            using (var meter = new PowerMeter())
            {
                for (int i = 0; i < 3; i++)
                {
                    Thread.Sleep(400);
                    float? watts = meter.Read();
                    _output.WriteLine("WATTS " + (watts?.ToString("0.0") ?? "none"));
                    Assert.True(watts == null || (watts > 0 && watts < 1000));
                }
                meter.Dispose();
                Assert.Null(meter.Read());
            }
        }
    }
}
