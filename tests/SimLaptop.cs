using System;
using System.Collections.Generic;
using System.Linq;

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>What a simulated BIOS does when control is taken away without choosing a stage.</summary>
    public enum OnTake
    {
        /// <summary>Goes back to the last stage that was set.</summary>
        LastStage,
        /// <summary>The fan keeps the speed it has.</summary>
        KeepSpeed,
        /// <summary>Like KeepSpeed, but only once the BIOS has had control for a moment; until then like LastStage.</summary>
        KeepSpeedAfterAMoment,
        /// <summary>The BIOS carries on until a stage is set.</summary>
        BiosCarriesOn,
    }

    /// <summary>A Dell laptop with a configurable BIOS. Fans ramp, readings jitter, and nothing here is instant.</summary>
    internal sealed class SimLaptop : ISmm
    {
        private sealed class Fan
        {
            public double Rpm;
            public double Manual;
            public int Stage = 1;
            public bool Bios = true;
        }

        public string Name = "";
        public int[] Listed = { 0, 2500, 4900, 6600 };
        public int[] Real;                      // null: the BIOS list is true
        public int? HandBackStage;              // the "magic" stage of some models
        public OnTake OnTake = OnTake.LastStage;
        public BiosSwitch Switch = BiosSwitch.Standard;
        public bool RejectsSwitch;
        public bool IgnoresStages;              // accepts everything, changes nothing
        public bool ListsNothing;
        public bool AnswersAnyStage;            // repeats the last listed RPM for made-up stage numbers
        public int Units = 1;                   // old models report RPM / 30
        public readonly HashSet<int> DeadFans = new HashSet<int>();
        public Func<double, double> Cpu = t => 50;
        public Func<double, double> BiosTarget = t => 3200;
        public Action<uint, uint> BeforeCall;
        public Func<uint, uint, bool> Refuse = (eax, ebx) => false;
        public int? BiosStage;                  // stage reported under BIOS control; null: 1 if the fan turns
        public double SpinUp = 1100;            // fastest change, in RPM per second
        public double SpinDown = 800;
        public double Approach = double.PositiveInfinity; // share of the remaining distance covered per second

        public Func<int, int> ReportedStage = s => s;

        public double Time;
        private double _given = double.NegativeInfinity;
        public bool BiosInControl = true;
        public readonly List<string> Writes = new List<string>();
        private readonly Fan[] _fans;
        private int _reads;

        public SimLaptop(int fans = 2)
        {
            _fans = Enumerable.Range(0, fans).Select(i => new Fan { Rpm = 3200 }).ToArray();
        }

        /// <summary>Makes the fans as sluggish as those of a real Latitude 5540; see its scan in reports.</summary>
        public SimLaptop Sluggish()
        {
            SpinUp = 140;
            SpinDown = 110;
            Approach = 0.12;
            return this;
        }

        public double Rpm(int fan) => _fans[fan].Rpm;
        public void Knock(int fan, double rpm) => _fans[fan].Manual = rpm;
        private double RealRpm(int stage) => (Real ?? Listed)[Math.Min(stage, (Real ?? Listed).Length - 1)];

        public void Step(double seconds)
        {
            for (double left = seconds; left > 1e-9; left -= 0.1)
            {
                double dt = Math.Min(0.1, left);
                Time += dt;
                for (int i = 0; i < _fans.Length; i++)
                {
                    var f = _fans[i];
                    double target = DeadFans.Contains(i) ? 0 : BiosInControl || f.Bios || IgnoresStages ? BiosTarget(Time) : f.Manual;
                    double missing = target - f.Rpm;
                    f.Rpm += Math.Sign(missing) * Math.Min(Math.Abs(missing) * Math.Min(1, Approach * dt), (missing > 0 ? SpinUp : SpinDown) * dt);
                }
            }
        }

        public bool TryCall(uint eax, uint ebx, out uint eaxOut, out uint edxOut)
        {
            BeforeCall?.Invoke(eax, ebx);
            edxOut = 0;
            eaxOut = 0xFFFF;
            if (Refuse(eax, ebx))
                return false;
            int n = (int)(ebx & 0xFF), stage = (int)(ebx >> 8 & 0xFF);

            if (eax == Switch.Off || eax == Switch.On)
            {
                Writes.Add(eax == Switch.Off ? "take" : "give");
                if (RejectsSwitch)
                    return false;
                if (eax == Switch.Off)
                {
                    BiosInControl = false;
                    bool keep = OnTake == OnTake.KeepSpeed || (OnTake == OnTake.KeepSpeedAfterAMoment && Time - _given > 0.5);
                    foreach (var f in _fans)
                    {
                        f.Bios = OnTake == OnTake.BiosCarriesOn;
                        f.Manual = keep ? f.Rpm : RealRpm(f.Stage);
                    }
                }
                else
                {
                    BiosInControl = true;
                    _given = Time;
                }
                eaxOut = 0;
                return true;
            }
            if (eax == DellSmm.GetSignature1)
            {
                eaxOut = 0x44494147;
                edxOut = 0x44454C4C;
                return true;
            }
            if (eax == DellSmm.GetTemp || eax == DellSmm.GetTempType)
            {
                if (n > 1)
                    return false;
                eaxOut = eax == DellSmm.GetTempType ? (n == 0 ? 0u : 4u) : n == 0 ? (uint)Cpu(Time) : 38u;
                return true;
            }
            if (n >= _fans.Length)
                return false;

            var fan = _fans[n];
            switch (eax)
            {
                case DellSmm.GetNomSpeed:
                    if (ListsNothing || (stage >= Listed.Length && !AnswersAnyStage))
                        return false;
                    eaxOut = (uint)(Listed[Math.Min(stage, Listed.Length - 1)] / Units);
                    return true;
                case DellSmm.GetFanSpeed:
                    double jitter = fan.Rpm > 0 ? (_reads++ * 7 % 41) - 20 : 0;
                    eaxOut = (uint)((fan.Rpm + jitter) / Units);
                    return true;
                case DellSmm.GetFanState:
                    eaxOut = BiosInControl || fan.Bios ? (uint)(BiosStage ?? (fan.Rpm > 0 ? 1 : 0)) : (uint)ReportedStage(fan.Stage);
                    return true;
                case DellSmm.SetFanState:
                    Writes.Add("fan" + n + "=" + stage);
                    if (!BiosInControl)
                    {
                        fan.Stage = stage;
                        fan.Bios = stage == HandBackStage;
                        fan.Manual = RealRpm(stage);
                    }
                    eaxOut = 0;
                    return true;
                default:
                    throw new InvalidOperationException("Undocumented SMM command 0x" + eax.ToString("x"));
            }
        }

        public void Dispose() { }
    }
}
