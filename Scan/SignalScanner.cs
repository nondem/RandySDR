using System.Diagnostics;

namespace RandySDR
{
    public enum ScanState { Idle, Scanning, Locked }

    /// <summary>
    /// Frequency scanner state machine. Call <see cref="Tick"/> from the UI thread every ~20 ms.
    /// It never touches the device directly: it asks for retunes via the tune callback and reads
    /// I/Q from the running <see cref="ReceiverPipeline"/>.
    /// </summary>
    public sealed class SignalScanner
    {
        private const double HysteresisDb = 2.0;
        private const double DcOffsetHz = 300_000;
        private const double MinUsableFraction = 0.8;
        private const double WeatherExclusionStartHz = 162_350_000;
        private const double WeatherExclusionEndHz = 162_600_000;
        private const double MinAutoDb = 3;
        private const double MaxAutoDb = 40;
        private const double V4HfBoundaryHz = 28_800_000;
        private const int SkipRecheckMs = 30_000;
        private const int SkipMemoryMs = 1_800_000;
        private const double SameSignalHz = 12_500;
        private const int StreamTimeoutMs = 5_000;
        private const int MaxStreamRecoveries = 3;
        /// <summary>Sigma multiplier for automatic threshold calculation. Higher = more robust to noise spikes, lower = more sensitive.</summary>
        private const double AutoSigmas = 4;
        /// <summary>Minimum margin above median noise for automatic threshold.</summary>
        private const double AutoMinMarginDb = 3;
        /// <summary>Smoothing factor for threshold learning (0.5 = halfway, 0.8 = slower but smoother). Higher = faster convergence.</summary>
        private const double AutoSmoothing = 0.7;
        private double[] _hopThresholdDb = Array.Empty<double>();
        private double _autoThresholdDb = double.NaN;

        private readonly ScanSettings _s;
        private readonly Action<uint> _tune;
        private readonly Func<ReceiverPipeline?> _pipeline;
        private readonly Func<int> _sampleRate;
        private readonly HopMeasurement _meas = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Func<long> _now;
        private bool _startupSettling;

        private sealed record Hop(double CenterHz, int[] Channels, int RangeIndex);

        private enum Phase { Off, SettlingHop, SettlingLock, Locked }

        private Phase _phase = Phase.Off;
        private List<Hop> _hops = new();
        private double[] _channelHz = Array.Empty<double>();
        private bool[] _armed = Array.Empty<bool>();
        private long[] _retryAfterMs = Array.Empty<long>();
        private readonly List<(double Hz, long AtMs)> _recentSkips = new();
        private readonly List<(double Hz, long AtMs)> _dwellBreaks = new();
        private long _lastBufferProgressMs;
        private int _lastProgressBuffers;
        private int _streamRecoveries;
        private int _hopIndex;
        private long _tuneTimeMs;
        private long _tuneStartedTimestamp;
        private bool _cleanFrameRecorded;
        private double? _lastTunedHz;
        private int _extraSettleMs;
        private int _lastSeenBuffers;
        private int _lockedChannel = -1;
        private long _lockStartMs;
        private long _lastPresentMs;
        private IReadOnlyList<ScanRange>? _ranges;
        private int _currentRange = -1;
        private bool _bandSettling;

        public ScanState State => _phase == Phase.Off ? ScanState.Idle
            : (_phase == Phase.Locked || _phase == Phase.SettlingLock) ? ScanState.Locked : ScanState.Scanning;
        public bool IsStartupSettling => _phase != Phase.Off && _startupSettling;
        public bool IsBandSettling => _phase != Phase.Off && _bandSettling;
        public ScanRange? CurrentRange => _ranges != null && _currentRange >= 0 ? _ranges[_currentRange] : null;
        public double CurrentStepHz => CurrentRange?.StepKHz * 1000 ?? _s.StepKHz * 1000;
        public int LockedChannelIndex => _lockedChannel;

        /// <summary>Strength (dB above floor) per channel from the latest measurement; NaN if not yet measured.</summary>
        public double[] Strength { get; private set; } = Array.Empty<double>();
        public IReadOnlyList<double> ChannelHz => _channelHz;
        public double NoiseFloorDb { get; private set; } = double.NaN;

