// Form1 - unattended operation: keeps the PC awake while scanning and restarts a failed receiver.
using System.Runtime.InteropServices;

namespace RandySDR
{
    public partial class Form1
    {
        private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001;

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);

        private System.Windows.Forms.Timer? _recoveryTimer;
        private Func<List<DeviceInfo>> _listDevices = RtlSdrWrapper.GetConnectedDevices;
        private bool _keepingAwake, _recovering, _recoveryRunning, _recoverRobotScan;
        private int _recoveryAttempt, _recoverySession, _recoveryGain;
        private long _lastRecoveryTick;

        /// <summary>Blocks idle sleep (not display-off). Must be called on the UI thread.</summary>
        private void KeepSystemAwake(bool on)
        {
            _keepingAwake = on;
            SetThreadExecutionState(on ? EsContinuous | EsSystemRequired : EsContinuous);
        }

        private void BeginReceiverRecovery(bool robotScan)
        {
            // A receiver that fails again soon after "recovering" keeps backing off.
            if (Environment.TickCount64 - _lastRecoveryTick > 600_000) _recoveryAttempt = 0;
            _recovering = true;
            _recoverRobotScan = robotScan;
            _recoveryGain = trackTunerGain.Value;
            _recoverySession++;
            KeepSystemAwake(true);
            ScheduleRecovery("Receiver stopped delivering samples.");
        }

        private void CancelReceiverRecovery()
        {
            if (!_recovering) return;
            _recovering = false;
            _recoverySession++;
            _recoveryTimer?.Stop();
            KeepSystemAwake(false);
            _robot?.Logger.LogInfo("Receiver", "Automatic receiver recovery cancelled");
        }

        private void ScheduleRecovery(string reason)
        {
            int seconds = Math.Min(300, 5 << Math.Min(_recoveryAttempt++, 6));
            string message = $"{reason} Restarting receiver in {seconds} s.";
            _robot?.Logger.LogWarn("Receiver", message);
            lblStatus.Text = message;
            lblStatus.ForeColor = Color.Orange;
            if (_recoveryTimer == null)
            {
                _recoveryTimer = new System.Windows.Forms.Timer();
                _recoveryTimer.Tick += async (_, _) => await TryRecoverReceiverAsync();
            }
            _recoveryTimer.Stop();
            _recoveryTimer.Interval = seconds * 1000;
            _recoveryTimer.Start();
        }

        private async Task TryRecoverReceiverAsync()
        {
            if (!_recovering || _recoveryRunning || _deviceOpening) return;
            _recoveryRunning = true;
            _recoveryTimer?.Stop();
            int session = _recoverySession;
            string? error;
            try
            {
                error = await RestartReceiverAsync(session);
                if (IsDisposed || _closeAfterOpen || session != _recoverySession) return;
                error ??= TryStartScan(_recoverRobotScan);
            }
            catch (Exception ex)
            {
                if (IsDisposed || session != _recoverySession) return;
                error = ex.Message;
            }
            finally { _recoveryRunning = false; }

            if (error != null)
            {
                ScheduleRecovery($"Receiver recovery failed: {error}");
                return;
            }
            _recovering = false;
            _lastRecoveryTick = Environment.TickCount64;
            _robot?.Logger.LogInfo("Receiver", "Receiver recovered; scanning resumed");
        }

        private async Task<string?> RestartReceiverAsync(int session)
        {
            timerSignalLevel.Stop();
            _pipeline?.Stop();
            // Closing the device under a blocked native read can crash the process.
            if (_pipeline?.ReaderBlocked == true) return "The USB read is still blocked (reconnect the SDR).";
            if (_pipeline != null || !_sdr.IsTestMode) CloseReceiver();

            var devices = _listDevices();
            int index = cmbDevices.SelectedIndex;
            var previous = index >= 0 && index < _devices.Count ? _devices[index] : null;
            var device = devices.FirstOrDefault(d => d.Serial == previous?.Serial && d.Name == previous?.Name)
                ?? (devices.Count == 1 ? devices[0] : null);
            if (device == null) return "The SDR device was not found.";

            string? error = await OpenDeviceAsync(device);
            if (error != null || IsDisposed || session != _recoverySession) return error;
            // Opening resets the slider to the middle gain; keep the gain that was in use.
            trackTunerGain.Value = Math.Clamp(_recoveryGain, trackTunerGain.Minimum, trackTunerGain.Maximum);
            return TryStartReceiver();
        }
    }
}
