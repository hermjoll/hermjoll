using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;

namespace Laeradr.Workbench;

/// <summary>
/// Cross-platform Avalonia simulator workbench presenting Laeradr's pure managed RGBA8888
/// framebuffer via <see cref="WriteableBitmap"/> (zero OpenGL/Vulkan/Metal APIs), alongside
/// keyboard/pointer bridging, 6-axis virtual IMU controls, hot-plug devices, tile heatmap,
/// and dual-mode NIC inspection.
/// </summary>
internal sealed partial class MainWindow : Window, IDisposable
{
    private readonly WorkbenchViewModel _viewModel;
    private WriteableBitmap? _framebufferBitmap;
    private bool _disposed;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new WorkbenchViewModel(DispatchToUiThread);
        DataContext = _viewModel;

        _viewModel.Display.FramePresented += OnDisplayFramePresented;
        Deactivated += OnWindowDeactivated;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        BlitFramebufferToBitmap(hasDirtyRect: false, dirtyRect: default);
    }

    private static void DispatchToUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private void OnDisplayFramePresented(object? sender, DisplayFrameEventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            BlitFramebufferToBitmap(e.HasDirtyRect, e.DirtyRect);
        }
        else
        {
            Dispatcher.UIThread.Post(() => BlitFramebufferToBitmap(e.HasDirtyRect, e.DirtyRect));
        }
    }

    private void BlitFramebufferToBitmap(bool hasDirtyRect, DirtyRect dirtyRect)
    {
        var mode = _viewModel.Display.ActiveMode;
        if (mode.PixelFormat != Laeradr.Peripherals.Display.PixelFormat.Rgba8888Srgb)
        {
            return;
        }

        var width = (int)mode.Width;
        var height = (int)mode.Height;
        var srcStride = (int)mode.StrideBytes;

        if (_framebufferBitmap is null
            || _framebufferBitmap.PixelSize.Width != width
            || _framebufferBitmap.PixelSize.Height != height)
        {
            _framebufferBitmap?.Dispose();
            _framebufferBitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Rgba8888,
                AlphaFormat.Unpremul);
            FramebufferImage.Source = _framebufferBitmap;
            hasDirtyRect = false;
        }

        var frontPixels = _viewModel.Display.FrontBufferSpan.ToArray();
        using (var locked = _framebufferBitmap.Lock())
        {
            var dstStride = locked.RowBytes;
            var dstTotalBytes = (long)locked.Size.Height * dstStride;
            if (!FramebufferBlitter.TryComputeBlitRegion(
                width,
                height,
                srcStride,
                dstStride,
                frontPixels.Length,
                dstTotalBytes,
                hasDirtyRect,
                dirtyRect,
                out var region))
            {
                return;
            }

            for (var y = region.StartY; y < region.EndY; y++)
            {
                var srcOffset = (y * srcStride) + region.XByteOffset;
                var dstPtr = IntPtr.Add(locked.Address, (y * dstStride) + region.XByteOffset);
                Marshal.Copy(frontPixels, srcOffset, dstPtr, region.CopyLengthBytes);
            }
        }

        FramebufferImage.InvalidateVisual();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => _viewModel.OnWindowFocusLost();

    private void OnWindowActivated(object? sender, EventArgs e) => _viewModel.OnWindowFocusGained();

    private void OnWindowClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewModel.Display.FramePresented -= OnDisplayFramePresented;
        _framebufferBitmap?.Dispose();
        _framebufferBitmap = null;
        _viewModel.Dispose();
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(ViewportHost);
        _viewModel.OnPointerMoved(pos.X, pos.Y, ViewportHost.Bounds.Width, ViewportHost.Bounds.Height);
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ViewportHost.Focus();
        var props = e.GetCurrentPoint(ViewportHost).Properties;
        var buttonId = props.IsRightButtonPressed ? (ushort)1 : props.IsMiddleButtonPressed ? (ushort)2 : (ushort)0;
        _viewModel.OnPointerButton(buttonId, isDown: true);
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var buttonId = e.InitialPressMouseButton switch
        {
            MouseButton.Right => (ushort)1,
            MouseButton.Middle => (ushort)2,
            _ => (ushort)0,
        };
        _viewModel.OnPointerButton(buttonId, isDown: false);
    }

    private void OnViewportPointerWheelChanged(object? sender, PointerWheelEventArgs e) =>
        _viewModel.OnPointerWheel(e.Delta.X, e.Delta.Y);

    private void OnViewportKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.G
            && e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control)
            && e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt))
        {
            _viewModel.ReleaseRelativePointerCapture();
            e.Handled = true;
            return;
        }

        var hidUsage = HidKeyMapper.MapKeyToHidUsage(e.Key);
        if (hidUsage != 0)
        {
            var mods = HidKeyMapper.MapModifiers(e.KeyModifiers);
            var codepoint = !string.IsNullOrEmpty(e.KeySymbol) ? (uint)char.ConvertToUtf32(e.KeySymbol, 0) : 0U;
            _viewModel.OnKeyEvent(hidUsage, KeyAction.Down, mods, codepoint);
        }
    }

    private void OnViewportKeyUp(object? sender, KeyEventArgs e)
    {
        var hidUsage = HidKeyMapper.MapKeyToHidUsage(e.Key);
        if (hidUsage != 0)
        {
            _viewModel.OnKeyEvent(hidUsage, KeyAction.Up, HidKeyMapper.MapModifiers(e.KeyModifiers));
        }
    }

    private void OnStepSimulationClick(object? sender, RoutedEventArgs e) => _viewModel.StepSimulation(16);

    private void OnRenderFullFrameClick(object? sender, RoutedEventArgs e) => _viewModel.RenderDemoFrame(useDirtyRect: false);

    private void OnRenderDirtyRectClick(object? sender, RoutedEventArgs e) => _viewModel.RenderDemoFrame(useDirtyRect: true);

    private void OnImuFlatClick(object? sender, RoutedEventArgs e) => _viewModel.ApplyImuFlatPreset();

    private void OnImuPortraitClick(object? sender, RoutedEventArgs e) => _viewModel.ApplyImuPortraitPreset();

    private void OnImuLandscapeClick(object? sender, RoutedEventArgs e) => _viewModel.ApplyImuLandscapePreset();

    private void OnImuShakeClick(object? sender, RoutedEventArgs e) => _viewModel.TriggerImuShakeImpulse();

    private void OnSendFlipFrameClick(object? sender, RoutedEventArgs e) => _viewModel.SendTestFlipFrame();

    private void OnToggleNicBackendClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleNicBackendMode();

    private void OnTogglePartitionClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleSwitchPartition();

    private void OnStepAudioQuantumClick(object? sender, RoutedEventArgs e) => _viewModel.StepAudioQuantum();

    private void OnToggleHostAudioBridgeClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleHostAudioBridge();

    private void OnToggleAudioEndpointClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleAudioOutputEndpoint();

    private void OnAttachImuClick(object? sender, RoutedEventArgs e) => _viewModel.AttachExtraImu();

    private void OnAttachKeyboardClick(object? sender, RoutedEventArgs e) => _viewModel.AttachExtraKeyboard();

    private void OnDetachLastDeviceClick(object? sender, RoutedEventArgs e)
    {
        for (var i = _viewModel.Devices.Count - 1; i >= 0; i--)
        {
            var dev = _viewModel.Devices[i];
            if (dev.HotPluggable && dev.State != Peripherals.Bus.DeviceState.Detached)
            {
                _viewModel.DetachDevice(dev.DeviceId);
                break;
            }
        }
    }
}
