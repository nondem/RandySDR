
<img width="1701" height="907" alt="image" src="https://github.com/user-attachments/assets/9a690fe0-3fb7-4b64-8415-2b7ef34dcfe2" />


# RandySDR
An RTL-SDR receiver for SDR Blog V4 hardware with scanning, spectrum analysis, AI-powered transcription/classification, and multiple demod modes. Built on .NET 10 and NAudio.

## Quick start
- Clone and then run `.\RunApp.ps1` to build and launch.
- The app opens the first detected RTL‑SDR on startup. Set an FM broadcast frequency and choose Wide FM. Press **Start**, then **Unmute** and raise the volume gradually (startup volume is 1%).

## Key features
**Scanning with squelch lock**  
The app can scan a band for signals above a threshold. When "Link squelch to detection threshold" is enabled, the in‑channel audio squelch follows the noise floor plus the scan threshold plus a small offset you set. This keeps the squelch behavior consistent across the band and makes scanning quieter. Run one scan to learn the current noise floor; until then, linked squelch shows "linked (scan to learn)".

In **Band presets**, check one or more bands. The scanner visits them in preset-list order, retaining each band's channel grid, exclusions and automatic mode. Overlapping presets are scanned separately. The displayed start, stop and step belong to the first checked band; editing them clears the selections and creates one custom range. Selections can be changed during a scan and are saved on exit.

Between selected bands, the scanner mutes audio, retunes and waits at least one second and for fresh samples. Linked squelch discards the previous band's calibration and learns again from a quiet hop; if no quiet hop is available, the manual squelch remains in effect until one is found. The automatic detection threshold is learned separately for each band.

The **CB extended 225 channels** preset scans five 45-channel banks from 26.065 to 28.305 MHz, including the five Alpha slots in each bank. The scan status, graph hover and detection log identify channels with LL, L, no suffix, H or HH. With auto-select mode enabled, the preset chooses AM, LSB or USB for each channel; disable it to keep a manually selected mode. Existing saved 40-channel CB settings migrate to the expanded preset.

The extended banks and Alpha frequencies are a receive scan plan, not an assertion that they are authorized U.S. CB channels. Frequencies outside the standard 40 may belong to other services, including amateur radio; transmitting requires compliance with applicable local regulations and licensing.

"Stay until signal drops" holds the channel until the signal has been absent for the configured hold time; it does not impose a 15-second limit. Use fixed-time hold or Resume to leave a continuous carrier. Optional robot early-skip settings can also resume scanning early. Automatically skipped channels are revisited after 30 seconds; nearby points on fine grids are briefly skipped too. A stalled stream is reset and retuned up to three times; after that the app restarts the receiver and resumes the scan, retrying with increasing delays (up to five minutes) until you press Stop or start something else. The PC is kept from idle-sleeping while scanning.

When **Log detections** is enabled, detections are appended and flushed to a per-session CSV in `%AppData%\RandySDR\scan-logs` (or the configured layout directory). The on-screen log is limited to the latest 500 rows; **Save CSV...** exports the complete current session, while **Clear view** only clears the rows on screen. Session CSVs remain on disk until you remove them.

**Scan Robot with AI transcription and classification**  
The Scan Robot records pre-squelch audio for each lock, including closed-squelch portions and short clips, and splits recordings at the configured maximum length. This can increase disk and AI use; normal retention and free-space limits still apply. The robot shows a separate status and heuristic audio class for each retained clip (Voice, Carrier, Tone, Noise, or Uncertain). When **Transcribe** is enabled, retained incoming clips are queued for Whisper speech-to-text using `Whisper.net` with CUDA acceleration. The database-backed backlog survives restarts; failed or unavailable audio is retried with increasing delays (two to fifteen minutes). **Re-run AI** retries a clip immediately. A `no-speech` result means Whisper detected no intelligible speech, not that speech was absent from the audio. When transcription is disabled, triage-only clips show their heuristic class (`non-voice`, `inconclusive`, etc.).

For narrow FM clips, the **Clues** column shows what the raw audio reveals: **Noise only** (no signal in the hiss; skipped, and **Re-run AI** overrides it), **Brief signal**, a CTCSS tone such as `CTCSS 94.8 Hz`, or a symbol rate such as `Digital ~4800 baud`. The tone and symbol rate are hints, not decodes. Clips recorded before this feature get clues when re-run.

