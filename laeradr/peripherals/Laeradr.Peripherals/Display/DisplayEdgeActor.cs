using System.Buffers.Binary;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Display;

/// <summary>
/// Headless Display &amp; Framebuffer edge-tile actor (<c>DeviceKind = 0x0002</c>, SPEC-HARDWARE-DISPLAY).
/// Supports mandatory 64-byte-aligned <c>RGBA8888</c> sRGB and optional <c>RGBA16F</c> HDR,
/// <c>VSync</c> and <c>Mailbox</c> presentation, partial <c>dirty_rect</c> blits, credit-gated
/// <c>VSync</c>/<c>ModeChanged</c>/<c>MonitorConnected</c>/<c>MonitorDisconnected</c> events,
/// and deterministic RGBA framebuffer SHA-256 hashing.
/// </summary>
public sealed class DisplayEdgeActor : IPeripheralEdgeActor
{
    private sealed class QueuedPresent
    {
        public QueuedPresent(
            ulong ticketId,
            PresentBufferRequest request,
            byte[] backingBytes,
            HardwarePromise<PresentResult> promise)
        {
            TicketId = ticketId;
            Request = request;
            BackingBytes = backingBytes;
            Promise = promise;
        }

        public ulong TicketId { get; }

        public PresentBufferRequest Request { get; }

        public byte[] BackingBytes { get; }

        public HardwarePromise<PresentResult> Promise { get; }
    }

    public const uint DefaultWidth = 1280;
    public const uint DefaultHeight = 720;
    public const uint DefaultRefreshMhz = 60_000;
    public const ulong DefaultMaxBufferBytes = 64UL * 1024 * 1024;

    private readonly Lock _frontBufferGate = new();
    private readonly BufferCapTable _buffers;
    private readonly ClockEdgeActor _clock;
    private readonly List<DisplayMode> _modes;
    private readonly CreditSubscriptionStream _subscription;
    private readonly Queue<QueuedPresent> _vsyncQueue = new();
    private readonly Dictionary<ulong, HardwarePromise<PresentResult>> _promisesByTicket = [];
    private Func<CapabilityToken, PushedHardwareEvent, ushort>? _deliverCallback;

    private QueuedPresent? _mailboxSlot;
    private DisplayMode _activeMode;
    private byte[] _frontBuffer;
    private ulong _frameSeq;
    private ulong _nextPresentTicket = 1;
    private uint _dpiScaleMilli = 1000;
    private bool _connected = true;

    // Zero-credit coalescing state for VSync and Mode/Link events.
    private bool _hasPendingVSync;
    private ulong _pendingVSyncFrameSeq;
    private ulong _pendingVSyncClockTicks;
    private uint _coalescedVBlanks;

    private ushort _pendingLinkEventTag;
    private byte[]? _pendingLinkEventPayload;

    public DisplayEdgeActor(
        uint actorId,
        BufferCapTable buffers,
        ClockEdgeActor clock,
        ushort edgeTileId = 0,
        string name = "PrimaryDisplay",
        DisplayFeatures features = DisplayFeatures.DirtyRect
            | DisplayFeatures.Mailbox
            | DisplayFeatures.DynamicResize
            | DisplayFeatures.HotplugConnector,
        ushort maxInFlightPresents = 3,
        ulong maxBufferBytes = DefaultMaxBufferBytes,
        bool isHotPluggable = true,
        uint cmdSchemaVersion = 0,
        uint maxCredits = 256)
    {
        ArgumentNullException.ThrowIfNull(buffers);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInFlightPresents, (ushort)2);

        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _buffers = buffers;
        _clock = clock;
        Features = features;
        MaxInFlightPresents = maxInFlightPresents;
        MaxBufferBytes = maxBufferBytes;
        IsHotPluggable = isHotPluggable;
        CmdSchemaVersion = cmdSchemaVersion == 0 && features.HasFlag(DisplayFeatures.CommandList)
            ? H3dcEdgeRasterizer.SchemaVersion
            : cmdSchemaVersion;

