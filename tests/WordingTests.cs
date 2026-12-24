using System;
using System.Linq;
using FanControl.DellWmiPlugin.Dashboard;
using Xunit;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>What the dashboard says and remembers. How it looks is another matter.</summary>
    public class WordingTests
    {
        private static Status At(float? temp, params float[] ahead) => new Status { Temp = temp, Ahead = ahead.ToList() };
        private static Status WithFans(params float?[] rpm) => new Status { Fans = rpm.Select((r, i) => new Status.Fan { Number = i + 1, Rpm = r }).ToList() };

        [Fact]
        public void Headline_says_where_the_temperature_is_going()
        {
            Assert.Equal("57 °C and steady", Wording.Headline(At(57, 57, 57.4f, 58, 58.4f)));
            Assert.Equal("57 °C, heading for 64 °C", Wording.Headline(At(57, 59, 61, 63, 64.2f)));
            Assert.Equal("57 °C, cooling down to 51 °C", Wording.Headline(At(57, 55, 53, 52, 50.8f)));
            Assert.Equal("57 °C", Wording.Headline(At(57)));
            Assert.Equal("No temperature reading", Wording.Headline(At(null)));
        }

        [Fact]
        public void Fans_are_named_by_what_they_do()
        {
            Assert.Equal("2,360 RPM", Wording.FanSpeed(WithFans(2360)));
            Assert.Equal("Off", Wording.FanSpeed(WithFans(0)));
            Assert.Equal("Off", Wording.FanSpeed(WithFans(0, 0)));
            Assert.Equal("2,360 and 2,410 RPM", Wording.FanSpeed(WithFans(2360, 2410)));
            Assert.Equal("Off and 2,410 RPM", Wording.FanSpeed(WithFans(0, 2410)));
            Assert.Equal("900, 1,000 and 1,100 RPM", Wording.FanSpeed(WithFans(900, 1000, 1100)));
            Assert.Equal("No reading", Wording.FanSpeed(WithFans((float?)null)));
            Assert.Equal("No fan", Wording.FanSpeed(WithFans()));
        }

        [Fact]
        public void Own_curve_mentions_the_autopilot_it_follows()
        {
            Assert.Equal("The curve you set in FanControl decides.", Wording.About(Pick.Curve, null));
            Assert.Equal("The curve you set in FanControl decides. It follows Ultra.", Wording.About(Pick.Curve, Pick.Ultra));
            Assert.Contains("70 °C", Wording.About(Pick.Balanced, Pick.Ultra));
            foreach (var p in new[] { Pick.Quiet, Pick.Balanced, Pick.Cool, Pick.Ultra })
                Assert.InRange(Wording.About(p, null).Length, 20, 70); // one line
        }

        [Fact]
        public void Time_that_is_left_counts_down()
        {
            Assert.Equal("10:00", Wording.TimeLeft(600));
            Assert.Equal("0:09", Wording.TimeLeft(9));
            Assert.Equal("Full speed for another 9:41", Wording.Brief(new Status { Pick = Pick.Full, SecondsLeft = 581 }));
            Assert.Equal("Quiet for another 0:30", Wording.Brief(new Status { Pick = Pick.Quiet, SecondsLeft = 30 }));
        }

        [Fact]
        public void Cooling_is_compared_in_plain_words()
        {
            Assert.Equal("Cooling is as good as in its best week.", Wording.Cooling(new Status { CoolingWorse = 3 }));
            Assert.Equal("Cooling is as good as in its best week.", Wording.Cooling(new Status { CoolingWorse = -4 }));
            Assert.Equal("Cooling is 18% worse than in its best week.", Wording.Cooling(new Status { CoolingWorse = 18 }));
            Assert.Equal("Cooling is 40% worse than in its best week. Dust is the usual reason.", Wording.Cooling(new Status { CoolingWorse = 40 }));
            Assert.Equal("The dust check starts after 11 more days of use.", Wording.Cooling(new Status { CoolingDaysMissing = 11, Watts = 5 }));
            Assert.Equal("The dust check starts after 1 more day of use.", Wording.Cooling(new Status { CoolingDaysMissing = 1, Watts = 5 }));
            Assert.Equal("", Wording.Cooling(new Status { CoolingDaysMissing = 12 })); // no power readings, so it never will
        }

        [Fact]
        public void Tip_of_the_icon_fits_into_what_windows_allows()
        {
            var s = WithFans(2360);
            s.Temp = 57;
            s.Watts = 7.2f;
            Assert.Equal("57 °C, 7 W, 2,360 RPM", Wording.Tip(s));
            s = WithFans(12360, 12410, 12360, 12410, 12360, 12410, 12360, 12410);
            s.Temp = 100;
            s.Watts = 100;
            Assert.InRange(Wording.Tip(s).Length, 1, 63);
            Assert.Equal("Dell fans", Wording.Tip(new Status()));
        }

        [Fact]
        public void History_keeps_the_last_half_hour_and_the_totals_of_all_of_it()
        {
            var h = new History();
            for (int i = 0; i < 4000; i++)
            {
                var s = WithFans(i < 1000 ? 0 : 2400);
                s.Temp = i == 100 ? 88 : 50;
                s.Watts = 10;
                h.Add(i, s);
            }
            Assert.InRange(h.Samples.Count, History.Seconds, History.Seconds + 1);
            Assert.Equal(3999, h.Samples.Last().At);
            Assert.Equal(88, h.Hottest);
            Assert.Equal(0.25, h.ShareOff, 0.01);
            Assert.Equal(3200, h.Near(3200.4).At);
        }

        [Fact]
        public void Sleep_leaves_a_gap_and_does_not_count_as_silence()
        {
            var h = new History();
            for (int i = 0; i < 100; i++)
                h.Add(i, WithFans(0));
            for (int i = 0; i < 100; i++)
                h.Add(8000 + i, WithFans(2400));
            Assert.Equal(0.5, h.ShareOff, 0.02);
            Assert.True(h.Samples.All(s => s.At >= 8000)); // the rest is too old by now
            h.Add(8130, WithFans(2400));
            Assert.True(h.Samples.Last().AfterGap);
            Assert.False(h.Samples[5].AfterGap);
        }

        [Fact]
        public void History_that_is_empty_has_nothing_to_show()
        {
            var h = new History();
            Assert.Null(h.Near(5));
            Assert.Null(h.Hottest);
            Assert.Equal("", Wording.SoFar(h));
        }

        [Fact]
        public void Totals_are_said_once_there_is_something_to_tell()
        {
            var h = new History();
            for (int i = 0; i < 900; i++)
            {
                var s = WithFans(i < 300 ? 0 : 2400);
                s.Temp = 40 + i / 30;
                h.Add(i, s);
            }
            Assert.Equal("Since FanControl started: at most 69 °C, fan off 33% of the time.", Wording.SoFar(h));
        }

        [Fact]
        public void Fan_that_never_or_always_rests_needs_no_percentage()
        {
            foreach (float rpm in new[] { 2400f, 0f })
            {
                var h = new History();
                for (int i = 0; i < 900; i++)
                {
                    var s = WithFans(rpm);
                    s.Temp = 50;
                    h.Add(i, s);
                }
                Assert.Equal("Since FanControl started: at most 50 °C, fan " + (rpm > 0 ? "always on." : "always off."), Wording.SoFar(h));
            }
        }

        [Fact]
        public void Mode_that_has_to_wait_says_so()
        {
            var s = new Status { HasModes = true, Always = Pick.Ultra, Pick = Pick.Ultra };
            Assert.Equal(Wording.About(Pick.Ultra, null), Wording.UnderModes(s, Pick.Ultra));
            s.Pick = Pick.Full;
            s.SecondsLeft = 60;
            Assert.Equal("On hold until the time below is up.", Wording.UnderModes(s, Pick.Ultra));
            s.SecondsLeft = 0;
            s.Battery = s.Pick = Pick.Quiet;
            Assert.Equal(Wording.About(Pick.Ultra, null), Wording.UnderModes(s, Pick.Ultra)); // plugged in
            s.OnBattery = true;
            Assert.Equal("On hold while the laptop runs on battery.", Wording.UnderModes(s, Pick.Ultra));
            s.Idle = true;
            Assert.Contains("switch on the fan", Wording.UnderModes(s, Pick.Ultra));
            Assert.Contains("only your curve", Wording.UnderModes(new Status(), Pick.Curve));
        }

        [Fact]
        public void Parts_without_a_name_are_summed_up()
        {
            var s = new Status { Charge = 80 };
            Func<string, float, Status.Part> part = (name, temp) => new Status.Part { Name = name, Temp = temp };
            s.Parts.AddRange(new[] { part("Memory", 38), part("Other part 1", 40), part("Other part 2", 25), part("Other part 3", 33.4f) });
            Assert.Equal("Memory 38 °C    Other parts 25 to 40 °C    Battery 80%", Wording.Others(s));
            s.Parts.RemoveRange(2, 2);
            s.Parts[1].Name = "Other part";
            s.Charge = null;
            Assert.Equal("Memory 38 °C    Other part 40 °C", Wording.Others(s));
            s.Parts = new System.Collections.Generic.List<Status.Part> { part("Other part 1", 30), part("Other part 2", 30.2f) };
            Assert.Equal("Other parts 30 °C", Wording.Others(s));
            Assert.Equal("", Wording.Others(new Status()));
        }

        [Fact]
        public void Temperature_is_labelled_with_what_the_mode_aims_for()
        {
            Assert.Equal("Processor temperature", Wording.TemperatureLabel(new Status()));
            Assert.Equal("Processor temperature, aiming for 70 °C", Wording.TemperatureLabel(new Status { Target = 70 }));
        }
    }
}
