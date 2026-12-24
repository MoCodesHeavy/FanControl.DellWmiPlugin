using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// Thousands of made-up Dells that all misbehave, each in its own way, while the user changes curves, the laptop sleeps
    /// and FanControl crashes. The whole plugin runs on them, together with the guard. Whatever happens, heat must find
    /// air, and the BIOS must have its fans whenever nobody else looks after them.
    /// </summary>
    public class TroubleFleetTests
    {
        private const int Laptops = 500; // per case
        private readonly ITestOutputHelper _output;
        public TroubleFleetTests(ITestOutputHelper output) { _output = output; }

        private sealed class Story
        {
            public int Seed;
            public Random Random;
            public SimLaptop Sim;
            public Desk Desk;
            public readonly List<Guard> Guards = new List<Guard>();
            public readonly List<string> Traits = new List<string>(), Events = new List<string>(), Problems = new List<string>();
            public double Cpu = 50, Part = 45, OutUntil = double.NegativeInfinity;
            public float? Asked;
            public bool NeverOff, Fights, Deaf, Rejects, Slow, Scans;
            public double StillSince = double.PositiveInfinity;
            public Action<string> Tell;

            // Every other user also has the dashboard, and clicks around in it.
            public Random Clicks;
            public readonly DashboardTests.Screen Screen = new DashboardTests.Screen();
            public readonly Steering Picks = new Steering();
            public double BriefUntil = double.NegativeInfinity;
            /// <summary>True if only the curve counts, so that the speed to expect is known.</summary>
            public bool CurveDecides => Screen.Ended || Picks.Always == Pick.Curve && Picks.Battery == null && Sim.Time > BriefUntil && Screen.Clicks.Count == 0;
            public int DashboardsEnded;

            public bool Out => Sim.Time < OutUntil;
            public T Any<T>(params T[] options) => options[Random.Next(options.Length)];
            public bool Chance(double share) => Random.NextDouble() < share;

            public void Problem(string what)
            {
                if (Problems.Count < 3)
                    Problems.Add("laptop " + Seed + " (" + string.Join(", ", Traits) + "): " + what + ", after " + string.Join(" ", Events.Skip(Math.Max(0, Events.Count - 12))));
            }

            /// <summary>On a BIOS that takes them back all the time, they may just be on their way up again. Otherwise,
            /// the slowest speed that still counts as full: a scan may have found faster stages than the BIOS lists for sure.</summary>
            public bool AllOut()
            {
                var real = Sim.Real ?? Sim.Listed;
                for (int i = 0; i < Fans; i++)
                    if (!Sim.DeadFans.Contains(i) && Sim.Rpm(i) < (Fights ? 0.6 : 0.85) * real[Math.Min(2, real.Length - 1)])
                        return false;
                return true;
            }
            public int Fans;
        }

        /// <summary>One guard per start of FanControl. It lives on for a while after that has gone, until the BIOS has its fans.</summary>
        private sealed class Guard : IGuard
        {
            public readonly Watchdog Dog;
            public Guard(SimLaptop sim) { Dog = new Watchdog(() => sim, sim.Switch); }
            public void Beat(bool taken) => Dog.Hear(taken);
            public void Dispose() => Dog.HangUp();
        }

        private static Story Make(int seed)
        {
            var random = new Random(seed);
            var s = new Story { Seed = seed, Random = random, Fans = random.Next(1, 4) };
            int low = random.Next(17, 30) * 100, mid = low + random.Next(8, 26) * 100, high = mid + random.Next(5, 20) * 100;
            if (s.Chance(0.1))
                s.Fans = 6;
            var sim = s.Sim = new SimLaptop(s.Fans) { Listed = s.Any(new[] { 0, low, mid }, new[] { 0, low, mid, mid }, new[] { 0, low, mid, high }) };
            sim.OnTake = s.Any(OnTake.LastStage, OnTake.KeepSpeed, OnTake.KeepSpeedAfterAMoment, OnTake.BiosCarriesOn);
            s.Traits.Add(s.Fans + " fans " + string.Join("/", sim.Listed));

            void Maybe(double share, string name, Action trait)
            {
                if (!s.Chance(share))
                    return;
                trait();
                s.Traits.Add(name);
            }

            if (s.Fans == 6)
                sim.Numbers = new[] { 0, 2, 3, 4, 6, 7 };
            Maybe(0.25, "slow fans", () => { sim.SpinUp = 200; sim.SpinDown = 150; sim.Lag = 2; });
            Maybe(0.3, "takes back", () => { s.Fights = true; sim.StealAfter = s.Any(0.1, 4, 6, 11, 60, 144); s.Traits.Add("every " + sim.StealAfter + " s"); });
            Maybe(0.2, "hides it", () => sim.HidesTheft = true);
            Maybe(0.05, "ignores stages", () => { s.Deaf = true; sim.IgnoresStages = true; });
            Maybe(0.05, "rejects the switch", () => { s.Rejects = true; sim.RejectsSwitch = true; });
            Maybe(0.1, "slow bios", () => { s.Slow = true; sim.CallSeconds = 0.5; });
            Maybe(0.15, "lists nothing", () => sim.ListsNothing = true);
            Maybe(0.15, "stage from speed", () => sim.StageFromSpeed = true);
            Maybe(0.2, "no temperature types", () => sim.HidesTempTypes = true);
            Maybe(0.1, "refuses off", () => s.NeverOff = true);
            if (s.NeverOff)
                sim.Refuse = (eax, ebx) => eax == DellSmm.SetFanState && ebx >> 8 == 0;
            Maybe(0.2, "worn", () => sim.Real = sim.Listed.Select(rpm => (int)(rpm * 0.85)).ToArray());
            Maybe(0.15, "hard to start", () => sim.StartsFrom = 0.8 * mid);
            if (s.Fans > 1)
                Maybe(0.15, "paper fan", () => { sim.DeadFans.Add(s.Fans - 1); sim.StartAt(s.Fans - 1, 0); });
            Maybe(0.1, "nonsense speeds", () => { double claims = s.Any(0.0, 65535.0, 30000.0); sim.Reading = i => i == 0 ? claims : (double?)null; s.Traits.Add("of " + claims); });
            Maybe(0.1, "broken sensor", () => sim.Others.Add(t => 120));
            Maybe(0.3, "bios blows harder", () => sim.BiosTarget = t => s.Cpu > 86 ? 1.2 * high : 3200);
            sim.Others[0] = t => s.Part + (int)(t / 7) % 3;
            sim.BeforeCall = (eax, ebx) => { if (s.Out) throw new InvalidOperationException("WMI went away"); };

            s.Desk = new Desk(sim);
            sim.Cpu = t => s.Cpu;
            s.Scans = s.Chance(0.4);
            if (!s.Scans)
                s.Desk.NoScan();
            s.Traits.Add(s.Scans ? "scanned" : "not scanned");
            s.Desk.StartGuard = () =>
            {
                var guard = new Guard(sim);
                s.Guards.Add(guard);
                return guard;
            };
            if (seed % 2 == 1)
            {
                s.Clicks = new Random(-seed);
                s.Traits.Add("dashboard");
                s.Desk.StartDashboard = welcome => { s.Screen.Ended = false; return s.Screen; };
                s.Screen.Heard = command => // which may be long after the click, if the laptop falls asleep over it
                {
                    s.Picks.Obey(command, sim.Time);
                    if (s.Picks.SecondsLeft(sim.Time) > 0)
                        s.BriefUntil = sim.Time + s.Picks.SecondsLeft(sim.Time) + 60;
                };
            }
            return s;
        }

        private static void OneSecondWithoutFanControl(Story s)
        {
            s.Sim.Step(1);
            s.Guards.RemoveAll(g => g.Dog.Tick(1));
        }

        /// <summary>A slow BIOS takes half a minute to start the plugin, and all that time it cools the laptop itself.</summary>
        private static void BiosHadItsTurn(Story s)
        {
            if (s.Sim.BiosInControl)
                s.StillSince = double.PositiveInfinity;
        }

        private static void Run(Story s, int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                s.Desk.Run(1, x => 10, () => s.Asked);
                s.Guards.RemoveAll(g => g.Dog.Tick(1));
                s.Tell?.Invoke("");
                // The one thing that must never happen: hot, and a fan that nobody makes turn.
                bool hot = s.Cpu >= 96 || s.Part >= 96;
                if (!hot || s.Out || s.Sim.BiosInControl || s.Deaf || Enumerable.Range(0, s.Fans).All(f => s.Sim.DeadFans.Contains(f) || s.Sim.Rpm(f) >= 500))
                    s.StillSince = double.PositiveInfinity;
                else if (double.IsPositiveInfinity(s.StillSince))
                    s.StillSince = s.Sim.Time;
                else if (s.Sim.Time - s.StillSince > 45)
                {
                    s.Problem("hot, but a fan stands still for 45 s");
                    s.StillSince = double.PositiveInfinity;
                }
            }
        }

        private static void Click(Story s)
        {
            if (s.Clicks == null || s.Clicks.Next(3) > 0)
                return;
            if (s.Clicks.Next(25) == 0)
            {
                s.DashboardsEnded += s.Screen.Ended ? 0 : 1;
                s.Screen.Ended = true; // until FanControl is started again
                s.Events.Add("[dashboard ends]");
                return;
            }
            int seconds = s.Clicks.Next(20, 400);
            string pick = ((Pick)s.Clicks.Next(6)).ToString();
            string command = new[] { "always " + pick, "always Curve", "always Curve", "battery " + pick, "battery same", "battery same", "brief " + pick + " " + seconds, "brief over" }[s.Clicks.Next(8)];
            s.Desk.Power = new PowerSource { OnBattery = s.Clicks.Next(2) == 0 };
            s.Screen.Clicks.Enqueue(command);
            s.Events.Add("[" + command + (s.Desk.Power.OnBattery ? " on battery]" : "]"));
        }

        private static void Something(Story s)
        {
            var d = s.Desk;
            Click(s);
            switch (s.Random.Next(12))
            {
                case 0:
                case 1:
                case 2:
                    s.Asked = s.Any((float?)null, 0f, 0f, s.Random.Next(101), 100f);
                    s.Events.Add("ask=" + (s.Asked?.ToString() ?? "nothing"));
                    break;
                case 3:
                    s.Cpu = s.Cpu > 90 ? 50 : 97;
                    s.Events.Add("cpu=" + s.Cpu);
                    break;
                case 4:
                    s.Part = s.Part > 90 ? 45 : 97;
                    s.Events.Add("part=" + s.Part);
                    break;
                case 5:
                    s.Sim.BiosInControl = true;
                    s.Events.Add("theft");
                    break;
                case 6:
                    s.OutUntil = s.Sim.Time + s.Random.Next(1, 120);
                    s.Events.Add("outage of " + (int)(s.OutUntil - s.Sim.Time) + " s");
                    break;
                case 7:
                case 8:
                    bool told = s.Chance(0.7), before = s.Out;
                    s.Events.Add(told ? "sleep" : "sleep without notice");
                    if (told)
                    {
                        d.Sleep?.Invoke(true);
                        if (!before && !s.Rejects && d.ControlSensors.Count > 0 && !s.Sim.BiosInControl)
                            s.Problem("asleep, but the BIOS does not have the fans");
                    }
                    int asleep = s.Random.Next(20, 400);
                    s.Sim.Step(asleep);
                    s.Guards.RemoveAll(g => g.Dog.Tick(asleep));
                    if (s.Chance(0.5) && !s.Rejects && d.ControlSensors.Count > 0)
                        s.Sim.BiosInControl = s.Chance(0.5); // some lose their memory over it
                    if (told && s.Chance(0.7))
                        d.Sleep?.Invoke(false);
                    break;
                case 9:
                    s.Events.Add("crash");
                    foreach (var g in s.Guards)
                        g.Dog.HangUp();
                    for (int i = 0; i < 30 && !s.Sim.BiosInControl; i++)
                        OneSecondWithoutFanControl(s);
                    if (!s.Out && d.ControlSensors.Count > 0 && !s.Sim.BiosInControl)
                        s.Problem("crashed, but the BIOS did not get the fans");
                    for (int i = s.Random.Next(60); i > 0; i--)
                        OneSecondWithoutFanControl(s);
                    BiosHadItsTurn(s);
                    d.Start();
                    break;
                case 10:
                    s.Events.Add("restart");
                    bool reachable = !s.Out && d.ControlSensors.Count > 0;
                    d.Close();
                    if (reachable && !s.Sim.BiosInControl)
                        s.Problem("closed, but the BIOS does not have the fans");
                    BiosHadItsTurn(s);
                    d.Start();
                    break;
                default:
                    int frozen = s.Random.Next(5, 200);
                    s.Events.Add("frozen for " + frozen + " s");
                    for (int i = 0; i < frozen; i++)
                        OneSecondWithoutFanControl(s);
                    if (frozen > 90 && d.ControlSensors.Count > 0 && !s.Out && !s.Sim.BiosInControl)
                        s.Problem("frozen, but the BIOS did not get the fans");
                    break;
            }
        }

        /// <summary>What the current request should lead to.</summary>
        private static FanLevel Level(Story s)
        {
            string file = System.IO.Path.Combine(s.Desk.Folder, "DellWmi.scan.txt");
            var plan = (System.IO.File.Exists(file) ? LevelPlan.From(ScanText.Parse(System.IO.File.ReadAllText(file)).Fans[0], false) : null)
                ?? LevelPlan.Unscanned(new FanChannel { NominalRpm = s.Sim.ListsNothing ? null : s.Sim.Listed });
            var level = plan.Pick(s.Asked.Value);
            if (level.Stage == 0 && s.NeverOff)
                level = plan.Levels[1];
            return level;
        }

        private static double Wanted(Story s, out double listed)
        {
            var level = Level(s);
            listed = level.Rpm;
            return level.Held ? level.Rpm : (s.Sim.Real ?? s.Sim.Listed)[level.Stage];
        }

        private static void Check(Story s)
        {
            bool reachable = s.Desk.ControlSensors.Count > 0;
            if (!reachable && !s.Out && !s.Rejects && !s.Sim.BiosInControl)
                s.Problem("did not start, and nobody looks after the fans");
            if (!reachable || s.Out)
                return;
            bool hot = s.Cpu >= 96 || s.Part >= 96;
            if (s.Asked == null)
            {
                if (!s.Sim.BiosInControl)
                    s.Problem("nobody asks for anything, but the BIOS does not have the fans");
            }
            else if (!s.Sim.BiosInControl && !(s.Sim.StealAfter < 1) && !s.Deaf && (hot || (s.Asked == 100 && s.CurveDecides)) && !s.AllOut())
                s.Problem((hot ? "hot" : "asked for 100 %") + ", but the fans run at " + string.Join("/", Enumerable.Range(0, s.Fans).Select(f => s.Sim.Rpm(f).ToString("0"))));
            // A BIOS that neither admits it nor says how fast its fans should be leaves nothing to notice it by.
            else if (s.CurveDecides && s.Sim.BiosInControl && !s.Fights && !s.Deaf && !s.Rejects && !hot && !(s.Sim.ListsNothing && s.Desk.Lines.Count(l => l.Contains("have been measured")) == 0))
            {
                // At nearly the same speed, neither the plugin nor anybody else can tell the difference. The same goes for
                // a fan with a nonsense speed that reports the right stage. If it does not even do that, nothing it says can be
                // trusted, so after some attempts it is rightly left to the BIOS.
                double listed, wanted = Wanted(s, out listed), rpm = s.Sim.Rpm(0);
                uint stage, unused;
                bool blind = s.Sim.Reading(0).HasValue && s.Sim.TryCall(DellSmm.GetFanState, 0, out stage, out unused)
                    && (stage == Level(s).Stage || s.Desk.Lines.Any(l => l.Contains("does not let go")));
                if (!blind && Math.Min(Math.Abs(rpm - wanted), Math.Abs(rpm - listed)) > 100 + 0.3 * wanted)
                    s.Problem("asked for " + s.Asked + " %, which is " + wanted + " RPM, but the BIOS has the fans at " + rpm.ToString("0"));
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(10000)]
        [InlineData(20000)]
        [InlineData(30000)]
        public void Whatever_goes_wrong_heat_finds_air_and_the_bios_gets_its_fans_back(int firstSeed)
        {
            // Set this to try other laptops than usual.
            int others = int.Parse(Environment.GetEnvironmentVariable("OTHER_LAPTOPS") ?? "0");
            var problems = new List<string>();
            double hours = 0;
            long calls = 0, events = 0;
            int mostLines = 0;
            string replay = Environment.GetEnvironmentVariable("REPLAY_LAPTOP"); // the number in a message, to see every second of it
            int only = replay != null ? int.Parse(replay) - firstSeed : -1;
            if (replay != null && (only < 0 || only >= Laptops))
                return;
            Parallel.For(replay != null ? only : 0, replay != null ? only + 1 : Laptops, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 4) }, n =>
            {
                var s = Make(firstSeed + others + n);
                if (replay != null)
                {
                    int told = 0, wrote = 0;
                    s.Tell = what =>
                    {
                        _output.WriteLine("REPLAY " + (int)s.Sim.Time + " " + (what == "" ? "" : "** " + what + " ") + "cpu " + s.Cpu + " part " + s.Part + " ask " + (s.Asked?.ToString() ?? "-") + " rpm " + string.Join("/", Enumerable.Range(0, s.Fans).Select(f => (int)s.Sim.Rpm(f))) +
                            (s.Sim.BiosInControl ? " BIOS" : " manual") + (s.Out ? " OUT" : "") + " | " + string.Join(" ", s.Sim.Writes.Skip(wrote)) + string.Concat(s.Desk.Lines.Skip(told).Select(l => "\nREPLAY      log: " + l)));
                        told = s.Desk.Lines.Count;
                        wrote = s.Sim.Writes.Count;
                    };
                }
                using (s.Desk)
                {
                    try
                    {
                        s.Desk.Start();
                        if (s.Scans)
                            Run(s, 700);
                        for (int round = 0; round < 6; round++)
                        {
                            for (int i = s.Random.Next(1, 4); i > 0; i--)
                            {
                                Something(s);
                                s.Tell?.Invoke(s.Events.Last());
                                int seconds = s.Random.Next(40);
                                Run(s, seconds);
                                s.Events.Add("+" + seconds);
                            }
                            s.OutUntil = Math.Min(s.OutUntil, s.Sim.Time);
                            int callsBefore = s.Sim.Calls, writesBefore = s.Sim.Writes.Count;
                            double timeBefore = s.Sim.Time;
                            Run(s, 300);
                            s.Events.Add("+300");
                            double passed = s.Sim.Time - timeBefore;
                            if ((s.Sim.Calls - callsBefore) * s.Sim.CallSeconds > 0.35 * passed)
                                s.Problem("the laptop stands still " + (int)(100 * (s.Sim.Calls - callsBefore) * s.Sim.CallSeconds / passed) + " % of the time");
                            if (s.Desk.Lines.Count < 100000 && (s.Sim.Calls - callsBefore) / passed > 40)
                                s.Problem((int)((s.Sim.Calls - callsBefore) / passed) + " calls a second");
                            if ((s.Sim.Writes.Count - writesBefore) / passed > 4)
                                s.Problem((int)((s.Sim.Writes.Count - writesBefore) / passed) + " writes a second");
                            // The BIOS may be having its turn at blowing harder just now, or the fans may be on their way up again.
                            if (!s.Sim.BiosInControl && !s.AllOut())
                                Run(s, 15);
                            Check(s);
                        }
                        int restarts = 1 + s.DashboardsEnded + s.Events.Count(e => e == "restart" || e == "crash");
                        if (s.Desk.Lines.Count > 12 * restarts + 40)
                            s.Problem(s.Desk.Lines.Count + " log lines in " + (s.Sim.Time / 3600).ToString("0.0") + " h with " + restarts + " starts");
                        s.Desk.Close();
                    }
                    catch (Exception ex) { s.Problem("threw " + ex); }
                    lock (problems)
                    {
                        problems.AddRange(s.Problems);
                        hours += s.Sim.Time / 3600;
                        calls += s.Sim.Calls;
                        events += s.Events.Count(e => e[0] != '+');
                        mostLines = Math.Max(mostLines, s.Desk.Lines.Count);
                    }
                }
            });
            _output.WriteLine("TROUBLE " + Laptops + " laptops, " + hours.ToString("0") + " hours, " + events + " events, " + (calls / hours / 3600).ToString("0.0") + " calls a second, at most " + mostLines + " log lines, " + problems.Count + " problems");
            Assert.True(problems.Count == 0, problems.Count + " problems, for example\n" + string.Join("\n", problems.GroupBy(p => p.Substring(p.IndexOf("): ") + 3).Split(',')[0]).OrderByDescending(g => g.Count()).SelectMany(g => new[] { "== " + g.Count() + "x " + g.Key }.Concat(g.Take(3)))));
        }
    }
}
