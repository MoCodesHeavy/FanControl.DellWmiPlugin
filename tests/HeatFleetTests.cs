using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// The autopilot on made-up laptops that have little in common: thin and heavy ones, good and poor heatsinks, cold and
    /// hot rooms. It knows none of that beforehand. The seed in the message reproduces a failure.
    /// </summary>
    public class HeatFleetTests
    {
        private readonly ITestOutputHelper _output;
        public HeatFleetTests(ITestOutputHelper output) { _output = output; }

        private sealed class Laptop
        {
            public Desk Desk;
            public double Idle, Steady, Burst;
            public string Name;
            /// <summary>Where it ends up at its steady work with the fans at full speed: nobody can do better.</summary>
            public double AtBest;
        }

        private static Laptop Make(int seed)
        {
            var random = new Random(seed);
            double Between(double low, double high) => low + random.NextDouble() * (high - low);
            var heat = new SimHeat
            {
                Capacity = Between(50, 400),
                Still = Between(0.12, 0.7),
                Air = Between(0.7, 4),
                Bend = Between(0.8, 2.6),
                Room = Between(14, 36),
                Rise = Between(0.3, 1.8),
                Delay = Between(4, 35),
            };
            int low = random.Next(17, 30) * 100, high = low + random.Next(8, 28) * 100;
            var sim = new SimLaptop(random.Next(1, 3)) { Listed = new[] { 0, low, high } };
            if (random.Next(4) > 0)
                sim.Sluggish();
            var desk = new Desk(sim) { Heat = heat };
            // Work that gets it to a temperature a maker would have allowed.
            double perWatt = 1 / (heat.Still + heat.Air) + heat.Rise, steady = (Between(50, 74) - heat.Room) / perWatt;
            heat.Sink = heat.Room + 5;
            heat.Chip = 5;
            return new Laptop
            {
                Desk = desk,
                Steady = steady,
                Idle = steady * Between(0.1, 0.3),
                Burst = steady * Between(1.1, 1.6),
                AtBest = heat.Room + steady * perWatt,
                Name = "laptop " + seed + " (" + low + "/" + high + " RPM, " + heat.Capacity.ToString("0") + " J/K, " + (heat.Still + heat.Air).ToString("0.0") + " W/K, room " + heat.Room.ToString("0") + ", chip " + heat.Rise.ToString("0.0") + " K/W, " + steady.ToString("0") + " W)",
            };
        }

        [Theory]
        [InlineData("Quiet", 80, 0)]
        [InlineData("Balanced", 70, 1000)]
        [InlineData("Cool", 60, 2000)]
        [InlineData("Ultra", 50, 3000)]
        public void Autopilot_copes_with_laptops_it_has_never_seen(string pilot, double target, int firstSeed)
        {
            const int laptops = 50;
            var problems = new List<string>();
            var errors = new List<double>();
            int trusted = 0, quieter = 0;
            double hottest = 0;
            for (int seed = firstSeed; seed < firstSeed + laptops; seed++)
            {
                var l = Make(seed);
                using (var d = l.Desk)
                {
                    File.WriteAllText(Path.Combine(d.Folder, "DellWmi.scan.interrupted"), "Stage 1"); // the listed speeds are true here
                    d.Start();
                    var random = new Random(seed);
                    var watts = new double[5400];
                    for (int i = 0; i < watts.Length; i++)
                        watts[i] = i >= 3600 ? l.Steady : l.Idle;
                    for (int i = 60; i < 3400; i += random.Next(40, 240))
                        for (int k = 0, length = random.Next(3, 60); k < length; k++)
                            watts[i + k] = l.Burst;
                    for (int i = 0; i < watts.Length; i++)
                        watts[i] *= 0.95 + 0.1 * random.NextDouble();
                    // The same work with the fans at full speed all the time: nobody can do better.
                    var twin = new SimHeat { Capacity = d.Heat.Capacity, Still = d.Heat.Still, Air = d.Heat.Air, Bend = d.Heat.Bend, Room = d.Heat.Room, Rise = d.Heat.Rise, Delay = d.Heat.Delay, Sink = d.Heat.Sink, Chip = d.Heat.Chip };
                    var loud = watts.Select(w => { twin.Step(w, 1, 1); return twin.Temp; }).ToList();
                    d.Run(watts.Length, i => watts[i], () => d.Sensor("Dell Autopilot " + pilot + " (fan %)").Value);

                    var model = HeatModel.Parse(null);
                    d.Close();
                    foreach (string line in File.ReadAllLines(Path.Combine(d.Folder, "DellWmi.heat.txt")).Where(x => x.StartsWith("learned: ")))
                        model = HeatModel.Parse(line.Substring(9));
                    trusted += model.Trusted ? 1 : 0;
                    errors.Add(model.Error);

                    double end = d.Temps.Skip(4800).Average(), allowed = Math.Max(target, l.AtBest) + 3;
                    hottest = Math.Max(hottest, d.Temps.Max());
                    quieter += d.Rpms.Average() < 0.7 * d.TopRpm ? 1 : 0;
                    if (end > allowed)
                        problems.Add(l.Name + ": steady work at " + end.ToString("0.0") + " C, possible is " + l.AtBest.ToString("0.0"));
                    // One mode's bursts may go over its target, but never near the point where the chip protects itself.
                    // Ultra has to stay close to what a fan at full speed all the time would do.
                    if (d.Temps.Max() > (pilot == "Ultra" ? Math.Max(target + 10, loud.Max() + 4) : Math.Max(target + 16, loud.Max() + 10)))
                    {
                        int at = d.Temps.IndexOf(d.Temps.Max());
                        problems.Add(l.Name + ": reached " + d.Temps.Max().ToString("0") + " C after " + at + " s, at full speed " + loud[at].ToString("0") + ", most " + loud.Max().ToString("0") + "; " + watts[at].ToString("0") + " W, idle " + l.Idle.ToString("0") +
                            "; before: " + string.Join(" ", Enumerable.Range(-8, 9).Select(k => Math.Max(0, at + 5 * k)).Select(k => d.Temps[k].ToString("0") + "/" + d.Rpms[k].ToString("0") + "/" + d.Asked[k])));
                    }
                    if (d.Swings() > 5400 / 45)
                        problems.Add(l.Name + ": " + d.Swings() + " swings in 90 minutes");
                    if (d.Lines.Any(x => x.Contains("failed")))
                        problems.Add(l.Name + ": " + d.Lines.First(x => x.Contains("failed")));
                }
            }
            errors.Sort();
            _output.WriteLine("HEATFLEET " + pilot + ": " + laptops + " laptops, " + trusted + " forecasts trusted, typically off by " + errors[laptops / 2].ToString("0.0") + " C, worst " + errors.Last().ToString("0.0") +
                ", hottest " + hottest.ToString("0") + " C, " + quieter + " ran below 70% on average, " + problems.Count + " problems");
            Assert.True(problems.Count == 0, problems.Count + " problems, for example\n" + string.Join("\n", problems.Take(12)));
            Assert.True(trusted > 0.9 * laptops, "only " + trusted + " trusted");
        }

        [Theory]
        [InlineData(5000)]
        [InlineData(5100)]
        [InlineData(5200)]
        public void Dust_is_noticed_on_most_laptops_and_never_where_there_is_none(int firstSeed)
        {
            const int laptops = 8, clean = 22, dusty = 22;
            int early = 0, compared = 0, noticed = 0;
            for (int seed = firstSeed; seed < firstSeed + laptops; seed++)
            {
                var l = Make(seed);
                using (var d = l.Desk)
                {
                    File.WriteAllText(Path.Combine(d.Folder, "DellWmi.scan.interrupted"), "Stage 1");
                    var random = new Random(seed);
                    double room = d.Heat.Room;
                    for (int day = 0; day < clean + dusty; day++)
                    {
                        d.Heat.Clean = day < clean ? 1 : 0.55;
                        d.Heat.Room = room + 4 * random.NextDouble();
                        d.Heat.Sink = d.Heat.Room + 5;
                        d.Heat.Chip = 5;
                        d.Start();
                        // Every day is different: some with hardly any work, some with nothing else.
                        double share = random.NextDouble(), now = l.Idle;
                        d.Run(1800, i => now = i % 60 == 0 ? (random.NextDouble() < share ? l.Steady * (0.6 + 0.6 * random.NextDouble()) : l.Idle) : now, () => d.Sensor("Dell Autopilot Balanced (fan %)").Value);
                        d.Close();
                        d.Today = d.Today.AddDays(1);
                        if (day == clean - 1)
                        {
                            early += d.Dialogs.Count;
                            compared += CoolingHealth.Parse(File.ReadAllLines(Path.Combine(d.Folder, "DellWmi.heat.txt"))).Ratio.HasValue ? 1 : 0;
                        }
                    }
                    noticed += d.Dialogs.Count > 0 ? 1 : 0;
                }
            }
            _output.WriteLine("DUSTFLEET " + laptops + " laptops: " + early + " false alarms in " + clean + " clean days, " + compared + " could be compared by then, " + noticed + " noticed the dust within " + dusty + " days");
            Assert.Equal(0, early);
            Assert.True(noticed > laptops / 2, "only " + noticed + " noticed");
        }
    }
}