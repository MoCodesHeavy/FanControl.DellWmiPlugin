using System;

namespace FanControl.DellWmiPlugin
{
    /// <summary>One SMM call to the Dell BIOS. The tests swap in a simulated laptop here.</summary>
    internal interface ISmm : IDisposable
    {
        /// <summary>Returns false if the BIOS rejected the command.</summary>
        bool TryCall(uint eax, uint ebx, out uint eaxOut, out uint edxOut);
    }

    /// <summary>The pair of commands that takes fan control away from the BIOS and gives it back.</summary>
    internal sealed class BiosSwitch
    {
        public static readonly BiosSwitch Standard = new BiosSwitch("30A3/31A3", 0x30a3, 0x31a3);
        public static readonly BiosSwitch Alternate = new BiosSwitch("34A3/35A3", 0x34a3, 0x35a3);

        // Models the Linux dell-smm-hwmon driver lists as needing the alternate pair. The kernel documentation
        // warns that a wrong pair can have severe side effects, so it is never tried on any other model.
        private static readonly string[] AlternateModels =
        {
            "G5 5505", "Latitude 5480", "Latitude E6440", "Latitude E7440", "OptiPlex 7000",
            "Precision 5530", "Precision 7510", "Precision 7540", "Precision M4800", "XPS 13 7390",
        };

        public readonly string Name;
        public readonly uint Off;
        public readonly uint On;

        private BiosSwitch(string name, uint off, uint on)
        {
            Name = name;
            Off = off;
            On = on;
        }

        public static BiosSwitch For(string model)
        {
            model = (model ?? "").Trim();
            if (model.StartsWith("Dell ", StringComparison.OrdinalIgnoreCase))
                model = model.Substring(5).Trim();
            return Array.Exists(AlternateModels, m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase))
                ? Alternate : Standard;
        }
    }
}
