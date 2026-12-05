// ClipRecorder - turns the pre-squelch audio tap into WAV clips, split at the maximum length.
// Enqueue() runs on the DSP thread and only copies into a bounded queue; all file I/O happens on the recorder's own thread.
using System.Collections.Concurrent;

namespace RandySDR
{
    public sealed record ClipInfo(long LockId, double Hz, string Mode, double StrengthDb, double? ScanStepHz = null);

    public sealed record ClipResult(
        ClipInfo Info, string Path, DateTime StartUtc, double DurationSec, double OpenSec,
        string EndReason, bool Deleted);

    public sealed class ClipRecorder : IDisposable
    {
        public const int SampleRate = ReceiverPipeline.AudioSampleRate;

        private enum Kind { Audio, Begin, End, Sync, Quit }
        private sealed record Item(Kind Kind, float[]? Audio = null, bool SquelchOpen = true, ClipInfo? Info = null, string? Reason = null, ManualResetEventSlim? Done = null, double? ScreenerSeconds = null);
        private sealed record ScreeningState(long LockId, string Status, string? Reason);

        private readonly BlockingCollection<Item> _queue = new(new ConcurrentQueue<Item>(), 600);
        private readonly Thread _thread;
        private readonly Func<string> _folder;
        private readonly Func<int> _maxClipSec;
        private readonly Func<double> _minFreeGb;
        private readonly Func<bool> _speechSkipEnabled;
        private readonly Func<double> _speechSkipSeconds;
        private readonly Func<long> _now;

        // Worker-thread state
        private WavClipWriter? _writer;
        private ClipInfo? _info;
        private DateTime _segStart;
        private long _openSamples;
        private volatile bool _segmentOpen;
        private SpeechSkipDetector? _speechDetector;
        private SpeechSkipDetector? _closedSquelchDetector;
        private bool _lastAudioWasOpen;
        private ScreenerDetector? _screener;
        private volatile ScreeningState? _screening;
        private DateTime _nextDiskRetry;

        private long _dropped;
        private volatile bool _lockActive;
        private long _lockStartTick;
        private long _lastOpenTick;
        private long _lastAudioTick;
        private long _openSamplesLive;
        private long _droppedAtLock;
        private long _currentLockId;
        private long _pendingAudioBlocks;
        private int _audioSubmission;
        private volatile bool _speechSkipDue;
        private volatile bool _speechSkipEligible;
        private volatile bool _squelchSkipSafe;
        private volatile string? _discardError;

        public long DroppedBlocks => Interlocked.Read(ref _dropped);
        public bool IsRecording => _lockActive;
        public bool IsWriting => _segmentOpen;
        public double LockAgeSeconds => _lockActive ? (_now() - Interlocked.Read(ref _lockStartTick)) / 1000.0 : 0;
        public double LockOpenSeconds => Interlocked.Read(ref _openSamplesLive) / (double)SampleRate;
        public bool SquelchInactiveFor(double seconds) =>
            _lockActive && _squelchSkipSafe && Interlocked.Read(ref _pendingAudioBlocks) == 0
            && Interlocked.Read(ref _dropped) == Interlocked.Read(ref _droppedAtLock)
            && _now() - Interlocked.Read(ref _lastAudioTick) < 1000
            && _now() - Interlocked.Read(ref _lastOpenTick) > seconds * 1000;
        public string? LastError { get; private set; }
        public string? DiscardError => _discardError;
        public bool SpeechSkipDue => _lockActive && _speechSkipEligible && _speechSkipDue && Interlocked.Read(ref _pendingAudioBlocks) == 0
            && Interlocked.Read(ref _dropped) == Interlocked.Read(ref _droppedAtLock);
        public string? ScreeningStatus => _lockActive && _screening is { } state
            && state.LockId == Interlocked.Read(ref _currentLockId)
                ? Interlocked.Read(ref _dropped) != Interlocked.Read(ref _droppedAtLock)
                    ? "continuing: recorder dropped audio" : state.Status
                : null;
        public string? ScreeningReason => _lockActive && _screening is { } state
            && state.LockId == Interlocked.Read(ref _currentLockId)
            && Interlocked.Read(ref _pendingAudioBlocks) == 0
            && Interlocked.Read(ref _dropped) == Interlocked.Read(ref _droppedAtLock) ? state.Reason : null;

