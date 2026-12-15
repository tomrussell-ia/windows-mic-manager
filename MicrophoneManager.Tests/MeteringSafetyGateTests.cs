using MicrophoneManager.WinUI.Services;
using NAudio.Wave;
using Xunit;

namespace MicrophoneManager.Tests;

public class MeteringSafetyGateTests
{
    [Fact]
    public void CapturePeakReadsPcmAndFloatSamples()
    {
        Assert.Equal(0.5, WasapiMeterCapture.CalculatePeak(new byte[] { 0x00, 0xc0 }, new WaveFormat(48000, 16, 1)), 5);
        Assert.Equal(0.75, WasapiMeterCapture.CalculatePeak(BitConverter.GetBytes(-0.75f),
            WaveFormat.CreateIeeeFloatWaveFormat(48000, 1)), 5);
        var extensible = new WaveFormatExtensible(48000, 32, 1, true, 32, 0);
        var normalized = WasapiMeterCapture.NormalizeFormat(extensible);
        Assert.Equal(0.75, WasapiMeterCapture.CalculatePeak(BitConverter.GetBytes(-0.75f), normalized), 5);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("display")]
    [InlineData("suspend")]
    public void SafetyTransitionsStopAndResumeOnlyWhenStillFocused(string transition)
    {
        var starts = 0;
        var stops = 0;
        var focused = true;
        using var gate = new MeteringSafetyGate(() => starts++, () => stops++, () => false, _ => { });
        var owner = Guid.NewGuid();
        gate.Acquire(owner, () => focused);
        Action<bool> set = transition switch
        {
            "lock" => gate.SetLocked,
            "display" => gate.SetDisplayOff,
            _ => gate.SetSuspended
        };
        set(true);
        Assert.Equal(1, stops);
        focused = false;
        set(false);
        Assert.Equal(1, starts);
        gate.Release(owner);
        focused = true;
        gate.Acquire(owner, () => focused);
        Assert.Equal(2, starts);
        set(true);
        set(false);
        Assert.Equal(3, starts);
        gate.Release(owner);
        Assert.Equal(3, stops);
    }

    [Fact]
    public async Task LockRacingWithStartStopsCapture()
    {
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var running = false;
        using var gate = new MeteringSafetyGate(() =>
        {
            entered.Set();
            proceed.Wait();
            running = true;
        }, () => running = false, () => false, _ => { });
        var start = Task.Run(() => gate.Acquire(Guid.NewGuid(), () => true));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var locking = Task.Run(() => gate.SetLocked(true));
        proceed.Set();
        await Task.WhenAll(start, locking);
        Assert.False(running);
    }

    [Fact]
    public void DisplayReadFailureStopsAndReports()
    {
        var fail = false;
        var running = false;
        Exception? reported = null;
        using var gate = new MeteringSafetyGate(() => running = true, () => running = false,
            () => fail ? throw new InvalidOperationException("display failure") : false,
            ex => reported = ex);
        gate.Acquire(Guid.NewGuid(), () => true);
        fail = true;
        gate.SetLocked(false);
        Assert.False(running);
        Assert.NotNull(reported);
    }
}