The Scan Robot card shows recent clips; automatic lockouts are on the left **Lockouts** tab. Select multiple clips with Ctrl or Shift, or check their **Mark** boxes, then use **Delete selected** or **Delete marked**. **Delete all clips** includes the entire log, including clips not shown, starred clips and queued clips. Deletion requires confirmation and removes each clip's WAV file; its database history and transcript remain for lockout decisions. Clips added while the confirmation is open or afterward are not included. **Delete junk** applies only to the 100 visible unstarred carrier/tone/noise clips without transcripts or pending/failed AI. A file that cannot be removed remains in the list for retry.

When **Classify** is enabled (requires Ollama server running locally), transcripts are sent to a local LLM for semantic classification. The classifier outputs: category (law enforcement, aviation, marine, amateur radio, etc.), urgency level (0-3), a one-sentence summary, confidence score, and keywords. Classification results appear in clip details and the clip list.

**ScreenerBot (robot scan mode, on by default)**  
For wide, noisy ranges, leave **ScreenerBot (next lock)** checked on the Scan Robot card and start a robot scan with **Record signals** enabled. Normal scans and robot scans with ScreenerBot unchecked are unchanged. During each lock, the recorder screens pre-squelch audio on its worker thread using heuristic signal analysis; the separate **ScreenerBot settings** control sets the minimum screening time (four seconds by default). Mode and settings changes take effect at the next lock. Existing squelch, hold and early-skip settings still apply.

When consecutive 2-second windows show consistent static, carrier, or tone evidence, ScreenerBot discards the temporary recording and resumes scanning. Rejected audio is not added to the clip list, analyzed, transcribed or used for automatic lockouts. If deletion fails, the robot status shows the path and error; the file may need manual removal. Previously retained filtered clips are not changed and remain available for review or reprocessing.

ScreenerBot also keeps one channel from hogging the receiver. These releases keep the recording for transcription or decoding:

- **No speech for 30 seconds:** dead carriers, hum, buzzes, control channels and data are left. Each window with identifiable speech restarts the timer. Repeat offenders wait 30 seconds, then 1, 2, 4 and up to 8 minutes before they are tried again.
- **Held for 3 minutes:** even with speech, the scanner takes a 30-second break. The break grows (up to 4 minutes) only if the carrier never drops, as with a continuous broadcast. Lock out a continuous broadcast if you don't want it at all; the Marine VHF preset already leaves out 162.400 MHz NOAA weather.

Change these with `NoSpeechReleaseSeconds` and `MaxDwellSeconds` in `%AppData%\RandySDR\robot-config.json` while the app is closed; `0` disables either one. Digital voice sounds like noise, so a new digital channel is first captured for 30 seconds. Once the decoder pulls clear voice from it, its cooldown ends and the 30-second rule no longer applies to it until the app restarts; the 3-minute limit still does.

Screening is heuristic: speech-like audio, digital signals, or transmissions that begin after noise can be missed. Speech-like or uncertain audio, dropped recorder blocks, or reaching the maximum clip length prevent screening out that lock. Audio before detection/retune or after the scanner resumes cannot be recovered, and normal retention settings still apply. Squelch-based early skip also checks at least six seconds of closed-squelch audio for possible speech. The watchdog cannot necessarily unblock a hung USB read. These heuristics have not been validated against every radio environment; disable automatic skips when missing a transmission is unacceptable.

## Build and run
- Prerequisites: .NET 10 SDK installed, a RTL‑SDR dongle with `rtl-sdr.dll` in the system path or copied into the output folder (RTL‑SDR Blog V4 recommended).
- For AI features: Ollama server running locally (`ollama serve`) with a model like `qwen3.5:35b-a3b-q4_K_M`, and optionally CUDA-capable GPU for Whisper acceleration.
- From the repository root:
  ```powershell
  dotnet build RandySDR/RandySDR.csproj
  .\RunApp.ps1
  ```
  `RunApp.ps1` builds and launches the app in one step.

## AI features setup
**Whisper transcription**: The first time you enable transcription, the app downloads the Whisper model (`LargeV3Turbo` by default) to `%AppData%\RandySDR\models\`. CUDA acceleration is automatically used when available.

**Ollama classification**: Start `ollama serve` before enabling classification. Default model is `qwen3.5:35b-a3b-q4_K_M` at `http://localhost:11434`. Configure URL, model name, timeout, and other parameters in **Robot Settings**. The classifier uses JSON-schema constrained responses for reliable parsing.

