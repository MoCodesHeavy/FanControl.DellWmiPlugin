using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Follows power and heat second by second, and feeds the forecast, the autopilots and the cooling record.</summary>
    internal sealed class HeatWatch : IDisposable
    {
        private const string Title = "Dell WMI cooling memory, format 1";
        private const double LongestStep = 3;
        private const double LoadSeconds = 15, CalmLoadSeconds = 90, FastLoadSeconds = 5, TrendSeconds = 8;
        private const double BurstMemory = 7200;    // seconds
        private const double LeastBurst = 25;       // watts to be ready for at any time
        private const int BurstSeconds = 15;
        private const float BurstAllowance = 12;    // °C that a burst may go over the target...
        private const float BurstMargin = 2;        // ...and this much less before the fans may slow down
        private const int Soon = 45, Calm = 150, ForecastSeconds = 20;
        private const int BlindAfter = 5;
        private const float FirmEnough = 0.25f;     // doubt about degrees per watt, as a share of it

        private readonly IPowerMeter _meter;
        private readonly string _laptop;
        private double? _last;
        private float _lastTemp;
        private double _load, _calmLoad, _fastLoad, _trend, _strongest;
        private int _missing;

        public readonly HeatModel Model;
        public readonly CoolingHealth Health;
        public readonly IReadOnlyList<Autopilot> Pilots = new[] { new Autopilot("Quiet", 80), new Autopilot("Balanced", 70), new Autopilot("Cool", 60), new Autopilot("Ultra", 50, true) };

        /// <param name="meter">Null if this laptop doesn't say how much power it draws.</param>
        /// <param name="memory">What <see cref="Write"/> gave last time, or null.</param>
        public HeatWatch(IPowerMeter meter, string laptop, string memory)
        {
            _meter = meter;
            _laptop = ScanText.OneLine(laptop);
            var lines = (memory ?? "").Split('\n').Select(l => l.Trim()).ToList();
            if (lines[0] != Title || !lines.Contains("laptop: " + _laptop))
                lines.Clear();
            Model = HeatModel.Parse(lines.Find(l => l.StartsWith("learned: "))?.Substring(9));
            Health = CoolingHealth.Parse(lines);
        }

        public bool HasMeter => _meter != null;
        public float? Watts { get; private set; }
        /// <summary>The temperature to expect in a moment. Until it has learned enough, simply the temperature.</summary>
        public float? Forecast { get; private set; }

        /// <summary>Call once a second.</summary>
        /// <param name="air">Fan speed as a share of the fastest; null if it can't be read.</param>
        /// <param name="choices">Percentages that make a difference, slowest first.</param>
        /// <param name="airAt">The share of the fastest speed that a percentage gives.</param>
        /// <param name="asked">What the fans are asked for right now.</param>
        public void Tick(double now, float? temp, float? air, IReadOnlyList<int> choices, Func<int, float> airAt, float? asked)
        {
            Watts = _meter?.Read();
            if (temp == null)
            {
                Forecast = null;
                if (++_missing >= BlindAfter)
                    foreach (var p in Pilots)
                        p.FullSpeed();
                return;
            }
            _missing = 0;

            double seconds = now - (_last ?? double.NegativeInfinity);
            bool gap = !(seconds > 0 && seconds <= LongestStep);
            _load = Follow(_load, Watts ?? 0, seconds, LoadSeconds, gap);
            _calmLoad = Follow(_calmLoad, Watts ?? 0, seconds, CalmLoadSeconds, gap);
            _fastLoad = Follow(_fastLoad, Watts ?? 0, seconds, FastLoadSeconds, gap);
            _trend = gap ? 0 : Follow(_trend, (temp.Value - _lastTemp) / seconds, seconds, TrendSeconds, false);
            _last = now;
            _lastTemp = temp.Value;

            if (Watts != null && air != null)
                Model.Learn(now, temp.Value, Watts.Value, air.Value);
            bool knows = Watts != null && air != null && Model.Trusted;
            _strongest = Math.Max(Math.Max(LeastBurst, _fastLoad), gap ? _strongest : _strongest * Math.Exp(-seconds / BurstMemory));
            Forecast = knows ? Model.Walk(Model.Now.Value, (float)_fastLoad, air.Value, ForecastSeconds).Temp : temp;

            foreach (var p in Pilots)
                p.Tick(now, temp.Value, (float)_trend, knows ? (percent, calm) => Highest(airAt(percent), calm, p.Eager) : (Autopilot.Outlook)null, choices, asked != null && p.Percent != null && Math.Abs(asked.Value - p.Percent.Value) < 3);
        }

        /// <summary>
        /// The fans can't help the chip in a burst, that is over too soon. All they can do is keep the heatsink cool enough
        /// for the next one, so there is always room for one as strong as any in the last hours.
        /// </summary>
        /// <param name="eager">Takes every burst for lasting work, so it needs no room for one.</param>
        private float Highest(float air, bool calm, bool eager)
        {
            double watts = calm ? Math.Max(_load, _calmLoad) : eager ? Math.Max(_load, _fastLoad) : _load, step = (calm ? Calm : Soon) / 3.0;
            var state = Model.Now.Value;
            float highest = 0;
            for (int i = 0; i < 3; i++)
            {
                state = Model.Walk(state, (float)watts, air, step);
                highest = Math.Max(highest, state.Temp);
            }
            return eager ? highest : Math.Max(highest, Model.Walk(state, (float)_strongest, air, BurstSeconds).Temp - BurstAllowance + (calm ? BurstMargin - Autopilot.MarginSlower : 0));
        }

        private static double Follow(double old, double value, double seconds, double over, bool afresh) =>
            afresh ? value : old + (value - old) * (1 - Math.Exp(-seconds / over));

        /// <summary>Adds today to the cooling record. True if the user should hear that the laptop cools worse than it did.</summary>
        public bool NoteCooling(DateTime today)
        {
            if (!Model.Trusted || Model.DegreesPerWattDoubt(1) > FirmEnough)
                return false;
            Health.Note(today, Model.DegreesPerWatt(1));
            return Health.TimeToTell();
        }

        /// <summary>Everything worth keeping, or null if it hasn't learned anything.</summary>
        public string Write() => Model.Lessons == 0 ? null :
            string.Join("\n", new[] { Title, "laptop: " + _laptop, "learned: " + Model.Write() }.Concat(Health.Write())) + "\n";

        public void Dispose() => _meter?.Dispose();
    }
}
