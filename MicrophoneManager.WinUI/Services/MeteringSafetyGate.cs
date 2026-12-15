namespace MicrophoneManager.WinUI.Services;

internal sealed class MeteringSafetyGate(
    Action start, Action stop, Func<bool> isDisplayOff, Action<Exception> reportError) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Func<bool>> _owners = new();
    private bool _locked;
    private bool _suspended;
    private bool _displayOff;
    private bool _running;
    private bool _disposed;

    public void Acquire(Guid owner, Func<bool> isForeground)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _owners[owner] = isForeground;
            try { Reconcile(); }
            catch { _owners.Remove(owner); throw; }
        }
    }

    public void Release(Guid owner)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _owners.Remove(owner);
            Reconcile();
        }
    }

    public void SetLocked(bool value) => SetState(ref _locked, value);
    public void SetSuspended(bool value) => SetState(ref _suspended, value);
    public void SetDisplayOff(bool value) => SetState(ref _displayOff, value);

    public void Refresh(Action refresh)
    {
        lock (_gate)
        {
            if (_disposed) return;
            Reconcile();
            if (_running) refresh();
        }
    }

    private void SetState(ref bool field, bool value)
    {
        lock (_gate)
        {
            if (_disposed) return;
            field = value;
            try { Reconcile(); }
            catch (Exception ex) { reportError(ex); }
        }
    }

    private void Reconcile()
    {
        bool eligible;
        try
        {
            eligible = !_locked && !_suspended && !_displayOff &&
                       _owners.Values.Any(foreground => foreground()) && !isDisplayOff();
        }
        catch
        {
            if (_running)
            {
                _running = false;
                stop();
            }
            throw;
        }
        if (eligible == _running) return;
        if (eligible)
        {
            start();
            _running = true;
        }
        else
        {
            _running = false;
            stop();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _owners.Clear();
            if (_running)
            {
                _running = false;
                stop();
            }
        }
    }
}
