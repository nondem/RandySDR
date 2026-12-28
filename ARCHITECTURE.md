# RandySDR Architecture

WinForms (.NET 10, `net10.0-windows`) RTL-SDR receiver. Hardware: RTL-SDR Blog V4. Native driver: `rtlsdr.dll` + `libusb-1.0.dll` (RTL-SDR Blog build). Audio: NAudio. Single namespace: `RandySDR`.

## Data flow

```
USB --rtlsdr_read_sync--> ThreadSafeBuffer (read thread) --ConcurrentQueue<byte[]>--> ReceiverPipeline DSP thread
      --> FmDemodulator.Demodulate (8-bit I/Q -> float audio) --> AudioPlayer (NAudio)
UI timer (50 ms) --> ReceiverPipeline.LastIqData --> SpectrumAnalyzer (FFT) --> SpectrumDisplay (spectrum + waterfall)
```

## File map

| Folder | File | Purpose |
|---|---|---|
| `Sdr/` | `RtlSdrWrapper.cs` | Device open/close, sample rate, frequency, gain, AGC, bias-T, PPM, offset tuning, direct sampling. `DeviceInfo`, `NativeMethods` live here too. |
| | `NativeRtlSdr.cs` | Raw P/Invoke declarations (`rtlsdr_*`). |
| | `ThreadSafeBuffer.cs` | USB read thread + queue. Does nothing but read and enqueue. |
| | `ReceiverPipeline.cs` | Owns read thread, DSP thread, demodulator, audio player. UI uses only this; failed stream startup stops the audio device. |
| | `PpmCalibrator.cs` | PPM estimation helper. |
| `Dsp/` | `DemodulationMode.cs` | Mode enum (Wide FM, Narrow FM, AM, USB, LSB, Raw, CW). |
| | `FmDemodulator.cs` | All demodulation, decimation, squelch, volume, final clamp to [-1, 1]. |
| | `Filters.cs` | Biquad, FIR/low/high/band-pass, de-emphasis, DC blocker, AGC. |
| | `SpectrumAnalyzer.cs` | FFT -> dB bins with averaging. |
| | `FrequencyDiagnostics.cs` | Offset / signal diagnostics from I/Q. |
| `Audio/` | `AudioPlayer.cs` | `WaveOutEvent` + bounded `BufferedWaveProvider`, test tone. Initializes WinMM channel gain to unity on each start; mute and volume are applied to PCM, not output-device gain. On overflow, stale buffered audio is cleared and counted rather than terminating DSP. |
| `UI/` | `Form1.cs` | Fields, constructor, control init, enable/disable state, shutdown. |
| | `Form1.Device.cs` | Open / Close / Start / Stop handlers. |
| | `Form1.Tuning.cs` | Frequency, sample rate, PPM, tuner BW, offset tuning, scan, direct sampling. |
| | `Form1.Gain.cs` | Tuner/RTL AGC, manual gain, ADC overload (`lblClip`). |
| | `Form1.Audio.cs` | Volume, squelch, de-emphasis, mode, I/Q swap/invert. |
| | `Form1.Spectrum.cs` | Spectrum timer, zoom, range, ref level. |
| | `Form1.Scanner.cs` | Scanner state machine UI, cards, presets, lockouts, CSV export. |
| | `Form1.SquelchLink.cs` | Optional link between audio squelch and scanner detection threshold; noise floor tracking on quiet hops. |
| | `Form1.Layout.cs` | Scan/manual preset layout builder and mode switching. |
| | `Form1.Diagnostics.cs` | Diagnostics report UI. |
| | `Form1.Robot.cs` | Scan robot UI: status, recent clips, lockout suggestions, Re-run AI button. |
| | `Form1.Style.cs` | Card-based dark theme styling, animated glow on active cards. |
| | `Form1.Designer.cs` / `.resx` | Layout (keep handler names in sync). |
| | `CardGroupBox.cs`, `CardResizeGrip.cs` | Custom cards and legacy card resize grip. |
| | `DashboardLayoutStore.cs` | Per-mode splitter distance persistence. |
| | `FrequencyTapeControl.cs` | Double-buffered manual ruler with step buttons, measured tick-label spacing, drag/wheel input and digit selector slot. |
| | `FrequencyTuneEventArgs.cs` | Spectrum tuning request with exact-bin bypass flag. |
| | `PanelLayoutEngine.cs` | Legacy panel layout calculations. |
| | `RadioSectionsLayout.cs` | Measures and lays out compact sections in the Radio card. |
| | `CheckedPresetList.cs` | Multi-check band-preset control and custom-range switching. |
| | `ClipDetailsForm.cs` | Read-only transcript/summary viewer for selected clips. |
| | `RobotSettingsForm.cs` | Settings dialog: Ollama, Whisper, digital decoder, recording, retention, early skip, triage thresholds. |
| | `ScreenerSettingsForm.cs` | ScreenerBot duration setting and correction feedback. |
| | `SpectrumDisplay.cs`, `FrequencySelector.cs`, `SignalMeter.cs`, `ScanGraph.cs` | Custom controls. |
| `Robot/` | `RobotController.cs` | Main automation pipeline orchestrator: scanner events → recorder → analyzer → AI → lockout policy. |
| | `ClipRecorder.cs` | Audio capture from DSP tap, WAV file writing, disk space management. |
| | `WavClipWriter.cs` | Low-level WAV writer with segment management and error handling. |
| | `SpeechSkipDetector.cs` | Experimental speech-based early skip detection (2-second window analysis). |
| | `ScreenerDetector.cs`, `SignalScreen.cs` | Conservative consecutive-window audio evidence used by ScreenerBot before retaining a clip. |
| | `ClipAnalyzer.cs`, `ClipAnalyzerOptions.cs` | VAD-based clip classification: Carrier/Tone/Noise/Voice/Uncertain. Configurable thresholds. |
| | `SignalClassifier.cs` | Lightweight pre-transcription audio classifier using voice, envelope-cadence, and spectral features; suspected bursts/carriers can bypass Whisper. |
| | `IDigitalDecoder.cs`, `SidecarDecoderClient.cs` | Optional protocol decoder contract and CLI adapter; executable is blank/disabled by default. |
| | `LockoutPolicy.cs` | Auto-lockout decision logic: 3-consecutive-junk rule, total junk time limit, 24-hour window. |
| | `RobotStore.cs`, `RobotConfig.cs` | SQLite database access and configuration persistence. |
| | `RobotLogger.cs` | In-memory log ring and persistent log with a 5 MiB active-file limit and three rotated archives. |
| | `WhisperTranscriber.cs` | Speech-to-text using Whisper.net with CUDA support, hallucination filtering, model download/cache. |
| | `OllamaClient.cs` | LLM-based classification using local Ollama server, JSON-schema constrained responses. |
| `Scan/` | `SignalScanner.cs` | Scanner state machine: retune, settle, measure, lock/release signals. |
| | `ScanDetectionLog.cs` | Durable per-session CSV detection history with immediate flushes; the UI retains only a bounded recent view. |
| | `ScanSettings.cs` | Scan configuration: range, step, method, threshold, hold mode, lockouts. |
| | `HopMeasurement.cs` | Per-channel FFT power measurements, noise floor tracking (25th percentile). |
| | `CbChannels.cs` | CB radio channel definitions and presets. |
| | `BandChannelLookup.cs` | Offline US/North American channel and band hints for recorded clips. |
| `Tests/` | `RobotChecks/` | Synthetic audio tests for VAD classification logic. |
| | `AudioChecks/` | Windows output-channel gain recovery and software mute/volume regression checks (requires an audio output). |
| | `PanelLayoutChecks/`, `PanelResizeChecks/` | WinForms interaction and layout validation tests. |
| | `ScanPresetChecks/` | Scanner preset validation tests. |

