using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>Fan speeds, one per second, as recorded on a real Latitude 5540 with BIOS 1.33.0.</summary>
    public class SettleWatchTests
    {
        private static int? SettledAfter(params int[] rpm)
        {
            var fan = new FanChannel();
            var watch = new SettleWatch(new[] { fan }, 0);
            for (int second = 0; second < rpm.Length; second++)
            {
                fan.Rpm = rpm[second];
                if (watch.Done(second))
                    return second;
            }
            return null;
        }

        [Fact]
        public void Still_climbing_to_4000_is_not_settled() =>
            Assert.Null(SettledAfter(2357, 2357, 2418, 2566, 2696, 2837, 2983, 3133, 3263, 3389, 3517, 3587, 3651, 3720, 3777, 3806, 3828));

        [Fact]
        public void Still_dropping_to_2350_is_not_settled() =>
            Assert.Null(SettledAfter(3828, 3799, 3685, 3597, 3464, 3355, 3290, 3252, 3181, 3115, 3062, 2992, 2917, 2876, 2820, 2804, 2773, 2728, 2685, 2647, 2614));

        [Fact]
        public void Turning_around_is_not_settled() =>
            Assert.Null(SettledAfter(2614, 2653, 2786, 2914, 3060, 3045, 2927, 2774, 2662, 2512, 2333, 2174, 2035));

        [Fact]
        public void Steady_but_noisy_is_settled() =>
            Assert.NotNull(SettledAfter(1971, 1963, 2001, 1968, 1974, 2011, 1945, 1956, 1978, 1974, 1989, 2004, 1986));
    }
}