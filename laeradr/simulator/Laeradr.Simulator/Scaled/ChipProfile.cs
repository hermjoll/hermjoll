using Laeradr.Simulator.Observability;

namespace Laeradr.Simulator.Scaled;

/// <summary>
/// Normative Laeradr mesh scaling profiles (SPEC-OS-NATIVE-BOOT Section 1.1).
/// </summary>
public enum ChipProfileKind
{
    /// <summary>4x4 (16 tiles), 32,768 slots/tile (8 MiB SRAM), 16 MiB Cluster SRAM.</summary>
    CompactTest = 0,

    /// <summary>8x8 (64 tiles), 65,536 slots/tile (64 MiB SRAM), 128 MiB Cluster SRAM. Default native OS profile.</summary>
    DesktopNative = 1,

    /// <summary>16x16 (256 tiles), 65,536 slots/tile (256 MiB SRAM), 256 MiB Cluster SRAM.</summary>
    HighScale = 2,
}

/// <summary>
/// Descriptor and factory for normative Laeradr chip profiles.
/// </summary>
public readonly record struct ChipProfile(
    ChipProfileKind Kind,
    int MeshWidth,
    int MeshHeight,
    int SlotsPerTile,
    int ActiveQueueCapacity,
    int ClusterSramCapacityBytes)
{
    public int TileCount => MeshWidth * MeshHeight;

    public long TotalTileSramBytes => (long)TileCount * SlotsPerTile * 16L;

    public static ChipProfile CompactTest { get; } = new(
        ChipProfileKind.CompactTest,
        MeshWidth: 4,
        MeshHeight: 4,
        SlotsPerTile: 32_768,
        ActiveQueueCapacity: 4096,
        ClusterSramCapacityBytes: 16 * 1024 * 1024);

    public static ChipProfile DesktopNative { get; } = new(
        ChipProfileKind.DesktopNative,
        MeshWidth: 8,
        MeshHeight: 8,
        SlotsPerTile: 65_536,
        ActiveQueueCapacity: 4096,
        ClusterSramCapacityBytes: 128 * 1024 * 1024);

    public static ChipProfile HighScale { get; } = new(
        ChipProfileKind.HighScale,
        MeshWidth: 16,
        MeshHeight: 16,
        SlotsPerTile: 65_536,
        ActiveQueueCapacity: 4096,
        ClusterSramCapacityBytes: 256 * 1024 * 1024);

    public static ChipProfile Get(ChipProfileKind kind) => kind switch
    {
        ChipProfileKind.CompactTest => CompactTest,
        ChipProfileKind.DesktopNative => DesktopNative,
        ChipProfileKind.HighScale => HighScale,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown chip profile."),
    };

    public SimulatorConfig ToSimulatorConfig(
        ulong maxSteps = 1_000_000,
        bool enableFullTrace = false,
        bool enableSpilling = true,
        bool validateContainer = true,
        bool allowPrivilegedBootCaps = false,
        ReplayLog? replayInput = null,
        IFaultInjector? faultInjector = null) =>
        new(
            MeshWidth: MeshWidth,
            MeshHeight: MeshHeight,
            SlotsPerTile: SlotsPerTile,
            ActiveQueueCapacity: ActiveQueueCapacity,
            ClusterSramCapacityBytes: ClusterSramCapacityBytes,
            MaxSteps: maxSteps,
            EnableFullTrace: enableFullTrace,
            EnableSpilling: enableSpilling,
            ValidateContainer: validateContainer,
            AllowPrivilegedBootCaps: allowPrivilegedBootCaps,
            ReplayInput: replayInput,
            FaultInjector: faultInjector);

    public static SimulatorConfig CreateConfig(
        ChipProfileKind kind,
        ulong maxSteps = 1_000_000,
        bool enableFullTrace = false,
        bool enableSpilling = true,
        bool validateContainer = true,
        bool allowPrivilegedBootCaps = false,
        ReplayLog? replayInput = null,
        IFaultInjector? faultInjector = null) =>
        Get(kind).ToSimulatorConfig(
            maxSteps,
            enableFullTrace,
            enableSpilling,
            validateContainer,
            allowPrivilegedBootCaps,
            replayInput,
            faultInjector);
}
