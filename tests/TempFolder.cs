using System;
using System.IO;

namespace FanControl.DellWmiPlugin.Tests
{
    internal static class TempFolder
    {
        /// <summary>A new, empty folder. .NET 4.8 has nothing of its own for this.</summary>
        public static string New() =>
            Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dellwmi" + Guid.NewGuid().ToString("N"))).FullName;
    }
}