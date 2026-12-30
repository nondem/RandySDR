// ClipRecorder - turns the pre-squelch audio tap into WAV clips, split at the maximum length.
// Enqueue() runs on the DSP thread and only copies into a bounded queue; all file I/O happens on the recorder's own thread.
using System.Collections.Concurrent;

namespace RandySDR
{
    public sealed record ClipInfo(long LockId, double Hz, string Mode, double StrengthDb, double? ScanStepHz = null);

    public enum SignalKind { Unknown, AnalogVoice, DigitalVoice, DataBurst, CarrierSpur, Noise }

    public sealed record ClipResult(
        ClipInfo Info, string Path, DateTime StartUtc, double DurationSec, double OpenSec,
        string EndReason, bool Deleted, SignalKind? SignalKind = null, string? DecodeSummary = null,
        double? SquelchTailStartSec = null);

    public sealed class ClipRecorder : IDisposable
    {
        public const int SampleRate = ReceiverPipeline.AudioSampleRate;

        private enum Kind { Audio, Begin, End, Sync, Quit }
        private sealed record BufferedAudio(float[] Samples, bool SquelchOpen);
        private sealed record Item(Kind Kind, float[]? Audio = null, bool SquelchOpen = true, ClipInfo? Info = null, string? Reason = null, ManualResetEventSlim? Done = null, double? ScreenerSeconds = null,
            BufferedAudio[]? PreRoll = null, DateTime? StartUtc = null, double ConfirmationSeconds = 0, long DroppedAtStart = 0);
        private sealed record ScreeningState(long LockId, string Status, string? Reason);
        private sealed record ActivityState(long LockId, bool HeardSpeech, double SecondsWithoutSpeech);

        private readonly BlockingCollection<Item> _queue = new(new ConcurrentQueue<Item>());
        private readonly Thread _thread;
        private readonly Func<string> _folder;
        private readonly Func<int> _maxClipSec;
        private readonly Func<double> _minFreeGb;
        private readonly Func<bool> _speechSkipEnabled;
        private readonly Func<double> _speechSkipSeconds;
        private readonly Func<long> _now;
        private readonly Func<double> _preRollSeconds;
        private readonly Func<double> _confirmationSeconds;
        private readonly object _captureGate = new();
        private readonly LinkedList<BufferedAudio> _preRoll = new();
        private int _preRollSamples;
        private double? _captureHz;
        private bool _captureEnabled;

        // Worker-thread state
        private WavClipWriter? _writer;
        private ClipInfo? _info;
        private DateTime _segStart;
        private long _openSamples;
        private long _lastOpenEndSample;
        private volatile bool _segmentOpen;
        private SpeechSkipDetector? _speechDetector;
        private SpeechSkipDetector? _closedSquelchDetector;
        private bool _lastAudioWasOpen;
        private ScreenerDetector? _screener;
        private volatile ScreeningState? _screening;
        private SpeechActivityTracker? _activity;
        private volatile ActivityState? _activityState;
        private DateTime _nextDiskRetry;
        private List<BufferedAudio>? _pendingStart;
        private long _pendingLiveSamples;
        private long _confirmationSamples;
        private DateTime _pendingStartUtc;
        private bool _pendingHasSignal;
        private long _pendingDroppedAtStart;

        private long _dropped;
        private volatile bool _lockActive;
        private long _lockStartTick;
        private long _lastOpenTick;
        private long _lastAudioTick;
        private long _openSamplesLive;
        private long _droppedAtLock;
        private long _currentLockId;
        private long _staleLockId = -1;
        private long _pendingAudioBlocks;
        private int _audioSubmission;
        private volatile bool _speechSkipDue;
        private volatile bool _speechSkipEligible;
        private volatile bool _squelchSkipSafe;
        private volatile bool _captureInterrupted;
        private volatile string? _discardError;

