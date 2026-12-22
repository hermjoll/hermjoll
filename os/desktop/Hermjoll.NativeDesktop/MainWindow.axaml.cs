using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;

namespace Hermjoll.NativeDesktop;

/// <summary>
/// Hardware-only Avalonia display &amp; HID window presenting <see cref="DisplayEdgeActor"/>'s
/// pure-managed RGBA8888 framebuffer directly from <see cref="NativeMachineHost"/>.
/// ZERO C# OS logic and ZERO host OS UI chrome (ADR-002 Section 3.2).
/// </summary>
internal sealed partial class MainWindow : Window, IDisposable
{
    private readonly NativeDesktopOptions _options;
    private readonly NativeMachineHost _machine;
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _resizeDebounceTimer;
    private WriteableBitmap? _framebufferBitmap;
    private uint _pendingWidth;
    private uint _pendingHeight;
    private bool _hasPendingResize;
    private bool _isLeftDragging;
    private bool _isMiddleDragging;
    private Point _lastPointerPos;
    private volatile bool _disposed;

    public MainWindow()
        : this(new NativeDesktopOptions())
    {
    }

    public MainWindow(NativeDesktopOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;

        _resizeDebounceTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, OnResizeDebounceTick);
        _tickTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) =>
        {
            if (!_disposed)
            {
                _machine!.StepFrameTick();
            }
        });

        try
        {
            InitializeComponent();

            ReplayLog? replayInput = null;
            if (!string.IsNullOrWhiteSpace(options.ReplayPath))
            {
                replayInput = NativeReplayCodec.LoadFromFile(options.ReplayPath);
            }

            _machine = new NativeMachineHost(new NativeMachineConfig(
                Profile: options.MeshProfile,
                DiskImagePath: options.DiskImagePath,
                UdpPort: options.UdpPort,
                EnableReplayRecording: !string.IsNullOrWhiteSpace(options.RecordReplayPath),
                ReplayInput: replayInput,
                EnableAutoUdpDiscovery: true,
                BootstrapPeers: options.PeerEndPoints,
                RelayEndPoints: options.RelayEndPoints.Count > 0 ? options.RelayEndPoints : null));

            Title = BuildWindowTitle(options.MeshProfile, _machine.BoundUdpPort);

            var hnbiBytes = File.ReadAllBytes(options.BootImagePath);
            var trustAnchor = NativeDesktopOptions.LoadTrustAnchorFromFile(options.TrustAnchorPath);
            var boot = _machine.BootFromSignedImage(hnbiBytes, trustAnchor);
            if (!boot.Succeeded)
            {
                throw new InvalidOperationException($"Signed HNBI boot verification failed: {boot.ErrorReason}");
            }

            _machine.Display.FramePresented += OnDisplayFramePresented;
            Opened += OnWindowOpened;
            Closed += OnWindowClosed;

            BlitFramebufferToBitmap(hasDirtyRect: false, dirtyRect: default);
            _tickTimer.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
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

        if (_machine is not null)
        {
            _machine.Display.FramePresented -= OnDisplayFramePresented;
            try
            {
                if (!string.IsNullOrWhiteSpace(_options.RecordReplayPath))
                {
                    try
                    {
                        NativeReplayCodec.SaveToFile(_options.RecordReplayPath, _machine.ExportReplayLog());
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        Console.Error.WriteLine($"Failed to save replay log '{_options.RecordReplayPath}': {ex.Message}");
                    }
                }
            }
            finally
            {
                _machine.Dispose();
            }
        }

        if (FramebufferImage is not null)
        {
            FramebufferImage.Source = null;
        }

        _framebufferBitmap?.Dispose();
        _framebufferBitmap = null;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        ViewportHost?.Focus();

        var primary = Screens?.Primary;
        if (primary is null || !double.IsFinite(primary.Scaling) || primary.Scaling <= 0)
        {
            return;
        }

        var workingArea = primary.WorkingArea;
        var maxLogicalW = workingArea.Width / primary.Scaling;
        var maxLogicalH = workingArea.Height / primary.Scaling;
        if (!double.IsFinite(maxLogicalW) || !double.IsFinite(maxLogicalH) || maxLogicalW < 320 || maxLogicalH < 240)
        {
            return;
        }

        if (Width > maxLogicalW)
        {
            Width = Math.Max(320.0, Math.Floor(maxLogicalW));
        }

        if (Height > maxLogicalH)
        {
            Height = Math.Max(240.0, Math.Floor(maxLogicalH));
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

        _machine.Display.CopyFrontBufferSnapshot(out var mode, out var frontPixels);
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
            var startX = hasDirtyRect ? (int)Math.Min((ulong)dirtyRect.X, (ulong)width) : 0;
            var startY = hasDirtyRect ? (int)Math.Min((ulong)dirtyRect.Y, (ulong)height) : 0;
            var endX = hasDirtyRect ? (int)Math.Min((ulong)dirtyRect.X + dirtyRect.Width, (ulong)width) : width;
            var endY = hasDirtyRect ? (int)Math.Min((ulong)dirtyRect.Y + dirtyRect.Height, (ulong)height) : height;
            if (endX < startX || endY < startY)
            {
                return;
            }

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
        if (_disposed || !double.IsFinite(e.NewSize.Width) || !double.IsFinite(e.NewSize.Height))
        {
            return;
        }

        var targetW = (uint)((int)Math.Clamp(Math.Round(e.NewSize.Width), 320.0, 1920.0) & ~1);
        var targetH = (uint)((int)Math.Clamp(Math.Round(e.NewSize.Height), 240.0, 1080.0) & ~1);
        if (_hasPendingResize && targetW == _pendingWidth && targetH == _pendingHeight)
        {
            return;
        }

        _pendingWidth = targetW;
        _pendingHeight = targetH;
        _hasPendingResize = true;
        _resizeDebounceTimer.Stop();
        _resizeDebounceTimer.Start();
    }

    private void OnResizeDebounceTick(object? sender, EventArgs e)
    {
        _resizeDebounceTimer.Stop();
        if (_disposed || !_hasPendingResize)
        {
            return;
        }

        _hasPendingResize = false;
        _machine.ResizeDisplay(_pendingWidth, _pendingHeight);
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        ViewportHost.Focus();
        var pos = e.GetPosition(ViewportHost);
        if (!double.IsFinite(pos.X) || !double.IsFinite(pos.Y))
        {
            return;
        }

        var props = e.GetCurrentPoint(ViewportHost).Properties;
        var buttons = PackButtons(props) | (PackKeyModifiers(e.KeyModifiers) << 8);
        _lastPointerPos = pos;
        if (props.IsLeftButtonPressed)
        {
            _isLeftDragging = true;
            e.Pointer.Capture(ViewportHost);
        }

        if (props.IsMiddleButtonPressed)
        {
            _isMiddleDragging = true;
            e.Pointer.Capture(ViewportHost);
        }

        var (px, py) = MapToFramebufferCoords(pos);
        _machine.InjectPointerEvent(NativeMachineHost.EventPointerDown, px, py, buttons);
        e.Handled = true;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var pos = e.GetPosition(ViewportHost);
        if (!double.IsFinite(pos.X) || !double.IsFinite(pos.Y))
        {
            return;
        }

        var props = e.GetCurrentPoint(ViewportHost).Properties;
        var buttons = PackButtons(props);
        var rawDx = pos.X - _lastPointerPos.X;
        var rawDy = pos.Y - _lastPointerPos.Y;
        var dx = double.IsFinite(rawDx) ? (int)Math.Clamp(Math.Round(rawDx), -10_000.0, 10_000.0) : 0;
        var dy = double.IsFinite(rawDy) ? (int)Math.Clamp(Math.Round(rawDy), -10_000.0, 10_000.0) : 0;
        _lastPointerPos = pos;

        var leftActive = _isLeftDragging || props.IsLeftButtonPressed;
        var middleActive = _isMiddleDragging || props.IsMiddleButtonPressed;
        if (leftActive || middleActive)
        {
            var effectiveButtons = buttons;
            if (leftActive)
            {
                effectiveButtons |= 1u;
            }

            if (middleActive)
            {
                effectiveButtons |= 4u;
            }

            var (px, py) = MapToFramebufferCoords(pos);
            _machine.InjectPointerEvent(NativeMachineHost.EventPointerMove, px, py, effectiveButtons, dx, dy);
            e.Handled = true;
        }
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var pos = e.GetPosition(ViewportHost);
        if (!double.IsFinite(pos.X) || !double.IsFinite(pos.Y))
        {
            pos = _lastPointerPos;
        }

        var props = e.GetCurrentPoint(ViewportHost).Properties;
        if (_isLeftDragging && !props.IsLeftButtonPressed)
        {
            _isLeftDragging = false;
        }

        if (_isMiddleDragging && !props.IsMiddleButtonPressed)
        {
            _isMiddleDragging = false;
        }

        if (!_isLeftDragging && !_isMiddleDragging && Equals(e.Pointer.Captured, ViewportHost))
        {
            e.Pointer.Capture(null);
        }

        var (px, py) = MapToFramebufferCoords(pos);
        _machine.InjectPointerEvent(NativeMachineHost.EventPointerUp, px, py, PackButtons(props));
        e.Handled = true;
    }

    private void OnViewportPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (_isLeftDragging || _isMiddleDragging)
        {
            _isLeftDragging = false;
            _isMiddleDragging = false;
            var (px, py) = MapToFramebufferCoords(_lastPointerPos);
            _machine.InjectPointerEvent(NativeMachineHost.EventPointerUp, px, py, 0u);
        }
    }

    private void OnViewportPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_disposed || !double.IsFinite(e.Delta.Y))
        {
            return;
        }

        var pos = e.GetPosition(ViewportHost);
        if (!double.IsFinite(pos.X) || !double.IsFinite(pos.Y))
        {
            return;
        }

        var (px, py) = MapToFramebufferCoords(pos);
        var wheelDelta = (int)Math.Clamp(Math.Round(e.Delta.Y * 120.0), -10_000.0, 10_000.0);
        _machine.InjectPointerEvent(NativeMachineHost.EventPointerWheel, px, py, wheelDeltaY: wheelDelta);
        e.Handled = true;
    }

    private void OnViewportKeyDown(object? sender, KeyEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var mods = PackKeyModifiers(e.KeyModifiers);
        var (keyCode, codepoint) = MapKey(e);
        _machine.InjectKeyEvent(keyCode, codepoint, isPressed: true, modifiers: mods);
        e.Handled = true;
    }

    private void OnViewportKeyUp(object? sender, KeyEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var mods = PackKeyModifiers(e.KeyModifiers);
        var (keyCode, codepoint) = MapKey(e);
        _machine.InjectKeyEvent(keyCode, codepoint, isPressed: false, modifiers: mods);
        e.Handled = true;
    }

    private (int X, int Y) MapToFramebufferCoords(Point pos)
    {
        var bounds = FramebufferImage.Bounds;
        var mode = _machine.Display.ActiveMode;
        if (!double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0)
        {
            var rawX = double.IsFinite(pos.X) ? (int)Math.Clamp(Math.Round(pos.X), 0.0, mode.Width) : 0;
            var rawY = double.IsFinite(pos.Y) ? (int)Math.Clamp(Math.Round(pos.Y), 0.0, mode.Height) : 0;
            return (rawX, rawY);
        }

        var scaledX = (pos.X / bounds.Width) * mode.Width;
        var scaledY = (pos.Y / bounds.Height) * mode.Height;
        var x = double.IsFinite(scaledX) ? (int)Math.Clamp(Math.Round(scaledX), 0.0, mode.Width) : 0;
        var y = double.IsFinite(scaledY) ? (int)Math.Clamp(Math.Round(scaledY), 0.0, mode.Height) : 0;
        return (x, y);
    }

    private static uint PackButtons(PointerPointProperties props)
    {
        uint mask = 0;
        if (props.IsLeftButtonPressed)
        {
            mask |= 1u;
        }

        if (props.IsRightButtonPressed)
        {
            mask |= 2u;
        }

        if (props.IsMiddleButtonPressed)
        {
            mask |= 4u;
        }

        return mask;
    }

    private static uint PackKeyModifiers(KeyModifiers mods)
    {
        uint mask = 0;
        if (mods.HasFlag(KeyModifiers.Shift))
        {
            mask |= 1u;
        }

        if (mods.HasFlag(KeyModifiers.Control))
        {
            mask |= 2u;
        }

        if (mods.HasFlag(KeyModifiers.Alt))
        {
            mask |= 4u;
        }

        if (mods.HasFlag(KeyModifiers.Meta))
        {
            mask |= 8u;
        }

        return mask;
    }

    internal static string BuildWindowTitle(ChipProfileKind profile, int boundUdpPort)
    {
        var gridLabel = profile switch
        {
            ChipProfileKind.CompactTest => "4x4",
            ChipProfileKind.DesktopNative => "8x8",
            ChipProfileKind.HighScale => "16x16",
            _ => profile.ToString(),
        };

        return boundUdpPort > 0
            ? $"HermjollOS Native (Laeradr {gridLabel}) [UDP :{boundUdpPort.ToString(CultureInfo.InvariantCulture)}]"
            : $"HermjollOS Native (Laeradr {gridLabel})";
    }

    private static (uint KeyCode, uint Codepoint) MapKey(KeyEventArgs e) =>
        MapKey(e.Key, e.KeyModifiers, e.KeySymbol);

    internal static (uint KeyCode, uint Codepoint) MapKey(Key key, KeyModifiers mods, string? keySymbol = null)
    {
        switch (key)
        {
            case Key.Tab:
                return (9u, 0u);
            case Key.Enter:
                return (13u, 0u);
            case Key.Escape:
                return (27u, 0u);
            case Key.Back:
                return (8u, 0u);
            case Key.Left:
                return (37u, 0u);
            case Key.Up:
                return (38u, 0u);
            case Key.Right:
                return (39u, 0u);
            case Key.Down:
                return (40u, 0u);
            case Key.LeftAlt:
            case Key.RightAlt:
                return (18u, 0u);
        }

        var keyCode = ResolveHardwareKeyCode(key);

        if (mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Meta))
        {
            return (keyCode, 0u);
        }

        if (!string.IsNullOrEmpty(keySymbol) && keySymbol.Length == 1 && keySymbol[0] is >= ' ' and <= '~')
        {
            return (keyCode, keySymbol[0]);
        }

        var shift = mods.HasFlag(KeyModifiers.Shift);
        if (key is >= Key.A and <= Key.Z)
        {
            var upper = (uint)('A' + (key - Key.A));
            var cp = shift ? upper : (uint)('a' + (key - Key.A));
            return (upper, cp);
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            var digitIndex = key - Key.D0;
            const string shiftedDigits = ")!@#$%^&*(";
            var cp = shift ? (uint)shiftedDigits[digitIndex] : (uint)('0' + digitIndex);
            return ((uint)('0' + digitIndex), cp);
        }

        if (key == Key.Space)
        {
            return (32u, 32u);
        }

        var oemCodepoint = key switch
        {
            Key.OemMinus => shift ? '_' : '-',
            Key.OemPlus => shift ? '+' : '=',
            Key.OemPeriod => shift ? '>' : '.',
            Key.OemComma => shift ? '<' : ',',
            Key.OemQuestion => shift ? '?' : '/',
            Key.OemSemicolon => shift ? ':' : ';',
            Key.OemQuotes => shift ? '"' : '\'',
            Key.OemOpenBrackets => shift ? '{' : '[',
            Key.OemCloseBrackets => shift ? '}' : ']',
            Key.OemPipe => shift ? '|' : '\\',
            Key.OemTilde => shift ? '~' : '`',
            _ => '\0',
        };

        return oemCodepoint != '\0' ? (keyCode, (uint)oemCodepoint) : (keyCode, 0u);
    }

    private static uint ResolveHardwareKeyCode(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return (uint)('A' + (key - Key.A));
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            return (uint)('0' + (key - Key.D0));
        }

        if (key == Key.Space)
        {
            return 32u;
        }

        // Offset non-alphanumeric Avalonia Key enum values above ASCII so they never collide with
        // explicit control/navigation key codes (8, 9, 13, 18, 27, 37..40).
        return 0x1000u + (uint)key;
    }
}
