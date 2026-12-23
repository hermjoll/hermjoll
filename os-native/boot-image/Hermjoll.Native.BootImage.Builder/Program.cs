using System.Globalization;
using Hermjoll.Native.BootImage;

var outPath = "hermjoll-os.hnbi";
var trustOutPath = "hermjoll-os.trust";
ulong epoch = 1;
string? assetsDir = null;
var networkId = NativeOsBootImageBuilder.DefaultNetworkId;
var networkEpoch = NativeOsBootImageBuilder.DefaultNetworkEpoch;
string? stewardPubkeysPath = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out" when i + 1 < args.Length:
            outPath = args[++i];
            if (string.IsNullOrWhiteSpace(outPath))
            {
                Console.Error.WriteLine("Error: --out must not be empty.");
                return 2;
            }

            break;
        case "--trust-out" when i + 1 < args.Length:
            trustOutPath = args[++i];
            if (string.IsNullOrWhiteSpace(trustOutPath))
            {
                Console.Error.WriteLine("Error: --trust-out must not be empty.");
                return 2;
            }

            break;
        case "--epoch" when i + 1 < args.Length:
            if (!ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out epoch) || epoch == 0)
            {
                Console.Error.WriteLine("Error: --epoch must be a positive integer.");
                return 2;
            }

            break;
        case "--assets-dir" when i + 1 < args.Length:
            assetsDir = args[++i];
            if (string.IsNullOrWhiteSpace(assetsDir))
            {
                Console.Error.WriteLine("Error: --assets-dir must not be empty.");
                return 2;
            }

            break;
        case "--network-id" when i + 1 < args.Length:
            try
            {
                networkId = NativeOsBootImageBuilder.ParseNetworkId(args[++i]);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 2;
            }

            break;
        case "--network-epoch" when i + 1 < args.Length:
            if (!uint.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out networkEpoch) || networkEpoch == 0)
            {
                Console.Error.WriteLine("Error: --network-epoch must be a positive unsigned 32-bit integer.");
                return 2;
            }

            break;
        case "--steward-pubkeys" when i + 1 < args.Length:
            stewardPubkeysPath = args[++i];
            if (string.IsNullOrWhiteSpace(stewardPubkeysPath))
            {
                Console.Error.WriteLine("Error: --steward-pubkeys must not be empty.");
                return 2;
            }

            break;
        case "--help":
        case "-h":
            Console.Out.WriteLine(
                "Usage: Hermjoll.Native.BootImage.Builder --out <path.hnbi> --trust-out <path.trust> " +
                "[--epoch <n>] [--assets-dir <dir>] [--network-id <HMJ1|HMJT|HMJL|0x...>] " +
                "[--network-epoch <u32>] [--steward-pubkeys <path-to-160B-public-keys-file>]");
            return 0;
        default:
            Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
            return 2;
    }
}

try
{
    IReadOnlyList<ReadOnlyMemory<byte>>? stewardPubkeys = null;
    if (stewardPubkeysPath is not null)
    {
        var rawPubkeys = File.ReadAllBytes(stewardPubkeysPath);
        stewardPubkeys = NativeOsBootImageBuilder.ParseStewardPublicKeys(rawPubkeys);
    }

    var built = NativeOsBootImageBuilder.BuildSignedImage(
        signingKey: null,
        bootRollbackEpoch: epoch,
        assetsDirectory: assetsDir,
        networkId: networkId,
        networkEpoch: networkEpoch,
        stewardEd25519PublicKeys: stewardPubkeys);
    NativeOsBootImageBuilder.WriteImageAndTrustAnchor(built, outPath, trustOutPath);

    Console.Out.WriteLine(
        $"Built signed HNBI v1 boot image: {Path.GetFullPath(outPath)} ({built.SignedHnbiBytes.Length:N0} bytes, " +
        $"epoch={built.Manifest.BootRollbackEpoch}, networkId=0x{networkId:X8}, networkEpoch={networkEpoch}, " +
        $"stewardPubkeys={(stewardPubkeys is not null ? "5x32B" : "unprovisioned")}, " +
        $"bundles={built.Bundles.Length}, assets={built.Assets.Length}, " +
        $"runtimeHash={built.RuntimeBundleHash})");
    Console.Out.WriteLine($"Wrote PQ trust anchor: {Path.GetFullPath(trustOutPath)}");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
{
    Console.Error.WriteLine($"Error building signed boot image: {ex.Message}");
    return 1;
}