## Signal scanner (Scan/ + UI/Form1.Scanner.cs)
- `Scan/ScanSettings.cs`: range, step, method, threshold (dB above noise floor), hold mode, lockouts; JSON in `%AppData%\RandySDR\scan-settings.json`.
- `Scan/HopMeasurement.cs`: averaged 4096-FFT power, DC-spike mask, channel power, noise floor (25th percentile).
- `Scan/SignalScanner.cs`: state machine; `Tick()` is called by a UI-thread timer (25 ms). Each retune suspends publication, flushes queued and in-flight I/Q and buffered audio, and discards a configurable number of new I/Q buffers (default three) before DSP, audio taps or spectrum. Measurement requires both a clean post-discard frame and the configured minimum `SettleMs` (default 120 ms). The diagnostics report measures retune-to-first-clean publication, not UI polling latency.
- Startup, resume, replanning and ordinary band handoffs use the same readiness and minimum-time rules. An additional configurable minimum (default 200 ms) applies only when crossing the RTL-SDR Blog V4's approximately 28.8 MHz HF/upconverter boundary or changing gain, AGC or sampling mode. The receiver's current frequency is supplied at scan start; manual gain is not reapplied on hops. A receive-path change during a recording disables automatic screening for the interrupted lock. Buffer duration depends on sample rate, and these defaults have not been validated on live V4 hardware.
- `UI/Form1.Scanner.cs`: scanner cards built in code from TableLayoutPanels, presets, durable per-session detection CSV under `%AppData%\RandySDR\scan-logs` (or the configured layout directory), a 500-row recent UI view, lockout list, auto mode by band, audio muted while hopping (`_scanMuted`, applied in `UpdateDemodulatorSettings`). Save CSV exports the full session; Clear view does not delete the durable history. `UI/ScanGraph.cs` plots strength (dB grid, MHz axis, threshold line).
- Scan Control offers normal and robot scans. Normal scanning bypasses robot audio capture, early skip and robot lockouts while retaining manual scan lockouts and settings; robot scans use the saved robot options. Stop the active scan before choosing the other mode. The receiver's Scan button starts a normal scan or stops whichever scan is active. Previously queued robot analysis can continue independently.
- Squelch-link feature (`Form1.SquelchLink.cs`): optional link between audio squelch and scanner detection threshold. Linked mode uses a quiet scan hop to estimate in-channel noise floor; audio squelch = tracked floor + detection threshold + offset, with minimum separation from floor. Manual squelch remains active until a quiet hop is measured.
- `UI/SignalMeter.cs`: custom control for visual signal strength meter with gradient fill and tick marks.
- `UI/FrequencySelector.cs`: compact grouped GHz/MHz/kHz/Hz display; digit buttons, keyboard arrows and the mouse wheel adjust the corresponding frequency step. Wheel input targets the digit under the pointer without changing focus.
- Device opening/configuration and gain discovery run on a background thread using a private wrapper; the UI reports progress and hands ownership to the receiver only after success. Closing during opening waits asynchronously for the driver call and releases the device before exiting.
- RTL-SDR returns `-2` for an unchanged PPM correction and for unsupported offset tuning on R820T/R828D tuners. These are accepted only when driver readback confirms the requested PPM or disabled offset state; other configuration failures identify the affected settings.
- Scan range and method remain editable during a scan. Valid edits rebuild the channel plan immediately; an invalid range leaves the previous plan running and displays a warning until corrected. Replanning resets sweep and learned-threshold state.
- Band preset checkboxes select one or more ranges in preset-list order; editing the displayed first range switches to a single custom grid. Each range has its own hop plan, channel step, preset mode and threshold learning, while graph channels are sorted by frequency. Band changes retune and use the readiness-based settling above, invalidate linked-squelch calibration, and retain manual mode when auto mode is off. Quiet settled hops relearn squelch; it falls back to the manual setting until then.
- With automatic mode enabled, each named preset selects its documented AM, wide-FM, or narrow-FM mode when selected and at scan start; custom ranges use the first channel at start and the locked frequency thereafter. Unknown custom bands keep the current mode. Preset identities are persisted so overlapping bands retain the preset's mode; manual mode remains unchanged when automatic selection is off (except the existing CB and law-enforcement preset shortcuts).
- The expanded CB preset scans 225 contiguous 10 kHz channels in five labeled 45-channel banks, including Alpha slots. CB channel metadata supplies per-channel AM/LSB/USB modes on selection or lock when automatic mode is enabled, and labels appear in the scan status, graph hover, and detection log/CSV. Legacy saved 40-channel CB settings migrate to this plan. The extended plan does not imply transmit authorization.
- Law enforcement VHF/UHF search presets use narrow FM, 1.25/6.25 kHz grids respectively, and the scanner's minimum 12.5 kHz detection window. The VHF scan plan excludes 162.400–162.550 MHz weather channels with a 50 kHz guard on each side; custom scans and the NOAA preset remain unaffected. Their selection is saved so the VHF airband overlap remains narrow FM when automatic mode is enabled. These broad ranges are not dedicated channel plans, and digital/trunked systems are not decoded.
- `UI/Form1.Layout.cs` owns the Scan and Manual presets, with a horizontal splitter and scrollable docked regions. Scan opens on the shared Radio card, groups Control with Range and Detection with Behaviour, and places the spectrum below the other tiles. The toolbar Spectrum checkbox collapses that entire splitter track in Scan when disabled, assigning its height to the recent clips row; Manual keeps the spectrum above the radio even when acquisition is off. Manual mode stops the scanner, detaches the robot via the existing stop path, and pauses robot UI refresh; queued clip processing can continue. Scan mode resumes robot UI refresh.
- `UI/DashboardLayoutStore.cs` atomically saves only per-mode splitter distances to `%AppData%\RandySDR\dashboard-layout.json`. Version 1 freeform layouts are ignored; old panel files are not imported. Reset affects only the current mode. The window is clamped to the screen working area on load. Designer uses `AutoScaleMode.Dpi` at 144 dpi. Dark theme is set in `Program.cs`.
- Manual tape input synchronizes through `FrequencySelector.Value` and the existing retune handler; equality checks prevent event feedback. Spectrum click requests are handled only in Manual mode, with optional band-raster snapping or exact-bin tuning. Spectrum acquisition center and viewport center are separate: click retunes preserve the viewport unless Center on click is enabled, while ordinary tape/digit tuning recenters. New acquisition centers discard stale peak/waterfall history.
- Scanner is unverified on live hardware; the spectrum timer remains active during scanning to keep the display updated.

