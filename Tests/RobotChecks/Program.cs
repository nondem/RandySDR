using RandySDR;
using Microsoft.Data.Sqlite;
using NAudio.Wave;
using System.Reflection;

internal static class Program
{
    private static int _failures;
    private const int Sr = ClipRecorder.SampleRate;

    private sealed class FixedDigitalDecoder(bool enabled, DigitalDecodeResult? result) : IDigitalDecoder
    {
        public bool IsEnabled { get; } = enabled;
        private int _calls;
        private DigitalDecodeContext? _context;
        public int Calls => Volatile.Read(ref _calls);
        public DigitalDecodeContext? Context => Volatile.Read(ref _context);

        public Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind signalKind,
            DigitalDecodeContext context, CancellationToken cancellationToken)
        {
            Volatile.Write(ref _context, context);
            return DecodeAsync(wavPath, cancellationToken);
        }

        public Task<DigitalDecodeResult?> DecodeAsync(string wavPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls);
            return Task.FromResult(result);
        }
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) { _failures++; Console.WriteLine("FAIL: " + name); }
        else Console.WriteLine("ok:   " + name);
    }

    private static float[] Tone(double hz, double sec, double amp = 0.5)
    {
        var x = new float[(int)(sec * Sr)];
        for (int i = 0; i < x.Length; i++) x[i] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / Sr));
        return x;
    }

    private static float[] Noise(double sec, double amp, int seed = 1)
    {
        var rng = new Random(seed);
        var x = new float[(int)(sec * Sr)];
        for (int i = 0; i < x.Length; i++) x[i] = (float)(amp * (rng.NextDouble() * 2 - 1));
        return x;
    }

    // Syllable-like bursts of a formant-shaped harmonic voice with drifting pitch plus a little noise.
    private static float[] SpeechLike(double sec)
    {
        var rng = new Random(7);
        var x = new float[(int)(sec * Sr)];
        double phase = 0;
        for (int i = 0; i < x.Length; i++)
        {
            double t = (double)i / Sr;
            double env = Math.Max(0, Math.Sin(2 * Math.PI * 3.5 * t));
            double f0 = 120 + 30 * Math.Sin(2 * Math.PI * 0.7 * t);
            phase += 2 * Math.PI * f0 / Sr;
            double s = 0;
            for (int h = 1; h <= 30; h++)
            {
                double f = f0 * h;
                if (f > 3800) break;
                double g = Math.Exp(-Math.Pow((f - 500) / 250, 2)) + 0.7 * Math.Exp(-Math.Pow((f - 1500) / 350, 2)) + 0.5 * Math.Exp(-Math.Pow((f - 2500) / 400, 2));
                s += g * Math.Sin(h * phase + h);
            }
            x[i] = (float)(0.15 * env * s + 0.01 * (rng.NextDouble() - 0.5));
        }
        return x;
    }

    private static void Feed(ClipRecorder r, float[] audio, bool open)
    {
        for (int o = 0; o < audio.Length; o += 960)
            r.Enqueue(audio.AsSpan(o, Math.Min(960, audio.Length - o)).ToArray(), open);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--robot-checks-decoder-sleep")
        {
            File.WriteAllText(args[1] + ".started", Environment.ProcessId.ToString());
            Thread.Sleep(TimeSpan.FromSeconds(15));
            File.WriteAllText(args[1] + ".completed", "finished");
            return 0;
        }
        if (args.Length >= 2 && args[0] == "--robot-checks-decoder-fail")
        {
            for (int i = 0; i < 30; i++) Console.WriteLine($"diagnostic-line-{i}");
            Console.WriteLine("token=output-secret");
            Console.WriteLine("Authorization: Bearer bearer-secret");
            Console.Error.WriteLine("password=stderr-secret");
            Console.Error.WriteLine(new string('\u00e9', 1500));
            return 7;
        }
        if (args.Length == 4 && args[0] == "--robot-checks-decoder-raw")
        {
            byte[] pcm = File.ReadAllBytes(args[3]);
            bool headerless = pcm.Length > 0 && !pcm.AsSpan().StartsWith("RIFF"u8);
            Console.WriteLine($"DTMF: {(args[2] == "raw" && headerless ? "1" : "bad-input")}");
            return 0;
        }
        if (args.Length == 2 && args[0] == "--robot-checks-decoder-empty") return 0;
        if (args.Length == 2 && args[0] == "--robot-checks-decoder-encrypted")
        {
            Console.WriteLine("{\"Protocol\":\"DMR\",\"IsEncrypted\":true,\"Summary\":\"Encrypted\"}");
            return 0;
        }
        if (args.Length == 2 && args[0] == "--robot-checks-decoder-crc")
        {
            Console.Error.WriteLine("Sync: +DMR | Color Code=07 | CRC ERR\nNo sync detected");
            return 0;
        }
        if (args.Length == 6 && args[0] == "--robot-checks-decoder-dsd")
        {
            byte[] output = System.Text.Encoding.UTF8.GetBytes(
                "\u001b[32m\u250c\u2500\u2500\u2500\u2510\u001b[0m\n\u2502 Build info: DSD-FME \u2502\n+---+---+\n" +
                string.Concat(Enumerable.Repeat("\u2003\n\n", 25)) +
                "\u2502 Sync: +DMR Color Code=07 \u2502\nAudio header error check\n");
            Console.OpenStandardError().Write(output);
            return args[2] == "-o" && args[3] == "null" && args[4] == "-s"
                && args[5] is "48000" or "96000" ? 0 : 1;
        }

        if (args.Length == 8 && args[0] == "--robot-checks-decoder-voice")
        {
            // Mirrors real DSD-FME: audio on stdout (here spoofing log text), log on stderr, voice in the -w file.
            Console.OpenStandardOutput().Write("Sync: +DMR Color Code=01 Encrypted"u8);
            Console.Error.Write("Sync: +P25p1 NAC/CC: 028;  LDU1\n Group Voice Channel User - Group 40 Source 1\n"
                + (Path.GetFileName(args[1]).StartsWith("secret", StringComparison.Ordinal)
                    ? " HDU  ALG ID: 0x84 KEY ID: 0x0001\n" : ""));
            using var voice = new WaveFileWriter(args[7], new WaveFormat(8000, 16, 2));
            voice.Write(new byte[] { 1, 2, 3, 4 }, 0, 4);
            return 0;
        }

        AnalyzerChecks();
        SignalClassifierChecks();
        SignalClueChecks();
        DigitalDecoderChecks();
        LoggerRotationChecks();
        DigitalPassbandChecks();
        Check(AppTime.LogStamp(new DateTime(2026, 1, 15, 22, 0, 0, DateTimeKind.Utc)) == "2026-01-15 17:00:00.000 -05:00"
            && AppTime.LogStamp(new DateTime(2026, 7, 15, 2, 0, 0, DateTimeKind.Utc)) == "2026-07-14 22:00:00.000 -04:00",
            "Log times are US Eastern, including daylight saving and date rollover");
        PolicyChecks();
        BandStepCaptureChecks();
        BandChannelChecks();
        StoreChecks();
        MigrationPipelineChecks();
        TranscriptionFilterChecks();
        RecentClipBandColumnChecks();
        IncomingTranscriptionChecks();
        DurableAiChecks();
        ExistingClipStatusChecks();
        ParseChecks();
        RecorderChecks();
        RecordingContinuityChecks();
        ScannerHangChecks();
        RetuneSettlingChecks.Run(Check);
        SpeechSkipChecks();
        SpeechSkipRecorderChecks();
        SquelchInactivityChecks();
        ScreenerChecks();
        InterferenceChecks();
        ScreenerPipelineChecks();
         AutoReleaseChecks();
        SettingsChecks();
        OllamaTimeoutChecks();
        ClipDetailsChecks();
        if (Environment.GetEnvironmentVariable("RANDYSDR_WHISPER_TEST_WAV") is { Length: > 0 } wav)
        {
            using var transcriber = new WhisperTranscriber(() => new RobotConfig());
            string transcript = transcriber.TranscribeAsync(wav, CancellationToken.None).GetAwaiter().GetResult();
            Check(transcript.Contains("radio", StringComparison.OrdinalIgnoreCase),
                "local Whisper model transcribes generated speech");
        }

        Console.WriteLine(_failures == 0 ? "ALL PASSED" : $"{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void LoggerRotationChecks()
    {
        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-logger-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "robot-log.txt");
            File.WriteAllBytes(path, new byte[5 * 1024 * 1024 + 1]);
            using (var logger = new RobotLogger(directory))
                logger.LogInfo("test", "new session entry");

            Check(File.Exists(path + ".1") && new FileInfo(path + ".1").Length > 5 * 1024 * 1024
                && File.ReadAllText(path).Contains("new session entry"),
                "Robot logs rotate into bounded archives while new entries continue in the active file");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void InterferenceChecks()
    {
        // Loud, constant, high-pitched buzz like the captures that held the scanner for 120 s.
        float[] Buzz(double seconds)
        {
            var random = new Random(3);
            return Enumerable.Range(0, (int)(seconds * Sr)).Select(i => (float)(0.3 * Math.Sin(2 * Math.PI * 4730 * i / Sr)
                + 0.3 * Math.Sin(2 * Math.PI * 6170 * i / Sr) + 0.25 * (random.NextDouble() - 0.5))).ToArray();
        }
        float[] FourFsk(int baud, double seconds)
        {
            var random = new Random(baud);
            var levels = new[] { -1.0, -1.0 / 3, 1.0 / 3, 1.0 };
            var audio = new float[(int)(seconds * Sr)];
            double level = 0, symbol = 0, smoothing = 1 - Math.Exp(-2 * Math.PI * baud * 0.6 / Sr);
            for (int i = 0; i < audio.Length; i++)
            {
                if (i % (Sr / baud) == 0) symbol = levels[random.Next(4)];
                level += smoothing * (symbol - level);
                audio[i] = (float)(0.4 * level);
            }
            return audio;
        }

        var buzz = new ScreenerDetector(Sr, 4);
        buzz.Add(Buzz(4));
        Check(buzz.Reason == "interference", $"screener rejects a constant buzz ({buzz.Reason})");
        foreach (int baud in new[] { 4800, 2400 })
        {
            var digital = new ScreenerDetector(Sr, 4);
            digital.Add(FourFsk(baud, 30));
            var skip = new SpeechSkipDetector(Sr);
            skip.Add(FourFsk(baud, 30));
            Check(digital.Reason == null && !digital.Stale && !skip.ShouldSkip(10),
                $"{baud}-baud 4FSK is never screened or skipped");
        }
        var late = new ScreenerDetector(Sr, 4);
        late.Add(SpeechLike(2));
        late.Add(Buzz(18));
        Check(!late.Stale, "a protected lock tolerates brief junk");
        late.Add(Buzz(2));
        Check(late.Stale && late.Reason == null, "a protected lock stuck on junk is released without discarding it");
        late.Add(SpeechLike(2));
        Check(!late.Stale, "content resets the stuck-on-junk timer");
        Check(SignalClassifier.Classify(Buzz(6), Sr).Kind == SignalKind.CarrierSpur,
            "interference is not sent to the digital decoder");

        // Steady hiss with a faint tone, like the signal that held 444.135 MHz for 120 s per lock.
        var hissRandom = new Random(5);
        float low = 0;
        var hiss = Enumerable.Range(0, 4 * Sr).Select(i =>
        {
            low += 0.4f * ((float)hissRandom.NextDouble() - 0.5f - low);
            return low + (float)(0.035 * Math.Sin(2 * Math.PI * 1000 * i / Sr));
        }).ToArray();
        var steady = new ScreenerDetector(Sr, 4);
        steady.Add(hiss);
        Check(steady.Reason == "noise", $"screener rejects steady hiss ({steady.Reason})");

        var offTune = SpeechLike(6).Select(sample => sample + 0.6f).ToArray();
        Check(SignalClassifier.Classify(offTune, Sr).Kind == SignalKind.AnalogVoice,
            "speech with an off-frequency DC offset is still analog voice");

        // A carrier 5 kHz above the measured channel is located at its own frequency.
        const int rate = 2_400_000;
        var iq = new byte[HopMeasurement.FftSize * 8 * 2];
        for (int n = 0; n < iq.Length / 2; n++)
        {
            double phase = 2 * Math.PI * 205_000 * n / rate;
            iq[2 * n] = (byte)Math.Round(127.5 + 40 * Math.Cos(phase));
            iq[2 * n + 1] = (byte)Math.Round(127.5 + 40 * Math.Sin(phase));
        }
        var measurement = new HopMeasurement();
        measurement.Measure(iq, rate);
        double centre = measurement.SignalCentre(200_000, 8_000,
            measurement.NoiseFloorDb(25_000));
        Check(Math.Abs(centre - 205_000) < 700, $"scanner finds the signal centre ({centre:F0} Hz)");
    }

    // On-channel FSK with DMR's inner deviation must survive the NFM chain undistorted.
    private static void DigitalPassbandChecks()
    {
        const int sampleRate = 2_400_000, samplesPerSymbol = 20, symbols = 1200;
        const double deviationHz = 648;
        var random = new Random(1);
        var sent = Enumerable.Range(0, symbols).Select(_ => random.Next(2) * 2 - 1).ToArray();
        var iq = new byte[symbols * samplesPerSymbol * (sampleRate / 48000) * 2];
        double phase = 0;
        for (int n = 0; n < iq.Length / 2; n++)
        {
            phase += 2 * Math.PI * deviationHz * sent[n / (iq.Length / 2 / symbols)] / sampleRate;
            iq[2 * n] = (byte)Math.Round(127.5 + 40 * Math.Cos(phase));
            iq[2 * n + 1] = (byte)Math.Round(127.5 + 40 * Math.Sin(phase));
        }

        var demodulator = new FmDemodulator(sampleRate) { Mode = DemodulationMode.NarrowFm, CaptureCleanAudio = true };
        demodulator.Demodulate(iq);
        float[] audio = demodulator.LastCleanAudio!;
        double expected = 2 * Math.PI * deviationHz / 48000 * 1.4;
        double error = Enumerable.Range(0, samplesPerSymbol).Min(delay => Math.Sqrt(Enumerable.Range(200, symbols - 201)
            .Average(s => Math.Pow(audio[s * samplesPerSymbol + delay + samplesPerSymbol / 2] / expected - sent[s], 2))));
        Check(error < 0.2, $"NFM preserves on-channel digital symbols (RMS error {error:P0})");
    }

    private static void BandStepCaptureChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-band-step-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            double step = 1_250;
            using var pipeline = new ReceiverPipeline(2_400_000);
            using (var controller = new RobotController(
                new RobotConfig { ClipFolder = dir, RecordClips = true, MinFreeGb = 0 },
                new RobotStore(Path.Combine(dir, "robot.db")), () => step))
            {
                controller.AttachPipeline(pipeline);
                const double hz = 136_001_250;
                typeof(RobotController).GetMethod("OnSignalLocked", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { hz, 10d });
                controller.Recorder.Drain();
                var info = (ClipInfo)typeof(ClipRecorder).GetField("_info", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(controller.Recorder)!;
                Feed(controller.Recorder, Tone(1000, 1), true);
                step = 25_000;
                controller.Recorder.End("released");
                controller.Recorder.Drain();
                SpinWait.SpinUntil(() => controller.Store.RecentClips(10).Any(c => c.LockId == info.LockId), TimeSpan.FromSeconds(10));
                var row = controller.Store.RecentClips(10).SingleOrDefault(c => c.LockId == info.LockId);
                Check(info.ScanStepHz == 1_250 && row != null && row.Key == LockoutPolicy.ChannelKey(hz, 1_250)
                    && row.Key != LockoutPolicy.ChannelKey(hz, step),
                    "deferred robot analysis uses the scan step captured at lock, not the next band's step");
                Check(row is { Class: "UNCERTAIN", Status: "analysis-disabled", RmsDb: null }
                    && !controller.Config.Transcribe && !controller.Config.Classify,
                    "recording defaults bypass clip analysis, transcription and Ollama");
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    private static void IncomingTranscriptionChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-incoming-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var store = new RobotStore(Path.Combine(dir, "robot.db"));
            var config = new RobotConfig
            {
                ClipFolder = dir, MinFreeGb = 0, Transcribe = true, Classify = false, AnalyzeClips = true,
                TriageMinSpeechSeconds = 10, LockoutMode = AutoLockoutMode.Auto
            };
            var responses = new System.Collections.Concurrent.ConcurrentQueue<Func<Task<string>>>();
            Func<string, CancellationToken, Task<string>> fakeTranscribe = (_, _) =>
            {
                if (!responses.TryDequeue(out var response))
                    throw new InvalidOperationException("Unexpected transcription");
                return response();
            };
            var constructor = typeof(RobotController).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(RobotConfig), typeof(RobotStore), typeof(Func<double>), typeof(Func<string, CancellationToken, Task<string>>) }, null)!;
            using (var controller = (RobotController)constructor.Invoke(new object[] { config, store, (Func<double>)(() => 25_000), fakeTranscribe }))
            {
                const double hz = 146_520_000;
                long key = LockoutPolicy.ChannelKey(hz, 25_000);
                void Record(long lockId, float[] samples, double frequency = hz)
                {
                    controller.Recorder.Begin(new ClipInfo(lockId, frequency, "NFM", 10));
                    Feed(controller.Recorder, samples, true);
                    controller.Recorder.End("released");
                    controller.Recorder.Drain();
                }
                ClipRow? WaitFor(long lockId, string status)
                {
                    SpinWait.SpinUntil(() => store.RecentClips(20).Any(c => c.LockId == lockId && c.Status == status),
                        TimeSpan.FromSeconds(20));
                    return store.RecentClips(20).SingleOrDefault(c => c.LockId == lockId);
                }

                var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                responses.Enqueue(() => pending.Task);
                Record(101, Tone(1000, 3));
                var tone = WaitFor(101, "ai-queued");
                Check(tone is { Class: "TONE", Status: "ai-queued" }
                    && store.History(key, DateTime.UtcNow.AddHours(-1)).Single().Class == ClipClass.Uncertain,
                    "tone clip reaches AI and pending triage cannot trigger lockout");
                store.AddLockout(key, hz, "test", "active", DateTime.UtcNow);
                controller.RefreshLockoutCache();
                pending.SetResult("detected speech");
                tone = WaitFor(101, "transcribed");
                Check(tone is { Class: "TONE", Transcript: "detected speech", Status: "transcribed" }
                    && store.HasVoice(key, DateTime.UtcNow.AddHours(-1))
                    && SpinWait.SpinUntil(() => !store.HasOpenLockout(key), TimeSpan.FromSeconds(5)),
                    "transcript preserves triage class, protects channel and restores lockout");

                responses.Enqueue(() => Task.FromResult("uncertain speech"));
                Record(102, SpeechLike(4.5));
                Check(WaitFor(102, "transcribed") is { Class: "UNCERTAIN", Transcript: "uncertain speech", Status: "transcribed" },
                    "inconclusive clip reaches transcription");

                responses.Enqueue(() => Task.FromResult("carrier speech"));
                Record(103, new float[Sr * 3]);
                Check(WaitFor(103, "transcribed") is { Class: "CARRIER", Transcript: "carrier speech", Status: "transcribed" },
                    "carrier clip reaches transcription");

                responses.Enqueue(() => Task.FromResult(""));
                Record(104, Tone(1000, 3));
                Check(WaitFor(104, "no-speech") is { Class: "TONE", Transcript: "", Status: "no-speech" },
                    "empty transcription reports no speech");

                responses.Enqueue(() => Task.FromException<string>(new InvalidOperationException("test failure")));
                Record(105, Tone(1000, 3));
                var failed = WaitFor(105, "ai-failed");
                Check(failed is { Status: "ai-failed" }
                    && store.History(key, DateTime.UtcNow.AddHours(-1)).Any(c => c.LockId == 105 && c.Class == ClipClass.Uncertain),
                    "failed transcription is visible and does not count as junk");

                var briefSpeech = new float[Sr * 2];
                SpeechLike(0.4).CopyTo(briefSpeech, 0);
                responses.Enqueue(() => Task.FromResult("brief speech"));
                Record(110, briefSpeech);
                Check(WaitFor(110, "transcribed") is { Class: "UNCERTAIN", SpeechSec: < 0.3, Transcript: "brief speech", Status: "transcribed" },
                    "inconclusive clip with less than 0.3 seconds of detected speech reaches transcription");

                responses.Enqueue(() => Task.FromResult("I'm sorry."));
                Record(119, SpeechLike(2));
                Check(WaitFor(119, "transcript-junk") is
                    { Class: "NOISE", Transcript: "", RejectedTranscript: "I'm sorry.", Status: "transcript-junk" },
                    "short apology hallucination is retained as rejected text and marked noise");

                config.Transcribe = false;
                Record(106, Tone(1000, 3));
                var disabled = WaitFor(106, "non-voice");
                Check(disabled is { Class: "TONE", Status: "non-voice" },
                    "disabled transcription retains triage-only behavior");
                responses.Enqueue(() => Task.FromResult("manual speech"));
                if (disabled != null) controller.Reprocess(disabled.Id);
                Check(WaitFor(106, "transcribed") is { Transcript: "manual speech", Status: "transcribed" },
                    "manual re-run remains available when transcription is disabled");

                config.Transcribe = true;
                const double deletedHz = 152_000_000;
                long deletedKey = LockoutPolicy.ChannelKey(deletedHz, 25_000);
                var previous = new ClipResult(new ClipInfo(200, deletedHz, "NFM", 10), Path.Combine(dir, "previous.wav"),
                    DateTime.UtcNow, 3, 3, "released", false);
                var deletedMetrics = ClipAnalyzer.Analyze(Tone(1000, 3), Sr);
                store.InsertClip(previous, deletedMetrics, deletedKey);
                store.InsertClip(previous with { Info = previous.Info with { LockId = 201 } }, deletedMetrics, deletedKey);
                var deletedPending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                responses.Enqueue(() => deletedPending.Task);
                Record(202, Tone(1000, 3), deletedHz);
                var deletedClip = WaitFor(202, "ai-queued");
                Check(deletedClip != null, "clip awaiting transcription is available for deletion");
                if (deletedClip != null) controller.DeleteClip(deletedClip.Id);
                deletedPending.SetResult("");
                responses.Enqueue(() => Task.FromResult("next clip"));
                Record(203, Tone(1000, 3), 153_000_000);
                Check(WaitFor(203, "transcribed") is { Transcript: "next clip" }
                    && deletedClip != null && !File.Exists(deletedClip.Path) && store.GetClip(deletedClip.Id)!.Deleted
                    && !store.HasOpenLockout(deletedKey),
                    "deleting an in-flight clip removes its audio and skips its late AI result");

                const double junkHz = 151_000_000;
                long junkKey = LockoutPolicy.ChannelKey(junkHz, 25_000);
                for (int i = 0; i < 3; i++)
                {
                    responses.Enqueue(() => Task.FromResult(""));
                    Record(107 + i, Tone(1000, 3), junkHz);
                    Check(WaitFor(107 + i, "no-speech") is { Status: "no-speech" },
                        $"non-speech lock {i + 1} completes transcription");
                }
                Check(SpinWait.SpinUntil(() => store.HasOpenLockout(junkKey), TimeSpan.FromSeconds(5)),
                    "confirmed non-speech clips still trigger lockout policy");
                var automatic = store.Lockouts("active").Single(l => l.Key == junkKey);
                Check(automatic.ExpiresUtc - automatic.CreatedUtc == LockoutPolicy.AutoCooldown
                    && automatic.ExpiresUtc - automatic.CreatedUtc <= TimeSpan.FromMinutes(2),
                    "automatic junk lockouts expire after a bounded cooldown");

                config.AnalyzeClips = false;
                responses.Enqueue(() => Task.FromResult("without triage"));
                Record(111, Tone(1000, 3));
                Check(WaitFor(111, "transcribed") is
                    { Class: "UNCERTAIN", RmsDb: null, Transcript: "without triage" },
                    "optional transcription works while ClipAnalyzer is bypassed");

                const double filteredHz = 154_000_000;
                long filteredKey = LockoutPolicy.ChannelKey(filteredHz, 25_000);
                string[] junk = { "*BOOM*", "*train noise*", "[tires rattling]", "Thank you. Thank you." };
                for (int i = 0; i < junk.Length; i++)
                {
                    string output = junk[i];
                    responses.Enqueue(() => Task.FromResult(output));
                    Record(120 + i, SpeechLike(2), filteredHz);
                    var flagged = WaitFor(120 + i, "transcript-junk");
                    Check(flagged is { Class: "NOISE", Transcript: "", Status: "transcript-junk" }
                        && flagged.RejectedTranscript == output && File.Exists(flagged.Path),
                        $"junk transcript {i + 1} is flagged and retained for review");
                }
                Check(!store.HasVoice(filteredKey, DateTime.UtcNow.AddHours(-1))
                    && store.History(filteredKey, DateTime.UtcNow.AddHours(-1)).All(h => h.Class == ClipClass.Uncertain)
                    && !store.HasOpenLockout(filteredKey),
                    "flagged transcripts neither protect as voice nor become automatic lockout evidence");
                var retry = store.RecentClips(20).Single(c => c.LockId == 121);
                responses.Enqueue(() => Task.FromResult("clear speech"));
                controller.Reprocess(retry.Id);
                Check(WaitFor(121, "transcribed") is
                    { Class: "UNCERTAIN", Transcript: "clear speech", RejectedTranscript: null },
                    "a successful re-run clears the junk flag and restores uncertain audio classification");
                var correction = store.RecentClips(20).Single(c => c.LockId == 120);
                controller.MarkWrong(correction.Id);
                Check(store.GetClip(correction.Id) is { Class: "VOICE", Status: "needs-review", Wrong: true }
                    && store.HasVoice(filteredKey, DateTime.UtcNow.AddHours(-1)),
                    "a user correction protects a flagged clip");
                responses.Enqueue(() => Task.FromResult("unit five [noise] proceed"));
                Record(125, SpeechLike(2), filteredHz);
                Check(WaitFor(125, "transcribed") is { Transcript: "unit five [noise] proceed" },
                    "speech mixed with a caption remains a transcript");
                var previousSpeech = store.RecentClips(20).Single(c => c.LockId == 102);
                responses.Enqueue(() => Task.FromResult("*BOOM*"));
                controller.Reprocess(previousSpeech.Id);
                Check(WaitFor(102, "transcribed") is { Transcript: "uncertain speech", RejectedTranscript: null },
                    "junk from a re-run does not replace an accepted transcript");
            }

            using (var retention = new RobotStore(Path.Combine(dir, "retention.db")))
            {
                var now = DateTime.UtcNow;
                var toneMetrics = ClipAnalyzer.Analyze(Tone(1000, 2), Sr);
                var old = new ClipResult(new ClipInfo(1, 150_000_000, "NFM", 10), Path.Combine(dir, "missing.wav"),
                    now.AddDays(-4), 2, 2, "released", false);
                long transcriptId = retention.InsertClip(old, toneMetrics, 1);
                retention.SetTranscript(transcriptId, "speech");
                long pendingId = retention.InsertClip(old, toneMetrics, 2, true);
                long junkId = retention.InsertClip(old, toneMetrics, 3);
                long flaggedId = retention.InsertClip(old, toneMetrics, 4);
                retention.SetRejectedTranscript(flaggedId, "*BOOM*");
                long digitalId = retention.InsertClip(old with { SignalKind = SignalKind.DataBurst }, toneMetrics, 5);
                retention.PurgeAudio(30, 3, now);
                Check(!retention.GetClip(transcriptId)!.Deleted && !retention.GetClip(pendingId)!.Deleted
                    && !retention.GetClip(flaggedId)!.Deleted && !retention.GetClip(digitalId)!.Deleted
                    && retention.GetClip(junkId)!.Deleted,
                    "transcribed and pending clips use voice retention despite non-voice triage");
                Check(retention.History(5, now.AddDays(-30)).Single().Class == ClipClass.Uncertain,
                    "digital-kind clips cannot become automatic noise lockout evidence");
                retention.SetWrong(transcriptId, true);
                Check(!retention.HasVoice(1, now.AddDays(-30))
                    && retention.History(1, now.AddDays(-30)).Single().Class == ClipClass.Tone,
                    "user correction overrides transcript-based channel protection");
            }

            // Expired audio is purged even when no new clip ever arrives (e.g. recording paused for low disk).
            var idleStore = new RobotStore(Path.Combine(dir, "idle-purge.db"));
            string expired = Path.Combine(dir, "expired.wav");
            File.WriteAllBytes(expired, new byte[44]);
            long expiredId = idleStore.InsertClip(new ClipResult(new ClipInfo(1, 150_000_000, "NFM", 10), expired,
                DateTime.UtcNow.AddDays(-40), 2, 2, "released", false), ClipAnalyzer.Analyze(Tone(1000, 2), Sr), 1);
            using (var idle = new RobotController(new RobotConfig { ClipFolder = dir, MinFreeGb = 0 }, idleStore, () => 25_000))
                Check(SpinWait.SpinUntil(() => idleStore.GetClip(expiredId)!.Deleted, 5000) && !File.Exists(expired),
                    "an idle robot purges expired audio");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void DurableAiChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-durable-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "audio.wav");
            using (var writer = new WavClipWriter(path, Sr)) writer.Write(Tone(500, 1));
            string db = Path.Combine(dir, "robot.db");
            var result = new ClipResult(new ClipInfo(1, 146_520_000, "NFM", 10), path,
                DateTime.UtcNow, 1, 1, "released", false);
            long retryId;
            using (var store = new RobotStore(db))
            {
                for (int i = 0; i < 205; i++)
                {
                    long id = store.InsertClip(result with { Info = result.Info with { LockId = i } }, null, i, true);
                    if (i == 0) store.SetStatus(id, "ai-queue-full");
                }
                retryId = store.InsertClip(result, null, 300, true);
                var now = DateTime.UtcNow;
                store.ScheduleAiRetry(retryId, 0, "ai-failed", now);
                long dueId = store.InsertClip(result, null, 301, true);
                store.ScheduleAiRetry(dueId, 1, "ai-failed", now.AddMinutes(-5));
                Check(store.PendingAiCount() == 207
                    && store.NextAiClip(now.AddMinutes(3)) is { Clip.Id: > 0 },
                    "AI backlog is durable and not capped at the old in-memory limit");
            }
            int calls = 0;
            var config = new RobotConfig { ClipFolder = dir, MinFreeGb = 0, Transcribe = true, Classify = false };
            Func<string, CancellationToken, Task<string>> fake = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult("recovered");
            };
            var constructor = typeof(RobotController).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(RobotConfig), typeof(RobotStore), typeof(Func<double>), typeof(Func<string, CancellationToken, Task<string>>) }, null)!;
            var reopened = new RobotStore(db);
            using (var controller = (RobotController)constructor.Invoke(new object[] { config, reopened, (Func<double>)(() => 25_000), fake }))
            {
                Check(SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 206 && reopened.PendingAiCount() == 1, TimeSpan.FromSeconds(20)),
                    "restart processes queued, overflowed, and due failed jobs");
                Check(reopened.GetClip(retryId)?.Status == "ai-failed"
                    && reopened.NextAiClip(DateTime.UtcNow) == null
                    && reopened.NextAiClip(DateTime.UtcNow.AddMinutes(3))?.Clip.Id == retryId,
                    "failed jobs retain their retry delay across restart");
                controller.DeleteClip(retryId);
                Check(reopened.NextAiClip(DateTime.UtcNow.AddMinutes(3)) == null,
                    "deleted pending jobs are not retried");
            }

            string cancelDb = Path.Combine(dir, "cancel.db");
            string cancelPath = Path.Combine(dir, "cancel.wav");
            using (var writer = new WavClipWriter(cancelPath, Sr)) writer.Write(Tone(500, 1));
            long cancelId;
            using (var store = new RobotStore(cancelDb))
                cancelId = store.InsertClip(result with { Path = cancelPath }, null, 1, true);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<string, CancellationToken, Task<string>> waiting = async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "";
            };
            using (var controller = (RobotController)constructor.Invoke(new object[] {
                config, new RobotStore(cancelDb), (Func<double>)(() => 25_000), waiting }))
            {
                Check(started.Task.Wait(TimeSpan.FromSeconds(10)), "in-flight transcription starts before shutdown");
                controller.Reprocess(cancelId);
                controller.Reprocess(cancelId);
            }
            var afterCancel = new RobotStore(cancelDb);
            int recoveredCalls = 0;
            Func<string, CancellationToken, Task<string>> recover = (_, _) =>
            {
                Interlocked.Increment(ref recoveredCalls);
                return Task.FromResult("after restart");
            };
            using (var controller = (RobotController)constructor.Invoke(new object[] {
                config, afterCancel, (Func<double>)(() => 25_000), recover }))
            {
                Check(SpinWait.SpinUntil(() => afterCancel.GetClip(cancelId)?.Status == "transcribed", TimeSpan.FromSeconds(10))
                    && recoveredCalls == 1, "shutdown cancellation preserves one deduplicated job for restart");
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void AnalyzerChecks()
    {
        Check(ClipAnalyzer.Analyze(new float[Sr * 3], Sr).Class == ClipClass.Carrier, "silence -> Carrier");
        Check(ClipAnalyzer.Analyze(Tone(1000, 3), Sr).Class == ClipClass.Tone, "steady tone -> Tone");
        var noise = ClipAnalyzer.Analyze(Noise(3, 0.3), Sr);
        Check(noise.Class is ClipClass.Noise or ClipClass.Carrier, $"white noise not Voice/Tone ({noise.Class})");
        var speech = ClipAnalyzer.Analyze(SpeechLike(4), Sr);
        Check(speech.Class == ClipClass.Voice, $"speech-like -> Voice ({speech.Class}, speech {speech.SpeechSec:F1}s)");
        var strict = ClipAnalyzer.Analyze(SpeechLike(4), Sr, new ClipAnalyzerOptions(10, 0.20, 0.05));
        Check(strict.Class == ClipClass.Uncertain, "configured speech duration changes triage");
    }

    private static void SignalClueChecks()
    {
        const int rate = 48000;
        var random = new Random(7);
        // No carrier: random IQ through the real narrow-FM receiver chain.
        var iq = new byte[240_000 * 5 * 2];
        for (int i = 0; i < iq.Length; i++) iq[i] = (byte)random.Next(120, 136);
        var demodulator = new FmDemodulator(240_000) { Mode = DemodulationMode.NarrowFm, CaptureCleanAudio = true };
        demodulator.Demodulate(iq);
        float[] hiss = demodulator.LastCleanAudio!;

        Check(SignalClueAnalyzer.Analyze(hiss, rate, true) is { NoiseOnly: true, CtcssHz: null, SymbolRate: null },
            "open-squelch hiss is labelled noise");
        Check(!SignalClueAnalyzer.Analyze(hiss, rate, false).NoiseOnly, "noise labelling is limited to narrow FM");
        var burst = (float[])hiss.Clone();
        for (int i = rate; i < rate + rate * 3 / 10; i++)
            burst[i] = (float)(0.4 * Math.Sin(2 * Math.PI * 1200 * i / rate));
        Check(SignalClueAnalyzer.Analyze(burst, rate, true) is { NoiseOnly: false } brief
            && brief.Describe() == "Brief signal 0.3 s", "a short burst inside hiss is not noise");

        var toned = Enumerable.Range(0, rate * 6).Select(i => (float)(0.08 * Math.Sin(2 * Math.PI * 94.8 * i / rate)
            + 0.2 * Math.Sin(2 * Math.PI * 700 * i / rate) * Math.Sin(2 * Math.PI * 3 * i / rate))).ToArray();
        var clue = SignalClueAnalyzer.Analyze(toned, rate, true);
        Check(clue.CtcssHz == 94.8 && clue.SymbolRate == null && clue.Describe() == "CTCSS 94.8 Hz",
            $"a sub-audible tone is reported without a symbol rate ({clue})");

        foreach (int baud in new[] { 2400, 4800 })
        {
            // Band-limited random four-level symbols, like a demodulated 4FSK channel.
            int perSymbol = rate / baud, window = perSymbol * 3 / 4;
            var symbols = Enumerable.Range(0, baud * 3).SelectMany(_ =>
                Enumerable.Repeat((random.Next(4) * 2 - 3) * 0.1f, perSymbol)).ToArray();
            var shaped = new float[symbols.Length];
            for (int i = window; i < symbols.Length; i++)
                for (int j = 0; j < window; j++) shaped[i] += symbols[i - j] / window;
            var digital = SignalClueAnalyzer.Analyze(shaped, rate, true);
            Check(digital.SymbolRate == baud && digital.CtcssHz == null, $"{baud} baud four-level data is hinted ({digital})");
        }

        var tone = Enumerable.Range(0, rate * 3)
            .Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * 1200 * i / rate))).ToArray();
        Check(SignalClueAnalyzer.Analyze(tone, rate, true).SymbolRate == null, "a steady tone is not mistaken for data");

        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-clues-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "hiss.wav");
            using (var writer = new WavClipWriter(path, rate)) writer.Write(hiss);
            var store = new RobotStore(Path.Combine(directory, "robot.db"));
            using var controller = new RobotController(
                new RobotConfig { ClipFolder = directory, Transcribe = true }, store, () => 25_000);
            var clip = new ClipResult(new ClipInfo(1, 144_390_000, "NarrowFm", 10), path,
                DateTime.UtcNow, 5, 5, "released", false);
            typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(controller, new object[] { clip });
            var row = store.RecentClips(1).Single();
            Check(row is { SignalKind: SignalKind.Noise, Status: "transcription-skipped", Clues: "Noise only" }
                && store.PendingAiCount() == 0 && File.Exists(path),
                "noise clips are labelled, kept and not queued for AI");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static void SignalClassifierChecks()
    {
        var voice = SignalClassifier.Classify(SpeechLike(3), Sr);
        Check(voice.Kind == SignalKind.AnalogVoice && voice.ShouldTranscribe,
            "analog voice is classified and kept for Whisper");

        var burst = new float[Sr * 3];
        int periodSamples = Sr / 5;
        int burstSamples = Sr / 12;
        for (int i = 0; i < burst.Length; i++)
            if (i % periodSamples < burstSamples)
                burst[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 1200 * i / Sr));
        var burstResult = SignalClassifier.Classify(burst, Sr);
        Check(burstResult.Kind == SignalKind.DataBurst && !burstResult.ShouldTranscribe
            && burstResult.EnvelopePeriodicity >= 0.78,
            "periodic burst is classified as data and skipped by the Whisper gate");

        var tone = SignalClassifier.Classify(Tone(1000, 3), Sr);
        Check(tone.Kind == SignalKind.CarrierSpur && !tone.ShouldTranscribe,
            "constant tone is classified as a carrier spur and skipped");
        var paddedTone = new float[Sr * 5];
        Tone(1000, 3).CopyTo(paddedTone, Sr);
        Check(SignalClassifier.Classify(paddedTone, Sr).Kind == SignalKind.CarrierSpur,
            "leading and trailing silence do not hide a carrier classification");

        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-signal-gate-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "tone.wav");
            using (var writer = new WavClipWriter(path, Sr)) writer.Write(Tone(1000, 3));
            var store = new RobotStore(Path.Combine(directory, "robot.db"));
            using (var controller = new RobotController(
                new RobotConfig { ClipFolder = directory, Transcribe = true }, store, () => 25_000))
            {
                var clip = new ClipResult(new ClipInfo(1, 150_000_000, "NFM", 10), path,
                    DateTime.UtcNow, 3, 3, "released", false);
                typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { clip });
                var row = store.RecentClips(1).Single();
                Check(row is { SignalKind: SignalKind.CarrierSpur, Status: "transcription-skipped",
                        ClassifierSignalKind: SignalKind.CarrierSpur, SignalClassifierConfidence: not null,
                        DecodeSummary: "Suspected carrier spur (skipped Whisper)" }
                    && store.PendingAiCount() == 0 && File.Exists(path),
                    "non-voice pre-gate persists its reason and keeps the WAV without queueing Whisper");
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static void DigitalDecoderChecks()
    {
        Check(new[] { SignalKind.DigitalVoice, SignalKind.DataBurst, SignalKind.CarrierSpur }
                .All(kind => !WhisperTranscriber.ShouldTranscribe(kind))
            && WhisperTranscriber.ShouldTranscribe(SignalKind.AnalogVoice)
            && WhisperTranscriber.ShouldTranscribe(SignalKind.Unknown),
            "only analog/unknown kinds are eligible to reach Whisper");

        var dmr = SidecarDecoderClient.ParseDsdFmeOutput(
            "Sync: +DMR MS/DM MODE/MONO | Color Code=07 | VC*\r\nSLOT 1 TGT=5000 SRC=123456 Group Encrypted Kirisun Call");
        var p25 = SidecarDecoderClient.ParseDsdFmeOutput(
            "Sync: +P25p1 NAC=0x293\r\nSLOT=2 Group [3031] Encrypted Circuit");
        var noSync = SidecarDecoderClient.ParseDsdFmeOutput("No frame sync detected.");
        Check(dmr is { Protocol: DigitalProtocol.DMR, ColorCodeOrNac: "07", Slot: 1,
                TalkgroupOrId: "5000", IsEncrypted: true, Quality: DigitalDecodeQuality.Decoded }
            && p25 is { Protocol: DigitalProtocol.P25, ColorCodeOrNac: "0x293", Slot: 2,
                TalkgroupOrId: "3031", IsEncrypted: true, Quality: DigitalDecodeQuality.Decoded }
            && noSync.Quality == DigitalDecodeQuality.NoDecode,
            "DSD-FME parser extracts DMR/P25 identifiers, slots, encryption and no-sync status");
        var crcFailed = SidecarDecoderClient.ParseDsdFmeOutput(
            "DSD-FME DMR\nSync: +DMR | Color Code=07 | CRC ERR\nNo sync detected");
        var mixedCrc = SidecarDecoderClient.ParseDsdFmeOutput(
            "Sync: +DMR | TG=999 | Color Code=07 | Encrypted | CRC ERR\nDMR TG=123 CRC OK");
        var onlySync = SidecarDecoderClient.ParseDsdFmeOutput("Sync: +DMR\nNo sync detected");
        var bannerNoSync = SidecarDecoderClient.ParseDsdFmeOutput("DSD-FME DMR mode\nNo sync detected");
        Check(crcFailed.Quality == DigitalDecodeQuality.PartialSync
            && crcFailed.Summary.Contains("CRC", StringComparison.OrdinalIgnoreCase)
            && mixedCrc is { Quality: DigitalDecodeQuality.Decoded, TalkgroupOrId: "123",
                ColorCodeOrNac: null, IsEncrypted: false }
            && mixedCrc.Summary.Contains("CRC", StringComparison.OrdinalIgnoreCase)
            && onlySync.Quality == DigitalDecodeQuality.PartialSync
            && bannerNoSync.Quality == DigitalDecodeQuality.NoDecode,
            "CRC-failed or sync-only DSD-FME output is not treated as a decoded frame");
        var realP25 = SidecarDecoderClient.ParseDsdFmeOutput(
            "17:30:01 Sync: +P25p1 NAC/CC: 028;  LDU1  \n Group Voice Channel User - Group 40 Source 8040801\n"
            + " HDU  ALG ID: 0x80 KEY ID: 0x0000 MI: 0x0000000000000000\n LDU2 ALG ID: 0x80 KEY ID: 0x0000\n"
            + " LDU2 ALG ID: 0x3F KEY ID: 0x1234");
        var encryptedP25 = SidecarDecoderClient.ParseDsdFmeOutput(
            "Sync: +P25p1 NAC/CC: 29A;  HDU\n HDU  ALG ID: 0x84 KEY ID: 0x0001");
        var noise = SidecarDecoderClient.ParseDsdFmeOutput("Sync: -X2-TDMA  NAC: 000; [SLOT0]    VOICE e:");
        Check(realP25 is { Protocol: DigitalProtocol.P25, ColorCodeOrNac: "028", TalkgroupOrId: "40",
                IsEncrypted: false, Quality: DigitalDecodeQuality.Decoded }
            && encryptedP25 is { ColorCodeOrNac: "29A", IsEncrypted: true }
            && noise is { ColorCodeOrNac: null } && noise.Quality != DigitalDecodeQuality.Decoded,
            "real P25 NAC/CC and ALG ID lines parse, 0x80 is clear, and unknown-protocol noise is not decoded");
        var multimon = SidecarDecoderClient.ParseMultimonNgOutput(
            "{\"demodulator\":\"POCSAG1200\",\"capcode\":12345,\"message\":\"test page\"}\n" +
            "FLEX: capcode=9876 alpha: dispatch");
        var multimonText = SidecarDecoderClient.ParseMultimonNgOutput("DTMF: 1234");
        string multimonArguments = SidecarDecoderClient.GetPresetArguments(SidecarProfile.MultimonNg);
        Check(multimon is { Protocol: DigitalProtocol.POCSAG, TalkgroupOrId: "12345" }
            && multimon.Summary.Contains("test page", StringComparison.Ordinal)
            && multimonText.Protocol == DigitalProtocol.DTMF
            && multimonArguments.Contains("-t raw", StringComparison.Ordinal)
            && multimonArguments.Contains("POCSAG512", StringComparison.Ordinal)
            && multimonArguments.Contains("FLEX", StringComparison.Ordinal)
            && multimonArguments.Contains("AFSK1200", StringComparison.Ordinal)
            && multimonArguments.Contains("DTMF", StringComparison.Ordinal)
            && multimonArguments.Contains("{clipPath}", StringComparison.Ordinal),
            "Multimon-NG preset and JSON/text parser identify data protocols and IDs");

        string executableForValidation = Environment.ProcessPath
            ?? throw new InvalidOperationException("Current process path is unavailable.");
        var routedConfig = new RobotConfig
        {
            DsdFmeExecutablePath = executableForValidation,
            MultimonNgExecutablePath = executableForValidation
        };
        var routedClient = new SidecarDecoderClient(() => routedConfig);
        Check(routedClient.IsEnabled && routedClient.CanDecode(SignalKind.DigitalVoice)
            && routedClient.CanDecode(SignalKind.DataBurst)
            && !routedClient.CanDecode(SignalKind.CarrierSpur)
            && SidecarDecoderClient.ResolveProfile(routedConfig, SignalKind.DigitalVoice) == SidecarProfile.DsdFme
            && SidecarDecoderClient.ResolveProfile(routedConfig, SignalKind.DataBurst) == SidecarProfile.MultimonNg,
            "configured sidecar routes DigitalVoice to DSD-FME and DataBurst to Multimon-NG");
        var fallbackConfig = new RobotConfig
        {
            DigitalDecoderExecutablePath = executableForValidation,
            SidecarProfile = SidecarProfile.MultimonNg,
            DigitalDecoderArguments = SidecarDecoderClient.GetPresetArguments(SidecarProfile.MultimonNg)
        };
        Check(SidecarDecoderClient.ResolveProfile(fallbackConfig, SignalKind.DataBurst) == SidecarProfile.MultimonNg
            && SidecarDecoderClient.ResolveProfile(fallbackConfig, SignalKind.DigitalVoice) == null,
            "selected profile acts as a type-matched fallback without routing digital voice to Multimon-NG");

        string stereoPath = Path.Combine(Path.GetTempPath(), "RandySDR-stereo-" + Guid.NewGuid() + ".wav");
        try
        {
            using (var writer = new WaveFileWriter(stereoPath, new WaveFormat(Sr, 16, 2)))
                writer.Write(new byte[4096], 0, 4096);
            DigitalDecodeFailure? multimonInputFailure = null;
            SidecarDiagnostic? stereoDiagnostic = null;
            try
            {
                new SidecarDecoderClient(() => routedConfig, diagnostic => stereoDiagnostic = diagnostic)
                    .DecodeAsync(stereoPath, SignalKind.DataBurst, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (DigitalDecoderException ex) { multimonInputFailure = ex.Failure; }
            Check(multimonInputFailure == DigitalDecodeFailure.UnsupportedInput
                && stereoDiagnostic is { Outcome: "UnsupportedInput", Route: "MultimonNg",
                    InputChannels: 2, InputSampleRate: Sr, ProcessStarted: false }
                && stereoDiagnostic.Reason?.Contains("mono", StringComparison.OrdinalIgnoreCase) == true,
                "Multimon-NG logs non-mono WAV preflight rejection before launching the sidecar");
        }
        finally { if (File.Exists(stereoPath)) File.Delete(stereoPath); }

        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-digital-decoder-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "digital.wav");
            using (var writer = new WavClipWriter(path, Sr)) writer.Write(Tone(1000, 3));
            var constructor = typeof(RobotController).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(RobotConfig), typeof(RobotStore), typeof(Func<double>),
                    typeof(Func<string, CancellationToken, Task<string>>), typeof(IDigitalDecoder) }, null)!;
            int transcriptionCalls = 0;
            Func<string, CancellationToken, Task<string>> fakeTranscribe = (_, _) =>
            {
                transcriptionCalls++;
                return Task.FromResult("must not reach Whisper");
            };

            var noDecoder = new FixedDigitalDecoder(false, null);
            var noDecoderStore = new RobotStore(Path.Combine(directory, "no-decoder.db"));
            using (var controller = (RobotController)constructor.Invoke(new object[]
            {
                new RobotConfig { ClipFolder = directory, Transcribe = true, MinFreeGb = 0 },
                noDecoderStore, (Func<double>)(() => 25_000), fakeTranscribe, noDecoder
            }))
            {
                var clip = new ClipResult(new ClipInfo(1, 150_000_000, "NFM", 10), path,
                    DateTime.UtcNow, 3, 3, "released", false, SignalKind.DigitalVoice);
                typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { clip });
                var row = noDecoderStore.RecentClips(1).Single();
                Check(row is { SignalKind: SignalKind.DigitalVoice, Transcript: "", Status: "decode-unavailable",
                        DecodeSummary: "Digital voice (WAV saved; no decoder configured)" }
                    && controller.AiBacklog == 0 && transcriptionCalls == 0 && noDecoder.Calls == 0
                    && controller.Logger.GetLastSidecarDiagnostic(row.Id) is
                        { Outcome: "NotConfigured", SignalKind: SignalKind.DigitalVoice },
                    "DigitalVoice is hard-blocked before Whisper and recorded as un-decoded when no decoder is configured");
            }

            var decoder = new FixedDigitalDecoder(true, new DigitalDecodeResult(
                DigitalProtocol.DMR, "12", 2, "1234", true, "Encrypted traffic"));
            var decoderStore = new RobotStore(Path.Combine(directory, "decoder.db"));
            using (var controller = (RobotController)constructor.Invoke(new object[]
            {
                new RobotConfig { ClipFolder = directory, Transcribe = true, MinFreeGb = 0 },
                decoderStore, (Func<double>)(() => 25_000), fakeTranscribe, decoder
            }))
            {
                var clip = new ClipResult(new ClipInfo(2, 150_000_000, "NFM", 10), path,
                    DateTime.UtcNow, 3, 3, "released", false, SignalKind.DataBurst);
                typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { clip });
                bool decoded = SpinWait.SpinUntil(() => decoderStore.RecentClips(1).SingleOrDefault()?.Status == "decoded-encrypted",
                    TimeSpan.FromSeconds(10));
                var row = decoderStore.RecentClips(1).Single();
                Check(decoded && row.SignalKind == SignalKind.DigitalVoice && row.Transcript.Length == 0
                    && row.Status == "decoded-encrypted"
                    && row.DecodeSummary == "DMR | Encrypted | Color Code 12 | Slot 2 | ID 1234 | Encrypted traffic"
                    && decoder.Calls == 1 && transcriptionCalls == 0,
                    "digital decode runs on the AI worker and persists protocol/encryption metadata without Whisper");
                controller.Reprocess(row.Id);
                bool rerunDecoded = SpinWait.SpinUntil(() => decoder.Calls == 2
                    && decoderStore.GetClip(row.Id)?.Status == "decoded-encrypted", TimeSpan.FromSeconds(10));
                Check(rerunDecoded && transcriptionCalls == 0,
                    "Re-run AI routes an already classified digital clip to the decoder and never Whisper");
            }

            var crcDecoder = new FixedDigitalDecoder(true, crcFailed);
            var crcStore = new RobotStore(Path.Combine(directory, "crc.db"));
            using (var controller = (RobotController)constructor.Invoke(new object[]
            {
                new RobotConfig { ClipFolder = directory, Transcribe = true, MinFreeGb = 0 },
                crcStore, (Func<double>)(() => 25_000), fakeTranscribe, crcDecoder
            }))
            {
                var clip = new ClipResult(new ClipInfo(22, 150_000_000, "NFM", 10), path,
                    DateTime.UtcNow, 3, 3, "released", false, SignalKind.DataBurst);
                typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { clip });
                bool done = SpinWait.SpinUntil(() => crcStore.RecentClips(1).Single().Status == "decode-partial-sync",
                    TimeSpan.FromSeconds(10));
                var row = crcStore.RecentClips(1).Single();
                Check(done && row.SignalKind == SignalKind.DataBurst && row.Transcript == ""
                    && row.DecodeSummary?.Contains("CRC", StringComparison.OrdinalIgnoreCase) == true
                    && !row.DecodeSummary.Contains("Clear", StringComparison.OrdinalIgnoreCase)
                    && !row.DecodeSummary.Contains("Color Code", StringComparison.OrdinalIgnoreCase)
                    && transcriptionCalls == 0,
                    "CRC-failed partial sync persists as unverified, without a clean decode or Whisper");
            }

            // A DMR control channel: many error-free color-code lines, one CRC error, no voice.
            var controlChannel = SidecarDecoderClient.ParseDsdFmeOutput("Sync: +DMR | Color Code=02 | CSBK\n" + string.Concat(Enumerable.Repeat(
                "21:00:00 Sync: +DMR  [slot1]  slot2  | Color Code=03 | CSBK\n", 3)) + "SLCO CRC ERR\n");
            Check(controlChannel is { Quality: DigitalDecodeQuality.Decoded, Protocol: DigitalProtocol.DMR, ColorCodeOrNac: "03" }
                && controlChannel.Summary!.Contains("no voice", StringComparison.Ordinal),
                "repeated clean DMR frames are a decode despite an occasional CRC error");

            foreach (var (heard, recovered) in new[] { ("This is K4TLH, standing by", true), ("*BOOM*", false) })
            {
                var store = new RobotStore(Path.Combine(directory, $"recover-{recovered}.db"));
                using var controller = (RobotController)constructor.Invoke(new object[]
                {
                    new RobotConfig { ClipFolder = directory, Transcribe = true, Classify = false, MinFreeGb = 0 },
                    store, (Func<double>)(() => 25_000),
                    (Func<string, CancellationToken, Task<string>>)((_, _) => Task.FromResult(heard)),
                    new FixedDigitalDecoder(true, crcFailed)
                });
                var clip = new ClipResult(new ClipInfo(23, 150_000_000, "NFM", 10), path,
                    DateTime.UtcNow, 3, 3, "released", false, SignalKind.DigitalVoice);
                typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { clip });
                SpinWait.SpinUntil(() => store.RecentClips(1).Single().Status
                    is "transcribed" or "decode-partial-sync", TimeSpan.FromSeconds(10));
                var row = store.RecentClips(1).Single();
                Check(recovered
                        ? row is { SignalKind: SignalKind.AnalogVoice, Status: "transcribed" } && row.Transcript == heard
                        : row is { SignalKind: SignalKind.DigitalVoice, Status: "decode-partial-sync", Transcript: "" },
                    $"DigitalVoice with no verified decode keeps only real speech ({heard}: {row.Status})");
            }

            var probeStore = new RobotStore(Path.Combine(directory, "probe.db"));
            using (var controller = (RobotController)constructor.Invoke(new object[]
            {
                new RobotConfig { ClipFolder = directory, Transcribe = true, Classify = false, MinFreeGb = 0 },
                probeStore, (Func<double>)(() => 25_000),
                (Func<string, CancellationToken, Task<string>>)((_, _) => Task.FromResult("must not reach Whisper")),
                new FixedDigitalDecoder(true, controlChannel)
            }))
            {
                var clip = new ClipResult(new ClipInfo(26, 463_212_500, "NFM", 10), path,
                    DateTime.UtcNow, 3, 3, "released", false, SignalKind.Unknown);
                typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { clip });
                bool done = SpinWait.SpinUntil(() => probeStore.RecentClips(1).Single().Status == "decoded",
                    TimeSpan.FromSeconds(10));
                Check(done && probeStore.RecentClips(1).Single() is { SignalKind: SignalKind.DigitalVoice, Transcript: "" },
                    "an unrecognised clip that the decoder verifies is stored as decoded digital");
            }

            string weakPath = Path.Combine(directory, "weak-digital.wav");
            var weakSignal = Noise(3, 0.03, 2);
            for (int i = 0; i < weakSignal.Length; i++)
            {
                double t = (double)i / Sr;
                weakSignal[i] += (float)((0.5 + 0.45 * Math.Sin(t * 2.48))
                    * 0.12 * Math.Sin(2 * Math.PI * 1000 * t));
            }
            using (var writer = new WavClipWriter(weakPath, Sr)) writer.Write(weakSignal);
            var weakDecoder = new FixedDigitalDecoder(true, null);
            var weakStore = new RobotStore(Path.Combine(directory, "weak.db"));
            var weakConfig = new RobotConfig { ClipFolder = directory, Transcribe = true, MinFreeGb = 0,
                DigitalDecoderMinConfidence = 0.99 };
            using (var controller = (RobotController)constructor.Invoke(new object?[]
            {
                weakConfig, weakStore, (Func<double>)(() => 25_000), null, weakDecoder
            }))
            {
                var clip = new ClipResult(new ClipInfo(23, 150_000_000, "NFM", 10), weakPath,
                    DateTime.UtcNow, 3, 3, "released", false);
                typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(controller, new object[] { clip });
                var row = weakStore.RecentClips(1).Single();
                Check(row is { SignalKind: SignalKind.DataBurst, SignalClassifierConfidence: < 0.99,
                        Status: "decode-low-confidence" }
                    && weakDecoder.Calls == 0 && weakStore.PendingAiCount() == 0 && File.Exists(weakPath),
                    $"new low-confidence digital recording is not queued and retains its WAV ({row.SignalKind}, {row.SignalClassifierConfidence}, {row.Status})");
                var below = typeof(RobotController).GetMethod("IsBelowDecoderConfidence",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                bool Gate(double? confidence) => (bool)below.Invoke(controller, new object?[] { confidence })!;
                weakConfig.DigitalDecoderMinConfidence = new RobotConfig().DigitalDecoderMinConfidence;
                Check(!Gate(SignalClassifier.DigitalVoiceConfidence) && Gate(0.54) && !Gate(null),
                    "default threshold lets heuristic digital voice reach the decoder; unknown confidence remains eligible");
                weakConfig.DigitalDecoderMinConfidence = 0.67;
                Check(Gate(0.55) && !Gate(0.67), "confidence threshold is configurable and inclusive");
            }

            string contextDb = Path.Combine(directory, "context.db");
            long contextId;
            using (var seedStore = new RobotStore(contextDb))
            {
                var classifiedClip = new ClipResult(new ClipInfo(3, 150_000_000, "NFM", 10), path,
                    DateTime.UtcNow, 120, 120, "released", false);
                var classification = new SignalClassificationResult(SignalKind.DigitalVoice, 0.55, false, 0, 0, 0);
                contextId = seedStore.InsertClip(classifiedClip, null, 1, true, classification);
            }
            var contextDecoder = new FixedDigitalDecoder(true,
                new DigitalDecodeResult(DigitalProtocol.Unknown, null, null, null, false, "No sync"));
            var contextStore = new RobotStore(contextDb);
            using (var controller = (RobotController)constructor.Invoke(new object[]
            {
                new RobotConfig { ClipFolder = directory, Transcribe = true, MinFreeGb = 0,
                    DigitalDecoderMinConfidence = 0.67 },
                contextStore, (Func<double>)(() => 25_000),
                (Func<string, CancellationToken, Task<string>>)((_, _) => Task.FromResult("*static*")), contextDecoder
            }))
            {
                bool skipped = SpinWait.SpinUntil(() => contextStore.GetClip(contextId)?.Status == "decode-low-confidence"
                    && controller.Logger.GetLastSidecarDiagnostic(contextId) is { Outcome: "LowConfidence" },
                    TimeSpan.FromSeconds(10));
                Check(skipped && contextDecoder.Calls == 0
                    && contextStore.GetClip(contextId) is
                        { ClassifierSignalKind: SignalKind.DigitalVoice, SignalClassifierConfidence: 0.55, DurationSec: 120 }
                    && contextStore.GetClip(contextId)?.DecodeSummary?.Contains("Re-run AI", StringComparison.Ordinal) == true
                    && controller.Logger.GetLastSidecarDiagnostic(contextId) is { Outcome: "LowConfidence" }
                    && transcriptionCalls == 0,
                    "queued low-confidence digital clip skips decoder and Whisper while retaining the WAV");
                controller.Reprocess(contextId);
                bool done = SpinWait.SpinUntil(() => contextStore.GetClip(contextId)?.Status == "decode-no-result",
                    TimeSpan.FromSeconds(10));
                Check(done && contextStore.GetClip(contextId) is
                        { ClassifierSignalKind: SignalKind.DigitalVoice, SignalClassifierConfidence: 0.55, DurationSec: 120 }
                    && contextDecoder.Context is
                        { ClipId: var id, ClassifierSignalKind: SignalKind.DigitalVoice,
                            SignalClassifierConfidence: 0.55, ClipDurationSeconds: 120 } && id == contextId
                    && transcriptionCalls == 0,
                    "queued clip preserves heuristic confidence and duration across restart into decoder context");
                controller.Config.DigitalDecoderExecutablePath = "default-decoder.exe";
                controller.Config.DigitalDecoderArguments = "--default \"{clipPath}\"";
                controller.Config.DsdFmeExecutablePath = "dedicated-dsd.exe";
                controller.Config.MultimonNgExecutablePath = "dedicated-multimon.exe";
                using var settings = new RobotSettingsForm(controller);
                var confidenceControl = (NumericUpDown)typeof(RobotSettingsForm)
                    .GetField("_decoderMinConfidence", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(settings)!;
                Check(confidenceControl.Value == 0.67m,
                    "decoder settings load the configured confidence threshold");
                var preview = (TextBox)settings.Controls.Find("decoderRoutePreview", true).Single();
                Check(preview.Text.Contains("dedicated-dsd.exe", StringComparison.Ordinal)
                    && preview.Text.Contains("dedicated-multimon.exe", StringComparison.Ordinal)
                    && preview.Text.Contains("\"-s\",\"{sampleRate}\"", StringComparison.Ordinal)
                    && !preview.Text.Contains("--default", StringComparison.Ordinal),
                    "settings show separate dedicated route executables and exact preset argument tokens");
                var dsdPathBox = (TextBox)typeof(RobotSettingsForm)
                    .GetField("_dsdFmeExecutable", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(settings)!;
                dsdPathBox.Text = "";
                Check(preview.Text.Contains("default-decoder.exe", StringComparison.Ordinal)
                    && preview.Text.Contains("--default", StringComparison.Ordinal),
                    "settings route preview updates to the default executable and arguments");
            }

            string manualDb = Path.Combine(directory, "manual.db");
            long manualId;
            using (var seedStore = new RobotStore(manualDb))
            {
                var clip = new ClipResult(new ClipInfo(24, 150_000_000, "NFM", 10), path,
                    DateTime.UtcNow, 3, 3, "released", false, SignalKind.DigitalVoice);
                var classification = new SignalClassificationResult(SignalKind.DigitalVoice, 0.55, false, 0, 0, 0);
                manualId = seedStore.InsertClip(clip, null, 1, false, classification);
                seedStore.QueueAi(manualId);
                seedStore.ScheduleAiRetry(manualId, 0, "ai-failed", DateTime.UtcNow.AddMinutes(-5));
            }
            var manualStore = new RobotStore(manualDb);
            Check(manualStore.NextAiClip(DateTime.UtcNow) is { ManualOverride: true, Attempts: 1 },
                "manual override survives retry scheduling and database reopen");
            var manualDecoder = new FixedDigitalDecoder(true, null);
            using (var controller = (RobotController)constructor.Invoke(new object[]
            {
                new RobotConfig { ClipFolder = directory, Transcribe = true, MinFreeGb = 0 },
                manualStore, (Func<double>)(() => 25_000), fakeTranscribe, manualDecoder
            }))
            {
                bool done = SpinWait.SpinUntil(() => manualStore.GetClip(manualId)?.Status == "decode-no-result",
                    TimeSpan.FromSeconds(10));
                Check(done && manualDecoder.Calls == 1 && transcriptionCalls == 0,
                    "persisted manual override bypasses confidence gate but not Whisper gate");
            }

            using var transcriber = new WhisperTranscriber(() => new RobotConfig());
            string blocked = transcriber.TranscribeAsync(Path.Combine(directory, "missing.wav"),
                SignalKind.DigitalVoice, CancellationToken.None).GetAwaiter().GetResult();
            Check(blocked.Length == 0 && transcriber.Status == "Whisper idle",
                "Whisper's signal-kind overload returns before loading or invoking the model for digital audio");

            string spacedClipPath = Path.Combine(directory, "clip path.wav");
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Current process path is unavailable.");
            string prefix = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? $"exec \"{Assembly.GetExecutingAssembly().Location}\" " : "";

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var cp437 = System.Text.Encoding.GetEncoding(437);
            var decodeOutput = typeof(SidecarDecoderClient).GetMethod("DecodeProcessOutput",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            string banner = "\u250c\u2500\u2510\n\u2502 Build info \u2502\n\u2514\u2500\u2518\n";
            string decodedCp437 = (string)decodeOutput.Invoke(null, new object[] { cp437.GetBytes(banner), cp437 })!;
            string decodedUtf8 = (string)decodeOutput.Invoke(null,
                new object[] { System.Text.Encoding.UTF8.GetBytes(banner), cp437 })!;
            var sanitizeOutput = typeof(SidecarDecoderClient).GetMethod("SanitizeTail",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            string cleanCp437 = (string)sanitizeOutput.Invoke(null, new object[] { decodedCp437, true })!;
            Check(decodedCp437 == banner && decodedUtf8 == banner
                && cleanCp437.Contains("Build info", StringComparison.Ordinal)
                && !cleanCp437.Contains('\u2502') && !cleanCp437.Contains('\u2500'),
                "sidecar output uses valid UTF-8 before OEM fallback and correctly decodes CP437 box characters");

            using (var diagnosticLogger = new RobotLogger(directory, "sidecar-check.txt"))
            {
                var dsdConfig = new RobotConfig
                {
                    DigitalDecoderExecutablePath = executable,
                    SidecarProfile = SidecarProfile.DsdFme,
                    DigitalDecoderArguments = prefix + "--robot-checks-decoder-dsd \"{clipPath}\" -o null -s {sampleRate}"
                };
                var dsdClient = new SidecarDecoderClient(() => dsdConfig, diagnosticLogger.LogSidecarDiagnostic);
                var context = new DigitalDecodeContext(100, SignalKind.DigitalVoice, 0.55, 120);
                dsdClient.DecodeAsync(path, SignalKind.DigitalVoice, context, CancellationToken.None).GetAwaiter().GetResult();
                var dsdDiagnostic = diagnosticLogger.GetLastSidecarDiagnostic(100);
                Check(dsdDiagnostic is { ClassifierSignalKind: SignalKind.DigitalVoice,
                        SignalClassifierConfidence: 0.55, ClipDurationSeconds: 120, Outcome: "Decoded" }
                    && dsdDiagnostic.Arguments.TakeLast(4).SequenceEqual(new[] { "-o", "null", "-s", "48000" })
                    && dsdDiagnostic.StderrTail.Contains("Build info: DSD-FME", StringComparison.Ordinal)
                    && dsdDiagnostic.StderrTail.Contains("Sync: +DMR", StringComparison.Ordinal)
                    && dsdDiagnostic.StderrTail.Contains("Audio header error", StringComparison.Ordinal)
                    && !dsdDiagnostic.StderrTail.Contains('\u2502')
                    && !dsdDiagnostic.StderrTail.Contains('\u2003')
                    && !dsdDiagnostic.StderrTail.Contains("+---+", StringComparison.Ordinal)
                    && !dsdDiagnostic.StderrTail.Contains("\u00e2\u20ac", StringComparison.Ordinal),
                    "DSD-FME diagnostics retain meaningful UTF-8 stderr, strip banner art and include clip context");
                string path96 = Path.Combine(directory, "audio96.wav");
                using (var writer = new WavClipWriter(path96, 96_000)) writer.Write(Tone(1000, 0.1));
                dsdClient.DecodeAsync(path96, SignalKind.DigitalVoice, 107, CancellationToken.None).GetAwaiter().GetResult();
                Check(diagnosticLogger.GetLastSidecarDiagnostic(107)?.Arguments.TakeLast(2)
                    .SequenceEqual(new[] { "-s", "96000" }) == true,
                    "DSD-FME WAV sample-rate argument resolves to 96000 for 96 kHz input");
                string tokenPath = Path.Combine(directory, "clip-{sampleRate}.wav");
                using (var writer = new WavClipWriter(tokenPath, Sr)) writer.Write(Tone(1000, 0.1));
                dsdClient.DecodeAsync(tokenPath, SignalKind.DigitalVoice, 108, CancellationToken.None).GetAwaiter().GetResult();
                Check(diagnosticLogger.GetLastSidecarDiagnostic(108)?.Arguments.Contains(tokenPath) == true,
                    "sample-rate substitution never rewrites the input WAV path");

                dsdConfig.DigitalDecoderArguments = prefix + "--robot-checks-decoder-crc \"{clipPath}\"";
                DigitalDecodeResult? crcResult = dsdClient.DecodeAsync(path, SignalKind.DigitalVoice, 109, CancellationToken.None).GetAwaiter().GetResult();
                Check(crcResult is { Quality: DigitalDecodeQuality.PartialSync }
                    && crcResult.Summary.Contains("CRC", StringComparison.Ordinal)
                    && diagnosticLogger.GetLastSidecarDiagnostic(109) is
                        { Outcome: "PartialSync", IsEncrypted: null },
                    "CRC-failed DSD-FME invocation records partial sync, not decoded or clear");

                dsdConfig.DigitalDecoderArguments = prefix
                    + "--robot-checks-decoder-voice \"{clipPath}\" -o - -s {sampleRate} -w \"{voicePath}\"";
                var voiceResult = dsdClient.DecodeAsync(path, SignalKind.DigitalVoice, 110, CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check(voiceResult is { Protocol: DigitalProtocol.P25, IsEncrypted: false, VoiceWavPath: not null }
                    && File.Exists(voiceResult.VoiceWavPath),
                    "clear decoded voice is returned as a WAV and binary stdout audio is not parsed as log text");
                File.Delete(voiceResult!.VoiceWavPath!);
                string secretPath = Path.Combine(directory, "secret.wav");
                File.Copy(path, secretPath);
                var secretResult = dsdClient.DecodeAsync(secretPath, SignalKind.DigitalVoice, 111, CancellationToken.None)
                    .GetAwaiter().GetResult();
                string secretVoice = diagnosticLogger.GetLastSidecarDiagnostic(111)!.Arguments[^1];
                Check(secretResult is { IsEncrypted: true, VoiceWavPath: null } && !File.Exists(secretVoice),
                    "encrypted traffic keeps no decoded-voice file");

                string decodedVoicePath = Path.Combine(directory, "decoded-voice.wav");
                File.Copy(path, decodedVoicePath);
                string? transcribedPath = null;
                var voiceStore = new RobotStore(Path.Combine(directory, "voice.db"));
                using (var controller = (RobotController)constructor.Invoke(new object[]
                {
                    new RobotConfig { ClipFolder = directory, Transcribe = true, Classify = false, MinFreeGb = 0 },
                    voiceStore, (Func<double>)(() => 25_000),
                    (Func<string, CancellationToken, Task<string>>)((audio, _) =>
                    {
                        transcribedPath = audio;
                        return Task.FromResult("Unit twelve is clear of the scene");
                    }),
                    new FixedDigitalDecoder(true, voiceResult with { VoiceWavPath = decodedVoicePath })
                }))
                {
                    var clip = new ClipResult(new ClipInfo(25, 150_000_000, "NFM", 10), path,
                        DateTime.UtcNow, 3, 3, "released", false, SignalKind.DigitalVoice);
                    typeof(RobotController).GetMethod("ProcessClip", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(controller, new object[] { clip });
                    bool done = SpinWait.SpinUntil(() => voiceStore.RecentClips(1).Single().Status == "transcribed"
                        && !File.Exists(decodedVoicePath), TimeSpan.FromSeconds(10));
                    var row = voiceStore.RecentClips(1).Single();
                    Check(done && transcribedPath == decodedVoicePath && File.Exists(path)
                        && row is { SignalKind: SignalKind.DigitalVoice, Transcript: "Unit twelve is clear of the scene" }
                        && row.DecodeSummary?.StartsWith("P25 | Clear", StringComparison.Ordinal) == true,
                        "clear decoded digital voice is transcribed from the decoder output, which is then deleted");
                }

                var failureConfig = new RobotConfig
                {
                    DigitalDecoderExecutablePath = executable,
                    DigitalDecoderArguments = prefix + "--robot-checks-decoder-fail \"{clipPath}\" --token argument-secret",
                    DigitalDecoderTimeoutSeconds = 5
                };
                var diagnosticClient = new SidecarDecoderClient(() => failureConfig, diagnosticLogger.LogSidecarDiagnostic);
                try { diagnosticClient.DecodeAsync(path, SignalKind.DataBurst, 101, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (InvalidOperationException) { }
                var failure = diagnosticLogger.GetLastSidecarDiagnostic(101);
                string persistedDiagnostic;
                using (var stream = new FileStream(diagnosticLogger.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                    persistedDiagnostic = reader.ReadToEnd();
                Check(failure is { SignalKind: SignalKind.DataBurst, Route: "Fallback", Profile: SidecarProfile.Custom,
                        ProcessStarted: true, ExitCode: 7, Outcome: "NonZeroExit", StdoutEmpty: false }
                    && failure.ExecutablePath == Path.GetFullPath(executable)
                    && failure.Arguments.Contains(path) && failure.Arguments.Contains("[REDACTED]")
                    && !string.Join(" ", failure.Arguments).Contains("argument-secret", StringComparison.Ordinal)
                    && !failure.StdoutTail.Contains("diagnostic-line-0", StringComparison.Ordinal)
                    && failure.StdoutTail.Contains("diagnostic-line-29", StringComparison.Ordinal)
                    && !failure.StdoutTail.Contains("output-secret", StringComparison.Ordinal)
                    && !failure.StderrTail.Contains("stderr-secret", StringComparison.Ordinal)
                    && !failure.StdoutTail.Contains("bearer-secret", StringComparison.Ordinal)
                    && failure.StdoutTail.Length <= 2048 && failure.StderrTail.Length <= 2048
                    && System.Text.Encoding.UTF8.GetByteCount(failure.StderrTail) <= 2048
                    && persistedDiagnostic.Contains("\"ClipId\":101", StringComparison.Ordinal),
                    "sidecar failure logs a correlated route, exit code, bounded sanitized tails and redacted arguments");

                failureConfig.DigitalDecoderArguments = prefix + "--robot-checks-decoder-empty \"{clipPath}\"";
                try { diagnosticClient.DecodeAsync(path, SignalKind.DataBurst, 102, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (InvalidOperationException) { }
                Check(diagnosticLogger.GetLastSidecarDiagnostic(102) is { Outcome: "EmptyStdout", ExitCode: 0, StdoutEmpty: true },
                    "empty custom decoder stdout is recorded distinctly");

                failureConfig.DigitalDecoderArguments = prefix + "--robot-checks-decoder-encrypted \"{clipPath}\"";
                diagnosticClient.DecodeAsync(path, SignalKind.DigitalVoice, 105, CancellationToken.None).GetAwaiter().GetResult();
                Check(diagnosticLogger.GetLastSidecarDiagnostic(105) is
                    { Outcome: "Encrypted", Protocol: DigitalProtocol.DMR, IsEncrypted: true, ExitCode: 0 },
                    "encrypted decoder output is distinguished from execution failure in diagnostics");

                var rawConfig = new RobotConfig
                {
                    DigitalDecoderExecutablePath = executable,
                    SidecarProfile = SidecarProfile.MultimonNg,
                    DigitalDecoderArguments = prefix + "--robot-checks-decoder-raw -t wav \"{clipPath}\"",
                    DigitalDecoderTimeoutSeconds = 5
                };
                var rawClient = new SidecarDecoderClient(() => rawConfig, diagnosticLogger.LogSidecarDiagnostic);
                var rawResult = rawClient.DecodeAsync(path, SignalKind.DataBurst, 103, CancellationToken.None).GetAwaiter().GetResult();
                var raw = diagnosticLogger.GetLastSidecarDiagnostic(103);
                Check(rawResult is { Protocol: DigitalProtocol.DTMF }
                    && rawResult.Summary.Contains("DTMF: 1", StringComparison.Ordinal)
                    && raw is { Profile: SidecarProfile.MultimonNg,
                        InputSampleRate: Sr, InputChannels: 1, TemporaryWavCreated: true,
                        TemporarySampleRate: 22_050, TemporaryChannels: 1, ExitCode: 0 }
                    && Math.Abs(raw.TemporaryDurationSeconds!.Value - raw.InputDurationSeconds!.Value) < 0.05,
                    "Multimon-NG receives headerless 22.05 kHz PCM, even from a saved \"-t wav\" template");

                try { rawClient.DecodeAsync(Path.Combine(directory, "missing.wav"), SignalKind.DataBurst, 104, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (DigitalDecoderException) { }
                Check(diagnosticLogger.GetLastSidecarDiagnostic(104) is
                    { Outcome: "UnsupportedInput", ProcessStarted: false, TemporaryWavCreated: false,
                        Reason: "The WAV clip is unavailable." },
                    "missing WAV preflight rejection is logged without starting the decoder");

                failureConfig.DigitalDecoderExecutablePath = Path.Combine(directory, "missing-decoder.exe");
                try { diagnosticClient.DecodeAsync(path, SignalKind.DataBurst, 106, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (InvalidOperationException) { }
                Check(diagnosticLogger.GetLastSidecarDiagnostic(106) is
                    { Outcome: "PreflightRejected", Route: "Fallback", Profile: SidecarProfile.Custom, ProcessStarted: false }
                    && diagnosticLogger.GetLastSidecarDiagnostic(106)?.Reason?.Contains("executable", StringComparison.OrdinalIgnoreCase) == true,
                    "missing decoder executable is recorded as a route preflight rejection");
            }
            string arguments = "--robot-checks-decoder-sleep \"{clipPath}\"";
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                arguments = $"exec \"{Assembly.GetExecutingAssembly().Location}\" {arguments}";
            var timeoutConfig = new RobotConfig
            {
                DigitalDecoderExecutablePath = executable,
                SidecarProfile = SidecarProfile.Custom,
                DigitalDecoderArguments = arguments,
                DigitalDecoderTimeoutSeconds = 1
            };
            {
                SidecarDiagnostic? timeoutDiagnostic = null;
                var sidecar = new SidecarDecoderClient(() => timeoutConfig, diagnostic => timeoutDiagnostic = diagnostic);
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                DigitalDecodeFailure? failure = null;
                try { sidecar.DecodeAsync(spacedClipPath, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (DigitalDecoderException ex) { failure = ex.Failure; }
                string startedPath = spacedClipPath + ".started";
                bool started = SpinWait.SpinUntil(() => File.Exists(startedPath), TimeSpan.FromSeconds(2));
                int childPid = started ? int.Parse(File.ReadAllText(startedPath)) : 0;
                bool exited = childPid > 0 && SpinWait.SpinUntil(() =>
                {
                    try
                    {
                        using var child = System.Diagnostics.Process.GetProcessById(childPid);
                        return child.HasExited;
                    }
                    catch (ArgumentException) { return true; }
                }, TimeSpan.FromSeconds(3));
                Check(failure == DigitalDecodeFailure.TimedOut && started && exited
                    && !File.Exists(spacedClipPath + ".completed") && elapsed.Elapsed < TimeSpan.FromSeconds(5)
                    && timeoutDiagnostic is { Outcome: "TimedOut", TimedOut: true, KillAttempted: true, KillSucceeded: true },
                    "sidecar timeout kills the child process and preserves a distinct TimedOut result");
            }

            string unsupportedPath = Path.Combine(directory, "unsupported-44100.wav");
            using (var writer = new WavClipWriter(unsupportedPath, 44_100)) writer.Write(Tone(1000, 0.1));
            var unsupportedConfig = new RobotConfig
            {
                DigitalDecoderExecutablePath = executable,
                SidecarProfile = SidecarProfile.DsdFme,
                DigitalDecoderArguments = SidecarDecoderClient.GetPresetArguments(SidecarProfile.DsdFme),
                DigitalDecoderTimeoutSeconds = 5
            };
            DigitalDecodeFailure? unsupportedFailure = null;
            SidecarDiagnostic? unsupportedDiagnostic = null;
            try { new SidecarDecoderClient(() => unsupportedConfig, diagnostic => unsupportedDiagnostic = diagnostic)
                    .DecodeAsync(unsupportedPath, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (DigitalDecoderException ex) { unsupportedFailure = ex.Failure; }
            Check(unsupportedFailure == DigitalDecodeFailure.UnsupportedInput
                && unsupportedDiagnostic is { Outcome: "UnsupportedInput", InputSampleRate: 44_100, InputChannels: 1, ProcessStarted: false },
                "DSD-FME logs unsupported WAV rates before starting the process");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private static void PolicyChecks()
    {
        var now = DateTime.UtcNow;
        ClipHistoryEntry E(double hoursAgo, ClipClass c, double dur = 10) => new(now.AddHours(-hoursAgo), c, dur);
        Check(LockoutPolicy.ShouldPropose(new[] { E(1, ClipClass.Carrier), E(2, ClipClass.Noise), E(3, ClipClass.Tone) }, false, now, out _), "3 junk -> propose");
        Check(!LockoutPolicy.ShouldPropose(new[] { E(1, ClipClass.Carrier), E(2, ClipClass.Noise) }, false, now, out _), "2 junk -> no");
        Check(!LockoutPolicy.ShouldPropose(new[] { E(1, ClipClass.Carrier), E(2, ClipClass.Voice), E(3, ClipClass.Tone), E(4, ClipClass.Noise) }, false, now, out _), "voice in window -> no");
        Check(!LockoutPolicy.ShouldPropose(new[] { E(1, ClipClass.Carrier), E(2, ClipClass.Noise), E(3, ClipClass.Tone) }, true, now, out _), "voice in 30 days -> no");
        Check(!LockoutPolicy.ShouldPropose(new[] { E(1, ClipClass.Carrier), E(2, ClipClass.Uncertain), E(3, ClipClass.Noise) }, false, now, out _), "uncertain -> no");
        Check(LockoutPolicy.ShouldPropose(new[] { E(1, ClipClass.Carrier, 400) }, false, now, out _), "300s junk -> propose");
        var sameLock = new[] { new ClipHistoryEntry(now, ClipClass.Tone, 10, 7), new ClipHistoryEntry(now.AddSeconds(-1), ClipClass.Tone, 10, 7), new ClipHistoryEntry(now.AddSeconds(-2), ClipClass.Tone, 10, 7) };
        Check(!LockoutPolicy.ShouldPropose(sameLock, false, now, out _), "split clips from one lock do not count as three locks");
        Check(!LockoutPolicy.ShouldPropose(new[] { E(30, ClipClass.Carrier), E(31, ClipClass.Carrier), E(32, ClipClass.Carrier) }, false, now, out _), "old history ignored");
        Check(LockoutPolicy.ChannelKey(146_520_100, 25_000) == LockoutPolicy.ChannelKey(146_525_000, 25_000), "key rounds to step");
    }

    private static void BandChannelChecks()
    {
        Check(BandChannelLookup.Format(27_185_000) == "CB 19 • Truckers"
            && BandChannelLookup.Format(27_065_000) == "CB 9 • Emergency"
            && BandChannelLookup.Format(27_385_000) == "CB 38 • LSB calling"
            && BandChannelLookup.Format(27_365_000) == "CB 36 • LSB",
            "CB calling and emergency channels use the correct labels");
        foreach (var channel in CbChannels.Channels.Where(c =>
            int.TryParse(c.Label, out int number) && number is >= 1 and <= 40
            && c.FrequencyHz is >= 26_965_000 and <= 27_405_000))
            Check(BandChannelLookup.Format(channel.FrequencyHz).StartsWith($"CB {channel.Label} • ", StringComparison.Ordinal),
                $"CB channel {channel.Label} matches its plan frequency");
        Check(BandChannelLookup.Format(27_187_500) == "~CB 19 • Truckers"
            && BandChannelLookup.Format(27_187_501) == "~CB • 11m",
            "channel tolerance is inclusive and outside it falls back to band");
        Check(BandChannelLookup.Format(27_555_000) == "CB 12H • USB calling"
            && BandChannelLookup.Format(27_575_000).Contains("USB", StringComparison.Ordinal)
            && BandChannelLookup.Format(26_995_000) == "CB 3A • Alpha / AM"
            && BandChannelLookup.Format(28_100_000) == "~10m • CW / data",
            "export calling and sideband hints do not override the 10m amateur band");
        Check(BandChannelLookup.Format(162_400_000) == "NOAA WX • 162.400 MHz"
            && BandChannelLookup.Format(462_550_000) == "FRS/GMRS 15 • Simplex / repeater out"
            && BandChannelLookup.Format(467_550_000) == "GMRS 15 • Repeater input"
            && BandChannelLookup.Format(151_820_000) == "MURS 1 • Simplex"
            && BandChannelLookup.Format(156_800_000) == "Marine 16 • Distress / calling"
            && BandChannelLookup.Format(156_750_000) == "Marine 15 • Environmental",
            "weather, FRS, GMRS, MURS and marine channel hints");
        Check(BandChannelLookup.Format(146_521_000) == "~2m • Simplex call"
            && BandChannelLookup.Format(146_700_000) == "~2m • FM / amateur"
            && BandChannelLookup.Format(125_000_000) == "~Airband • Civil"
            && BandChannelLookup.Format(14_200_000) == "~20m • Phone / amateur"
            && BandChannelLookup.Format(14_074_000) == "20m • FT8"
            && BandChannelLookup.Format(5_357_000) == "60m • USB dial"
            && BandChannelLookup.Format(5_360_000) == "—"
            && BandChannelLookup.Format(432_150_000) == "~70cm • Weak signal"
            && BandChannelLookup.Format(300_000_000) == "~Airband • Military",
            "approximate channel and amateur, HF and airband fallbacks");
        Check(BandChannelLookup.Format(100_000_000) == "—"
            && BandChannelLookup.Format(double.NaN) == "—"
            && BandChannelLookup.Format(double.PositiveInfinity) == "—",
            "unknown and invalid frequencies have no allocation hint");
    }

    private static void StoreChecks()
    {
        using var s = new RobotStore(":memory:");
        Check(s.GetAverageDuration(DateTime.UtcNow) == null, "empty average is unknown");
        Check(s.GetUrgencySummary(DateTime.UtcNow) == new UrgencySummary(0, 0, 0, 0), "empty urgency summary is zero");
        var info = new ClipInfo(1, 146_520_000, "NFM", 12);
        var now = DateTime.UtcNow;
        var res = new ClipResult(info, "x.wav", now, 5, 4, "released", false);
        long key = LockoutPolicy.ChannelKey(146_520_000, 25_000);
        long id = s.InsertClip(res, ClipAnalyzer.Analyze(Tone(1000, 2), Sr), key);
        Check(s.GetClip(id) is { SignalKind: null, DecodeSummary: null }, "unavailable decode metadata remains null");
        s.SetDecodeMetadata(id, SignalKind.DataBurst, "packet metadata");
        Check(s.GetClip(id) is { SignalKind: SignalKind.DataBurst, DecodeSummary: "packet metadata" },
            "decode metadata can be populated after recording");
        using (var metadataStore = new RobotStore(":memory:"))
        {
            const string digitalSummary = "DMR | ENCRYPTED | CC/NAC 12 | Slot 2 | ID 1234";
            long digitalId = metadataStore.InsertClip(res with { SignalKind = SignalKind.DigitalVoice, DecodeSummary = digitalSummary,
                SquelchTailStartSec = 3.5 }, null, key);
            metadataStore.SetDecodeMetadata(digitalId, SignalKind.DigitalVoice, digitalSummary, "decoded");
            Check(metadataStore.GetClip(digitalId) is { SignalKind: SignalKind.DigitalVoice, DecodeSummary: digitalSummary,
                SquelchTailStartSec: 3.5, Status: "decoded" },
                "recorded decode metadata and squelch tail are persisted");
        }
        Check(id > 0 && s.GetClip(id) is { Class: "TONE", Status: "non-voice" }, "non-voice clip has final triage status");
        Check(s.GetClip(id)?.BandContext == "2m • Simplex call"
            && s.RecentClips(10).Single(c => c.Id == id).BandContext == "2m • Simplex call",
            "new clip stores band context for all clip reads");
        long voiceId = s.InsertClip(res, ClipAnalyzer.Analyze(SpeechLike(4), Sr), key);
        Check(s.GetClip(voiceId)?.Status == "analyzed", "voice is not marked non-voice");
        long uncertainId = s.InsertClip(res, ClipAnalyzer.Analyze(SpeechLike(4), Sr, new ClipAnalyzerOptions(10, 0.20, 0.05)), key);
        Check(s.GetClip(uncertainId)?.Status == "inconclusive", "uncertain clip has an inconclusive status");
        Check(s.History(key, now.AddHours(-1)).Count == 3, "history");
        s.SetClass(voiceId, "UNCERTAIN");
        Check(!s.HasVoice(key, now.AddDays(-1)), "no voice yet");
        s.SetStar(id, true);
        Check(s.HasVoice(key, now.AddDays(-1)), "starred counts as voice");
        s.SetTranscript(id, "hello");
        Check(s.GetClip(id)?.Transcript == "hello", "transcript saved");
        Check(s.GetClip(id)?.RmsDb is not null && s.RecentClips(10).Single(c => c.Id == id).ToneRatio is not null,
            "audio metrics round trip through clip reads");
        Check(s.GetUrgencySummary(now.AddHours(-1)).Routine == 0, "unclassified clips are not counted as routine");
        s.SetClassification(id, "amateur", 2, "summary", 0.9);
        Check(s.GetClip(id)?.ClassifiedAt != null && s.GetHighPriorityClips(now.AddHours(-1)).Count == 1,
            "classification timestamp and priority query round trip");
        Check(s.GetClipsByCategory("amateur", now.AddHours(-1), now.AddHours(1)).Count == 1
            && s.GetHourlyTraffic(now.AddHours(-1), now.AddHours(1)).Single().ClipCount == 1
            && s.GetFrequencyHeatmap(now.AddHours(-1)).Single().Detections == 3,
            "category, hourly traffic and frequency analytics query stored clips");
        s.SetTranscript(id, "new transcript");
        Check(s.GetClip(id) is { Category: "", Summary: "", Confidence: 0, Urgency: 0, ClassifiedAt: null },
            "retranscription clears obsolete classification");
        long lid = s.AddLockout(key, 146_520_000, "test", "suggested", now);
        Check(s.HasOpenLockout(key), "open lockout");
        s.SetLockoutStatus(lid, "active", now);
        Check(s.Lockouts("active").Count == 1, "lockout activated");
        s.SetLockoutStatus(lid, "restored", now);
        Check(!s.HasOpenLockout(key), "lockout restored");
        s.AddLockout(key, 146_520_000, "t", "active", now.AddDays(-30));
        s.ExpireLockouts(now);
        Check(s.Lockouts("active").Count == 0, "lockout expired by TTL");
    }

    private static void RecentClipBandColumnChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-band-column-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var constructor = typeof(Form1).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(string) }, null)!;
            using var form = (Form1)constructor.Invoke(new object[] { dir });
            var robot = (RobotController)typeof(Form1).GetField("_robot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            try
            {
                var clip = new ClipResult(new ClipInfo(1, 27_185_000, "AM", 10), "test.wav",
                    DateTime.UtcNow, 2, 2, "released", false);
                long clipId = robot.Store.InsertClip(clip, null, 1);
                robot.Store.SetDecodeMetadata(clipId, SignalKind.DataBurst,
                    "Data burst (un-decoded)", "transcription-skipped");
                robot.Store.SetSignalClassification(clipId,
                    new SignalClassificationResult(SignalKind.DigitalVoice, 0.55, false, 0, 0, 0));
                typeof(Form1).GetMethod("RefreshRobotLists", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null);
                var list = (ListView)typeof(Form1).GetField("_lstRobotClips", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
                var row = list.Items.Cast<ListViewItem>().Single();
                Check(list.Columns[8].Text == "Band / Use" && list.Columns[8].Width == 165
                    && list.Columns[9].Text == "Transcript" && row.SubItems[8].Text == "CB 19 • Truckers"
                    && row.ToolTipText == row.SubItems[8].Text && row.SubItems[5].Text == "Skipped: burst"
                    && row.SubItems[10].Text == nameof(SignalKind.DataBurst)
                    && list.Columns[11].Text == "Digital decode" && row.SubItems[11].Text == "Data burst (un-decoded)",
                    "recent clips explain skipped Whisper, show decode metadata and retain the compact band/use column");
                _ = list.Handle;
                row.Selected = true;
                robot.Logger.LogSidecarDiagnostic(new SidecarDiagnostic
                {
                    ClipId = clipId, SignalKind = SignalKind.DataBurst, Route = "MultimonNg",
                    Profile = SidecarProfile.MultimonNg, Outcome = "MissingSox", Reason = "SoX unavailable"
                });
                typeof(Form1).GetMethod("UpdateClipInspector", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(form, null);
                var decodeInspector = (TextBox)form.Controls.Find("inspectorDecode", true).Single();
                Check(decodeInspector.Text.Contains("Data burst (un-decoded)", StringComparison.Ordinal)
                    && decodeInspector.Text.Contains(nameof(SignalKind.DataBurst), StringComparison.Ordinal)
                    && decodeInspector.Text.Contains("MissingSox", StringComparison.Ordinal)
                    && decodeInspector.Text.Contains("MultimonNg", StringComparison.Ordinal)
                    && decodeInspector.Text.Contains("55", StringComparison.Ordinal)
                    && decodeInspector.Text.Contains("possible interference", StringComparison.Ordinal)
                    && decodeInspector.Text.Contains("Clip duration: 2", StringComparison.Ordinal),
                    "clip inspector exposes decode metadata and the selected clip's latest diagnostic");
                list.Columns[8].Width = 45;
                Check(row.SubItems[8].Text.EndsWith("…", StringComparison.Ordinal)
                    && row.ToolTipText == "CB 19 • Truckers", "narrow band column truncates with an ellipsis");
                list.Columns[8].Width = 165;
                Check(row.SubItems[8].Text == row.ToolTipText, "resizing restores the complete band hint");
                robot.Store.SetDecodeMetadata(clipId, SignalKind.DataBurst,
                    "Data burst (WAV saved; no decoder configured)", "decode-unavailable");
                typeof(Form1).GetMethod("RefreshRobotLists", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null);
                row = list.Items.Cast<ListViewItem>().Single();
                Check(row.SubItems[5].Text == "WAV saved (no decoder)"
                    && row.SubItems[11].Text.Contains("WAV saved", StringComparison.Ordinal)
                    && !row.SubItems[11].Text.Contains("NotConfigured", StringComparison.Ordinal),
                    "recent clips describe an un-decoded WAV without exposing NotConfigured as a clip state");

                var columnsMenu = (ContextMenuStrip)typeof(Form1)
                    .GetField("_robotClipColumnsMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
                var columnItems = columnsMenu.Items.OfType<ToolStripMenuItem>().Take(list.Columns.Count).ToArray();
                Check(form.Controls.Find("recentClipColumns", true).Length == 1
                    && columnItems.Length == list.Columns.Count && columnItems.All(item => item.Checked),
                    "recent clips offer a checked visibility control for every column");
                list.Columns[9].Width = 193;
                foreach (var item in columnItems) item.PerformClick();
                Check(list.Columns.Cast<ColumnHeader>().All(column => column.Width == 0)
                    && columnItems.All(item => !item.Checked) && list.Items.Count == 1,
                    "every recent clip column can be hidden without removing rows");
                var resize = new ColumnWidthChangingEventArgs(0, 100);
                typeof(ListView).GetMethod("OnColumnWidthChanging", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(list, new object[] { resize });
                Check(resize.Cancel && resize.NewWidth == 0, "hidden columns cannot be exposed by dragging headers");
                columnsMenu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "Show all").PerformClick();
                Check(columnItems.All(item => item.Checked) && list.Columns[0].Width == 55
                    && list.Columns[8].Width == 165 && list.Columns[9].Width == 193
                    && list.Items[0].SubItems[8].Text == "CB 19 • Truckers",
                    "show all restores column widths and band labels");
                list.Items[0].Checked = true;
                columnItems[0].PerformClick();
                columnItems[8].PerformClick();
                columnItems[9].PerformClick();
                typeof(Form1).GetMethod("RefreshRobotLists", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, null);
                using var savedLayout = System.Text.Json.JsonDocument.Parse(
                    File.ReadAllText(Path.Combine(dir, "dashboard-layout.json")));
                Check(list.Columns[0].Width == 0 && list.Columns[8].Width == 0 && list.Columns[9].Width == 0
                    && list.Items[0].Checked
                    && list.Items[0].SubItems[9].Text == row.SubItems[9].Text
                    && savedLayout.RootElement.GetProperty("HiddenRecentClipColumns").EnumerateArray()
                        .Select(value => value.GetString()).OrderBy(x => x)
                        .SequenceEqual(new[] { "band", "mark", "transcript" }),
                    "hidden columns and marks survive clip refresh and visibility is saved with the layout");
                using var reopened = (Form1)constructor.Invoke(new object[] { dir });
                var reopenedRobot = (RobotController)typeof(Form1)
                    .GetField("_robot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reopened)!;
                try
                {
                    var reopenedList = (ListView)typeof(Form1)
                        .GetField("_lstRobotClips", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reopened)!;
                    var reopenedMenu = (ContextMenuStrip)typeof(Form1)
                        .GetField("_robotClipColumnsMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reopened)!;
                    var reopenedItems = reopenedMenu.Items.OfType<ToolStripMenuItem>().Take(reopenedList.Columns.Count).ToArray();
                    Check(reopenedList.Columns[0].Width == 0 && reopenedList.Columns[8].Width == 0
                        && reopenedList.Columns[9].Width == 0 && !reopenedItems[0].Checked
                        && !reopenedItems[8].Checked && !reopenedItems[9].Checked
                        && reopenedList.Columns[1].Width > 0,
                        "saved column visibility is restored when the application reopens");
                    reopenedItems[9].PerformClick();
                    Check(reopenedList.Columns[9].Width == 240 && reopenedItems[9].Checked,
                        "a hidden column can be restored after reopening");
                }
                finally { reopenedRobot.Dispose(); }
            }
            finally { robot.Dispose(); }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void MigrationPipelineChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-migration-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "robot.db");
        try
        {
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"CREATE TABLE Clips(
Id INTEGER PRIMARY KEY AUTOINCREMENT, Path TEXT, StartUtc TEXT, Hz REAL, Mode TEXT, LockId INTEGER, Key INTEGER,
DurationSec REAL, Class TEXT, SpeechSec REAL, Transcript TEXT DEFAULT '', Category TEXT DEFAULT '', Urgency INTEGER DEFAULT 0,
Summary TEXT DEFAULT '', Confidence REAL DEFAULT 0, Starred INTEGER DEFAULT 0, Wrong INTEGER DEFAULT 0,
Deleted INTEGER DEFAULT 0, Status TEXT DEFAULT 'new');
INSERT INTO Clips(Path,StartUtc,Hz,Mode,LockId,Key,DurationSec,Class,SpeechSec,Transcript,Status)
VALUES('old.wav','2025-01-01T00:00:00.0000000Z',146520000,'NFM',42,1,3,'VOICE',2,'preserved transcript','transcribed');";
                cmd.ExecuteNonQuery();
            }

            var store = new RobotStore(path);
            Check(store.GetClip(1) is { Transcript: "preserved transcript", RmsDb: null, BandContext: "2m • Simplex call",
                SignalKind: null, DecodeSummary: null },
                "legacy database migration preserves existing records and unknown metrics");
            store.SetDecodeMetadata(1, SignalKind.CarrierSpur, "test decode");
            var config = new RobotConfig { ClipFolder = dir, MinFreeGb = 0, Transcribe = true, Classify = false, AnalyzeClips = true };
            Func<string, CancellationToken, Task<string>> fakeTranscribe = (_, _) => Task.FromResult("test speech");
            var constructor = typeof(RobotController).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(RobotConfig), typeof(RobotStore), typeof(Func<double>), typeof(Func<string, CancellationToken, Task<string>>) }, null)!;
            using (var controller = (RobotController)constructor.Invoke(new object[] { config, store, (Func<double>)(() => 25_000), fakeTranscribe }))
            {
                controller.Recorder.Begin(new ClipInfo(100, 146_520_000, "NFM", 10));
                Feed(controller.Recorder, SpeechLike(4.5), true);
                controller.Recorder.End("released");
                controller.Recorder.Drain();
                bool completed = SpinWait.SpinUntil(() =>
                    store.RecentClips(10).Any(c => c.LockId == 100 && c.Status == "transcribed"), TimeSpan.FromSeconds(20));
                var clips = store.RecentClips(10).Where(c => c.LockId == 100).ToList();
                Check(completed && clips.Count == 1 && clips[0].Transcript == "test speech"
                    && clips[0].RmsDb != null && controller.LostAnalysisClips == 0,
                    "recorded voice reaches transcription and is indexed once after migration");
            }
            using var reopened = new RobotStore(path);
            Check(reopened.GetClip(1)?.Transcript == "preserved transcript", "migration is idempotent on reopen");
            Check(reopened.GetClip(1) is { SignalKind: SignalKind.CarrierSpur, DecodeSummary: "test decode" },
                "decode metadata survives reopening a migrated database");
            Check(reopened.RecentClips(10).Single(c => c.LockId == 100).Transcript == "test speech",
                "new transcript persists after reopening migrated database");
            Check(reopened.RecentClips(10).Single(c => c.LockId == 100).BandContext == "2m • Simplex call",
                "new clip band context survives reopening");
            using var verify = new SqliteConnection($"Data Source={path};Pooling=False");
            verify.Open();
            using var verifyCmd = verify.CreateCommand();
            verifyCmd.CommandText = "SELECT BandContext FROM Clips WHERE LockId=100";
            Check((string?)verifyCmd.ExecuteScalar() == "2m • Simplex call",
                "band context is persisted rather than only computed when read");

            string nullablePath = Path.Combine(dir, "nullable-band.db");
            using (var nullableDb = new SqliteConnection($"Data Source={nullablePath};Pooling=False"))
            {
                nullableDb.Open();
                using var cmd = nullableDb.CreateCommand();
                cmd.CommandText = @"CREATE TABLE Clips(
Id INTEGER PRIMARY KEY AUTOINCREMENT, Path TEXT, StartUtc TEXT, Hz REAL, Mode TEXT, LockId INTEGER, Key INTEGER,
DurationSec REAL, Class TEXT, SpeechSec REAL, Transcript TEXT DEFAULT '', Category TEXT DEFAULT '', Urgency INTEGER DEFAULT 0,
Summary TEXT DEFAULT '', Confidence REAL DEFAULT 0, Starred INTEGER DEFAULT 0, Wrong INTEGER DEFAULT 0,
Deleted INTEGER DEFAULT 0, Status TEXT DEFAULT 'new', BandContext TEXT);
INSERT INTO Clips(Path,StartUtc,Hz,Mode,LockId,Key,DurationSec,Class,SpeechSec,BandContext)
VALUES('old.wav','2025-01-01T00:00:00.0000000Z',146520000,'NFM',1,1,3,'VOICE',2,NULL),
('old.wav','2025-01-01T00:00:00.0000000Z',146520000,'NFM',2,1,3,'VOICE',2,''),
('old.wav','2025-01-01T00:00:00.0000000Z',146520000,'NFM',3,1,3,'VOICE',2,'saved hint');";
                cmd.ExecuteNonQuery();
            }
            using var nullableStore = new RobotStore(nullablePath);
            Check(nullableStore.GetClip(1)?.BandContext == "2m • Simplex call"
                && nullableStore.GetClip(2)?.BandContext == "2m • Simplex call"
                && nullableStore.GetClip(3)?.BandContext == "saved hint",
                "nullable and empty legacy hints fall back without replacing saved values");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void ExistingClipStatusChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-status-" + Guid.NewGuid());
        string path = Path.Combine(dir, "robot.db");
        try
        {
            long oldId, correctedId, voiceId, completedId, uncertainId;
            var info = new ClipInfo(1, 146_520_000, "NFM", 10);
            var result = new ClipResult(info, "test.wav", DateTime.UtcNow, 2, 2, "released", false);
            var tone = ClipAnalyzer.Analyze(Tone(1000, 2), Sr);
            using (var store = new RobotStore(path))
            {
                oldId = store.InsertClip(result, tone, 1);
                store.SetStatus(oldId, "analyzed");
                correctedId = store.InsertClip(result, tone, 1);
                store.SetClass(correctedId, "VOICE");
                store.SetStatus(correctedId, "analyzed");
                voiceId = store.InsertClip(result, ClipAnalyzer.Analyze(SpeechLike(4), Sr), 1);
                uncertainId = store.InsertClip(result, ClipAnalyzer.Analyze(SpeechLike(4), Sr, new ClipAnalyzerOptions(10, 0.20, 0.05)), 1);
                store.SetStatus(uncertainId, "analyzed");
                completedId = store.InsertClip(result, tone, 1);
                store.SetTranscript(completedId, "speech");
                store.SetStatus(completedId, "analyzed");
            }
            using var reopened = new RobotStore(path);
            Check(reopened.GetClip(oldId)?.Status == "non-voice", "existing unprocessed non-voice clips gain final status");
            Check(reopened.GetClip(correctedId)?.Status == "analyzed" && reopened.GetClip(voiceId)?.Status == "analyzed",
                "existing voice and user-corrected clips retain their status");
            Check(reopened.GetClip(completedId)?.Status == "analyzed", "migration preserves clips with a transcript");
            Check(reopened.GetClip(uncertainId)?.Status == "inconclusive", "existing uncertain clips are marked inconclusive");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void ParseChecks()
    {
        var p = OllamaClient.Parse("{\"category\":\"Aviation\",\"urgency\":2,\"summary\":\"tower\",\"confidence\":0.8,\"keywords\":[\"tower\"]}");
        Check(p != null && p.Urgency == 2 && p.Summary == "tower", "ollama json parse");
        Check(OllamaClient.Parse("not json") == null, "bad json -> null");
        Check(WhisperTranscriber.IsHallucination("Thanks for watching!"), "hallucination filter");
        Check(WhisperTranscriber.IsRepetitiveLoop(string.Join(" ", Enumerable.Repeat("go go go", 20))), "loop filter");
        Check(!WhisperTranscriber.IsRepetitiveLoop("unit five respond to main street"), "normal text passes");
    }

    private static void TranscriptionFilterChecks()
    {
        var config = new RobotConfig();
        foreach (string caption in new[] { "*BOOM*", "*train noise*", "[tires rattling]", "(music)" })
            Check(TranscriptJunkClassifier.IsJunk(caption, 12, config), $"caption flagged: {caption}");
        Check(TranscriptJunkClassifier.IsJunk("Thank you. THANK YOU!", 4, config)
            && !TranscriptJunkClassifier.IsJunk("Thank you.", 4.1, config)
            && !TranscriptJunkClassifier.IsJunk("Thank you, unit five", 2, config)
            && !TranscriptJunkClassifier.IsJunk("unit five [noise] copy", 2, config),
            "filler filtering respects full transcript and clip duration");
        config.WhisperShortClipFillerPhrases = new[] { "copy that", "copy that again" };
        Check(TranscriptJunkClassifier.IsJunk("copy that again, copy that", 3, config)
            && !TranscriptJunkClassifier.IsJunk("thank you", 3, config),
            "configured filler phrases replace the defaults and can overlap");
        config.WhisperShortClipFillerPhrases = Array.Empty<string>();
        Check(!TranscriptJunkClassifier.IsJunk("thank you", 2, config), "empty filler list disables phrase filtering");
        Check(WhisperTranscriber.IsJunkTranscript("I'm sorry.", 2, 0.8, 0.1, 0.9, config)
            && WhisperTranscriber.IsJunkTranscript("I'm sorry.", 10, 0.05, 0.1, 0.9, config)
            && WhisperTranscriber.IsJunkTranscript("I'm sorry.", 10, 0.8, 0.55, 0.9, config)
            && !WhisperTranscriber.IsJunkTranscript("I am sorry, unit five.", 2, 0.8, 0.1, 0.9, config)
            && WhisperTranscriber.IsJunkTranscript(
                string.Join(" ", Enumerable.Repeat("go go go", 20)), 10, 0.8, 0.1, 0.9, config),
            "known filler is junk only with short duration or weak audio/confidence evidence");

        Check(WhisperTranscriber.PrepareAudio(new float[Sr * 3], Sr).Length == 0,
            "silent audio is gated before model loading");
        Check(SpeechSkipDetector.MeasureVoicedRatio(new float[Sr * 3], Sr) == 0,
            "silence has no voiced frames");
        Check(WhisperTranscriber.PrepareAudio(Tone(1000, 3), Sr).Length == 0,
            "steady tone is gated before transcription");
        var voice = SpeechLike(2);
        var padded = new float[Sr * 6];
        voice.CopyTo(padded, Sr * 2);
        var prepared = WhisperTranscriber.PrepareAudio(padded, Sr);
        Check(prepared.Length >= voice.Length && prepared.Length < Sr * 3,
            "dead leading and trailing frames are trimmed while voice is retained");
        var closedNoise = SpeechLike(2).Concat(Noise(3, 0.1)).ToArray();
        Check(WhisperTranscriber.PrepareAudio(closedNoise, Sr, 2).Length <= (int)(Sr * 2.3),
            "confidently non-speech closed-squelch tail is trimmed");
        var closedSpeech = SpeechLike(2).Concat(SpeechLike(3)).ToArray();
        Check(WhisperTranscriber.PrepareAudio(closedSpeech, Sr, 2).Length > Sr * 4,
            "speech-like closed-squelch audio is preserved");
        Check(!WhisperTranscriber.AcceptSegment("unit five", 0.7, 0.6)
            && WhisperTranscriber.AcceptSegment("unit five", 0.5, 0.6)
            && !WhisperTranscriber.AcceptSegment(string.Concat(Enumerable.Repeat("repeated ", 100)), 0.1, 0.6),
            "segment no-speech and compression thresholds reject suspect output");

        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-whisper-gate-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "silence.wav");
            using (var wav = new WavClipWriter(path, Sr)) wav.Write(new float[Sr * 3]);
            using var transcriber = new WhisperTranscriber(() => new RobotConfig());
            Check(transcriber.TranscribeAsync(path, CancellationToken.None).GetAwaiter().GetResult() == ""
                && transcriber.Status == "No speech-like audio" && File.Exists(path),
                "silent WAV is skipped without a model download or deleting its audio");
            var store = new RobotStore(Path.Combine(directory, "robot.db"));
            long id = store.InsertClip(new ClipResult(new ClipInfo(1, 150_000_000, "NFM", 10), path,
                DateTime.UtcNow, 3, 0, "released", false), null, 1, true);
            using (var controller = new RobotController(new RobotConfig { ClipFolder = directory, Transcribe = true }, store, () => 25_000))
            {
                Check(SpinWait.SpinUntil(() => store.GetClip(id)?.Status == "no-speech", TimeSpan.FromSeconds(10))
                    && controller.Whisper.Status == "No speech-like audio" && File.Exists(path),
                    "the queued silent clip is tagged no-speech without loading Whisper or deleting audio");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void RecorderChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-robot-" + Guid.NewGuid());
        try
        {
            var results = new List<ClipResult>();
            using var rec = new ClipRecorder(() => dir, () => 120, () => 0);
            rec.ClipCompleted += r => { lock (results) results.Add(r); };

            rec.Begin(new ClipInfo(1, 146_520_000, "NFM", 10));
            Feed(rec, Tone(500, 3.5), true);
            rec.End("released");
            rec.Drain();
            Check(results.Count == 1 && !results[0].Deleted && File.Exists(results[0].Path), "clip written");
            if (results.Count == 1)
            {
                var bytes = File.ReadAllBytes(results[0].Path);
                int dataLen = BitConverter.ToInt32(bytes, 40);
                Check(bytes.Length == 44 + dataLen && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF", "WAV header valid");
                Check(Math.Abs(results[0].DurationSec - 3.5) < 0.001, "initial audio retained");
            }

            rec.Begin(new ClipInfo(2, 150_000_000, "NFM", 10));
            Feed(rec, Tone(500, 0.6), true);
            rec.End("released");
            rec.Drain();
            Check(results.Count == 2 && !results[1].Deleted && File.Exists(results[1].Path)
                && Math.Abs(results[1].DurationSec - 0.6) < 0.001, "short clip retained");

            rec.Begin(new ClipInfo(3, 155_000_000, "NFM", 10));
            Feed(rec, Tone(500, 2.5), true);
            Feed(rec, SpeechLike(2), false);
            Feed(rec, Tone(500, 2.5), true);
            rec.End("released");
            rec.Drain();
            var continuous = results.Single(r => r.Info.LockId == 3);
            Check(!continuous.Deleted && Math.Abs(continuous.DurationSec - 7) < 0.001
                && Math.Abs(continuous.OpenSec - 5) < 0.001 && continuous.SquelchTailStartSec == null,
                "closed-squelch audio is retained without splitting the lock");
            var closedAudio = File.ReadAllBytes(continuous.Path);
            Check(closedAudio.Skip(44 + (int)(2.5 * Sr) * 2).Take(Sr * 4).Any(b => b != 0),
                "speech while squelch is closed is present in the WAV");
            var firstSamples = File.ReadAllBytes(results[1].Path);
            Check(BitConverter.ToInt16(firstSamples, 46) != 0, "short clip retains its first audio samples");

            rec.Begin(new ClipInfo(4, 146_520_000, "NFM", 10));
            for (int i = 0; i < 5; i++)
            {
                Feed(rec, Tone(500, 4), true);
                rec.Drain();
            }
            rec.End("released");
            rec.Drain();
            var longClip = results.Single(r => r.Info.LockId == 4);
            Check(!longClip.Deleted && longClip.DurationSec > 19 && longClip.EndReason == "released",
                "continuous recording exceeds 15 seconds without splitting");

            var maxResults = new List<ClipResult>();
            using var limited = new ClipRecorder(() => dir, () => 2, () => 0);
            limited.ClipCompleted += r => { lock (maxResults) maxResults.Add(r); };
            limited.Begin(new ClipInfo(5, 460_000_000, "NFM", 10));
            Feed(limited, Tone(500, 6.1), true);
            limited.End("released");
            limited.Drain();
            Check(maxResults.Count == 4 && maxResults.Take(3).All(r => r.EndReason == "max-length")
                && maxResults.Take(3).All(r => Math.Abs(r.DurationSec - 2) < 0.001)
                && Math.Abs(maxResults.Sum(r => r.DurationSec) - 6.1) < 0.001,
                "maximum clip length splits long locks without losing audio");
            Check(maxResults.Select(r => r.Path).Distinct().Count() == 4 && maxResults.All(r => File.Exists(r.Path)),
                "maximum-length segments have distinct files");
            limited.Begin(new ClipInfo(6, 460_000_000, "NFM", 10));
            limited.Enqueue(Tone(500, 2.1), false);
            limited.End("released");
            limited.Drain();
            var boundary = maxResults.Where(r => r.Info.LockId == 6).ToArray();
            Check(boundary.Length == 2 && boundary[0].DurationSec == 2
                && Math.Abs(boundary.Sum(r => r.DurationSec) - 2.1) < 0.0001
                && boundary.All(r => r.OpenSec == 0 && r.SquelchTailStartSec == null),
                "blocks crossing the length limit split exactly without losing closed-squelch samples");
            limited.Begin(new ClipInfo(8, 460_000_000, "NFM", 10));
            Feed(limited, SpeechLike(1), true);
            Feed(limited, Noise(2.5, 0.1), false);
            limited.End("released");
            limited.Drain();
            var splitTail = maxResults.Where(r => r.Info.LockId == 8).ToArray();
            Check(splitTail.Length == 2 && splitTail[0].SquelchTailStartSec == 1
                && splitTail[1].SquelchTailStartSec == null,
                "squelch-tail boundaries remain segment-relative across a split");
            rec.Begin(new ClipInfo(7, 155_000_000, "NFM", 10));
            Feed(rec, SpeechLike(1), true);
            Feed(rec, Noise(3, 0.05), false);
            rec.End("released");
            rec.Drain();
            var tailClip = results.Single(r => r.Info.LockId == 7);
            Check(tailClip.SquelchTailStartSec == 1 && tailClip.DurationSec == 4,
                "recorder records the trailing squelch boundary without modifying WAV duration");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void RecordingContinuityChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-preroll-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var clips = new List<ClipResult>();
            var drops = new List<string>();
            using var recorder = new ClipRecorder(() => dir, () => 120, () => 0,
                preRollSeconds: () => 1, confirmationSeconds: () => 0.25);
            recorder.ClipCompleted += clip => clips.Add(clip);
            recorder.ClipDropped += (_, reason) => drops.Add(reason);
            const double hz = 146_520_000;
            recorder.PrepareTune(hz);
            recorder.CompleteTune(hz);
            Feed(recorder, Enumerable.Repeat(0.1f, (int)(Sr * 0.4)).ToArray(), true);
            Feed(recorder, Enumerable.Repeat(0.2f, Sr).ToArray(), false);
            DateTime begin = DateTime.UtcNow;
            recorder.Begin(new ClipInfo(1, hz, "NFM", 10));
            Feed(recorder, Enumerable.Repeat(0.3f, (int)(Sr * 0.1)).ToArray(), true);
            recorder.Drain();
            Check(!recorder.IsWriting && clips.Count == 0, "confirmation dwell delays file creation");
            Feed(recorder, Enumerable.Repeat(0.4f, (int)(Sr * 0.3)).ToArray(), true);
            recorder.End("released");
            recorder.Drain();
            var clip = clips.Single();
            var bytes = File.ReadAllBytes(clip.Path);
            Check(Math.Abs(clip.DurationSec - 1.4) < 0.001
                && Math.Abs(clip.OpenSec - 0.4) < 0.001
                && Math.Abs(BitConverter.ToInt16(bytes, 44) / 32767.0 - 0.2) < 0.001
                && begin - clip.StartUtc >= TimeSpan.FromMilliseconds(990),
                "bounded pre-roll retains the newest same-frequency samples and backdates the clip");

            recorder.PrepareTune(150_000_000);
            recorder.CompleteTune(150_000_000);
            Feed(recorder, Enumerable.Repeat(0.9f, Sr / 2).ToArray(), true);
            recorder.PrepareTune(151_000_000);
            recorder.CompleteTune(151_000_000);
            recorder.Begin(new ClipInfo(2, 151_000_000, "NFM", 10));
            Feed(recorder, Enumerable.Repeat(0.05f, Sr / 10).ToArray(), true);
            recorder.End("released");
            recorder.Drain();
            var shortClip = clips.Single(c => c.Info.LockId == 2);
            Check(Math.Abs(shortClip.DurationSec - 0.1) < 0.001
                && Math.Abs(BitConverter.ToInt16(File.ReadAllBytes(shortClip.Path), 44) / 32767.0 - 0.05) < 0.001,
                "retuning clears foreign-frequency pre-roll and retains short weak audio");

            recorder.PrepareTune(152_000_000);
            recorder.CompleteTune(152_000_000);
            recorder.Begin(new ClipInfo(3, 152_000_000, "NFM", 10));
            Feed(recorder, new float[Sr / 10], false);
            recorder.End("released");
            recorder.Drain();
            Check(!clips.Any(c => c.Info.LockId == 3) && drops.Contains("confirmation-silence"),
                "a sub-dwell digital-silence trigger is dropped with a reason");

            recorder.Begin(new ClipInfo(4, 152_000_000, "NFM", 10));
            Feed(recorder, Enumerable.Repeat(0.00001f, Sr / 10).ToArray(), false);
            recorder.End("released");
            recorder.Drain();
            Check(clips.Any(c => c.Info.LockId == 4),
                "even very weak nonzero short audio is retained");

            Feed(recorder, Enumerable.Repeat(0.1f, Sr / 10).ToArray(), true);
            recorder.Begin(new ClipInfo(5, 152_000_000, "NFM", 10));
            recorder.End("released");
            recorder.Drain();
            Check(clips.Any(c => c.Info.LockId == 5 && Math.Abs(c.DurationSec - 0.1) < 0.001),
                "nonzero pre-roll is retained even when the signal ends before post-lock audio");

            recorder.Begin(new ClipInfo(6, 152_000_000, "NFM", 10));
            Feed(recorder, new float[Sr / 10], false);
            typeof(ClipRecorder).GetField("_dropped", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(recorder, recorder.DroppedBlocks + 1);
            recorder.End("released");
            recorder.Drain();
            Check(clips.Any(c => c.Info.LockId == 6),
                "short silence is retained when a dropped block makes the evidence incomplete");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void ScannerHangChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-hang-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            long now = 0;
            using var pipeline = new ReceiverPipeline(2_400_000);
            using var controller = new RobotController(
                new RobotConfig { ClipFolder = dir, RecordClips = true, MinFreeGb = 0, HangSeconds = 1 },
                new RobotStore(Path.Combine(dir, "robot.db")), () => 25_000);
            var settings = new ScanSettings { StartMHz = 146.52, StopMHz = 146.545, StepKHz = 25,
                Method = ScanMethod.TuneEachChannel, Hold = HoldMode.UntilSignalDrops, HoldSeconds = 0.5,
                AutoThreshold = false, ThresholdDb = 8 };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var constructor = typeof(SignalScanner).GetConstructor(flags, null,
                new[] { typeof(ScanSettings), typeof(Action<uint>), typeof(Func<ReceiverPipeline>), typeof(Func<int>), typeof(Func<long>) }, null)!;
            var scanner = (SignalScanner)constructor.Invoke(new object[]
                { settings, (Action<uint>)(_ => { }), (Func<ReceiverPipeline?>)(() => pipeline), (Func<int>)(() => 2_400_000), (Func<long>)(() => now) });
            controller.AttachPipeline(pipeline);
            controller.AttachScanner(scanner);
            Check(scanner.Start(out _), "hang-time scanner starts");
            typeof(SignalScanner).GetMethod("Lock", flags)!.Invoke(scanner, new object[] { 0, 20d });
            var clips = new List<ClipResult>();
            controller.Recorder.ClipCompleted += clips.Add;
            Feed(controller.Recorder, Tone(500, 0.4), true);

            var random = new Random(42);
            byte[] quiet = new byte[8192], signal = new byte[8192];
            for (int i = 0; i < quiet.Length / 2; i++)
            {
                double phase = 2 * Math.PI * 2000 * i / 2_400_000;
                double ni = random.NextDouble() * 4 - 2, nq = random.NextDouble() * 4 - 2;
                quiet[2 * i] = (byte)Math.Round(127.5 + ni);
                quiet[2 * i + 1] = (byte)Math.Round(127.5 + nq);
                signal[2 * i] = (byte)Math.Round(127.5 + ni + 50 * Math.Cos(phase));
                signal[2 * i + 1] = (byte)Math.Round(127.5 + nq + 50 * Math.Sin(phase));
            }

            var iqField = typeof(ReceiverPipeline).GetField("_lastIqData", flags)!;
            var presentField = typeof(SignalScanner).GetField("_lastPresentMs", flags)!;
            var measure = typeof(SignalScanner).GetMethod("MeasureLocked", flags)!;
            presentField.SetValue(scanner, 0L);
            iqField.SetValue(pipeline, quiet);
            now = 900;
            measure.Invoke(scanner, new object[] { pipeline, now });
            Check(scanner.State == ScanState.Locked, "extra hang holds the channel through a short gap");
            Feed(controller.Recorder, Tone(300, 0.4), false);
            iqField.SetValue(pipeline, signal);
            now = 1000;
            measure.Invoke(scanner, new object[] { pipeline, now });
            Feed(controller.Recorder, Tone(700, 0.4), true);
            iqField.SetValue(pipeline, quiet);
            now = 2400;
            measure.Invoke(scanner, new object[] { pipeline, now });
            Check(scanner.State == ScanState.Locked, "renewed signal restarts the release hang");
            now = 2501;
            measure.Invoke(scanner, new object[] { pipeline, now });
            controller.Recorder.Drain();
            Check(scanner.State == ScanState.Scanning && clips.Count == 1
                && Math.Abs(clips[0].DurationSec - 1.2) < 0.001,
                "gap audio and resumed transmission remain in one finalized clip");
            typeof(SignalScanner).GetMethod("Lock", flags)!.Invoke(scanner, new object[] { 0, 20d });
            Feed(controller.Recorder, Tone(500, 0.4), true);
            scanner.Resume();
            controller.Recorder.Drain();
            Check(scanner.State == ScanState.Scanning && clips.Count == 2,
                "manual resume bypasses the extra automatic hang");
            typeof(SignalScanner).GetMethod("Lock", flags)!.Invoke(scanner, new object[] { 0, 20d });
            Feed(controller.Recorder, new float[Sr / 10], false);
            scanner.Resume();
            controller.Recorder.Drain();
            Check(SpinWait.SpinUntil(() => controller.Logger.GetLast(50).Any(entry =>
                entry.Details == "confirmation-silence"), TimeSpan.FromSeconds(5)),
                "short silent trigger reason is surfaced in robot logs");
            long key = LockoutPolicy.ChannelKey(146_520_000, 25_000);
            controller.Store.AddLockout(key, 146_520_000, "short test", "active", DateTime.UtcNow,
                TimeSpan.FromMilliseconds(500));
            controller.RefreshLockoutCache();
            Check(controller.IsAutoLockedOut(146_520_000), "active cooldown is consulted by the scanner");
            Thread.Sleep(600);
            Check(!controller.IsAutoLockedOut(146_520_000),
                "cooldown expires in memory without waiting for the refresh timer");
            controller.DetachScanner(scanner);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void SpeechSkipChecks()
    {
        var silence = new SpeechSkipDetector(Sr);
        silence.Add(new float[Sr * 4]);
        Check(!silence.ShouldSkip(6), "speech skip waits for minimum screened audio");
        silence.Add(new float[Sr * 2]);
        Check(silence.ShouldSkip(6), "speech skip detects screened silence");
        var speech = new SpeechSkipDetector(Sr);
        speech.Add(SpeechLike(2));
        speech.Add(new float[Sr * 8]);
        Check(!speech.ShouldSkip(6), "speech-like audio protects whole lock");
        var tone = new SpeechSkipDetector(Sr);
        tone.Add(Tone(1000, 6));
        Check(tone.ShouldSkip(6), "speech skip can screen a steady tone");
    }

    private static void SpeechSkipRecorderChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-skip-" + Guid.NewGuid());
        try
        {
            using var rec = new ClipRecorder(() => dir, () => 120, () => 0, () => true, () => 6);
            rec.Begin(new ClipInfo(1, 146_520_000, "NFM", 10));
            Feed(rec, new float[(int)(6.4 * Sr)], true);
            rec.Drain();
            Check(rec.SpeechSkipDue, "recorder exposes screened no-speech decision");
            rec.InvalidateSpeechSkip();
            Check(!rec.SpeechSkipDue, "settings changes invalidate speech skip for the active lock");
            rec.End("test");
            rec.Begin(new ClipInfo(2, 146_520_000, "NFM", 10));
            Feed(rec, SpeechLike(2.4), true);
            Feed(rec, new float[Sr * 6], true);
            rec.Drain();
            Check(!rec.SpeechSkipDue, "recorder protects speech on a new lock");
            rec.End("test");
            rec.Drain();
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void SquelchInactivityChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-inactive-" + Guid.NewGuid());
        long now = 0;
        try
        {
            using var rec = new ClipRecorder(() => dir, () => 120, () => 0, now: () => now);
            rec.Begin(new ClipInfo(1, 146_520_000, "NFM", 10));
            Feed(rec, SpeechLike(2), true);
            now = 7_000;
            Feed(rec, new float[Sr * 6], false);
            rec.Drain();
            Check(rec.SquelchInactiveFor(4), "closed non-speech can be skipped after earlier open speech");
            now += 1_000;
            Check(!rec.SquelchInactiveFor(4), "stalled audio never triggers a squelch skip");
            Feed(rec, SpeechLike(2), true);
            now += 5_000;
            Feed(rec, new float[Sr * 2], false);
            rec.Drain();
            Check(!rec.SquelchInactiveFor(4), "a new open block resets the inactive interval and evidence");
            rec.End("test");
            rec.Begin(new ClipInfo(2, 146_520_000, "NFM", 10));
            now += 7_000;
            Feed(rec, SpeechLike(2), false);
            Feed(rec, new float[Sr * 6], false);
            rec.Drain();
            Check(!rec.SquelchInactiveFor(4), "possible speech behind closed squelch prevents early skip");
            rec.End("test");
            rec.Drain();
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void ScreenerChecks()
        {
            var noise = new ScreenerDetector(Sr, 4);
            noise.Add(Noise(2, 0.5));
            Check(noise.Reason == null, "screener waits for minimum usable audio");
            noise.Add(Noise(2, 0.5, 2));
            Check(noise.Reason == "noise", "screener detects consistent static");
            var tone = new ScreenerDetector(Sr, 4);
            tone.Add(Tone(1000, 4));
            Check(tone.Reason == "tone", "screener detects consistent tone");
            var carrier = new ScreenerDetector(Sr, 4);
            carrier.Add(new float[Sr * 4]);
            Check(carrier.Reason == "carrier", "screener detects quiet carrier");
            var speech = new ScreenerDetector(Sr, 4);
            speech.Add(SpeechLike(2));
            speech.Add(Noise(4, 0.5));
            Check(speech.Reason == null, "screener protects speech-like audio for the lock");
            var weak = new ScreenerDetector(Sr, 4);
            var weakSpeech = SpeechLike(4);
            var weakNoise = Noise(4, 0.03, 9);
            for (int i = 0; i < weakSpeech.Length; i++) weakSpeech[i] = weakSpeech[i] * 0.2f + weakNoise[i];
            weak.Add(weakSpeech);
            Check(weak.Reason == null, "screener protects weak modulated speech in noise");
            var veryWeak = new ScreenerDetector(Sr, 4);
            veryWeak.Add(SpeechLike(4).Select(sample => sample * 0.0001f).ToArray());
            Check(veryWeak.Reason == null, "very weak modulated audio is not treated as silence");
            var mixed = new ScreenerDetector(Sr, 4);
            mixed.Add(Tone(1000, 2));
            mixed.Add(Noise(2, 0.5));
            Check(mixed.Reason == null, "screener protects mixed non-voice classifications");
            var partial = new ScreenerDetector(Sr, 4);
            partial.Add(Tone(1000, 4));
            partial.Add(SpeechLike(0.1));
            Check(partial.Reason == null, "unexamined partial window defers a screening decision");
            var interrupted = new ScreenerDetector(Sr, 4);
            interrupted.Add(Tone(1000, 2));
            interrupted.Invalidate();
            interrupted.Add(Tone(1000, 4));
            Check(interrupted.Reason == null, "invalidated screening remains protected");
        }

    private static void ScreenerPipelineChecks()
        {
            string dir = Path.Combine(Path.GetTempPath(), "RandySDR-screen-" + Guid.NewGuid());
            Directory.CreateDirectory(dir);
            try
            {
                var store = new RobotStore(Path.Combine(dir, "robot.db"));
                var config = new RobotConfig { ClipFolder = dir, MinFreeGb = 0, Transcribe = true, LockoutMode = AutoLockoutMode.Auto };
                int calls = 0;
                Func<string, CancellationToken, Task<string>> transcribe = (_, _) =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromResult("reviewed speech");
                };
                var constructor = typeof(RobotController).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                    new[] { typeof(RobotConfig), typeof(RobotStore), typeof(Func<double>), typeof(Func<string, CancellationToken, Task<string>>) }, null)!;
                using var controller = (RobotController)constructor.Invoke(new object[] { config, store, (Func<double>)(() => 25_000), transcribe });
                Check(!controller.ScreenerEnabled, "screener starts disabled");
                var rec = controller.Recorder;
                var completed = new System.Collections.Concurrent.ConcurrentBag<long>();
                rec.ClipCompleted += clip => completed.Add(clip.Info.LockId);
                rec.Begin(new ClipInfo(301, 146_520_000, "NFM", 10), 4);
                Feed(rec, Tone(1000, 2), true);
                rec.Drain();
                Check(!rec.TryRejectScreened(out _) && rec.IsRecording,
                    "incomplete screening must not reject the recording");
                Feed(rec, Tone(1000, 2.3), true);
                rec.Drain();
                Check(rec.ScreeningReason == "tone", "recorder publishes screening result");
                var writer = (WavClipWriter)typeof(ClipRecorder).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rec)!;
                string screenedPath = writer.Path;
                Check(File.Exists(screenedPath), "screening has a temporary recording to discard");
                typeof(ClipRecorder).GetField("_audioSubmission", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rec, 1);
                Check(!rec.TryRejectScreened(out _) && rec.IsRecording, "screening waits for an in-flight audio submission");
                typeof(ClipRecorder).GetField("_audioSubmission", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rec, 0);
                Check(rec.TryRejectScreened(out string? reason) && reason == "tone", "a settled screening decision rejects the lock");
                rec.Drain();
                Check(!File.Exists(screenedPath) && !completed.Contains(301),
                    "screened audio is discarded without producing a clip");
                rec.Begin(new ClipInfo(302, 146_520_000, "NFM", 10));
                Feed(rec, Tone(1000, 2), true);
                rec.Drain();
                Check(rec.ScreeningReason == null && rec.ScreeningStatus == null, "next normal lock has no stale screening decision");
                rec.End("released");
                rec.Drain();
                Check(SpinWait.SpinUntil(() => store.RecentClips(10).Any(c => c.LockId == 302 && c.Status == "transcribed"),
                    TimeSpan.FromSeconds(10)) && calls == 1 && !store.RecentClips(10).Any(c => c.LockId == 301),
                    "only the following normal clip is indexed and transcribed");
                rec.Begin(new ClipInfo(305, 146_520_000, "NFM", 10), 4);
                Feed(rec, Tone(1000, 2), true);
                Feed(rec, Tone(1000, 2.3), false);
                rec.Drain();
                Check(rec.ScreeningReason == "tone", "screener handles intermittent closed squelch");
                Check(rec.TryRejectScreened(out _), "intermittent-squelch tone is rejected");
                rec.Drain();
                rec.Begin(new ClipInfo(306, 146_520_000, "NFM", 10), 4);
                Feed(rec, SpeechLike(2), false);
                Feed(rec, Tone(1000, 4), true);
                rec.Drain();
                Check(rec.ScreeningReason == null, "closed-squelch speech protects the lock");
                rec.End("released");
                rec.Drain();
                rec.Begin(new ClipInfo(303, 146_520_000, "NFM", 10), 4);
                Feed(rec, Tone(1000, 4.3), true);
                rec.Drain();
                typeof(ClipRecorder).GetField("_dropped", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(rec, rec.DroppedBlocks + 1);
                Check(rec.ScreeningReason == null, "dropped audio disables screening for the lock");
                Check(!rec.TryRejectScreened(out _) && rec.IsRecording, "dropped audio prevents rejection");
                rec.End("released");
                rec.Drain();
                const double screenedHz = 152_000_000;
                long screenedKey = LockoutPolicy.ChannelKey(screenedHz, 25_000);
                for (int i = 0; i < 3; i++)
                {
                    long lockId = 310 + i;
                    rec.Begin(new ClipInfo(lockId, screenedHz, "NFM", 10), 4);
                    Feed(rec, Tone(1000, 4.3), true);
                    rec.Drain();
                    Check(rec.ScreeningReason == "tone", "repeated tone reaches a screening decision");
                    Check(rec.TryRejectScreened(out _), "repeated tone is rejected");
                    rec.Drain();
                    Check(!completed.Contains(lockId) && !store.RecentClips(20).Any(c => c.LockId == lockId),
                        "screened clips are not indexed or queued");
                }
                Check(!store.HasOpenLockout(screenedKey)
                    && !store.History(screenedKey, DateTime.UtcNow.AddMinutes(-5)).Any(),
                    "screened no-speech clips do not become automatic lockout evidence");
                rec.Begin(new ClipInfo(319, screenedHz, "NFM", 10), 4);
                Feed(rec, Tone(1000, 4.3), true);
                rec.Drain();
                Check(rec.ScreeningReason == "tone", "retune interruption test has a pending screening decision");
                rec.PrepareTune(screenedHz);
                rec.CompleteTune(screenedHz);
                Feed(rec, Tone(1000, 2), true);
                rec.Drain();
                Check(rec.ScreeningReason == null && !rec.TryRejectScreened(out _)
                    && rec.ScreeningStatus == "continuing: receiver retuned",
                    "retuning during a lock prevents incomplete audio from being screened out");
                rec.End("released");
                rec.Drain();
                rec.Begin(new ClipInfo(320, screenedHz, "NFM", 10), 4);
                Feed(rec, Tone(1000, 4.3), true);
                rec.Drain();
                writer = (WavClipWriter)typeof(ClipRecorder).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rec)!;
                using (var locked = new FileStream(writer.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    Check(rec.TryRejectScreened(out _), "locked screened recording is rejected");
                    rec.Drain();
                    Check(rec.DiscardError?.Contains(writer.Path) == true && !completed.Contains(320),
                        "discard failures report the path without submitting the screened clip");
                }
                rec.Begin(new ClipInfo(321, screenedHz, "NFM", 10));
                rec.Drain();
                Check(rec.DiscardError?.Contains(writer.Path) == true,
                    "a new recording does not hide an earlier discard failure");
                rec.End("released");
                rec.Drain();
                using var limited = new ClipRecorder(() => dir, () => 2, () => 0);
                limited.Begin(new ClipInfo(304, 146_520_000, "NFM", 10), 4);
                Feed(limited, Tone(1000, 6), true);
                limited.Drain();
                Check(limited.ScreeningReason == null, "clip splitting disables screening for the lock");
                limited.End("released");
                limited.Drain();
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }
    private static void AutoReleaseChecks()
    {
        var buzz = Tone(336, 2);
        Check(SpeechEvidence.IsSpeech(SpeechLike(2), Sr) && !SpeechEvidence.IsSpeech(buzz, Sr)
            && !SpeechEvidence.IsSpeech(Noise(2, 0.3), Sr) && !SpeechEvidence.IsSpeech(new float[Sr * 2], Sr),
            "only moving pitch with changing level counts as speech");
        var rumble = new float[Sr * 2];
        for (int i = 0; i < rumble.Length; i++)
        {
            double t = (double)i / Sr;
            rumble[i] = (float)((0.3 + 0.2 * Math.Sin(2 * Math.PI * 3.5 * t))
                * Math.Sin(2 * Math.PI * 120 * t - 30 / 0.7 * Math.Cos(2 * Math.PI * 0.7 * t)));
        }
        Check(!SpeechEvidence.IsSpeech(rumble, Sr), "a wandering rumble below the voice band is not speech");

        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-release-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var config = new RobotConfig { ClipFolder = dir, MinFreeGb = 0, NoSpeechReleaseSeconds = 6, MaxDwellSeconds = 0 };
            using var controller = new RobotController(config, new RobotStore(Path.Combine(dir, "robot.db")), () => 25_000);
            controller.ScreenerEnabled = true;
            var rec = controller.Recorder;
            rec.Begin(new ClipInfo(401, 446_100_000, "NFM", 10));
            Feed(rec, Tone(336, 6), true);
            rec.Drain();
            Check(controller.AutoReleaseReason == "no-voice" && !rec.HeardSpeech, "a lock without speech is released");
            controller.ScreenerEnabled = false;
            Check(controller.AutoReleaseReason == null, "ScreenerBot off keeps a voiceless lock");
            controller.ScreenerEnabled = true;
            Feed(rec, SpeechLike(2), true);
            Feed(rec, Tone(336, 4), true);
            rec.Drain();
            Check(controller.AutoReleaseReason == null && rec.HeardSpeech, "speech restarts the release timer");
            rec.End("released");
            rec.Drain();
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

        DigitalVoiceChannelChecks();

        using var pipeline = new ReceiverPipeline(2_400_000);
        var settings = new ScanSettings { StartMHz = 100, StopMHz = 100.02, StepKHz = 5, Method = ScanMethod.TuneEachChannel };
        long now = 0;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var constructor = typeof(SignalScanner).GetConstructor(flags, null,
            new[] { typeof(ScanSettings), typeof(Action<uint>), typeof(Func<ReceiverPipeline>), typeof(Func<int>), typeof(Func<long>) }, null)!;
        var scanner = (SignalScanner)constructor.Invoke(new object[]
            { settings, (Action<uint>)(_ => { }), (Func<ReceiverPipeline?>)(() => pipeline), (Func<int>)(() => 2_400_000), (Func<long>)(() => now) });
        Check(scanner.Start(out _), "dwell scanner starts");
        long Wait(Action release)
        {
            typeof(SignalScanner).GetMethod("Lock", flags)!.Invoke(scanner, new object[] { 0, 20d });
            release();
            return ((long[])typeof(SignalScanner).GetField("_retryAfterMs", flags)!.GetValue(scanner)!)[0] - now;
        }
        Check(Wait(scanner.ResumeAfterMaxDwell) == 30_000 && Wait(scanner.ResumeAfterMaxDwell) == 60_000,
            "a carrier that never drops waits longer after each dwell limit");
        Wait(scanner.Resume);
        Check(Wait(scanner.ResumeAfterMaxDwell) == 30_000, "a dropped carrier starts the dwell wait over");
        Wait(scanner.ResumeAfterAutomaticSkip);
        scanner.ForgetSkips(scanner.ChannelHz[0]);
        Check(Wait(scanner.ResumeAfterAutomaticSkip) == 30_000, "hearing speech clears a channel's skip history");
        scanner.Stop();
        Check(scanner.Start(out _, new[] { new ScanRange(ScanSettings.MarineVhfPresetName, 156, 162.4, 25, false) })
            && scanner.ChannelHz.Count == 256 && scanner.ChannelHz[^1] == 162_375_000,
            "the marine preset leaves out the 162.400 weather broadcast");
    }

    private sealed class DmrVoiceDecoder(string voicePath) : IDigitalDecoder
    {
        public bool IsEnabled => true;
        public Task<DigitalDecodeResult?> DecodeAsync(string wavPath, CancellationToken cancellationToken)
        {
            File.WriteAllBytes(voicePath, new byte[44]);
            return Task.FromResult<DigitalDecodeResult?>(new DigitalDecodeResult(DigitalProtocol.DMR, "3", 1, "100",
                false, "voice", DigitalDecodeQuality.Decoded) { VoiceWavPath = voicePath });
        }
    }

    private static void DigitalVoiceChannelChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RandySDR-dmr-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var config = new RobotConfig { ClipFolder = dir, MinFreeGb = 0, RecordClips = true, NoSpeechReleaseSeconds = 6, MaxDwellSeconds = 0 };
            using var pipeline = new ReceiverPipeline(2_400_000);
            var constructor = typeof(RobotController).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(RobotConfig), typeof(RobotStore), typeof(Func<double>),
                    typeof(Func<string, CancellationToken, Task<string>>), typeof(IDigitalDecoder) }, null)!;
            using var controller = (RobotController)constructor.Invoke(new object?[]
                { config, new RobotStore(Path.Combine(dir, "robot.db")), (Func<double>)(() => 25_000),
                    null, new DmrVoiceDecoder(Path.Combine(dir, "voice.wav")) });
            controller.ScreenerEnabled = true;
            controller.AttachPipeline(pipeline);
            var rec = controller.Recorder;
            void LockAndFeed()
            {
                typeof(RobotController).GetMethod("OnSignalLocked", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!.Invoke(controller, new object[] { 461_500_000d, 20d });
                Feed(rec, Tone(1000, 8), true);
                rec.Drain();
            }
            LockAndFeed();
            rec.End("early-skip");
            double hz = 0;
            Check(SpinWait.SpinUntil(() => controller.TryTakeDigitalVoiceChannel(out hz), TimeSpan.FromSeconds(10))
                && hz == 461_500_000, "decoded digital voice reports its channel to the scanner");
            LockAndFeed();
            Check(controller.AutoReleaseReason != "no-voice", "a known digital voice channel is not dropped for lack of speech");
            rec.End("released");
            rec.Drain();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static void SettingsChecks()
    {
        var defaults = new RobotConfig();
        Check(!defaults.SpeechEarlySkip && defaults.SpeechEarlySkipSeconds == 10
            && !defaults.AnalyzeClips && !defaults.Transcribe && !defaults.Classify
            && defaults.DigitalDecoderExecutablePath == "" && defaults.SidecarProfile == SidecarProfile.Custom
            && defaults.DsdFmeExecutablePath == "" && defaults.MultimonNgExecutablePath == ""
            && defaults.DigitalDecoderArguments == "{clipPath}" && defaults.DigitalDecoderTimeoutSeconds == 30,
            "screening, triage, transcription and classification are opt-in");
        Check(!new SidecarDecoderClient(() => defaults).IsEnabled
            && RobotConfig.ValidateDigitalDecoderSettings("", SidecarProfile.Custom, "", 0) == null
            && RobotConfig.ValidateDigitalDecoderSettings(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()),
                SidecarProfile.Custom, "{clipPath}", 30) != null,
            "decoder remains disabled by default and configured executable paths are validated");
        var original = new RobotConfig { SpeechEarlySkip = true, SpeechEarlySkipSeconds = 16, TriageMinSpeechRatio = 0.4,
            AnalyzeClips = true, PreRollSeconds = 2, ConfirmationSeconds = 0.4, HangSeconds = 1.5,
            WhisperShortClipFillerPhrases = new[] { "custom filler" }, WhisperFillerMaxSeconds = 2.5,
            DigitalDecoderExecutablePath = "decoder.exe", SidecarProfile = SidecarProfile.DsdFme,
            DsdFmeExecutablePath = "dsd-fme.exe", MultimonNgExecutablePath = "multimon-ng.exe",
            DigitalDecoderArguments = SidecarDecoderClient.GetPresetArguments(SidecarProfile.DsdFme),
            DigitalDecoderTimeoutSeconds = 45, DigitalDecoderMinConfidence = 0.74 };
        var json = System.Text.Json.JsonSerializer.Serialize(original);
        var restored = System.Text.Json.JsonSerializer.Deserialize<RobotConfig>(json);
        Check(restored is { SpeechEarlySkip: true, SpeechEarlySkipSeconds: 16, TriageMinSpeechRatio: 0.4,
            AnalyzeClips: true, PreRollSeconds: 2, ConfirmationSeconds: 0.4, HangSeconds: 1.5,
            WhisperFillerMaxSeconds: 2.5, DigitalDecoderExecutablePath: "decoder.exe",
            DsdFmeExecutablePath: "dsd-fme.exe", MultimonNgExecutablePath: "multimon-ng.exe",
            SidecarProfile: SidecarProfile.DsdFme,
            DigitalDecoderArguments: "-i \"{clipPath}\" -o - -s {sampleRate} -w \"{voicePath}\"",
            DigitalDecoderTimeoutSeconds: 45, DigitalDecoderMinConfidence: 0.74 }
            && restored.WhisperShortClipFillerPhrases.SequenceEqual(new[] { "custom filler" }),
            "new settings round trip");
    }

    private static void OllamaTimeoutChecks()
    {
        using var client = new OllamaClient(() => new RobotConfig(), new TimeoutThenSuccessHandler());
        bool timedOut = false;
        try { client.ClassifyAsync("hello", 146, "NFM", CancellationToken.None).GetAwaiter().GetResult(); }
        catch (TimeoutException) { timedOut = true; }
        Check(timedOut, "request timeout distinguished from shutdown cancellation");
        var result = client.ClassifyAsync("hello", 146, "NFM", CancellationToken.None).GetAwaiter().GetResult();
        Check(result?.Summary == "test", "Ollama accepts later request after timeout");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool cancelledCorrectly = false;
        try { client.ClassifyAsync("hello", 146, "NFM", cancelled.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { cancelledCorrectly = true; }
        Check(cancelledCorrectly, "shutdown cancellation preserved");
    }

    private static void ClipDetailsChecks()
    {
        string transcript = new string('a', 40000) + " end";
        string summary = "A complete summary";
        var clip = new ClipRow(1, "test.wav", DateTime.UtcNow, 146_520_000, "NFM", 1, 1, 12,
            "VOICE", 4, transcript, "amateur", 0, summary, 0.8, false, false, false, "classified",
            null, null, null, null, null, null);
        using var form = new ClipDetailsForm(clip);
        form.CreateControl();
        var transcriptBox = (TextBox)form.Controls.Find("clipTranscript", true).Single();
        var summaryBox = (TextBox)form.Controls.Find("clipSummary", true).Single();
        using var flaggedForm = new ClipDetailsForm(clip with { Transcript = "", RejectedTranscript = "*train noise*" });
        Check(flaggedForm.Controls.Find("clipTranscript", true).Single().Text == "*train noise*",
            "clip details show the rejected transcript for review");
        _ = transcriptBox.Handle;
        _ = summaryBox.Handle;
        Check(transcriptBox.Text == transcript && transcriptBox.ReadOnly && transcriptBox.Multiline && transcriptBox.ScrollBars == ScrollBars.Vertical,
            "clip details preserve the entire long transcript in a scrollable read-only field");
        Check(summaryBox.Text == summary && summaryBox.ReadOnly, "clip details show selectable summary");
        using var emptyForm = new ClipDetailsForm(clip with { Transcript = "", Status = "ai-failed" });
        var emptyTranscript = (TextBox)emptyForm.Controls.Find("clipTranscript", true).Single();
        Check(emptyTranscript.Text == "", "missing transcript is not replaced with status text");
    }
}
