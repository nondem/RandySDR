using NAudio.Wave;

namespace RandySDR
{
    public class AudioPlayer : IDisposable
    {
        private WaveOutEvent? _waveOut;
        private BufferedWaveProvider? _waveProvider;
        private readonly int _sampleRate;
        private long _totalSamplesAdded = 0;
        private bool _hasPlayedTestTone = false;
        private readonly object _audioLock = new();
        private bool _muted;
        private float _volume = 1f;
        private long _bufferOverruns;

        public AudioPlayer(int sampleRate = 48000)
        {
            _sampleRate = sampleRate;
        }

        public void Start()
        {
            if (_waveOut != null)
                return;

            _waveProvider = new BufferedWaveProvider(new WaveFormat(_sampleRate, 16, 1))
            {
                DiscardOnBufferOverflow = true,
                BufferLength = _sampleRate * 4 // 2 seconds of mono 16-bit audio
            };

            _waveOut = new WaveOutEvent
            {
                DesiredLatency = 100, // Standard latency for smooth playback
                NumberOfBuffers = 6   // More buffers for stability
            };

            _waveOut.Init(_waveProvider);
            // Windows can retain zero WinMM channel gain; mute and volume are applied to PCM here.
            _waveOut.Volume = 1f;
            _waveOut.Play();
            
            System.Diagnostics.Debug.WriteLine($"Audio output started: {_sampleRate}Hz, Latency=80ms, Buffers=4");
        }

        public void Stop()
        {
            _waveOut?.Stop();
            _waveOut?.Dispose();
            _waveOut = null;
            _waveProvider = null;
            _hasPlayedTestTone = false;
            
            System.Diagnostics.Debug.WriteLine($"Audio output stopped. Total samples: {_totalSamplesAdded}");
        }

        public void Dispose()
        {
            Stop();
        }

        public void ClearBuffered() => _waveProvider?.ClearBuffer();

        public void AddSamples(float[] samples)
        {
            if (samples.Length == 0)
                return;

            float volume;
            lock (_audioLock)
            {
                if (_waveProvider == null || _muted)
                    return;
                volume = _volume;
            }

            // Convert float samples to 16-bit PCM with soft clipping
            byte[] pcmData = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                // Soft clipping using tanh for smoother distortion
                float clipped = (float)Math.Tanh(samples[i]);
                short pcmSample = (short)Math.Clamp(clipped * volume * short.MaxValue, short.MinValue, short.MaxValue);
                pcmData[i * 2] = (byte)(pcmSample & 0xFF);
                pcmData[i * 2 + 1] = (byte)((pcmSample >> 8) & 0xFF);
            }

            long totalSamplesAdded;
            double bufferedSeconds;
            lock (_audioLock)
            {
                if (_waveProvider == null || _muted)
                    return;

                int samplesToAdd = pcmData.Length / 2;
                bool overrun = pcmData.Length > _waveProvider.BufferLength
                    || _waveProvider.BufferedBytes + pcmData.Length > _waveProvider.BufferLength;
                if (overrun)
                {
                    if (pcmData.Length > _waveProvider.BufferLength)
                    {
                        int skipBytes = pcmData.Length - _waveProvider.BufferLength;
                        pcmData = pcmData[skipBytes..];
                        samplesToAdd = pcmData.Length / 2;
                    }
                    _waveProvider.ClearBuffer();
                    long overruns = Interlocked.Increment(ref _bufferOverruns);
                    if (overruns == 1 || overruns % 100 == 0)
                        System.Diagnostics.Debug.WriteLine($"Audio buffer overrun; discarded stale audio ({overruns} total).");
                }

                _waveProvider.AddSamples(pcmData, 0, pcmData.Length);
                _totalSamplesAdded += samplesToAdd;
                totalSamplesAdded = _totalSamplesAdded;
                bufferedSeconds = _waveProvider.BufferedDuration.TotalSeconds;
            }

            if (totalSamplesAdded % 10000 == 0)
                System.Diagnostics.Debug.WriteLine($"Audio: {totalSamplesAdded} samples added, buffered: {bufferedSeconds:F2}s");
        }

        public void GenerateTestTone(int frequency = 440)
        {
            if (_waveProvider == null || _hasPlayedTestTone)
                return;

            _hasPlayedTestTone = true;

            // Generate 200ms of test tone
            int numSamples = _sampleRate / 5;
            float[] samples = new float[numSamples];
            
            for (int i = 0; i < numSamples; i++)
            {
                samples[i] = (float)Math.Sin(2 * Math.PI * frequency * i / _sampleRate) * 0.3f;
            }
            
            AddSamples(samples);
            System.Diagnostics.Debug.WriteLine($"Generated {frequency}Hz test tone");
        }

        public bool IsPlaying => _waveOut?.PlaybackState == PlaybackState.Playing;

        public bool Muted
        {
            get
            {
                lock (_audioLock)
                    return _muted;
            }
            set
            {
                lock (_audioLock)
                {
                    if (_muted == value)
                        return;

                    _muted = value;
                    if (value)
                        _waveProvider?.ClearBuffer();
                    else
                        _waveOut?.Play(); // Resume playback on unmute
                }
            }
        }

        public float Volume
        {
            get
            {
                lock (_audioLock)
                    return _volume;
            }
            set
            {
                lock (_audioLock)
                    _volume = Math.Clamp(value, 0f, 2f);
            }
        }
        
        public int BufferedBytes => _waveProvider?.BufferedBytes ?? 0;
        
        public TimeSpan BufferedDuration => _waveProvider?.BufferedDuration ?? TimeSpan.Zero;

        public long BufferOverruns => Interlocked.Read(ref _bufferOverruns);
    }
}
