using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using MicrophoneManager.WinUI.Models;

namespace MicrophoneManager.WinUI.Services;

public class AudioDeviceService : IDisposable, IAudioDeviceService
{
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient _notificationClient;
    private readonly object _volumeNotificationLock = new();
    private readonly Dictionary<string, VolumeNotificationSubscription> _volumeNotificationSubscriptions = new();
    private string? _currentDefaultCaptureDeviceId;

    private readonly SynchronizationContext? _syncContext;
    private readonly PolicyConfigService _policyConfigService;

    private readonly object _meterLock = new();
    private readonly object _deviceWorkLock = new();
    private readonly object _meterSafetyLock = new();
    private MeteringSafetyMonitor? _meterSafetyMonitor;
    private readonly Exception? _meterSafetyMonitorError;
    private readonly ActiveMeterMonitor<WasapiMeterCapture> _meterMonitor;
    private volatile bool _disposed;


    // Debouncing for device change callbacks
    private Timer? _deviceChangeDebounceTimer;
    private const int DeviceChangeDebounceMs = 50;
    private readonly object _debounceTimerLock = new();

    // Device enumeration caching
    private List<MicrophoneDevice>? _cachedMicrophones = null;
    private DateTime _cacheTimestamp = DateTime.MinValue;
    private const int CacheValidityMs = 100;
    private readonly object _cacheLock = new();

    public event EventHandler? DevicesChanged;
    public event EventHandler? DefaultDeviceChanged;
    public event EventHandler<DefaultMicrophoneVolumeChangedEventArgs>? DefaultMicrophoneVolumeChanged;
    public event EventHandler<MicrophoneVolumeChangedEventArgs>? MicrophoneVolumeChanged;
    public event EventHandler<MicrophoneInputLevelChangedEventArgs>? MicrophoneInputLevelChanged;
    public event EventHandler<MeteringErrorEventArgs>? MeteringError;

    public AudioDeviceService(PolicyConfigService policyConfigService)
    {
        _policyConfigService = policyConfigService ?? throw new ArgumentNullException(nameof(policyConfigService));
        _syncContext = SynchronizationContext.Current;
        _enumerator = new MMDeviceEnumerator();
        _meterMonitor = new ActiveMeterMonitor<WasapiMeterCapture>(
            CreateMeterDevices,
            (_, capture) => ObsMeterMath.DbToPercent(ObsMeterMath.MulToDb(capture.TakePeak())),
            (id, percent) =>
            {
                if (!_disposed)
                    MicrophoneInputLevelChanged?.Invoke(this,
                        new MicrophoneInputLevelChangedEventArgs(id, percent, ObsMeterMath.PercentToDb(percent)));
            });
        try { _meterSafetyMonitor = new MeteringSafetyMonitor(_meterMonitor.Acquire, _meterMonitor.Release, ReportMeteringError); }
        catch (Exception ex)
        {
            _meterSafetyMonitorError = ex;
            System.Diagnostics.Debug.WriteLine($"Unable to monitor microphone safety: {ex}");
        }
        // Events are raised on the Windows audio worker thread (no sync-context marshalling).
        _notificationClient = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
        _notificationClient.DeviceStateChanged += (_, _) => OnDeviceTopologyChanged();
        _notificationClient.DeviceAdded += (_, _) => OnDeviceTopologyChanged();
        _notificationClient.DeviceRemoved += (_, _) => OnDeviceTopologyChanged();
        _notificationClient.DefaultDeviceChanged += (_, e) =>
        {
            if (e.Flow == DataFlow.Capture)
            {
                OnDefaultDeviceChanged();
            }
        };
        _notificationClient.PropertyValueChanged += (_, _) => OnDevicesChanged();

        // Track microphone volume/mute changes (e.g., changed by other apps) for ALL capture devices
        UpdateMicrophoneVolumeNotificationSubscriptions();
        Volatile.Write(ref _currentDefaultCaptureDeviceId, GetDefaultDeviceId(Role.Console));

        // Capture starts only when a focused metering window requests it.
    }

