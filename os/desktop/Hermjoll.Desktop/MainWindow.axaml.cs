using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Hermjoll.OS.Host;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;

namespace Hermjoll.Desktop;

/// <summary>
/// Dedicated Avalonia desktop launcher presenting HermjollOS's pure-managed RGBA8888 3D Gallery
/// compositor framebuffer directly from <see cref="DisplayEdgeActor"/> with live cross-process
/// PQ-FLIP peer networking.
/// </summary>
internal sealed partial class MainWindow : Window, IDisposable
{
    private readonly DesktopViewModel _viewModel;
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _resizeDebounceTimer;
    private WriteableBitmap? _framebufferBitmap;
    private bool _isMiddleDragging;
    private double _lastMiddleDragX;
    private double _lastMiddleDragY;
    private bool _isLeftPointerDown;
    private bool _isDraggingCompartment;
    private bool _leftDragAttempted;
    private Point _leftPressImagePos;
    private int _pendingViewportWidth;
    private int _pendingViewportHeight;
    private bool _hasPendingViewportResize;
    private bool _disposed;

    public MainWindow()
        : this(new HermjollOsHostOptions())
    {
    }

    public MainWindow(HermjollOsHostOptions options)
    {
        _resizeDebounceTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, OnResizeDebounceTick);
        InitializeComponent();
        _viewModel = new DesktopViewModel(options, DispatchToUiThread);
        DataContext = _viewModel;

        _viewModel.Display.FramePresented += OnDisplayFramePresented;
        Closed += OnWindowClosed;

        BlitFramebufferToBitmap(hasDirtyRect: false, dirtyRect: default);

