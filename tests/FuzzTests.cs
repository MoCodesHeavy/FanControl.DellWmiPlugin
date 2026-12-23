using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    public class FuzzTests
    {
        /// <summary>
        /// Random requests, heat and BIOS takebacks, optionally with one in five writes failing. Once things calm
        /// down, every fan has to be where the plan says. The seed in the message reproduces a failure.
        /// </summary>
        [Theory]
        [InlineData(OnTake.LastStage, false)]
        [InlineData(OnTake.KeepSpeed, false)]
        [InlineData(OnTake.KeepSpeedAfterAMoment, false)]
        [InlineData(OnTake.BiosCarriesOn, false)]
        [InlineData(OnTake.LastStage, true)]
        [InlineData(OnTake.KeepSpeed, true)]
        [InlineData(OnTake.KeepSpeedAfterAMoment, true)]
        [InlineData(OnTake.BiosCarriesOn, true)]
        public void Fans_end_up_where_they_should(OnTake onTake, bool faults)
        {
            for (int seed = 0; seed < 100; seed++)
            {
                var random = new Random(seed);
                double cpu = 60;
                var sim = new SimLaptop { OnTake = onTake, Cpu = t => cpu };
                var scan = new ScanRig(sim).Finish();
                sim.BiosStage = 9; // tells BIOS control apart from every stage
                bool faulty = false;
                double rescued = double.NegativeInfinity;
                sim.Refuse = (eax, ebx) =>
                {
                    if (!faulty || !(eax == DellSmm.SetFanState || eax == sim.Switch.On || eax == sim.Switch.Off))
                        return false;
                    int dice = random.Next(10);
                    return dice == 0 ? throw new InvalidOperationException("WMI went away") : dice == 1;
                };
                var hw = new FanHardware(sim, sim.Switch);
                var control = new FanController(hw, scan, s => { });
                var events = new List<string>();
                void Try(Action action) { try { action(); } catch (InvalidOperationException) { } }
                void Run(int seconds)
                {
                    events.Add("+" + seconds);
                    for (int i = 0; i < seconds; i++)
                    {
                        sim.Step(1);
                        Try(() => { hw.Poll(); control.Tick(sim.Time); });
                        if (control.Rescuing)
                            rescued = sim.Time;
                    }
                }

                for (int round = 0; round < 12; round++)
                {
                    faulty = faults;
                    for (int n = random.Next(1, 6); n > 0; n--)
                    {
                        int what = random.Next(6);
                        if (what == 0)
                            sim.BiosInControl = true;
                        else if (what == 1)
                            cpu = cpu > 90 ? 60 : 96;
                        else
                        {
                            var fan = hw.Fans[random.Next(2)];
                            float? percent = random.Next(4) == 0 ? (float?)null : random.Next(101);
                            control.Request(fan, percent);
                            events.Add("fan" + fan.Index + "=" + percent);
                            if (random.Next(2) == 0)
                                Try(() => control.Apply(sim.Time));
                        }
                        if (what < 2)
                            events.Add(what == 0 ? "bios" : "cpu=" + cpu);
                        Run(random.Next(25));
                    }
                    faulty = false;
                    Run(120);
                    if (sim.Time - rescued < 15)
                        Run(20); // the BIOS has just been asked whether it can do better

                    string context = "seed " + seed + ": " + string.Join(" ", events.Skip(Math.Max(0, events.Count - 14)));
                    var asked = hw.Fans.Select(control.RequestedFor).ToList();
                    if (asked.All(p => p == null))
                    {
                        Assert.True(sim.BiosInControl, context);
                        continue;
                    }
                    foreach (var fan in hw.Fans)
                    {
                        var plan = control.PlanFor(fan);
                        float? own = asked[fan.Index];
                        var level = cpu > 90 ? plan.Top : plan.Pick(own ?? asked.Max(p => p ?? 0));
                        if (own == null && level.Stage == 0)
                            level = plan.Levels[1];
                        double rpm = sim.Rpm(fan.Index);
                        bool there = level.Held
                            ? BetweenScan.InGap((float)rpm, level.LowRpm, level.HighRpm) || Math.Abs(rpm - level.HighRpm) < 100
                            : Math.Abs(rpm - level.Rpm) < 100;
                        Assert.True(there, "fan" + fan.Index + " at " + rpm + " instead of " + level.Rpm + ", " + context);
                    }
                }
            }
        }
    }
}
