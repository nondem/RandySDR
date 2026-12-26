using System.Collections.Concurrent;
using System.Reflection;
using RandySDR;

internal static class RetuneSettlingChecks
{
    public static void Run(Action<bool, string> check)
    {
        var defaults = System.Text.Json.JsonSerializer.Deserialize<ScanSettings>("{}")!;
        var restored = System.Text.Json.JsonSerializer.Deserialize<ScanSettings>(
            System.Text.Json.JsonSerializer.Serialize(new ScanSettings
            {
                SettleMs = 180, PostRetuneDiscardBuffers = 4, PathChangeExtraSettleMs = 250
            }))!;
        check(defaults.SettleMs == 120 && defaults.PostRetuneDiscardBuffers == 3 && defaults.PathChangeExtraSettleMs == 200
            && restored.SettleMs == 180 && restored.PostRetuneDiscardBuffers == 4 && restored.PathChangeExtraSettleMs == 250,
            "legacy scan settings use safe defaults and new settling settings round-trip");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var pipeline = new ReceiverPipeline(2_400_000);
        var buffer = (ThreadSafeBuffer)typeof(ReceiverPipeline).GetField("_usbBuffer", flags)!.GetValue(pipeline)!;
        var queue = (ConcurrentQueue<(byte[] Data, int Generation)>)
            typeof(ThreadSafeBuffer).GetField("_bufferQueue", flags)!.GetValue(buffer)!;
        var generation = typeof(ThreadSafeBuffer).GetField("_generation", flags)!;
        var process = typeof(ReceiverPipeline).GetMethod("ProcessIqBlock", flags)!;
        byte[] iq = new byte[8192];
        new Random(23).NextBytes(iq);
        int taps = 0;
        pipeline.AudioTap = (_, _) => taps++;
        void Process(int gen) => process.Invoke(pipeline, new object[] { iq, gen });
        void Fresh()
        {
            int gen = (int)generation.GetValue(buffer)!;
            int discard = (int)typeof(ReceiverPipeline).GetField("_discardAfterRetune", flags)!.GetValue(pipeline)!;
            for (int i = 0; i <= discard; i++) Process(gen);
        }

        Process(0);
        int before = pipeline.BuffersProcessed, oldTaps = taps;
        queue.Enqueue((iq, 0));
        pipeline.FlushForRetune(true, 3);
        check(queue.IsEmpty && pipeline.LastIqData == null && pipeline.FirstCleanFrameTimestamp == 0,
            "retune drains queued IQ and invalidates the previously published frame");
        Process(0);
        int current = (int)generation.GetValue(buffer)!;
        for (int i = 0; i < 3; i++) Process(current);
        check(pipeline.BuffersProcessed == before && taps == oldTaps && pipeline.LastIqData == null,
            "stale generations and all configured discard buffers bypass DSP and audio taps");
        Process(current);
        check(pipeline.BuffersProcessed == before + 1 && taps == oldTaps + 1
            && pipeline.LastIqData == iq && pipeline.FirstCleanFrameTimestamp > 0,
            "the first post-discard frame is published and timestamped");

        long now = 0;
        var settings = new ScanSettings
        {
            StartMHz = 100, StopMHz = 100.05, StepKHz = 25,
            Method = ScanMethod.TuneEachChannel, SettleMs = 120, PostRetuneDiscardBuffers = 2,
            PathChangeExtraSettleMs = 200, AutoThreshold = false, ThresholdDb = 40
        };
        var constructor = typeof(SignalScanner).GetConstructor(flags, null,
            new[] { typeof(ScanSettings), typeof(Action<uint>), typeof(Func<ReceiverPipeline>), typeof(Func<int>), typeof(Func<long>) }, null)!;
        int tunes = 0, gainChanges = 0;
        var scanner = (SignalScanner)constructor.Invoke(new object[]
        {
            settings, (Action<uint>)(_ => tunes++), (Func<ReceiverPipeline?>)(() => pipeline),
            (Func<int>)(() => 2_400_000), (Func<long>)(() => now)
        });
        scanner.SetKnownFrequency(100_000_000);
        check(scanner.Start(out _), "readiness-based scanner starts");
        double firstHz = scanner.CurrentHz;
        now = 120;
        scanner.Tick();
        check(scanner.IsStartupSettling && scanner.CurrentHz == firstHz,
            "the settle floor alone cannot replace a fresh post-discard frame");
        Fresh();
        now = 121;
        scanner.Tick();
        check(!scanner.IsStartupSettling && scanner.CurrentHz != firstHz && scanner.LastHopToFirstCleanMs is >= 0,
            "a normal hop proceeds as soon as both the floor and a timestamped clean frame are available");

        double nextHz = scanner.CurrentHz;
        Fresh();
        now = 240;
        scanner.Tick();
        check(scanner.CurrentHz == nextHz, "a clean frame cannot bypass the configured minimum settle time");
        now = 241;
        scanner.Tick();
        check(scanner.CurrentHz != nextHz, "an ordinary hop has no path-change delay");
        nextHz = scanner.CurrentHz;
        scanner.ApplyReceivePathChange(() =>
        {
            gainChanges++;
            pipeline.FlushForRetune(true);
            Process((int)generation.GetValue(buffer)!);
            check(pipeline.LastIqData == null, "an inner flush cannot publish samples during a receive-path change");
        });
        Fresh();
        now = 560;
        scanner.Tick();
        check(scanner.CurrentHz == nextHz, "gain changes add the configured delay to the minimum floor");
        now = 561;
        scanner.Tick();
        check(scanner.CurrentHz != nextHz && gainChanges == 1 && tunes >= 3,
            "gain changes settle once and ordinary hops do not reapply gain");
        scanner.Stop();

        settings.StartMHz = 27;
        settings.StopMHz = 27.05;
        now = 0;
        scanner.SetKnownFrequency(29_000_000);
        check(scanner.Start(out _), "V4 HF transition scan starts");
        firstHz = scanner.CurrentHz;
        Fresh();
        now = 319;
        scanner.Tick();
        check(scanner.IsStartupSettling && scanner.CurrentHz == firstHz,
            "a V4 HF boundary crossing waits for the extra path-change delay");
        now = 320;
        scanner.Tick();
        check(!scanner.IsStartupSettling && scanner.CurrentHz != firstHz,
            "a V4 HF boundary crossing proceeds after the configured delay and clean frame");
        scanner.Stop();
    }
}