        public long DroppedBlocks => Interlocked.Read(ref _dropped);
        public bool IsRecording => _lockActive;
        public bool IsWriting => _segmentOpen;
        public double LockAgeSeconds => _lockActive ? (_now() - Interlocked.Read(ref _lockStartTick)) / 1000.0 : 0;
        public double LockOpenSeconds => Interlocked.Read(ref _openSamplesLive) / (double)SampleRate;
        public bool SquelchInactiveFor(double seconds) =>
            _lockActive && !_captureInterrupted && _squelchSkipSafe && Interlocked.Read(ref _pendingAudioBlocks) == 0
            && Interlocked.Read(ref _dropped) == Interlocked.Read(ref _droppedAtLock)
            && _now() - Interlocked.Read(ref _lastAudioTick) < 1000
            && _now() - Interlocked.Read(ref _lastOpenTick) > seconds * 1000;
        public string? LastError { get; private set; }
        public string? DiscardError => _discardError;
        public bool SpeechSkipDue => _lockActive && _speechSkipEligible && _speechSkipDue && Interlocked.Read(ref _pendingAudioBlocks) == 0
            && Interlocked.Read(ref _dropped) == Interlocked.Read(ref _droppedAtLock);
        /// <summary>The screener heard only junk for a long stretch; leave the channel but keep the clip.</summary>
        public bool StaleInterferenceDue => _lockActive && !_captureInterrupted
            && _staleLockId == Interlocked.Read(ref _currentLockId);
        /// <summary>Speech has been positively identified at least once during this lock.</summary>
        public bool HeardSpeech => _lockActive && _activityState is { HeardSpeech: true } state
            && state.LockId == Interlocked.Read(ref _currentLockId);
        public bool NoSpeechFor(double seconds) => _lockActive && !_captureInterrupted
            && _activityState is { } state && state.LockId == Interlocked.Read(ref _currentLockId)
            && state.SecondsWithoutSpeech >= seconds;
        public string? ScreeningStatus => _lockActive && _screening is { } state
            && state.LockId == Interlocked.Read(ref _currentLockId)
                ? _captureInterrupted ? "continuing: receiver retuned"
                : Interlocked.Read(ref _dropped) != Interlocked.Read(ref _droppedAtLock)
                    ? "continuing: recorder dropped audio" : state.Status
                : null;
        public string? ScreeningReason => _lockActive && _screening is { } state
            && state.LockId == Interlocked.Read(ref _currentLockId) && !_captureInterrupted
            && Interlocked.Read(ref _pendingAudioBlocks) == 0
            && Interlocked.Read(ref _dropped) == Interlocked.Read(ref _droppedAtLock) ? state.Reason : null;

        /// <summary>Raised on the recorder thread when a clip file is closed.</summary>
        public event Action<ClipResult>? ClipCompleted;
        public event Action<ClipInfo, string>? ClipDropped;

        public ClipRecorder(Func<string> folder, Func<int> maxClipSec, Func<double> minFreeGb,
            Func<bool>? speechSkipEnabled = null, Func<double>? speechSkipSeconds = null, Func<long>? now = null,
            Func<double>? preRollSeconds = null, Func<double>? confirmationSeconds = null)
        {
            _folder = folder;
            _maxClipSec = maxClipSec;
            _minFreeGb = minFreeGb;
            _speechSkipEnabled = speechSkipEnabled ?? (() => false);
            _speechSkipSeconds = speechSkipSeconds ?? (() => 10);
            _now = now ?? (() => Environment.TickCount64);
            _preRollSeconds = preRollSeconds ?? (() => 1);
            _confirmationSeconds = confirmationSeconds ?? (() => 0.25);
            _thread = new Thread(Run) { IsBackground = true, Name = "ClipRecorder" };
            _thread.Start();
        }

        public void Begin(ClipInfo info, double? screenerSeconds = null)
        {
            lock (_captureGate)
            {
                var preRoll = _captureEnabled && _captureHz == info.Hz ? _preRoll.ToArray() : Array.Empty<BufferedAudio>();
                int preRollSamples = preRoll.Sum(b => b.Samples.Length);
                _preRoll.Clear();
                _preRollSamples = 0;
                _lockActive = true;
                Interlocked.Exchange(ref _lockStartTick, _now());
                Interlocked.Exchange(ref _lastOpenTick, _now());
                Interlocked.Exchange(ref _lastAudioTick, _now());
                Interlocked.Exchange(ref _openSamplesLive, 0);
                Interlocked.Exchange(ref _droppedAtLock, Interlocked.Read(ref _dropped));
                Interlocked.Exchange(ref _currentLockId, info.LockId);
                _speechSkipEligible = _speechSkipEnabled();
                _speechSkipDue = false;
                _squelchSkipSafe = false;
                _captureInterrupted = false;
                _screening = screenerSeconds.HasValue ? new ScreeningState(info.LockId, "analyzing", null) : null;
                double confirmation = _confirmationSeconds();
                if (!double.IsFinite(confirmation) || confirmation < 0 || confirmation > 2)
                {
                    LastError = "Invalid confirmation duration; expected 0 to 2 seconds.";
                    confirmation = 0.25;
                }
                Post(new Item(Kind.Begin, Info: info, ScreenerSeconds: screenerSeconds, PreRoll: preRoll,
                    StartUtc: DateTime.UtcNow.AddSeconds(-preRollSamples / (double)SampleRate), ConfirmationSeconds: confirmation,
                    DroppedAtStart: Interlocked.Read(ref _dropped)));
            }
        }

