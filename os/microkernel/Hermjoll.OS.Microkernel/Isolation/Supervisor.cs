using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Laeradr.Isa.Model;

namespace Hermjoll.OS.Microkernel.Isolation;

/// <summary>
/// Erlang/OTP compartment restart supervision policy (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.1).
/// </summary>
public enum RestartPolicy
{
    OneForOne = 0,
    Escalate = 1,
    FreezeForDebug = 2,
    TerminateSilent = 3,
}

/// <summary>
/// Structured asynchronous fault notification delivered via SEND to a compartment's Supervisor
/// (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 4.2).
/// </summary>
public sealed record FaultReport(
    ulong CompartmentId,
    ulong ActorId,
    ushort FaultCode,
    ulong ClockTicks,
    ContentHash CodeBundleHash,
    uint TemplateIndex,
    uint NodeSlotIndex,
    ushort RestartCount,
    string Diagnostic)
{
    public const int DiagnosticMaxBytes = 128;
    public const int ByteSize = 8 + 8 + 2 + 8 + 32 + 4 + 4 + 2 + 2 + DiagnosticMaxBytes;

    public byte[] Encode()
    {
        var output = new byte[ByteSize];
        var span = output.AsSpan();

        BinaryPrimitives.WriteUInt64LittleEndian(span[0..8], CompartmentId);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], ActorId);
        BinaryPrimitives.WriteUInt16LittleEndian(span[16..18], FaultCode);
        BinaryPrimitives.WriteUInt64LittleEndian(span[18..26], ClockTicks);
        CodeBundleHash.WriteTo(span[26..58]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[58..62], TemplateIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(span[62..66], NodeSlotIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(span[66..68], RestartCount);
        BinaryPrimitives.WriteUInt16LittleEndian(span[68..70], 0);

        var diagSpan = span.Slice(70, DiagnosticMaxBytes);
        if (!string.IsNullOrEmpty(Diagnostic))
        {
            var utf8 = Encoding.UTF8.GetBytes(Diagnostic);
            var len = Math.Min(utf8.Length, DiagnosticMaxBytes);
            utf8.AsSpan(0, len).CopyTo(diagSpan);
        }

        return output;
    }

    public static bool TryDecode(ReadOnlySpan<byte> source, [NotNullWhen(true)] out FaultReport? report)
    {
        report = null;
        if (source.Length != ByteSize)
        {
            return false;
        }

        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(source[68..70]);
        if (reserved != 0)
        {
            return false;
        }

        var diagSpan = source.Slice(70, DiagnosticMaxBytes);
        var zero = diagSpan.IndexOf((byte)0);
        if (zero >= 0)
        {
            diagSpan = diagSpan[..zero];
        }

        report = new FaultReport(
            BinaryPrimitives.ReadUInt64LittleEndian(source[0..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[8..16]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[16..18]),
            BinaryPrimitives.ReadUInt64LittleEndian(source[18..26]),
            ContentHash.FromBytes(source[26..58]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[58..62]),
            BinaryPrimitives.ReadUInt32LittleEndian(source[62..66]),
            BinaryPrimitives.ReadUInt16LittleEndian(source[66..68]),
            Encoding.UTF8.GetString(diagSpan));
        return true;
    }
}

/// <summary>
/// Restart intensity limits for Erlang/OTP OneForOne supervision.
/// </summary>
public sealed record SupervisorConfig(
    uint MaxRestartsPerWindow = 3,
    ulong RestartWindowTicks = 10_000);

/// <summary>
/// Event arguments carrying a delivered FaultReport.
/// </summary>
public sealed class FaultDeliveredEventArgs(FaultReport report) : EventArgs
{
    public FaultReport Report { get; } = report ?? throw new ArgumentNullException(nameof(report));
}

/// <summary>
/// Thread-safe tracker for delivered FaultReports and sliding-window OneForOne restart limits.
/// Invokes FaultDelivered callbacks strictly outside locks to avoid reentrancy deadlocks.
/// </summary>
public sealed class SupervisorMailbox
{
    private readonly Lock _gate = new();
    private readonly List<FaultReport> _reports = [];
    private readonly Dictionary<ulong, Queue<ulong>> _restartTimestampsByChild = [];

    public event EventHandler<FaultDeliveredEventArgs>? FaultDelivered;

    public IReadOnlyList<FaultReport> Reports
    {
        get
        {
            lock (_gate)
            {
                return _reports.ToArray();
            }
        }
    }

    public void Deliver(FaultReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        lock (_gate)
        {
            _reports.Add(report);
        }

        FaultDelivered?.Invoke(this, new FaultDeliveredEventArgs(report));
    }

    /// <summary>
    /// Records a restart attempt at <paramref name="clockTicks"/> and returns true iff the child
    /// remains within <see cref="SupervisorConfig.MaxRestartsPerWindow"/> inside <see cref="SupervisorConfig.RestartWindowTicks"/>.
    /// </summary>
    public bool TryRecordRestart(ulong childCompartmentId, ulong clockTicks, SupervisorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.MaxRestartsPerWindow == 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (!_restartTimestampsByChild.TryGetValue(childCompartmentId, out var window))
            {
                window = new Queue<ulong>();
                _restartTimestampsByChild[childCompartmentId] = window;
            }

            while (window.Count > 0 && clockTicks >= window.Peek() && clockTicks - window.Peek() >= config.RestartWindowTicks)
            {
                window.Dequeue();
            }

            if ((uint)window.Count >= config.MaxRestartsPerWindow)
            {
                return false;
            }

            window.Enqueue(clockTicks);
            return true;
        }
    }

    public void ClearChildHistory(ulong childCompartmentId)
    {
        lock (_gate)
        {
            _restartTimestampsByChild.Remove(childCompartmentId);
        }
    }
}
