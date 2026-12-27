// RobotController - owns the automation pipeline: scanner events -> recorder -> analyzer -> (Whisper -> Ollama) -> lockout policy.
// Nothing here may block the scanner, the DSP thread or the UI thread; every slow step runs on a worker thread.
using System.Collections.Concurrent;
using System.Diagnostics;

namespace RandySDR
{
    public sealed class RobotController : IDisposable
    {
        private sealed record AiJob(long ClipId, string Path, double Hz, string Mode, long Key);
        private sealed record AnalysisItem(ClipResult? Clip, double Hz = 0, string? SkipReason = null);

        private readonly Func<double> _stepHz;
        private readonly Func<ClipRow, CancellationToken, Task<string>> _transcribe;
        private readonly ClipRecorder _recorder;
        private readonly BlockingCollection<AnalysisItem> _analysisQueue = new(new ConcurrentQueue<AnalysisItem>(), 500);
        private readonly AutoResetEvent _aiReady = new(false);
        private readonly object _aiSchedulingGate = new();
        private long _inFlightAiId;
        private readonly Thread _analysisThread, _aiThread;
        private readonly CancellationTokenSource _cts = new();
        private ReceiverPipeline? _pipeline;
        private SignalScanner? _scanner;
        private long _lockCounter = DateTime.UtcNow.Ticks;
        private Dictionary<long, DateTime> _activeKeys = new();
        private DateTime _lastPurge = DateTime.MinValue;
        private long _lostAnalysisClips;
        private double _hangSeconds;
        public RobotLogger Logger { get; }

        public RobotConfig Config { get; }
        public RobotStore Store { get; }
        public WhisperTranscriber Whisper { get; }
        public OllamaClient Ollama { get; }
        public ClipRecorder Recorder => _recorder;
        public string AiStatus { get; private set; } = "";
        public int AiBacklog => Store.PendingAiCount();
        public long LostAnalysisClips => Interlocked.Read(ref _lostAnalysisClips);
        public bool ScreenerEnabled { get; set; }

        /// <summary>Raised from worker threads when clips or lockouts changed; marshal to the UI thread before touching controls.</summary>
        public event Action? Changed;

        public RobotController(RobotConfig config, RobotStore store, Func<double> stepHz)
            : this(config, store, stepHz, null)
        {
        }

        internal RobotController(RobotConfig config, RobotStore store, Func<double> stepHz,
            Func<string, CancellationToken, Task<string>>? transcribe)
        {
            Config = config;
            Store = store;
            _stepHz = stepHz;
            Whisper = new WhisperTranscriber(() => Config);
            _transcribe = transcribe != null
                ? (clip, ct) => transcribe(clip.Path, ct)
                : (clip, ct) => Whisper.TranscribeAsync(clip.Path, clip.SquelchTailStartSec, ct);
            Ollama = new OllamaClient(() => Config);
            _recorder = new ClipRecorder(() => Config.ClipFolder, () => Config.MaxClipSeconds, () => Config.MinFreeGb,
                () => Config.SpeechEarlySkip, () => Config.SpeechEarlySkipSeconds,
                preRollSeconds: () => Config.PreRollSeconds, confirmationSeconds: () => Config.ConfirmationSeconds);
            Logger = new RobotLogger(config.ClipFolder, "robot-log.txt");
            _recorder.ClipCompleted += r =>
            {
                if (!_analysisQueue.TryAdd(new AnalysisItem(r)))
                {
                    Interlocked.Increment(ref _lostAnalysisClips);
                    Logger.LogError("RobotController", "Analysis queue full; clip not indexed", r.Path);
                }
                else
                {
                    Logger.LogInfo("ClipRecorder", $"Clip completed: {Path.GetFileName(r.Path)} ({r.Info.Hz / 1e6:F3} MHz)");
                }
            };
            _recorder.ClipDropped += (info, reason) => LogAutomaticSkip(info.Hz, reason);
            
            // Log startup for debugging
            Logger.LogInfo("RobotController", "RobotController initialized", 
                $"Clip folder: {config.ClipFolder}, Transcribe: {Config.Transcribe}, Classify: {Config.Classify}");
            _analysisThread = new Thread(AnalysisLoop) { IsBackground = true, Name = "RobotAnalysis" };
            _aiThread = new Thread(AiLoop) { IsBackground = true, Name = "RobotAi" };
            _analysisThread.Start();
            _aiThread.Start();
            RefreshLockoutCache();
        }