## Scan robot (Robot/ + UI/Form1.Robot.cs)

Implements `sdr_voice_communication_automation_system_plan.md` (rev 2). Recording, AI and early skips are opt-in; lockout suggestions default to enabled. Manual lockout, Resume and Stop take precedence.

- **ScreenerBot** is an opt-in next-lock screen for robot scans. It uses `ScreenerDetector` on consecutive 2-second windows and can discard consistent static, carrier, or tone evidence before clip indexing. Speech-like or uncertain evidence, dropped recorder blocks, settings changes, or reaching the maximum clip length prevent screening-out. The separate settings dialog configures the minimum open-audio duration. Manual lockout, Resume and Stop take precedence.

- **ClipRecorder**: Queues pre-squelch audio from `ReceiverPipeline.AudioTap(float[], bool squelchOpen)`, writes mono 16-bit 48 kHz WAVs on its worker, retains closed-squelch audio and short uncertain clips, and splits at the maximum length. A bounded same-frequency pre-roll (default 1 s) is backdated into each clip; it is cleared when tuning changes, so wideband hops tuned elsewhere cannot recover audio from before the lock retune. A 0.25 s confirmation dwell delays file creation; only completely silent short triggers with no lost blocks are discarded. Retune generations prevent an in-flight pre-retune DSP block reaching the new lock.
- Robot scans in Until signal drops mode add a configurable release hang (default 1 s) to the scanner's hold, keeping the tuner on the channel through short gaps. Fixed-time holds and manual Resume/Stop still take precedence. Audio finalization remains on the recorder worker.
- **WavClipWriter**: Low-level WAV writer that handles file I/O, disk space checks, and segment management. Pauses below configured free-space limit or above 90% disk use with retries and status display.
- **SpeechSkipDetector**: Experimental speech-based early skip (enabled in Settings, defaults off). It and ScreenerBot use independent two-second audio variance and periodicity checks, not `ClipAnalyzer`. Uncertain or modulated audio protects the lock; dropped blocks and settings changes also prevent skipping. These heuristics cannot prove that a weak or delayed transmission is absent.
- **ClipAnalyzer**: Optional post-recording, LLM-free triage using energy + spectral-shape VAD (no model files), disabled by default even for existing settings without the new opt-in. Unanalyzed clips are stored as uncertain and retain the voice retention policy. Transcription can be enabled independently.
- Completed clips go to an analysis thread and are stored in SQLite (`RobotStore`, `%AppData%\RandySDR\robot.db` or the layout directory; `Clips` table, `Lockouts`, decision log). Newly screened-out recordings are deleted before clip completion and do not enter analysis or transcription; deletion failures remain visible in robot status. Previously retained screened clips are unchanged. When transcription or digital decoding is enabled, clips first pass through `SignalClassifier`; `DigitalVoice`, `DataBurst`, and `CarrierSpur` always bypass Whisper, including Re-run AI. Digital voice and data-burst clips retain their WAV and are sent to a configured matching decoder on the AI worker. Sidecars are disabled by default; optional dedicated executable paths route `DigitalVoice` to DSD-FME and `DataBurst` to Multimon-NG, with a default/custom profile path as fallback. Arguments use `{clipPath}` substitution and are launched without a shell. `Custom` expects a `DigitalDecodeResult` JSON object on stdout. The `DsdFme` preset is `-i "{clipPath}" -o null -s {sampleRate}` for mono 48/96 kHz WAV input; `{sampleRate}` is resolved from the clip and `-N` is omitted because it enables the interactive terminal. Existing saved default-route argument templates are not changed automatically. `MultimonNg` presets POCSAG, FLEX, AFSK, and DTMF demodulators, validates mono WAV input, and resamples it to 22.05 kHz before launching Multimon-NG. The Recent Clips status shows `WAV saved (no decoder)` for clips without a configured route; settings show the separate not-configured state. Timeout, unsupported-input, no-result, and encrypted outcomes have explicit decode summaries/statuses. Analog voice and uncertain clips continue to `WhisperTranscriber` (Whisper.net + CUDA, model downloaded to `%AppData%\RandySDR\models`) then optionally `OllamaClient` (default `qwen3.5:35b-a3b-q4_K_M` at `http://localhost:11434`). Pending AI work is persisted in clip statuses; failed or missing audio retries on a persisted two-to-fifteen-minute backoff. The analysis queue remains bounded and is drained during normal shutdown.
- Sidecar attempts and preflight skips emit JSON records tagged `SidecarDiagnostic` in the rotating `robot-log.txt` under the clip folder. Records include clip/correlation ID, route, command arguments, clip duration, separately persisted heuristic signal-classifier kind/confidence, WAV metadata, outcome, timeout/kill status and bounded stdout/stderr tails. Output is decoded as UTF-8 when valid, otherwise using the Windows console/OEM code page, and decorative borders are removed. Common credential fields are redacted on a best-effort basis; logs can still contain file paths and decoded RF content, so handle them as sensitive. The clip Inspector shows confidence, duration, the latest in-memory record and the log path; older records remain in the rotating log files until rotated out. Multimon-NG WAV input requires working SoX support.
- Automatic digital decoding requires classifier confidence at or above the configurable minimum (default 0.67); clips with no persisted classifier confidence remain eligible. Low-confidence clips keep their WAV and a skip reason, and Re-run AI explicitly overrides the threshold, including across retries and restarts. The Whisper gate still applies. DSD-FME syncs with CRC errors and no validated frame metadata are reported as partial sync rather than decoded; when errors are present, decoded identifiers are taken only from lines with an explicit CRC-success marker.
- Before Whisper loads its model, near-silent edges are trimmed and audio that is consistently classified as silence, noise, or tone is tagged `no-speech`. New recordings persist their last open-squelch boundary; a closed tail is trimmed only when it is at least two seconds and the audio-only screen finds consistent non-speech. The original WAV remains unchanged. Whisper disables prior-segment context between clips, and segments use the configured no-speech threshold and a text-compression filter. Transcript junk checks combine filler phrases with trimmed duration, voiced ratio and Whisper confidence; repetitive decoder loops are also flagged as junk. These heuristics are conservative, not proof of speech or silence, and have not been validated on live RF.
- Caption-only transcripts and configurable exact filler phrases on short clips are flagged `transcript-junk` rather than sent to Ollama. Configure phrases and maximum clip duration on the Whisper settings page; an empty phrase list disables that part. Flagged text remains visible in clip details, while the accepted transcript is empty. Flagged clips can be manually deleted with Delete junk but use voice retention and are excluded from automatic lockout evidence until corrected; existing accepted transcripts and starred or corrected clips are protected on re-run.
- Automated robot skips cool down the selected frequency and nearby fine-grid points for 30 seconds, without permanently disarming them. Squelch-based skipping requires recent audio, an inactive squelch interval and at least six seconds of closed-squelch audio without speech/uncertainty. A five-second stream watchdog attempts three resets and stops the scan with an error if no DSP buffers arrive.
- **LockoutPolicy**: Evaluates clip history; modes are Off, SuggestOnly (default) and Auto. Multiple segments of one lock count only once toward the three-lock rule. New automatic lockouts expire after two minutes; accepted suggestions retain the existing seven-day expiry. The scanner checks expiry in memory even between database refreshes. A voice, transcribed, or starred clip protects the channel; a transcript, star or correction can restore its existing robot lockouts. Pending or failed AI jobs do not count as junk, and an empty Whisper result does not turn uncertain audio into noise. Audio retention defaults to 30 days voice/uncertain and 3 days carrier/noise (`RobotStore.PurgeAudio`).
- Config: `%AppData%\RandySDR\robot-config.json` (`RobotConfig`). UI: "Scan Robot" card with status, recent clips and lockout suggestions; a 500 ms `_robotTimer` handles early-skip resume and list refresh.
- Recent clips: use Columns to show or hide individual columns or restore all of them. Visibility is saved in `dashboard-layout.json`; hiding columns does not remove clip data. Select a clip and choose View details, double-click a row, or press Enter to open a resizable, read-only view of its full transcript and summary. Text can be selected and copied.
- The Recent clips Inspector button opens a collapsible right-hand pane with selected clip details, recent skip and matching lockout diagnostics, and a Decode / Metadata tab. Optional `SignalKind`, `DecodeSummary`, and signal-classifier kind/confidence clip fields are migrated as nullable SQLite columns; recent clips show protocol, encryption, and decoder summary alongside the signal kind. The Digital decoder settings page selects `Custom`, `DsdFme`, or `MultimonNg`, previews the active routes and argument tokens, validates executable paths, and sets a per-clip timeout; decoder execution stays on the AI worker and never blocks scanner or USB IQ reads.
- Recent clips include one compact Band / Use column. The offline frequency lookup saves a hint with new clips and computes a fallback for older records; `~` marks approximate or band-only matches. These are typical uses, not identification of the transmitting station or authorization.
- The Scan Robot separates recent clips and lockouts into tabs. Clip deletion confirms selected or marked visible rows, or a snapshot of all clips including starred and queued ones, removes each recorded WAV and soft-deletes its database row; metadata remains available to lockout policy. Failed file deletions remain visible for retry. Delete junk excludes starred, transcribed, digital-kind and pending/failed AI clips.
- Settings: the toolbar "Settings..." button opens `UI\RobotSettingsForm.cs` for Ollama, Whisper, digital decoder, recording, retention, early skip and triage thresholds. A changed Whisper model loads on the next transcription, after any in-flight transcription completes. The card displays download/loading status, recording or screened-file deletion failures, dropped audio and clips that could not be indexed; use Re-run AI to retry a retained clip.
- Disk checks happen when a segment opens; recording pauses below the configured free-space limit or above 90% disk use, with retries and status on the card. They do not monitor free space continuously within an open segment.
- Threads: recorder (DSP tap, no I/O on it beyond a queue), analysis thread, AI thread. Dispose the controller before the pipeline.
- Checks: `dotnet run --project Tests\RobotChecks\RobotChecks.csproj` (synthetic audio; the VAD is untested on real RF audio).

