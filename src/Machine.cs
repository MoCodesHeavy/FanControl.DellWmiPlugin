using System;
using System.Management;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Which laptop and BIOS version this is. Deliberately leaves out the service tag.</summary>
    internal sealed class Machine
    {
        public readonly string Model;
        public readonly string Bios;

        public Machine(string model, string bios)
        {
            Model = (model ?? "").Trim();
            Bios = (bios ?? "").Trim();
        }

        public static Machine Identify() =>
            new Machine(Read("Win32_ComputerSystem", "Model"), Read("Win32_BIOS", "SMBIOSBIOSVersion"));

        public override string ToString() => (Model.Length > 0 ? Model : "unknown model") + ", BIOS " + (Bios.Length > 0 ? Bios : "unknown");

        private static string Read(string wmiClass, string property)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT " + property + " FROM " + wmiClass))
                using (var results = searcher.Get())
                    foreach (ManagementBaseObject o in results)
                        using (o)
                            return o[property] as string;
            }
            catch (Exception) { /* the plugin works without knowing; the scan is then saved under no name */ }
            return null;
        }
    }
}
