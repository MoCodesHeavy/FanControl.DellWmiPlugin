using System;

namespace FanControl.DellWmiPlugin
{
    /// <summary>
    /// Keeps the line to the BIOS open. If a call fails, the next one gets a new connection, as Windows may have restarted
    /// WMI. It also knows how long the calls take: each one stops the whole processor until the BIOS is done with it.
    /// </summary>
    internal sealed class SteadySmm : ISmm
    {
        private const double PauseSeconds = 5;   // between two attempts to connect while WMI is down
        private const double SlowCall = 0.1;     // seconds; most models need less than 0.02
        private const int Memory = 20;           // calls

        private readonly Func<ISmm> _open;
        private readonly Func<double> _clock;
        private ISmm _smm;
        private double _notBefore = double.NegativeInfinity;
        private string _problem;
        private bool _closed;
        private double _average;
        private int _calls;

        /// <summary>Connects at once, and throws whatever <paramref name="open"/> throws.</summary>
        public SteadySmm(Func<ISmm> open, Func<double> clock)
        {
            _open = open;
            _clock = clock;
            _smm = open();
        }

        /// <summary>How long a call takes lately, in seconds.</summary>
        public double CallSeconds => _average;

        /// <summary>True on a laptop that stands still for so long at every call that it can be felt.</summary>
        public bool Slow => _calls >= Memory && _average > SlowCall;

        public bool TryCall(uint eax, uint ebx, out uint eaxOut, out uint edxOut)
        {
            if (_closed)
                throw new ObjectDisposedException(nameof(SteadySmm));
            Connect();
            double started = _clock();
            try
            {
                bool accepted = _smm.TryCall(eax, ebx, out eaxOut, out edxOut);
                _calls++;
                _average += (_clock() - started - _average) / Math.Min(_calls, Memory);
                return accepted;
            }
            catch (Exception ex)
            {
                _problem = ex.Message;
                Drop();
                throw;
            }
        }

        /// <summary>For the last call before sleep or the end: it can't wait for the next attempt to connect.</summary>
        public void Hurry() => _notBefore = double.NegativeInfinity;

        private void Connect()
        {
            if (_smm != null)
                return;
            double now = _clock();
            if (now < _notBefore)
                throw new InvalidOperationException(_problem);
            _notBefore = now + PauseSeconds;
            try { _smm = _open(); }
            catch (Exception ex)
            {
                _problem = ex.Message;
                throw;
            }
        }

        private void Drop()
        {
            try { _smm?.Dispose(); }
            catch (Exception) { /* it was broken anyway */ }
            _smm = null;
        }

        public void Dispose()
        {
            _closed = true;
            Drop();
        }
    }
}
