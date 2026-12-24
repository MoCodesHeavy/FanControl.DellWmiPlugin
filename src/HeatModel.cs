using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Where the heat is at one moment. The sensor shows both parts added up.</summary>
    internal struct HeatState
    {
        /// <summary>The heatsink, which takes minutes to warm up. Only this part feels the fans.</summary>
        public double Sink;
        /// <summary>How much warmer the chip is. Follows the power within seconds, whatever the fans do.</summary>
        public double Chip;
        public float Temp => (float)(Sink + Chip);
    }

    /// <summary>
    /// Learns how this laptop warms up and cools down, from nothing but power, fan speed and temperature in normal use.
    /// Every two minutes it adjusts seven numbers to what it saw, each as far as it is still unsure about it.
    /// </summary>
    internal sealed class HeatModel
    {
        private const int Count = 7;
        private const int Capacity = 0, Still = 1, Air = 2, Around = 3, Rise = 4, Delay = 5, Bend = 6;
        // Heatsink J/K; W/K it loses without air; W/K that full air adds; surroundings °C; chip K/W; chip seconds;
        // and the power of the fan speed that its cooling goes with, as half the speed cools less than half as well.
        private static readonly double[] Least = { 10, 0.02, 0.02, 5, 0.05, 1, 0.7 };
        private static readonly double[] Most = { 3000, 8, 40, 70, 6, 90, 3 };
        private static readonly double[] Typical = { 100, 0.3, 1.5, 25, 1.2, 15, 1.6 };
        // How unsure it starts, as a logarithm for all but the surroundings, and how much of that comes back per hour.
        private static readonly double[] Doubt = { 0.6, 0.6, 0.5, 5, 0.5, 0.5, 0.3 };
        private static readonly double[] Drift = { 0.02, 0.03, 0.03, 1.5, 0.02, 0.02, 0.005 };

        private const double ReadingError = 2.5;  // °C; far more than a reading is off, because errors last for many readings
        private const int FirstLesson = 60, LessonSeconds = 120;
        private const double LongestStep = 3;     // seconds between readings; beyond that, it slept
        private const int CheckAhead = 30, CheckEvery = 5;
        private const int TrustedChecks = 20;
        private const float TrustedError = 2.5f;
        private const double Unproven = 10, ProvenError = 3; // °C

        private double[] _mean = Typical.Select(Pack).ToArray();
        private double[,] _doubt = Diagonal(Doubt);

        private readonly List<(double Seconds, float Temp, float Watts, float Air)> _lesson = new List<(double, float, float, float)>();
        private HeatState _start;
        private HeatState? _now;
        private double _last;

        private sealed class Check { public HeatState State; public double Age; }
        private readonly List<Check> _checks = new List<Check>();
        private double _sinceCheck;
        private double _error = 5;
        private double _lately = Unproven;
        private int _checked;

        /// <summary>How far its forecasts for half a minute ahead were off lately, in °C.</summary>
        public float Error => (float)_error;
        public int Lessons { get; private set; }
        public bool Trusted => _checked >= TrustedChecks && _error <= TrustedError;
        /// <summary>
        /// True once its forecasts have come true since the start or the last sleep, which takes a minute or two. Before that,
        /// it can only guess how warm the heatsink is, and may promise cooling that does not come.
        /// </summary>
        public bool Proven => Trusted && _lately <= ProvenError;
        public HeatState? Now => _now;
        /// <summary>Temperature of the air it cools with. It works this out; there is no sensor for it.</summary>
        public float Surroundings => (float)Value(Around);

        /// <summary>Degrees the heatsink ends up above its surroundings for each watt. This is what dust makes worse.</summary>
        public float DegreesPerWatt(float air) => (float)(1 / Cooling(_mean, air));

        /// <summary>How unsure it is about <see cref="DegreesPerWatt"/>, as a share of it.</summary>
        public float DegreesPerWattDoubt(float air)
        {
            double sum = Cooling(_mean, air), a = Unpack(_mean, Still) / sum, b = 1 - a;
            var share = new double[Count]; // by how much each number moves it
            share[Still] = a;
            share[Air] = b;
            share[Bend] = air > 0 ? b * Unpack(_mean, Bend) * Math.Log(air) : 0;
            double doubt = 0;
            for (int i = 0; i < Count; i++)
                for (int j = 0; j < Count; j++)
                    doubt += share[i] * _doubt[i, j] * share[j];
            return (float)Math.Sqrt(Math.Max(0, doubt));
        }

        /// <summary>Call once a second. <paramref name="air"/> is the fan speed as a share of the fastest.</summary>
        public void Learn(double now, float temp, float watts, float air)
        {
            double seconds = now - _last;
            _last = now;
            if (_now == null || !(seconds > 0 && seconds <= LongestStep))
            {
                // Just started, or slept: where the heat is now can only be guessed.
                Restart(temp, watts);
                return;
            }

            _lesson.Add((seconds, temp, watts, air));
            var state = Walk(_now.Value, watts, air, seconds);
            double off = temp - state.Temp;
            state.Sink += 0.04 * seconds * off;
            state.Chip += 0.10 * seconds * off;
            _now = state;
            CheckForecasts(temp, watts, air, seconds);

            if (_lesson.Count >= (Lessons == 0 ? FirstLesson : LessonSeconds))
            {
                Study();
                _lesson.Clear();
                _start = _now.Value;
            }
        }

        private void Restart(float temp, float watts)
        {
            double chip = Math.Min(Value(Rise) * watts, Math.Max(0, temp - Value(Around)));
            _start = new HeatState { Chip = chip, Sink = temp - chip };
            _now = _start;
            _lesson.Clear();
            _checks.Clear();
            _lately = Unproven;
        }

        /// <summary>Lets earlier states run on with the power and air that really came, and compares them with what happened.</summary>
        private void CheckForecasts(float temp, float watts, float air, double seconds)
        {
            foreach (var c in _checks)
            {
                c.State = Walk(c.State, watts, air, seconds);
                c.Age += seconds;
            }
            while (_checks.Count > 0 && _checks[0].Age >= CheckAhead)
            {
                double off = Math.Abs(_checks[0].State.Temp - temp);
                _error += 0.05 * (off - _error);
                _lately += 0.2 * (off - _lately);
                _checked = Math.Min(_checked + 1, 1000000);
                _checks.RemoveAt(0);
            }
            _sinceCheck += seconds;
            if (_sinceCheck < CheckEvery)
                return;
            _sinceCheck = 0;
            _checks.Add(new Check { State = _now.Value });
        }

        // ---- forecast ------------------------------------------------------------

        /// <summary>Where the heat will be after some seconds of steady power and air.</summary>
        public HeatState Walk(HeatState from, float watts, float air, double seconds) => Walk(_mean, from, watts, air, seconds);

        /// <summary>The temperature it ends up at if power and air never change.</summary>
        public float Settles(float watts, float air) => (float)(Value(Around) + watts * (1 / Cooling(_mean, air) + Value(Rise)));

        private static HeatState Walk(double[] p, HeatState s, double watts, double air, double seconds)
        {
            double cooling = Cooling(p, air), end = Unpack(p, Around) + watts / cooling, chip = Unpack(p, Rise) * watts;
            return new HeatState
            {
                Sink = end + (s.Sink - end) * Math.Exp(-seconds * cooling / Unpack(p, Capacity)),
                Chip = chip + (s.Chip - chip) * Math.Exp(-seconds / Unpack(p, Delay)),
            };
        }

        private static double Cooling(double[] p, double air) => Unpack(p, Still) + Unpack(p, Air) * Math.Pow(Math.Max(0, Math.Min(1.2, air)), Unpack(p, Bend));

        private double Value(int i) => Unpack(_mean, i);
        private static double Unpack(double[] p, int i) => i == Around ? p[i] : Math.Exp(p[i]);
        private static double Pack(double value, int i) => i == Around ? value : Math.Log(value);

        // ---- learning ------------------------------------------------------------

        /// <summary>
        /// Finds the numbers that explain the lesson best without straying from the old ones more than their doubt allows
        /// (Levenberg-Marquardt). Where the heat was at the start of the lesson is unknown too.
        /// </summary>
        private void Study()
        {
            const int n = Count + 1;
            double seconds = _lesson.Sum(l => l.Seconds);
            for (int i = 0; i < Count; i++)
                _doubt[i, i] = Math.Min(Doubt[i] * Doubt[i], _doubt[i, i] + Drift[i] * Drift[i] * seconds / 3600);
            var pull = Invert(_doubt);
            if (pull == null)
            {
                _doubt = Diagonal(Doubt);
                pull = Invert(_doubt);
            }
            const double sinkPull = 1 / (4.0 * 4.0);

            var p = _mean.Append(_start.Sink).ToArray();
            var old = (double[])p.Clone();
            var off = Off(p);
            double cost = Cost(p, old, off, pull, sinkPull), damping = 1e-3;
            double[,] curve = null;
            for (int round = 0; round < 12; round++)
            {
                var slope = new double[n][];
                for (int j = 0; j < n; j++)
                {
                    double step = j == Around || j == Count ? 0.05 : 0.005;
                    var q = (double[])p.Clone();
                    q[j] += step;
                    slope[j] = Off(q).Zip(off, (a, b) => (a - b) / step).ToArray();
                }
                curve = new double[n, n];
                var down = new double[n];
                for (int j = 0; j < n; j++)
                {
                    for (int k = 0; k < n; k++)
                    {
                        double sum = 0;
                        for (int i = 0; i < off.Length; i++)
                            sum += slope[j][i] * slope[k][i];
                        curve[j, k] = sum / (ReadingError * ReadingError) + (j < Count && k < Count ? pull[j, k] : j == k ? sinkPull : 0);
                    }
                    double g = 0;
                    for (int i = 0; i < off.Length; i++)
                        g += slope[j][i] * off[i];
                    down[j] = -g / (ReadingError * ReadingError);
                    if (j == Count)
                        down[j] -= sinkPull * (p[j] - old[j]);
                    else
                        for (int k = 0; k < Count; k++)
                            down[j] -= pull[j, k] * (p[k] - old[k]);
                }

                bool better = false;
                for (int tries = 0; tries < 6 && !better; tries++, damping *= 5)
                {
                    var damped = (double[,])curve.Clone();
                    for (int j = 0; j < n; j++)
                        damped[j, j] *= 1 + damping;
                    var inverse = Invert(damped);
                    if (inverse == null)
                        continue;
                    var q = (double[])p.Clone();
                    for (int j = 0; j < n; j++)
                        for (int k = 0; k < n; k++)
                            q[j] += inverse[j, k] * down[k];
                    for (int j = 0; j < Count; j++)
                        q[j] = Math.Max(Pack(Least[j], j), Math.Min(Pack(Most[j], j), q[j]));
                    var newOff = Off(q);
                    double newCost = Cost(q, old, newOff, pull, sinkPull);
                    if (!(newCost < cost))
                        continue;
                    better = cost - newCost > 1e-4 * cost;
                    p = q;
                    off = newOff;
                    cost = newCost;
                    damping /= 25;
                    if (!better)
                        break;
                }
                if (!better)
                    break;
            }

            var doubt = curve == null ? null : Invert(curve);
            if (doubt == null || p.Any(v => !IsFinite(v)))
                return;
            _mean = p.Take(Count).ToArray();
            for (int j = 0; j < Count; j++)
                for (int k = 0; k < Count; k++)
                    _doubt[j, k] = doubt[j, k];
            Lessons++;
        }

        /// <summary>By how much the temperatures of the lesson would have been missed with these numbers.</summary>
        private double[] Off(double[] p)
        {
            var off = new double[_lesson.Count];
            var s = new HeatState { Sink = p[Count], Chip = _start.Temp - p[Count] };
            for (int i = 0; i < off.Length; i++)
            {
                s = Walk(p, s, _lesson[i].Watts, _lesson[i].Air, _lesson[i].Seconds);
                off[i] = s.Sink + s.Chip - _lesson[i].Temp;
            }
            return off;
        }

        private static double Cost(double[] p, double[] old, double[] off, double[,] pull, double sinkPull)
        {
            double cost = off.Sum(o => o * o) / (ReadingError * ReadingError) + sinkPull * (p[Count] - old[Count]) * (p[Count] - old[Count]);
            for (int j = 0; j < Count; j++)
                for (int k = 0; k < Count; k++)
                    cost += (p[j] - old[j]) * pull[j, k] * (p[k] - old[k]);
            return cost;
        }

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static double[,] Diagonal(double[] doubt)
        {
            var m = new double[Count, Count];
            for (int i = 0; i < Count; i++)
                m[i, i] = doubt[i] * doubt[i];
            return m;
        }

        /// <summary>Gauss-Jordan with row swaps; null if there is no usable inverse.</summary>
        private static double[,] Invert(double[,] m)
        {
            int n = m.GetLength(0);
            var a = (double[,])m.Clone();
            var b = new double[n, n];
            for (int i = 0; i < n; i++)
                b[i, i] = 1;
            for (int c = 0; c < n; c++)
            {
                int pivot = c;
                for (int r = c + 1; r < n; r++)
                    if (Math.Abs(a[r, c]) > Math.Abs(a[pivot, c]))
                        pivot = r;
                if (!(Math.Abs(a[pivot, c]) > 1e-14))
                    return null;
                for (int k = 0; k < n && pivot != c; k++)
                {
                    (a[c, k], a[pivot, k]) = (a[pivot, k], a[c, k]);
                    (b[c, k], b[pivot, k]) = (b[pivot, k], b[c, k]);
                }
                double d = a[c, c];
                for (int k = 0; k < n; k++)
                {
                    a[c, k] /= d;
                    b[c, k] /= d;
                }
                for (int r = 0; r < n; r++)
                {
                    double f = a[r, c];
                    if (r == c || f == 0)
                        continue;
                    for (int k = 0; k < n; k++)
                    {
                        a[r, k] -= f * a[c, k];
                        b[r, k] -= f * b[c, k];
                    }
                }
            }
            return b;
        }

        // ---- memory --------------------------------------------------------------

        /// <summary>One line: the seven numbers, the doubt about each, lessons, forecast error, forecasts checked.</summary>
        public string Write() => string.Join(" ", Enumerable.Range(0, Count).Select(Value)
            .Concat(Enumerable.Range(0, Count).Select(i => Math.Sqrt(_doubt[i, i])))
            .Append(Lessons).Append(_error).Append(_checked).Select(v => v.ToString("G6", CultureInfo.InvariantCulture)));

        /// <summary>Goes on where <see cref="Write"/> left off. Anything that makes no sense gives a model that knows nothing.</summary>
        public static HeatModel Parse(string line)
        {
            var model = new HeatModel();
            var v = new List<double>();
            foreach (var part in (line ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                double number;
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out number) || !IsFinite(number))
                    return model;
                v.Add(number);
            }
            if (v.Count != 2 * Count + 3 || v.Skip(2 * Count).Any(x => x < 0 || x > 1e6))
                return model;
            for (int i = 0; i < Count; i++)
                if (v[i] < 0.99 * Least[i] || v[i] > 1.01 * Most[i] || v[Count + i] <= 0)
                    return model;
            model._mean = v.Take(Count).Select(Pack).ToArray();
            // It may have been moved to another room, or cleaned, while it was off.
            for (int i = 0; i < Count; i++)
                model._doubt[i, i] = Math.Min(Doubt[i] * Doubt[i], v[Count + i] * v[Count + i] + 25 * Drift[i] * Drift[i]);
            model.Lessons = (int)v[2 * Count];
            model._error = v[2 * Count + 1];
            model._checked = (int)v[2 * Count + 2];
            return model;
        }
    }
}
