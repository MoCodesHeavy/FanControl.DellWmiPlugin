using System;
using System.Globalization;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>What the user has picked in the dashboard: for good, for battery, and for a while.</summary>
    internal sealed class Steering
    {
        private const string Title = "Dell WMI dashboard choices, format 1";
        private const int LongestWhile = 4 * 3600; // seconds

        private Pick _brief;
        private double _until = double.NegativeInfinity;

        public Pick Always { get; private set; }
        /// <summary>Null if battery makes no difference.</summary>
        public Pick? Battery { get; private set; }
        /// <summary>True once the user has seen the dashboard.</summary>
        public bool Seen { get; private set; }

        public Pick Now(double now, bool onBattery) => now < _until ? _brief : onBattery ? Battery ?? Always : Always;

        public int SecondsLeft(double now) => now < _until ? (int)Math.Ceiling(_until - now) : 0;

        /// <summary>
        /// Does what the dashboard says: "always Ultra", "battery Quiet", "battery same", "brief Full 600", "brief over" or
        /// "seen". False if it makes no sense.
        /// </summary>
        public bool Obey(string command, double now)
        {
            var word = (command ?? "").Split(' ');
            var pick = word.Length > 1 ? Status.PickFrom(word[1]) : null;
            int seconds;
            if (word[0] == "always" && word.Length == 2 && pick.HasValue)
            {
                Always = pick.Value;
                _until = double.NegativeInfinity;
            }
            else if (word[0] == "battery" && word.Length == 2 && (pick.HasValue || word[1] == "same"))
                Battery = pick;
            else if (word[0] == "brief" && word.Length == 2 && word[1] == "over")
                _until = double.NegativeInfinity;
            else if (word[0] == "brief" && word.Length == 3 && pick.HasValue
                && int.TryParse(word[2], NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds > 0 && seconds <= LongestWhile)
            {
                _brief = pick.Value;
                _until = now + seconds;
            }
            else if (word[0] == "seen" && word.Length == 1)
                Seen = true;
            else
                return false;
            return true;
        }

        /// <summary>For the next start. A pick for a while is not worth keeping.</summary>
        public string Write() => string.Join("\n", Title, "always " + Always, "battery " + (Battery?.ToString() ?? "same")) + "\n" + (Seen ? "seen\n" : "");

        public static Steering Parse(string text)
        {
            var s = new Steering();
            var lines = (text ?? "").Split('\n').Select(l => l.Trim()).ToList();
            if (lines[0] == Title)
                foreach (string line in lines.Skip(1).Where(l => !l.StartsWith("brief")))
                    s.Obey(line, 0);
            return s;
        }
    }
}
