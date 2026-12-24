using System;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>The autopilot as FanControl uses it: a temperature sensor whose value is the fan percentage it wants.</summary>
    public class AutopilotTests
    {
        private readonly ITestOutputHelper _output;
        public AutopilotTests(ITestOutputHelper output) { _output = output; }

        private const string Quiet = "Dell Autopilot Quiet (fan %)", Balanced = "Dell Autopilot Balanced (fan %)", Cool = "Dell Autopilot Cool (fan %)", Ultra = "Dell Autopilot Ultra (fan %)";

        /// <summary>The curve in use on the real laptop: 34 to 60 °C, 0 to 100%.</summary>
        private static Func<float?> OwnCurve(Desk d) => () => Math.Max(0, Math.Min(100, (d.Sensor("Dell CPU 1").Value.Value - 34) / 26 * 100));
        private static Func<float?> Pilot(Desk d, string name) => () => d.Sensor(name).Value;

        /// <summary>An evening: reading with short bursts, light work, half an hour of steady work, ten minutes of everything it has.</summary>
        private static Func<int, double> Evening(int seed)
        {
            var random = new Random(seed);
            var watts = new double[9000];
            for (int i = 0; i < watts.Length; i++)
                watts[i] = 7 + random.NextDouble() * 1.5;
            for (int i = 0; i < 6000; i += random.Next(60, 200))
                for (int k = 0, length = random.Next(4, 20), strong = random.Next(18, 40); k < length && i + k < 6000; k++)
                    watts[i + k] = strong;
            for (int i = 2700; i < 4200; i++)
                watts[i] = Math.Max(watts[i], 12 + random.NextDouble() * 3);
            for (int i = 6000; i < 7800; i++)
                watts[i] = 21 + random.NextDouble() * 5;
            for (int i = 7800; i < 8400; i++)
                watts[i] = 33 + random.NextDouble() * 4;
            return t => watts[t % watts.Length];
        }

        private static void Learn(Desk d)
        {
            d.Run(1800, Evening(99), OwnCurve(d));
            d.Forget();
        }

        [Theory]
        [InlineData("latitude-5540-steps.csv", 1.2)]
        [InlineData("latitude-5540-fan-speeds.csv", 1.2)]
        [InlineData("latitude-5540-autopilot.csv", 2)] // the simulation was fitted to the other two only
        public void Simulated_heat_is_that_of_the_real_laptop(string file, double limit)
        {
            var rec = HeatRecording.Load(file, 4000);
            // Where the heat was at the start is not in the recording, so the best start counts.
            double best = Enumerable.Range(0, 30).Min(chip =>
            {
                var heat = new SimHeat { Chip = chip, Sink = rec.Points[0].Temp - chip };
                double sum = 0;
                foreach (var p in rec.Points)
                {
                    sum += Math.Pow(heat.Temp - p.Temp, 2);
                    heat.Step(p.Watts, p.Air, 1);
                }
                return Math.Sqrt(sum / rec.Points.Count);
            });
            _output.WriteLine("SIM " + file + ": typically off by " + best.ToString("0.00") + " C");
            Assert.True(best < limit, "off by " + best);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Evening_is_quieter_than_with_a_curve_and_never_too_hot(bool smooth)
        {
            double Average(string name, out Desk desk)
            {
                desk = new Desk(smooth);
                desk.Start();
                Learn(desk);
                desk.Run(9000, Evening(1), name == null ? OwnCurve(desk) : Pilot(desk, name));
                double usual = desk.Rpms.Take(6000).Average();
                _output.WriteLine("EVENING " + (smooth ? "smooth " : "stages ") + (name ?? "own curve") + ": first part " + usual.ToString("0") + " RPM, off " + (100.0 * desk.Rpms.Take(6000).Count(r => r < 300) / 6000).ToString("0") +
                    "%, starts " + desk.Starts(6000) + ", hottest " + desk.Temps.Take(6000).Max().ToString("0") + " C, over 88 for " + desk.Temps.Take(6000).Count(t => t > 88) + " s | steady work " + desk.Rpms.Skip(6600).Take(1200).Average().ToString("0") + " RPM at " + desk.Temps.Skip(6600).Take(1200).Average().ToString("0.0") +
                    " C | hottest of all " + desk.Temps.Max().ToString("0.0") + " | swings " + desk.Swings() + " | " + string.Join(" / ", desk.Lines.Skip(2).Take(3)));
                return usual;
            }
            Desk own, quiet, balanced, cool;
            double curve = Average(null, out own);
            using (own)
            {
                double a = Average(Quiet, out quiet), b = Average(Balanced, out balanced), c = Average(Cool, out cool);
                using (quiet)
                using (balanced)
                using (cool)
                {
                    Assert.True(a < 0.5 * curve, "quiet: " + a + " against " + curve);
                    Assert.True(b < 0.8 * curve, "balanced: " + b + " against " + curve);
                    Assert.True(a <= b && b <= c, a + " " + b + " " + c);
                    // With the fan off, a strong burst gets the chip hot for a few seconds. That is what the user chose.
                    Assert.True(quiet.Temps.Take(6000).Max() < 93, "short bursts reached " + quiet.Temps.Take(6000).Max());
                    Assert.True(quiet.Temps.Take(6000).Count(t => t > 88) < 60, "over 88 C for " + quiet.Temps.Take(6000).Count(t => t > 88) + " s");
                    Assert.True(balanced.Temps.Take(6000).Max() < 85, "short bursts reached " + balanced.Temps.Take(6000).Max());
                    Assert.True(quiet.Temps.Max() < 94, "reached " + quiet.Temps.Max());
                    // Steady work that the fan can handle is held at the target, not above and not needlessly cool.
                    // Without speeds in between, the next faster one may cool more than needed.
                    Assert.InRange(quiet.Temps.Skip(6600).Take(1200).Average(), smooth ? 74 : 65, 81.5);
                    foreach (var d in new[] { quiet, balanced, cool })
                        Assert.True(d.Swings() <= own.Swings(), d.Swings() + " swings against " + own.Swings());
                }
            }
        }

        /// <summary>
        /// FanControl shows every value as °C, so without a hint in the name a wish for no air looks like a broken
        /// thermometer at 1 °C. The ids are in the users' saved curves and must stay as they are.
        /// </summary>
        [Fact]
        public void Names_say_that_the_value_is_a_fan_percentage()
        {
            using (var d = new Desk())
            {
                d.Start();
                var pilots = d.TempSensors.Where(s => s.Id.StartsWith("DellWmi/Autopilot")).ToList();
                Assert.Equal(new[] { "DellWmi/AutopilotQuiet", "DellWmi/AutopilotBalanced", "DellWmi/AutopilotCool", "DellWmi/AutopilotUltra" }, pilots.Select(s => s.Id));
                Assert.Equal(new[] { Quiet, Balanced, Cool, Ultra }, pilots.Select(s => s.Name));

                // At rest on a cool laptop: three of them want no air, Ultra wants the slowest speed the fan has.
                Learn(d);
                d.Run(1200, t => 7, Pilot(d, Ultra));
                Assert.Equal(1, d.Sensor(Quiet).Value);
                Assert.Equal(1, d.Sensor(Balanced).Value);
                Assert.InRange(d.Sensor(Ultra).Value.Value, 50, 70);
                Assert.InRange(d.Rpms.Last(), 2300, 2700);
            }
        }

        /// <summary>For those who want it cool and don't mind the noise.</summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void Ultra_keeps_it_cooler_than_anything_else_and_reacts_at_once(bool smooth, bool meter)
        {
            Desk Spend(Func<Desk, Func<float?>> curve)
            {
                var d = new Desk(smooth) { HasMeter = meter };
                d.Start();
                Learn(d);
                d.Run(9000, Evening(1), curve(d));
                return d;
            }
            using (var own = Spend(OwnCurve))
            using (var cool = Spend(d => Pilot(d, Cool)))
            using (var ultra = Spend(d => Pilot(d, Ultra)))
            {
                foreach (var (name, d) in new[] { ("own curve", own), ("cool", cool), ("ultra", ultra) })
                    _output.WriteLine("ULTRA " + (smooth ? "smooth " : "stages ") + (meter ? "" : "no meter ") + name + ": " + d.Rpms.Take(6000).Average().ToString("0") + " RPM, average " + d.Temps.Take(6000).Average().ToString("0.0") +
                        " C, hottest " + d.Temps.Take(6000).Max().ToString("0") + " C, slowest " + d.Rpms.Skip(60).Min().ToString("0") + ", full " + (100.0 * d.Rpms.Take(6000).Count(x => x > 3800) / 6000).ToString("0") + "%, swings " + d.Swings());
                Assert.True(ultra.Temps.Take(6000).Average() < own.Temps.Take(6000).Average() - 1, "average " + ultra.Temps.Take(6000).Average() + " against " + own.Temps.Take(6000).Average());
                Assert.True(ultra.Temps.Take(6000).Average() < cool.Temps.Take(6000).Average(), "average " + ultra.Temps.Take(6000).Average() + " against " + cool.Temps.Take(6000).Average());
                Assert.True(ultra.Temps.Take(6000).Max() < own.Temps.Take(6000).Max(), "hottest " + ultra.Temps.Take(6000).Max() + " against " + own.Temps.Take(6000).Max());
                Assert.True(ultra.Rpms.Skip(60).Min() > 2300, "slowed down to " + ultra.Rpms.Skip(60).Min());

                // Left alone, it calms down. It is a fast fan, not a fan stuck at full speed.
                ultra.Run(900, t => 7, Pilot(ultra, Ultra));
                Assert.InRange(ultra.Rpms.Last(), 2300, 2700);
                ultra.Forget();
                ultra.Run(30, t => 30, Pilot(ultra, Ultra));
                int full = ultra.Asked.FindIndex(a => a >= 100);
                _output.WriteLine("ULTRA asks for full speed after " + full + " s of work");
                Assert.InRange(full, 0, 10);
            }
        }

        [Fact]
        public void Short_burst_needs_no_fan_but_lasting_work_gets_it_before_it_is_hot()
        {
            using (var d = new Desk())
            {
                d.Start();
                Learn(d);
                d.Run(900, t => 7, Pilot(d, Quiet));
                d.Forget();
                d.Run(120, t => t < 7 ? 32 : 7, Pilot(d, Quiet));
                Assert.True(d.Rpms.Max() < 1, "at " + d.Rpms.Max());

                d.Forget();
                d.Run(400, t => 24, Pilot(d, Quiet));
                int started = d.Rpms.FindIndex(r => r > 500);
                _output.WriteLine("LASTING fan starts after " + started + " s at " + d.Temps[started].ToString("0") + " C, hottest " + d.Temps.Max().ToString("0"));
                Assert.InRange(d.Temps[started], 50, 78);
                Assert.True(d.Temps.Max() < 83.5, "reached " + d.Temps.Max());
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Works_without_a_power_meter_from_the_temperature_alone(bool smooth)
        {
            using (var d = new Desk(smooth) { HasMeter = false })
            {
                d.Start();
                Assert.False(d.Has("Dell CPU Power (W)"));
                Assert.False(d.Has("Dell Heat Forecast"));
                d.Run(9000, Evening(1), Pilot(d, Balanced));
                _output.WriteLine("NO METER " + (smooth ? "smooth" : "stages") + ": first part " + d.Rpms.Take(6000).Average().ToString("0") + " RPM, steady work at " + d.Temps.Skip(6600).Take(1200).Average().ToString("0.0") + " C, hottest " + d.Temps.Max().ToString("0") + ", swings " + d.Swings());
                Assert.True(d.Temps.Take(7800).Max() < 82, "reached " + d.Temps.Take(7800).Max());
                Assert.True(d.Temps.Max() < 94, "reached " + d.Temps.Max());
                Assert.False(File.Exists(Path.Combine(d.Folder, "DellWmi.heat.txt")));
            }
        }

        [Fact]
        public void Meter_that_stops_working_is_got_over()
        {
            using (var d = new Desk())
            {
                d.Start();
                Learn(d);
                d.Run(600, t => 24, Pilot(d, Balanced));
                d.MeterBroken = true;
                d.Forget();
                d.Run(900, t => 24, Pilot(d, Balanced));
                Assert.True(d.Temps.Max() < 80, "reached " + d.Temps.Max());
                Assert.Null(d.Sensor("Dell CPU Power (W)").Value);
            }
        }

        [Fact]
        public void Temperature_that_cannot_be_read_means_full_speed()
        {
            using (var d = new Desk())
            {
                d.Start();
                Learn(d);
                d.Run(300, t => 7, Pilot(d, Quiet));
                d.Sim.Refuse = (eax, ebx) => eax == DellSmm.GetTemp;
                d.Run(60, t => 7, Pilot(d, Quiet));
                Assert.True(d.Sim.Rpm(0) > 3800, "at " + d.Sim.Rpm(0));
            }
        }

        [Fact]
        public void Laptop_that_cools_far_worse_than_learned_is_still_kept_from_overheating()
        {
            using (var d = new Desk())
            {
                d.Start();
                Learn(d);
                d.Run(300, t => 15, Pilot(d, Quiet));
                d.Heat.Clean = 0.5; // put down on a pillow
                d.Forget();
                d.Run(1800, t => 18, Pilot(d, Quiet));
                _output.WriteLine("PILLOW hottest " + d.Temps.Max().ToString("0.0") + ", ends at " + d.Temps.Last().ToString("0.0") + " with " + d.Rpms.Last().ToString("0") + " RPM");
                Assert.True(d.Temps.Max() < 90, "reached " + d.Temps.Max());
                Assert.True(d.Temps.Last() < 83, "ends at " + d.Temps.Last());
            }
        }

        /// <summary>The real fan takes 36 seconds to stop from full speed, and reports a stage while it still turns.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Fan_that_takes_its_time_to_stop_is_not_mistaken_for_one_the_bios_took_back(bool smooth)
        {
            using (var d = new Desk(smooth))
            {
                d.Start();
                for (int i = 0; i < 5; i++)
                {
                    d.Run(60, t => 7, () => 100);
                    d.Run(120, t => 7, () => 0);
                    Assert.True(d.Rpms.Last() < 1, "at " + d.Rpms.Last());
                }
                Assert.DoesNotContain(d.Lines, l => l.Contains("not at its stage"));
                Assert.Single(d.Sim.Writes, w => w == "take");

                d.Sim.BiosInControl = true; // now it really did, for example after sleep
                d.Run(100, t => 7, () => 0);
                Assert.Equal(2, d.Sim.Writes.Count(w => w == "take"));
                Assert.True(d.Rpms.Last() < 1, "at " + d.Rpms.Last());
            }
        }

        [Fact]
        public void Forecast_is_ahead_of_the_temperature()
        {
            using (var d = new Desk())
            {
                d.Start();
                Learn(d);
                d.Run(600, t => 7, OwnCurve(d));
                double before = d.Heat.Temp;
                d.Run(20, t => 30, OwnCurve(d));
                float forecast = d.Sensor("Dell Heat Forecast").Value.Value;
                double now = d.Heat.Temp;
                d.Run(20, t => 30, OwnCurve(d));
                _output.WriteLine("FORECAST " + before.ToString("0") + " then " + now.ToString("0") + ", expected " + forecast.ToString("0") + ", became " + d.Heat.Temp.ToString("0"));
                Assert.InRange(forecast, now + 2, d.Heat.Temp + 3);
                Assert.Equal(30, d.Sensor("Dell CPU Power (W)").Value.Value, 0.1f);
            }
        }

        [Fact]
        public void What_it_learned_is_there_after_a_restart()
        {
            using (var d = new Desk())
            {
                d.Start();
                Learn(d);
                d.Close();
                string file = Path.Combine(d.Folder, "DellWmi.heat.txt");
                Assert.Contains("laptop: Latitude 5540", File.ReadAllText(file));
                d.Start();
                d.Run(300, t => 7, Pilot(d, Quiet));
                d.Forget();
                d.Run(12, t => 32, Pilot(d, Quiet)); // only somebody who knows the laptop sits this out
                Assert.True(d.Rpms.Max() < 1, "at " + d.Rpms.Max());

                d.Close();
                File.WriteAllText(file, "garbage");
                d.Start();
                d.Run(120, t => 7, Pilot(d, Quiet));
                Assert.DoesNotContain(d.Lines, l => l.Contains("failed"));
            }
        }

        // ---- cooling record ------------------------------------------------------

        /// <summary>Forty minutes of use a day, in a room that gets warmer over the weeks.</summary>
        private static void Days(Desk d, int days, Func<int, double> clean, Func<int, double> room)
        {
            for (int day = 0; day < days; day++)
            {
                d.Heat.Clean = clean(day);
                d.Heat.Room = room(day);
                d.Heat.Sink = d.Heat.Room + 5;
                d.Heat.Chip = 5;
                d.Start();
                var evening = Evening(day);
                d.Run(2400, t => evening(t + 4800), Pilot(d, Balanced));
                d.Close();
                d.Today = d.Today.AddDays(1);
            }
        }

        [Fact]
        public void Dust_is_noticed_once_and_cleaning_too()
        {
            using (var d = new Desk())
            {
                Days(d, 15, day => 1, day => 21);
                Assert.Empty(d.Dialogs);
                Days(d, 25, day => Math.Max(0.55, 1 - 0.03 * day), day => 21);
                _output.WriteLine("DUST " + string.Join(" ", File.ReadAllLines(Path.Combine(d.Folder, "DellWmi.heat.txt")).Where(l => l.StartsWith("day")).Select(l => l.Split(' ')[2])));
                Assert.Contains("cools worse than it used to", Assert.Single(d.Dialogs));
                
                Days(d, 15, day => 1, day => 21);
                Days(d, 15, day => 0.55, day => 21);
                _output.WriteLine("DUST again " + string.Join(" ", File.ReadAllLines(Path.Combine(d.Folder, "DellWmi.heat.txt")).Where(l => l.StartsWith("day")).Reverse().Take(30).Reverse().Select(l => l.Split(' ')[2])));
                Assert.Equal(2, d.Dialogs.Count);
            }
        }

        [Fact]
        public void Summer_is_not_dust()
        {
            using (var d = new Desk())
            {
                Days(d, 45, day => 1, day => 18 + day / 3.0);
                _output.WriteLine("SUMMER " + string.Join(" ", File.ReadAllLines(Path.Combine(d.Folder, "DellWmi.heat.txt")).Where(l => l.StartsWith("day")).Select(l => l.Split(' ')[2])));
                Assert.Empty(d.Dialogs);
            }
        }
    }
}
