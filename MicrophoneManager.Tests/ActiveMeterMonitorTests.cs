using MicrophoneManager.WinUI.Services;
using Xunit;

namespace MicrophoneManager.Tests;

public class ActiveMeterMonitorTests
{
    [Fact]
    public void VisibleConsumersShareOneTimerAndReleaseOwnedSources()
    {
        var clock = new FakeClock();
        var sources = new List<Source>();
        var samples = new List<string>();
        using var monitor = new ActiveMeterMonitor<Source>(
            () =>
            {
                var source = new Source();
                sources.Add(source);
                return new Dictionary<string, Source> { ["mic"] = source };
            },
            (_, source) => { source.ReadCount++; return 0.5; },
            (id, _) => samples.Add(id), clock);

        Assert.Empty(sources);
        monitor.Acquire();
        monitor.Acquire();
        Assert.Single(clock.Timers);
        Assert.Equal(TimeSpan.FromMilliseconds(33), clock.Timers[0].Period);
        clock.Timers[0].Fire();
        Assert.Single(samples);
        monitor.Release();
        Assert.Equal(0, sources[0].DisposeCount);
        monitor.Refresh();
        Assert.Equal(1, sources[0].DisposeCount);
        monitor.Release();
        Assert.Equal(1, sources[1].DisposeCount);
        clock.Timers[0].Fire();
        Assert.Single(samples);
        Assert.Equal(0, sources[1].ReadCount);
    }

    [Fact]
    public async Task ReleaseWaitsForInFlightReadBeforeDisposingSource()
    {
        var clock = new FakeClock();
        var source = new Source();
        var disposedDuringRead = false;
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        using var monitor = new ActiveMeterMonitor<Source>(
            () => new Dictionary<string, Source> { ["mic"] = source },
            (_, s) =>
            {
                entered.Set();
                finish.Wait();
                disposedDuringRead = s.DisposeCount != 0;
                return 0;
            }, (_, _) => { }, clock);
        monitor.Acquire();
        var sample = Task.Run(() => clock.Timers[0].Fire());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var release = Task.Run(monitor.Release);
        finish.Set();
        await Task.WhenAll(sample, release);
        Assert.False(disposedDuringRead);
        Assert.Equal(1, source.DisposeCount);
    }

    [Fact]
    public void OneTickReadsAllDevices()
    {
        var clock = new FakeClock();
        var first = new Source();
        var second = new Source();
        var received = new Dictionary<string, double>();
        using var monitor = new ActiveMeterMonitor<Source>(
            () => new Dictionary<string, Source> { ["first"] = first, ["second"] = second },
            (id, _) => id == "first" ? 0.25 : 0.75,
            (id, peak) => received[id] = peak, clock);
        monitor.Acquire();
        clock.Timers[0].Fire();
        Assert.Equal(0.25, received["first"]);
        Assert.Equal(0.75, received["second"]);
    }

    [Fact]
    public void FocusSafetyAndDeviceRemovalOwnAndReleaseEveryCapture()
    {
        var clock = new FakeClock();
        var ids = new List<string> { "first", "second" };
        var sources = new List<Source>();
        var received = new List<string>();
        var focused = false;
        using var monitor = new ActiveMeterMonitor<Source>(
            () => ids.ToDictionary(id => id, _ =>
            {
                var source = new Source();
                sources.Add(source);
                return source;
            }),
            (_, _) => 0.5, (id, _) => received.Add(id), clock);
        using var gate = new MeteringSafetyGate(monitor.Acquire, monitor.Release, () => false, _ => { });
        var owner = Guid.NewGuid();
        gate.Acquire(owner, () => focused);
        Assert.Empty(sources);
        gate.Release(owner);
        focused = true;
        gate.Acquire(owner, () => focused);
        Assert.Equal(2, sources.Count);
        clock.Timers[0].Fire();
        Assert.Equal(new[] { "first", "second" }, received);
        ids.Remove("first");
        gate.Refresh(monitor.Refresh);
        Assert.Equal(1, sources[0].DisposeCount);
        Assert.Equal(1, sources[1].DisposeCount);
        Assert.False(monitor.Remove("second", sources[1]));
        gate.SetLocked(true);
        Assert.Equal(1, sources[2].DisposeCount);
        focused = false;
        gate.SetLocked(false);
        Assert.Equal(3, sources.Count);
        gate.Release(owner);
    }

    [Fact]
    public async Task RapidFocusChangesDoNotLeakSources()
    {
        var sources = new List<Source>();
        using var monitor = new ActiveMeterMonitor<Source>(() =>
        {
            var source = new Source();
            sources.Add(source);
            return new Dictionary<string, Source> { ["mic"] = source };
        }, (_, _) => 0, (_, _) => { }, new FakeClock());
        using var gate = new MeteringSafetyGate(monitor.Acquire, monitor.Release, () => false, _ => { });
        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() =>
        {
            var owner = Guid.NewGuid();
            gate.Acquire(owner, () => true);
            gate.Release(owner);
        })));
        Assert.All(sources, source => Assert.Equal(1, source.DisposeCount));
    }

    private sealed class Source : IDisposable
    {
        public int ReadCount { get; set; }
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    private sealed class FakeClock : TimeProvider
    {
        public List<FakeTimer> Timers { get; } = new();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(callback, state, period);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class FakeTimer(TimerCallback callback, object? state, TimeSpan period) : ITimer
    {
        public TimeSpan Period { get; } = period;
        public bool Change(TimeSpan dueTime, TimeSpan newPeriod) => true;
        public void Fire() => callback(state);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
