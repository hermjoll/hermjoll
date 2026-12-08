using System.Buffers.Binary;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Tile;

namespace Laeradr.Peripherals.Input;

/// <summary>
/// Unified AR-ready 6-Axis IMU edge-tile actor (<c>DeviceKind = 0x0003</c>, <c>InputSubKind = 0x03</c>,
/// SPEC-HARDWARE-INPUT-SENSORS Section 5). Co-latches right-handed SI <c>f32</c> linear proper acceleration
/// <c>(ax, ay, az)</c> in m/s² and angular velocity <c>(gx, gy, gz)</c> in rad/s against one shared
/// <c>Clock</c> timestamp, enforces finite-value guards and 3-axis subset zeroing, supports <c>0..1000 Hz</c>
/// streaming with zero-credit coalesce-to-latest, and on-demand <c>SampleNow</c>.
/// </summary>
public sealed class ImuEdgeActor : IPeripheralEdgeActor
{
    public const float StandardGravityMps2 = 9.80665f;
    public const ushort DefaultMaxRateHz = 1000;
    public const ushort DefaultAccelRangeG = 8;
    public const ushort DefaultGyroRangeDps = 1000;

    private readonly ClockEdgeActor _clock;
    private readonly CreditSubscriptionStream _subscription;
    private Func<CapabilityToken, PushedHardwareEvent, ushort>? _deliverCallback;

    private float _ax;
    private float _ay;
    private float _az = StandardGravityMps2;
    private float _gx;
    private float _gy;
    private float _gz;

    private ushort _currentRateHz;
    private ushort _accelRangeG = DefaultAccelRangeG;
    private ushort _gyroRangeDps = DefaultGyroRangeDps;
    private ulong _nextEventSeq = 1;
    private ulong _lastClockTicks;

    // Single-slot coalesce-to-latest pending state under zero credits.
    private bool _hasPendingSample;
    private ImuSample _pendingSample;
    private uint _coalescedSamples;