        /// <summary>Threshold in use: the learned automatic value (plus trim) when enabled and available, otherwise the manual one.</summary>
        public double EffectiveThresholdDb => _s.AutoThreshold && !double.IsNaN(_autoThresholdDb)
            ? Math.Clamp(_autoThresholdDb + _s.AutoTrimDb, MinAutoDb, MaxAutoDb)
            : _s.ThresholdDb;
        public bool AutoActive => _s.AutoThreshold && !double.IsNaN(_autoThresholdDb);
        public double CurrentHz { get; private set; }
        public double LockedStrengthDb { get; private set; }
        public int SweepCount { get; private set; }
        public double LockedHz => _lockedChannel >= 0 ? _channelHz[_lockedChannel] : 0;
        public double? LastHopToFirstCleanMs { get; private set; }

        /// <summary>A new signal was found and the receiver is now tuned to it: (Hz, dB above floor).</summary>
        public event Action<double, double>? SignalLocked;
        /// <summary>Scanning resumes after a lock: (Hz).</summary>
        public event Action<double>? SignalReleased;
        /// <summary>Strength array, floor or state changed; redraw status/graph.</summary>
        public event Action? Updated;
        /// <summary>A settled hop has a quiet centre; the value is the demodulator's in-channel level in dBFS.</summary>
        public event Action<float>? QuietChannelMeasured;
        public event Action<string, bool>? StreamProblem;
        public event Action<ScanRange>? RangeChanged;
        public event Action<double>? TuneStarting;
        public event Action<double>? TuneCompleted;
        public Func<double>? AdditionalReleaseHoldSeconds { get; set; }

        public SignalScanner(ScanSettings settings, Action<uint> tune, Func<ReceiverPipeline?> pipeline, Func<int> sampleRate)
            : this(settings, tune, pipeline, sampleRate, null)
        {
        }

        internal SignalScanner(ScanSettings settings, Action<uint> tune, Func<ReceiverPipeline?> pipeline,
            Func<int> sampleRate, Func<long>? now)
        {
            _s = settings;
            _tune = tune;
            _pipeline = pipeline;
            _sampleRate = sampleRate;
            _now = now ?? (() => _clock.ElapsedMilliseconds);
        }

        public bool Start(out string error, IReadOnlyList<ScanRange>? ranges = null)
        {
            error = "";
            var pipeline = _pipeline();
            if (pipeline == null)
            {
                error = "Start streaming before scanning.";
                return false;
            }
            if (_s.SettleMs is < 0 or > 5000 || _s.PostRetuneDiscardBuffers is < 0 or > 16
                || _s.PathChangeExtraSettleMs is < 0 or > 2000)
            {
                error = "Invalid settling settings: settle must be 0-5000 ms, discarded buffers 0-16, and path-change extra 0-2000 ms.";
                return false;
            }
            
            // Pre-calculate values to avoid repeated computation
            var planRanges = ranges?.ToArray() ?? new[] { new ScanRange(_s.PresetName, _s.StartMHz, _s.StopMHz, _s.StepKHz, _s.UseCbChannels) };
            if (planRanges.Length == 0 || planRanges.Any(r => !double.IsFinite(r.StartMHz) || !double.IsFinite(r.StopMHz)
                || !double.IsFinite(r.StepKHz) || r.StopMHz <= r.StartMHz || r.StepKHz <= 0))
            {
                error = "Stop frequency must be above start, and step must be positive.";
                return false;
            }
            
            if (planRanges.Any(r => r.UseCbChannels && (r.StartMHz != CbChannels.StartHz / 1e6 || r.StopMHz != CbChannels.StopHz / 1e6 || r.StepKHz != 10)))
            {
                error = "The CB channel plan requires 26.065–28.305 MHz and a 10 kHz step. Select the CB preset again.";
                return false;
            }

            bool starting = _phase == Phase.Off;
            _ranges = planRanges;
            BuildPlan();
            _hopThresholdDb = Enumerable.Repeat(double.NaN, _hops.Count).ToArray();
            if (_channelHz.Length == 0)
            {
                error = "No channels in range.";
                return false;
            }

            SweepCount = 0;
            _hopIndex = 0;
            _currentRange = -1;
            _bandSettling = false;
            _lockedChannel = -1;
            _lastBufferProgressMs = _now();
            _lastProgressBuffers = pipeline.BuffersProcessed;
            _streamRecoveries = 0;
            if (starting)
            {
                _startupSettling = true;
            }
            BeginHop();
            return true;
        }

        public void Stop()
        {
            _phase = Phase.Off;
            _startupSettling = false;
            _bandSettling = false;
            _lockedChannel = -1;
            Updated?.Invoke();
        }

