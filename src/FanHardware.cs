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

        public int? Listed(int stage) => NominalRpm != null && stage < NominalRpm.Length ? NominalRpm[stage] : (int?)null;
    }

    internal sealed class TempChannel
    {
        public int Index;
        public string Label;
        public float? Value;
    }

    /// <summary>Fans, temperature sensors and the BIOS control switch, on top of raw SMM calls.</summary>
    internal sealed class FanHardware
    {
        public const int AssumedTopStage = 2; // off / low / high, when the BIOS lists nothing better
        private const int MaxFans = 4;
        private const int MaxTemps = 10;
        private const int MaxStage = 6;
        private const int MaxGives = 9;

        private static readonly string[] TempLabels = { "CPU", "GPU", "SODIMM", "Other", "Ambient", "Other" };

        private readonly ISmm _smm;
        private int _givesLeft; // how often to try giving the fans back; 0 if there is nothing to give back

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

        /// <summary>Reads every fan and sensor once.</summary>
        public void Poll()
        {
            foreach (var t in Temps)
                t.Value = ReadTemp(t.Index);
            foreach (var fan in Fans)
            {
                uint v;
                bool read = Call(DellSmm.GetFanSpeed, (uint)fan.Index, out v);
                if (read && (v & 0xFFFF) > 1000)
                    fan.Multiplier = 1; // no fan does 30,000 RPM, so this is plain RPM even if the BIOS lists no speeds
                fan.Rpm = read ? (v & 0xFFFF) * fan.Multiplier : (float?)null;
                fan.State = Call(DellSmm.GetFanState, (uint)fan.Index, out v) ? (int)(v & 0xFF) : (int?)null;
            }
        }

        /// <summary>Takes control of all fans away from the BIOS. Their speed is undefined until a stage is set.</summary>
        public bool TakeFromBios()
        {
            uint v;
            _givesLeft = MaxGives;
            return Call(Switch.Off, 0, out v);
        }

        /// <summary>
        /// Gives all fans back to the BIOS. Does nothing if we never took them. Never throws. If it fails, calling
        /// again continues, until the BIOS has refused so often that it evidently doesn't know the command.
        /// </summary>
        public void GiveToBios()
        {
            for (int tries = 0; _givesLeft > 0 && tries < 3; tries++)
            {
                try
                {
                    uint v;
                    _givesLeft = Call(Switch.On, 0, out v) ? 0 : _givesLeft - 1;
                }
                catch (Exception) { /* WMI trouble rather than a refusal, so it doesn't count */ }
            }
        }

        /// <summary>Gives the fans back even though this instance never took them, to clean up after a crash.</summary>
        public void RecoverFromCrash()
        {
            _givesLeft = MaxGives;
            GiveToBios();
        }

        public bool SetStage(FanChannel fan, int stage)
        {
            uint v;
            _givesLeft = MaxGives;
            return Call(DellSmm.SetFanState, (uint)fan.Index | ((uint)stage << 8), out v);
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
                if (listed.Count > AssumedTopStage)
                {
                    fan.NominalRpm = listed.Select(rpm => rpm * fan.Multiplier).ToArray();
                    while (fan.TopStage + 1 < listed.Count && listed[fan.TopStage + 1] > listed[fan.TopStage])
                        fan.TopStage++;
                }
                Fans.Add(fan);
            }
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