        public void End(string reason)
        {
            lock (_captureGate)
            {
                _lockActive = false;
                Post(new Item(Kind.End, Reason: reason));
            }
        }

        public void PrepareTune(double hz)
        {
            lock (_captureGate)
            {
                _captureEnabled = false;
                if (_lockActive)
                {
                    _captureInterrupted = true;
                    _speechSkipEligible = false;
                    _squelchSkipSafe = false;
                }
                if (_captureHz != hz)
                {
                    _preRoll.Clear();
                    _preRollSamples = 0;
                }
                _captureHz = double.IsFinite(hz) ? hz : null;
            }
        }

        public void CompleteTune(double hz)
        {
            lock (_captureGate)
                _captureEnabled = _captureHz == hz;
        }

        public void ClearPreRoll()
        {
            lock (_captureGate)
            {
                _preRoll.Clear();
                _preRollSamples = 0;
            }
        }

        public bool TryRejectScreened(out string? reason)
        {
            reason = null;
            if (ScreeningReason == null || Interlocked.CompareExchange(ref _audioSubmission, 1, 0) != 0)
                return false;
            try
            {
                reason = ScreeningReason;
                if (reason == null) return false;
                End("screened-" + reason);
                return true;
            }
            finally { Volatile.Write(ref _audioSubmission, 0); }
        }

        public void InvalidateSpeechSkip() => _speechSkipEligible = false;

        /// <summary>DSP-thread entry point. Never blocks; drops the block (and counts it) when the queue is full.</summary>
        public void Enqueue(float[] block, bool squelchOpen)
        {
            if (Interlocked.CompareExchange(ref _audioSubmission, 1, 0) != 0)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            try
            {
                if (!Monitor.TryEnter(_captureGate))
                {
                    Interlocked.Increment(ref _dropped);
                    return;
                }
                try
                {
                    if (!_lockActive)
                    {
                        if (_captureEnabled) CapturePreRoll(block, squelchOpen);
                        return;
                    }
                    Interlocked.Exchange(ref _lastAudioTick, _now());
                    if (squelchOpen)
                    {
                        Interlocked.Add(ref _openSamplesLive, block.Length);
                        Interlocked.Exchange(ref _lastOpenTick, _now());
                    }
                    if (Interlocked.Increment(ref _pendingAudioBlocks) > 600)
                    {
                        Interlocked.Decrement(ref _pendingAudioBlocks);
                        Interlocked.Increment(ref _dropped);
                        return;
                    }
                    if (!_queue.TryAdd(new Item(Kind.Audio, (float[])block.Clone(), squelchOpen)))
                    {
                        Interlocked.Decrement(ref _pendingAudioBlocks);
                        Interlocked.Increment(ref _dropped);
                    }
                }
                finally { Monitor.Exit(_captureGate); }
            }
            finally { Volatile.Write(ref _audioSubmission, 0); }
        }

        private void CapturePreRoll(float[] block, bool squelchOpen)
        {
            double seconds = _preRollSeconds();
            if (!double.IsFinite(seconds) || seconds < 0 || seconds > 5)
            {
                LastError = "Invalid pre-roll duration; expected 0 to 5 seconds.";
                _preRoll.Clear();
                _preRollSamples = 0;
                return;
            }
            int limit = (int)(seconds * SampleRate);
            if (limit == 0) { _preRoll.Clear(); _preRollSamples = 0; return; }
            int count = Math.Min(block.Length, limit);
            if (count == 0) return;
            _preRoll.AddLast(new BufferedAudio(block[(block.Length - count)..], squelchOpen));
            _preRollSamples += count;
            while (_preRollSamples > limit)
            {
                var first = _preRoll.First!;
                int excess = _preRollSamples - limit;
                if (first.Value.Samples.Length <= excess)
                {
                    _preRollSamples -= first.Value.Samples.Length;
                    _preRoll.RemoveFirst();
                }
                else
                {
                    first.Value = first.Value with { Samples = first.Value.Samples[excess..] };
                    _preRollSamples -= excess;
                }
            }
        }

        /// <summary>Blocks until everything queued so far has been processed (used by tests and shutdown).</summary>
        public void Drain()
        {
            using var done = new ManualResetEventSlim();
            if (_queue.IsAddingCompleted) return;
            try { _queue.Add(new Item(Kind.Sync, Done: done)); } catch (InvalidOperationException) { return; }
            done.Wait(10_000);
        }