## UI layout notes
- Choose **Scan** or **Manual** in the top bar. Scan opens on the Radio tab; the Scan tab holds Scan Manager beside Detection and Behaviour (stacked in narrow windows), and the Lockouts tab shows manual and robot lockouts together, with their count in the tab title. The detection log and robot are beside them. Manual shows the frequency tape and radio, demodulation, gain, squelch and audio controls. Switching to Manual stops an active scan and detaches the robot recorder; previously queued clip processing can continue.
- Drag the splitter between the spectrum and other controls to adjust each mode independently. **Reset Layout** resets only the current mode. Splitter distances are saved automatically in `%AppData%\RandySDR\dashboard-layout.json`; older freeform card positions are not imported.
- The spectrum appears below the other tiles in Scan and above them in Manual, including its idle display. Saved spectrum heights are bounded to 260–400 logical pixels; reset restores 280.
- In Manual mode, choose a highlighted step button: **1 MHz**, **100 kHz**, **25 kHz**, **12.5 kHz**, **5 kHz**, **1 kHz** or **100 Hz**. Drag the ruler to scroll frequency, or wheel over it to tune. Shift uses one tenth of the step; Ctrl uses ten times the step. The tuning needle and step hint show how to interact; tick labels adapt their spacing to remain readable. The digit selector below the ruler remains the primary frequency readout.
- Click the spectrum or waterfall to tune. **Auto-Step** snaps normal left-clicks to the selected band's channel raster (or a recognized band, with the tape step as a fallback). **Shift+left-click** and **right-click** tune the nearest FFT bin's exact Hz without snapping. **Center on click** is off by default: the frequency marker moves while the viewport stays fixed. Enable it to center on the tuned frequency; tape/digit tuning centers normally. Spectrum clicks do not tune in Scan mode.
- The workspace and individual regions scroll when needed so controls remain reachable on smaller windows.
- Frequency digits use Consolas on a dark background. The status bar shows connection state and retune progress during scans.
- **Robot Settings** dialog (toolbar button) configures Ollama, Whisper, recording, retention, early skip, and triage thresholds.
- The workspace toolbar reports device opening, opened, started, stopped and closed states, plus normal or robot scanning. A channel lock shows **LOCK** and its frequency in red, retaining the scan mode; resuming or stopping clears the red indicator. Detailed status messages remain in the bottom status bar.

Layout regression checks: `dotnet run --project Tests\PanelResizeChecks\PanelResizeChecks.csproj -- --preset-layout-only`. These check mode switching, control geometry, scanner shutdown and splitter persistence.

Manual tuning checks: `dotnet run --project Tests\PanelResizeChecks\PanelResizeChecks.csproj -- --manual-tuning-only`.

## Troubleshooting
- If audio is silent even when unmuted with squelch off, stop and restart reception. Each start restores the application's WinMM output channel gain to unity; mute and volume remain controlled in software. This repairs inherited zero channel levels that can silence output even when Windows' session volume reads 100%. Windows master volume and session mute are not changed.
- If signals are weak or lost in the noise floor, ensure "Manual tuner gain" is on and set to a high value; baseband AGC should be enabled (`rtlsdr_set_agc_mode`).  
- If audio clips or glitches after a few seconds, retune once (set a new frequency and press Enter) to flush internal queues.
- For airband garble on wideband AM stations, switch demod mode to AM or use Wide FM with de‑emphasis enabled. Ensure the antenna is positioned correctly and the station's channel width matches your scan method.
- If Ollama classification fails: verify `ollama serve` is running, check the URL in Robot Settings, ensure the model is pulled (`ollama pull qwen3.5:35b-a3b-q4_K_M`), and review the clip status for timeout or connection errors.
- If Whisper downloads fail: check internet connectivity, disk space in `%AppData%\RandySDR\`, and try manually downloading the model file.

Audio regression checks (Windows with an available audio output): `dotnet run --project Tests\AudioChecks\AudioChecks.csproj`. These reproduce inherited zero channel gain and verify startup/restart recovery without bypassing software mute or volume.

## Tech stack
- Runtime: .NET 10 (net10.0-windows)
- Core libraries: NAudio, `rtl-sdr` via C++ interop (`rtl-sdr.dll`)
- AI/ML: `Whisper.net` with CUDA support for speech-to-text, Ollama API for LLM classification
- Database: SQLite for clip metadata and transcripts
- Architecture: separate modules for SDR (`Sdr/`), DSP (`Dsp/`), Audio (`Audio/`), UI (`UI/`), scanning (`Scan/`), and AI (`Robot/`).

## License and credits
RTL‑SDR Blog V4 dongle with official `rtl-sdr.dll`. Uses NAudio for audio playback. Whisper.net for speech recognition. CardGroupBox and style tweaks provide the card-based dark theme.