        // ---------- wiring ----------

        public void AttachPipeline(ReceiverPipeline? pipeline)
        {
            if (_pipeline != null && !ReferenceEquals(_pipeline, pipeline)) _pipeline.AudioTap = null;
            _pipeline = pipeline;
            ApplyConfig();
        }

        public void ApplyConfig()
        {
            _recorder.InvalidateSpeechSkip();
            _recorder.ClearPreRoll();
            if (!double.IsFinite(Config.PreRollSeconds) || Config.PreRollSeconds < 0 || Config.PreRollSeconds > 5)
                Logger.LogWarn("RobotController", "Invalid pre-roll duration; capture disabled", $"Expected 0 to 5 seconds, got {Config.PreRollSeconds}");
            if (!double.IsFinite(Config.ConfirmationSeconds) || Config.ConfirmationSeconds < 0 || Config.ConfirmationSeconds > 2)
                Logger.LogWarn("RobotController", "Invalid confirmation duration; using 0.25 seconds", $"Expected 0 to 2 seconds, got {Config.ConfirmationSeconds}");
            if (!double.IsFinite(Config.HangSeconds) || Config.HangSeconds < 0 || Config.HangSeconds > 10)
            {
                Logger.LogWarn("RobotController", "Invalid release hang; using zero",
                    $"Expected 0 to 10 seconds, got {Config.HangSeconds}");
                _hangSeconds = 0;
            }
            else _hangSeconds = Config.HangSeconds;
            if (_pipeline != null)
                _pipeline.AudioTap = _scanner != null && Config.RecordClips ? _recorder.Enqueue : null;
            if (!Config.RecordClips && _recorder.IsRecording) _recorder.End("recording-off");
            if (!Config.RecordClips) _recorder.PrepareTune(double.NaN);
        }

        public void AttachScanner(SignalScanner scanner)
        {
            if (ReferenceEquals(_scanner, scanner)) return;
            if (_scanner != null) DetachScanner(_scanner);
            _scanner = scanner;
            scanner.SignalLocked += OnSignalLocked;
            scanner.SignalReleased += OnSignalReleased;
            scanner.TuneStarting += _recorder.PrepareTune;
            scanner.TuneCompleted += _recorder.CompleteTune;
            scanner.AdditionalReleaseHoldSeconds = () => _hangSeconds;
            scanner.ExtraLockout = IsAutoLockedOut;
            ApplyConfig();
        }

        public void DetachScanner(SignalScanner scanner)
        {
            if (!ReferenceEquals(_scanner, scanner)) return;
            scanner.SignalLocked -= OnSignalLocked;
            scanner.SignalReleased -= OnSignalReleased;
            scanner.TuneStarting -= _recorder.PrepareTune;
            scanner.TuneCompleted -= _recorder.CompleteTune;
            scanner.AdditionalReleaseHoldSeconds = null;
            _recorder.PrepareTune(double.NaN);
            scanner.ExtraLockout = null;
            _scanner = null;
            if (_recorder.IsRecording) _recorder.End("scan-stopped");
            ApplyConfig();
        }

        private Func<string> _modeProvider = () => "";
        public void SetModeProvider(Func<string> p) => _modeProvider = p;

        private void OnSignalLocked(double hz, double db)
        {
            if (!Config.RecordClips || _pipeline == null) return;
            double? seconds = ScreenerEnabled && double.IsFinite(Config.ScreenerSeconds)
                && Config.ScreenerSeconds is >= 4 and <= 30 ? Config.ScreenerSeconds : null;
            if (ScreenerEnabled && seconds == null)
                Logger.LogWarn("ScreenerBot", "Invalid screening duration; continuing without screening",
                    $"Duration: {Config.ScreenerSeconds}; expected 4 to 30 seconds");
            _recorder.Begin(new ClipInfo(Interlocked.Increment(ref _lockCounter), hz, _modeProvider(), db, _stepHz()), seconds);
        }