## Threading rules

- Never do DSP or audio in the USB read thread. Never touch UI controls from the DSP thread.
- UI thread sets `Demodulator` properties (`Volume`, `Mode`, ...); the DSP thread reads them live.
- `ReceiverPipeline.Stop()` joins the DSP thread before stopping the reader; `Dispose` the pipeline **before** `CloseDevice()`.

## P/Invoke catalog (rtlsdr.dll functions)

The wrapper and native layer call these functions from `rtlsdr.dll`:

| Function | Purpose | Notes |
|---|---|---|
| `rtlsdr_get_device_count()` | Returns number of connected devices | Use before opening. |
| `rtlsdr_get_device_name(index)` | Returns device name string | For enumeration UI. |
| `rtlsdr_open(&dev, index)` | Opens a specific device by index | Returns 0 on success; use `GetDeviceHandle()` to get `IntPtr`. |
| `rtlsdr_close(dev)` | Closes an open device | Called during disposal. |
| `rtlsdr_set_center_frequency(dev, freqHz)` | Sets RF center frequency | In Hz. |
| `rtlsdr_set_sample_rate(dev, rate)` | Sets baseband sample rate | In Hz (e.g., 2.4e6). |
| `rtlsdr_set_tuner_gain(dev, gainTenthsDb)` | Sets manual tuner gain | Requires tuner AGC off. |
| `rtlsdr_set_tuner_agc_mode(dev, enabled)` | Enables/disables tuner auto-gain | Recommended off for V4 to preserve weak signals. |
| `rtlsdr_set_rtl_agc_mode(dev, enabled)` | Enables/disables RTL ADC auto-gain | Recommended on in manual gain mode (per project defaults). |
| `rtlsdr_set_tuner_bandwidth(dev, bwHz)` | Sets RF filter bandwidth | In Hz; affects passband during scanning. |
| `rtlsdr_set_offset_tuning(dev, enabled)` | Enables offset tuning | Helps avoid DC spike by shifting center slightly. |
| `rtlsdr_set_ppm_correction(dev, ppm)` | Clock drift compensation | Set via UI for PPM calibration. |
| `rtlsdr_set_bias_tee(dev, enabled)` | Powers external LNA/antenna via USB | Optional; use with external active antennas. |
| `rtlsdr_set_direct_sampling_mode(dev, mode)` | Selects RF path: off/quadrature/I-only/Q-only | Mode 0 = normal (quadrature), 1 = I, 2 = Q, etc. |
| `rtlsdr_reset_buffer(dev)` | Discards pending buffers after changes | Call after configuration sequence to avoid stale data. |

