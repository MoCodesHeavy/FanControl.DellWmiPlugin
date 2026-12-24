using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>Second by second: processor power, fan speed as a share of its fastest, and the temperature the BIOS reports.</summary>
    internal sealed class HeatRecording
    {
        public readonly List<(double At, float Watts, float Air, float Temp)> Points = new List<(double, float, float, float)>();

        public static HeatRecording Load(string file, float topRpm)
        {
            var r = new HeatRecording();
            foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "recordings", file)).Where(l => l.Length > 0 && char.IsDigit(l[0])))
            {
                var c = line.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                r.Points.Add((c[0], c[1], c[2] / topRpm, c[3]));
            }
            return r;
        }
    }

    public class HeatModelTests
    {
        private readonly ITestOutputHelper _output;
        public HeatModelTests(ITestOutputHelper output) { _output = output; }

        /// <summary>How far off forecasts are, given the power and air that then really came. Learns while it goes.</summary>
        private static (float Model, float Naive, float Worst) Judge(HeatModel model, HeatRecording rec, int ahead, int from)
        {
            var off = new List<float>();
            var naive = new List<float>();
            for (int i = 0; i < rec.Points.Count; i++)
            {
                var p = rec.Points[i];
                model.Learn(p.At, p.Temp, p.Watts, p.Air);
                if (i < from || i + ahead >= rec.Points.Count)
                    continue;
                var state = model.Now.Value;
                for (int k = 1; k <= ahead; k++)
                    state = model.Walk(state, rec.Points[i + k].Watts, rec.Points[i + k].Air, 1);
                off.Add(Math.Abs(state.Temp - rec.Points[i + ahead].Temp));
                naive.Add(Math.Abs(p.Temp - rec.Points[i + ahead].Temp));
            }
            return (off.Average(), naive.Average(), off.Max());
        }

        [Theory]
        [InlineData("latitude-5540-steps.csv", 30)]
        [InlineData("latitude-5540-steps.csv", 60)]
        [InlineData("latitude-5540-fan-speeds.csv", 30)]
        [InlineData("latitude-5540-fan-speeds.csv", 60)]
        [InlineData("latitude-5540-autopilot.csv", 30)]
        [InlineData("latitude-5540-autopilot.csv", 60)]
        public void Real_laptop_is_predicted_after_a_minute_of_learning(string file, int ahead)
        {
            var model = new HeatModel();
            var judged = Judge(model, HeatRecording.Load(file, 4000), ahead, 60);
            _output.WriteLine("JUDGED " + file + " " + ahead + " s ahead: off by " + judged.Model.ToString("0.00") + " C, worst " + judged.Worst.ToString("0.0") + "; assuming no change " + judged.Naive.ToString("0.00") + " | own opinion " + model.Error.ToString("0.00") + " | " + model.Write());
            Assert.True(judged.Model < (ahead > 30 ? 2.5 : 1.8), "off by " + judged.Model); // the further ahead, the harder
            Assert.True(judged.Model < 0.4 * judged.Naive, "off by " + judged.Model + ", no better than " + judged.Naive);
        }

        /// <summary>One recording after the other, as in a real evening. What it then believes has to make physical sense.</summary>
        [Fact]
        public void Works_out_the_room_and_what_the_fan_is_worth()
        {
            var model = new HeatModel();
            Judge(model, HeatRecording.Load("latitude-5540-steps.csv", 4000), 30, 60);
            var judged = Judge(model, HeatRecording.Load("latitude-5540-fan-speeds.csv", 4000), 30, 0);
            _output.WriteLine("BOTH off by " + judged.Model.ToString("0.00") + ", worst " + judged.Worst.ToString("0.0") + " | room " + model.Surroundings.ToString("0.0") + " | 24 W settles at " + model.Settles(24, 0.6f).ToString("0") + " / " + model.Settles(24, 0.8f).ToString("0") + " / " + model.Settles(24, 1).ToString("0") + " | K/W at full air " + model.DegreesPerWatt(1).ToString("0.00") + " +-" + (100 * model.DegreesPerWattDoubt(1)).ToString("0") + "% | " + model.Write());
            Assert.InRange(model.Surroundings, 17, 30);
            Assert.InRange(model.Settles(24, 1), 64, 74);
            Assert.InRange(model.Settles(24, 0.6f), 76, 88);
            Assert.True(model.Trusted);
        }
        [Fact]
        public void Learned_laptop_survives_a_restart()
        {
            var rec = HeatRecording.Load("latitude-5540-steps.csv", 4000);
            var first = new HeatModel();
            Judge(first, rec, 30, 60);
            var second = HeatModel.Parse(first.Write());
            Assert.Equal(first.Settles(20, 0.6f), second.Settles(20, 0.6f), 0.05f);
            Assert.True(second.Trusted);
        }

        [Theory]
        [InlineData("")]
        [InlineData("1 2 3")]
        [InlineData("a b c d e f g")]
        [InlineData("100 NaN 1 25 1 15 1.6 1 1 1 1 1 1 1 9 1 99")]
        [InlineData("100 1e30 1 25 1 15 1.6 1 1 1 1 1 1 1 9 1 99")]
        [InlineData("100 1 1 25 1 15 1.6 1 1 1 1 1 1 1 9 1")]
        public void Damaged_memory_starts_afresh(string text)
        {
            var model = HeatModel.Parse(text);
            Assert.False(model.Trusted);
            Assert.InRange(model.Settles(15, 0.5f), 30, 90);
        }

        [Fact]
        public void Sleep_is_not_mistaken_for_cooling()
        {
            var rec = HeatRecording.Load("latitude-5540-steps.csv", 4000);
            var model = new HeatModel();
            Judge(model, rec, 30, 60);
            float before = model.Settles(20, 0.6f);
            double at = rec.Points.Last().At;
            for (int night = 0; night < 20; night++)
            {
                for (int s = 0; s < 8; s++)
                    model.Learn(at++, 80, 30, 1);
                at += 30000;
                for (int s = 0; s < 8; s++)
                    model.Learn(at++, 25, 5, 0);
                at += 30000;
            }
            Assert.Equal(before, model.Settles(20, 0.6f), 0.01f);
        }
    }
}
