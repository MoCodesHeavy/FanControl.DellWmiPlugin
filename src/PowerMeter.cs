using System;
using System.Runtime.InteropServices;

namespace FanControl.DellWmiPlugin
{
    internal interface IPowerMeter : IDisposable
    {
        /// <summary>What the processor package draws right now, in watts; null if nobody can tell. Never throws.</summary>
        float? Read();
    }

    /// <summary>
    /// Reads the processor's own energy counters through Windows ("Energy Meter" in the Performance Monitor), so it
    /// needs no driver. Not every Windows and not every processor has them.
    /// </summary>
    internal sealed class PowerMeter : IPowerMeter
    {
        private const string Path = @"\Energy Meter(*)\Power"; // milliwatts
        private const float Most = 1000;                        // watts; anything above is a bad reading
        private const uint FormatDouble = 0x200, MoreData = 0x800007D2;

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct Item
        {
            [FieldOffset(0)] public IntPtr Name;
            [FieldOffset(8)] public uint Status;
            [FieldOffset(16)] public double Value;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr items);
        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);

        private IntPtr _query, _counter;

        /// <summary>A working meter, or null if this computer has none. Takes up to half a second.</summary>
        public static IPowerMeter Open()
        {
            var meter = new PowerMeter();
            for (int i = 0; i < 5 && meter._query != IntPtr.Zero; i++)
            {
                System.Threading.Thread.Sleep(100);
                if (meter.Read() != null)
                    return meter;
            }
            meter.Dispose();
            return null;
        }

        public PowerMeter()
        {
            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0)
                    _query = IntPtr.Zero;
                else if (PdhAddEnglishCounterW(_query, Path, IntPtr.Zero, out _counter) != 0)
                    Dispose();
                else
                    PdhCollectQueryData(_query); // it takes two to get a rate
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { _query = IntPtr.Zero; }
        }

        public float? Read()
        {
            if (_query == IntPtr.Zero || PdhCollectQueryData(_query) != 0)
                return null;
            uint size = 0, count;
            if (PdhGetFormattedCounterArrayW(_counter, FormatDouble, ref size, out count, IntPtr.Zero) != MoreData || size == 0)
                return null;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(_counter, FormatDouble, ref size, out count, buffer) != 0)
                    return null;
                double milliwatts = 0;
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<Item>(buffer + i * Marshal.SizeOf<Item>());
                    // One per processor package. The others are parts of it and would be counted twice.
                    if (item.Status <= 1 && Marshal.PtrToStringUni(item.Name).EndsWith("_PKG", StringComparison.OrdinalIgnoreCase))
                        milliwatts += item.Value;
                }
                float watts = (float)(milliwatts / 1000);
                return watts > 0 && watts < Most ? watts : (float?)null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero)
                PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }
}
