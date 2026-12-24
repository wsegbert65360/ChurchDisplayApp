using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MeltySynth;
using NAudio.Wave;
using Serilog;

namespace ChurchDisplayApp.Services
{
    /// <summary>
    /// Provides a professional musical "Amen" resolve using MeltySynth and NAudio.
    /// This service plays a Plagal Cadence (IV-I) with a piano SoundFont.
    /// </summary>
    public class AmenResolveService : IDisposable
    {
        private readonly string _soundFontPath;
        private MeltySynth.Synthesizer? _synth;
        private WaveOutEvent? _waveOut;
        private SynthSampleProvider? _sampleProvider;
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private CancellationTokenSource _cts = new();
        private bool _disposed = false;
        private readonly object _initLock = new();
        private readonly object _synthLock = new();
        private readonly object _ctsLock = new();

        public AmenResolveService(string soundFontPath)
        {
            _soundFontPath = soundFontPath;
        }

        private void Initialize()
        {
            // Thread-safe initialization using double-check locking pattern
            if (Volatile.Read(ref _synth) != null) return;

            lock (_initLock)
            {
                if (_synth != null) return;

                if (!File.Exists(_soundFontPath))
                {
                    Log.Error("SoundFont file not found at {Path}. Amen resolve will be unavailable.", _soundFontPath);
                    return;
                }

                try
                {
                    var sf = new SoundFont(_soundFontPath);
                    var synth = new MeltySynth.Synthesizer(sf, 44100);
                    var sampleProvider = new SynthSampleProvider(synth, _synthLock);

                    var waveOut = new WaveOutEvent();
                    waveOut.Init(sampleProvider);

                    // The app may have shut down while the SoundFont was loading.
                    if (_disposed)
                    {
                        waveOut.Dispose();
                        return;
                    }

                    // Publish _synth last: it is the "ready" flag checked outside the lock, so everything
                    // else must already be in place when another thread sees it.
                    _sampleProvider = sampleProvider;
                    _waveOut = waveOut;
                    Volatile.Write(ref _synth, synth);
                    Log.Information("Amen SoundFont loaded");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to initialize synthesizer with SoundFont at {Path}", _soundFontPath);
                }
            }
        }

        /// <summary>
        /// Thread-safe wrapper for sending MIDI messages to the synthesizer.
        /// Prevents audio glitches when the audio render thread and the MIDI
        /// command thread access the synthesizer concurrently.
        /// </summary>
        private void SafeMidi(int channel, int command, int data1, int data2)
        {
            var synth = _synth;
            if (synth == null) return;
            lock (_synthLock) { synth.ProcessMidiMessage(channel, command, data1, data2); }
        }

        private void SafeReset()
        {
            var synth = _synth;
            if (synth == null) return;
            lock (_synthLock) { synth.Reset(); }
        }

        /// <summary>
        /// Loads the SoundFont and opens the audio device in the background, so the first Amen press
        /// plays immediately instead of waiting for the ~25 MB SoundFont to load.
        /// </summary>
        public Task PreloadAsync()
        {
            return Task.Run(() =>
            {
                try
                {
                    if (!_disposed)
                        Initialize();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Amen SoundFont preload failed; it will be retried on first use");
                }
            });
        }