        _subscription = new CreditSubscriptionStream(
            DisplayStreamMask.All,
            maxCredits,
            isExclusive: false,
            ZeroCreditPolicy.Coalesce);

        _modes = BuildDefaultModes(features);
        _activeMode = _modes.First(static m => m.Width == DefaultWidth && m.Height == DefaultHeight && m.PixelFormat == PixelFormat.Rgba8888Srgb);
        _frontBuffer = new byte[_activeMode.StrideBytes * _activeMode.Height];
    }

    public event EventHandler<DisplayFrameEventArgs>? FramePresented;

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.Display;

    public DisplayFeatures Features { get; }

    public uint DescriptorFlags => (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes { get; }

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ushort MaxInFlightPresents { get; }

    public uint CmdSchemaVersion { get; }

    public DisplayMode ActiveMode => _activeMode;

    public bool IsConnected => _connected;

    public ulong FrameSequence => _frameSeq;

    public uint DpiScaleMilli => _dpiScaleMilli;

    public int PendingPresentCount => _vsyncQueue.Count + (_mailboxSlot is not null ? 1 : 0);

    public ReadOnlySpan<byte> FrontBufferSpan => _frontBuffer;

    public CreditSubscriptionStream Subscription => _subscription;

    public ContentHash ComputeFrontBufferSha256()
    {
        lock (_frontBufferGate)
        {
            return ContentHash.ComputeSha256(_frontBuffer);
        }
    }

    public void CopyFrontBuffer(Span<byte> destination)
    {
        lock (_frontBufferGate)
        {
            _frontBuffer.AsSpan().CopyTo(destination);
        }
    }

    /// <summary>
    /// Atomically snapshots the active <see cref="DisplayMode"/> and a copy of the front buffer
    /// so UI threads never pair a resized mode with a stale backing buffer.
    /// </summary>
    public void CopyFrontBufferSnapshot(out DisplayMode mode, out byte[] pixels)
    {
        lock (_frontBufferGate)
        {
            mode = _activeMode;
            pixels = _frontBuffer.ToArray();
        }
    }

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback) =>
        _deliverCallback = deliverCallback;

    public bool TryGetPresentPromise(ulong ticketId, out HardwarePromise<PresentResult>? promise) =>
        _promisesByTicket.TryGetValue(ticketId, out promise);

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        DisplayCommandIds.GetDisplayInfo => CapPermissions.Send | CapPermissions.Read,
        DisplayCommandIds.ListModes => CapPermissions.Send | CapPermissions.Read,
        DisplayCommandIds.SetMode => CapPermissions.Send | CapPermissions.Admin,
        DisplayCommandIds.AllocFramebuffer => CapPermissions.Send | CapPermissions.Write,
        DisplayCommandIds.FreeFramebuffer => CapPermissions.Send | CapPermissions.Write,
        DisplayCommandIds.PresentBuffer => CapPermissions.Send | CapPermissions.Write,
        DisplayCommandIds.SubmitCommandList => CapPermissions.Send | CapPermissions.Write,
        PeripheralCommandIds.Subscribe => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.GrantCredits => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Unsubscribe => CapPermissions.Send | CapPermissions.Receive,
        _ => null,
    };

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case DisplayCommandIds.GetDisplayInfo:
                return HandleGetDisplayInfo();

            case DisplayCommandIds.ListModes:
                return HandleListModes();

            case DisplayCommandIds.SetMode:
                return HandleSetMode(request.Payload.Span);

            case DisplayCommandIds.AllocFramebuffer:
                return HandleAllocFramebuffer(request.Payload.Span);

            case DisplayCommandIds.FreeFramebuffer:
                return HandleFreeFramebuffer(request.Payload.Span);

            case DisplayCommandIds.PresentBuffer:
                return HandlePresentBuffer(request.Payload.Span);

            case DisplayCommandIds.SubmitCommandList:
                return HandleSubmitCommandList(request.Payload.Span);

            case PeripheralCommandIds.Subscribe:
                {
                    if (!_subscription.TrySubscribe(request.Argument, request.Payload.Span, out var subId, out var err))
                    {
                        return EdgeIoResponse.Fail(err);
                    }

                    var bytes = new byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, subId);
                    return EdgeIoResponse.OkScalar(subId, bytes);
                }

            case PeripheralCommandIds.GrantCredits:
                {
                    if (!_subscription.TryGrantCredits(request.Argument, out _, out var err))
                    {
                        return EdgeIoResponse.Fail(err);
                    }

                    FlushPendingEvents();
                    var bytes = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes, _subscription.Credits);
                    return EdgeIoResponse.OkScalar(_subscription.Credits, bytes);
                }

            case PeripheralCommandIds.Unsubscribe:
                {
                    if (!_subscription.TryUnsubscribe(request.Argument, out var err))
                    {
                        return EdgeIoResponse.Fail(err);
                    }

                    if (!_subscription.IsStreamActive(DisplayStreamMask.VSync))
                    {
                        _hasPendingVSync = false;
                        _coalescedVBlanks = 0;
                    }

                    if (!_subscription.IsStreamActive(DisplayStreamMask.ModeAndLink))
                    {
                        _pendingLinkEventTag = 0;
                        _pendingLinkEventPayload = null;
                    }

                    return EdgeIoResponse.OkScalar(0);
                }

            default:
                return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    /// <summary>
    /// Advances one vertical blanking interval: scans out the next pending <c>VSync</c> or <c>Mailbox</c>
    /// framebuffer into the front buffer, returns exclusive <see cref="BufferCap"/> ownership via its
    /// <see cref="HardwarePromise{T}"/>, and emits or coalesces a <c>VSync</c> event.
    /// </summary>
    public bool TriggerVBlank()
    {
        var clockTicks = _clock.CurrentTicks;
        _clock.Advance(1);

        if (!_connected)
        {
            return false;
        }

        _frameSeq++;

        QueuedPresent? item = null;
        if (_vsyncQueue.Count > 0)
        {
            item = _vsyncQueue.Dequeue();
        }
        else if (_mailboxSlot is not null)
        {
            item = _mailboxSlot;
            _mailboxSlot = null;
        }

        var presented = false;
        if (item is not null)
        {
            bool matchesActive;
            lock (_frontBufferGate)
            {
                matchesActive = item.Request.Width == _activeMode.Width
                    && item.Request.Height == _activeMode.Height
                    && item.Request.PixelFormat == _activeMode.PixelFormat
                    && item.BackingBytes.Length >= (long)item.Request.StrideBytes * item.Request.Height
                    && _frontBuffer.Length >= (long)_activeMode.StrideBytes * _activeMode.Height;

                if (matchesActive)
                {
                    BlitToFrontBuffer(item.Request, item.BackingBytes);
                }
            }

            _buffers.TryReturnToCompute(item.Request.Buffer, out _);

            var status = matchesActive ? PresentStatus.Displayed : PresentStatus.Superseded;
            var result = new PresentResult(
                item.Request.Buffer,
                _frameSeq,
                clockTicks,
                status);
            item.Promise.TryResolve(result);
            _promisesByTicket.Remove(item.TicketId);

            if (matchesActive)
            {
                FramePresented?.Invoke(this, new DisplayFrameEventArgs(
                    _frameSeq,
                    item.Request.Width,
                    item.Request.Height,
                    item.Request.StrideBytes,
                    item.Request.PixelFormat,
                    item.Request.HasDirtyRect,
                    item.Request.DirtyRect));
                presented = true;
            }
        }

        EmitOrCoalesceVSync(_frameSeq, clockTicks);
        return presented;
    }

    /// <summary>
    /// Updates the backing viewport dimensions dynamically (e.g., Avalonia window resize) and emits <c>ModeChanged</c>.
    /// </summary>
    public bool SetDynamicViewportSize(uint width, uint height, uint dpiScaleMilli = 1000)
    {
        if (!Features.HasFlag(DisplayFeatures.DynamicResize) || width == 0 || height == 0 || width > 7680 || height > 4320)
        {
            return false;
        }

        if (!DisplayMode.TryComputeAlignedStride(width, _activeMode.PixelFormat, out var stride))
        {
            return false;
        }

        var frontBytes = (ulong)stride * height;
        if (frontBytes > int.MaxValue || (MaxBufferBytes > 0 && frontBytes > MaxBufferBytes))
        {
            return false;
        }

        SupersedePendingPresents();
        DisplayMode nextMode;
        lock (_frontBufferGate)
        {
            _activeMode = _activeMode with
            {
                Width = width,
                Height = height,
                StrideBytes = stride,
            };
            _dpiScaleMilli = dpiScaleMilli;
            _frontBuffer = new byte[(int)frontBytes];
            nextMode = _activeMode;
        }

        EmitOrCoalesceModeOrLink(
            DisplayEventTag.ModeChanged,
            new DisplayModeEvent(nextMode, _dpiScaleMilli).Encode());
        return true;
    }

    /// <summary>
    /// Simulates physical monitor plug/unplug on a fixed display controller without detaching the controller itself.
    /// </summary>
    public void SetMonitorConnected(bool connected)
    {
        if (_connected == connected)
        {
            return;
        }

        _connected = connected;
        if (!connected)
        {
            AbortPendingPresents(HardwareErrorCodes.DeviceDisconnected, returnBuffersToCompute: true);
            var payload = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(payload, _clock.CurrentTicks);
            EmitOrCoalesceModeOrLink(DisplayEventTag.MonitorDisconnected, payload);
        }
        else
        {
            EmitOrCoalesceModeOrLink(
                DisplayEventTag.MonitorConnected,
                new DisplayModeEvent(_activeMode, _dpiScaleMilli).Encode());
        }
    }

    public void ResetDevice(ushort abortErrorCode)
    {
        AbortPendingPresents(abortErrorCode, returnBuffersToCompute: false);
        _subscription.Cancel();
        _hasPendingVSync = false;
        _coalescedVBlanks = 0;
        _pendingLinkEventTag = 0;
        _pendingLinkEventPayload = null;
        _buffers.ReclaimAllForDevice(ActorId);
    }

    private EdgeIoResponse HandleGetDisplayInfo()
    {
        var info = new DisplayInfo(
            _activeMode,
            Features,
            CmdSchemaVersion,
            MaxInFlightPresents,
            _connected,
            _dpiScaleMilli);
        return EdgeIoResponse.OkScalar(_frameSeq, info.Encode());
    }

    private EdgeIoResponse HandleListModes()
    {
        var bytes = new byte[4 + (_modes.Count * DisplayMode.ByteSize)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), (uint)_modes.Count);
        for (var i = 0; i < _modes.Count; i++)
        {
            _modes[i].WriteTo(bytes.AsSpan(4 + (i * DisplayMode.ByteSize), DisplayMode.ByteSize));
        }

        return EdgeIoResponse.OkScalar((ulong)_modes.Count, bytes);
    }

    private EdgeIoResponse HandleSetMode(ReadOnlySpan<byte> payload)
    {
        if (!SetModeRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.Width == 0 || req.Height == 0 || req.RefreshMhz == 0 || !IsPixelFormatSupported(req.PixelFormat))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        DisplayMode? matched = null;
        for (var i = 0; i < _modes.Count; i++)
        {
            var m = _modes[i];
            if (m.Width == req.Width && m.Height == req.Height && m.PixelFormat == req.PixelFormat)
            {
                matched = m with { RefreshMhz = req.RefreshMhz };
                break;
            }
        }

        if (matched is null)
        {
            if (!Features.HasFlag(DisplayFeatures.DynamicResize)
                || req.Width > 7680
                || req.Height > 4320
                || !DisplayMode.TryComputeAlignedStride(req.Width, req.PixelFormat, out var stride))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            matched = new DisplayMode(
                (uint)(_modes.Count + 1),
                req.Width,
                req.Height,
                stride,
                req.RefreshMhz,
                req.PixelFormat,
                Flags: 0);
        }

        var nextFrontBytes = (ulong)matched.Value.StrideBytes * matched.Value.Height;
        if (nextFrontBytes == 0 || nextFrontBytes > int.MaxValue)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        SupersedePendingPresents();
        lock (_frontBufferGate)
        {
            _activeMode = matched.Value;
            _frontBuffer = new byte[(int)nextFrontBytes];
        }

        return EdgeIoResponse.OkScalar(_activeMode.ModeId, _activeMode.Encode());
    }

    private EdgeIoResponse HandleAllocFramebuffer(ReadOnlySpan<byte> payload)
    {
        if (!AllocFramebufferRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.Width == 0
            || req.Height == 0
            || !IsPixelFormatSupported(req.PixelFormat)
            || !DisplayMode.TryComputeAlignedStride(req.Width, req.PixelFormat, out var stride))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var totalBytes = (ulong)stride * req.Height;
        if (MaxBufferBytes > 0 && totalBytes > MaxBufferBytes)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.OutOfDeviceMemory);
        }

        if (totalBytes > int.MaxValue - 64UL)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (!_buffers.TryAllocate(
                ActorId,
                totalBytes,
                CapPermissions.Read | CapPermissions.Write,
                MaxBufferBytes,
                out var cap,
                out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(cap.BufferId, cap.ToBytes());
    }

    private EdgeIoResponse HandleFreeFramebuffer(ReadOnlySpan<byte> payload)
    {
        if (!BufferCap.TryReadFrom(payload, out var cap))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!_buffers.TryFree(cap, ActorId, out var err))
        {
            return EdgeIoResponse.Fail(err);
        }

        return EdgeIoResponse.OkScalar(0);
    }

    private EdgeIoResponse HandlePresentBuffer(ReadOnlySpan<byte> payload)
    {
        if (!PresentBufferRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!_connected)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.DeviceDisconnected);
        }

        if (!IsPixelFormatSupported(req.PixelFormat))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (req.Width == 0 || req.Height == 0 || req.Width != _activeMode.Width || req.Height != _activeMode.Height || req.PixelFormat != _activeMode.PixelFormat)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (req.PresentMode == PresentMode.Mailbox && !Features.HasFlag(DisplayFeatures.Mailbox))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        if (req.PresentMode is not PresentMode.VSync and not PresentMode.Mailbox)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var bpp = DisplayMode.GetBytesPerPixel(req.PixelFormat);
        var minStride = (ulong)req.Width * bpp;
        if (req.StrideBytes == 0
            || (req.StrideBytes % BufferCap.RequiredAlignment) != 0
            || req.StrideBytes < minStride
            || req.Buffer.ByteLength < (ulong)req.StrideBytes * req.Height)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
        }

        if (req.HasDirtyRect)
        {
            if ((ulong)req.DirtyRect.X + req.DirtyRect.Width > req.Width
                || (ulong)req.DirtyRect.Y + req.DirtyRect.Height > req.Height)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }
        }

        if (req.PresentMode == PresentMode.VSync && _vsyncQueue.Count >= MaxInFlightPresents)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.QueueFull);
        }

        if (!_buffers.TryTransferToDevice(req.Buffer, ActorId, CapPermissions.Read, out var backingBytes, out var transferErr))
        {
            return EdgeIoResponse.Fail(transferErr);
        }

        var ticketId = _nextPresentTicket++;
        var promise = new HardwarePromise<PresentResult>();
        var queued = new QueuedPresent(ticketId, req, backingBytes, promise);
        _promisesByTicket[ticketId] = promise;

        if (req.PresentMode == PresentMode.Mailbox)
        {
            if (_mailboxSlot is not null)
            {
                var superseded = _mailboxSlot;
                _buffers.TryReturnToCompute(superseded.Request.Buffer, out _);
                superseded.Promise.TryResolve(new PresentResult(
                    superseded.Request.Buffer,
                    _frameSeq,
                    _clock.CurrentTicks,
                    PresentStatus.Superseded));
                _promisesByTicket.Remove(superseded.TicketId);
            }

            _mailboxSlot = queued;
        }
        else
        {
            _vsyncQueue.Enqueue(queued);
        }

        var ticketBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(ticketBytes, ticketId);
        return EdgeIoResponse.OkScalar(ticketId, ticketBytes);
    }

    private EdgeIoResponse HandleSubmitCommandList(ReadOnlySpan<byte> payload)
    {
        if (!Features.HasFlag(DisplayFeatures.CommandList))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (!SubmitCommandListRequest.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.CommandSchemaVersion != CmdSchemaVersion
            || req.CommandSchemaVersion != H3dcEdgeRasterizer.SchemaVersion
            || req.CommandByteLength < H3dcEdgeRasterizer.HeaderByteSize)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if ((req.CommandBuffer.Permissions & CapPermissions.Read) == 0
            || (req.TargetFramebuffer.Permissions & CapPermissions.Write) == 0)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.PermissionDenied);
        }

        if (req.CommandBuffer.BufferId == req.TargetFramebuffer.BufferId
            || req.CommandByteLength > req.CommandBuffer.ByteLength)
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
        }

        if (!_buffers.TryTransferToDevice(req.CommandBuffer, ActorId, CapPermissions.Read, out var cmdBacking, out var cmdErr))
        {
            return EdgeIoResponse.Fail(cmdErr);
        }

        if (!_buffers.TryTransferToDevice(req.TargetFramebuffer, ActorId, CapPermissions.Write, out var fbBacking, out var fbErr))
        {
            _buffers.TryReturnToCompute(req.CommandBuffer, out _);
            return EdgeIoResponse.Fail(fbErr);
        }

        try
        {
            if (req.CommandByteLength > (ulong)cmdBacking.Length)
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.BufferFault);
            }

            if (!H3dcEdgeRasterizer.TryExecute(
                cmdBacking.AsSpan(0, (int)req.CommandByteLength),
                fbBacking.AsSpan(),
                out var targetWidth,
                out var targetHeight,
                out var targetStride,
                out var commandsExecuted,
                out var rasterErr))
            {
                return EdgeIoResponse.Fail(rasterErr);
            }

            if ((req.PresentFlags & SubmitCommandListRequest.PresentImmediateFlag) != 0 && _connected)
            {
                var presentedNow = false;
                lock (_frontBufferGate)
                {
                    if (targetWidth == _activeMode.Width
                        && targetHeight == _activeMode.Height
                        && _activeMode.PixelFormat == PixelFormat.Rgba8888Srgb
                        && (long)targetStride * targetHeight <= fbBacking.Length)
                    {
                        var syntheticPresent = new PresentBufferRequest(
                            req.TargetFramebuffer,
                            targetWidth,
                            targetHeight,
                            targetStride,
                            PixelFormat.Rgba8888Srgb,
                            PresentMode.Mailbox,
                            HasDirtyRect: false,
                            default);
                        BlitToFrontBuffer(syntheticPresent, fbBacking);
                        _frameSeq++;
                        presentedNow = true;
                    }
                }

                if (presentedNow)
                {
                    FramePresented?.Invoke(this, new DisplayFrameEventArgs(
                        _frameSeq,
                        targetWidth,
                        targetHeight,
                        targetStride,
                        PixelFormat.Rgba8888Srgb,
                        hasDirtyRect: false,
                        default));
                }
            }

            var outPayload = new byte[BufferCap.ByteSize * 2];
            req.CommandBuffer.WriteTo(outPayload.AsSpan(0, BufferCap.ByteSize));
            req.TargetFramebuffer.WriteTo(outPayload.AsSpan(BufferCap.ByteSize, BufferCap.ByteSize));
            return EdgeIoResponse.OkScalar(commandsExecuted, outPayload);
        }
        finally
        {
            _buffers.TryReturnToCompute(req.CommandBuffer, out _);
            _buffers.TryReturnToCompute(req.TargetFramebuffer, out _);
        }
    }

    private bool IsPixelFormatSupported(PixelFormat format) => format switch
    {
        PixelFormat.Rgba8888Srgb => true,
        PixelFormat.Rgba16FLinear => Features.HasFlag(DisplayFeatures.HdrRgba16F),
        _ => false,
    };

    private void BlitToFrontBuffer(PresentBufferRequest req, byte[] sourceBytes)
    {
        var bpp = (int)DisplayMode.GetBytesPerPixel(req.PixelFormat);
        var dstStride = (int)_activeMode.StrideBytes;
        var srcStride = (int)req.StrideBytes;

        if (req.HasDirtyRect && Features.HasFlag(DisplayFeatures.DirtyRect))
        {
            if (req.DirtyRect.Width == 0 || req.DirtyRect.Height == 0)
            {
                return;
            }

            var xByteOffset = (int)req.DirtyRect.X * bpp;
            var copyRowBytes = (int)req.DirtyRect.Width * bpp;
            var startY = (int)req.DirtyRect.Y;
            var endY = startY + (int)req.DirtyRect.Height;

            for (var y = startY; y < endY; y++)
            {
                var srcOffset = (y * srcStride) + xByteOffset;
                var dstOffset = (y * dstStride) + xByteOffset;
                sourceBytes.AsSpan(srcOffset, copyRowBytes).CopyTo(_frontBuffer.AsSpan(dstOffset, copyRowBytes));
            }
        }
        else if (srcStride == dstStride)
        {
            var totalBytes = dstStride * (int)req.Height;
            sourceBytes.AsSpan(0, totalBytes).CopyTo(_frontBuffer.AsSpan(0, totalBytes));
        }
        else
        {
            var copyRowBytes = (int)req.Width * bpp;
            for (var y = 0; y < (int)req.Height; y++)
            {
                sourceBytes.AsSpan(y * srcStride, copyRowBytes).CopyTo(_frontBuffer.AsSpan(y * dstStride, copyRowBytes));
            }
        }
    }

    private void EmitOrCoalesceVSync(ulong frameSeq, ulong clockTicks)
    {
        if (!_subscription.IsStreamActive(DisplayStreamMask.VSync))
        {
            return;
        }

        if (_hasPendingVSync || _subscription.Credits == 0)
        {
            if (_hasPendingVSync)
            {
                _coalescedVBlanks++;
            }

            _hasPendingVSync = true;
            _pendingVSyncFrameSeq = frameSeq;
            _pendingVSyncClockTicks = clockTicks;
            return;
        }

        var evt = new VSyncEvent(frameSeq, clockTicks, CoalescedVBlanks: 0);
        _subscription.TryPush(
            DisplayStreamMask.VSync,
            DisplayEventTag.VSync,
            evt.Encode(),
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out _);
    }

    private void EmitOrCoalesceModeOrLink(ushort eventTag, byte[] payload)
    {
        if (!_subscription.IsStreamActive(DisplayStreamMask.ModeAndLink))
        {
            return;
        }

        if (_subscription.Credits == 0 || _pendingLinkEventTag != 0)
        {
            _pendingLinkEventTag = eventTag;
            _pendingLinkEventPayload = payload;
            return;
        }

        _subscription.TryPush(
            DisplayStreamMask.ModeAndLink,
            eventTag,
            payload,
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out _);
    }

    private void FlushPendingEvents()
    {
        if (_pendingLinkEventTag != 0 && _pendingLinkEventPayload is not null && _subscription.Credits > 0)
        {
            var pushed = _subscription.TryPush(
                DisplayStreamMask.ModeAndLink,
                _pendingLinkEventTag,
                _pendingLinkEventPayload,
                ActorId,
                EdgeTileId,
                _deliverCallback,
                out _);
            if (pushed)
            {
                _pendingLinkEventTag = 0;
                _pendingLinkEventPayload = null;
            }
        }

        if (_hasPendingVSync && _subscription.Credits > 0)
        {
            var evt = new VSyncEvent(_pendingVSyncFrameSeq, _pendingVSyncClockTicks, _coalescedVBlanks);
            var pushed = _subscription.TryPush(
                DisplayStreamMask.VSync,
                DisplayEventTag.VSync,
                evt.Encode(),
                ActorId,
                EdgeTileId,
                _deliverCallback,
                out _);
            if (pushed)
            {
                _hasPendingVSync = false;
                _coalescedVBlanks = 0;
            }
        }
    }

    private void SupersedePendingPresents()
    {
        var clockTicks = _clock.CurrentTicks;
        while (_vsyncQueue.Count > 0)
        {
            var item = _vsyncQueue.Dequeue();
            _buffers.TryReturnToCompute(item.Request.Buffer, out _);
            item.Promise.TryResolve(new PresentResult(item.Request.Buffer, _frameSeq, clockTicks, PresentStatus.Superseded));
            _promisesByTicket.Remove(item.TicketId);
        }

        if (_mailboxSlot is not null)
        {
            var item = _mailboxSlot;
            _mailboxSlot = null;
            _buffers.TryReturnToCompute(item.Request.Buffer, out _);
            item.Promise.TryResolve(new PresentResult(item.Request.Buffer, _frameSeq, clockTicks, PresentStatus.Superseded));
            _promisesByTicket.Remove(item.TicketId);
        }
    }

    private void AbortPendingPresents(ushort errorCode, bool returnBuffersToCompute)
    {
        while (_vsyncQueue.Count > 0)
        {
            var item = _vsyncQueue.Dequeue();
            if (returnBuffersToCompute)
            {
                _buffers.TryReturnToCompute(item.Request.Buffer, out _);
            }

            item.Promise.TryFail(errorCode);
            _promisesByTicket.Remove(item.TicketId);
        }

        if (_mailboxSlot is not null)
        {
            var item = _mailboxSlot;
            _mailboxSlot = null;
            if (returnBuffersToCompute)
            {
                _buffers.TryReturnToCompute(item.Request.Buffer, out _);
            }

            item.Promise.TryFail(errorCode);
            _promisesByTicket.Remove(item.TicketId);
        }
    }

    private static List<DisplayMode> BuildDefaultModes(DisplayFeatures features)
    {
        var list = new List<DisplayMode>
        {
            MakeMode(1, 640, 480, DefaultRefreshMhz, PixelFormat.Rgba8888Srgb),
            MakeMode(2, 1280, 720, DefaultRefreshMhz, PixelFormat.Rgba8888Srgb),
            MakeMode(3, 1920, 1080, DefaultRefreshMhz, PixelFormat.Rgba8888Srgb),
            MakeMode(4, 2560, 1440, DefaultRefreshMhz, PixelFormat.Rgba8888Srgb),
        };

        if (features.HasFlag(DisplayFeatures.HdrRgba16F))
        {
            list.Add(MakeMode(5, 1280, 720, DefaultRefreshMhz, PixelFormat.Rgba16FLinear));
            list.Add(MakeMode(6, 1920, 1080, DefaultRefreshMhz, PixelFormat.Rgba16FLinear));
        }

        return list;
    }

    private static DisplayMode MakeMode(uint id, uint w, uint h, uint refreshMhz, PixelFormat fmt) =>
        new(id, w, h, DisplayMode.ComputeAlignedStride(w, fmt), refreshMhz, fmt, Flags: 0);
}