        private void Post(Item item)
        {
            try { _queue.Add(item); } catch (InvalidOperationException) { }
        }

        private void Run()
        {
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                try
                {
                    switch (item.Kind)
                    {
                        case Kind.Begin:
                            CommitPending();
                            if (_segmentOpen) CloseSegment("new-lock");
                            _info = item.Info;
                            _speechDetector = new SpeechSkipDetector(SampleRate);
                            _closedSquelchDetector = new SpeechSkipDetector(SampleRate);
                            _activity = new SpeechActivityTracker(SampleRate);
                            _lastAudioWasOpen = false;
                            _screener = item.ScreenerSeconds is double seconds ? new ScreenerDetector(SampleRate, seconds) : null;
                            _nextDiskRetry = DateTime.MinValue;
                            _pendingStart = item.PreRoll?.ToList() ?? new List<BufferedAudio>();
                            _pendingLiveSamples = 0;
                            _confirmationSamples = (long)(item.ConfirmationSeconds * SampleRate);
                            _pendingStartUtc = item.StartUtc ?? DateTime.UtcNow;
                            _pendingHasSignal = false;
                            _pendingDroppedAtStart = item.DroppedAtStart;
                            break;
                        case Kind.End:
                            CommitPending(item.Reason == "released");
                            CloseSegment(item.Reason ?? "released");
                            _info = null;
                            _speechDetector = null;
                            _closedSquelchDetector = null;
                            _activity = null;
                            _screener = null;
                            _speechSkipDue = false;
                            break;
                        case Kind.Audio:
                            try
                            {
                                if (_pendingStart != null)
                                {
                                    _pendingStart.Add(new BufferedAudio(item.Audio!, item.SquelchOpen));
                                    _pendingLiveSamples += item.Audio!.Length;
                                    if (!_pendingHasSignal) _pendingHasSignal = item.Audio.Any(sample => sample != 0);
                                    if (_pendingLiveSamples >= _confirmationSamples) CommitPending();
                                }
                                else HandleAudio(item.Audio!, item.SquelchOpen);
                            }
                            finally { Interlocked.Decrement(ref _pendingAudioBlocks); }
                            break;
                        case Kind.Sync:
                            item.Done!.Set();
                            break;
                        case Kind.Quit:
                            CommitPending();
                            CloseSegment("shutdown");
                            _info = null;
                            return;
                    }
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    System.Diagnostics.Debug.WriteLine($"ClipRecorder error: {ex.Message}");
                    _screener?.Invalidate();
                    if (_info != null && _info.LockId == Interlocked.Read(ref _currentLockId) && _screening != null)
                        _screening = new ScreeningState(_info.LockId, "continuing: recorder error", null);
                    try { _writer?.Dispose(); } catch { }
                    _writer = null;
                    _segmentOpen = false;
                }
            }
        }

        private void CommitPending(bool allowDrop = false)
        {
            var pending = _pendingStart;
            _pendingStart = null;
            if (pending == null || pending.Count == 0) return;
            if (_pendingLiveSamples == 0 && !pending.Any(block => block.Samples.Any(sample => sample != 0))) return;
            if (allowDrop && _pendingLiveSamples < _confirmationSamples && !_pendingHasSignal
                && !pending.Any(block => block.Samples.Any(sample => sample != 0))
                && _pendingDroppedAtStart == Interlocked.Read(ref _dropped) && _info != null)
            {
                ClipDropped?.Invoke(_info, "confirmation-silence");
                return;
            }
            OpenSegment(_pendingStartUtc);
            if (!_segmentOpen) return;
            foreach (var block in pending) HandleAudio(block.Samples, block.SquelchOpen);
        }

        private void OpenSegment(DateTime? startUtc = null)
        {
            if (_info == null) return;
            if (DateTime.UtcNow < _nextDiskRetry) return;
            if (!DiskOk(out var why)) { LastError = why; _segmentOpen = false; _nextDiskRetry = DateTime.UtcNow.AddSeconds(5); return; }
            _segStart = startUtc ?? DateTime.UtcNow;
            var now = AppTime.Now;
            string dir = Path.Combine(_folder(), now.ToString("yyyy-MM-dd"));
            string name = $"{now:yyyyMMdd_HHmmss}_{_info.Hz / 1e6:000.0000}_{_info.Mode}_{_info.LockId}_{Guid.NewGuid():N}.wav";
            _writer = new WavClipWriter(Path.Combine(dir, name), SampleRate);
            LastError = null;
            _openSamples = 0;
            _lastOpenEndSample = 0;
            _segmentOpen = true;
        }

