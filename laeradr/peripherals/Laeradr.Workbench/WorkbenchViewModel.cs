using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Hermjoll.OS.Host;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;

namespace Laeradr.Workbench;

internal sealed record SpectrumBandItem(int Index, double NormalizedLevel, double BarHeight)
{
    public string Label => string.Create(CultureInfo.InvariantCulture, $"B{Index}");
}

internal sealed record TileHeatmapItem(
    ushort TileId,
    ulong Interactions,
    int LiveSlots,
    ulong CrossTileMessages,
    double ActivityIntensity)
{
    public string Label => string.Create(CultureInfo.InvariantCulture, $"T{TileId}: {Interactions} ops");
}

/// <summary>
/// UI-independent, headless-testable state model for the Laeradr Avalonia simulator workbench.
/// Wires a 4x4 <see cref="ChipSimulator"/>, <see cref="PeripheralBus"/>, Display framebuffer,
/// Keyboard, Pointer, 6-Axis Virtual IMU, and Dual-Mode NIC (Virtual Switch / UDP Encap).
/// </summary>
internal sealed class WorkbenchViewModel : INotifyPropertyChanged, IDisposable
{
    public const ulong PrimaryNicHwAddr = 0x0000_4845_524D_0001UL;
    public const ulong PeerNicHwAddr = 0x0000_4845_524D_0002UL;
    private const uint HostDriverSinkActorId = 70_000;

    private readonly Action<Action> _uiDispatcher;
    private readonly CapabilityToken _hostSinkCap;
    private readonly CapabilityToken _displayCap;
    private readonly CapabilityToken _keyboardCap;
    private readonly CapabilityToken _pointerCap;
    private readonly CapabilityToken _imuCap;
    private readonly CapabilityToken _primaryNicCap;
    private readonly CapabilityToken _peerNicCap;
    private readonly CapabilityToken _audioDspCap;
    private readonly AudioInputCap _audioDemoInputCap;
    private readonly AudioTapCap _audioMasterTapCap;
    private readonly BufferCap _audioInputBuffer;
    private readonly BufferCap _audioTapBuffer;
    private readonly BufferCap _primaryTxBuffer;
    private readonly BufferCap _peerRxBuffer;
    private ulong _audioDemoPhase;
    private ulong _audioQuantaProcessed;
    private string _audioMeterReadout = "Peak L/R: -inf / -inf dBFS | RMS: -inf";
    private string _audioWaveformReadout = "Tap waveform: idle";
    private bool _isHostAudioBridgeEnabled;
    private bool _isAudioOutputConnected = true;

    private BufferCap _activeFramebuffer;
    private UdpEncapBackend? _udpBackendA;
    private UdpEncapBackend? _udpBackendB;
    private NicEdgeActor? _udpNicA;
    private NicEdgeActor? _udpNicB;
    private CapabilityToken _udpNicACap;
    private CapabilityToken _udpNicBCap;
    private BufferCap _udpTxBuffer;
    private BufferCap _udpRxBuffer;

    private double _imuPitchDegrees;
    private double _imuRollDegrees;
    private double _imuYawDegrees;
    private double _imuGyroX;
    private double _imuGyroY;
    private double _imuGyroZ;
    private float _imuAccelX;
    private float _imuAccelY;
    private float _imuAccelZ = ImuEdgeActor.StandardGravityMps2;

    private bool _isRelativePointerMode;
    private bool _isSwitchPartitioned;
    private bool _useUdpBackend;
    private double _lastViewportPointerX;
    private double _lastViewportPointerY;
    private bool _hasLastPointerPos;

    private ulong _presentedFrames;
    private ulong _dirtyRectUpdates;
    private ulong _capturedKeyCount;
    private ulong _capturedPointerEventCount;
    private ulong _imuSampleCount;
    private ulong _totalInteractions;
    private ulong _globalStep;
    private ulong _manifestEpoch;
    private ulong _nicTxFrames;
    private ulong _nicRxFrames;
    private ulong _nicDroppedFrames;
    private string _framebufferSha256 = string.Empty;
    private string _statusMessage = "Ready";
    private int _extraDeviceCounter = 1;
    private int _demoFrameCounter;
    private HermjollOsHostSession? _osSession;
    private string _osVaultPassphraseInput = "hermjoll";
    private string _osDataDirectoryInput = string.Empty;
    private string _osPeerEndPointInput = "127.0.0.1:4319";
    private string _osPeerMessageInput = "Hello from Laeradr Workbench HermjollOS!";
    private ConnectedPeerInfo? _selectedOsPeer;
    private bool _disposed;