        /// <summary>Supply the receiver's current frequency before starting a scan.</summary>
        public void SetKnownFrequency(double hz)
        {
            if (_phase != Phase.Off) throw new InvalidOperationException("Cannot replace the known frequency during a scan.");
            if (!double.IsFinite(hz) || hz <= 0) throw new ArgumentOutOfRangeException(nameof(hz));
            _lastTunedHz = hz;
        }

        /// <summary>Apply a user-initiated gain, AGC, or sampling-path change while holding publication.</summary>
        public void ApplyReceivePathChange(Action change)
        {
            ArgumentNullException.ThrowIfNull(change);
            if (_phase == Phase.Off) { change(); return; }
            bool locked = State == ScanState.Locked;
            _phase = locked ? Phase.SettlingLock : Phase.SettlingHop;
            IssueTune(CurrentHz, change, forcePathChange: true);
            Updated?.Invoke();
        }

        /// <summary>Leave the locked signal and continue scanning (the channel is ignored until it drops below threshold).</summary>
        public void Resume()
        {
            if (_phase != Phase.Locked && _phase != Phase.SettlingLock) return;
            int ch = _lockedChannel;
            double hz = _channelHz[ch];
            // Neighbouring grid points on fine rasters see the same carrier; disarm them too.
            for (int i = 0; i < _channelHz.Length; i++)
                if (CurrentRange?.UseCbChannels == true ? i == ch : Math.Abs(_channelHz[i] - hz) <= 12_500) _armed[i] = false;
            _dwellBreaks.RemoveAll(b => Math.Abs(b.Hz - hz) < SameSignalHz);
            _lockedChannel = -1;
            SignalReleased?.Invoke(hz);
            BeginHop(); // re-measure the same hop: other channels in it may also be active
        }

        /// <summary>
        /// Temporarily skip an automatically screened channel, then revisit it even if its carrier remains.
        /// Each repeat skip within thirty minutes doubles the wait, up to eight minutes.
        /// </summary>
        public void ResumeAfterAutomaticSkip() => CoolDownLockedChannel(_recentSkips, 4);

        /// <summary>
        /// Take a break from a channel that has been held too long. The wait doubles (up to four minutes)
        /// only while the carrier keeps coming back without ever dropping, as a broadcast does.
        /// </summary>
        public void ResumeAfterMaxDwell() => CoolDownLockedChannel(_dwellBreaks, 3);

        /// <summary>The channel carries real traffic: forget its skip history and end any skip cooldown.</summary>
        public void ForgetSkips(double hz)
        {
            _recentSkips.RemoveAll(skip => Math.Abs(skip.Hz - hz) < SameSignalHz);
            for (int i = 0; i < _channelHz.Length; i++)
                if (Math.Abs(_channelHz[i] - hz) < SameSignalHz) _retryAfterMs[i] = 0;
        }

        private void CoolDownLockedChannel(List<(double Hz, long AtMs)> history, int maxDoublings)
        {
            if (_phase != Phase.Locked && _phase != Phase.SettlingLock) return;
            int ch = _lockedChannel;
            double hz = _channelHz[ch];
            long now = _now();
            history.RemoveAll(skip => now - skip.AtMs > SkipMemoryMs);
            int repeats = Math.Min(maxDoublings, history.Count(skip => Math.Abs(skip.Hz - hz) < SameSignalHz));
            history.Add((hz, now));
            long retryAt = now + (SkipRecheckMs << repeats);
            // Stop short of 12.5 kHz so the adjacent voice channel stays available.
            for (int i = 0; i < _channelHz.Length; i++)
                if (CurrentRange?.UseCbChannels == true ? i == ch : Math.Abs(_channelHz[i] - hz) < SameSignalHz)
                    _retryAfterMs[i] = retryAt;
            _lockedChannel = -1;
            SignalReleased?.Invoke(hz);
            BeginHop();
        }

