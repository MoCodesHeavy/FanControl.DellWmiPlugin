using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Remembers day by day how well the laptop gets rid of its heat, and notices when that has become clearly worse.
    /// It compares degrees per watt at the same fan speed, so neither a hot summer nor hard work looks like dust. And it
    /// compares with the best week ever, as the first days were still spent learning, perhaps on a dusty laptop.
    /// </summary>
    internal sealed class CoolingHealth
    {
        private const int Week = 7, LastDays = 5, Least = 12, KeepDays = 60;
        private const float Worse = 1.35f, FineAgain = 1.15f;

        private readonly List<(string Day, float Value)> _days = new List<(string, float)>();

        private float? _best;

        public bool Told { get; private set; }
        public int Days => _days.Count;
        public int DaysMissing => Math.Max(0, Least - _days.Count);

        /// <summary>Degrees per watt lately, compared with the best week; null until there is enough to compare.</summary>
        public float? Ratio => _days.Count < Least ? (float?)null
            : Median(_days.Skip(_days.Count - LastDays)) / _best;

        /// <summary>The last value of a day counts, as by then it has learned the most.</summary>
        public void Note(DateTime day, float degreesPerWatt)
        {
            string name = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (_days.Count > 0 && _days[_days.Count - 1].Day == name)
                _days.RemoveAt(_days.Count - 1);
            _days.Add((name, degreesPerWatt));
            if (_days.Count > KeepDays)
                _days.RemoveAt(0);
            if (_days.Count >= Week)
                _best = Math.Min(_best ?? float.MaxValue, Median(_days.Skip(_days.Count - Week)));
        }

        /// <summary>True once when it has become worse, and once more only if it was fine in between.</summary>
        public bool TimeToTell()
        {
            if (Told && Ratio < FineAgain)
                Told = false;
            if (Told || !(Ratio >= Worse))
                return false;
            Told = true;
            return true;
        }

        private static float Median(IEnumerable<(string Day, float Value)> days)
        {
            var v = days.Select(d => d.Value).OrderBy(x => x).ToList();
            return v[v.Count / 2];
        }

        public IEnumerable<string> Write()
        {
            yield return "told: " + (Told ? "yes" : "no");
            if (_best.HasValue)
                yield return "best: " + _best.Value.ToString("0.000", CultureInfo.InvariantCulture);
            foreach (var d in _days)
                yield return "day: " + d.Day + " " + d.Value.ToString("0.000", CultureInfo.InvariantCulture);
        }

        /// <summary>Lines it can't make sense of are left out.</summary>
        public static CoolingHealth Parse(IEnumerable<string> lines)
        {
            var health = new CoolingHealth();
            foreach (string line in lines)
            {
                if (line.Trim() == "told: yes")
                    health.Told = true;
                var part = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                DateTime day;
                float value;
                if (part.Length == 2 && part[0] == "best:" && float.TryParse(part[1], NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0 && value < 100)
                    health._best = value;
                else if (part.Length == 3 && part[0] == "day:" && DateTime.TryParseExact(part[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)
                    && float.TryParse(part[2], NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0 && value < 100)
                    health.Note(day, value);
            }
            return health;
        }
    }
}
