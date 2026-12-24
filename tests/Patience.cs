using System;
using System.Runtime.CompilerServices;
using System.Threading;

#if NETFRAMEWORK
namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class ModuleInitializerAttribute : Attribute { }
}
#endif

namespace FanControl.DellWmiPlugin.Tests
{
    /// <summary>
    /// Messages and the guard's pipe use threads of the common pool. While all processors are busy, .NET adds none to it, so
    /// on a small machine full of other tests they would wait until one of those is over.
    /// </summary>
    internal static class Patience
    {
        /// <summary>Milliseconds. Only a test that fails waits this long.</summary>
        public const int Limit = 60000;

        [ModuleInitializer]
        internal static void EnoughThreads()
        {
            ThreadPool.GetMinThreads(out int workers, out int io);
            ThreadPool.SetMinThreads(Math.Max(workers, 100), io);
        }
    }
}