        private void BuildPlan()
        {
            _ranges ??= new[] { new ScanRange(_s.PresetName, _s.StartMHz, _s.StopMHz, _s.StepKHz, _s.UseCbChannels) };
            var channels = new List<double>();
            double usable = _sampleRate() * MinUsableFraction;
            _hops = new List<Hop>();
            for (int rangeIndex = 0; rangeIndex < _ranges.Count; rangeIndex++)
            {
                var range = _ranges[rangeIndex];
                double stepHz = range.StepKHz * 1000;
                double startHz = range.StartMHz * 1e6;
                int n = (int)Math.Floor((range.StopMHz * 1e6 - startHz) / stepHz + 1e-6) + 1;
                var rangeChannels = range.UseCbChannels
                    ? CbChannels.FrequenciesHz.Select(hz => (double)hz).ToArray()
                    : Enumerable.Range(0, n).Select(i => startHz + i * stepHz).ToArray();
                if (range.PresetName == ScanSettings.LawEnforcementVhfPresetName
                    && range.StartMHz == 136 && range.StopMHz == 174 && range.StepKHz == 1.25 && !range.UseCbChannels)
                    rangeChannels = rangeChannels.Where(hz => hz < WeatherExclusionStartHz || hz > WeatherExclusionEndHz).ToArray();
                // 162.400 is the continuous NOAA weather broadcast, not a marine channel.
                if (range.PresetName == ScanSettings.MarineVhfPresetName)
                    rangeChannels = rangeChannels.Where(hz => Math.Abs(hz - 162_400_000) > 1).ToArray();
                int offset = channels.Count;
                channels.AddRange(rangeChannels);
                n = rangeChannels.Length;
                if (_s.Method == ScanMethod.TuneEachChannel || stepHz > usable)
                {
                    double off = Math.Min(DcOffsetHz, _sampleRate() / 4.0);
                    if (_s.Method == ScanMethod.WidebandFft) off = 0;
                    for (int i = 0; i < n; i++)
                        _hops.Add(new Hop(rangeChannels[i] + off, new[] { offset + i }, rangeIndex));
                    continue;
                }

                int idx = 0;
                double halfStep = stepHz / 2;
                double usableHalf = usable / 2;
                while (idx < n)
                {
                    double center = rangeChannels[idx] - halfStep + usableHalf;
                    var list = new List<int>();
                    for (int j = idx; j < n && Math.Abs(rangeChannels[j] - center) <= usableHalf - halfStep + 1; j++)
                        list.Add(offset + j);
                    if (list.Count == 0) list.Add(offset + idx);
                    _hops.Add(new Hop(center, list.ToArray(), rangeIndex));
                    idx += list.Count;
                }
            }
            var order = Enumerable.Range(0, channels.Count).OrderBy(i => channels[i]).ToArray();
            var map = new int[order.Length];
            for (int i = 0; i < order.Length; i++) map[order[i]] = i;
            _channelHz = order.Select(i => channels[i]).ToArray();
            _hops = _hops.Select(h => h with { Channels = h.Channels.Select(i => map[i]).ToArray() }).ToList();
            _armed = Enumerable.Repeat(true, order.Length).ToArray();
            _retryAfterMs = new long[order.Length];
            Strength = Enumerable.Repeat(double.NaN, order.Length).ToArray();
            _autoThresholdDb = double.NaN;
        }

        private void BeginHop()
        {
            var hop = _hops[_hopIndex];
            if (hop.RangeIndex != _currentRange)
            {
                _bandSettling = _currentRange >= 0 && _ranges!.Count > 1;
                _currentRange = hop.RangeIndex;
                var known = _hops.Select((h, i) => (h, i))
                    .Where(x => x.h.RangeIndex == _currentRange && !double.IsNaN(_hopThresholdDb[x.i]))
                    .Select(x => _hopThresholdDb[x.i]).OrderBy(x => x).ToArray();
                _autoThresholdDb = known.Length == 0 ? double.NaN : known[known.Length / 2];
                NoiseFloorDb = double.NaN;
                RangeChanged?.Invoke(_ranges![_currentRange]);
            }
            CurrentHz = hop.CenterHz;
            IssueTune(hop.CenterHz);
            _phase = Phase.SettlingHop;
            Updated?.Invoke();
        }

        private void IssueTune(double hz, Action? pathChange = null, bool forcePathChange = false)
        {
            var p = _pipeline();
            bool crossedHfBoundary = _lastTunedHz is double previous
                && (previous < V4HfBoundaryHz) != (hz < V4HfBoundaryHz);
            _extraSettleMs = forcePathChange || crossedHfBoundary ? _s.PathChangeExtraSettleMs : 0;
            _tuneStartedTimestamp = Stopwatch.GetTimestamp();
            _cleanFrameRecorded = false;
            TuneStarting?.Invoke(hz);
            p?.BeginRetune();
            pathChange?.Invoke();
            _tune((uint)Math.Round(hz));
            TuneCompleted?.Invoke(hz);
            p?.CompleteRetune(_s.PostRetuneDiscardBuffers);
            _lastSeenBuffers = p?.BuffersProcessed ?? 0;
            _tuneTimeMs = _now();
            _lastTunedHz = hz;
        }

