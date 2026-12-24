using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// Hundreds of made-up Dells, each with its own fans and BIOS. Whatever the scan promises on one of them has to come
    /// true, and no combination may leave the fans in a bad place. The seed in the message reproduces a failure.
    /// </summary>
    public class FleetTests
    {
        private const int Laptops = 400;
        private readonly ITestOutputHelper _output;
        public FleetTests(ITestOutputHelper output) { _output = output; }

        private static SimLaptop Make(Random random)
        {
            T Any<T>(params T[] options) => options[random.Next(options.Length)];
            double Between(double low, double high) => low + random.NextDouble() * (high - low);

            var listed = new List<int> { 0 };
            for (int stages = Any(2, 2, 2, 3, 3, 4), s = 0; s < stages; s++)
                listed.Add(s == 0 ? random.Next(17, 30) * 100 : listed[s] + random.Next(5, 26) * 100);
            if (Any(true, false))
                listed.Add(listed.Last()); // many models list the top stage twice
            bool slow = random.Next(5) > 0;
            double up = slow ? Between(70, 260) : Between(260, 1500);
            var sim = new SimLaptop(Any(1, 1, 2, 2, 2, 3, 4))
            {
                Listed = listed.ToArray(),
                OnTake = Any(OnTake.LastStage, OnTake.KeepSpeed, OnTake.KeepSpeedAfterAMoment, OnTake.BiosCarriesOn),
                HandBackStage = random.Next(4) == 0 ? 3 : (int?)null,
                SpinUp = up,
                SpinDown = up * Between(0.5, 1.1),
                ApproachUp = slow ? Between(0.1, 0.3) : double.PositiveInfinity,
                ApproachDown = slow ? Between(0.06, 0.25) : double.PositiveInfinity,
                Lag = Between(0, 4),
                RefreshSeconds = Any(0, 0, 2, 3),
                Units = Any(1, 1, 1, 30),
            };
            double bios = Any(0, 1985, 2600, 3200, 4400);
            sim.BiosTarget = t => bios;
            if (random.Next(3) == 0)
                sim.Real = sim.Listed.Select(rpm => (int)(rpm * 0.93)).ToArray(); // worn or dusty
            return sim;
        }

        [Fact]
        public void Every_dell_gets_what_the_scan_promises()
        {
            int smooth = 0, wide = 0, tried = 0, uneven = 0, longest = 0;
            var problems = new List<string>();
            for (int seed = 0; seed < Laptops; seed++)
            {
                var random = new Random(seed);
                var sim = Make(random);
                double cpu = 55;
                sim.Cpu = t => cpu;
                string laptop = "laptop " + seed + " (" + string.Join("/", sim.Real ?? sim.Listed) + ", up " + sim.SpinUp.ToString("0") + ", lag " + sim.Lag.ToString("0.0") + ", refresh " + sim.RefreshSeconds + ", unit " + sim.Units + ", " + sim.OnTake + ")";

                var rig = new ScanRig(sim, smooth: true);
                rig.RunUntil(() => rig.Scanner.State == ScanState.Finished, 1500);
                var scan = ScanText.Parse(ScanText.Write(rig.Finish())); // as after a restart
                ReportHtml.Write(scan);
                longest = Math.Max(longest, scan.Trace.Last().Second);
                wide += scan.Fans.Any(f => f.Glides.Count > 0) ? 1 : 0;
                sim.Writes.Clear();

                var log = new List<string>();
                var hw = new FanHardware(sim, sim.Switch);
                var control = new FanController(hw, scan, log.Add);
                var levels = hw.Fans.SelectMany(f => control.PlanFor(f).Levels.Where(l => l.Smooth).Select(l => (Fan: f, Level: l))).ToList();
                smooth += levels.Count > 0 ? 1 : 0;
                void Run(int seconds, Action each = null)
                {
                    for (int i = 0; i < seconds; i++)
                    {
                        sim.Step(1);
                        hw.Poll();
                        control.Tick(sim.Time);
                        each?.Invoke();
                    }
                }

                foreach (var (fan, level) in levels)
                {
                    var plan = control.PlanFor(fan);
                    float percent = (float)(plan.Limits[plan.Levels.ToList().IndexOf(level) - 1] + 1 + random.NextDouble() * ((level.MaxRpm - level.MinRpm) / plan.Top.Rpm * 100 - 2));
                    float aim = plan.AimFor(percent, level);
                    tried++;
                    foreach (var f in hw.Fans)
                        control.Request(f, f == fan ? percent : 100);
                    Run(240); // the slowest need minutes to come down from their top speed
                    int writes = sim.Writes.Count(w => w.StartsWith("fan" + fan.Index));
                    var speeds = new List<double>();
                    Run(200, () => speeds.Add(sim.Rpm(fan.Index)));
                    writes = sim.Writes.Count(w => w.StartsWith("fan" + fan.Index)) - writes;
                    if (Math.Abs(speeds.Average() - aim) > 0.06 * aim)
                        problems.Add(laptop + ": aimed " + aim.ToString("0") + ", average " + speeds.Average().ToString("0"));
                    double swing = (speeds.Max() - speeds.Min()) / aim;
                    if (swing > 0.25)
                        uneven++;
                    if (swing > 0.4)
                        problems.Add(laptop + ": aimed " + aim.ToString("0") + ", ran from " + speeds.Min().ToString("0") + " to " + speeds.Max().ToString("0"));
                    if (writes > 134)
                        problems.Add(laptop + ": " + writes + " stages sent in 200 s");
                }
                if (levels.Count > 0 && log.Count > 0)
                    problems.Add(laptop + ": " + log[0]);

                // Heat has to win from wherever the fans are.
                foreach (var f in hw.Fans)
                    control.Request(f, random.Next(101));
                Run(random.Next(40));
                cpu = 96;
                Run(90);
                if (control.Rescuing)
                    Run(90); // the BIOS is just being asked whether it can do better
                foreach (var f in hw.Fans)
                    if (sim.Rpm(f.Index) < 0.95 * Math.Min(control.PlanFor(f).Top.Rpm, (sim.Real ?? sim.Listed)[control.PlanFor(f).Top.Stage]))
                        problems.Add(laptop + ": hot, but fan " + f.Index + " at " + sim.Rpm(f.Index).ToString("0"));

                control.Release();
                if (!sim.BiosInControl)
                    problems.Add(laptop + ": BIOS did not get its fans back");
            }
            _output.WriteLine("SUMMARY " + Laptops + " laptops, " + wide + " with a wide gap between stages, " + smooth + " of them got smooth speeds, " + tried + " speeds tried, " + uneven + " uneven, longest scan " + longest + " s, " + problems.Count + " problems");
            Assert.True(uneven <= 0.01 * tried, uneven + " of " + tried + " speeds are uneven");
            Assert.True(problems.Count == 0, problems.Count + " problems, for example\n" + string.Join("\n", problems.Take(20)));
        }
    }
}