    public WorkbenchViewModel(Action<Action>? uiDispatcher = null)
    {
        _uiDispatcher = uiDispatcher ?? (static action => action());
        var container = BuildWorkbenchDemoContainer();
        Simulator = new ChipSimulator(
            container,
            new SimulatorConfig(
                MeshWidth: 4,
                MeshHeight: 4,
                SlotsPerTile: 2048,
                ActiveQueueCapacity: 512,
                ValidateContainer: true,
                EnableSpilling: false));

        for (ushort t = 0; t < Simulator.TileCount; t++)
        {
            Simulator.GetTile(t).LoadEntryTemplate(0, regionId: 0);
        }

        Bus = new PeripheralBus(Simulator);
        VirtualSwitch = new VirtualSwitchBackend(Simulator.Router.FaultInjector);
        _hostSinkCap = Bus.RegisterSink(HostDriverSinkActorId, hostTileId: 0, onEvent: OnHostSinkEvent);

        // Subscribe to DeviceDirectory hot-plug notifications before listing/attaching extra devices.
        Bus.Send(
            Bus.RootDirectoryCap,
            PeripheralCommandIds.Subscribe,
            PeripheralBus.PackSubscribeArg(DeviceDirectoryStreamMask.All, 128),
            _hostSinkCap.ToBytes());

        Display = new DisplayEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Bus.Buffers, Bus.Clock, edgeTileId: 0);
        Keyboard = new KeyboardEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Bus.Clock, edgeTileId: 0);
        PointerDevice = new PointerEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Bus.Clock, edgeTileId: 0);
        Imu = new ImuEdgeActor(Bus.Directory.AllocatePeripheralActorId(), Bus.Clock, edgeTileId: 0);
        PrimaryNic = new NicEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            PrimaryNicHwAddr,
            Bus.Buffers,
            Bus.Clock,
            VirtualSwitch,
            edgeTileId: 0,
            name: "VirtualNic0");
        PeerNic = new NicEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            PeerNicHwAddr,
            Bus.Buffers,
            Bus.Clock,
            VirtualSwitch,
            edgeTileId: 1,
            name: "PeerNic1");
        AudioVirtualBackend = new VirtualAudioClockBackend();
        AudioHostBridge = new HostAudioBridgeBackend(AudioVirtualBackend);
        AudioDsp = new AudioDspEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Buffers,
            Bus.Clock,
            AudioHostBridge,
            edgeTileId: 0,
            name: "AudioDsp0");

        var dispDesc = Bus.AttachPeripheral(Display);
        var kbdDesc = Bus.AttachPeripheral(Keyboard);
        var ptrDesc = Bus.AttachPeripheral(PointerDevice);
        var imuDesc = Bus.AttachPeripheral(Imu);
        var nic0Desc = Bus.AttachPeripheral(PrimaryNic);
        var nic1Desc = Bus.AttachPeripheral(PeerNic);
        var audioDesc = Bus.AttachPeripheral(AudioDsp);

        _displayCap = ClaimCapability(dispDesc.DeviceId);
        _keyboardCap = ClaimCapability(kbdDesc.DeviceId);
        _pointerCap = ClaimCapability(ptrDesc.DeviceId);
        _imuCap = ClaimCapability(imuDesc.DeviceId);
        _primaryNicCap = ClaimCapability(nic0Desc.DeviceId);
        _peerNicCap = ClaimCapability(nic1Desc.DeviceId);
        _audioDspCap = ClaimCapability(audioDesc.DeviceId);

        // Subscribe to all peripheral streams with generous credit windows.
        SubscribeDevice(_displayCap, DisplayStreamMask.All, 128);
        SubscribeDevice(_keyboardCap, KeyboardStreamMask.KeyEvents, 128);
        SubscribeDevice(_pointerCap, PointerStreamMask.All, 256);
        SubscribeDevice(_imuCap, ImuStreamMask.Samples, 128);
        SubscribeDevice(_primaryNicCap, NicStreamMask.All, 128);
        SubscribeDevice(_peerNicCap, NicStreamMask.All, 128);
        SubscribeDevice(_audioDspCap, AudioStreamMask.Metering | AudioStreamMask.EndpointEvents | AudioStreamMask.XRunTelemetry, 256);

        // Initialize Audio DSP graph: InputStream -> OutputBus + PostLimiter TapNode
        var outNodeResp = Bus.Send(
            _audioDspCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar, VirtualAudioClockBackend.DefaultOutputEndpointId).Encode());
        AudioNodeInfo.TryDecode(outNodeResp.PayloadBytes.Span, out var outNodeInfo);

        var inNodeResp = Bus.Send(
            _audioDspCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.InputStream, 2, SampleFormat.Float32Planar).Encode());
        AudioNodeInfo.TryDecode(inNodeResp.PayloadBytes.Span, out var inNodeInfo);

        var tapNodeResp = Bus.Send(
            _audioDspCap,
            AudioDspCommand.CreateNode,
            payload: new CreateNodeRequest(AudioNodeKind.TapNode, 2, SampleFormat.Float32Planar, outNodeInfo.NodeId, TapPoint.PostLimiter).Encode());
        AudioNodeInfo.TryDecode(tapNodeResp.PayloadBytes.Span, out var tapNodeInfo);

        Bus.Send(
            _audioDspCap,
            AudioDspCommand.SetRoute,
            payload: new SetRouteRequest(inNodeInfo.NodeId, outNodeInfo.NodeId, GainLinear: 0.7f, Pan: 0.0f, RampFrames: 0).Encode());

        _audioDemoInputCap = new AudioInputCap(Bus, AudioDsp, _audioDspCap, inNodeInfo.NodeId, inNodeInfo.Generation);
        _audioMasterTapCap = new AudioTapCap(Bus, AudioDsp, _audioDspCap, tapNodeInfo.NodeId, tapNodeInfo.Generation, allowRawBuffers: true);
        _audioMasterTapCap.ConfigureMetering(intervalQuanta: 1, includeSpectrum: true);

        var inBufResp = _audioDemoInputCap.AllocAudioBuffer(AudioDsp.QuantumFrames, 2, SampleFormat.Float32Planar);
        BufferCap.TryReadFrom(inBufResp.PayloadBytes.Span, out _audioInputBuffer);
        var tapBufResp = _audioMasterTapCap.AllocAudioBuffer(AudioDsp.QuantumFrames, 2, SampleFormat.Float32Planar);
        BufferCap.TryReadFrom(tapBufResp.PayloadBytes.Span, out _audioTapBuffer);

        for (var i = 0; i < AudioDspConstants.SpectrumBandCount; i++)
        {
            AudioSpectrumBands.Add(new SpectrumBandItem(i, 0.0, 2.0));
        }

        // Configure 6-axis IMU to 60 Hz default simulator rate.
        Bus.Send(
            _imuCap,
            InputCommandIds.ConfigureImu,
            payload: new ImuConfig(SampleRateHz: 60, AccelRangeG: 8, GyroRangeDps: 1000).Encode());

        // Allocate initial framebuffer and NIC packet buffers.
        _activeFramebuffer = AllocateFramebufferForActiveMode();
        _primaryTxBuffer = AllocateNicBuffer(_primaryNicCap, 1536);
        _peerRxBuffer = AllocateNicBuffer(_peerNicCap, 1536);
        Bus.Send(_peerNicCap, NicCommandIds.PostRxBuffer, payload: _peerRxBuffer.ToBytes());

        ApplyImuSensorState();
        RefreshDevices();
        RefreshTileHeatmap();
        RenderDemoFrame(useDirtyRect: false);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? ActiveDisplayChanged;

    public HermjollOsHostSession? OsSession => _osSession;

    public bool IsOsBooted => _osSession is not null;

    public string OsBootButtonLabel => IsOsBooted ? "Shut Down HermjollOS" : "Boot HermjollOS";

    public bool IsOsVaultLocked => _osSession is not null && !_osSession.IsVaultUnlocked;

    public bool IsOsVaultUnlocked => _osSession is not null && _osSession.IsVaultUnlocked;

    public string OsEndpointSummary => _osSession is null
        ? "Bare-metal hardware mode"
        : string.IsNullOrWhiteSpace(_osSession.PersistentDirectory)
            ? $"{_osSession.MachineName} @ UDP {_osSession.LocalUdpEndPoint} [{_osSession.FlipNodeId.ToString()[..12]}] (RAM)"
            : $"{_osSession.MachineName} @ UDP {_osSession.LocalUdpEndPoint} [{_osSession.FlipNodeId.ToString()[..12]}] (Disk Boot #{_osSession.BootCount})";

    public string OsDataDirectoryInput
    {
        get => _osDataDirectoryInput;
        set => SetField(ref _osDataDirectoryInput, value);
    }

    public string OsVaultPassphraseInput
    {
        get => _osVaultPassphraseInput;
        set => SetField(ref _osVaultPassphraseInput, value);
    }

    public string OsPeerEndPointInput
    {
        get => _osPeerEndPointInput;
        set => SetField(ref _osPeerEndPointInput, value);
    }

    public string OsPeerMessageInput
    {
        get => _osPeerMessageInput;
        set => SetField(ref _osPeerMessageInput, value);
    }

    public ConnectedPeerInfo? SelectedOsPeer
    {
        get => _selectedOsPeer;
        set => SetField(ref _selectedOsPeer, value);
    }

    public ObservableCollection<ConnectedPeerInfo> OsPeers { get; } = [];

    public ObservableCollection<PeerFeedEntry> OsPeerFeed { get; } = [];

    public DisplayEdgeActor ActiveDisplay => _osSession?.Display ?? Display;

    public ChipSimulator Simulator { get; }

    public PeripheralBus Bus { get; }

    public VirtualSwitchBackend VirtualSwitch { get; }

    public DisplayEdgeActor Display { get; }

    public KeyboardEdgeActor Keyboard { get; }

    public PointerEdgeActor PointerDevice { get; }

    public ImuEdgeActor Imu { get; }

    public NicEdgeActor PrimaryNic { get; }

    public NicEdgeActor PeerNic { get; }

    public VirtualAudioClockBackend AudioVirtualBackend { get; }

    public HostAudioBridgeBackend AudioHostBridge { get; }

    public AudioDspEdgeActor AudioDsp { get; }

    public ObservableCollection<DeviceDescriptor> Devices { get; } = [];

    public ObservableCollection<TileHeatmapItem> TileHeatmap { get; } = [];

    public ObservableCollection<SpectrumBandItem> AudioSpectrumBands { get; } = [];

    public ulong AudioQuantaProcessed
    {
        get => _audioQuantaProcessed;
        private set => SetField(ref _audioQuantaProcessed, value);
    }

    public string AudioMeterReadout
    {
        get => _audioMeterReadout;
        private set => SetField(ref _audioMeterReadout, value);
    }

    public string AudioWaveformReadout
    {
        get => _audioWaveformReadout;
        private set => SetField(ref _audioWaveformReadout, value);
    }

    public bool IsHostAudioBridgeEnabled
    {
        get => _isHostAudioBridgeEnabled;
        private set => SetField(ref _isHostAudioBridgeEnabled, value);
    }

    public bool IsAudioOutputConnected
    {
        get => _isAudioOutputConnected;
        private set => SetField(ref _isAudioOutputConnected, value);
    }

    public string AudioBackendMode => _isHostAudioBridgeEnabled ? "HostAudioBridge (Live Ring)" : "VirtualClock (Headless)";

    public uint DisplayWidth => ActiveDisplay.ActiveMode.Width;

    public uint DisplayHeight => ActiveDisplay.ActiveMode.Height;

    public ulong PresentedFrames
    {
        get => _presentedFrames;
        private set => SetField(ref _presentedFrames, value);
    }

    public ulong DirtyRectUpdates
    {
        get => _dirtyRectUpdates;
        private set => SetField(ref _dirtyRectUpdates, value);
    }

    public string FramebufferSha256
    {
        get => _framebufferSha256;
        private set => SetField(ref _framebufferSha256, value);
    }

    public bool IsRelativePointerMode
    {
        get => _isRelativePointerMode;
        set
        {
            if (_isRelativePointerMode == value)
            {
                return;
            }

            var mode = value ? PointerMode.Relative : PointerMode.Absolute;
            var resp = Bus.Send(_pointerCap, InputCommandIds.SetPointerMode, argument: (ulong)mode);
            if (resp.Succeeded)
            {
                _isRelativePointerMode = value;
                _hasLastPointerPos = false;
                OnPropertyChanged();
                StatusMessage = value
                    ? "Pointer mode: Relative (press Ctrl+Alt+G to release capture)"
                    : "Pointer mode: Absolute";
            }
        }
    }

    public ulong CapturedKeyCount
    {
        get => _capturedKeyCount;
        private set => SetField(ref _capturedKeyCount, value);
    }

    public ulong CapturedPointerEventCount
    {
        get => _capturedPointerEventCount;
        private set => SetField(ref _capturedPointerEventCount, value);
    }

    public double ImuPitchDegrees
    {
        get => _imuPitchDegrees;
        set
        {
            if (SetField(ref _imuPitchDegrees, Math.Clamp(value, -180.0, 180.0)))
            {
                ApplyImuSensorState();
            }
        }
    }

    public double ImuRollDegrees
    {
        get => _imuRollDegrees;
        set
        {
            if (SetField(ref _imuRollDegrees, Math.Clamp(value, -180.0, 180.0)))
            {
                ApplyImuSensorState();
            }
        }
    }

    public double ImuYawDegrees
    {
        get => _imuYawDegrees;
        set
        {
            if (SetField(ref _imuYawDegrees, Math.Clamp(value, -180.0, 180.0)))
            {
                ApplyImuSensorState();
            }
        }
    }

    public double ImuGyroX
    {
        get => _imuGyroX;
        set
        {
            if (SetField(ref _imuGyroX, Math.Clamp(value, -10.0, 10.0)))
            {
                ApplyImuSensorState();
            }
        }
    }

    public double ImuGyroY
    {
        get => _imuGyroY;
        set
        {
            if (SetField(ref _imuGyroY, Math.Clamp(value, -10.0, 10.0)))
            {
                ApplyImuSensorState();
            }
        }
    }

    public double ImuGyroZ
    {
        get => _imuGyroZ;
        set
        {
            if (SetField(ref _imuGyroZ, Math.Clamp(value, -10.0, 10.0)))
            {
                ApplyImuSensorState();
            }
        }
    }

    public float ImuAccelX => _imuAccelX;

    public float ImuAccelY => _imuAccelY;

    public float ImuAccelZ => _imuAccelZ;

    public ulong ImuSampleCount
    {
        get => _imuSampleCount;
        private set => SetField(ref _imuSampleCount, value);
    }

    public string ImuReadout => string.Create(
        CultureInfo.InvariantCulture,
        $"Accel (m/s²): ({_imuAccelX:F2}, {_imuAccelY:F2}, {_imuAccelZ:F2}) | Gyro (rad/s): ({_imuGyroX:F2}, {_imuGyroY:F2}, {_imuGyroZ:F2})");

    public ulong GlobalStep
    {
        get => _globalStep;
        private set => SetField(ref _globalStep, value);
    }

    public ulong TotalInteractions
    {
        get => _totalInteractions;
        private set => SetField(ref _totalInteractions, value);
    }

    public ulong ManifestEpoch
    {
        get => _manifestEpoch;
        private set => SetField(ref _manifestEpoch, value);
    }

    public string NicBackendMode => _osSession is not null
        ? $"HermjollOS Live UDP ({_osSession.LocalUdpEndPoint})"
        : (_useUdpBackend ? "UdpEncap (Loopback)" : "VirtualSwitch (L2)");

    public bool IsSwitchPartitioned
    {
        get => _isSwitchPartitioned;
        private set => SetField(ref _isSwitchPartitioned, value);
    }

    public ulong NicTxFrames
    {
        get => _nicTxFrames;
        private set => SetField(ref _nicTxFrames, value);
    }

    public ulong NicRxFrames
    {
        get => _nicRxFrames;
        private set => SetField(ref _nicRxFrames, value);
    }

    public ulong NicDroppedFrames
    {
        get => _nicDroppedFrames;
        private set => SetField(ref _nicDroppedFrames, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public void RenderDemoFrame(bool useDirtyRect = false)
    {
        if (_osSession is not null)
        {
            var report = _osSession.RenderNow();
            PresentedFrames++;
            FramebufferSha256 = report.FramebufferSha256.ToString()[..16];
            return;
        }

        var mode = Display.ActiveMode;
        var expectedBytes = (ulong)mode.StrideBytes * mode.Height;
        if (_activeFramebuffer.ByteLength < expectedBytes
            || !Bus.Buffers.TryGetComputeSpan(_activeFramebuffer, requireWrite: true, out var span, out _))
        {
            _activeFramebuffer = AllocateFramebufferForActiveMode();
            if (!Bus.Buffers.TryGetComputeSpan(_activeFramebuffer, requireWrite: true, out span, out _))
            {
                return;
            }
        }

        _demoFrameCounter++;
        var width = (int)mode.Width;
        var height = (int)mode.Height;
        var stride = (int)mode.StrideBytes;
        var phase = _demoFrameCounter * 7;

        DirtyRect dirtyRect = default;
        if (useDirtyRect && width >= 128 && height >= 128)
        {
            var boxW = Math.Min(192, width / 4);
            var boxH = Math.Min(128, height / 4);
            var boxX = (_demoFrameCounter * 23) % Math.Max(1, width - boxW);
            var boxY = (_demoFrameCounter * 17) % Math.Max(1, height - boxH);
            dirtyRect = new DirtyRect((uint)boxX, (uint)boxY, (uint)boxW, (uint)boxH);

            for (var y = boxY; y < boxY + boxH; y++)
            {
                var rowOffset = y * stride;
                for (var x = boxX; x < boxX + boxW; x++)
                {
                    var p = rowOffset + (x * 4);
                    span[p] = (byte)((x + phase) & 0xFF);
                    span[p + 1] = (byte)((y + (phase * 2)) & 0xFF);
                    span[p + 2] = 0xE0;
                    span[p + 3] = 0xFF;
                }
            }
        }
        else
        {
            for (var y = 0; y < height; y++)
            {
                var rowOffset = y * stride;
                var yNorm = (byte)((y * 255) / Math.Max(1, height - 1));
                for (var x = 0; x < width; x++)
                {
                    var p = rowOffset + (x * 4);
                    var xNorm = (byte)((x * 255) / Math.Max(1, width - 1));
                    var checker = (((x >> 5) ^ (y >> 5)) & 1) == 0 ? 18 : 0;
                    span[p] = (byte)Math.Min(255, ((xNorm + phase) & 0xFF) / 2 + checker);
                    span[p + 1] = (byte)Math.Min(255, (yNorm / 2) + 32 + checker);
                    span[p + 2] = (byte)Math.Min(255, 110 + (xNorm / 3) + checker);
                    span[p + 3] = 0xFF;
                }
            }
        }

        var presentReq = new PresentBufferRequest(
            _activeFramebuffer,
            mode.Width,
            mode.Height,
            mode.StrideBytes,
            mode.PixelFormat,
            PresentMode.Mailbox,
            useDirtyRect && dirtyRect.Width > 0,
            dirtyRect);

        var resp = Bus.Send(_displayCap, DisplayCommandIds.PresentBuffer, payload: presentReq.Encode());
        if (resp.Succeeded)
        {
            Display.TriggerVBlank();
            PresentedFrames++;
            if (presentReq.HasDirtyRect)
            {
                DirtyRectUpdates++;
            }

            FramebufferSha256 = Display.ComputeFrontBufferSha256().ToHexString();
            ReplenishCreditsIfLow(_displayCap, Display.Subscription, DisplayStreamMask.All);
        }
    }

    public bool ResizeDisplay(uint width, uint height, uint dpiScaleMilli = 1000)
    {
        if (width < 64 || height < 64)
        {
            return false;
        }

        if (!Display.SetDynamicViewportSize(width, height, dpiScaleMilli))
        {
            return false;
        }

        Bus.Send(_displayCap, DisplayCommandIds.FreeFramebuffer, payload: _activeFramebuffer.ToBytes());
        _activeFramebuffer = AllocateFramebufferForActiveMode();
        OnPropertyChanged(nameof(DisplayWidth));
        OnPropertyChanged(nameof(DisplayHeight));
        RenderDemoFrame(useDirtyRect: false);
        return true;
    }

    public void OnKeyEvent(ushort hidUsage, KeyAction action, KeyModifiers modifiers = KeyModifiers.None, uint utf8Codepoint = 0)
    {
        if (_osSession is not null)
        {
            _osSession.HandleKeyEvent(hidUsage, action, modifiers, utf8Codepoint);
            CapturedKeyCount++;
            return;
        }

        Keyboard.InjectKeyEvent(hidUsage, action, modifiers, utf8Codepoint);
        ReplenishCreditsIfLow(_keyboardCap, Keyboard.Subscription, KeyboardStreamMask.KeyEvents);
    }

    public void OnPointerMoved(double x, double y, double viewportWidth, double viewportHeight)
    {
        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        if (_isRelativePointerMode)
        {
            if (_hasLastPointerPos)
            {
                var dx = (int)Math.Round(x - _lastViewportPointerX);
                var dy = (int)Math.Round(y - _lastViewportPointerY);
                if (dx != 0 || dy != 0)
                {
                    PointerDevice.InjectMotionRel(dx, dy);
                }
            }

            _lastViewportPointerX = x;
            _lastViewportPointerY = y;
            _hasLastPointerPos = true;
        }
        else
        {
            var nx = (uint)Math.Clamp(Math.Round((x / viewportWidth) * PointerDevice.AbsMaxX), 0, PointerDevice.AbsMaxX);
            var ny = (uint)Math.Clamp(Math.Round((y / viewportHeight) * PointerDevice.AbsMaxY), 0, PointerDevice.AbsMaxY);
            PointerDevice.InjectMotionAbs(nx, ny);
        }

        ReplenishCreditsIfLow(_pointerCap, PointerDevice.Subscription, PointerStreamMask.All);
    }

    public void OnPointerButton(ushort buttonId, bool isDown)
    {
        PointerDevice.InjectButton(buttonId, isDown);
        ReplenishCreditsIfLow(_pointerCap, PointerDevice.Subscription, PointerStreamMask.All);
    }

    public void OnPointerWheel(double deltaX, double deltaY)
    {
        if (_osSession is not null)
        {
            _osSession.HandlePointerWheel(deltaX, deltaY);
            CapturedPointerEventCount++;
            return;
        }

        PointerDevice.InjectScroll((int)Math.Round(deltaX * 1000.0), (int)Math.Round(deltaY * 1000.0));
        ReplenishCreditsIfLow(_pointerCap, PointerDevice.Subscription, PointerStreamMask.All);
    }

    public void OnOsViewportClick(double normX, double normY)
    {
        if (_osSession is null)
        {
            return;
        }

        var hit = _osSession.HandlePointerClick(normX, normY);
        CapturedPointerEventCount++;
        if (hit.Hit)
        {
            StatusMessage = $"HermjollOS hit {hit.Layer} (target={hit.TargetId}, hud={hit.HudControl})";
        }
    }

    public void BootHermjollOs(HermjollOsHostOptions? options = null)
    {
        if (_osSession is not null)
        {
            return;
        }

        var effectiveOptions = options is not null
            ? (string.IsNullOrWhiteSpace(options.DataDirectory) && !string.IsNullOrWhiteSpace(_osDataDirectoryInput)
                ? options with { DataDirectory = _osDataDirectoryInput.Trim() }
                : options)
            : new HermjollOsHostOptions(
                DataDirectory: string.IsNullOrWhiteSpace(_osDataDirectoryInput) ? null : _osDataDirectoryInput.Trim(),
                VaultPassphrase: _osVaultPassphraseInput,
                StartLocked: true);
        _osSession = new HermjollOsHostSession(effectiveOptions);
        if (!string.IsNullOrWhiteSpace(_osSession.PersistentDirectory))
        {
            _osDataDirectoryInput = _osSession.PersistentDirectory;
            OnPropertyChanged(nameof(OsDataDirectoryInput));
        }
        _osVaultPassphraseInput = effectiveOptions.VaultPassphrase;
        _osPeerEndPointInput = _osSession.LocalUdpEndPoint.Port == 4318 ? "127.0.0.1:4319" : "127.0.0.1:4318";
        _osSession.StateChanged += OnOsSessionStateChanged;

        ActiveDisplayChanged?.Invoke(this, EventArgs.Empty);
        RefreshOsReadouts();
        RefreshDevices();
        RefreshTileHeatmap();
        RefreshNicStats();
        StatusMessage = _osSession.IsVaultUnlocked
            ? $"Booted HermjollOS ({_osSession.MachineName} @ {_osSession.LocalUdpEndPoint})."
            : $"Booted HermjollOS ({_osSession.MachineName} @ {_osSession.LocalUdpEndPoint}) — Vault Locked (passphrase: \"{_osVaultPassphraseInput}\").";
    }

    public void ShutdownHermjollOs()
    {
        if (_osSession is null)
        {
            return;
        }

        _osSession.StateChanged -= OnOsSessionStateChanged;
        _osSession.Dispose();
        _osSession = null;
        OsPeers.Clear();
        OsPeerFeed.Clear();
        SelectedOsPeer = null;

        ActiveDisplayChanged?.Invoke(this, EventArgs.Empty);
        NotifyOsProperties();
        RefreshDevices();
        RefreshTileHeatmap();
        RefreshNicStats();
        RenderDemoFrame(useDirtyRect: false);
        StatusMessage = "HermjollOS shut down — returned to bare-metal Laeradr workbench.";
    }

    public void ToggleBootHermjollOs(HermjollOsHostOptions? options = null)
    {
        if (IsOsBooted)
        {
            ShutdownHermjollOs();
        }
        else
        {
            BootHermjollOs(options);
        }
    }

    public void TickOs(long elapsedMs = 33)
    {
        if (_osSession is null)
        {
            return;
        }

        _osSession.Tick(elapsedMs);
        RefreshNicStats();
    }

    public void UnlockOsVault()
    {
        if (_osSession is null)
        {
            return;
        }

        _osSession.TryUnlockVault(_osVaultPassphraseInput, out var msg);
        StatusMessage = msg;
        RefreshOsReadouts();
    }

    public void LockOsVault()
    {
        if (_osSession is null)
        {
            return;
        }

        _osSession.LockVault();
        StatusMessage = "HermjollOS Vault locked & compositor surfaces zeroized.";
        RefreshOsReadouts();
    }

    public void RotateOsGallery(float deltaDeg) => _osSession?.RotateGallery(deltaDeg);

    public void SetOsDeviceProfile(DeviceProfile profile)
    {
        if (_osSession is null)
        {
            return;
        }

        _osSession.SetDeviceProfile(profile);
        StatusMessage = $"HermjollOS display profile: {profile}";
    }

    public void SetOsTheme(ThemeTokenSet theme)
    {
        if (_osSession is null)
        {
            return;
        }

        _osSession.SetTheme(theme);
        StatusMessage = $"HermjollOS theme: {theme.Kind}";
    }

    public void ToggleOsStructureOverlay() => _osSession?.ToggleStructureOverlay();

    public void RunOsVerdandiApp()
    {
        if (_osSession is null)
        {
            return;
        }

        var (_, summary, _) = _osSession.CompileAndRunVerdandiApp();
        StatusMessage = $"Verdandi on HermjollOS 4x4 chip: {summary}";
        RefreshTileHeatmap();
        RefreshOsReadouts();
    }

    public void SaveOsDiskState()
    {
        if (_osSession is null)
        {
            return;
        }

        StatusMessage = _osSession.SaveDiskState()
            ? $"Saved HermjollOS machine disk state to {_osSession.PersistentDirectory}."
            : "HermjollOS is running in ephemeral RAM mode (set OS Disk Dir before booting to persist).";
    }

    public async Task ConnectOsPeerAsync()
    {
        if (_osSession is null)
        {
            return;
        }

        if (!HermjollOsHostOptions.TryParseEndPoint(_osPeerEndPointInput, out var ep))
        {
            StatusMessage = $"Invalid peer endpoint \"{_osPeerEndPointInput}\" (expected host:port).";
            return;
        }

        StatusMessage = $"Discovering & handshaking PQ-FLIP with {ep}...";
        var peer = await _osSession.ConnectPeerAsync(ep).ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshOsReadouts();
            RefreshNicStats();
            StatusMessage = peer is not null
                ? $"Connected PQ-FLIP with {peer.MachineName} @ {peer.EndPointLabel} ({peer.SessionSuite})"
                : $"No response from {ep} within 5 s.";
        });
    }

    public async Task PingOsPeerAsync()
    {
        if (_osSession is null)
        {
            return;
        }

        var target = SelectedOsPeer ?? OsPeers.FirstOrDefault();
        if (target is null)
        {
            StatusMessage = "No connected HermjollOS peer yet.";
            return;
        }

        var rtt = await _osSession.PingPeerAsync(target.NodeId).ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshOsReadouts();
            RefreshNicStats();
            StatusMessage = rtt.HasValue
                ? $"Encrypted FLIP Ping to {target.MachineName}: {rtt.Value} ms"
                : $"Ping to {target.MachineName} timed out.";
        });
    }

    public async Task SendOsPeerMessageAsync()
    {
        if (_osSession is null)
        {
            return;
        }

        var target = SelectedOsPeer ?? OsPeers.FirstOrDefault();
        if (target is null || string.IsNullOrWhiteSpace(_osPeerMessageInput))
        {
            StatusMessage = "Select a connected peer and enter a message first.";
            return;
        }

        var ok = await _osSession.SendPeerMessageAsync(target.NodeId, _osPeerMessageInput).ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshOsReadouts();
            RefreshNicStats();
            StatusMessage = ok
                ? $"Sent encrypted FLIP ActorMessage to {target.MachineName}."
                : $"Failed to deliver message to {target.MachineName}.";
        });
    }

    public async Task ShareOsSignedNoteAsync()
    {
        if (_osSession is null)
        {
            return;
        }

        var target = SelectedOsPeer ?? OsPeers.FirstOrDefault();
        if (target is null)
        {
            StatusMessage = "No connected HermjollOS peer yet.";
            return;
        }

        var (ok, hash, decision) = await _osSession.ShareSignedNoteAsync(
            target.NodeId,
            "Workbench Shared Note",
            string.IsNullOrWhiteSpace(_osPeerMessageInput) ? "Signed HJOB note from Laeradr Workbench." : _osPeerMessageInput)
            .ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshOsReadouts();
            RefreshNicStats();
            StatusMessage = ok
                ? $"Pushed signed HJOB note #{hash.ToString()[..12]} to {target.MachineName} ({decision})."
                : $"Note share to {target.MachineName} failed ({decision}).";
        });
    }

    public void OnWindowFocusLost()
    {
        var keysReleased = Keyboard.OnHostFocusLost();
        var btnsReleased = PointerDevice.OnHostFocusLost();
        _hasLastPointerPos = false;
        StatusMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"Focus lost: released {keysReleased} keys, {btnsReleased} buttons");
    }

    public void OnWindowFocusGained()
    {
        Keyboard.OnHostFocusGained();
        PointerDevice.OnHostFocusGained();
        StatusMessage = "Focus restored";
    }

    public void ReleaseRelativePointerCapture() => IsRelativePointerMode = false;

    public void ApplyImuFlatPreset()
    {
        _imuPitchDegrees = 0;
        _imuRollDegrees = 0;
        _imuYawDegrees = 0;
        _imuGyroX = 0;
        _imuGyroY = 0;
        _imuGyroZ = 0;
        NotifyAllImuProperties();
        ApplyImuSensorState();
        StatusMessage = "IMU preset: Flat face-up (0, 0, +9.81 m/s²)";
    }

    public void ApplyImuPortraitPreset()
    {
        _imuPitchDegrees = 90;
        _imuRollDegrees = 0;
        _imuYawDegrees = 0;
        _imuGyroX = 0;
        _imuGyroY = 0;
        _imuGyroZ = 0;
        NotifyAllImuProperties();
        ApplyImuSensorState();
        StatusMessage = "IMU preset: Upright Portrait (0, +9.81, 0 m/s²)";
    }

    public void ApplyImuLandscapePreset()
    {
        _imuPitchDegrees = 0;
        _imuRollDegrees = 90;
        _imuYawDegrees = 0;
        _imuGyroX = 0;
        _imuGyroY = 0;
        _imuGyroZ = 0;
        NotifyAllImuProperties();
        ApplyImuSensorState();
        StatusMessage = "IMU preset: Landscape (+9.81, 0, 0 m/s²)";
    }

    public void TriggerImuShakeImpulse()
    {
        Imu.SetSensorState(
            _imuAccelX + 18.0f,
            _imuAccelY - 12.0f,
            _imuAccelZ + 6.0f,
            (float)_imuGyroX + 4.5f,
            (float)_imuGyroY - 3.0f,
            (float)_imuGyroZ + 2.0f);
        StepImuSample();
        ApplyImuSensorState();
        StatusMessage = "IMU shake impulse injected";
    }

    public void StepImuSample()
    {
        Bus.Clock.Advance(16);
        Imu.TickSample();
        ReplenishCreditsIfLow(_imuCap, Imu.Subscription, ImuStreamMask.Samples);
    }

    public void StepSimulation(int cycles = 16)
    {
        if (_osSession is not null)
        {
            _osSession.StepChipCycles(cycles);
            RefreshTileHeatmap();
            StatusMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"Stepped HermjollOS {cycles} cycles (global step {GlobalStep}, {TotalInteractions} ops)");
            return;
        }

        for (var i = 0; i < cycles; i++)
        {
            Simulator.StepCycle(out _);
            Bus.AdvanceDelayedCommands();
            VirtualSwitch.StepSwitch();
        }

        StepImuSample();
        RefreshTileHeatmap();
        StatusMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"Stepped {cycles} cycles (global step {GlobalStep}, {TotalInteractions} ops)");
    }

    public DeviceDescriptor AttachExtraImu()
    {
        var imu = new ImuEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: 0,
            name: string.Create(CultureInfo.InvariantCulture, $"ArControllerImu{_extraDeviceCounter++}"));
        var desc = Bus.AttachPeripheral(imu);
        RefreshDevices();
        StatusMessage = string.Create(CultureInfo.InvariantCulture, $"Hot-plugged {desc.Name} (device_id={desc.DeviceId})");
        return desc;
    }

    public DeviceDescriptor AttachExtraKeyboard()
    {
        var kbd = new KeyboardEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            Bus.Clock,
            edgeTileId: 0,
            name: string.Create(CultureInfo.InvariantCulture, $"UsbKeyboard{_extraDeviceCounter++}"));
        var desc = Bus.AttachPeripheral(kbd);
        RefreshDevices();
        StatusMessage = string.Create(CultureInfo.InvariantCulture, $"Hot-plugged {desc.Name} (device_id={desc.DeviceId})");
        return desc;
    }

    public bool DetachDevice(uint deviceId)
    {
        var detached = Bus.DetachPeripheral(deviceId);
        if (detached)
        {
            RefreshDevices();
            StatusMessage = string.Create(CultureInfo.InvariantCulture, $"Detached device_id={deviceId}");
        }

        return detached;
    }

    public void ToggleSwitchPartition()
    {
        if (_isSwitchPartitioned)
        {
            VirtualSwitch.Heal();
            IsSwitchPartitioned = false;
            StatusMessage = "Virtual switch partition healed";
        }
        else
        {
            VirtualSwitch.Partition([PrimaryNicHwAddr], [PeerNicHwAddr]);
            IsSwitchPartitioned = true;
            StatusMessage = "Virtual switch partitioned (Nic0 <-> PeerNic1)";
        }
    }

    public void ToggleNicBackendMode()
    {
        if (!_useUdpBackend)
        {
            EnsureUdpLoopbackReady();
            _useUdpBackend = true;
        }
        else
        {
            _useUdpBackend = false;
        }

        OnPropertyChanged(nameof(NicBackendMode));
        RefreshNicStats();
        StatusMessage = $"NIC backend switched to {NicBackendMode}";
    }

    public bool SendTestFlipFrame(string message = "HERMJOLL-FLIP-PING")
    {
        var payloadBytes = Encoding.UTF8.GetBytes(message);
        if (_useUdpBackend && _udpNicA is not null && _udpNicB is not null)
        {
            if (!Bus.Buffers.TryWriteComputeBytes(_udpTxBuffer, 0, payloadBytes, out _))
            {
                return false;
            }

            if (_udpNicB.RxPoolDepth == 0)
            {
                Bus.Send(_udpNicBCap, NicCommandIds.PostRxBuffer, payload: _udpRxBuffer.ToBytes());
            }

            var req = new TransmitBufferRequest(
                _udpTxBuffer,
                new TxMeta(_udpNicB.HwAddr, NicProtocolTags.Flip, PayloadOffset: 0, (ushort)payloadBytes.Length));
            var resp = Bus.Send(_udpNicACap, NicCommandIds.TransmitBuffer, payload: req.Encode());
            RefreshNicStats();
            return resp.Succeeded;
        }

        if (!Bus.Buffers.TryWriteComputeBytes(_primaryTxBuffer, 0, payloadBytes, out _))
        {
            return false;
        }

        if (PeerNic.RxPoolDepth == 0)
        {
            Bus.Send(_peerNicCap, NicCommandIds.PostRxBuffer, payload: _peerRxBuffer.ToBytes());
        }

        var vReq = new TransmitBufferRequest(
            _primaryTxBuffer,
            new TxMeta(PeerNicHwAddr, NicProtocolTags.Flip, PayloadOffset: 0, (ushort)payloadBytes.Length));
        var vResp = Bus.Send(_primaryNicCap, NicCommandIds.TransmitBuffer, payload: vReq.Encode());
        ReplenishCreditsIfLow(_peerNicCap, PeerNic.Subscription, NicStreamMask.All);
        RefreshNicStats();
        StatusMessage = vResp.Succeeded
            ? $"Sent FLIP frame ({payloadBytes.Length} B) over {NicBackendMode}"
            : $"FLIP TX failed (0x{vResp.ErrorCode:X4})";
        return vResp.Succeeded;
    }

    public void RefreshDevices()
    {
        var activeBus = _osSession?.Bus ?? Bus;
        var resp = activeBus.Send(activeBus.RootDirectoryCap, PeripheralCommandIds.ListDevices);
        if (!resp.Succeeded)
        {
            return;
        }

        var manifest = DeviceManifest.Decode(resp.PayloadBytes.Span);
        ManifestEpoch = manifest.ManifestEpoch;
        Devices.Clear();
        for (var i = 0; i < manifest.Devices.Count; i++)
        {
            Devices.Add(manifest.Devices[i]);
        }

        if (_osSession is null)
        {
            ReplenishCreditsIfLow(Bus.RootDirectoryCap, Bus.Directory.Subscription, DeviceDirectoryStreamMask.All);
        }
    }

    public void RefreshTileHeatmap()
    {
        var activeSim = _osSession?.Chip ?? Simulator;
        GlobalStep = activeSim.GlobalStep;
        ulong maxOps = 1;
        ulong total = 0;
        var raw = new (TileCounters Counters, int LiveSlots)[activeSim.TileCount];

        for (ushort i = 0; i < activeSim.TileCount; i++)
        {
            var tile = activeSim.GetTile(i);
            var c = tile.GetCounters();
            raw[i] = (c, tile.LiveSlotCount);
            total += c.TotalInteractions;
            if (c.TotalInteractions > maxOps)
            {
                maxOps = c.TotalInteractions;
            }
        }

        TotalInteractions = total;
        TileHeatmap.Clear();
        for (var i = 0; i < raw.Length; i++)
        {
            var (c, liveSlots) = raw[i];
            var intensity = (double)c.TotalInteractions / maxOps;
            TileHeatmap.Add(new TileHeatmapItem(c.TileId, c.TotalInteractions, liveSlots, c.CrossTileMessages, intensity));
        }
    }

    public void RefreshNicStats()
    {
        if (_osSession is not null)
        {
            var osStats = _osSession.Nic.StatsSnapshot;
            NicTxFrames = osStats.TxFrames;
            NicRxFrames = osStats.RxFrames;
            NicDroppedFrames = osStats.TxDropped + osStats.RxDroppedNoCredit + osStats.RxDroppedNoBuffer;
            return;
        }

        if (_useUdpBackend && _udpNicA is not null && _udpNicB is not null)
        {
            var txStats = _udpNicA.StatsSnapshot;
            var rxStats = _udpNicB.StatsSnapshot;
            NicTxFrames = txStats.TxFrames;
            NicRxFrames = rxStats.RxFrames;
            NicDroppedFrames = txStats.TxDropped + rxStats.RxDroppedNoCredit + rxStats.RxDroppedNoBuffer;
            return;
        }

        var pStats = PrimaryNic.StatsSnapshot;
        var peerStats = PeerNic.StatsSnapshot;
        NicTxFrames = pStats.TxFrames;
        NicRxFrames = peerStats.RxFrames;
        NicDroppedFrames = pStats.TxDropped + peerStats.RxDroppedNoCredit + peerStats.RxDroppedNoBuffer;
    }

    public void StepAudioQuantum(float frequencyHz = 440.0f)
    {
        var frames = AudioDsp.QuantumFrames;
        var sr = AudioDsp.SampleRateHz;

        if (Bus.Buffers.TryGetComputeSpan(_audioInputBuffer, requireWrite: true, out var inSpan, out _))
        {
            AudioSampleConverter.TryComputeBufferLayout(frames, 2, SampleFormat.Float32Planar, out var stride, out _);
            var strideInt = (int)stride;
            for (var f = 0; f < frames; f++)
            {
                var phase = 2.0 * Math.PI * frequencyHz * (_audioDemoPhase + (ulong)f) / sr;
                var sample = (float)(Math.Sin(phase) * 0.6);
                BinaryPrimitives.WriteSingleLittleEndian(inSpan.Slice(f * 4, 4), sample);
                BinaryPrimitives.WriteSingleLittleEndian(inSpan.Slice(strideInt + (f * 4), 4), sample);
            }

            _audioDemoPhase += frames;
        }

        _audioDemoInputCap.SubmitInputBuffer(_audioInputBuffer, frames, 2, SampleFormat.Float32Planar);
        var tapResp = _audioMasterTapCap.PostTapBuffer(_audioTapBuffer, frames, 2, SampleFormat.Float32Planar);
        HardwarePromise<AudioBufferResult>? tapPromise = null;
        if (tapResp.Succeeded)
        {
            AudioDsp.TryGetBufferPromise(tapResp.ScalarResult, out tapPromise);
        }

        ReplenishCreditsIfLow(_audioDspCap, AudioDsp.Subscription, AudioStreamMask.All);
        AudioDsp.ProcessQuantum();
        AudioQuantaProcessed = AudioDsp.StatsSnapshot.QuantaProcessed;

        if (tapPromise is not null
            && tapPromise.IsCompleted
            && tapPromise.Succeeded
            && Bus.Buffers.TryGetComputeSpan(_audioTapBuffer, requireWrite: false, out var tapSpan, out _))
        {
            var minS = 0.0f;
            var maxS = 0.0f;
            for (var f = 0; f < frames; f++)
            {
                var s = BinaryPrimitives.ReadSingleLittleEndian(tapSpan.Slice(f * 4, 4));
                if (s < minS)
                {
                    minS = s;
                }

                if (s > maxS)
                {
                    maxS = s;
                }
            }

            AudioWaveformReadout = string.Create(
                CultureInfo.InvariantCulture,
                $"Tap q={AudioQuantaProcessed}: [{minS:F3}, {maxS:F3}] ({frames} frames)");
        }
    }

    public void ToggleHostAudioBridge()
    {
        AudioHostBridge.IsLiveHostBridgeEnabled = !AudioHostBridge.IsLiveHostBridgeEnabled;
        IsHostAudioBridgeEnabled = AudioHostBridge.IsLiveHostBridgeEnabled;
        OnPropertyChanged(nameof(AudioBackendMode));
        StatusMessage = $"Audio backend switched to {AudioBackendMode}";
    }

    public void ToggleAudioOutputEndpoint()
    {
        var nextConnected = !_isAudioOutputConnected;
        AudioDsp.NotifyEndpointConnectionChanged(VirtualAudioClockBackend.DefaultOutputEndpointId, nextConnected);
        IsAudioOutputConnected = nextConnected;
        StatusMessage = nextConnected
            ? "Audio output endpoint VirtualDAC0 connected"
            : "Audio output endpoint VirtualDAC0 unplugged (DSP clock continues silently)";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_osSession is not null)
        {
            _osSession.StateChanged -= OnOsSessionStateChanged;
            _osSession.Dispose();
            _osSession = null;
        }

        _udpBackendA?.Dispose();
        _udpBackendB?.Dispose();
    }

    private void OnOsSessionStateChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _uiDispatcher(() =>
        {
            RefreshOsReadouts();
            RefreshNicStats();
        });
    }

    private void RefreshOsReadouts()
    {
        if (_osSession is null || _disposed)
        {
            NotifyOsProperties();
            return;
        }

        var selectedId = _selectedOsPeer?.NodeId;
        var peers = _osSession.SnapshotPeers();
        OsPeers.Clear();
        foreach (var p in peers)
        {
            OsPeers.Add(p);
        }

        if (selectedId.HasValue)
        {
            SelectedOsPeer = OsPeers.FirstOrDefault(p => p.NodeId == selectedId.Value) ?? OsPeers.FirstOrDefault();
        }
        else if (SelectedOsPeer is null && OsPeers.Count > 0)
        {
            SelectedOsPeer = OsPeers[0];
        }

        var feed = _osSession.SnapshotPeerFeed();
        OsPeerFeed.Clear();
        for (var i = feed.Count - 1; i >= 0; i--)
        {
            OsPeerFeed.Add(feed[i]);
        }

        FramebufferSha256 = _osSession.LastFrameReport.FramebufferSha256.ToString()[..16];
        NotifyOsProperties();
    }

    private void NotifyOsProperties()
    {
        OnPropertyChanged(nameof(IsOsBooted));
        OnPropertyChanged(nameof(OsBootButtonLabel));
        OnPropertyChanged(nameof(IsOsVaultLocked));
        OnPropertyChanged(nameof(IsOsVaultUnlocked));
        OnPropertyChanged(nameof(OsEndpointSummary));
        OnPropertyChanged(nameof(DisplayWidth));
        OnPropertyChanged(nameof(DisplayHeight));
        OnPropertyChanged(nameof(NicBackendMode));
    }

    private void EnsureUdpLoopbackReady()
    {
        if (_udpBackendA is not null)
        {
            return;
        }

        _udpBackendA = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));
        _udpBackendB = new UdpEncapBackend(new IPEndPoint(IPAddress.Loopback, 0));

        const ulong udpAddrA = 0x0000_5544_5000_0001UL;
        const ulong udpAddrB = 0x0000_5544_5000_0002UL;
        _udpBackendA.AddPeer(udpAddrB, _udpBackendB.LocalEndPoint);
        _udpBackendB.AddPeer(udpAddrA, _udpBackendA.LocalEndPoint);

        _udpNicA = new NicEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            udpAddrA,
            Bus.Buffers,
            Bus.Clock,
            _udpBackendA,
            edgeTileId: 0,
            name: "UdpNic0");
        _udpNicB = new NicEdgeActor(
            Bus.Directory.AllocatePeripheralActorId(),
            udpAddrB,
            Bus.Buffers,
            Bus.Clock,
            _udpBackendB,
            edgeTileId: 1,
            name: "UdpPeerNic1");

        var dA = Bus.AttachPeripheral(_udpNicA);
        var dB = Bus.AttachPeripheral(_udpNicB);
        _udpNicACap = ClaimCapability(dA.DeviceId);
        _udpNicBCap = ClaimCapability(dB.DeviceId);
        SubscribeDevice(_udpNicACap, NicStreamMask.All, 128);
        SubscribeDevice(_udpNicBCap, NicStreamMask.All, 128);

        _udpTxBuffer = AllocateNicBuffer(_udpNicACap, 1536);
        _udpRxBuffer = AllocateNicBuffer(_udpNicBCap, 1536);
        Bus.Send(_udpNicBCap, NicCommandIds.PostRxBuffer, payload: _udpRxBuffer.ToBytes());
        RefreshDevices();
    }

    private void ApplyImuSensorState()
    {
        var (ax, ay, az) = ImuEdgeActor.ComputeGravityFromEulerDegrees((float)_imuPitchDegrees, (float)_imuRollDegrees);
        _imuAccelX = ax;
        _imuAccelY = ay;
        _imuAccelZ = az;
        Imu.SetSensorState(ax, ay, az, (float)_imuGyroX, (float)_imuGyroY, (float)_imuGyroZ);
        _osSession?.UpdateImuPose(_imuPitchDegrees, _imuRollDegrees, _imuYawDegrees, _imuGyroX, _imuGyroY, _imuGyroZ);
        OnPropertyChanged(nameof(ImuAccelX));
        OnPropertyChanged(nameof(ImuAccelY));
        OnPropertyChanged(nameof(ImuAccelZ));
        OnPropertyChanged(nameof(ImuReadout));
    }

    private void NotifyAllImuProperties()
    {
        OnPropertyChanged(nameof(ImuPitchDegrees));
        OnPropertyChanged(nameof(ImuRollDegrees));
        OnPropertyChanged(nameof(ImuYawDegrees));
        OnPropertyChanged(nameof(ImuGyroX));
        OnPropertyChanged(nameof(ImuGyroY));
        OnPropertyChanged(nameof(ImuGyroZ));
    }

    private void OnHostSinkEvent(PushedHardwareEvent evt)
    {
        if (evt.SourceActorId == Keyboard.ActorId)
        {
            _uiDispatcher(() => CapturedKeyCount++);
        }
        else if (evt.SourceActorId == PointerDevice.ActorId)
        {
            _uiDispatcher(() => CapturedPointerEventCount++);
        }
        else if (evt.SourceActorId == Imu.ActorId)
        {
            _uiDispatcher(() => ImuSampleCount++);
        }
        else if (evt.SourceActorId == PeerNic.ActorId && evt.EventTag == NicEventTag.RxBufferFrame)
        {
            var rx = RxBufferFrameEvent.Decode(evt.Payload.Span);
            Bus.Send(_peerNicCap, NicCommandIds.PostRxBuffer, payload: rx.Buffer.ToBytes());
            _uiDispatcher(RefreshNicStats);
        }
        else if (_udpNicB is not null && evt.SourceActorId == _udpNicB.ActorId && evt.EventTag == NicEventTag.RxBufferFrame)
        {
            var rx = RxBufferFrameEvent.Decode(evt.Payload.Span);
            Bus.Send(_udpNicBCap, NicCommandIds.PostRxBuffer, payload: rx.Buffer.ToBytes());
            _uiDispatcher(RefreshNicStats);
        }
        else if (evt.SourceActorId == AudioDsp.ActorId && evt.EventTag == AudioEventTag.AudioMeterEvent)
        {
            if (AudioMeterEvent.TryDecode(evt.Payload.Span, out var meter))
            {
                _uiDispatcher(() => ApplyAudioMeterEvent(meter));
            }
        }
    }

    private void ApplyAudioMeterEvent(in AudioMeterEvent meter)
    {
        var peakL = meter.PeakLTenthsMilli / 10_000.0;
        var peakR = meter.PeakRTenthsMilli / 10_000.0;
        var rmsL = meter.RmsLTenthsMilli / 10_000.0;
        AudioMeterReadout = string.Create(
            CultureInfo.InvariantCulture,
            $"Peak L/R: {peakL:F3} / {peakR:F3} | RMS: {rmsL:F3} | Flags: {meter.ClipAndFlags}");

        if (meter.ClipAndFlags.HasFlag(AudioMeterFlags.SpectrumValid))
        {
            var bands = meter.SpectrumBands.AsReadOnlySpan();
            for (var i = 0; i < AudioDspConstants.SpectrumBandCount && i < AudioSpectrumBands.Count; i++)
            {
                var norm = bands[i] / 255.0;
                AudioSpectrumBands[i] = new SpectrumBandItem(i, norm, 2.0 + (norm * 30.0));
            }
        }
    }

    private CapabilityToken ClaimCapability(uint deviceId)
    {
        var resp = Bus.Send(Bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, argument: deviceId);
        if (!resp.Succeeded || !CapabilityToken.TryReadFrom(resp.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"Failed to claim device {deviceId} (0x{resp.ErrorCode:X4}).");
        }

        return cap;
    }

    private void SubscribeDevice(CapabilityToken deviceCap, uint streamMask, uint credits)
    {
        Bus.Send(
            deviceCap,
            PeripheralCommandIds.Subscribe,
            PeripheralBus.PackSubscribeArg(streamMask, credits),
            _hostSinkCap.ToBytes());
    }

    private void ReplenishCreditsIfLow(CapabilityToken deviceCap, CreditSubscriptionStream stream, uint streamMask)
    {
        if (stream.IsSubscribed && stream.Credits < 32)
        {
            Bus.Send(
                deviceCap,
                PeripheralCommandIds.GrantCredits,
                PeripheralBus.PackSubscribeArg(streamMask, 64));
        }
    }

    private BufferCap AllocateFramebufferForActiveMode()
    {
        var mode = Display.ActiveMode;
        var resp = Bus.Send(
            _displayCap,
            DisplayCommandIds.AllocFramebuffer,
            payload: new AllocFramebufferRequest(mode.Width, mode.Height, mode.PixelFormat).Encode());
        if (!resp.Succeeded || !BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"Failed to allocate workbench framebuffer (0x{resp.ErrorCode:X4}).");
        }

        return cap;
    }

    private BufferCap AllocateNicBuffer(CapabilityToken nicCap, ulong byteLength)
    {
        var resp = Bus.Send(nicCap, NicCommandIds.AllocPacketBuffer, argument: byteLength);
        if (!resp.Succeeded || !BufferCap.TryReadFrom(resp.PayloadBytes.Span, out var cap))
        {
            throw new InvalidOperationException($"Failed to allocate NIC buffer (0x{resp.ErrorCode:X4}).");
        }

        return cap;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static LaeradrContainer BuildWorkbenchDemoContainer()
    {
        var nodes = ImmutableArray.CreateBuilder<NodeDescriptor>(33);
        var wires = ImmutableArray.CreateBuilder<Wire>(33);
        nodes.Add(NodeDescriptor.ImmI32(1));
        var prev = PortRef.Node(0, PortSlot.Principal);

        for (var i = 0; i < 16; i++)
        {
            var opIdx = (uint)nodes.Count;
            nodes.Add(NodeDescriptor.OpInt(IntOp.AddChecked));
            var cIdx = (uint)nodes.Count;
            nodes.Add(NodeDescriptor.ImmI32(1));
            wires.Add(new Wire(prev, PortRef.Node(opIdx, PortSlot.Principal)));
            wires.Add(new Wire(PortRef.Node(opIdx, PortSlot.Aux0), PortRef.Node(cIdx, PortSlot.Principal)));
            prev = PortRef.Node(opIdx, PortSlot.Aux1);
        }

        wires.Add(new Wire(prev, PortRef.Root(0)));
        var template = new NetTemplate(
            "workbench_demo",
            ContentHash.Zero,
            RootPortCount: 1,
            SeamMetadata.Default,
            nodes.MoveToImmutable(),
            wires.MoveToImmutable(),
            []);
        var hashed = template with { ContentHash = LbcCodec.ComputeTemplateHash(template) };

        return new LaeradrContainer(
            LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: [],
            Templates: [hashed],
            ConstantChunks: [],
            EntryTemplateIndex: 0);
    }
}