        public void Tick()
        {
            if (_phase == Phase.Off) return;

            var p = _pipeline();
            if (p == null) { Stop(); return; }

            long now = _now();
            if (p.BuffersProcessed != _lastProgressBuffers)
            {
                _lastProgressBuffers = p.BuffersProcessed;
                _lastBufferProgressMs = now;
                _streamRecoveries = 0;
            }
            else if (now - _lastBufferProgressMs >= StreamTimeoutMs)
            {
                _lastBufferProgressMs = now;
                if (_streamRecoveries++ >= MaxStreamRecoveries)
                {
                    StreamProblem?.Invoke("Receiver stopped delivering samples; scan halted.", true);
                    if (_phase != Phase.Off) Stop();
                    return;
                }
                IssueTune(CurrentHz);
                StreamProblem?.Invoke($"Receiver stalled; retrying stream reset ({_streamRecoveries}/{MaxStreamRecoveries}).", false);
                return;
            }
            long firstClean = p.FirstCleanFrameTimestamp;
            if (!_cleanFrameRecorded && firstClean >= _tuneStartedTimestamp && p.LastIqData != null)
            {
                LastHopToFirstCleanMs = (firstClean - _tuneStartedTimestamp) * 1000.0 / Stopwatch.Frequency;
                _cleanFrameRecorded = true;
            }
            bool settled = _cleanFrameRecorded && p.LastIqData != null
                && now - _tuneTimeMs >= _s.SettleMs + _extraSettleMs;
            if (_startupSettling && settled)
            {
                _startupSettling = false;
                Updated?.Invoke();
            }

            switch (_phase)
            {
                case Phase.SettlingHop:
                    if (settled) { _bandSettling = false; MeasureHop(p); }
                    break;
                case Phase.SettlingLock:
                    if (settled)
                    {
                        _phase = Phase.Locked;
                        _lockStartMs = _lastPresentMs = now;
                    }
                    break;
                case Phase.Locked:
                    // Only measure locked signals if there are new buffers to process
                    if (p.BuffersProcessed != _lastSeenBuffers)
                    {
                        _lastSeenBuffers = p.BuffersProcessed;
                        MeasureLocked(p, now);
                    }
                    break;
            }
        }

        private void MeasureHop(ReceiverPipeline p)
        {
            var iq = p.LastIqData;
            if (iq == null || !_meas.Measure(iq, _sampleRate()))
                return;

            var hop = _hops[_hopIndex];
            double stepHz = CurrentStepHz;
            double floor = _meas.NoiseFloorDb(Math.Clamp(stepHz, 25_000, 100_000));
            NoiseFloorDb = floor;
            // Fine grids (e.g. 5 kHz) are narrower than an NFM signal; measure over at least one voice-channel width.
            double widthHz = CurrentRange?.UseCbChannels == true ? 10_000 : Math.Max(stepHz, 12_500);
            LearnThreshold(floor, widthHz);
            double threshold = EffectiveThresholdDb;

            double centreAboveFloor = HopMeasurement.ToDb(_meas.CentredChannelPower(25_000)) - floor;
            float channelDb = p.Demodulator.ChannelDb;
            if (centreAboveFloor < threshold - HysteresisDb && float.IsFinite(channelDb) && channelDb > -119f)
                QuietChannelMeasured?.Invoke(channelDb);

            int best = -1;
            double bestDb = double.NegativeInfinity;
            
            // Optimize: pre-calculate values that are used multiple times
            var hopChannels = hop.Channels;
            var channelHz = _channelHz;
            var armed = _armed;
            var lockouts = _s.LockoutsMHz;
            
            for (int i = 0; i < hopChannels.Length; i++)
            {
                int ch = hopChannels[i];
                double db = HopMeasurement.ToDb(_meas.ChannelPower(channelHz[ch] - hop.CenterHz, widthHz)) - floor;
                Strength[ch] = db;

                if (db < threshold - HysteresisDb)
                    armed[ch] = true;
            }

            // On grids finer than a voice channel, neighbours see the same signal; lock the channel at its centre,
            // and never on the edge of a signal whose own channel is cooling down or locked out.
            bool fineGrid = stepHz < widthHz;
            foreach (int ch in hopChannels)
            {
                if (Strength[ch] < threshold || Strength[ch] <= bestDb) continue;
                int target = ch;
                if (fineGrid)
                {
                    double centre = hop.CenterHz + _meas.SignalCentre(channelHz[ch] - hop.CenterHz, 8_000, floor);
                    foreach (int other in hopChannels)
                        if (Math.Abs(channelHz[other] - centre) < Math.Abs(channelHz[target] - centre))
                            target = other;
                }
                if (Strength[target] >= threshold && armed[target] && _now() >= _retryAfterMs[target]
                    && !IsLockedOut(channelHz[target]))
                {
                    best = target;
                    bestDb = Strength[ch];
                }
            }
            Updated?.Invoke();

            if (best >= 0)
            {
                Lock(best, Strength[best]);
                return;
            }

            _hopIndex++;
            if (_hopIndex >= _hops.Count)
            {
                _hopIndex = 0;
                SweepCount++;
            }
            BeginHop();
        }

