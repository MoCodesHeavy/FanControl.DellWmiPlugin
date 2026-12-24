using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    /// <summary>What makes an autopilot ask for as much air as it does.</summary>
    internal enum Motive
    {
        /// <summary>The processor is far too warm for its taste.</summary>
        TooHot,
        /// <summary>It would become too warm soon.</summary>
        WorkAhead,
        /// <summary>Something other than the processor needs the air.</summary>
        OtherPart,
        /// <summary>The slowest speed that is good enough.</summary>
        JustRight,
        /// <summary>More than it takes by now, but it is not sure yet that this lasts.</summary>
        Waiting,
        NotNeeded,
        /// <summary>It can't see the temperature.</summary>
        Blind,
    }

    /// <summary>Puts into words why the fans do what they do.</summary>
    internal static class Reasons
    {
        /// <param name="warmest">The warmest part other than the processor, or null.</param>
        /// <param name="top">True if the fan has nothing left to give.</param>
        public static string For(Autopilot p, float? temp, float? watts, TempChannel warmest, bool top)
        {
            string target = N(p.Target) + " °C";
            switch (p.Why)
            {
                case Motive.Blind: return "The processor's temperature can't be read, so the fan runs at full speed to be safe.";
                case Motive.TooHot: return "The processor is at " + N(temp ?? 0) + " °C. " + p.Name + " aims for " + target + ", so the fan gives all it has.";
                case Motive.WorkAhead: return (watts.HasValue ? "At " + N(watts.Value) + " W the processor would soon get too warm for " + p.Name : "The processor is warming up") + ", so the fan speeds up early.";
                case Motive.OtherPart: return warmest == null ? "Another part is warm, so there is more air than the processor needs."
                    : "The " + Name(warmest).ToLowerInvariant() + " is at " + N(warmest.Value ?? 0) + " °C, so there is more air than the processor needs.";
                case Motive.Waiting: return "Less air would do right now. " + p.Name + " takes its time before it slows the fan down, in case the work comes back.";
                case Motive.NotNeeded: return "The laptop stays cool enough without the fan.";
                default: return top ? p.Name + " aims for " + target + ", and this is all the fan has." : "This is the slowest speed that keeps the processor below about " + target + ".";
            }
        }

        /// <summary>The BIOS has its own words for the parts of a laptop.</summary>
        public static string Name(TempChannel t)
        {
            string label = t.Label.Split(' ')[0];
            return label == "SODIMM" ? "Memory" : label == "GPU" ? "Graphics chip" : label == "Ambient" ? "Board" : label == "CPU" ? "Processor" : "Other part";
        }

        /// <summary>Numbered where there is more than one of a kind.</summary>
        public static IEnumerable<Status.Part> Parts(IEnumerable<TempChannel> all)
        {
            foreach (var kind in all.GroupBy(Name))
            {
                int n = 0;
                foreach (var t in kind)
                    if (++n > 0 && t.Value.HasValue)
                        yield return new Status.Part { Name = kind.Count() > 1 ? kind.Key + " " + n : kind.Key, Temp = t.Value.Value };
            }
        }

        public static string N(float value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
    }
}