    public ImuEdgeActor(
        uint actorId,
        ClockEdgeActor clock,
        ushort edgeTileId = 0,
        string name = "VirtualImu6Axis",
        ImuFeatures features = ImuFeatures.HasLinearAccel
            | ImuFeatures.HasAngularVel
            | ImuFeatures.SupportsStream
            | ImuFeatures.SupportsRangeConfig,
        ushort maxRateHz = DefaultMaxRateHz,
        bool isHotPluggable = true,
        uint maxCredits = 256)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRateHz, (ushort)1000);

        ActorId = actorId;
        EdgeTileId = edgeTileId;
        Name = name;
        _clock = clock;
        Features = features;
        MaxRateHz = maxRateHz;
        IsHotPluggable = isHotPluggable;
        _subscription = new CreditSubscriptionStream(
            ImuStreamMask.Samples,
            maxCredits,
            isExclusive: false,
            ZeroCreditPolicy.Coalesce);

        if (!features.HasFlag(ImuFeatures.HasLinearAccel))
        {
            _az = 0f;
        }
    }

    public uint ActorId { get; }

    public ushort EdgeTileId { get; }

    public string Name { get; }

    public DeviceKind DeviceKind => DeviceKind.InputAndSensors;

    public ImuFeatures Features { get; }

    public uint DescriptorFlags => (uint)InputSubKind.Imu | (uint)Features;

    public bool IsHotPluggable { get; }

    public uint Revision => 1;

    public ulong MaxBufferBytes => 0;

    public uint DeviceId { get; set; }

    public uint Generation { get; set; } = 1;

    public DeviceState State { get; set; } = DeviceState.Unclaimed;

    public ushort MaxRateHz { get; }

    public ushort CurrentRateHz => _currentRateHz;

    public ushort AccelRangeG => _accelRangeG;

    public ushort GyroRangeDps => _gyroRangeDps;

    public ImuValidAxesMask ValidAxesMask
    {
        get
        {
            var mask = ImuValidAxesMask.None;
            if (Features.HasFlag(ImuFeatures.HasLinearAccel))
            {
                mask |= ImuValidAxesMask.LinearAccel;
            }

            if (Features.HasFlag(ImuFeatures.HasAngularVel))
            {
                mask |= ImuValidAxesMask.AngularVel;
            }

            return mask;
        }
    }

    public CreditSubscriptionStream Subscription => _subscription;

    public void AttachEventDelivery(Func<CapabilityToken, PushedHardwareEvent, ushort>? deliverCallback) =>
        _deliverCallback = deliverCallback;

    public CapPermissions? GetRequiredPermissions(ulong commandOrTag) => commandOrTag switch
    {
        InputCommandIds.GetImuInfo => CapPermissions.Send | CapPermissions.Read,
        InputCommandIds.ConfigureImu => CapPermissions.Send | CapPermissions.Write,
        InputCommandIds.SampleNow => CapPermissions.Send | CapPermissions.Read,
        PeripheralCommandIds.Subscribe => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.GrantCredits => CapPermissions.Send | CapPermissions.Receive,
        PeripheralCommandIds.Unsubscribe => CapPermissions.Send | CapPermissions.Receive,
        _ => null,
    };

    /// <summary>
    /// Computes realistic right-handed proper gravity acceleration <c>(ax, ay, az)</c> in m/s²
    /// from Euler orientation angles in degrees:
    /// Flat (0°, 0°) -> (0, 0, +9.80665); Upright Portrait (90°, 0°) -> (0, +9.80665, 0);
    /// Landscape (0°, 90°) -> (+9.80665, 0, 0).
    /// </summary>
    public static (float Ax, float Ay, float Az) ComputeGravityFromEulerDegrees(float pitchDeg, float rollDeg)
    {
        if (!float.IsFinite(pitchDeg) || !float.IsFinite(rollDeg))
        {
            throw new ArgumentException("Euler angles must be finite.");
        }

        var pitchRad = pitchDeg * (MathF.PI / 180f);
        var rollRad = rollDeg * (MathF.PI / 180f);

        var cosPitch = MathF.Cos(pitchRad);
        var sinPitch = MathF.Sin(pitchRad);
        var cosRoll = MathF.Cos(rollRad);
        var sinRoll = MathF.Sin(rollRad);

        var ax = StandardGravityMps2 * cosPitch * sinRoll;
        var ay = StandardGravityMps2 * sinPitch;
        var az = StandardGravityMps2 * cosPitch * cosRoll;
        return (ax, ay, az);
    }

    /// <summary>
    /// Sets the live 6-axis physical sensor reading. Rejects any non-finite (<see cref="float.NaN"/> or
    /// infinity) value and zeroes axes not present in <see cref="FeatureFlags"/>.
    /// </summary>
    public void SetSensorState(float ax, float ay, float az, float gx, float gy, float gz)
    {
        ValidateFinite(ax, nameof(ax));
        ValidateFinite(ay, nameof(ay));
        ValidateFinite(az, nameof(az));
        ValidateFinite(gx, nameof(gx));
        ValidateFinite(gy, nameof(gy));
        ValidateFinite(gz, nameof(gz));

        if (Features.HasFlag(ImuFeatures.HasLinearAccel))
        {
            _ax = ax;
            _ay = ay;
            _az = az;
        }
        else
        {
            _ax = 0f;
            _ay = 0f;
            _az = 0f;
        }

        if (Features.HasFlag(ImuFeatures.HasAngularVel))
        {
            _gx = gx;
            _gy = gy;
            _gz = gz;
        }
        else
        {
            _gx = 0f;
            _gy = 0f;
            _gz = 0f;
        }
    }

    /// <summary>
    /// Captures an atomic co-latched 6-axis reading at the current board <c>Clock</c> timestamp.
    /// </summary>
    public ImuSample CaptureCurrentSample()
    {
        var ticks = CaptureMonotonicClock();
        var hasAccel = Features.HasFlag(ImuFeatures.HasLinearAccel);
        var hasGyro = Features.HasFlag(ImuFeatures.HasAngularVel);

        return new ImuSample(
            ticks,
            hasAccel ? _ax : 0f,
            hasAccel ? _ay : 0f,
            hasAccel ? _az : 0f,
            hasGyro ? _gx : 0f,
            hasGyro ? _gy : 0f,
            hasGyro ? _gz : 0f,
            ValidAxesMask);
    }

    /// <summary>
    /// Produces one periodic streaming sample if <see cref="CurrentRateHz"/> &gt; 0 and the device is attached.
    /// Emits zero unsolicited events when <see cref="CurrentRateHz"/> == 0.
    /// </summary>
    public bool TickSample()
    {
        if (State == DeviceState.Detached || _currentRateHz == 0 || !Features.HasFlag(ImuFeatures.SupportsStream))
        {
            return false;
        }

        if (!_subscription.IsStreamActive(ImuStreamMask.Samples))
        {
            return false;
        }

        var sample = CaptureCurrentSample();
        if (!_hasPendingSample && _subscription.Credits > 0)
        {
            if (PushSample(sample, coalescedSamples: 0))
            {
                return true;
            }
        }

        if (_hasPendingSample)
        {
            _coalescedSamples++;
        }

        _pendingSample = sample;
        _hasPendingSample = true;
        return false;
    }

    public EdgeIoResponse HandleMessage(EdgeIoRequest request)
    {
        switch (request.CommandOrTag)
        {
            case InputCommandIds.GetImuInfo:
                {
                    var info = new ImuInfo(
                        DescriptorFlags,
                        _currentRateHz,
                        MaxRateHz,
                        _accelRangeG,
                        _gyroRangeDps);
                    return EdgeIoResponse.OkScalar(_currentRateHz, info.Encode());
                }

            case InputCommandIds.ConfigureImu:
                return HandleConfigureImu(request.Payload.Span);

            case InputCommandIds.SampleNow:
                {
                    var sample = CaptureCurrentSample();
                    return EdgeIoResponse.OkScalar(sample.ClockTicks, sample.Encode());
                }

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

                    FlushPendingSample();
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

                    if (!_subscription.IsSubscribed)
                    {
                        _hasPendingSample = false;
                        _coalescedSamples = 0;
                    }

                    return EdgeIoResponse.OkScalar(0);
                }

            default:
                return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }
    }

    public void ResetDevice(ushort abortErrorCode)
    {
        _subscription.Cancel();
        _currentRateHz = 0;
        _accelRangeG = DefaultAccelRangeG;
        _gyroRangeDps = DefaultGyroRangeDps;
        _hasPendingSample = false;
        _coalescedSamples = 0;
    }

    private EdgeIoResponse HandleConfigureImu(ReadOnlySpan<byte> payload)
    {
        if (!ImuConfig.TryDecode(payload, out var req))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.ContractViolation);
        }

        if (req.SampleRateHz > MaxRateHz || (req.SampleRateHz > 0 && !Features.HasFlag(ImuFeatures.SupportsStream)))
        {
            return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
        }

        var nextAccelRange = _accelRangeG;
        if (req.AccelRangeG != 0)
        {
            if (!Features.HasFlag(ImuFeatures.SupportsRangeConfig) || !IsValidAccelRange(req.AccelRangeG))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            nextAccelRange = req.AccelRangeG;
        }

        var nextGyroRange = _gyroRangeDps;
        if (req.GyroRangeDps != 0)
        {
            if (!Features.HasFlag(ImuFeatures.SupportsRangeConfig) || !IsValidGyroRange(req.GyroRangeDps))
            {
                return EdgeIoResponse.Fail(HardwareErrorCodes.InvalidArgument);
            }

            nextGyroRange = req.GyroRangeDps;
        }

        _currentRateHz = req.SampleRateHz;
        _accelRangeG = nextAccelRange;
        _gyroRangeDps = nextGyroRange;

        var confirmed = new ImuConfig(_currentRateHz, _accelRangeG, _gyroRangeDps);
        return EdgeIoResponse.OkScalar(_currentRateHz, confirmed.Encode());
    }

    private void FlushPendingSample()
    {
        if (!_hasPendingSample || !_subscription.IsStreamActive(ImuStreamMask.Samples) || _subscription.Credits == 0)
        {
            return;
        }

        if (PushSample(_pendingSample, _coalescedSamples))
        {
            _hasPendingSample = false;
            _coalescedSamples = 0;
        }
    }

    private bool PushSample(ImuSample sample, uint coalescedSamples)
    {
        var flags = coalescedSamples > 0 ? InputEventAttributes.Coalesced : InputEventAttributes.None;
        var header = new InputEventHeader(
            _nextEventSeq,
            sample.ClockTicks,
            InputEventKinds.ImuSample,
            flags,
            DroppedCount: 0);
        var evt = new ImuSampleEvent(
            header,
            sample.Ax,
            sample.Ay,
            sample.Az,
            sample.Gx,
            sample.Gy,
            sample.Gz,
            sample.ValidAxesMask,
            coalescedSamples);

        var pushed = _subscription.TryPush(
            ImuStreamMask.Samples,
            InputEventKinds.ImuSample,
            evt.Encode(),
            ActorId,
            EdgeTileId,
            _deliverCallback,
            out _);

        if (pushed)
        {
            _nextEventSeq++;
        }

        return pushed;
    }

    private ulong CaptureMonotonicClock()
    {
        var now = _clock.CurrentTicks;
        if (now < _lastClockTicks)
        {
            now = _lastClockTicks;
        }

        _lastClockTicks = now;
        return now;
    }

    private static bool IsValidAccelRange(ushort g) => g is 2 or 4 or 8 or 16;

    private static bool IsValidGyroRange(ushort dps) => dps is 250 or 500 or 1000 or 2000;

    private static void ValidateFinite(float value, string paramName)
    {
        if (!float.IsFinite(value))
        {
            throw new ArgumentException($"IMU axis '{paramName}' must be a finite IEEE 754 float.", paramName);
        }
    }
}
