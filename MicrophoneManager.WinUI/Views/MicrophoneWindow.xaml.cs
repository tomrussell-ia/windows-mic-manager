using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System;
using System.Runtime.InteropServices;

namespace MicrophoneManager.WinUI.Views;

/// <summary>
/// Unified window for microphone list - supports both flyout (tray popup) and docked (persistent) modes.
/// </summary>
public sealed partial class MicrophoneWindow : Window
{
    private const int MinClientWidth = 150;
    private const int DefaultClientHeight = 380;
    private const int ScreenMarginPx = 12;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

    private readonly bool _isDocked;
    private OverlappedPresenter? _dockedPresenter;
    private bool _wasMinimized;

    public MicrophoneWindow(bool isDocked = false)
    {
        _isDocked = isDocked;

        InitializeComponent();

        Flyout.IsDockedMode = isDocked;

        if (!isDocked)
        {
            Flyout.RequestClose = Close;
        }

        // Resize whenever flyout content changes (cards load / devices change).
        // In flyout mode we also reposition; in docked mode we only resize.
        Flyout.ViewportHeightChanged += (_, _) =>
        {
            RequestResize();
        };

        ConfigureWindow();

        Activated += MicrophoneWindow_Activated;
        Closed += MicrophoneWindow_Closed;

        RootBorder.Loaded += (_, _) => RequestResize();

        // Close on Escape key (flyout mode only)
        if (!isDocked && Content is UIElement root)
        {
            root.KeyDown += (s, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    Close();
                }
            };
        }

    }

    private void ConfigureWindow()
    {
        var appWindow = AppWindow;

        // Taskbar / Alt-Tab icon (otherwise Windows shows a generic window glyph).
        try { appWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "wave-sound.ico")); } catch { }

        // Disable DWM entrance/exit animation (the "growing" scale effect on open).
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        int disable = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disable, sizeof(int));

        if (_isDocked)
        {
            // Docked mode: normal resizable/movable window with title bar
            appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            appWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;

            var presenter = OverlappedPresenter.Create();
            presenter.IsResizable = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
            presenter.IsAlwaysOnTop = false;
            appWindow.SetPresenter(presenter);

            _dockedPresenter = presenter;
            appWindow.Changed += AppWindow_Changed;
        }
        else
        {
            // Flyout mode: borderless, always-on-top popup
            appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;

            // NOTE: CreateForContextMenu can ignore later ResizeClient calls on some systems.
            // Use a normal overlapped presenter configured like a popup instead.
            var presenter = OverlappedPresenter.Create();
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            appWindow.SetPresenter(presenter);
        }

        // Initial size
        appWindow.ResizeClient(new Windows.Graphics.SizeInt32(MinClientWidth, DefaultClientHeight));
    }

    private void MicrophoneWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            SetMeteringEnabled(false);
            if (!_isDocked)
            {
                // Flyout mode: close when focus is lost
                try { Close(); } catch { }
            }
            return;
        }

        SetMeteringEnabled(true);

        // Always resize based on content; only reposition for flyout mode
        ResizeAndPosition();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_dockedPresenter == null || !args.DidPresenterChange) return;

        var isMinimized = _dockedPresenter.State == OverlappedPresenterState.Minimized;
        if (isMinimized == _wasMinimized) return;
        _wasMinimized = isMinimized;

        SetMeteringEnabled(!isMinimized && IsForeground());
    }

    private bool IsForeground()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        return hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd && !IsIconic(hwnd);
    }

    private void SetMeteringEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                Flyout.ViewModel.SetMeteringEnabled(true,
                    () => hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd && !IsIconic(hwnd));
            }
            else Flyout.ViewModel.SetMeteringEnabled(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Unable to change microphone metering: {ex}");
            Flyout.ViewModel.ShowError("Unable to update microphone meters.");
        }
    }

    private void MicrophoneWindow_Closed(object sender, WindowEventArgs args)
    {
        if (_dockedPresenter != null)
        {
            try { AppWindow.Changed -= AppWindow_Changed; } catch { }
            _dockedPresenter = null;
        }

        try { Flyout.ViewModel.Dispose(); } catch { }

        if (_isDocked)
        {
            App.DockedWindow = null;
        }
    }

    private bool _resizePending;

    /// <summary>Coalesces bursts of layout events into a single resize pass (prevents flicker).</summary>
    private void RequestResize()
    {
        if (_resizePending) return;
        _resizePending = true;
        try
        {
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _resizePending = false;
                ResizeAndPosition();
            }))
            {
                _resizePending = false;
            }
        }
        catch { _resizePending = false; }
    }

    private void ResizeAndPosition()
    {
        try
        {
            var appWindow = AppWindow;
            var displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
            var workArea = displayArea.WorkArea;

            // WinUI layout uses DIPs; AppWindow sizing APIs use Win32 client coordinates (pixels).
            // Convert DIP measurements to pixels using the window's rasterization scale.
            var scale = RootBorder?.XamlRoot?.RasterizationScale ?? 1.0;

            var beforeClient = appWindow.ClientSize;
            var beforeSize = appWindow.Size;

            // Get desired height based on measured card height so we can at least fit 2 cards.
            var contentSize = Flyout.GetDesiredContentSize();
            var desiredContentHeight = Flyout.GetDesiredContentHeight();
            if (desiredContentHeight > 0)
            {
                contentSize = new Windows.Foundation.Size(contentSize.Width, desiredContentHeight);
            }

            // Add RootBorder padding (10 on each side) and border thickness.
            const double borderPadding = 20 + 2; // 10*2 padding + 1*2 border
            var desiredWidthDip = contentSize.Width + borderPadding;
            var desiredHeightDip = contentSize.Height + borderPadding;

            // ResizeClient expects a Win32 client size; the non-client area is calculated.
            var maxClientWidth = Math.Max(0, workArea.Width - (ScreenMarginPx * 2));
            var maxClientHeight = Math.Max(0, workArea.Height - (ScreenMarginPx * 2));

            var targetClientWidth = (int)Math.Ceiling(desiredWidthDip * scale);
            var targetClientHeight = (int)Math.Ceiling(desiredHeightDip * scale);

            var minClientWidth = (int)Math.Ceiling(MinClientWidth * scale);

            targetClientWidth = Math.Clamp(targetClientWidth, minClientWidth, maxClientWidth);
            targetClientHeight = Math.Clamp(targetClientHeight, 200, maxClientHeight);

            // Skip no-op resizes entirely (each one repaints the window).
            var needsResize = Math.Abs(beforeClient.Width - targetClientWidth) > 1 ||
                              Math.Abs(beforeClient.Height - targetClientHeight) > 1;

            var afterClient = beforeClient;
            var afterSize = beforeSize;

            if (needsResize)
            {
                // Non-client frame size (zero for the borderless flyout, title bar for docked).
                var frameWidth = Math.Max(0, beforeSize.Width - beforeClient.Width);
                var frameHeight = Math.Max(0, beforeSize.Height - beforeClient.Height);
                var targetWindowWidth = targetClientWidth + frameWidth;
                var targetWindowHeight = targetClientHeight + frameHeight;

                if (!_isDocked)
                {
                    // Flyout: resize and anchor bottom-right in ONE call so the window never
                    // paints at the new size in the old position.
                    var x = workArea.X + workArea.Width - targetWindowWidth - ScreenMarginPx;
                    var y = workArea.Y + workArea.Height - targetWindowHeight - ScreenMarginPx;
                    appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, targetWindowWidth, targetWindowHeight));
                }
                else
                {
                    appWindow.ResizeClient(new Windows.Graphics.SizeInt32(targetClientWidth, targetClientHeight));
                }

                afterClient = appWindow.ClientSize;
                afterSize = appWindow.Size;
            }

            App.Trace(
                $"ResizeAndPosition mode={(_isDocked ? "docked" : "flyout")} " +
                $"mics={Flyout.ViewModel.Microphones.Count} " +
                $"cardH={(Flyout.MeasuredCardOuterHeight.HasValue ? Flyout.MeasuredCardOuterHeight.Value.ToString("0.0") : "null")} " +
                $"content=({contentSize.Width:0.0}x{contentSize.Height:0.0}) " +
                $"scale={scale:0.###} " +
                $"targetDip=({desiredWidthDip:0.0}x{desiredHeightDip:0.0}) " +
                $"targetClient=({targetClientWidth}x{targetClientHeight}) " +
                $"client {beforeClient.Width}x{beforeClient.Height}->{afterClient.Width}x{afterClient.Height} " +
                $"size {beforeSize.Width}x{beforeSize.Height}->{afterSize.Width}x{afterSize.Height} " +
                $"workArea=({workArea.Width}x{workArea.Height})");

            if (!_isDocked && !needsResize)
            {
                var x = workArea.X + workArea.Width - afterSize.Width - ScreenMarginPx;
                var y = workArea.Y + workArea.Height - afterSize.Height - ScreenMarginPx;
                if (appWindow.Position.X != x || appWindow.Position.Y != y)
                {
                    appWindow.Move(new Windows.Graphics.PointInt32(x, y));
                }
            }
        }
        catch
        {
            App.Trace("ResizeAndPosition threw; sizing skipped");
        }
    }
}
