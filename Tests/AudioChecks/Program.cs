using System.Reflection;
using NAudio.Wave;
using RandySDR;

using var previousOutput = new WaveOutEvent();
previousOutput.Init(new BufferedWaveProvider(new WaveFormat(48000, 16, 1)));
float originalGain = previousOutput.Volume;
try
{
    previousOutput.Volume = 0f;
    using var player = new AudioPlayer { Muted = true, Volume = 0.25f };
    player.Start();
    Check(Output(player).Volume > 0.99f, "Start must restore output channel gain inherited at zero.");
    Check(player.Muted && player.Volume == 0.25f, "Restoring output gain must preserve software mute and volume.");

    player.AddSamples(new float[480]);
    Check(player.BufferedBytes == 0, "Muted audio must not be queued.");
    player.Muted = false;
    Check(player.IsPlaying && Output(player).Volume > 0.99f, "Unmute must leave output running at unity gain.");
    player.Muted = true;
    Check(Output(player).Volume > 0.99f, "Software mute must not zero Windows output channel gain.");

    player.Muted = false;
    player.AddSamples(new float[ReceiverPipeline.AudioSampleRate * 5]);
    Check(player.BufferOverruns > 0 && player.BufferedBytes <= ReceiverPipeline.AudioSampleRate * 4,
        "Audio buffer overflow must discard stale audio without throwing or exceeding capacity.");

    player.Muted = true;
    player.Stop();
    previousOutput.Volume = 0f;
    player.Start();
    Check(Output(player).Volume > 0.99f && player.Muted && player.Volume == 0.25f,
        "Restart must restore output gain without losing software mute or volume.");
    Console.WriteLine("Audio checks passed.");
}
finally
{
    previousOutput.Volume = originalGain;
}

static WaveOutEvent Output(AudioPlayer player) =>
    (WaveOutEvent)typeof(AudioPlayer).GetField("_waveOut", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
