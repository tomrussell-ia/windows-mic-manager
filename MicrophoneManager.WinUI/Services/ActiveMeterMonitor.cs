namespace MicrophoneManager.WinUI.Services;

internal sealed class ActiveMeterMonitor<T> : IDisposable where T : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<Dictionary<string, T>> _createSources;
    private readonly Func<string, T, double> _read;
    private readonly Action<string, double> _publish;
    private readonly TimeProvider _clock;
    private Dictionary<string, T> _sources = new();
    private ITimer? _timer;
    private int _consumers;
    private int _sampling;
    private bool _disposed;

    public ActiveMeterMonitor(Func<Dictionary<string, T>> createSources, Func<string, T, double> read,
        Action<string, double> publish, TimeProvider? clock = null)
    {
        _createSources = createSources;
        _read = read;
        _publish = publish;
        _clock = clock ?? TimeProvider.System;
    }

    public void Acquire()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (++_consumers != 1) return;
            try
            {
                _sources = _createSources();
                _timer = _clock.CreateTimer(Sample, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(33));
            }
            catch
            {
                _consumers = 0;
                ClearSources();
                throw;
            }
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            if (_consumers == 0) return;
            if (--_consumers != 0) return;
            var timer = _timer;
            _timer = null;
            try { timer?.Dispose(); }
            finally { ClearSources(); }
        }
    }

    public void Refresh()
    {
        lock (_gate)
        {
            if (_disposed || _consumers == 0) return;
            ClearSources();
            _sources = _createSources();
        }
    }

    public bool Remove(string id, T source)
    {
        lock (_gate)
        {
            if (!_sources.TryGetValue(id, out var current) || !ReferenceEquals(current, source)) return false;
            _sources.Remove(id);
            source.Dispose();
            return true;
        }
    }

    private void Sample(object? state)
    {
        if (Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try
        {
            List<KeyValuePair<string, double>> samples;
            lock (_gate)
            {
                if (_disposed || _consumers == 0) return;
                samples = _sources.Select(pair =>
                    new KeyValuePair<string, double>(pair.Key, _read(pair.Key, pair.Value))).ToList();
            }
            foreach (var sample in samples) _publish(sample.Key, sample.Value);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Metering failed: {ex}");
        }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    private void ClearSources()
    {
        var previous = _sources;
        _sources = new();
        DisposeSources(previous);
    }

    private static void DisposeSources(Dictionary<string, T> sources)
    {
        List<Exception>? errors = null;
        foreach (var source in sources.Values)
        {
            try { source.Dispose(); }
            catch (Exception ex) { (errors ??= new()).Add(ex); }
        }
        if (errors != null) throw new AggregateException("Unable to dispose all meter sources.", errors);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _consumers = 0;
            var timer = _timer;
            _timer = null;
            try { timer?.Dispose(); }
            finally { ClearSources(); }
        }
    }
}