        /// <summary>Updates this hop's automatic threshold (median + max(5 sigma, 4 dB) of the noise blocks) and pools all hops by their median.</summary>
        private void LearnThreshold(double floorDb, double widthHz)
        {
            var (median, sigma, count) = _meas.NoiseSpread(widthHz, floorDb);
            if (count < 8 || _hopIndex >= _hopThresholdDb.Length) return;

            double t = median + Math.Max(AutoSigmas * sigma, AutoMinMarginDb);
            double prev = _hopThresholdDb[_hopIndex];
            _hopThresholdDb[_hopIndex] = double.IsNaN(prev) ? t : prev + AutoSmoothing * (t - prev);

            // Only recalculate the auto threshold if we have enough data points
            var known = _hops.Select((h, i) => (h, i))
                .Where(x => x.h.RangeIndex == _currentRange && !double.IsNaN(_hopThresholdDb[x.i]))
                .Select(x => _hopThresholdDb[x.i]).ToArray();
            if (known.Length > 0)
            {
                Array.Sort(known);
                _autoThresholdDb = known[known.Length / 2];
            }
        }

        private void Lock(int ch, double db)
        {
            _lockedChannel = ch;
            LockedStrengthDb = db;
            CurrentHz = _channelHz[ch];
            IssueTune(CurrentHz);
            _phase = Phase.SettlingLock;
            SignalLocked?.Invoke(CurrentHz, db);
            Updated?.Invoke();
        }

        private void MeasureLocked(ReceiverPipeline p, long now)
        {
            var iq = p.LastIqData;
            if (iq == null || !_meas.Measure(iq, _sampleRate()))
                return;

            double stepHz = CurrentStepHz;
            double floor = _meas.NoiseFloorDb(Math.Clamp(stepHz, 25_000, 100_000));
            NoiseFloorDb = floor;
            double widthHz = CurrentRange?.UseCbChannels == true ? 10_000 : Math.Max(stepHz, 12_500);
            double db = HopMeasurement.ToDb(_meas.CentredChannelPower(widthHz)) - floor;
            LockedStrengthDb = db;
            Strength[_lockedChannel] = db;

            if (db >= EffectiveThresholdDb - HysteresisDb)
                _lastPresentMs = now;

            // Pre-calculate hold mode values to avoid repeated computation
            var holdMode = _s.Hold;
            double holdSeconds = _s.HoldSeconds;
            
            bool release = holdMode switch
            {
                HoldMode.UntilSignalDrops => now - _lastPresentMs >=
                    (holdSeconds + Math.Clamp(AdditionalReleaseHoldSeconds?.Invoke() ?? 0, 0, 10)) * 1000,
                HoldMode.FixedTime => now - _lockStartMs >= holdSeconds * 1000,
                _ => false
            };

            Updated?.Invoke();
            if (release) Resume();
        }

        /// <summary>Optional second lockout source (the robot's auto-lockouts). Called on the UI thread; must be cheap.</summary>
        public Func<double, bool>? ExtraLockout { get; set; }

        private bool IsLockedOut(double hz)
        {
            if (ExtraLockout?.Invoke(hz) == true) return true;

            // Pre-calculate the tolerance to avoid repeated computation
            double tol = Math.Max(CurrentStepHz / 2, 5_000);
            
            // Use a more efficient search for lockouts - cache the lockouts array
            var lockouts = _s.LockoutsMHz;
            int count = lockouts.Count;
            
            // Early exit if no lockouts
            if (count == 0) return false;
            
            // Use direct indexing instead of foreach for better performance
            for (int i = 0; i < count; i++)
            {
                if (Math.Abs(lockouts[i] * 1e6 - hz) < tol) 
                    return true;
            }
            return false;
        }
    }
}
