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
    private WriteableBitmap? _framebufferBitmap;
    private bool _disposed;

    public MainWindow()
        : this(new HermjollOsHostOptions())
    {
    }

    public MainWindow(HermjollOsHostOptions options)
    {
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
        _tickTimer.Stop();
        _viewModel.Display.FramePresented -= OnDisplayFramePresented;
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

        var mode = _viewModel.Display.ActiveMode;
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
        if ((long)srcStride * height > frontPixels.Length)
        {
            return;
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

            if (copyBytes <= 0 || endY <= startY || xByteOffset + copyBytes > dstStride)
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

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ViewportHost.Focus();
        var bounds = FramebufferImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        var pos = e.GetPosition(FramebufferImage);
        _viewModel.OnViewportClick(pos.X / bounds.Width, pos.Y / bounds.Height);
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