        public void Cancel()
        {
            lock (_ctsLock)
            {
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            try { _waveOut?.Stop(); } catch { }
        }

        /// <summary>
        /// Plays the Amen. Only one plays at a time. A request whose <paramref name="requestToken"/> is cancelled
        /// (superseded or cancelled by the operator) stops at once, or never starts.
        /// </summary>
        public async Task ExecuteResolveAsync(float volume = 1.0f, CancellationToken requestToken = default)
        {
            if (_disposed || requestToken.IsCancellationRequested) return;

            try
            {
                // An earlier Amen that was just cancelled may still be unwinding; give it a moment rather than
                // dropping this request. Overlap is still impossible: only the semaphore holder plays.
                if (!await _semaphore.WaitAsync(TimeSpan.FromSeconds(1), requestToken))
                {
                    Log.Information("Amen resolve already in progress, skipping");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                Log.Information("Amen request superseded before it started");
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            CancellationToken token;
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    try { _semaphore.Release(); } catch (ObjectDisposedException) { }
                    return;
                }

                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
                try { _cts.Dispose(); } catch (ObjectDisposedException) { }
                // Linked: Cancel() and the caller's request token both stop this run.
                _cts = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
                token = _cts.Token;
            }

            try
            {
                Initialize();
                if (_synth == null || _waveOut == null) return;

                // Loading the SoundFont can take a while; the operator may have moved on meanwhile.
                token.ThrowIfCancellationRequested();

                _waveOut.Volume = Math.Clamp(volume, 0.0f, 1.0f);
                _waveOut.Play();

                int C2 = 36; int F2 = 41; int C3 = 48; int E3 = 52; int F3 = 53; int G3 = 55; int A3 = 57;
                int C4 = 60;

                Random rnd = new Random();

                SafeMidi(0, 0xB0, 64, 127);

                SafeMidi(0, 0x90, F2, 60);
                SafeMidi(0, 0x90, F3, 70 + rnd.Next(-5, 6));
                SafeMidi(0, 0x90, A3, 70 + rnd.Next(-5, 6));
                SafeMidi(0, 0x90, C4, 70 + rnd.Next(-5, 6));

                await Task.Delay(2000, token);

                SafeMidi(0, 0x80, F2, 0);
                SafeMidi(0, 0x80, F3, 0);
                SafeMidi(0, 0x80, A3, 0);
                SafeMidi(0, 0x80, C4, 0);

                SafeMidi(0, 0x90, C2, 65);
                SafeMidi(0, 0x90, C3, 85 + rnd.Next(-5, 6));
                SafeMidi(0, 0x90, E3, 85 + rnd.Next(-5, 6));
                SafeMidi(0, 0x90, G3, 85 + rnd.Next(-5, 6));
                SafeMidi(0, 0x90, C4, 85 + rnd.Next(-5, 6));

                await Task.Delay(2500, token);

                for (int vol = 100; vol >= 0; vol -= 5)
                {
                    token.ThrowIfCancellationRequested();
                    SafeMidi(0, 0xB0, 7, vol);
                    await Task.Delay(50, token);
                }

                SafeMidi(0, 0xB0, 64, 0);
                SafeReset();
                SafeMidi(0, 0xB0, 7, 100);

                _waveOut.Stop();
            }
            catch (OperationCanceledException)
            {
                Log.Information("Amen resolve was cancelled");
                try { SafeMidi(0, 0xB0, 7, 100); } catch { }
                try { SafeReset(); } catch { }
                try { _waveOut?.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Amen resolve execution failed");
                try { SafeReset(); } catch { }
                try { _waveOut?.Stop(); } catch { }
            }
            finally
            {
                try { _semaphore.Release(); } catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                lock (_ctsLock)
                {
                    try { _cts.Cancel(); } catch (ObjectDisposedException) { }
                    try { _cts.Dispose(); } catch (ObjectDisposedException) { }
                }

                // Same lock as Initialize, so a preload finishing right now cannot leave a device open.
                lock (_initLock)
                {
                    if (_waveOut != null)
                    {
                        try { _waveOut.Stop(); } catch { }
                        _waveOut.Dispose();
                        _waveOut = null;
                    }
                }

                _semaphore.Dispose();
                _synth = null;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error disposing AmenResolveService");
            }
        }

        private class SynthSampleProvider : ISampleProvider
        {
            private readonly MeltySynth.Synthesizer _synth;
            private readonly object _synthLock;
            private float[] _leftBuf = Array.Empty<float>();
            private float[] _rightBuf = Array.Empty<float>();
            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);

            public SynthSampleProvider(MeltySynth.Synthesizer synthesizer, object synthLock)
            {
                _synth = synthesizer;
                _synthLock = synthLock;
            }

            public int Read(float[] buffer, int offset, int count)
            {
                int half = count / 2;
                if (_leftBuf.Length != half)
                {
                    _leftBuf = new float[half];
                    _rightBuf = new float[half];
                }

                lock (_synthLock)
                {
                    _synth.Render(_leftBuf, _rightBuf);
                }
                
                for (int i = 0; i < half; i++)
                {
                    buffer[offset + i * 2] = _leftBuf[i];
                    buffer[offset + i * 2 + 1] = _rightBuf[i];
                }
                
                return count;
            }
        }
    }
}
