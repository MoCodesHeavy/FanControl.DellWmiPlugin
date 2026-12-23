using System;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace FanControl.DellWmiPlugin
{
    /// <summary>Which laptop and BIOS version this is. Deliberately leaves out the service tag.</summary>
    internal sealed class Machine
    {
        public readonly string Model;
        public readonly string Bios;
        /// <summary>False if nobody could tell which model this is.</summary>
        public readonly bool Known;

        public Machine(string model, string bios)
        {
            Known = model != null;
            Model = (model ?? "").Trim();
            Bios = (bios ?? "").Trim();
        }

        public static Machine Identify() =>
            new Machine(Read("Win32_ComputerSystem", "Model") ?? Registry("SystemProductName"), Read("Win32_BIOS", "SMBIOSBIOSVersion") ?? Registry("BIOSVersion"));

        /// <summary>The same facts from where Windows notes them at every start, for when WMI is not ready.</summary>
        internal static Machine FromRegistry() => new Machine(Registry("SystemProductName"), Registry("BIOSVersion"));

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
            catch (Exception) { /* there is another source */ }
            return null;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegGetValueW(IntPtr key, string path, string value, uint types, IntPtr type, StringBuilder data, ref uint size);

        private static string Registry(string value)
        {
            const uint text = 2; // RRF_RT_REG_SZ
            var machine = new IntPtr(unchecked((int)0x80000002)); // HKEY_LOCAL_MACHINE
            uint size = 512;
            var data = new StringBuilder((int)size / 2);
            return RegGetValueW(machine, @"HARDWARE\DESCRIPTION\System\BIOS", value, text, IntPtr.Zero, data, ref size) == 0 ? data.ToString() : null;
        }
    }
}