Note: The actual P/Invoke declarations reside in [`NativeRtlSdr.cs`](D:/00codeLab/RandySDR/RandySDR/Sdr/NativeRtlSdr.cs) and the wrapper's internal [`NativeMethods`](D:/00codeLab/RandySDR/RandySDR/Sdr/RtlSdrWrapper.cs#L271-L316).

## RtlSdrWrapper API reference

Managed wrapper class [`RtlSdrWrapper`](D:/00codeLab/RandySDR/RandySDR/Sdr/RtlSdrWrapper.cs) exposes:

| Method / Property | Purpose | Recommended usage pattern |
|---|---|---|
| `GetConnectedDevices()` | Lists RTL-SDR devices (index, name, serial). | Before opening. |
| `OpenDevice(uint index)` | Opens device at index; applies basic defaults. | After enumeration. |
| `ConfigureReceiveChain(...)` | Full chain init in V4 order: sample rate → sampling mode → frequency → gain/AGC → side settings → reset buffer. | **Preferred** one-shot config for new sessions. |
| `ConfigureTunerForManualGain(sampleRate, freq, gainTenthsDb, rtlAgc, tunerAgc)` | Sets manual gain mode with optional RTL AGC on. | Call after open and before start; useful when only gain/AGC needs tuning. |
| `GetDeviceHandle()` | Returns unsafe handle for the USB read thread. | Used by `ThreadSafeBuffer`. |
| `SetFrequency(hz)`, `SetSampleRate(rate)` | RF and baseband parameters. | While running; triggers DSP recreation if sample rate changes. |
| `SetTunerGain(tenthsDb)`, `SetTunerAgc(bool)`, `SetRtlAgc(bool)` | Tuner and RTL AGC controls. | During runtime to adjust sensitivity. |
| `SetTunerBandwidth(bwHz)`, `SetOffsetTuning(bool)` | RF filter and offset mode. | Adjust passband/DC avoidance on the fly. |
| `SetPpmCorrection(ppm)`, `GetPpmCorrection()` | Clock drift compensation. | Set manually or via calibration helpers. |
| `BiasTeeEnabled` { get/set } | Bias-T power output on/off. | Use with external active antennas. |
| `SetSamplingMode(mode)` | Selects I/Q path mode (0=normal/quadrature, 1=I, 2=Q). | After open and before start; affects signal quality. |
| `GetTunerGains()` | Returns supported gain values in tenths of dB. | Populate UI lists. |
| `Start(Action<byte[]> cb)`, `Stop()` | Legacy callback streaming wrapper. | Present for compatibility; normal app streaming is owned by `ReceiverPipeline` and `ThreadSafeBuffer`. |
| `IsRunning`, `IsTestMode` | State flags. | Check before operations or to show test warnings. |

