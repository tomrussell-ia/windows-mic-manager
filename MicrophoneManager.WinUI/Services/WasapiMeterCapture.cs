using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MicrophoneManager.WinUI.Services;

internal sealed class WasapiMeterCapture : IDisposable
{
    private readonly MMDevice _device;
    private readonly WasapiCapture _capture;
    private readonly WaveFormat _format;
    private readonly object _peakGate = new();
    private double _peak;
    public event Action<Exception?>? Stopped;

    public WasapiMeterCapture(MMDevice device)
    {
        _device = device;
        WasapiCapture? capture = null;
        try
        {
            capture = new WasapiCapture(device, true, 100);
            _format = NormalizeFormat(capture.WaveFormat);
            if (!((_format.Encoding == WaveFormatEncoding.IeeeFloat && _format.BitsPerSample == 32) ||
                  (_format.Encoding == WaveFormatEncoding.Pcm && (_format.BitsPerSample == 16 ||
                   _format.BitsPerSample == 24 || _format.BitsPerSample == 32))))
            {
                throw new NotSupportedException($"Unsupported microphone format: {_format}.");
            }
            _capture = capture;
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += OnStopped;
        }
        catch
        {
            try { capture?.Dispose(); }
            finally { device.Dispose(); }
            throw;
        }
    }

    public void Start() => _capture.StartRecording();

    internal static WaveFormat NormalizeFormat(WaveFormat format) =>
        format is WaveFormatExtensible extensible ? extensible.ToStandardWaveFormat() : format;

    public double TakePeak()
    {
        lock (_peakGate)
        {
            var peak = _peak;
            _peak = 0;
            return peak;
        }
    }

    private void OnStopped(object? sender, StoppedEventArgs e) => Stopped?.Invoke(e.Exception);

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var peak = CalculatePeak(e.Buffer.AsSpan(0, e.BytesRecorded), _format);
        lock (_peakGate) _peak = Math.Max(_peak, peak);
    }

    internal static double CalculatePeak(ReadOnlySpan<byte> buffer, WaveFormat format)
    {
        var bytes = buffer[..(buffer.Length - buffer.Length % format.BlockAlign)];
        double peak = 0;
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            foreach (var sample in MemoryMarshal.Cast<byte, float>(bytes))
                if (float.IsFinite(sample)) peak = Math.Max(peak, Math.Abs(sample));
        }
        else
        {
            var width = format.BitsPerSample / 8;
            var scale = Math.Pow(2, format.BitsPerSample - 1);
            for (var i = 0; i + width <= bytes.Length; i += width)
            {
                int sample = width switch
                {
                    2 => (short)(bytes[i] | bytes[i + 1] << 8),
                    3 => (bytes[i] | bytes[i + 1] << 8 | bytes[i + 2] << 16) << 8 >> 8,
                    _ => bytes[i] | bytes[i + 1] << 8 | bytes[i + 2] << 16 | bytes[i + 3] << 24
                };
                peak = Math.Max(peak, Math.Abs(sample / scale));
            }
        }
        return Math.Min(1, peak);
    }

    public void Dispose()
    {
        _capture.DataAvailable -= OnData;
        _capture.RecordingStopped -= OnStopped;
        try { _capture.Dispose(); }
        finally { _device.Dispose(); }
    }
}