        _tickTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) => _viewModel.Tick(33));
        _tickTimer.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _resizeDebounceTimer.Stop();
        _tickTimer.Stop();
        _viewModel.Display.FramePresented -= OnDisplayFramePresented;
        FramebufferImage.Source = null;
        _framebufferBitmap?.Dispose();
        _framebufferBitmap = null;
        _viewModel.Dispose();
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

    private void OnWindowClosed(object? sender, EventArgs e) => Dispose();

    private void OnDisplayFramePresented(object? sender, DisplayFrameEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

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
        if (_disposed)
        {
            return;
        }

        _viewModel.Display.CopyFrontBufferSnapshot(out var mode, out var frontPixels);
        if (mode.PixelFormat != Laeradr.Peripherals.Display.PixelFormat.Rgba8888Srgb)
        {
            return;
        }

        var width = (int)mode.Width;
        var height = (int)mode.Height;
        var srcStride = (int)mode.StrideBytes;
        if (width <= 0 || height <= 0 || srcStride < width * 4)
        {
            return;
        }

        var requiredBytes = (long)srcStride * height;
        if (requiredBytes <= 0 || requiredBytes > frontPixels.Length)
        {
            return;
        }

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

        using (var locked = _framebufferBitmap.Lock())
        {
            var dstStride = locked.RowBytes;
            var startX = hasDirtyRect ? Math.Clamp((int)dirtyRect.X, 0, width) : 0;
            var startY = hasDirtyRect ? Math.Clamp((int)dirtyRect.Y, 0, height) : 0;
            var endX = hasDirtyRect ? Math.Clamp((int)(dirtyRect.X + dirtyRect.Width), startX, width) : width;
            var endY = hasDirtyRect ? Math.Clamp((int)(dirtyRect.Y + dirtyRect.Height), startY, height) : height;
            var copyBytes = (endX - startX) * 4;
            var xByteOffset = startX * 4;

            if (copyBytes <= 0 || endY <= startY || xByteOffset + copyBytes > dstStride || xByteOffset + copyBytes > srcStride)
            {
                return;
            }

            for (var y = startY; y < endY; y++)
            {
                var srcOffset = (y * srcStride) + xByteOffset;
                var dstPtr = IntPtr.Add(locked.Address, (y * dstStride) + xByteOffset);
                Marshal.Copy(frontPixels, srcOffset, dstPtr, copyBytes);
            }
        }

        FramebufferImage.InvalidateVisual();
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_disposed || _resizeDebounceTimer is null)
        {
            return;
        }

        var availW = Math.Max(320.0, e.NewSize.Width - 2.0);
        var availH = Math.Max(200.0, e.NewSize.Height - 2.0);
        var scale = Math.Min(1.0, Math.Min(1920.0 / availW, 1080.0 / availH));
        var targetW = Math.Clamp((int)Math.Round(availW * scale) & ~1, 320, 1920);
        var targetH = Math.Clamp((int)Math.Round(availH * scale) & ~1, 200, 1080);

        if (targetW == _pendingViewportWidth && targetH == _pendingViewportHeight && _hasPendingViewportResize)
        {
            return;
        }

        _pendingViewportWidth = targetW;
        _pendingViewportHeight = targetH;
        _hasPendingViewportResize = true;
        _resizeDebounceTimer.Stop();
        _resizeDebounceTimer.Start();
    }

    private void OnResizeDebounceTick(object? sender, EventArgs e)
    {
        _resizeDebounceTimer.Stop();
        if (_disposed || !_hasPendingViewportResize)
        {
            return;
        }

        _hasPendingViewportResize = false;
        _viewModel.OnViewportResized(_pendingViewportWidth, _pendingViewportHeight);
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ViewportHost.Focus();
        var props = e.GetCurrentPoint(ViewportHost).Properties;
        if (props.IsMiddleButtonPressed)
        {
            _isMiddleDragging = true;
            var dragStart = e.GetPosition(ViewportHost);
            _lastMiddleDragX = dragStart.X;
            _lastMiddleDragY = dragStart.Y;
            e.Pointer.Capture(ViewportHost);
            e.Handled = true;
            return;
        }

        if (props.IsRightButtonPressed && _isDraggingCompartment)
        {
            _isDraggingCompartment = false;
            _isLeftPointerDown = false;
            _viewModel.CancelCompartmentDrag();
            if (Equals(e.Pointer.Captured, ViewportHost))
            {
                e.Pointer.Capture(null);
            }

            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        var bounds = FramebufferImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        _isLeftPointerDown = true;
        _isDraggingCompartment = false;
        _leftDragAttempted = false;
        _leftPressImagePos = e.GetPosition(FramebufferImage);
        e.Pointer.Capture(ViewportHost);
        e.Handled = true;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isMiddleDragging)
        {
            var currentPos = e.GetPosition(ViewportHost);
            var deltaX = currentPos.X - _lastMiddleDragX;
            var deltaY = currentPos.Y - _lastMiddleDragY;
            _lastMiddleDragX = currentPos.X;
            _lastMiddleDragY = currentPos.Y;
            if (Math.Abs(deltaX) > 0.01 || Math.Abs(deltaY) > 0.01)
            {
                _viewModel.OnViewportMiddleDrag(deltaX, deltaY);
            }

            e.Handled = true;
            return;
        }

        if (!_isLeftPointerDown)
        {
            return;
        }

        var bounds = FramebufferImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var imgPos = e.GetPosition(FramebufferImage);
        if (!_isDraggingCompartment)
        {
            if (_leftDragAttempted)
            {
                return;
            }

            var dx = imgPos.X - _leftPressImagePos.X;
            var dy = imgPos.Y - _leftPressImagePos.Y;
            if ((dx * dx) + (dy * dy) >= 36.0) // 6 px drag threshold cleanly separates clicks from window drags!
            {
                _leftDragAttempted = true;
                if (_viewModel.TryBeginCompartmentDrag(
                        _leftPressImagePos.X / bounds.Width,
                        _leftPressImagePos.Y / bounds.Height))
                {
                    _isDraggingCompartment = true;
                    _viewModel.UpdateCompartmentDrag(imgPos.X / bounds.Width, imgPos.Y / bounds.Height);
                }
            }
        }
        else
        {
            _viewModel.UpdateCompartmentDrag(imgPos.X / bounds.Width, imgPos.Y / bounds.Height);
        }

        e.Handled = true;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isMiddleDragging)
        {
            _isMiddleDragging = false;
            if (Equals(e.Pointer.Captured, ViewportHost))
            {
                e.Pointer.Capture(null);
            }

            e.Handled = true;
            return;
        }

        if (!_isLeftPointerDown)
        {
            return;
        }

        var wasDragging = _isDraggingCompartment;
        _isLeftPointerDown = false;
        _isDraggingCompartment = false;
        _leftDragAttempted = false;
        if (Equals(e.Pointer.Captured, ViewportHost))
        {
            e.Pointer.Capture(null);
        }

        if (wasDragging)
        {
            _viewModel.CommitCompartmentDrag();
        }
        else
        {
            var bounds = FramebufferImage.Bounds;
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                var pos = e.GetPosition(FramebufferImage);
                _viewModel.OnViewportClick(pos.X / bounds.Width, pos.Y / bounds.Height);
            }
        }

        e.Handled = true;
    }

    private void OnViewportPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isMiddleDragging = false;
        _isLeftPointerDown = false;
        _leftDragAttempted = false;
        if (_isDraggingCompartment)
        {
            _isDraggingCompartment = false;
            _viewModel.CancelCompartmentDrag();
        }
    }

    private void OnViewportPointerWheelChanged(object? sender, PointerWheelEventArgs e) =>
        _viewModel.OnViewportWheel(e.Delta.X, e.Delta.Y);

    private void OnViewportKeyDown(object? sender, KeyEventArgs e)
    {
        var hid = MapKeyToHidUsage(e.Key);
        if (hid != 0)
        {
            var codepoint = !string.IsNullOrEmpty(e.KeySymbol) ? (uint)char.ConvertToUtf32(e.KeySymbol, 0) : 0U;
            _viewModel.OnViewportKey(hid, KeyAction.Down, MapModifiers(e.KeyModifiers), codepoint);
        }
    }

    private void OnViewportKeyUp(object? sender, KeyEventArgs e)
    {
        var hid = MapKeyToHidUsage(e.Key);
        if (hid != 0)
        {
            _viewModel.OnViewportKey(hid, KeyAction.Up, MapModifiers(e.KeyModifiers));
        }
    }

    private void OnPassphraseKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.UnlockVault();
            e.Handled = true;
        }
    }

    private void OnUnlockVaultClick(object? sender, RoutedEventArgs e) => _viewModel.UnlockVault();

    private void OnLockVaultClick(object? sender, RoutedEventArgs e) => _viewModel.LockVault();

    private void OnRotateLeftClick(object? sender, RoutedEventArgs e) => _viewModel.RotateLeft();

    private void OnRotateRightClick(object? sender, RoutedEventArgs e) => _viewModel.RotateRight();

    private void OnProfileDesktopClick(object? sender, RoutedEventArgs e) => _viewModel.SetProfile(DeviceProfile.Desktop);

    private void OnProfilePhoneClick(object? sender, RoutedEventArgs e) => _viewModel.SetProfile(DeviceProfile.Phone);

    private void OnProfileArClick(object? sender, RoutedEventArgs e) => _viewModel.SetProfile(DeviceProfile.ArPassThrough);

    private void OnThemeLightClick(object? sender, RoutedEventArgs e) => _viewModel.SetTheme(ThemeTokenSet.LightAtelier);

    private void OnThemeDarkClick(object? sender, RoutedEventArgs e) => _viewModel.SetTheme(ThemeTokenSet.DarkDrafting);

    private void OnToggleStructureClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleStructureOverlay();

    private void OnToggleNotesClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleCompanionSheet(CompanionSheetKind.Notes);

    private void OnToggleLogClick(object? sender, RoutedEventArgs e) => _viewModel.ToggleCompanionSheet(CompanionSheetKind.Log);

    private void OnFocusPersonasClick(object? sender, RoutedEventArgs e) => _viewModel.FocusPersonaPicker();

    private void OnRunVerdandiClick(object? sender, RoutedEventArgs e) => _viewModel.RunVerdandiApp();

    private void OnSaveDiskClick(object? sender, RoutedEventArgs e) => _viewModel.SaveDiskState();

    private async void OnConnectPeerClick(object? sender, RoutedEventArgs e) => await _viewModel.ConnectPeerAsync().ConfigureAwait(true);

    private async void OnPingPeerClick(object? sender, RoutedEventArgs e) => await _viewModel.PingSelectedPeerAsync().ConfigureAwait(true);

    private async void OnSendMessageClick(object? sender, RoutedEventArgs e) => await _viewModel.SendPeerMessageAsync().ConfigureAwait(true);

    private async void OnShareNoteClick(object? sender, RoutedEventArgs e) => await _viewModel.ShareSignedNoteAsync().ConfigureAwait(true);

    private static ushort MapKeyToHidUsage(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return (ushort)(0x04 + (key - Key.A));
        }

        if (key is >= Key.D1 and <= Key.D9)
        {
            return (ushort)(0x1E + (key - Key.D1));
        }

        return key switch
        {
            Key.D0 => 0x27,
            Key.Enter => 0x28,
            Key.Escape => 0x29,
            Key.Back => 0x2A,
            Key.Tab => 0x2B,
            Key.Space => 0x2C,
            Key.OemMinus => 0x2D,
            Key.OemPlus => 0x2E,
            Key.Right => 0x4F,
            Key.Left => 0x50,
            Key.Down => 0x51,
            Key.Up => 0x52,
            Key.LeftShift => 0xE1,
            Key.RightShift => 0xE5,
            Key.LeftCtrl => 0xE0,
            Key.RightCtrl => 0xE4,
            Key.LeftAlt => 0xE2,
            Key.RightAlt => 0xE6,
            _ => 0x00,
        };
    }

    private static Laeradr.Peripherals.Input.KeyModifiers MapModifiers(Avalonia.Input.KeyModifiers modifiers)
    {
        var result = Laeradr.Peripherals.Input.KeyModifiers.None;
        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LShift;
        }

        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LCtrl;
        }

        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LAlt;
        }

        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LMeta;
        }

        return result;
    }
}