    public void AcquireMetering(Guid owner, Func<bool> isForeground)
    {
        lock (_meterSafetyLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_meterSafetyMonitor == null)
                throw new InvalidOperationException("Microphone safety monitoring is unavailable.", _meterSafetyMonitorError);
            _meterSafetyMonitor.Acquire(owner, isForeground);
        }
    }

    public void ReleaseMetering(Guid owner)
    {
        lock (_meterSafetyLock) _meterSafetyMonitor?.Release(owner);
    }

    private void ReportMeteringError(Exception error)
    {
        System.Diagnostics.Debug.WriteLine($"Microphone metering failed: {error}");
        if (!_disposed) MeteringError?.Invoke(this, new MeteringErrorEventArgs(error.Message));
    }

    private Dictionary<string, WasapiMeterCapture> CreateMeterDevices()
    {
        var result = new Dictionary<string, WasapiMeterCapture>();
        using var devices = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        try
        {
            foreach (var device in devices)
            {
                string id;
                try { id = device.ID; }
                catch (Exception ex)
                {
                    device.Dispose();
                    ReportMeteringError(ex);
                    continue;
                }
                WasapiMeterCapture? capture = null;
                try
                {
                    capture = new WasapiMeterCapture(device);
                    var ownedCapture = capture;
                    capture.Stopped += error => ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            if (_meterMonitor.Remove(id, ownedCapture))
                                ReportMeteringError(error ?? new InvalidOperationException($"Capture stopped for {id}."));
                        }
                        catch (Exception ex) { ReportMeteringError(ex); }
                    });
                    capture.Start();
                    result.Add(id, capture);
                    capture = null;
                }
                catch (Exception ex)
                {
                    try { capture?.Dispose(); }
                    catch (Exception cleanupError) { ReportMeteringError(cleanupError); }
                    ReportMeteringError(new InvalidOperationException($"Microphone {id}: {ex.Message}", ex));
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            var errors = new List<Exception> { ex };
            foreach (var capture in result.Values)
            {
                try { capture.Dispose(); }
                catch (Exception cleanupError) { errors.Add(cleanupError); }
            }
            throw new AggregateException("Unable to start microphone metering.", errors);
        }
    }

    /// <summary>
    /// Sets the volume of the current default microphone (0-100).
    /// </summary>
    public void SetDefaultMicrophoneVolumePercent(double volumePercent)
    {
        var defaultId = GetDefaultDeviceId(Role.Console);
        if (defaultId == null) return;

        var clampedPercent = Math.Max(0.0, Math.Min(100.0, volumePercent));
        var scalar = (float)(clampedPercent / 100.0);
        SetMicrophoneVolumeLevelScalar(defaultId, scalar);
    }

    /// <summary>
    /// Sets the volume scalar (0.0 - 1.0) for a specific microphone device.
    /// </summary>
    public void SetMicrophoneVolumeLevelScalar(string deviceId, float volumeLevelScalar)
    {
        using var device = GetDeviceById(deviceId);
        if (device?.AudioEndpointVolume == null) return;

        var clampedScalar = Math.Max(0.0f, Math.Min(1.0f, volumeLevelScalar));

        try
        {
            device.AudioEndpointVolume.MasterVolumeLevelScalar = clampedScalar;
        }
        catch
        {
            // Ignore failures (device could disappear, access denied, etc.)
        }
    }

    /// <summary>
    /// Gets all active capture (microphone) devices.
    /// Uses 100ms TTL cache to reduce enumeration overhead by 70-80% during steady state.
    /// </summary>
    public List<MicrophoneDevice> GetMicrophones()
    {
        lock (_cacheLock)
        {
            var now = DateTime.UtcNow;
            var cacheAge = (now - _cacheTimestamp).TotalMilliseconds;

            // Return cached result if still valid
            if (_cachedMicrophones != null && cacheAge < CacheValidityMs)
            {
                return new List<MicrophoneDevice>(_cachedMicrophones);
            }

            // Cache expired or invalid - enumerate devices
            var devices = new List<MicrophoneDevice>();
            var defaultId = GetDefaultDeviceId(Role.Console);
            var defaultCommId = GetDefaultDeviceId(Role.Communications);

            using var endpoints = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var device in endpoints)
            {
                using (device)
                {
                    var formatInfo = GetDeviceFormatInfo(device);
                    var mic = new MicrophoneDevice
                    {
                        Id = device.ID,
                        Name = device.FriendlyName,
                        IsDefault = device.ID == defaultId,
                        IsDefaultCommunication = device.ID == defaultCommId,
                        IsMuted = GetDeviceMuteState(device),
                        VolumeLevel = GetDeviceVolume(device),
                        FormatTag = formatInfo.Tag,
                        SampleRateHz = formatInfo.SampleRateHz,
                        BitsPerSample = formatInfo.BitsPerSample,
                        FidelityTier = ComputeFidelityTier(formatInfo.SampleRateHz, formatInfo.BitsPerSample),
                        InputLevelPercent = GetDeviceInputLevel(device)
                    };
                    devices.Add(mic);
                }
            }

            // Update cache
            _cachedMicrophones = devices;
            _cacheTimestamp = now;

            return new List<MicrophoneDevice>(devices);
        }
    }

    /// <summary>
    /// Gets the device ID of the default capture device for the specified role.
    /// </summary>
    public string? GetDefaultDeviceId(Role role)
    {
        try
        {
            using var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
            return device?.ID;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gets the default microphone device.
    /// </summary>
    public MicrophoneDevice? GetDefaultMicrophone()
    {
        var defaultId = GetDefaultDeviceId(Role.Console);
        if (defaultId == null) return null;

        var devices = GetMicrophones();
        return devices.FirstOrDefault(d => d.Id == defaultId);
    }

    /// <summary>
    /// Sets the specified device as the default microphone for all roles.
    /// </summary>
    /// <returns>True if both roles were set successfully, false otherwise.</returns>
    public bool SetDefaultMicrophone(string deviceId)
    {
        var consoleSuccess = SetMicrophoneForRole(deviceId, Role.Console);
        var commSuccess = SetMicrophoneForRole(deviceId, Role.Communications);
        return consoleSuccess && commSuccess;
    }

    /// <summary>
    /// Sets the specified device as the default for the given role.
    /// </summary>
    /// <returns>True if successful, false if the operation failed.</returns>
    public bool SetMicrophoneForRole(string deviceId, Role role)
    {
        try
        {
            var roleToSet = role == Role.Console
                ? PolicyConfigService.ERole.eConsole
                : PolicyConfigService.ERole.eCommunications;

            _policyConfigService.SetDefaultDevice(deviceId, roleToSet);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sets the specified device as the default for the given role asynchronously.
    /// </summary>
    public async Task<bool> SetMicrophoneForRoleAsync(string deviceId, Role role, CancellationToken cancellationToken = default)
    {
        try
        {
            var roleToSet = role == Role.Console
                ? PolicyConfigService.ERole.eConsole
                : PolicyConfigService.ERole.eCommunications;

            await _policyConfigService.SetDefaultDeviceAsync(deviceId, roleToSet, cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sets the specified device as the default microphone for all roles asynchronously.
    /// </summary>
    public async Task<bool> SetDefaultMicrophoneAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        try
        {
            await _policyConfigService.SetDefaultDeviceForAllRolesAsync(deviceId, cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gets all microphones asynchronously without blocking the UI thread.
    /// </summary>
    public async Task<List<MicrophoneDevice>> GetMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GetMicrophones();
        }, cancellationToken);
    }

    /// <summary>
    /// Gets the default device ID for the specified role asynchronously.
    /// </summary>
    public async Task<string?> GetDefaultDeviceIdAsync(Role role, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GetDefaultDeviceId(role);
        }, cancellationToken);
    }

    /// <summary>
    /// Toggles the mute state asynchronously.
    /// </summary>
    public async Task<bool> ToggleMuteAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ToggleMute(deviceId);
        }, cancellationToken);
    }

    /// <summary>
    /// Toggles mute on the default microphone asynchronously.
    /// </summary>
    public async Task<bool> ToggleDefaultMicrophoneMuteAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ToggleDefaultMicrophoneMute();
        }, cancellationToken);
    }

    /// <summary>
    /// Toggles the mute state of the specified device.
    /// </summary>
    public bool ToggleMute(string deviceId)
    {
        using var device = GetDeviceById(deviceId);
        if (device?.AudioEndpointVolume == null) return false;

        var newMuteState = !device.AudioEndpointVolume.Mute;
        device.AudioEndpointVolume.Mute = newMuteState;
        return newMuteState;
    }

    /// <summary>
    /// Gets the mute state of the specified device.
    /// </summary>
    public bool IsMuted(string deviceId)
    {
        using var device = GetDeviceById(deviceId);
        return device?.AudioEndpointVolume?.Mute ?? false;
    }

    /// <summary>
    /// Toggles mute on the current default microphone.
    /// </summary>
    public bool ToggleDefaultMicrophoneMute()
    {
        var defaultId = GetDefaultDeviceId(Role.Console);
        if (defaultId == null) return false;
        return ToggleMute(defaultId);
    }

    /// <summary>
    /// Gets the mute state of the default microphone.
    /// </summary>
    public bool IsDefaultMicrophoneMuted()
    {
        var defaultId = GetDefaultDeviceId(Role.Console);
        if (defaultId == null) return false;
        return IsMuted(defaultId);
    }

    private MMDevice? GetDeviceById(string deviceId)
    {
        try
        {
            return _enumerator.GetDevice(deviceId);
        }
        catch
        {
            return null;
        }
    }

    private static bool GetDeviceMuteState(MMDevice device)
    {
        try
        {
            return device.AudioEndpointVolume?.Mute ?? false;
        }
        catch
        {
            return false;
        }
    }

    private static float GetDeviceVolume(MMDevice device)
    {
        try
        {
            return device.AudioEndpointVolume?.MasterVolumeLevelScalar ?? 1.0f;
        }
        catch
        {
            return 1.0f;
        }
    }

    private static (string Tag, int SampleRateHz, int BitsPerSample) GetDeviceFormatInfo(MMDevice device)
    {
        try
        {
            using var client = device.CreateAudioClient();
            var format = client.MixFormat;
            if (format == null) return ("Unknown format", 0, 0);

            var sampleRateKhz = format.SampleRate / 1000.0;
            var bits = format.BitsPerSample;
            var channels = format.Channels;

            var channelLabel = channels switch
            {
                1 => "Mono",
                2 => "Stereo",
                _ => $"{channels}-ch"
            };

            return ($"{sampleRateKhz:0.#} kHz {bits}-bit {channelLabel}", format.SampleRate, bits);
        }
        catch
        {
            return ("Unknown format", 0, 0);
        }
    }

    private static Models.FidelityTier ComputeFidelityTier(int sampleRateHz, int bitsPerSample)
    {
        if (sampleRateHz >= 88200 || (sampleRateHz >= 44100 && bitsPerSample >= 24))
            return Models.FidelityTier.Studio;
        if (sampleRateHz >= 44100)
            return Models.FidelityTier.High;
        if (sampleRateHz >= 22050 && bitsPerSample >= 16)
            return Models.FidelityTier.Standard;
        return Models.FidelityTier.Reduced;
    }

    private static double GetDeviceInputLevel(MMDevice device)
    {
        try
        {
            var meter = device.AudioMeterInformation;
            if (meter == null) return 0;

            // AudioMeterInformation reports linear peak amplitude (0..1).
            // Map through OBS-style LOG dB->deflection for a meter that behaves like OBS.
            var value = meter.MasterPeakValue;
            value = MathF.Max(0f, MathF.Min(1f, value));

            var dbFs = ObsMeterMath.ClampMeterDb(ObsMeterMath.MulToDb(value));
            var percent = ObsMeterMath.DbToPercent(dbFs);
            
            return percent;
        }
        catch
        {
            return 0;
        }
    }

    internal void OnDevicesChanged()
    {
        if (_disposed) return;
        // Invalidate cache when device list changes
        InvalidateMicrophoneCache();

        // Post event to UI thread if available
        if (_syncContext != null)
        {
            _syncContext.Post(_ => DevicesChanged?.Invoke(this, EventArgs.Empty), null);
        }
        else
        {
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void OnDeviceTopologyChanged()
    {
        if (_disposed) return;
        // Invalidate cache when device topology changes
        InvalidateMicrophoneCache();

        // Fire-and-forget: move expensive subscription updates to background thread
        _ = OnDeviceTopologyChangedAsync();
    }

    private async Task OnDeviceTopologyChangedAsync()
    {
        try
        {
            // Move expensive device enumeration to background thread
            await Task.Run(() =>
            {
                lock (_deviceWorkLock)
                {
                    if (_disposed) return;
                    UpdateMicrophoneVolumeNotificationSubscriptions();

                    lock (_meterSafetyLock) _meterSafetyMonitor?.Refresh(_meterMonitor.Refresh);
                }
            }).ConfigureAwait(false);

            // Post event to UI thread
            if (_syncContext != null)
            {
                _syncContext.Post(_ => DevicesChanged?.Invoke(this, EventArgs.Empty), null);
            }
            else
            {
                DevicesChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OnDeviceTopologyChangedAsync failed: {ex}");
            ReportMeteringError(ex);
        }
    }

    private void InvalidateMicrophoneCache()
    {
        lock (_cacheLock)
        {
            _cachedMicrophones = null;
            _cacheTimestamp = DateTime.MinValue;
        }
    }

    internal void OnDefaultDeviceChanged()
    {
        if (_disposed) return;
        // Debounce: When setting both Console + Communications roles, Windows fires
        // this callback twice in rapid succession. Debouncing reduces redundant
        // expensive device enumeration.
        lock (_debounceTimerLock)
        {
            if (_disposed) return;
            // Cancel any pending execution
            _deviceChangeDebounceTimer?.Dispose();

            // Schedule deferred execution after 50ms window
            // If another callback arrives within 50ms, timer restarts
            _deviceChangeDebounceTimer = new Timer(
                _ => _ = ProcessPendingDeviceChangesAsync(),
                null,
                dueTime: DeviceChangeDebounceMs,
                period: Timeout.Infinite);
        }
    }

    private async Task ProcessPendingDeviceChangesAsync()
    {
        try
        {
            // Move expensive operations to background thread
            await Task.Run(() =>
            {
                lock (_deviceWorkLock)
                {
                    if (_disposed) return;
                    Volatile.Write(ref _currentDefaultCaptureDeviceId, GetDefaultDeviceId(Role.Console));

                    UpdateMicrophoneVolumeNotificationSubscriptions();
                }
            }).ConfigureAwait(false);

            // Post event to UI thread
            if (_syncContext != null)
            {
                _syncContext.Post(_ => DefaultDeviceChanged?.Invoke(this, EventArgs.Empty), null);
            }
            else
            {
                DefaultDeviceChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ProcessPendingDeviceChangesAsync failed: {ex}");
        }
    }

    private void UpdateMicrophoneVolumeNotificationSubscriptions()
    {
        var devices = new Dictionary<string, MMDevice>();
        try
        {
            using var endpoints = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var endpoint in endpoints)
            {
                try { devices.Add(endpoint.ID, endpoint); }
                catch { DisposeVolumeEndpoint(endpoint); throw; }
            }
        }
        catch (Exception ex)
        {
            foreach (var endpoint in devices.Values) DisposeVolumeEndpoint(endpoint);
            System.Diagnostics.Debug.WriteLine($"Unable to enumerate volume notification endpoints: {ex}");
            return;
        }

        var activeIds = devices.Keys.ToHashSet();

        lock (_volumeNotificationLock)
        {
            // Remove subscriptions for devices that no longer exist/active
            var toRemove = _volumeNotificationSubscriptions.Keys.Where(id => !activeIds.Contains(id)).ToList();
            foreach (var id in toRemove)
            {
                if (_volumeNotificationSubscriptions.TryGetValue(id, out var sub))
                {
                    try { sub.EndpointVolume.OnVolumeNotification -= sub.Handler; }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Unable to detach volume notification: {ex}");
                    }
                    DisposeVolumeEndpoint(sub.Device);
                }

                _volumeNotificationSubscriptions.Remove(id);
            }

            // Add subscriptions for new active devices
            foreach (var pair in devices)
            {
                var device = pair.Value;
                var retained = false;
                try
                {
                    var deviceId = pair.Key;
                    if (_disposed || _volumeNotificationSubscriptions.ContainsKey(deviceId)) continue;

                    var endpointVolume = device.AudioEndpointVolume;
                    AudioEndpointVolumeNotificationDelegate handler = (data) => OnMicrophoneVolumeNotification(deviceId, data);
                    endpointVolume.OnVolumeNotification += handler;
                    _volumeNotificationSubscriptions[deviceId] = new VolumeNotificationSubscription(device, endpointVolume, handler);
                    retained = true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Volume notification subscription failed: {ex}");
                }
                finally
                {
                    if (!retained) DisposeVolumeEndpoint(device);
                }
            }
        }
    }

    private static void DisposeVolumeEndpoint(MMDevice endpoint)
    {
        try { endpoint.Dispose(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Unable to release volume notification endpoint: {ex}");
        }
    }

    private void OnMicrophoneVolumeNotification(string deviceId, AudioVolumeNotificationData data)
    {
        if (_disposed) return;
        MicrophoneVolumeChanged?.Invoke(
            this,
            new MicrophoneVolumeChangedEventArgs(deviceId, data.MasterVolume, data.Muted));

        var defaultId = Volatile.Read(ref _currentDefaultCaptureDeviceId);

        if (defaultId != null && deviceId == defaultId)
        {
            DefaultMicrophoneVolumeChanged?.Invoke(
                this,
                new DefaultMicrophoneVolumeChangedEventArgs(deviceId, data.MasterVolume, data.Muted));
        }
    }

    public void Dispose()
    {
        lock (_meterLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        var errors = new List<Exception>();
        void Clean(Action action)
        {
            try { action(); }
            catch (Exception ex) { errors.Add(ex); }
        }

        lock (_meterSafetyLock)
        {
            if (_meterSafetyMonitor != null) Clean(_meterSafetyMonitor.Dispose);
            _meterSafetyMonitor = null;
        }
        Clean(_meterMonitor.Dispose);
        lock (_debounceTimerLock)
        {
            if (_deviceChangeDebounceTimer != null) Clean(_deviceChangeDebounceTimer.Dispose);
            _deviceChangeDebounceTimer = null;
        }
        Clean(_notificationClient.Dispose);
        lock (_deviceWorkLock)
        {
            lock (_volumeNotificationLock)
            {
                foreach (var subscription in _volumeNotificationSubscriptions.Values)
                {
                    Clean(() => subscription.EndpointVolume.OnVolumeNotification -= subscription.Handler);
                    Clean(subscription.Device.Dispose);
                }

                _volumeNotificationSubscriptions.Clear();
                Volatile.Write(ref _currentDefaultCaptureDeviceId, null);
            }
            Clean(_enumerator.Dispose);
        }

        if (errors.Count != 0) throw new AggregateException("Audio device cleanup failed.", errors);
    }

    public sealed class DefaultMicrophoneVolumeChangedEventArgs : EventArgs
    {
        public DefaultMicrophoneVolumeChangedEventArgs(string deviceId, float volumeLevelScalar, bool isMuted)
        {
            DeviceId = deviceId;
            VolumeLevelScalar = volumeLevelScalar;
            IsMuted = isMuted;
        }

        public string DeviceId { get; }
        public float VolumeLevelScalar { get; }
        public bool IsMuted { get; }
    }

    public sealed class MicrophoneVolumeChangedEventArgs : EventArgs
    {
        public MicrophoneVolumeChangedEventArgs(string deviceId, float volumeLevelScalar, bool isMuted)
        {
            DeviceId = deviceId;
            VolumeLevelScalar = volumeLevelScalar;
            IsMuted = isMuted;
        }

        public string DeviceId { get; }
        public float VolumeLevelScalar { get; }
        public bool IsMuted { get; }
    }

    public sealed class MicrophoneInputLevelChangedEventArgs : EventArgs
    {
        public MicrophoneInputLevelChangedEventArgs(string deviceId, double inputLevelPercent, double inputLevelDbFs)
        {
            DeviceId = deviceId;
            InputLevelPercent = inputLevelPercent;
            InputLevelDbFs = inputLevelDbFs;
        }

        public string DeviceId { get; }

        /// <summary>
        /// Meter percent mapped from dBFS range [-60..0] => [0..100].
        /// </summary>
        public double InputLevelPercent { get; }

        /// <summary>
        /// Peak level in dBFS (clamped to [-60..0]).
        /// </summary>
        public double InputLevelDbFs { get; }
    }

    private sealed class VolumeNotificationSubscription
    {
        public VolumeNotificationSubscription(MMDevice device, AudioEndpointVolume endpointVolume, AudioEndpointVolumeNotificationDelegate handler)
        {
            Device = device;
            EndpointVolume = endpointVolume;
            Handler = handler;
        }

        public MMDevice Device { get; }
        public AudioEndpointVolume EndpointVolume { get; }
        public AudioEndpointVolumeNotificationDelegate Handler { get; }
    }
}