**Patterns:**
- Use `ConfigureReceiveChain()` for a clean, all-in-one setup sequence when opening a device.
- For quick gain/AGC adjustments, call `ConfigureTunerForManualGain()` before starting streaming.
- After any retune or significant parameter change, always call `ResetBuffer` (done automatically by `ConfigureReceiveChain`).

## RTL-SDR V4 init sequence (order matters)

The recommended order ensures stable behavior on the V4 chip:
1. Open device (`OpenDevice`).
2. Set sample rate.
3. Set sampling mode (normal/quadrature/I-only/Q-only).
4. Set center frequency.
5. Configure tuner AGC and manual gain (or enable RTL AGC).
6. Set PPM, tuner bandwidth, offset tuning, bias-Tee.
7. Reset buffers.
8. Start streaming (`Start`).

Manual tuner gain mode with a high gain (e.g., 49.6 dB) is default; hardware tuner AGC buries weak signals. Use manual gain + RTL AGC.

## LLM agent quick-start patterns

**Adding a demodulation mode:**
```csharp
// 1. Add to DemodulationMode enum (Dsp/DemodulationMode.cs)
// 2. Handle in FmDemodulator.Demodulate (switch on the new mode)
// 3. Add a radio button in the Designer (Form1.Designer.cs), map it in Form1.GetDemodulationMode, enable it in UpdateControlsState
```

