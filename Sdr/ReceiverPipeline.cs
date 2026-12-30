using System.Diagnostics;

namespace RandySDR
{
    /// <summary>
    /// The streaming data path, independent of any UI:
    /// USB read thread (ThreadSafeBuffer) -> queue -> DSP thread (FmDemodulator) -> AudioPlayer.
    /// The UI owns one instance while a device is open and only talks to it through this class.
    /// </summary>
    public sealed class ReceiverPipeline : IDisposable
    {
        public const int AudioSampleRate = 48000;

        private readonly ThreadSafeBuffer _usbBuffer = new();
        private readonly AudioPlayer _audio = new(AudioSampleRate);
        private volatile FmDemodulator _demodulator;
        private Thread? _dspThread;
        private volatile bool _dspRunning;
        private volatile byte[]? _lastIqData;
        private int _buffersProcessed;
        private readonly object _retuneGate = new();
        private int _discardAfterRetune;
        private bool _retuning;
        private bool _resetBeforeNextClean;
        private long _firstCleanFrameTimestamp;

        public ReceiverPipeline(int sampleRateHz)
        {
            _demodulator = new FmDemodulator(sampleRateHz, AudioSampleRate);
        }

        /// <summary>Current demodulator. Set its properties (Volume, Mode, ...) from the UI thread; the DSP thread reads them live.</summary>
        public FmDemodulator Demodulator => _demodulator;

        /// <summary>Most recent raw I/Q buffer (unsigned 8-bit interleaved). Used by spectrum and ADC-overload meters.</summary>
        public byte[]? LastIqData => _lastIqData;

        public float SignalLevel => _demodulator.SignalLevel;
        public int BuffersProcessed => Volatile.Read(ref _buffersProcessed);
        public long FirstCleanFrameTimestamp => Interlocked.Read(ref _firstCleanFrameTimestamp);
        public int QueueSize => _usbBuffer.CurrentQueueSize;
        public int BuffersDropped => _usbBuffer.TotalBuffersDropped;
        public long AudioBufferOverruns => _audio.BufferOverruns;
        public bool IsRunning => _dspRunning;
        public float AudioVolume
        {
            get => _audio.Volume;
            set => _audio.Volume = value;
        }
        public bool AudioMuted
        {
            get => _audio.Muted;
            set => _audio.Muted = value;
        }

        private volatile Action<float[], bool>? _audioTap;

        /// <summary>
        /// Receives each block of pre-squelch audio (48 kHz mono float) plus the squelch state, on the DSP thread.
        /// The handler must copy/enqueue and return immediately. Set to null to turn the tap (and its capture cost) off.
        /// </summary>
        public Action<float[], bool>? AudioTap
        {
            get => _audioTap;
            set
            {
                _audioTap = value;
                _demodulator.CaptureCleanAudio = value != null;
            }
        }

        /// <summary>
        /// Drop all queued I/Q and buffered audio from before a retune and reset demodulator
        /// transients, so nothing from the old frequency is heard on the new one.
        /// </summary>
        public void FlushForRetune(bool clearAudio) => FlushForRetune(clearAudio, 0);

        internal void BeginRetune()
        {
            lock (_retuneGate)
            {
                _retuning = true;
                _usbBuffer.Flush();
                _lastIqData = null;
                Interlocked.Exchange(ref _firstCleanFrameTimestamp, 0);
                _resetBeforeNextClean = true;
                _audio.ClearBuffered();
            }
        }

        public void FlushForRetune(bool clearAudio, int discardBuffers)
            => FlushForRetuneCore(clearAudio, discardBuffers, completeRetune: false);

        internal void CompleteRetune(int discardBuffers)
            => FlushForRetuneCore(clearAudio: true, discardBuffers, completeRetune: true);

        private void FlushForRetuneCore(bool clearAudio, int discardBuffers, bool completeRetune)
        {
            if (discardBuffers is < 0 or > 16) throw new ArgumentOutOfRangeException(nameof(discardBuffers));
            lock (_retuneGate)
            {
                _usbBuffer.Flush();
                _lastIqData = null;
                Interlocked.Exchange(ref _firstCleanFrameTimestamp, 0);
                _discardAfterRetune = discardBuffers;
                _resetBeforeNextClean = true;
                if (clearAudio) _audio.ClearBuffered();
                if (completeRetune) _retuning = false;
            }
        }

        /// <summary>Replace the demodulator (e.g. after a sample rate change). Returns the new instance so the caller can re-apply settings.</summary>
        public FmDemodulator ReplaceDemodulator(int sampleRateHz)
        {
            _demodulator = new FmDemodulator(sampleRateHz, AudioSampleRate) { CaptureCleanAudio = _audioTap != null };
            return _demodulator;
        }

        public bool Start(IntPtr deviceHandle, uint sampleRateHz)
        {
            if (_dspRunning)
                return true;

            _audio.Start();

            if (!_usbBuffer.StartReadThread(deviceHandle, sampleRateHz))
            {
                _audio.Stop();
                return false;
            }

            Interlocked.Exchange(ref _buffersProcessed, 0);
            _dspRunning = true;
            _dspThread = new Thread(DspLoop)
            {
                Name = "RTL-SDR DSP Thread",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _dspThread.Start();
            return true;
        }

        internal bool ReaderBlocked => _usbBuffer.ReaderBlocked;

        /// <summary>Stops DSP first, then the USB reader. Check <see cref="ReaderBlocked"/> before closing the device.</summary>
        public void Stop()
        {
            _dspRunning = false;
            _dspThread?.Join(1000);
            _dspThread = null;
            _usbBuffer.Stop();
            _audio.Stop();
        }

        private void DspLoop()
        {
            while (_dspRunning)
            {
                if (!_usbBuffer.TryDequeue(out byte[]? iq, out int generation) || iq == null)
                {
                    Thread.Sleep(1);
                    continue;
                }

                ProcessIqBlock(iq, generation);
            }
        }

        private void ProcessIqBlock(byte[] iq, int generation)
        {
            lock (_retuneGate)
            {
                if (_retuning || generation != _usbBuffer.Generation) return;
                if (_discardAfterRetune > 0)
                {
                    _discardAfterRetune--;
                    return;
                }
                if (_resetBeforeNextClean)
                {
                    _demodulator.RequestReset();
                    _resetBeforeNextClean = false;
                }
            }

            float[]? audio = _demodulator.Demodulate(iq);
            lock (_retuneGate)
            {
                if (_retuning || generation != _usbBuffer.Generation) return;
                Interlocked.Increment(ref _buffersProcessed);
                if (_firstCleanFrameTimestamp == 0)
                    Interlocked.Exchange(ref _firstCleanFrameTimestamp, Stopwatch.GetTimestamp());
                _lastIqData = iq;
                if (audio is { Length: > 0 }) _audio.AddSamples(audio);

                var tap = _audioTap;
                if (tap != null)
                {
                    var clean = _demodulator.LastCleanAudio;
                    if (clean is { Length: > 0 })
                    {
                        try { tap(clean, _demodulator.LastCleanSquelchOpen); }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Audio tap failed: {ex.Message}"); }
                    }
                }
            }
        }

        public void Dispose()
        {
            Stop();
            _usbBuffer.Dispose();
            _audio.Dispose();
        }
    }
}