        private void OnSignalReleased(double hz) => _recorder.End("released");

        /// <summary>Call when scanning stops, the device closes, or the user takes manual control.</summary>
        public void EndRecording(string reason) => _recorder.End(reason);

        public void LogAutomaticSkip(double hz, string reason)
        {
            if (!_analysisQueue.TryAdd(new AnalysisItem(null, hz, reason)))
                Logger.LogWarn("RobotController", "Skip diagnostic queue full", $"{hz / 1e6:F4} MHz: {reason}");
        }

        public bool EarlySkipDue =>
            (Config.EarlySkip && _recorder.IsRecording
            && _recorder.SquelchInactiveFor(Config.EarlySkipSeconds))
            || (Config.SpeechEarlySkip && _recorder.SpeechSkipDue);

        // ---------- lockouts ----------

        public bool IsAutoLockedOut(double hz)
        {
            if (Config.LockoutMode == AutoLockoutMode.Off) return false;
            var keys = Volatile.Read(ref _activeKeys);
            return keys.TryGetValue(LockoutPolicy.ChannelKey(hz, _stepHz()), out var expiry) && expiry > DateTime.UtcNow;
        }

        public void RefreshLockoutCache()
        {
            Store.ExpireLockouts(DateTime.UtcNow);
            var keys = Store.Lockouts("active").GroupBy(l => l.Key)
                .ToDictionary(g => g.Key, g => g.Max(l => l.ExpiresUtc));
            Volatile.Write(ref _activeKeys, keys);
        }

        public void AcceptSuggestion(long lockoutId)
        {
            Store.SetLockoutStatus(lockoutId, "active", DateTime.UtcNow);
            Store.Log("accept-lockout", lockoutId, "user accepted");
            RefreshLockoutCache();
            Changed?.Invoke();
        }

        public void RestoreLockout(long lockoutId, string status = "restored")
        {
            Store.SetLockoutStatus(lockoutId, status, DateTime.UtcNow);
            Store.Log(status + "-lockout", lockoutId, "user");
            RefreshLockoutCache();
            Changed?.Invoke();
        }

        private void EvaluateLockout(long key, double hz)
        {
            if (Config.LockoutMode == AutoLockoutMode.Off || Store.HasOpenLockout(key)) return;
            var now = DateTime.UtcNow;
            var history = Store.History(key, now - LockoutPolicy.Window);
            bool voice = Store.HasVoice(key, now.AddDays(-30));
            if (!LockoutPolicy.ShouldPropose(history, voice, now, out var reason)) return;

            bool auto = Config.LockoutMode == AutoLockoutMode.Auto;
            Store.AddLockout(key, hz, reason, auto ? "active" : "suggested", now,
                auto ? LockoutPolicy.AutoCooldown : null);
            Store.Log(auto ? "auto-lockout" : "suggest-lockout", key, $"{hz / 1e6:F4} MHz: {reason}");
            RefreshLockoutCache();
        }

        // ---------- user actions on clips ----------

        public void SetStar(long clipId, bool star)
        {
            Store.SetStar(clipId, star);
            if (star && Store.GetClip(clipId) is { } clip)
                RestoreChannelLockouts(clip.Key);
            Changed?.Invoke();
        }

        private void RestoreChannelLockouts(long key)
        {
            foreach (var l in Store.Lockouts("suggested", "active").Where(l => l.Key == key))
                Store.SetLockoutStatus(l.Id, "restored", DateTime.UtcNow);
            RefreshLockoutCache();
        }

        /// <summary>"This was wrong": junk becomes voice (and its channel is released from lockouts); anything else becomes noise.</summary>
        public void MarkWrong(long clipId)
        {
            var c = Store.GetClip(clipId);
            if (c == null) return;
            bool wasJunk = c.EndReason.StartsWith("screened-", StringComparison.Ordinal)
                || c.Class is "CARRIER" or "NOISE" or "TONE" or "SHORT";
            Store.SetWrong(clipId, true);
            Store.SetClass(clipId, wasJunk ? "VOICE" : "NOISE");
            if (wasJunk && c.Status is "non-voice" or "transcript-junk") Store.SetStatus(clipId, "needs-review");
            Store.Log("user-correction", c.Key, $"clip {clipId}: {c.Class} -> {(wasJunk ? "VOICE" : "NOISE")}");
            if (c.EndReason.StartsWith("screened-", StringComparison.Ordinal))
                Store.Log("screener-correction", c.Key, $"clip {clipId}: {c.EndReason} marked wrong");
            if (wasJunk) RestoreChannelLockouts(c.Key);
            else RefreshLockoutCache();
            Changed?.Invoke();
        }