**Adding a UI control:**
```csharp
// 1. Add control in Form1.Designer.cs inside the right group box
// 2. Wire its handler in Build*Panel or constructor
// 3. Put the handler in the matching Form1.*.cs partial (e.g., Audio, Gain, Tuning)
// 4. Enable/disable it in UpdateControlsState based on device state
```

**Adding a device setting:**
```csharp
// 1. Add P/Invoke declaration in NativeRtlSdr.cs or NativeMethods
// 2. Wrap with a thin method in RtlSdrWrapper (prefer ConfigureReceiveChain for multi-parameter changes)
// 3. Expose via a handler in Form1.*.cs and wire the control
```

## Build & run

```bash
dotnet build RandySDR/RandySDR.csproj
```
Run with [`RunApp.ps1`](D:/00codeLab/RandySDR/RandySDR/RunApp.ps1) (needs `rtlsdr.dll` and `libusb-1.0.dll` next to the exe).
Run the dependency-free layout checks with `dotnet run --project Tests\PanelLayoutChecks\PanelLayoutChecks.csproj` from the project directory.
Run the WinForms interaction checks with `dotnet run --project Tests\PanelResizeChecks\PanelResizeChecks.csproj`; they require the native RTL-SDR DLLs on the executable search path and use a temporary layout directory.