        /// <summary>Raised on the recorder thread when a clip file is closed.</summary>
        public event Action<ClipResult>? ClipCompleted;

        public ClipRecorder(Func<string> folder, Func<int> maxClipSec, Func<double> minFreeGb,
            Func<bool>? speechSkipEnabled = null, Func<double>? speechSkipSeconds = null, Func<long>? now = null)
        {
            _folder = folder;
            _maxClipSec = maxClipSec;
            _minFreeGb = minFreeGb;
            _speechSkipEnabled = speechSkipEnabled ?? (() => false);
            _speechSkipSeconds = speechSkipSeconds ?? (() => 10);
            _now = now ?? (() => Environment.TickCount64);
            _thread = new Thread(Run) { IsBackground = true, Name = "ClipRecorder" };
            _thread.Start();
        }

        public void Begin(ClipInfo info, double? screenerSeconds = null)
        {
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
            _screening = screenerSeconds.HasValue ? new ScreeningState(info.LockId, "analyzing", null) : null;
            Post(new Item(Kind.Begin, Info: info, ScreenerSeconds: screenerSeconds));
        }

        public void End(string reason)
        {
            _lockActive = false;
            Post(new Item(Kind.End, Reason: reason));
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
            if (!_lockActive) return;
            if (Interlocked.CompareExchange(ref _audioSubmission, 1, 0) != 0)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            try
            {
                if (!_lockActive) return;
                Interlocked.Exchange(ref _lastAudioTick, _now());
                if (squelchOpen)
                {
                    Interlocked.Add(ref _openSamplesLive, block.Length);
                    Interlocked.Exchange(ref _lastOpenTick, _now());
                }
                Interlocked.Increment(ref _pendingAudioBlocks);
                if (!_queue.TryAdd(new Item(Kind.Audio, (float[])block.Clone(), squelchOpen)))
                {
                    Interlocked.Decrement(ref _pendingAudioBlocks);
                    Interlocked.Increment(ref _dropped);
                }
            }
            finally { Volatile.Write(ref _audioSubmission, 0); }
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
                            if (_segmentOpen) CloseSegment("new-lock");
                            _info = item.Info;
                            _speechDetector = new SpeechSkipDetector(SampleRate);
                            _closedSquelchDetector = new SpeechSkipDetector(SampleRate);
                            _lastAudioWasOpen = false;
                            _screener = item.ScreenerSeconds is double seconds ? new ScreenerDetector(SampleRate, seconds) : null;
                            _nextDiskRetry = DateTime.MinValue;
                            OpenSegment();
                            break;
                        case Kind.End:
                            CloseSegment(item.Reason ?? "released");
                            _info = null;
                            _speechDetector = null;
                            _closedSquelchDetector = null;
                            _screener = null;
                            _speechSkipDue = false;
                            break;
                        case Kind.Audio:
                            try { HandleAudio(item.Audio!, item.SquelchOpen); }
                            finally { Interlocked.Decrement(ref _pendingAudioBlocks); }
                            break;
                        case Kind.Sync:
                            item.Done!.Set();
                            break;
                        case Kind.Quit:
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

        private void OpenSegment()
        {
            if (_info == null) return;
            if (DateTime.UtcNow < _nextDiskRetry) return;
            if (!DiskOk(out var why)) { LastError = why; _segmentOpen = false; _nextDiskRetry = DateTime.UtcNow.AddSeconds(5); return; }
            _segStart = DateTime.UtcNow;
            string dir = Path.Combine(_folder(), DateTime.Now.ToString("yyyy-MM-dd"));
            string name = $"{DateTime.Now:yyyyMMdd_HHmmss}_{_info.Hz / 1e6:000.0000}_{_info.Mode}_{_info.LockId}_{Guid.NewGuid():N}.wav";
            _writer = new WavClipWriter(Path.Combine(dir, name), SampleRate);
            LastError = null;
            _openSamples = 0;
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

            if (_screener != null)
            {
                _screener.Add(data);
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
                if (squelchOpen) _openSamples += count;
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

            ClipCompleted?.Invoke(new ClipResult(_info, path, _segStart, dur, _openSamples / (double)SampleRate, reason, deleted));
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