        public void DeleteClip(long clipId)
        {
            var c = Store.GetClip(clipId);
            if (c == null || c.Deleted) return;
            try { File.Delete(c.Path); }
            catch (DirectoryNotFoundException) { }
            Store.MarkDeleted(clipId);
            Changed?.Invoke();
        }

        public void Reprocess(long clipId)
        {
            var c = Store.GetClip(clipId);
            if (c == null || c.Deleted || !File.Exists(c.Path)) return;
            QueueAi(c.Id);
            Changed?.Invoke();
        }

        private void QueueAi(long clipId)
        {
            lock (_aiSchedulingGate)
            {
                if (_inFlightAiId == clipId) return;
                Store.QueueAi(clipId);
            }
            _aiReady.Set();
        }

        // ---------- workers ----------

        private void AnalysisLoop()
        {
            try
            {
                Logger.LogInfo("RobotController", "Analysis loop started");
                foreach (var item in _analysisQueue.GetConsumingEnumerable())
                {
                    try 
                    { 
                        if (item.Clip is { } clip) ProcessClip(clip);
                        else Logger.LogInfo("ScreenerBot", $"Automatically skipped {item.Hz / 1e6:F4} MHz",
                            item.SkipReason == "confirmation-silence" ? item.SkipReason : $"{item.SkipReason}; retry in 30 seconds");
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _lostAnalysisClips);
                        Logger.LogError("RobotController", "Clip processing failed", $"{item.Clip?.Path ?? item.SkipReason}: {ex.Message}");
                    }
                }
            }
            finally { Logger.LogInfo("RobotController", "Analysis loop stopped"); }
        }

        private void ProcessClip(ClipResult r)
        {
            long key = LockoutPolicy.ChannelKey(r.Info.Hz, r.Info.ScanStepHz ?? _stepHz());
            ClipMetrics? m = null;
            if (!r.Deleted && Config.AnalyzeClips)
            {
                var options = new ClipAnalyzerOptions(Config.TriageMinSpeechSeconds, Config.TriageMinSpeechRatio, Config.TriageMaxCarrierRatio);
                m = ClipAnalyzer.AnalyzeFile(r.Path, options);
            }
            bool screened = r.EndReason.StartsWith("screened-", StringComparison.Ordinal);
            bool transcribe = !r.Deleted && Config.Transcribe;
            long id = Store.InsertClip(r, m, key, transcribe);

            if (m != null)
            {
                Logger.LogInfo("ClipAnalyzer", $"Analysis complete: {Path.GetFileName(r.Path)}", 
                    $"Class: {m.Class}, RMS: {m.RmsDb:F1}dB, Speech: {m.SpeechSec:F2}s ({m.SpeechRatio:P0}), Tone: {m.ToneRatio:P0}");
            }
            else
            {
                Logger.LogDebug("ClipAnalyzer", "Analysis skipped", $"Clip ID: {id}; {(r.Deleted ? "deleted" : "disabled")}");
            }

            if (DateTime.UtcNow - _lastPurge > TimeSpan.FromHours(6))
            {
                try
                {
                    var removed = Store.PurgeAudio(Config.VoiceRetentionDays, Config.CarrierRetentionDays, DateTime.UtcNow);
                    _lastPurge = DateTime.UtcNow;
                    Logger.LogInfo("RobotController", $"Audio purge completed", $"{removed} clips removed");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    _lastPurge = DateTime.UtcNow;
                    Logger.LogError("RobotController", "Audio purge failed", ex.Message);
                }
            }

            bool voiceish = m != null && m.Class is ClipClass.Voice or ClipClass.Uncertain && m.SpeechSec > 0.3;
            if (screened)
            {
                Logger.LogInfo("ScreenerBot", $"Filtered {r.Info.Hz / 1e6:F4} MHz", r.EndReason);
            }
            if (transcribe)
            {
                _aiReady.Set();
                Logger.LogInfo("RobotController", $"Queued for transcription", $"Clip ID: {id}, Class: {m?.Class}");
            }
            else if (!screened)
            {
                if (voiceish && !Config.Transcribe) Store.SetStatus(id, "transcription-disabled");
                if (m != null && m.Class != ClipClass.Voice)
                {
                    EvaluateLockout(key, r.Info.Hz);
                    Logger.LogDebug("LockoutPolicy", $"Lockout evaluation triggered", $"Key: {key}, Class: {m.Class}");
                }
            }
            
            Changed?.Invoke();
        }

