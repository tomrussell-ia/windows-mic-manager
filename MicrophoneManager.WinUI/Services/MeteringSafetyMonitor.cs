using Microsoft.Win32;
using Microsoft.Windows.System.Power;

namespace MicrophoneManager.WinUI.Services;

internal sealed class MeteringSafetyMonitor : IDisposable
{
    private readonly MeteringSafetyGate _gate;
    private bool _disposed;

    public MeteringSafetyMonitor(Action start, Action stop, Action<Exception> reportError)
    {
        _gate = new MeteringSafetyGate(start, stop,
            () => PowerManager.DisplayStatus == DisplayStatus.Off, reportError);
        SystemEvents.SessionSwitch += OnSessionSwitch;
        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            try { PowerManager.DisplayStatusChanged += OnDisplayStatusChanged; }
            catch
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                throw;
            }
        }
        catch
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            throw;
        }
    }

    public void Acquire(Guid owner, Func<bool> isForeground)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _gate.Acquire(owner, isForeground);
    }

    public void Release(Guid owner) => _gate.Release(owner);
    public void Refresh(Action refresh) => _gate.Refresh(refresh);

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) _gate.SetLocked(true);
        else if (e.Reason == SessionSwitchReason.SessionUnlock) _gate.SetLocked(false);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) _gate.SetSuspended(true);
        else if (e.Mode == PowerModes.Resume) _gate.SetSuspended(false);
    }

    private void OnDisplayStatusChanged(object? sender, object e)
    {
        DisplayStatus status;
        try { status = PowerManager.DisplayStatus; }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Unable to read display status: {ex}");
            _gate.SetDisplayOff(true);
            return;
        }
        _gate.SetDisplayOff(status == DisplayStatus.Off);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _gate.Dispose(); }
        finally
        {
            try { PowerManager.DisplayStatusChanged -= OnDisplayStatusChanged; }
            finally
            {
                try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
                finally { SystemEvents.SessionSwitch -= OnSessionSwitch; }
            }
        }
    }
}
