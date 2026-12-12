using System.Buffers.Binary;
using System.Globalization;
using Hermjoll.Native.Tcb;
using Laeradr.Simulator.Scaled;

namespace Hermjoll.NativeDesktop;

/// <summary>
/// Command-line startup options for the hardware-only <c>Hermjoll.NativeDesktop</c> launcher
/// (SPEC-OS-NATIVE-BOOT Section 3.2).
/// </summary>
public sealed class NativeDesktopOptions
{
    public const int ExactTrustAnchorBytes = 8 + NativeBootSigningKeyPair.Ed25519PublicKeyLength + NativeBootSigningKeyPair.MlDsa65PublicKeyLength;
    public const int PaddedTrustAnchorBytes = 2048;

    public string BootImagePath { get; set; } = "hermjoll-os.hnbi";

    public string TrustAnchorPath { get; set; } = "hermjoll-os.trust";

    public string? DiskImagePath { get; set; }

    public ChipProfileKind MeshProfile { get; set; } = ChipProfileKind.DesktopNative;

    public int UdpPort { get; set; }

    public bool Headless { get; set; }

    public int HeadlessTicks { get; set; } = 1;

    public string? RecordReplayPath { get; set; }

    public string? ReplayPath { get; set; }

    public bool ShowHelp { get; set; }

    public static NativeDesktopOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var opts = new NativeDesktopOptions();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--boot-image" when i + 1 < args.Length:
                    opts.BootImagePath = RequireNonEmpty(args[++i], "--boot-image");
                    break;
                case "--trust-anchor" when i + 1 < args.Length:
                    opts.TrustAnchorPath = RequireNonEmpty(args[++i], "--trust-anchor");
                    break;
                case "--disk-image" when i + 1 < args.Length:
                    opts.DiskImagePath = RequireNonEmpty(args[++i], "--disk-image");
                    break;
                case "--mesh" when i + 1 < args.Length:
                    opts.MeshProfile = ParseMeshProfile(args[++i]);
                    break;
                case "--udp-port" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                        || port < 0
                        || port > 65535)
                    {
                        throw new ArgumentException("Invalid --udp-port value (expected 0..65535).");
                    }

                    opts.UdpPort = port;
                    break;
                case "--headless":
                    opts.Headless = true;
                    break;
                case "--headless-ticks" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) || ticks < 0)
                    {
                        throw new ArgumentException("Invalid --headless-ticks value.");
                    }

                    opts.HeadlessTicks = ticks;
                    break;
                case "--record-replay" when i + 1 < args.Length:
                    opts.RecordReplayPath = RequireNonEmpty(args[++i], "--record-replay");
                    break;
                case "--replay" when i + 1 < args.Length:
                    opts.ReplayPath = RequireNonEmpty(args[++i], "--replay");
                    break;
                case "--help":
                case "-h":
                    opts.ShowHelp = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown or incomplete CLI argument: '{args[i]}'.");
            }
        }

        return opts;
    }

    public static ChipProfileKind ParseMeshProfile(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return raw.ToUpperInvariant() switch
        {
            "4X4" or "COMPACT" or "COMPACTTEST" => ChipProfileKind.CompactTest,
            "8X8" or "DESKTOP" or "DESKTOPNATIVE" => ChipProfileKind.DesktopNative,
            "16X16" or "HIGH" or "HIGHSCALE" => ChipProfileKind.HighScale,
            _ => throw new ArgumentException($"Unsupported --mesh profile '{raw}'; expected 4x4, 8x8, or 16x16."),
        };
    }

    /// <summary>
    /// Decodes and strictly validates a binary <c>.trust</c> anchor file encoded by
    /// <see cref="NativeBootTrustAnchor.EncodeForBootBuffer"/> (exact 1992 bytes or 2048-byte zero-padded).
    /// </summary>
    public static NativeBootTrustAnchor LoadTrustAnchorFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != ExactTrustAnchorBytes && bytes.Length != PaddedTrustAnchorBytes)
        {
            throw new InvalidDataException(
                $"Trust anchor file '{path}' has invalid length {bytes.Length} bytes (expected {ExactTrustAnchorBytes} or {PaddedTrustAnchorBytes}).");
        }

        for (var i = ExactTrustAnchorBytes; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
            {
                throw new InvalidDataException($"Trust anchor file '{path}' contains non-zero trailing padding at byte {i}.");
            }
        }

        var epoch = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(0, 8));
        var edPub = bytes.AsSpan(8, NativeBootSigningKeyPair.Ed25519PublicKeyLength).ToArray();
        var mlPub = bytes.AsSpan(8 + NativeBootSigningKeyPair.Ed25519PublicKeyLength, NativeBootSigningKeyPair.MlDsa65PublicKeyLength).ToArray();
        return new NativeBootTrustAnchor(edPub, mlPub, epoch);
    }

    private static string RequireNonEmpty(string value, string flagName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"CLI flag '{flagName}' requires a non-empty value.");
        }

        return value;
    }

    public static string UsageText =>
        "Usage: Hermjoll.NativeDesktop --boot-image <path.hnbi> --trust-anchor <path.trust> " +
        "[--disk-image <path.hdsk>] [--mesh 4x4|8x8|16x16] [--udp-port <port>] [--headless] " +
        "[--headless-ticks <n>] [--record-replay <path>] [--replay <path>]";
}