## Gotchas & diagnostics

- Analyzer WFO1000 is an error: public properties on custom controls need `[DesignerSerializationVisibility(Hidden)]`.
- Source files use CRLF line endings.
- Several controls are created in the Designer and moved or reused by `BuildMainLayout`/`BuildRadioCards`. Keep Designer handler names synchronized with the partial-class handlers.
- Normal SDR streaming is not driven by `RtlSdrWrapper.Start(Action<byte[]>...)`. The running app uses `ReceiverPipeline` plus `ThreadSafeBuffer`.
- `RtlSdrWrapper.IsRunning` reflects only the legacy callback path; UI pipeline state should come from `ReceiverPipeline.IsRunning` and the UI control state.
- `OllamaClient` uses a per-request linked timeout (default configurable) and has a 5-second model-list timeout. Retries and persisted AI backoff are managed by `RobotController`.
- `ClipAnalyzer` analyzes recorded WAV input at its actual WAV sample rate, but fixed 1024-frame DSP assumes the recorder produces 48 kHz mono audio.
- Very short clips (<3 frames) and corrupted WAV files need care: short clips are classified without spectral analysis, and file/I/O failures are reported through the robot worker rather than the UI thread.
- ScreenerBot is a heuristic. It may discard speech-like or uncertain, weak, delayed, or digital transmissions; the settings and status UI expose the opt-in behavior.
- `WhisperTranscriber` hallucination filtering may over-filter legitimate speech containing common phrases.
- The layout store accepts version 2 only; version 1 is intentionally normalized to defaults instead of importing freeform panel positions.
- **RobotController**: Analysis queue max 500 clips; overflow increments `LostAnalysisClips` and is shown on the robot card. A crash before analysis indexes a clip can still leave an unindexed WAV.

## Known ideas & backlog

- Continue validating scan, robot, and ScreenerBot heuristics on live hardware.
- Improve clip-analysis error reporting and test corrupted/variable-sample-rate WAV inputs.
- Add broader DSP unit coverage for demodulation, squelch, and filter behavior.
- Add integration tests that exercise the Ollama and Whisper worker boundaries without network/model downloads.
- **SpeechSkipDetector**: Validate against real RF audio; compare performance vs squelch-based early skip.

## Styling & appearance

CardGroupBox + Form1.Style.cs provide the card-based dark theme with animated glow on active cards and foldable headers.