        private void AiLoop()
        {
            try
            {
                Logger.LogInfo("RobotController", "AI loop started");
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        (ClipRow Clip, int Attempts)? pending;
                        lock (_aiSchedulingGate)
                        {
                            pending = Store.NextAiClip(DateTime.UtcNow);
                            _inFlightAiId = pending?.Clip.Id ?? 0;
                        }
                        if (pending == null)
                        {
                            WaitHandle.WaitAny(new[] { _aiReady, _cts.Token.WaitHandle }, TimeSpan.FromSeconds(5));
                            continue;
                        }
                        var (clip, attempts) = pending.Value;
                        var job = new AiJob(clip.Id, clip.Path, clip.Hz, clip.Mode, clip.Key);
                        try
                        {
                            RunAi(job, _cts.Token).GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            AiStatus = "AI error: " + ex.Message;
                            Store.ScheduleAiRetry(job.ClipId, attempts,
                                ex is FileNotFoundException or DirectoryNotFoundException ? "audio-unavailable" : "ai-failed", DateTime.UtcNow);
                            Logger.LogError("RobotController", "AI processing failed", $"Clip ID: {job.ClipId}: {ex.Message}");
                        }
                        finally
                        {
                            lock (_aiSchedulingGate) _inFlightAiId = 0;
                        }
                        Changed?.Invoke();
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException ex)
                    {
                        AiStatus = "AI database error: " + ex.Message;
                        Logger.LogError("RobotController", "AI queue database error", ex.Message);
                        Changed?.Invoke();
                        _cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                    }
                }
            }
            catch (OperationCanceledException) 
            { 
                Logger.LogInfo("RobotController", "AI loop stopped");
            }
        }

        private async Task RunAi(AiJob job, CancellationToken ct)
        {
            var clipInfo = Store.GetClip(job.ClipId);
            if (clipInfo is null || clipInfo.Deleted)
            {
                Logger.LogWarn("RobotController", "AI job skipped; clip not available", 
                    $"Clip ID: {job.ClipId}, Exists: {File.Exists(job.Path)}");
                return;
            }
            if (!File.Exists(job.Path)) throw new FileNotFoundException("Clip audio is unavailable.", job.Path);

            var fileName = Path.GetFileName(job.Path);
            Logger.LogInfo("WhisperTranscriber", $"Starting transcription", $"{fileName} ({job.Hz / 1e6:F3} MHz)");
            
            string text = await _transcribe(clipInfo, ct);
            AiStatus = Whisper.Status;
            if (Store.GetClip(job.ClipId) is not { Deleted: false } current) return;
            if (text.Length == 0 && current.Transcript.Length > 0)
            {
                Store.SetStatus(job.ClipId, "transcribed");
                Logger.LogInfo("WhisperTranscriber", "Kept existing transcript", $"Clip ID: {job.ClipId}; new output was empty");
                return;
            }
            if (text.Length > 0 && (TranscriptJunkClassifier.IsJunk(text, clipInfo.DurationSec, Config)
                || WhisperTranscriber.IsRepetitiveLoop(text)))
            {
                if (Store.SetRejectedTranscript(job.ClipId, text))
                {
                    Logger.LogInfo("WhisperTranscriber", "Transcript flagged as junk", $"Clip ID: {job.ClipId}: {text}");
                    return;
                }
                current = Store.GetClip(job.ClipId);
                if (current is null || current.Deleted) return;
                if (current.Transcript.Length > 0)
                {
                    Store.SetStatus(job.ClipId, "transcribed");
                    Logger.LogInfo("WhisperTranscriber", "Kept existing transcript", $"Clip ID: {job.ClipId}; new output was flagged as junk");
                    return;
                }
            }
            Store.SetTranscript(job.ClipId, text);

            if (text.Length == 0)
            {
                Logger.LogWarn("WhisperTranscriber", "No speech detected in transcript", 
                    $"{fileName}: transcription returned empty string");
                Store.SetStatus(job.ClipId, "no-speech");
                if (!clipInfo.EndReason.StartsWith("screened-", StringComparison.Ordinal))
                    EvaluateLockout(job.Key, job.Hz);
                return;
            }

            if (Store.GetClip(job.ClipId) is { Wrong: false, Deleted: false })
                RestoreChannelLockouts(job.Key);

            Logger.LogInfo("WhisperTranscriber", $"Transcription complete", 
                $"{fileName}: {text.Length} chars, {text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count()} words");

            if (!Config.Classify)
            {
                Logger.LogDebug("RobotController", "Classification disabled; skipping Ollama call");
                return;
            }

            try
            {
                Logger.LogInfo("OllamaClient", $"Starting classification", 
                    $"{fileName}: {text.Length} chars to classify");
                
                var c = await Ollama.ClassifyAsync(text, job.Hz / 1e6, job.Mode, ct);
                
                if (c == null)
                {
                    Logger.LogWarn("OllamaClient", "Classification returned null", $"{fileName}");
                    Store.SetStatus(job.ClipId, "unclassified");
                    return;
                }

                Store.SetClassification(job.ClipId, c.Category, c.Urgency, c.Summary, c.Confidence);
                
                Logger.LogInfo("OllamaClient", $"Classification complete", 
                    $"{fileName}: {c.Category} (urgency {c.Urgency}, confidence {c.Confidence:P0})");
                Logger.LogDebug("OllamaClient", "Summary", c.Summary);
                Logger.LogDebug("OllamaClient", "Keywords", string.Join(", ", c.Keywords));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) 
            { 
                throw; 
            }
            catch (Exception ex)
            {
                // Provide helpful diagnostic message based on error type
                string errorMsg = ex.Message.Contains("timed out") 
                    ? $"Ollama timeout ({Config.OllamaTimeoutSeconds}s): server may be busy or slow"
                    : ex.Message.Contains("HTTP 404")
                        ? "Ollama API endpoint not found: check URL and server version"
                        : ex.Message.Contains("HTTP")
                            ? $"Ollama HTTP error: {ex.Message}"
                            : ex.Message.Contains("Cannot connect")
                                ? "Cannot connect to Ollama: is 'ollama serve' running?"
                                : "Ollama unavailable: " + ex.Message;
                
                AiStatus = errorMsg;
                Store.SetStatus(job.ClipId, "unclassified");
                Logger.LogError("OllamaClient", $"Classification failed", $"{errorMsg}");
            }
        }

        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_pipeline != null) _pipeline.AudioTap = null;
            if (_scanner != null) DetachScanner(_scanner);
            _recorder.End("shutdown");
            _recorder.Dispose();
            _analysisQueue.CompleteAdding();
            _cts.Cancel();
            _aiReady.Set();
            bool analysisStopped = _analysisThread.Join(3000);
            bool aiStopped = _aiThread.Join(3000);
            void ReleaseResources()
            {
                Whisper.Dispose();
                Ollama.Dispose();
                Logger.Dispose();
                Store.Dispose();
                _analysisQueue.Dispose();
                _aiReady.Dispose();
                _cts.Dispose();
            }
            if (analysisStopped && aiStopped) ReleaseResources();
            else
            {
                System.Diagnostics.Debug.WriteLine("Robot workers are still stopping; resource cleanup deferred.");
                _ = Task.Run(() =>
                {
                    _analysisThread.Join();
                    _aiThread.Join();
                    ReleaseResources();
                });
            }
        }
    }
}