        private void HandleAudio(float[] audio, bool squelchOpen)
        {
            if (_info == null) return;
            if (!_segmentOpen)
            {
                OpenSegment();
                if (!_segmentOpen) return;
            }
            var data = audio;

            if (_activity != null && !_captureInterrupted)
            {
                _activity.Add(data);
                _activityState = new ActivityState(_info.LockId, _activity.HeardSpeech, _activity.SecondsWithoutSpeech);
            }

            if (_screener != null && !_captureInterrupted)
            {
                _screener.Add(data);
                _staleLockId = _screener.Stale ? _info.LockId : -1;
                if (_info.LockId == Interlocked.Read(ref _currentLockId))
                    _screening = new ScreeningState(_info.LockId, _screener.Status, _screener.Reason);
            }

            if (squelchOpen)
            {
                if (!_lastAudioWasOpen) _closedSquelchDetector = new SpeechSkipDetector(SampleRate);
                _squelchSkipSafe = false;
            }
            else if (_closedSquelchDetector != null)
            {
                _closedSquelchDetector.Add(data);
                _squelchSkipSafe = _closedSquelchDetector.ShouldSkip(6);
            }
            _lastAudioWasOpen = squelchOpen;

            if (_speechSkipEligible && _speechSkipEnabled() && _speechDetector != null)
            {
                _speechDetector.Add(data);
                if (_info.LockId == Interlocked.Read(ref _currentLockId))
                    _speechSkipDue = _speechDetector.ShouldSkip(_speechSkipSeconds());
            }
            int offset = 0;
            while (offset < data.Length)
            {
                if (!_segmentOpen)
                {
                    OpenSegment();
                    if (!_segmentOpen) return;
                }
                long limit = (long)Math.Max(1, _maxClipSec()) * SampleRate;
                int count = (int)Math.Min(data.Length - offset, limit - _writer!.SampleCount);
                if (count <= 0) count = data.Length - offset;
                _writer.Write(offset == 0 && count == data.Length ? data : data[offset..(offset + count)]);
                if (squelchOpen)
                {
                    _openSamples += count;
                    _lastOpenEndSample = _writer.SampleCount;
                }
                offset += count;
                if (_writer.SampleCount >= limit)
                {
                    if (_screener != null)
                    {
                        _screener.Invalidate();
                        if (_info.LockId == Interlocked.Read(ref _currentLockId))
                            _screening = new ScreeningState(_info.LockId, "continuing: clip length limit reached", null);
                    }
                    CloseSegment("max-length");
                }
            }
        }

        private void CloseSegment(string reason)
        {
            if (!_segmentOpen || _writer == null || _info == null) { _segmentOpen = false; return; }
            _segmentOpen = false;
            var w = _writer;
            _writer = null;
            if (reason.StartsWith("screened-", StringComparison.Ordinal))
            {
                try { w.Discard(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _discardError = $"Could not discard screened recording {w.Path}: {ex.Message}";
                    System.Diagnostics.Debug.WriteLine(_discardError);
                }
                return;
            }
            long samples = w.SampleCount;
            w.Close();
            double dur = samples / (double)SampleRate;
            bool deleted = samples == 0;
            string path = w.Path;
            if (deleted)
            {
                try { File.Delete(path); } catch { }
            }

            double? tailStart = _lastOpenEndSample > 0 && _lastOpenEndSample < samples
                ? _lastOpenEndSample / (double)SampleRate : null;
            ClipCompleted?.Invoke(new ClipResult(_info, path, _segStart, dur, _openSamples / (double)SampleRate,
                reason, deleted, SquelchTailStartSec: tailStart));
        }

        private bool DiskOk(out string? why)
        {
            why = null;
            try
            {
                string root = Path.GetFullPath(_folder());
                Directory.CreateDirectory(root);
                var drive = new DriveInfo(Path.GetPathRoot(root)!);
                double freeGb = drive.AvailableFreeSpace / 1073741824.0;
                double usedFrac = 1.0 - (double)drive.AvailableFreeSpace / drive.TotalSize;
                if (freeGb < _minFreeGb() || usedFrac > 0.90)
                {
                    why = $"Recording paused: disk low ({freeGb:F1} GB free)";
                    return false;
                }
            }
            catch (Exception ex)
            {
                why = ex.Message;
                return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_queue.IsAddingCompleted) return;
            try { _queue.Add(new Item(Kind.Quit)); } catch (InvalidOperationException) { }
            _queue.CompleteAdding();
            _thread.Join(5000);
        }
    }
}
