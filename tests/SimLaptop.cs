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
            public double OwnUntil = double.NegativeInfinity;
            public readonly Queue<(double When, double Target)> Coming = new Queue<(double, double)>();
            public double? Now;
            public double Lingered;
            public uint Read;
            public double ReadAt = double.NegativeInfinity;
        }

        public string Name = "";
        public int[] Listed = { 0, 2500, 4900, 6600 };
        public int[] Real;                      // null: the BIOS list is true
        public int? HandBackStage;              // the "magic" stage of some models
        public OnTake OnTake = OnTake.LastStage;
        public BiosSwitch Switch = BiosSwitch.Standard;
        public bool RejectsSwitch;
        public double ListensFor;               // seconds for which a stage counts although the BIOS has control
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
        public double ApproachUp = double.PositiveInfinity;   // share of the remaining distance covered per second
        public double ApproachDown = double.PositiveInfinity;
        public double Lag;                      // seconds before a fan reacts to anything
        public double RefreshSeconds;           // some BIOSes measure less often than they are asked

        public double LingerRpm, LingerSeconds; // on its way to a stop, the fan stays at this speed for a while
        public double KickStart;                 // RPM per second from a standstill up to that speed
        public bool StageFromSpeed;              // reports the stage that fits the speed, not the one that was set

        public Func<int, int> ReportedStage = s => s;

        public List<Func<double, double>> Others = new List<Func<double, double>> { t => 38 }; // sensors after the CPU
        public bool HidesTempTypes;              // does not say what a sensor belongs to
        public int[] Numbers;                    // the fan numbers this BIOS uses; null: 0, 1, 2...
        public bool AnswersAnyFan;               // has a fan for every number, all the same ones
        public double CallSeconds;               // how long the BIOS stops everything for one command
        public Func<int, double?> Reading = i => null; // what it claims a fan's speed is, if not the truth
        public int Calls;
        public double? StealAfter;               // seconds after which the BIOS helps itself to the fans again
        public bool HidesTheft;                  // and still reports the stage that was set
        public double StartsFrom;                // a worn fan at a standstill needs to be sent to at least this speed
        private double _taken;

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

        /// <summary>Makes the fans move like those of a real Latitude 5540. TwinTests holds this against its recording.</summary>
        public SimLaptop Sluggish()
        {
            SpinUp = 150;
            SpinDown = 115;
            ApproachUp = 0.165;
            ApproachDown = 0.09;
            Lag = 1.7;
            return this;
        }

        public double Rpm(int fan) => _fans[fan].Rpm;
        public void Knock(int fan, double rpm) => _fans[fan].Manual = rpm;
        public void StartAt(int fan, double rpm) => _fans[fan].Rpm = rpm;
        private double RealRpm(int stage) => (Real ?? Listed)[Math.Min(stage, (Real ?? Listed).Length - 1)];

        public void Step(double seconds)
        {
            for (double left = seconds; left > 1e-9; left -= 0.1)
            {
                double dt = Math.Min(0.1, left);
                Time += dt;
                if (!BiosInControl && Time - _taken >= StealAfter)
                    BiosInControl = true;
                for (int i = 0; i < _fans.Length; i++)
                {
                    var f = _fans[i];
                    double target = DeadFans.Contains(i) || (f.Rpm <= 0 && !BiosInControl && f.Manual < StartsFrom) ? 0 : (BiosInControl || f.Bios || IgnoresStages) && Time >= f.OwnUntil ? BiosTarget(Time) : f.Manual;
                    if (Lag > 0)
                    {
                        f.Coming.Enqueue((Time + Lag, target));
                        while (f.Coming.Count > 0 && f.Coming.Peek().When <= Time + 1e-9)
                            f.Now = f.Coming.Dequeue().Target;
                        target = f.Now ?? f.Rpm;
                    }
                    f.Lingered = target > 0 ? 0 : f.Rpm <= LingerRpm + 50 ? f.Lingered + dt : f.Lingered;
                    if (target <= 0 && LingerRpm > 0)
                    {
                        if (f.Lingered >= LingerSeconds)
                            f.Rpm = 0; // the last bit takes no time
                        else
                            target = Math.Min(f.Rpm, LingerRpm);
                    }
                    if (target > 0 && f.Rpm < Math.Min(target, LingerRpm) && KickStart > 0)
                    {
                        f.Rpm += KickStart * dt;
                        continue;
                    }
                    double missing = target - f.Rpm;
                    f.Rpm += Math.Sign(missing) * Math.Min(Math.Abs(missing) * Math.Min(1, (missing > 0 ? ApproachUp : ApproachDown) * dt), (missing > 0 ? SpinUp : SpinDown) * dt);
                }
            }
        }

        public bool TryCall(uint eax, uint ebx, out uint eaxOut, out uint edxOut)
        {
            Calls++;
            if (CallSeconds > 0)
                Step(CallSeconds);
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
                    _taken = Time;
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
                if (n > Others.Count || (HidesTempTypes && eax == DellSmm.GetTempType))
                    return false;
                eaxOut = eax == DellSmm.GetTempType ? (n == 0 ? 0u : 4u) : (uint)(n == 0 ? Cpu(Time) : Others[n - 1](Time));
                return true;
            }
            int which = AnswersAnyFan ? n % _fans.Length : Numbers != null ? Array.IndexOf(Numbers, n) : n;
            if (which < 0 || which >= _fans.Length)
                return false;

            var fan = _fans[which];
            switch (eax)
            {
                case DellSmm.GetNomSpeed:
                    if (ListsNothing || (stage >= Listed.Length && !AnswersAnyStage))
                        return false;
                    eaxOut = (uint)(Listed[Math.Min(stage, Listed.Length - 1)] / Units);
                    return true;
                case DellSmm.GetFanSpeed:
                    if (RefreshSeconds > 0 && Time - fan.ReadAt < RefreshSeconds)
                    {
                        eaxOut = fan.Read;
                        return true;
                    }
                    double jitter = fan.Rpm > 0 ? (_reads++ * 7 % 41) - 20 : 0;
                    eaxOut = (uint)(Reading(which) ?? Math.Max(0, fan.Rpm + jitter) / Units);
                    fan.Read = eaxOut;
                    fan.ReadAt = Time;
                    return true;
                case DellSmm.GetFanState:
                    eaxOut = StageFromSpeed ? (uint)Enumerable.Range(0, Listed.Length).OrderBy(s => Math.Abs(Listed[s] - fan.Rpm)).First() : Time < fan.OwnUntil ? (uint)fan.Stage : (BiosInControl && !HidesTheft) || fan.Bios ? (uint)(BiosStage ?? (fan.Rpm > 0 ? 1 : 0)) : (uint)ReportedStage(fan.Stage);
                    return true;
                case DellSmm.SetFanState:
                    Writes.Add("fan" + n + "=" + stage);
                    if (BiosInControl && ListensFor > 0)
                        fan.OwnUntil = Time + ListensFor;
                    if (!BiosInControl || ListensFor > 0)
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
