using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin
{
    internal sealed class FanChannel
    {
        public int Index;
        public int Multiplier = 30;
        /// <summary>RPM the BIOS lists for stage 0, 1, 2...; null if it lists none.</summary>
        public int[] NominalRpm;
        /// <summary>Last stage worth running: the listed RPM stops rising after it.</summary>
        public int TopStage = FanHardware.AssumedTopStage;
        public float? Rpm;
        public int? State;
        /// <summary>How often the stage still has to be read at every poll; normally it is only looked at now and then.</summary>
        public int Watched;
        /// <summary>True if the BIOS leaves no doubt about the unit it counts in.</summary>
        public bool SureOfUnit;
        public int TooFast;
        /// <summary>True if it has been seen turning.</summary>
        public bool Turned;
        public bool Stands => Rpm < FanHardware.SlowestRpm;
        /// <summary>The stage it was last sent to, while the BIOS is not in charge.</summary>
        public int? Sent;

        public int? Listed(int stage) => NominalRpm != null && stage < NominalRpm.Length ? NominalRpm[stage] : (int?)null;
    }

    internal sealed class TempChannel
    {
        public int Index;
        public string Label;
        public float? Value;
        public bool Moving;
        public int ReadAt;
        /// <summary>The lowest of the last three readings, so that a single wrong one does nothing.</summary>
        public float? Lasting { get; private set; }
        /// <summary>The coolest it has ever been.</summary>
        public float Coolest { get; private set; } = float.PositiveInfinity;
        public float Warmest { get; private set; } = float.NegativeInfinity;
        public int Readings { get; private set; }
        private float? _before, _beforeThat;

        public void Note(float? value)
        {
            Moving = value.HasValue && Value.HasValue && Math.Abs(value.Value - Value.Value) >= FanHardware.MovingTemp;
            Lasting = value.HasValue && _before.HasValue && _beforeThat.HasValue ? Math.Min(value.Value, Math.Min(_before.Value, _beforeThat.Value)) : (float?)null;
            _beforeThat = _before;
            _before = Value = value;
            Readings += value.HasValue ? 1 : 0;
            if (value < Coolest)
                Coolest = value.Value;
            if (value > Warmest)
                Warmest = value.Value;
        }
    }

    /// <summary>Fans, temperature sensors and the BIOS control switch, on top of raw SMM calls.</summary>
    internal sealed class FanHardware
    {
        public const int AssumedTopStage = 2; // off / low / high, when the BIOS lists nothing better
        private const int LaptopFans = 4, MaxFans = 8; // towers have more, and skip numbers
        private const int MaxTemps = 10;
        private const int MaxStage = 6;
        private const int MaxGives = 9;
        private const int FastestRpm = 20000;
        internal const int SlowestRpm = 200;         // no fan turns more slowly, but some sensors jitter around 0
        private const int FastestInOldUnits = 10000; // the models that count in units of 30 RPM have no faster fans
        private const int SureAfter = 3;             // readings in a row
        private const int StateEvery = 5;            // polls
        private const float WarmTemp = 65;           // °C
        internal const float MovingTemp = 3;
        // A sensor that has never been cool is broken or no thermometer, unless it moves and shows what a chip can survive.
        private const float NeverCool = 90, Alive = 2, Impossible = 115;
        private const int ProvenStuck = 20;          // readings without the slightest change

        private static readonly string[] TempLabels = { "CPU", "GPU", "SODIMM", "Other", "Ambient", "Other" };

        private readonly ISmm _smm;
        private enum Grip { None, Unsure, Full }
        private Grip _grip;
        private int _givesLeft; // only counts while unsure
        private int _polls;

        public readonly BiosSwitch Switch;
        public readonly List<FanChannel> Fans = new List<FanChannel>();
        public readonly List<TempChannel> Temps = new List<TempChannel>();
        public TempChannel CpuTemp { get; private set; }

        public FanHardware(ISmm smm, BiosSwitch biosSwitch)
        {
            _smm = smm;
            Switch = biosSwitch;
            DetectFans();
            DetectTemps();
        }

        /// <summary>
        /// Reads the fans and sensors. As every call to the BIOS stops the whole processor for a moment, this normally
        /// leaves out what can wait: cool sensors take turns, and the stages are only looked at now and then.
        /// </summary>
        /// <param name="slowly">On a BIOS that takes ages to answer, the fans take turns as well.</param>
        public void Poll(bool everything = true, bool slowly = false)
        {
            _polls++;
            var turn = Temps.Where(t => !Urgent(t)).OrderBy(t => t.ReadAt).FirstOrDefault();
            foreach (var t in Temps.Where(t => everything || Urgent(t) || t == turn).ToList())
            {
                t.Note(ReadTemp(t.Index));
                t.ReadAt = _polls;
            }
            foreach (var fan in Fans)
            {
                if (slowly && !everything && Fans[_polls % Fans.Count] != fan)
                    continue;
                fan.Rpm = ReadRpm(fan);
                fan.Turned |= fan.Rpm >= SlowestRpm;
                if (!everything && fan.Watched == 0 && (_polls + fan.Index) % StateEvery != 0)
                    continue;
                uint v;
                fan.State = Call(DellSmm.GetFanState, (uint)fan.Index, out v) ? (int)(v & 0xFF) : (int?)null;
                fan.Watched = Math.Max(0, fan.Watched - 1);
            }
        }

        /// <summary>
        /// Some BIOSes report a fan that isn't there. It never turns, although others do. Until the first one does, all count.
        /// </summary>
        public List<FanChannel> RealFans => Fans.Any(f => f.Turned) ? Fans.Where(f => f.Turned).ToList() : Fans;

        /// <summary>Everything but the processor that can get too hot, as far as this laptop has sensors for it.</summary>
        public IEnumerable<TempChannel> OtherParts => Temps.Where(t => t != CpuTemp && t.Lasting.HasValue && Believable(t));

        /// <summary>True if something seems to be too hot, and only another reading can tell whether it really is.</summary>
        public bool Alarming => Temps.Any(t => t != CpuTemp && t.Value >= FanController.EmergencyTemp && !(t.Lasting >= FanController.EmergencyTemp) && Believable(t));

        private static bool Believable(TempChannel t) =>
            t.Coolest < NeverCool || (t.Warmest <= Impossible && (t.Warmest - t.Coolest >= Alive || t.Readings < ProvenStuck));

        /// <summary>The temperature of the hottest part; null if nothing can be read.</summary>
        public float? Hottest => OtherParts.Select(t => t.Lasting).Concat(new[] { CpuTemp?.Value }).Max();

        private bool Urgent(TempChannel t) => t == CpuTemp || t.Value >= WarmTemp || t.Moving;

        /// <summary>For when the BIOS can't be reached: old readings would look like a laptop on which nothing changes.</summary>
        public void Forget()
        {
            foreach (var t in Temps)
                t.Note(null);
            foreach (var fan in Fans)
                fan.Rpm = fan.State = null;
        }

        private float? ReadRpm(FanChannel fan)
        {
            uint v;
            if (!Call(DellSmm.GetFanSpeed, (uint)fan.Index, out v))
                return null;
            int rpm = (int)(v & 0xFFFF) * fan.Multiplier;
            if (!fan.SureOfUnit)
            {
                fan.TooFast = rpm > FastestInOldUnits ? fan.TooFast + 1 : 0;
                if (fan.TooFast >= SureAfter)
                {
                    fan.Multiplier = 1; // no fan is that fast, so this is plain RPM although the BIOS lists no speeds
                    fan.SureOfUnit = true;
                    rpm = (int)(v & 0xFFFF);
                }
                else if (fan.TooFast > 0)
                    return null;
            }
            return rpm <= FastestRpm ? rpm : (float?)null;
        }

        /// <summary>Takes control of all fans away from the BIOS. Their speed is undefined until a stage is set.</summary>
        public bool TakeFromBios()
        {
            uint v;
            BeUnsure();
            if (!Call(Switch.Off, 0, out v))
                return false;
            _grip = Grip.Full;
            return true;
        }

        /// <summary>True if, as far as we can know, the BIOS is in control of its fans.</summary>
        public bool WithBios => _grip == Grip.None;

        /// <summary>
        /// Makes the next <see cref="GiveToBios"/> really send the command. Needed when an earlier FanControl may have
        /// left the fans under manual control, or after a command that failed but may still have done something.
        /// </summary>
        public void BeUnsure()
        {
            if (_grip == Grip.None)
                _grip = Grip.Unsure;
            _givesLeft = MaxGives;
        }

        /// <summary>
        /// Gives all fans back to the BIOS. Does nothing if we never took them. Never throws. Returns false if the
        /// BIOS hasn't taken them; call again until it has. Only a BIOS that refused to hand them over in the first
        /// place may refuse for good, as it evidently doesn't know these commands.
        /// </summary>
        public bool GiveToBios()
        {
            for (int tries = 0; !WithBios && tries < 3; tries++)
            {
                try
                {
                    uint v;
                    if (Call(Switch.On, 0, out v) || (_grip == Grip.Unsure && --_givesLeft == 0))
                    {
                        _grip = Grip.None;
                        foreach (var fan in Fans)
                            fan.Sent = null;
                    }
                }
                catch (Exception) { /* WMI trouble rather than a refusal, so it doesn't count */ }
            }
            return WithBios;
        }

        /// <summary>Gives the fans back even though this instance never took them, to clean up after a crash.</summary>
        public void RecoverFromCrash()
        {
            _grip = Grip.Full;
            GiveToBios();
        }

        public bool SetStage(FanChannel fan, int stage)
        {
            uint v;
            BeUnsure();
            if (!Call(DellSmm.SetFanState, (uint)fan.Index | ((uint)stage << 8), out v))
                return false;
            fan.Sent = stage;
            return true;
        }

        /// <summary>Tells the BIOS everything again, for those that go back to their own ways after a few seconds.</summary>
        public void Repeat()
        {
            uint v;
            if (_grip != Grip.Full || !Call(Switch.Off, 0, out v))
                return;
            foreach (var fan in Fans.Where(f => f.Sent.HasValue))
                Call(DellSmm.SetFanState, (uint)fan.Index | ((uint)fan.Sent.Value << 8), out v);
        }

        private bool Call(uint command, uint argument, out uint result)
        {
            uint edx;
            return _smm.TryCall(command, argument, out result, out edx);
        }

        private void DetectFans()
        {
            for (int i = 0; i < MaxFans; i++)
            {
                if (i == LaptopFans && Fans.Count < 2)
                    return; // nothing with a single fan has a fifth one
                uint v;
                if (!Call(DellSmm.GetFanState, (uint)i, out v))
                    continue;

                var fan = new FanChannel { Index = i };
                var listed = new List<int>();
                for (int s = 0; s <= MaxStage; s++)
                {
                    if (!Call(DellSmm.GetNomSpeed, (uint)i | ((uint)s << 8), out v))
                        break;
                    listed.Add((int)(v & 0xFFFF));
                    // Past stage 2 the list ends where the RPM stops rising. Some BIOSes answer for any stage number.
                    if (s > AssumedTopStage && listed[s] <= listed[s - 1])
                        break;
                }
                if (listed.Any(rpm => rpm > 1000))
                    fan.Multiplier = 1; // same auto-detect rule as the Linux driver
                fan.SureOfUnit = listed.Any(rpm => rpm > 0);
                if (listed.Count > AssumedTopStage)
                {
                    fan.NominalRpm = listed.Select(rpm => rpm * fan.Multiplier).ToArray();
                    while (fan.TopStage + 1 < listed.Count && listed[fan.TopStage + 1] > listed[fan.TopStage])
                        fan.TopStage++;
                }
                Fans.Add(fan);
            }
            if (Fans.Count == MaxFans)
                Fans.RemoveAll(f => f.Index >= LaptopFans); // this BIOS has an answer for any number
        }

        private void DetectTemps()
        {
            for (int i = 0; i < MaxTemps; i++)
            {
                uint type;
                string label = null;
                if (Call(DellSmm.GetTempType, (uint)i, out type))
                    label = TempLabels[Math.Min((int)(type & 0xFF), TempLabels.Length - 1)];

                if (ReadTemp(i) == null && label == null)
                    continue;

                var t = new TempChannel { Index = i, Label = (label ?? "Sensor") + " " + (i + 1) };
                Temps.Add(t);
                if (CpuTemp == null && (label == "CPU" || (label == null && i == 0)))
                    CpuTemp = t;
            }
        }

        private float? ReadTemp(int index)
        {
            uint v;
            if (!Call(DellSmm.GetTemp, (uint)index, out v))
                return null;
            int t = (int)(v & 0xFF);
            if (t == 0x99)
            {
                System.Threading.Thread.Sleep(100);
                if (!Call(DellSmm.GetTemp, (uint)index, out v))
                    return null;
                t = (int)(v & 0xFF);
            }
            return t > 127 || t == 0 ? (float?)null : t;
        }
    }
}
