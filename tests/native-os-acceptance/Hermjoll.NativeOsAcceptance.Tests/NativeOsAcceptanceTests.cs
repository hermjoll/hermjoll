using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.Native.BootImage;
using Hermjoll.Native.Tcb;
using Hermjoll.NativeDesktop;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack on-chip acceptance gate and mechanical Zero-C#-OS-Logic boundary audit for
/// Ring <c>R7-08</c> (ADR-002 Section 3.2 + SPEC-OS-NATIVE-BOOT Section 3.3).
/// Every test boots the REAL PQ-signed <c>"HNBI"</c> v1 native Verdandi OS image on
/// <c>8x8</c> BSP <see cref="NativeMachineHost"/> with zero mocks and zero C# OS logic!
/// </summary>
[Collection("NativeLoopbackUdp")]
public sealed class NativeOsAcceptanceTests
{
    private const int TrigNicBeacon = 1;
    private const int TrigCheckpointSync = 2;
    private const int TrigRunLiveCode = 3;
    private const int TrigNetSendActorMsg = 4;
    private const int TrigNetPushHjob = 5;
    private const int TrigSetLiveCodeSrc = 6;

    private static readonly Lazy<BuiltNativeBootImage> CachedBootImage = new(() =>
        NativeOsBootImageBuilder.BuildSignedImage(signingKey: null, bootRollbackEpoch: 1));

    internal static BuiltNativeBootImage SharedImage => CachedBootImage.Value;

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 12, 20, 30, 0, TimeSpan.Zero);

    private static Func<JulianDate> FixedClockSource => static () => JulianDate.FromDateTimeOffset(FixedUtcTimestamp);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hermjoll.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate Hermjoll repository root.");
    }

    private static uint ReadRamU32(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[4];
        host.ReadRamBytes(offset, buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    private static ulong ReadRamU64(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[8];
        host.ReadRamBytes(offset, buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    private static float ReadRamF32(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[4];
        host.ReadRamBytes(offset, buf);
        return BitConverter.UInt32BitsToSingle(BinaryPrimitives.ReadUInt32LittleEndian(buf));
    }

    private static byte[] ReadRamSlice(NativeMachineHost host, int offset, int length)
    {
        var buf = new byte[length];
        host.ReadRamBytes(offset, buf);
        return buf;
    }

    private static byte[] ReadVaultDmaSlice(NativeMachineHost host, int offset, int length)
    {
        var buf = new byte[length];
        host.ReadVaultDmaBytes(offset, buf);
        return buf;
    }

    private static void TypeAscii(NativeMachineHost host, string text)
    {
        foreach (var ch in text)
        {
            host.InjectKeyEvent((uint)char.ToUpperInvariant(ch), ch, isPressed: true);
        }
    }

    private static void TypePassphraseAndSubmit(NativeMachineHost host, string passphrase)
    {
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
        _ = host.StepFrameTick(); // U3 Phase 1 (Tick N): validate & render busy-disabled frame
        if (!string.IsNullOrEmpty(passphrase))
        {
            Assert.NotEqual(0u, ReadRamU32(host, 396));
            Assert.Equal(1u, ReadRamU32(host, 8));
            _ = host.StepFrameTick(); // U3 Phase 2 (Tick N+1): execute Argon2id/AEAD/disk & clear busy op
            Assert.Equal(0u, ReadRamU32(host, 396));
        }
    }

    private static void CreatePersonaViaFlowB(
        NativeMachineHost host,
        string name,
        string passphrase,
        string? confirmPassphrase = null,
        bool joinDomain = false)
    {
        var confirm = confirmPassphrase ?? passphrase;
        var totalEvents = name.Length + passphrase.Length + confirm.Length + (joinDomain ? 5 : 4);
        // Flow B CreateNew starts with focus in Persona Name (2).
        // Batch into a single hardware tick whenever <= 60 events!
        TypeAscii(host, name);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Domain toggle
        if (joinDomain)
        {
            host.InjectKeyEvent(32u, 32u, isPressed: true); // Space -> Join Domain
        }

        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Passphrase
        if (totalEvents > 60)
        {
            _ = host.StepFrameTick();
        }

        TypeAscii(host, passphrase);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Confirm Passphrase
        if (totalEvents > 60)
        {
            _ = host.StepFrameTick();
        }

        TypeAscii(host, confirm);
        host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter -> Create Persona & Unlock
        _ = host.StepFrameTick(); // U3 Phase 1 (Tick N): validate & render busy-disabled frame
        if (!string.IsNullOrEmpty(name)
            && !string.IsNullOrEmpty(passphrase)
            && string.Equals(passphrase, confirm, StringComparison.Ordinal))
        {
            Assert.Equal(3u, ReadRamU32(host, 396)); // PendingSubmitCreateNew
            Assert.Equal(1u, ReadRamU32(host, 8));   // Still locked while busy
            _ = host.StepFrameTick(); // U3 Phase 2 (Tick N+1): execute Argon2id/AEAD/disk & clear busy op
            Assert.Equal(0u, ReadRamU32(host, 396));
        }
    }

    private readonly record struct FlowBButtonGeometry(
        int SearchCenterX,
        int SearchCenterY,
        int Row0CenterX,
        int Row0CenterY,
        int NewPersonaBtnCenterX,
        int NewPersonaBtnCenterY,
        int UnlockBtnCenterX,
        int UnlockBtnCenterY,
        int CreateBtnCenterX,
        int CreateBtnCenterY);

    private static FlowBButtonGeometry ComputeFlowBGeometry(int vpW, int vpH)
    {
        var cw = Math.Clamp((vpW * 88) / 100, 320, 720);
        var ch = Math.Clamp((vpH * 82) / 100, 240, 410);
        var cx = (vpW - cw) / 2;
        var cy = (vpH - ch) / 2;
        var railW = (cw * 38) / 100;
        var rx = cx + railW;
        var rw = cw - railW;
        var lx = cx + 12;
        var lw = railW - 24;
        var px = rx + 22;
        var pw = rw - 44;
        var compact = ch < 350;

        var searchY = compact ? cy + 12 : cy + 14;
        var searchH = compact ? 26 : 28;
        var listY = compact ? cy + 56 : cy + 66;
        var rowH = compact ? 30 : 38;
        var newH = compact ? 28 : 32;
        var newY = (cy + ch) - (newH + (compact ? 10 : 12));
        var unlockBtnY = compact ? cy + 186 : cy + 234;
        var unlockBtnH = compact ? 34 : 38;
        var createBtnY = compact ? cy + 216 : cy + 306;
        var createBtnH = compact ? 32 : 38;

        return new FlowBButtonGeometry(
            SearchCenterX: lx + (lw / 2),
            SearchCenterY: searchY + (searchH / 2),
            Row0CenterX: lx + (lw / 2),
            Row0CenterY: listY + (rowH / 2),
            NewPersonaBtnCenterX: lx + (lw / 2),
            NewPersonaBtnCenterY: newY + (newH / 2),
            UnlockBtnCenterX: px + (pw / 2),
            UnlockBtnCenterY: unlockBtnY + (unlockBtnH / 2),
            CreateBtnCenterX: px + (pw / 2),
            CreateBtnCenterY: createBtnY + (createBtnH / 2));
    }

    private static (int LabelCenterX, int LabelCenterY, int LockBtnCenterX, int LockBtnCenterY) ComputeGalleryHudPillCenters(int vpW, int vpH)
    {
        var pw = vpW < 600 ? 216 : 224;
        if (vpW >= 64 && pw > vpW - 16)
        {
            pw = vpW - 16;
        }

        var px = (vpW - pw) / 2;
        const int py = 8;
        const int ph = 26;
        var divX = (px + pw) - 64;
        if (divX < px + 80)
        {
            divX = px + (pw / 2);
        }

        var lbX = divX + 4;
        var lbY = py + 3;
        var lbW = ((px + pw) - lbX) - 3;
        var lbH = ph - 6;
        return (
            LabelCenterX: px + ((divX - px) / 2),
            LabelCenterY: py + (ph / 2),
            LockBtnCenterX: lbX + (lbW / 2),
            LockBtnCenterY: lbY + (lbH / 2));
    }

    private static int CompareNodeId(NativeMachineHost a, NativeMachineHost b)
    {
        for (var i = 0; i < 4; i++)
        {
            var wa = ReadRamU64(a, 32 + (i * 8));
            var wb = ReadRamU64(b, 32 + (i * 8));
            if (wa != wb)
            {
                return wa < wb ? -1 : 1;
            }
        }

        return 0;
    }

    private static bool TryGetEstablishedPeerSession(NativeMachineHost host, out ulong localSessionId, out ulong remoteSessionId)
    {
        for (var slot = 0; slot < 4; slot++)
        {
            var off = 4096 + (slot * 320);
            if (ReadRamU32(host, off) == 1u && ReadRamU32(host, off + 4) == 2u)
            {
                localSessionId = ReadRamU64(host, off + 24);
                remoteSessionId = ReadRamU64(host, off + 32);
                return true;
            }
        }

        localSessionId = 0;
        remoteSessionId = 0;
        return false;
    }

    private static string ReadRosterString(NativeMachineHost host, int rosterBaseOffset, int slot, int strOffset, int lenOffset)
    {
        var entryOff = rosterBaseOffset + (slot * 320);
        var len = (int)Math.Min(ReadRamU32(host, entryOff + lenOffset), 32u);
        if (len <= 0)
        {
            return string.Empty;
        }

        return Encoding.ASCII.GetString(ReadRamSlice(host, entryOff + strOffset, len));
    }

    // =========================================================================
    // GATE 1: Mechanical Zero-C#-OS-Logic Boundary Audit (ADR-002 Section 3.2)
    // =========================================================================
    [Fact]
    public void ZeroCSharpOsLogic_MechanicalBoundaryAudit()
    {
        string[] forbiddenPrefixes =
        [
            "Hermjoll.OS.",
            "Hermjoll.Network.",
            "Verdandi.",
        ];

        string[] forbiddenExact =
        [
            "Hermjoll.Native.Microkernel",
            "Hermjoll.Native.Persistence",
            "Hermjoll.Native.Network",
            "Hermjoll.Native.Identity",
            "Hermjoll.Native.Payments",
            "Hermjoll.Native.UxShell",
            "Hermjoll.Native.Apps",
            "Hermjoll.Native.BootImage",
            "Hermjoll.Native.BootImage.Builder",
        ];

        bool IsForbidden(string name) =>
            forbiddenPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || forbiddenExact.Any(e => string.Equals(name, e, StringComparison.OrdinalIgnoreCase));

        var root = FindRepoRoot();
        var csprojPath = Path.Combine(root, "os", "desktop", "Hermjoll.NativeDesktop", "Hermjoll.NativeDesktop.csproj");
        Assert.True(File.Exists(csprojPath), $"Missing {csprojPath}");

        var doc = XDocument.Load(csprojPath);
        var projRefs = doc.Descendants("ProjectReference")
            .Select(static el => (string?)el.Attribute("Include") ?? string.Empty)
            .ToArray();
        Assert.NotEmpty(projRefs);

        var allowedProjNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Laeradr.Isa",
            "Laeradr.Simulator",
            "Laeradr.Peripherals",
            "Laeradr.Peripherals.Audio",
            "Hermjoll.Native.Tcb",
        };

        foreach (var include in projRefs)
        {
            var projName = Path.GetFileNameWithoutExtension(include.Replace('\\', Path.DirectorySeparatorChar));
            Assert.False(IsForbidden(projName), $"Forbidden project reference '{projName}' found in Hermjoll.NativeDesktop.csproj!");
            Assert.Contains(projName, allowedProjNames);
        }

        var rootAsm = typeof(NativeMachineHost).Assembly;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>();
        queue.Enqueue(rootAsm);
        visited.Add(rootAsm.GetName().Name ?? string.Empty);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var refName in current.GetReferencedAssemblies())
            {
                var simpleName = refName.Name ?? string.Empty;
                Assert.False(
                    IsForbidden(simpleName),
                    $"Forbidden direct or transitive assembly reference '{simpleName}' reachable from Hermjoll.NativeDesktop (via {current.GetName().Name})!");

                if (!visited.Add(simpleName))
                {
                    continue;
                }

                if (simpleName.StartsWith("Hermjoll.", StringComparison.OrdinalIgnoreCase)
                    || simpleName.StartsWith("Laeradr.", StringComparison.OrdinalIgnoreCase))
                {
                    var loaded = Assembly.Load(refName);
                    queue.Enqueue(loaded);
                }
            }
        }

        var axamlPath = Path.Combine(root, "os", "desktop", "Hermjoll.NativeDesktop", "MainWindow.axaml");
        Assert.True(File.Exists(axamlPath), $"Missing {axamlPath}");
        var axaml = File.ReadAllText(axamlPath);

        Assert.Contains("x:Name=\"FramebufferImage\"", axaml, StringComparison.Ordinal);
        string[] forbiddenChromeTokens =
        [
            "<TextBox",
            "PasswordChar",
            "<Button",
            "<ToggleButton",
            "<ListBox",
            "Unlock Vault",
            "Peers",
            "Toolbar",
            "Hermjoll.OS.Host",
        ];
        foreach (var token in forbiddenChromeTokens)
        {
            Assert.DoesNotContain(token, axaml, StringComparison.OrdinalIgnoreCase);
        }
    }

    // =========================================================================
    // GATE 2: Signed "HNBI" Round-Trip, Trust Validation & Tamper/Cap Controls
    // =========================================================================
    [Fact]
    public void SignedHnbiBootImage_RoundTrip_And_TamperRollbackNegativeControls()
    {
        var built = SharedImage;
        var hnbiBytes = built.SignedHnbiBytes.ToArray();

        // 1. Verify bundles & embedded Noto HVGF assets round-trip cleanly.
        var parsed = NativeBootImageCodec.VerifyAndParse(hnbiBytes, built.TrustAnchor);
        Assert.True(parsed.Succeeded, parsed.ErrorReason);
        Assert.NotNull(parsed.Image);
        Assert.Equal(HnbiBundleKind.TcbLasm, parsed.Image!.Bundles[0].Kind);
        Assert.Contains(parsed.Image.Manifest.Services, static s => s.ServiceName == NativeOsBootImageBuilder.RuntimeServiceName);
        Assert.Equal(5, parsed.Image.Assets.Length);
        Assert.Contains(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansAssetId && a.Data.Length > 100_000);
        Assert.Contains(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansMonoAssetId && a.Data.Length > 100_000);
        Assert.Contains(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansSdfAtlasAssetId && a.Data.Length == (int)HsdfAtlasBaker.TotalBytes);
        Assert.Contains(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansMonoSdfAtlasAssetId && a.Data.Length == (int)HsdfAtlasBaker.TotalBytes);
        Assert.Contains(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.GovernanceAnchorAssetId && a.Data.Length == NativeOsBootImageBuilder.HgovByteSize);

        // 2. Negative control (a): 1-bit flip inside the .lbc runtime bundle MUST fail closed!
        var bundleDirOff = NativeBootImageCodec.HnbiHeaderSize + NativeBootImageCodec.BundleDirEntrySize;
        var bundle1Offset = (int)BinaryPrimitives.ReadUInt64LittleEndian(hnbiBytes.AsSpan(bundleDirOff + 32, 8));
        var tamperedBundle = (byte[])hnbiBytes.Clone();
        tamperedBundle[bundle1Offset + 64] ^= 0x01;
        using (var host = new NativeMachineHost(new NativeMachineConfig(Profile: ChipProfileKind.CompactTest)))
        {
            var res = host.BootFromSignedImage(tamperedBundle, built.TrustAnchor);
            Assert.False(res.Succeeded);
            Assert.Equal(NativeKernelErrorCodes.BootVerificationFailed, res.ErrorCode);
        }

        // 3. Negative control (b): 1-bit flip inside embedded NotoSans-Hermjoll.hvgf MUST fail closed!
        var assetDirOff = NativeBootImageCodec.HnbiHeaderSize + (built.Bundles.Length * NativeBootImageCodec.BundleDirEntrySize);
        var asset0Offset = (int)BinaryPrimitives.ReadUInt64LittleEndian(hnbiBytes.AsSpan(assetDirOff + 64, 8));
        var tamperedFont = (byte[])hnbiBytes.Clone();
        tamperedFont[asset0Offset + 128] ^= 0x80;
        Assert.False(NativeBootImageCodec.VerifyAndParse(tamperedFont, built.TrustAnchor).Succeeded);

        // 4. Negative control (c): wrong PQ trust anchor key MUST fail closed!
        var wrongAnchor = NativeBootSigningKeyPair.Generate().CreateTrustAnchor(lastSealedEpoch: 1);
        Assert.False(NativeBootImageCodec.VerifyAndParse(hnbiBytes, wrongAnchor).Succeeded);

        // 5. Negative control (d): anti-rollback epoch < LastSealedEpoch MUST fail closed!
        var higherEpochAnchor = built.TrustAnchor with { LastSealedEpoch = built.Manifest.BootRollbackEpoch + 1 };
        Assert.False(NativeBootImageCodec.VerifyAndParse(hnbiBytes, higherEpochAnchor).Succeeded);

        // 6. Negative control (e): signed non-TCB bundle containing forged NodeKind.Cap MUST be rejected by Boot ROM!
        var forgedTpl = new NetTemplate(
            Name: "forged_main",
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: SeamMetadata.Default,
            Nodes: ImmutableArray.Create(NodeDescriptor.Cap(targetId: 1u, generation: 2u, permissions: 0x00FF)),
            Wires: ImmutableArray.Create(new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))),
            ActivePairs: ImmutableArray<ActivePair>.Empty);
        forgedTpl = forgedTpl with { ContentHash = LbcCodec.ComputeTemplateHash(forgedTpl) };
        var forgedContainer = new LaeradrContainer(
            FormatVersion: 1,
            FeatureFlags: 0,
            Imports: ImmutableArray<ImportEntry>.Empty,
            Templates: ImmutableArray.Create(forgedTpl),
            ConstantChunks: ImmutableArray<ConstantChunk>.Empty,
            EntryTemplateIndex: 0);
        var forgedEncoded = LbcCodec.Encode(forgedContainer);
        Assert.True(forgedEncoded.IsSuccess);
        var forgedHash = LbcCodec.ComputeContainerHash(forgedEncoded.Value!);

        var signer = NativeBootSigningKeyPair.Generate();
        var tcb = NativeTcbCatalog.CoreBundle;
        var forgedBundles = ImmutableArray.Create(
            new HnbiBundlePayload(HnbiBundleKind.TcbLasm, tcb.LbcBytes, tcb.ContentHash),
            new HnbiBundlePayload(HnbiBundleKind.VerdandiService, forgedEncoded.Value!, forgedHash));
        var forgedManifest = new HbmfBootManifest(
            1,
            ImmutableArray.Create(new HbmfServiceEntry(
                "ForgedService",
                forgedHash,
                new HbmfBudgetSlice(100_000, 1024, 65_536, 4, 16, 1, 0, ulong.MaxValue),
                DeviceGrantsMask: 0,
                RestartPolicy: 0,
                PriorityClass: 1)));
        var forgedHnbi = NativeBootImageCodec.BuildSignedBootImage(forgedManifest, forgedBundles, [], signer);
        using (var forgedHost = new NativeMachineHost(new NativeMachineConfig(Profile: ChipProfileKind.CompactTest)))
        {
            var forgedBoot = forgedHost.BootFromSignedImage(forgedHnbi, signer.CreateTrustAnchor(1));
            Assert.False(forgedBoot.Succeeded);
            Assert.Contains("IsaValidator", forgedBoot.ErrorReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // 7. Negative control (f) [M-2]: Strict .trust anchor file length & zero-padding validation!
        var tmpTrust = Path.Combine(Path.GetTempPath(), $"hermjoll-trust-{Guid.NewGuid():N}.trust");
        try
        {
            var validTrust = built.TrustAnchor.EncodeForBootBuffer();
            Assert.Equal(NativeDesktopOptions.PaddedTrustAnchorBytes, validTrust.Length);
            File.WriteAllBytes(tmpTrust, validTrust);
            var loaded = NativeDesktopOptions.LoadTrustAnchorFromFile(tmpTrust);
            Assert.Equal(built.TrustAnchor.LastSealedEpoch, loaded.LastSealedEpoch);

            // Wrong length (e.g., 2049 bytes) MUST throw InvalidDataException!
            File.WriteAllBytes(tmpTrust, [.. validTrust, 0]);
            Assert.Throws<InvalidDataException>(() => NativeDesktopOptions.LoadTrustAnchorFromFile(tmpTrust));

            // Non-zero trailing padding byte at offset 1992 MUST throw InvalidDataException!
            var badPad = (byte[])validTrust.Clone();
            badPad[NativeDesktopOptions.ExactTrustAnchorBytes] = 0x55;
            File.WriteAllBytes(tmpTrust, badPad);
            Assert.Throws<InvalidDataException>(() => NativeDesktopOptions.LoadTrustAnchorFromFile(tmpTrust));
        }
        finally
        {
            if (File.Exists(tmpTrust))
            {
                File.Delete(tmpTrust);
            }
        }

        // 8. Negative control (g) [H-5]: Double-boot on an already booted host MUST fail closed!
        //    Also verify default NativeMachineConfig (UtcClockSource == null) wires live host UTC clock (>= 2025, not J2000!).
        using var liveClockHost = new NativeMachineHost(new NativeMachineConfig(Profile: ChipProfileKind.CompactTest));
        var liveUtc = liveClockHost.Chip.ClockActor.ReadUtcJulianDate().UtcJulianDate.ToDateTimeOffset();
        Assert.True(liveUtc.Year >= 2025, $"Expected live host UTC year >= 2025 when UtcClockSource is null, got {liveUtc:O}.");

        using var doubleHost = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.CompactTest,
            DeterministicEntropySeed: 1234UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));
        Assert.True(doubleHost.BootFromSignedImage(hnbiBytes, built.TrustAnchor).Succeeded);
        Assert.False(doubleHost.BootFromSignedImage(hnbiBytes, built.TrustAnchor).Succeeded);
    }

    // =========================================================================
    // GATE 3: Zero-Default-User Fresh Boot -> Flow B Create Validation ->
    //         Multi-Persona Isolation (Admin vs Standard) -> Super+L Zeroization ->
    //         Cold Reboot Persistence & Cross-Persona Rejection on 8x8 Chip
    // =========================================================================
    [Fact]
    public void ColdBoot_VaultLock_Argon2idUnlock_Interactive3DGallery_And_ColdRebootPersistence_On_8x8_Chip()
    {
        const string alphaPass = "alpha-secret-2026";
        const string betaPass = "beta-secret-2026";
        var diskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r802-{Guid.NewGuid():N}.hdsk");
        try
        {
            byte[] gordonNodeId;
            float gordonYaw;
            float gordonY;
            float gordonFov;
            float workYaw;
            float workY;
            float workFov;

            // --- SESSION 1: FRESH BOOT ON BLANK .hdsk DISK (ZERO DEFAULT USER!) ---
            using (var host1 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x00A1_B2C3_D4E5_F601UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 960,
                InitialHeight: 540)))
            {
                Assert.Equal(64, host1.Chip.TileCount);
                var boot = host1.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
                Assert.True(boot.Succeeded, boot.ErrorReason);
                Assert.Equal(1UL, host1.Display.FrameSequence);

                // SPEC-UX-LOGIN-LOCK-SCREEN Section 6.1: Zero Default User on Fresh Boot!
                Assert.Equal(0x534F_4A48u, ReadRamU32(host1, 0));   // "HJOS"
                Assert.Equal(1u, ReadRamU32(host1, 4));             // FirstBoot
                Assert.Equal(0u, ReadRamU32(host1, 272));           // vault_enrolled == 0
                Assert.Equal(0u, ReadRamU32(host1, 352));           // local_persona_count == 0
                Assert.Equal(2u, ReadRamU32(host1, 364));           // login_mode == CreateNew (2)
                Assert.Equal(2u, ReadRamU32(host1, 368));           // login_focus == CreateName (2)
                Assert.Equal(1u, ReadRamU32(host1, 8));             // vault_locked == 1
                Assert.Equal(1u, ReadRamU32(host1, 92));            // vault_blank_mode == 1
                Assert.Equal(0u, ReadRamU32(host1, 88));            // 0 compartment cards while locked
                Assert.Equal(1u, ReadRamU32(host1, 220));           // NotoSans-Hermjoll.hvgf parsed from BootRomBufferCap!
                Assert.True(ReadRamU32(host1, 84) > 0u);            // Real HVGF glyph commands emitted!
                Assert.All(ReadRamSlice(host1, 32, 32), static b => Assert.Equal(0, b));   // Zero NodeId until created!
                Assert.All(ReadRamSlice(host1, 412, 32), static b => Assert.Equal(0, b));  // Zero admin_persona_id!

                // Verify ZERO "HVLT" / "HDSK" / "HPRS" blocks written to blank .hdsk disk!
                Assert.Equal(0UL, host1.Disk.TotalBlocksWritten);

                var lockedHash = host1.Display.ComputeFrontBufferSha256();
                Assert.NotEqual(ContentHash.Zero, lockedHash);

                // Pixel (16, 16) in locked Pre-3D mode MUST be pure LightAtelier backdrop (236, 233, 226, 255)!
                host1.Display.CopyFrontBufferSnapshot(out var lockedMode, out var lockedPixels);
                var tlOff = (16 * (int)lockedMode.StrideBytes) + (16 * 4);
                Assert.Equal(236, lockedPixels[tlOff + 0]);
                Assert.Equal(233, lockedPixels[tlOff + 1]);
                Assert.Equal(226, lockedPixels[tlOff + 2]);

                // While locked, Layer 1 shortcuts, pointer drag/wheel, TrigSetLiveCodeSrc, TrigRunLiveCode,
                // and empty Create submit MUST all be blocked!
                var lockedYaw = ReadRamF32(host1, 104);
                var lockedY = ReadRamF32(host1, 108);
                var lockedFov = ReadRamF32(host1, 112);
                host1.InjectKeyEvent(18u, 0u, isPressed: true, modifiers: 4u); // Alt
                host1.InjectKeyEvent(78u, 0u, isPressed: true, modifiers: 2u); // Ctrl+N
                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 480, 270, buttons: 4u);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerMove, 540, 310, buttons: 4u, dx: 60, dy: 40);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerUp, 540, 310, buttons: 0u);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerWheel, 480, 270, wheelDeltaY: 120);
                host1.InjectHardwareSignal(TrigSetLiveCodeSrc, auxPayload: Encoding.UTF8.GetBytes("func Main yields i32 ret 1 end"));
                host1.InjectHardwareSignal(TrigRunLiveCode);
                host1.InjectKeyEvent(13u, 0u, isPressed: true); // Empty Enter -> Name Required (2)
                _ = host1.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host1, 396)); // Instant client-side validation error (never enters busy!)
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(0u, ReadRamU32(host1, 352)); // still 0 local personas
                Assert.Equal(2u, ReadRamU32(host1, 284)); // AuthErrNameRequired
                Assert.Equal(0u, ReadRamU32(host1, 96));
                Assert.Equal(0u, ReadRamU32(host1, 100));
                Assert.Equal(lockedYaw, ReadRamF32(host1, 104));
                Assert.Equal(lockedY, ReadRamF32(host1, 108));
                Assert.Equal(lockedFov, ReadRamF32(host1, 112));
                Assert.Equal(49u, ReadRamU32(host1, 204)); // default live code source untouched!
                Assert.Equal(0u, ReadRamU32(host1, 200));  // run_count == 0

                // Create Persona Form Negative Control (a): Name filled, empty Passphrase -> AuthErrPassRequired (3)!
                TypeAscii(host1, "Gordon");
                host1.InjectKeyEvent(13u, 0u, isPressed: true);
                _ = host1.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host1, 396)); // Instant validation error
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(0u, ReadRamU32(host1, 352));
                Assert.Equal(3u, ReadRamU32(host1, 284)); // AuthErrPassRequired

                // Create Persona Form Negative Control (b): Confirm Passphrase Mismatch -> AuthErrPassMismatch (4) + FULL zeroization!
                host1.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Domain
                host1.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Passphrase
                TypeAscii(host1, alphaPass);
                host1.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Confirm
                _ = host1.StepFrameTick();
                TypeAscii(host1, "mismatched-confirm");
                host1.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
                _ = host1.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host1, 396)); // Instant validation error
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(0u, ReadRamU32(host1, 352));
                Assert.Equal(4u, ReadRamU32(host1, 284)); // AuthErrPassMismatch
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b));  // Passphrase wiped!
                Assert.All(ReadRamSlice(host1, 9216, 256), static b => Assert.Equal(0, b)); // Confirm passphrase wiped!
                Assert.All(ReadVaultDmaSlice(host1, 4096, 256), static b => Assert.Equal(0, b));
                Assert.Equal(0UL, host1.Disk.TotalBlocksWritten); // STILL zero disk writes!

                // Create Persona 1 ("Gordon", Personal Domain -> "gordon.personal", alphaPass):
                // Name "Gordon" is still in CreateName box; click Passphrase box or Tab from Confirm -> Name -> Domain -> Pass -> Confirm!
                // On 960x540 Flow B card (cx=120, cy=65, rail_w=273, rx=393, px=415, c_pass_y=247, c_conf_y=305):
                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 460, 260, buttons: 1u); // Focus Passphrase
                _ = host1.StepFrameTick();
                TypeAscii(host1, alphaPass);
                host1.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Confirm
                _ = host1.StepFrameTick();
                TypeAscii(host1, alphaPass);
                host1.InjectKeyEvent(13u, 0u, isPressed: true); // Enter -> Create Persona & Unlock!
                _ = host1.StepFrameTick(); // U3 Phase 1 (Tick N): busy-disabled frame
                Assert.Equal(3u, ReadRamU32(host1, 396)); // PendingSubmitCreateNew
                Assert.Equal(1u, ReadRamU32(host1, 8));   // Still locked while busy
                _ = host1.StepFrameTick(); // U3 Phase 2 (Tick N+1): Argon2id + AEAD + disk
                Assert.Equal(0u, ReadRamU32(host1, 396));

                Assert.Equal(1u, ReadRamU32(host1, 272)); // vault_enrolled == 1
                Assert.Equal(1u, ReadRamU32(host1, 352)); // local_persona_count == 1
                Assert.Equal(0u, ReadRamU32(host1, 356)); // active_slot_idx == 0
                Assert.Equal(1u, ReadRamU32(host1, 376)); // First Persona receives MachineAdminCapSet (is_machine_admin == 1)!
                Assert.Equal(1u, ReadRamU32(host1, 10240 + 4)); // HPRS slot 0 is_machine_admin == 1
                Assert.Equal("Gordon", ReadRosterString(host1, 10240, 0, 136, 8));
                Assert.Equal("gordon.personal", ReadRosterString(host1, 10240, 0, 168, 12));
                Assert.Equal(0u, ReadRamU32(host1, 8));   // vault_locked == 0
                Assert.Equal(0u, ReadRamU32(host1, 92));  // vault_blank_mode == 0
                Assert.True(ReadRamU32(host1, 88) >= 3u); // Visible 3:4 curved portrait compartments rendered!
                Assert.True(ReadRamU32(host1, 84) >= 20u);// Live UTC Clock HUD + NotoSans HVGF glyphs rendered!

                gordonNodeId = ReadRamSlice(host1, 32, 32);
                Assert.Contains(gordonNodeId, static b => b != 0);

                // [MEDIUM-1] Verify SubmitCreateNewPersona restored unlocked 64B Ed25519 keypair into VaultGate OffsetActiveKeySlot (5120..5184)!
                var activeKeySlotAfterCreate = ReadVaultDmaSlice(host1, 5120, 64);
                Assert.Contains(activeKeySlotAfterCreate, static b => b != 0);
                Assert.Equal(ReadRamSlice(host1, 288, 64), activeKeySlotAfterCreate);

                // ALL 256 passphrase RAM + 256 confirm RAM + 256 DMA passphrase bytes MUST be zeroized!
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadRamSlice(host1, 9216, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadVaultDmaSlice(host1, 4096, 256), static b => Assert.Equal(0, b));

                var unlockedHash = host1.Display.ComputeFrontBufferSha256();
                Assert.NotEqual(lockedHash, unlockedHash);

                // Dynamic ResizeDisplay -> verify new mode!
                Assert.True(host1.ResizeDisplay(800, 450));
                _ = host1.StepFrameTick();
                Assert.Equal(800u, host1.Display.ActiveMode.Width);
                Assert.Equal(450u, host1.Display.ActiveMode.Height);

                // Middle-mouse drag yaw orbit + Y-pan + wheel FOV zoom for Gordon!
                var yawBefore = ReadRamF32(host1, 104);
                var yBefore = ReadRamF32(host1, 108);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 400, 225, buttons: 4u);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerMove, 460, 265, buttons: 4u, dx: 60, dy: 40);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerUp, 460, 265, buttons: 0u);
                _ = host1.StepFrameTick();
                gordonYaw = ReadRamF32(host1, 104);
                gordonY = ReadRamF32(host1, 108);
                Assert.NotEqual(yawBefore, gordonYaw);
                Assert.NotEqual(yBefore, gordonY);

                var fovBefore = ReadRamF32(host1, 112);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerWheel, 400, 225, wheelDeltaY: 120);
                _ = host1.StepFrameTick();
                gordonFov = ReadRamF32(host1, 112);
                Assert.True(gordonFov < fovBefore, $"Expected FOV zoom-in ({gordonFov} < {fovBefore}).");

                // Alt Semantic Overlay + Ctrl+N Companion Sheet + Esc dismiss!
                host1.InjectKeyEvent(18u, 0u, isPressed: true);
                _ = host1.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host1, 96));

                host1.InjectKeyEvent(78u, 0u, isPressed: true, modifiers: 2u);
                _ = host1.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host1, 100));

                host1.InjectKeyEvent(27u, 0u, isPressed: true);
                _ = host1.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host1, 96));
                Assert.Equal(0u, ReadRamU32(host1, 100));

                // Persist Gordon's isolated "HGAL" + "HPRS" + "HDSK" checkpoint!
                host1.InjectHardwareSignal(TrigCheckpointSync);
                _ = host1.StepFrameTick();

                // Super+L immediate Vault Relock -> returns to Flow B blank space & zeroizes ALL secrets + HGAL!
                host1.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                _ = host1.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(1u, ReadRamU32(host1, 92));
                Assert.Equal(0u, ReadRamU32(host1, 88));
                Assert.Equal(0u, ReadRamU32(host1, 364)); // LoginModeUnlockLocal pre-selecting Gordon!
                Assert.All(ReadRamSlice(host1, 288, 64), static b => Assert.Equal(0, b));      // Active Ed25519 keypair wiped!
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b));     // Passphrase RAM wiped!
                Assert.All(ReadRamSlice(host1, 9216, 256), static b => Assert.Equal(0, b));    // Confirm RAM wiped!
                Assert.All(ReadRamSlice(host1, 1024, 2048), static b => Assert.Equal(0, b));   // Active HGAL wiped on lock!
                Assert.All(ReadVaultDmaSlice(host1, 4096, 4096), static b => Assert.Equal(0, b));

                // Wrong passphrase MUST be rejected via live Argon2id + ChaCha20-Poly1305 and wipe passphrase!
                TypePassphraseAndSubmit(host1, "wrong-passphrase-999");
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(1u, ReadRamU32(host1, 284)); // AuthErrInvalidPass
                Assert.True(ReadRamU32(host1, 12) >= 1u);
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadVaultDmaSlice(host1, 4096, 256), static b => Assert.Equal(0, b));

                // Typing + Backspace + clicking the Flow B bronze "UNLOCK VAULT" button on 800x450 viewport unlocks!
                // Flow B on 800x450: card_w=704, card_h=369, cx=48, cy=40, rail_w=267, rx=315, px=337, unlock_btn_y=cy+234=274..312.
                TypeAscii(host1, alphaPass + "X");
                host1.InjectKeyEvent(8u, 0u, isPressed: true); // Backspace removes trailing 'X'
                _ = host1.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host1, 284));
                Assert.Equal((uint)alphaPass.Length, ReadRamU32(host1, 120));
                Assert.Equal(0, ReadRamSlice(host1, 640 + alphaPass.Length, 1)[0]);

                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 450, 290, buttons: 1u);
                _ = host1.StepFrameTick(); // U3 Phase 1 (Tick N): busy-disabled frame
                Assert.Equal(1u, ReadRamU32(host1, 396)); // PendingSubmitUnlockLocal
                Assert.Equal(1u, ReadRamU32(host1, 8));   // Still locked while busy
                _ = host1.StepFrameTick(); // U3 Phase 2 (Tick N+1): Argon2id + AEAD unlock
                Assert.Equal(0u, ReadRamU32(host1, 396));
                Assert.Equal(0u, ReadRamU32(host1, 8));
                Assert.Equal(0u, ReadRamU32(host1, 284));

                // Super+L lock, type a partial passphrase, then click "+ NEW PERSONA" in left rail:
                // MUST zeroize the partial passphrase AND switch to Create New Persona mode!
                host1.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                _ = host1.StepFrameTick();
                TypeAscii(host1, "partial-secret");
                _ = host1.StepFrameTick();
                Assert.Equal(14u, ReadRamU32(host1, 120));
                // "+ NEW PERSONA" button on 800x450: lx=60..303, new_btn_y=40+369-44=365..397
                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 140, 380, buttons: 1u);
                _ = host1.StepFrameTick();
                Assert.Equal(2u, ReadRamU32(host1, 364)); // LoginModeCreateNew
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b)); // Partial passphrase wiped!

                // Create Persona 2 ("Work@acme.corp", betaPass) -> MUST receive is_machine_admin == 0!
                CreatePersonaViaFlowB(host1, "Work@acme.corp", betaPass, joinDomain: true);
                Assert.Equal(0u, ReadRamU32(host1, 8));
                Assert.Equal(2u, ReadRamU32(host1, 352)); // local_persona_count == 2
                Assert.Equal(1u, ReadRamU32(host1, 356)); // active_slot_idx == 1
                Assert.Equal(0u, ReadRamU32(host1, 376)); // Subsequent Persona MUST NOT receive MachineAdminCapSet!
                Assert.Equal(0u, ReadRamU32(host1, 10240 + 320 + 4)); // HPRS slot 1 is_machine_admin == 0
                Assert.Equal("Work", ReadRosterString(host1, 10240, 1, 136, 8));
                Assert.Equal("acme.corp", ReadRosterString(host1, 10240, 1, 168, 12));

                // Verify Work has its OWN fresh default Gallery pose (NOT Gordon's modified pose!), then move Work's camera!
                Assert.NotEqual(gordonYaw, ReadRamF32(host1, 104));
                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 400, 225, buttons: 4u);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerMove, 330, 195, buttons: 4u, dx: -70, dy: -30);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerUp, 330, 195, buttons: 0u);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerWheel, 400, 225, wheelDeltaY: -120);
                host1.InjectHardwareSignal(TrigCheckpointSync);
                _ = host1.StepFrameTick();
                workYaw = ReadRamF32(host1, 104);
                workY = ReadRamF32(host1, 108);
                workFov = ReadRamF32(host1, 112);
                Assert.NotEqual(gordonYaw, workYaw);
                Assert.NotEqual(gordonFov, workFov);
            }

            // --- SESSION 2: BRAND-NEW SILICON COLD REBOOT AGAINST THE SAME .hdsk FILE ---
            using var host2 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x9999_8888_7777_6666UL, // DIFFERENT entropy seed proves identities came from .hdsk!
                UtcClockSource: FixedClockSource,
                InitialWidth: 800,
                InitialHeight: 450));

            Assert.Equal(0UL, host2.Chip.GlobalStep);
            var reboot = host2.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
            Assert.True(reboot.Succeeded, reboot.ErrorReason);

            Assert.Equal(2u, ReadRamU32(host2, 4));    // boot_mode == ColdReboot
            Assert.Equal(1u, ReadRamU32(host2, 272));  // vault_enrolled == 1
            Assert.Equal(2u, ReadRamU32(host2, 352));  // local_persona_count == 2!
            Assert.Equal(2UL, ReadRamU64(host2, 16));  // boot_count == 2
            Assert.Equal(1u, ReadRamU32(host2, 8));    // strictly Locked on cold reboot!
            Assert.Equal(1u, ReadRamU32(host2, 92));   // Pre-3D blank space!
            Assert.Equal(0u, ReadRamU32(host2, 364));  // LoginModeUnlockLocal
            Assert.Equal(1u, ReadRamU32(host2, 360));  // last_active_slot == 1 ("Work") pre-selected!
            Assert.Equal("Gordon", ReadRosterString(host2, 10240, 0, 136, 8));
            Assert.Equal("Work", ReadRosterString(host2, 10240, 1, 136, 8));
            Assert.Equal(1u, ReadRamU32(host2, 10240 + 4));       // Gordon is_machine_admin == 1
            Assert.Equal(0u, ReadRamU32(host2, 10240 + 320 + 4)); // Work is_machine_admin == 0
            Assert.Equal(gordonNodeId, ReadRamSlice(host2, 32, 32));
            Assert.All(ReadRamSlice(host2, 288, 64), static b => Assert.Equal(0, b));
            Assert.All(ReadRamSlice(host2, 1024, 2048), static b => Assert.Equal(0, b));

            // Per-Persona Vault Isolation Negative Control (a): Work (slot 1) MUST reject Gordon's alphaPass!
            TypePassphraseAndSubmit(host2, alphaPass);
            Assert.Equal(1u, ReadRamU32(host2, 8));
            Assert.Equal(1u, ReadRamU32(host2, 284));

            // Select Gordon (slot 0) via Up arrow -> Gordon MUST reject Work's betaPass!
            host2.InjectKeyEvent(38u, 0u, isPressed: true); // Up -> slot 0 (Gordon)
            _ = host2.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(host2, 360));
            TypePassphraseAndSubmit(host2, betaPass);
            Assert.Equal(1u, ReadRamU32(host2, 8));
            Assert.Equal(1u, ReadRamU32(host2, 284));

            // Unlock Gordon with alphaPass -> restores Gordon's EXACT persisted pose & MachineAdminCapSet!
            TypePassphraseAndSubmit(host2, alphaPass);
            Assert.Equal(0u, ReadRamU32(host2, 8));
            Assert.Equal(0u, ReadRamU32(host2, 356)); // active_slot_idx == 0
            Assert.Equal(1u, ReadRamU32(host2, 376)); // is_machine_admin == 1
            Assert.Equal(gordonYaw, ReadRamF32(host2, 104), precision: 3);
            Assert.Equal(gordonY, ReadRamF32(host2, 108), precision: 3);
            Assert.Equal(gordonFov, ReadRamF32(host2, 112), precision: 3);

            // Lock via Super+L, click Work (slot 1) in left rail, unlock with betaPass -> restores Work's INDEPENDENT pose!
            host2.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
            _ = host2.StepFrameTick();
            // On 800x450: lx=60..303, list_y=40+66=106, row 0 = 106..144, row 1 = 148..186
            host2.InjectPointerEvent(NativeMachineHost.EventPointerDown, 140, 165, buttons: 1u);
            _ = host2.StepFrameTick();
            Assert.Equal(1u, ReadRamU32(host2, 360));
            TypePassphraseAndSubmit(host2, betaPass);
            Assert.Equal(0u, ReadRamU32(host2, 8));
            Assert.Equal(1u, ReadRamU32(host2, 356)); // active_slot_idx == 1
            Assert.Equal(0u, ReadRamU32(host2, 376)); // is_machine_admin == 0
            Assert.Equal(workYaw, ReadRamF32(host2, 104), precision: 3);
            Assert.Equal(workY, ReadRamF32(host2, 108), precision: 3);
            Assert.Equal(workFov, ReadRamF32(host2, 112), precision: 3);
        }
        finally
        {
            if (File.Exists(diskPath))
            {
                File.Delete(diskPath);
            }
        }
    }

    // =========================================================================
    // GATE 4: Two-Instance Authenticated Ed25519 PQ-FLIP Cluster + Negative Controls
    // =========================================================================
    [Fact]
    public void MultiInstance_TwoNode_NativePqFlip_Cluster_Over_VirtualSwitch()
    {
        var switchBackend = new CapturingSwitchBackend();
        const ulong aliceHw = 0x0248_4A00_0000_0001UL;
        const ulong bobHw = 0x0248_4A00_0000_0002UL;

        using var alice = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: switchBackend,
            NicHwAddr: aliceHw,
            DeterministicEntropySeed: 0x1111_2222_3333_4444UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        using var bob = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: switchBackend,
            NicHwAddr: bobHw,
            DeterministicEntropySeed: 0xAAAA_BBBB_CCCC_DDDDUL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        Assert.True(alice.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);
        Assert.True(bob.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);

        // Interactively create Personas on both nodes via Flow B so each has a real hardware Ed25519 identity keypair!
        CreatePersonaViaFlowB(alice, "Alice", "alice-pass-r802");
        CreatePersonaViaFlowB(bob, "Bob", "bob-pass-r802");
        Assert.Equal(0u, ReadRamU32(alice, 8));
        Assert.Equal(0u, ReadRamU32(bob, 8));

        var aliceNodeId = ReadRamSlice(alice, 32, 32);
        var bobNodeId = ReadRamSlice(bob, 32, 32);
        Assert.NotEqual(aliceNodeId, bobNodeId);

        // 1. [C-1] Negative control: unsigned / forged 256-byte PktHandshakeInit MUST be rejected by Bob!
        var forgedInit = new byte[256];
        forgedInit[0] = (byte)'H';
        forgedInit[1] = (byte)'F';
        forgedInit[2] = 1; // version
        forgedInit[3] = 1; // PktHandshakeInit
        BinaryPrimitives.WriteUInt16LittleEndian(forgedInit.AsSpan(4, 2), 8);   // UNDERLAY_L2
        forgedInit[6] = 8; // hop_limit
        BinaryPrimitives.WriteUInt16LittleEndian(forgedInit.AsSpan(24, 2), 224); // payload_len
        BinaryPrimitives.WriteUInt16LittleEndian(forgedInit.AsSpan(32, 2), 1);   // SuitePqHybridChaCha
        BinaryPrimitives.WriteUInt16LittleEndian(forgedInit.AsSpan(34, 2), 3);   // SigAlgHybrid
        BinaryPrimitives.WriteUInt16LittleEndian(forgedInit.AsSpan(36, 2), 32);  // x25519_len
        BinaryPrimitives.WriteUInt64LittleEndian(forgedInit.AsSpan(40, 8), 0x1234UL);
        BinaryPrimitives.WriteUInt64LittleEndian(forgedInit.AsSpan(48, 8), 1UL);
        aliceNodeId.CopyTo(forgedInit.AsSpan(64, 32));
        forgedInit[192] = 0xDE; // garbage Ed25519 signature!
        switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F0, forgedInit);
        _ = bob.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(bob, 140));              // NOT established!
        Assert.True(ReadRamU32(bob, 276) >= 1u);             // flip_auth_reject_count >= 1!

        // 2. Genuine HDP2 discovery -> Ed25519-authenticated 1-RTT X25519 PQ-FLIP handshake!
        alice.InjectHardwareSignal(TrigNicBeacon);
        bob.InjectHardwareSignal(TrigNicBeacon);
        _ = alice.StepFrameTick();
        _ = bob.StepFrameTick();

        for (var round = 0; round < 3; round++)
        {
            _ = alice.StepFrameTick();
            _ = bob.StepFrameTick();
        }

        Assert.Equal(1u, ReadRamU32(alice, 140)); // Alice flip_established_count == 1
        Assert.Equal(1u, ReadRamU32(bob, 140));   // Bob flip_established_count == 1

        // [M-4] Verify ephemeral X25519 private key in os_ram[4096 + 168..200] is strictly zeroized after DH!
        Assert.All(ReadRamSlice(alice, 4096 + 168, 32), static b => Assert.Equal(0, b));
        Assert.All(ReadRamSlice(bob, 4096 + 168, 32), static b => Assert.Equal(0, b));

        // 3. Alice sends encrypted ActorSend + encrypted content-addressed HJOB PushBlock to Bob!
        switchBackend.CapturedFrames.Clear();
        const ulong expectedMsgPayload = 0xCAFE_BABE_1234_5678UL;
        const ulong expectedHjobWord = 0xFEED_FACE_9988_7766UL;
        alice.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: expectedMsgPayload);
        alice.InjectHardwareSignal(TrigNetPushHjob, u64Arg: expectedHjobWord);
        _ = alice.StepFrameTick();

        Assert.True(switchBackend.CapturedFrames.Count >= 2);
        var capturedActorSendFrame = (byte[])switchBackend.CapturedFrames[0].Payload.Clone();

        // Bob processes incoming encrypted FLIP packets purely on-chip!
        _ = bob.StepFrameTick();
        Assert.Equal(1u, ReadRamU32(bob, 144));                     // Bob flip_rx_msg_count == 1
        Assert.Equal(expectedMsgPayload, ReadRamU64(bob, 152));     // Exact decrypted ActorSend payload!
        Assert.Equal(1u, ReadRamU32(bob, 148));                     // Bob flip_rx_block_count == 1
        var rxHjobHash = ReadRamSlice(bob, 160, 32);
        Assert.Contains(rxHjobHash, static b => b != 0);

        // 4. [H-1 & M-6] Negative control: tampered AEAD Poly1305 tag MUST be rejected fail-closed!
        var rejectsBefore = ReadRamU32(bob, 280);
        var tamperedTagFrame = (byte[])capturedActorSendFrame.Clone();
        tamperedTagFrame[^1] ^= 0xFF;
        switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F0, tamperedTagFrame);
        _ = bob.StepFrameTick();
        Assert.Equal(1u, ReadRamU32(bob, 144)); // still 1
        Assert.True(ReadRamU32(bob, 280) > rejectsBefore);

        // 5. [C-2 & M-6] Negative control: replaying exact seq=1 frame across ticks MUST be rejected!
        rejectsBefore = ReadRamU32(bob, 280);
        switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F0, capturedActorSendFrame);
        _ = bob.StepFrameTick();
        Assert.Equal(1u, ReadRamU32(bob, 144)); // duplicate blocked!
        Assert.True(ReadRamU32(bob, 280) > rejectsBefore);

        // 6. [C-2] Verify full 256-bit anti-replay window persistence across ticks (including replay_w2 bits for seq - 130)!
        //    Advance Bob's session sequence past 132 packets (4 frames/tick = 33 ticks, fast micro-SDF!) and replay seq=1!
        for (var batch = 0; batch < 33; batch++)
        {
            for (var k = 0; k < 4; k++)
            {
                alice.InjectHardwareSignal(TrigNetSendActorMsg, u64Arg: 0x1000UL + (ulong)((batch * 4) + k));
            }

            _ = alice.StepFrameTick();
            _ = bob.StepFrameTick();
        }

        // Autonomous periodic HDP2 beacon at unlocked tick 30 adds 1 extra L2 frame alongside the 4 batched
        // ActorSend frames (5 frames vs MaxNicRxFramesPerTick = 4), so drain one extra tick on Bob!
        _ = bob.StepFrameTick();

        Assert.Equal(133u, ReadRamU32(bob, 144));
        // replay_w2 (offset 4096 + 248) MUST be non-zero, proving bits 128..191 persisted across ticks!
        Assert.NotEqual(0UL, ReadRamU64(bob, 4096 + 248));

        // Replaying packet_seq=1 (delta = 133, inside replay_w2!) MUST be rejected fail-closed!
        rejectsBefore = ReadRamU32(bob, 280);
        switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F0, capturedActorSendFrame);
        _ = bob.StepFrameTick();
        Assert.Equal(133u, ReadRamU32(bob, 144));
        Assert.True(ReadRamU32(bob, 280) > rejectsBefore);

        // 7. [HIGH-2] Super+L relock MUST wipe ALL volatile PQ-FLIP peer session keys (RamFlipPeersOff 4096..5376),
        //    FLIP telemetry (136..204), active NodeId (32..64), and lbc_buf (0..8192)!
        Assert.Contains(ReadRamSlice(bob, 4096, 1280), static b => b != 0);
        bob.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
        _ = bob.StepFrameTick();
        Assert.Equal(1u, ReadRamU32(bob, 8)); // locked
        Assert.All(ReadRamSlice(bob, 4096, 1280), static b => Assert.Equal(0, b)); // RamFlipPeersOff wiped!
        Assert.All(ReadRamSlice(bob, 136, 68), static b => Assert.Equal(0, b));    // FLIP & live-code telemetry wiped!
        Assert.Equal(49u, ReadRamU32(bob, 204));                                   // Default live code source restored!
        Assert.All(ReadRamSlice(bob, 32, 32), static b => Assert.Equal(0, b));     // Active NodeId wiped!
        var lbcAfterLock = new byte[8192];
        bob.ReadLbcCoprocessorBytes(0, lbcAfterLock);
        Assert.All(lbcAfterLock, static b => Assert.Equal(0, b));                  // Live-code buffer wiped!
    }

    // =========================================================================
    // GATE 5: On-Chip Live Verdandi Code + Isolated Sandbox Security Controls
    // =========================================================================
    [Fact]
    public void OnChip_LiveVerdandiCode_CompilesValidatesAndExecutes_WithZeroCSharpCompiler()
    {
        using var host = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            DeterministicEntropySeed: 0x0042_0042_0042_0042UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: 640,
            InitialHeight: 360));

        Assert.True(host.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);

        // [H-2 & M-6] While Vault is Locked, TrigSetLiveCodeSrc & TrigRunLiveCode MUST be strictly blocked!
        host.InjectHardwareSignal(TrigSetLiveCodeSrc, auxPayload: Encoding.UTF8.GetBytes("func Main yields i32 ret 7 end"));
        host.InjectHardwareSignal(TrigRunLiveCode);
        _ = host.StepFrameTick();
        Assert.Equal(1u, ReadRamU32(host, 8));
        Assert.Equal(49u, ReadRamU32(host, 204)); // untouched
        Assert.Equal(0u, ReadRamU32(host, 200));  // never ran!

        // Create Persona & unlock vault via Flow B!
        CreatePersonaViaFlowB(host, "Dev", "live-code-pass");
        Assert.Equal(0u, ReadRamU32(host, 8));

        // 1. Trigger Run on preloaded Verdandi snippet -> compiles on-chip, validates on-chip, executes in ISOLATED sandbox -> 100!
        var mainBundleCountBefore = host.Chip.Bundles.BundleCount;
        host.InjectHardwareSignal(TrigRunLiveCode);
        _ = host.StepFrameTick();

        Assert.Equal(0u, ReadRamU32(host, 192));     // CompOk (0)
        Assert.True(ReadRamU32(host, 196) >= 64u);   // Emitted canonical .lbc v1 container bytes
        Assert.Equal(1u, ReadRamU32(host, 200));     // run_count == 1
        Assert.True(host.LastLbcExecutionSucceeded);
        Assert.Equal(100L, host.LastLbcExecutionResult);
        // [C-3] Verify user .lbc did NOT pollute or register into the main OS ChipSimulator bundle registry!
        Assert.Equal(mainBundleCountBefore, host.Chip.Bundles.BundleCount);

        // 2. Negative control: syntax error MUST be rejected on-chip with ErrSyntax (0x8501) and NOT executed!
        var badSrc = Encoding.UTF8.GetBytes("func Main yields i32 let = ??? end");
        host.InjectHardwareSignal(TrigSetLiveCodeSrc, auxPayload: badSrc);
        host.InjectHardwareSignal(TrigRunLiveCode);
        _ = host.StepFrameTick();

        Assert.Equal(0x8501u, ReadRamU32(host, 192));
        Assert.Equal(0u, ReadRamU32(host, 196));
        Span<byte> lbcHdr = stackalloc byte[16];
        host.ReadLbcCoprocessorBytes(0, lbcHdr);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(lbcHdr[8..12]));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(lbcHdr[12..16]));

        // 3. [C-3] Negative control: user .lbc containing an ExternalImport MUST be rejected by hardware coprocessor!
        var impTpl = new NetTemplate(
            Name: "ext_import_probe",
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: SeamMetadata.Default,
            Nodes: ImmutableArray.Create(NodeDescriptor.ImmI32(42)),
            Wires: ImmutableArray.Create(new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))),
            ActivePairs: ImmutableArray<ActivePair>.Empty);
        impTpl = impTpl with { ContentHash = LbcCodec.ComputeTemplateHash(impTpl) };
        var impContainer = new LaeradrContainer(
            FormatVersion: 1,
            FeatureFlags: 0,
            Imports: ImmutableArray.Create(new ImportEntry(NativeTcbCatalog.CoreBundle.ContentHash, 0, "@tcb_boot")),
            Templates: ImmutableArray.Create(impTpl),
            ConstantChunks: ImmutableArray<ConstantChunk>.Empty,
            EntryTemplateIndex: 0);
        var impEncoded = LbcCodec.Encode(impContainer);
        Assert.True(impEncoded.IsSuccess);
        StageRawCoprocessorRequest(host, impEncoded.Value!);
        _ = host.StepFrameTick();
        Assert.False(host.LastLbcExecutionSucceeded);

        // 4. [C-3] Negative control: user .lbc containing a forged NodeKind.Cap MUST be rejected by hardware coprocessor!
        var capTpl = new NetTemplate(
            Name: "forged_cap_probe",
            ContentHash: ContentHash.Zero,
            RootPortCount: 1,
            Seam: SeamMetadata.Default,
            Nodes: ImmutableArray.Create(NodeDescriptor.Cap(1u, 1u, 0x00FF)),
            Wires: ImmutableArray.Create(new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal))),
            ActivePairs: ImmutableArray<ActivePair>.Empty);
        capTpl = capTpl with { ContentHash = LbcCodec.ComputeTemplateHash(capTpl) };
        var capContainer = new LaeradrContainer(
            FormatVersion: 1,
            FeatureFlags: 0,
            Imports: ImmutableArray<ImportEntry>.Empty,
            Templates: ImmutableArray.Create(capTpl),
            ConstantChunks: ImmutableArray<ConstantChunk>.Empty,
            EntryTemplateIndex: 0);
        var capEncoded = LbcCodec.Encode(capContainer);
        Assert.True(capEncoded.IsSuccess);
        StageRawCoprocessorRequest(host, capEncoded.Value!);
        _ = host.StepFrameTick();
        Assert.False(host.LastLbcExecutionSucceeded);

        // 5. [HIGH-2] Super+L relock wipes Live Verdandi Code buffer & resets run_count and source back to default!
        host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
        _ = host.StepFrameTick();
        Assert.Equal(1u, ReadRamU32(host, 8));
        Assert.Equal(0u, ReadRamU32(host, 200)); // run_count wiped!
        Assert.Equal(49u, ReadRamU32(host, 204)); // default live code length restored!
        var wipedLbc = new byte[8192];
        host.ReadLbcCoprocessorBytes(0, wipedLbc);
        Assert.All(wipedLbc, static b => Assert.Equal(0, b));
    }

    // =========================================================================
    // GATE 6: Recorded Hardware Replay Equivalence + Separate-Tree 1x->8x Scaling
    // =========================================================================
    [Fact]
    public void DeterministicReplay_And_FullStack_1xTo8x_ScalingGate()
    {
        var replayPath = Path.Combine(Path.GetTempPath(), $"hermjoll-replay-{Guid.NewGuid():N}.hrpl");
        try
        {
            // 1. [H-4] Real --record-replay -> --replay binary round-trip & deterministic equivalence!
            ContentHash hashA;
            byte[] nodeIdA;
            using (var hostA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DeterministicEntropySeed: 0x00DE_7E12_5EED_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 640,
                InitialHeight: 360,
                EnableReplayRecording: true)))
            {
                Assert.True(hostA.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);
                CreatePersonaViaFlowB(hostA, "ReplayUser", "replay-pass-r802");
                Assert.Equal(0u, ReadRamU32(hostA, 8));
                hostA.InjectPointerEvent(NativeMachineHost.EventPointerDown, 320, 180, buttons: 4u);
                hostA.InjectPointerEvent(NativeMachineHost.EventPointerMove, 360, 200, buttons: 4u, dx: 40, dy: 20);
                hostA.InjectPointerEvent(NativeMachineHost.EventPointerUp, 360, 200, buttons: 0u);
                hostA.InjectPointerEvent(NativeMachineHost.EventPointerWheel, 320, 180, wheelDeltaY: 120);
                hostA.InjectKeyEvent(18u, 0u, isPressed: true);
                _ = hostA.StepFrameTick();

                hashA = hostA.Display.ComputeFrontBufferSha256();
                nodeIdA = ReadRamSlice(hostA, 32, 32);
                var recordedLog = hostA.ExportReplayLog();
                Assert.NotEmpty(recordedLog.IoReplies);
                NativeReplayCodec.SaveToFile(replayPath, recordedLog);
            }

            // Negative control: 1-bit flip in saved .hrpl replay file MUST fail SHA-256 verification!
            var rawReplayBytes = File.ReadAllBytes(replayPath);
            var tamperedReplay = (byte[])rawReplayBytes.Clone();
            tamperedReplay[16] ^= 0x01;
            Assert.Throws<InvalidDataException>(() => NativeReplayCodec.Decode(tamperedReplay));

            // [P2-2] Negative control: crafted 48-byte "HRPL" with inflated mergeCount / replyCount + valid SHA-256 MUST fail before allocating!
            var craftedMergeBomb = new byte[48];
            BinaryPrimitives.WriteUInt32LittleEndian(craftedMergeBomb.AsSpan(0, 4), 0x4C50_5248u); // "HRPL"
            BinaryPrimitives.WriteUInt32LittleEndian(craftedMergeBomb.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(craftedMergeBomb.AsSpan(8, 4), 10_000_000u);
            BinaryPrimitives.WriteUInt32LittleEndian(craftedMergeBomb.AsSpan(12, 4), 0u);
            SHA256.HashData(craftedMergeBomb.AsSpan(0, 16), craftedMergeBomb.AsSpan(16, 32));
            Assert.Throws<InvalidDataException>(() => NativeReplayCodec.Decode(craftedMergeBomb));

            var craftedReplyBomb = new byte[48];
            BinaryPrimitives.WriteUInt32LittleEndian(craftedReplyBomb.AsSpan(0, 4), 0x4C50_5248u); // "HRPL"
            BinaryPrimitives.WriteUInt32LittleEndian(craftedReplyBomb.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(craftedReplyBomb.AsSpan(8, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(craftedReplyBomb.AsSpan(12, 4), 10_000_000u);
            SHA256.HashData(craftedReplyBomb.AsSpan(0, 16), craftedReplyBomb.AsSpan(16, 32));
            Assert.Throws<InvalidDataException>(() => NativeReplayCodec.Decode(craftedReplyBomb));

            // Replay into Host B using a DIFFERENT entropy seed — proves recorded ReplayLog drives bit-identical output!
            var loadedReplay = NativeReplayCodec.LoadFromFile(replayPath);
            using (var hostB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DeterministicEntropySeed: 0xFFFF_FFFF_1234_5678UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 640,
                InitialHeight: 360,
                ReplayInput: loadedReplay)))
            {
                Assert.True(hostB.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);
                CreatePersonaViaFlowB(hostB, "ReplayUser", "replay-pass-r802");
                Assert.Equal(0u, ReadRamU32(hostB, 8));
                hostB.InjectPointerEvent(NativeMachineHost.EventPointerDown, 320, 180, buttons: 4u);
                hostB.InjectPointerEvent(NativeMachineHost.EventPointerMove, 360, 200, buttons: 4u, dx: 40, dy: 20);
                hostB.InjectPointerEvent(NativeMachineHost.EventPointerUp, 360, 200, buttons: 0u);
                hostB.InjectPointerEvent(NativeMachineHost.EventPointerWheel, 320, 180, wheelDeltaY: 120);
                hostB.InjectKeyEvent(18u, 0u, isPressed: true);
                _ = hostB.StepFrameTick();

                Assert.Equal(nodeIdA, ReadRamSlice(hostB, 32, 32));
                Assert.Equal(hashA, hostB.Display.ComputeFrontBufferSha256());
                Assert.NotEqual(ContentHash.Zero, hashA);
            }
        }
        finally
        {
            if (File.Exists(replayPath))
            {
                File.Delete(replayPath);
            }
        }

        // 2. [M-6] Real 1x -> 8x Release scaling check using ScalingBenchmarkRunner (<= 9.0x work & alloc ceiling!).
        var bench = new NativeOsFrameTickScalingBenchmark(SharedImage);
        try
        {
            var result = ScalingBenchmarkRunner.Run(bench);
            Assert.True(
                result.Passed,
                $"Full-stack 1x->8x scaling gate failed: WorkRatio={result.WorkRatio:F2}x (max {result.MaxWorkRatio:F1}x), " +
                $"AllocRatio={result.AllocRatio:F2}x (max {result.MaxAllocationRatio:F1}x).");
        }
        finally
        {
            bench.Dispose();
        }
    }

    // =========================================================================
    // GATE 7: Live 2-Node PQ-FLIP Mesh Persona Search & Permanent Remote Enrollment
    //         ("Always Enroll" + Fail-Closed Bad Passphrase/Sig + Offline Cold Reboot)
    // =========================================================================
    [Fact]
    public void LiveTwoNode_FlipMeshPersonaSearch_FailClosedBadPassphrase_And_PermanentRemoteEnrollment_On_8x8_Chip()
    {
        const string alicePass = "mesh-alice-key";
        var diskAPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r802-alice-{Guid.NewGuid():N}.hdsk");
        var diskBPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r802-bob-{Guid.NewGuid():N}.hdsk");
        try
        {
            var switchBackend = new CapturingSwitchBackend();
            const ulong aliceHw = 0x0248_4A00_0000_0011UL;
            const ulong bobHw = 0x0248_4A00_0000_0022UL;
            byte[] alicePersonaId;

            using (var machineA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskAPath,
                DiskBlockCount: 256,
                NicBackend: switchBackend,
                NicHwAddr: aliceHw,
                DeterministicEntropySeed: 0x0A11_CE00_0000_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 960,
                InitialHeight: 540)))
            using (var machineB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskBPath,
                DiskBlockCount: 256,
                NicBackend: switchBackend,
                NicHwAddr: bobHw,
                DeterministicEntropySeed: 0x0B0B_0000_0000_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 960,
                InitialHeight: 540)))
            {
                Assert.True(machineA.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);
                Assert.True(machineB.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);

                // 1. Machine A creates Persona "Alice" ("alice.personal", passphrase "mesh-alice-key").
                CreatePersonaViaFlowB(machineA, "Alice", alicePass);
                Assert.Equal(0u, ReadRamU32(machineA, 8));
                Assert.Equal(1u, ReadRamU32(machineA, 352));
                Assert.Equal("Alice", ReadRosterString(machineA, 10240, 0, 136, 8));
                Assert.Equal("alice.personal", ReadRosterString(machineA, 10240, 0, 168, 12));
                alicePersonaId = ReadRamSlice(machineA, 32, 32);

                // Verify Machine B booted on brand-new blank Disk B with 0 local Personas & 0 disk writes!
                Assert.Equal(1u, ReadRamU32(machineB, 8));
                Assert.Equal(0u, ReadRamU32(machineB, 352));
                Assert.Equal(0UL, machineB.Disk.TotalBlocksWritten);

                // 2. Machine B clicks Flow B left-rail Search box (960x540: cx=120, cy=65 -> lx=132..381, search_y=79..107)
                //    and types "alice" -> broadcasts HPQ1 query over VirtualSwitchBackend!
                machineB.InjectPointerEvent(NativeMachineHost.EventPointerDown, 200, 92, buttons: 1u);
                _ = machineB.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(machineB, 368)); // LoginFocusSearch

                TypeAscii(machineB, "alice");
                _ = machineB.StepFrameTick();
                Assert.True(ReadRamU32(machineB, 476) >= 1u, "Expected Machine B to broadcast HPQ1 persona query.");

                // Machine A responds with Ed25519-signed HPA1; Machine B verifies SHA-256(pub) + Ed25519Verify!
                _ = machineA.StepFrameTick();
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 380)); // remote_hit_count == 1!
                Assert.Equal("Alice", ReadRosterString(machineB, 13312, 0, 136, 8));
                Assert.Equal("alice.personal", ReadRosterString(machineB, 13312, 0, 168, 12));

                // 3. Negative Control (a): Forged HPA1 with corrupted Ed25519 signature MUST fail closed!
                var rejectsBefore = ReadRamU32(machineB, 276);
                var forgedHpa1 = new byte[244];
                BinaryPrimitives.WriteUInt32LittleEndian(forgedHpa1.AsSpan(0, 4), 0x3141_5048u); // "HPA1"
                BinaryPrimitives.WriteUInt32LittleEndian(forgedHpa1.AsSpan(4, 4), 5u);
                BinaryPrimitives.WriteUInt32LittleEndian(forgedHpa1.AsSpan(8, 4), 9u);
                BinaryPrimitives.WriteUInt32LittleEndian(forgedHpa1.AsSpan(12, 4), 144u);
                forgedHpa1[16] = 0xAA; // bogus pubkey
                Encoding.ASCII.GetBytes("Mallory").AsSpan(0, 5).CopyTo(forgedHpa1.AsSpan(48, 5));
                Encoding.ASCII.GetBytes("evil.corp").CopyTo(forgedHpa1.AsSpan(80, 9));
                forgedHpa1[144] = 0xDE; // bogus Ed25519 signature!
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, forgedHpa1);
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 380)); // Forged hit rejected!
                Assert.True(ReadRamU32(machineB, 276) > rejectsBefore);

                // 4. Machine B clicks Remote "Alice" row under NETWORK (FLIP MESH) in left rail!
                //    On 960x540 (0 local rows -> empty state +36, remote header +18): list_y=131 -> remote row 0 at y=185..223!
                machineB.InjectPointerEvent(NativeMachineHost.EventPointerDown, 200, 200, buttons: 1u);
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 364)); // LoginModeEnrollRemote
                Assert.Equal(0u, ReadRamU32(machineB, 360)); // selected remote slot 0
                Assert.Equal(1u, ReadRamU32(machineB, 368)); // LoginFocusUnlockPass
                Assert.True(ReadRamU32(machineB, 484) >= 1u, "Expected HVF1 encrypted vault fetch TX.");

                // Machine A serves encrypted HVLT blob (HVR1); Machine B verifies SHA-256 against signed manifest!
                _ = machineA.StepFrameTick();
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 492));   // selected_remote_has_blob == 1
                Assert.Equal(144u, ReadRamU32(machineB, 496)); // compact HVLT blob length == 144B

                // 5. Negative Control (b): Wrong passphrase MUST fail closed, persist ZERO bytes to Disk B, and wipe secrets!
                TypePassphraseAndSubmit(machineB, "wrong-mesh-passphrase");
                Assert.Equal(1u, ReadRamU32(machineB, 8));   // still locked!
                Assert.Equal(0u, ReadRamU32(machineB, 352)); // STILL 0 local personas on Machine B!
                Assert.Equal(6u, ReadRamU32(machineB, 284)); // AuthErrRemoteUnverifiable
                Assert.Equal(0UL, machineB.Disk.TotalBlocksWritten); // ZERO bytes written to Disk B!
                Assert.All(ReadRamSlice(machineB, 640, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadVaultDmaSlice(machineB, 4096, 4096), static b => Assert.Equal(0, b));

                // 6. Valid Passphrase -> Live Argon2id + ChaCha20-Poly1305 Unseal -> Permanent Enrollment ("Always Enroll")!
                TypePassphraseAndSubmit(machineB, alicePass);
                Assert.Equal(0u, ReadRamU32(machineB, 8));   // Unlocked into 3D Gallery!
                Assert.Equal(0u, ReadRamU32(machineB, 92));  // Gallery visible!
                Assert.Equal(1u, ReadRamU32(machineB, 352)); // Permanently enrolled onto Disk B (local_persona_count == 1)!
                Assert.Equal(1u, ReadRamU32(machineB, 376)); // MachineAdminCapSet granted as Disk B's FIRST Persona!
                Assert.Equal("Alice", ReadRosterString(machineB, 10240, 0, 136, 8));
                Assert.Equal("alice.personal", ReadRosterString(machineB, 10240, 0, 168, 12));
                Assert.Equal(alicePersonaId, ReadRamSlice(machineB, 32, 32));
                Assert.All(ReadRamSlice(machineB, 640, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadVaultDmaSlice(machineB, 4096, 256), static b => Assert.Equal(0, b));
            }

            // 7. Cold-Reboot Machine B COMPLETELY OFFLINE (brand-new isolated switch, Machine A gone!)
            //    Proves Alice now appears under LOCAL and unlocks cleanly offline!
            using var machineBOffline = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskBPath,
                DiskBlockCount: 256,
                NicBackend: new VirtualSwitchBackend(),
                DeterministicEntropySeed: 0x00FF_00FF_00FF_00FFUL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 960,
                InitialHeight: 540));

            var rebootB = machineBOffline.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
            Assert.True(rebootB.Succeeded, rebootB.ErrorReason);
            Assert.Equal(2u, ReadRamU32(machineBOffline, 4));   // ColdReboot
            Assert.Equal(1u, ReadRamU32(machineBOffline, 352)); // local_persona_count == 1
            Assert.Equal(0u, ReadRamU32(machineBOffline, 364)); // LoginModeUnlockLocal (NOT remote!)
            Assert.Equal(1u, ReadRamU32(machineBOffline, 8));   // Locked on boot
            Assert.Equal("Alice", ReadRosterString(machineBOffline, 10240, 0, 136, 8));
            Assert.Equal(1u, ReadRamU32(machineBOffline, 10240 + 4)); // MachineAdmin persisted!

            TypePassphraseAndSubmit(machineBOffline, alicePass);
            Assert.Equal(0u, ReadRamU32(machineBOffline, 8));   // Unlocked cleanly offline!
            Assert.Equal(1u, ReadRamU32(machineBOffline, 376)); // MachineAdminCapSet active!
            Assert.Equal(alicePersonaId, ReadRamSlice(machineBOffline, 32, 32));
        }
        finally
        {
            if (File.Exists(diskAPath))
            {
                File.Delete(diskAPath);
            }

            if (File.Exists(diskBPath))
            {
                File.Delete(diskBPath);
            }
        }
    }

    // =========================================================================
    // GATE 8: R8-02 Pass-1 V-Model Security Regression Controls
    //   1. Crafted HVR1 blob_len = 0xFFFF_FFE0u32 (no overflow crash/trap!) & 1-bit flipped HVR1 ciphertext
    //   2. Tampered HPA1 domain_id rejected by Ed25519 verification
    //   3. Unsolicited HPA1 (unlocked & non-matching/empty search) & unsolicited HVR1 (no pending HVF1) rejected
    //   4. Second remote Persona enrolled onto non-empty machine gets is_machine_admin == 0 (slot 0 keeps 1)
    //   5. Corrupted dual-slot HPRS (Blocks 2 & 3) with valid HDSK fails closed without slot-0 takeover
    //   6. Passphrase containing '&' (38) and '(' (40) creates & unlocks cleanly without Up/Down hijack
    // =========================================================================
    [Fact]
    public void SecurityRegression_Hvr1Overflow_TamperedHpa1_UnsolicitedFrames_SecondRemoteAdmin_And_CorruptHprsFailClosed()
    {
        const string specialPass = "safe&pass(38&40)!";
        const string alicePass = "alice-mesh-sec-r802";
        var diskAPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r802-secA-{Guid.NewGuid():N}.hdsk");
        var diskBPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r802-secB-{Guid.NewGuid():N}.hdsk");
        try
        {
            var switchBackend = new CapturingSwitchBackend();
            const ulong aliceHw = 0x0248_4A00_0000_0031UL;
            const ulong bobHw = 0x0248_4A00_0000_0032UL;

            using (var machineA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskAPath,
                DiskBlockCount: 256,
                NicBackend: switchBackend,
                NicHwAddr: aliceHw,
                DeterministicEntropySeed: 0x5EC0_0000_0000_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 960,
                InitialHeight: 540)))
            using (var machineB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskBPath,
                DiskBlockCount: 256,
                NicBackend: switchBackend,
                NicHwAddr: bobHw,
                DeterministicEntropySeed: 0x5EC0_0000_0000_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 960,
                InitialHeight: 540)))
            {
                Assert.True(machineA.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);
                Assert.True(machineB.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);

                // 1. [HIGH-3] Create LocalAdmin on Machine B with passphrase containing '&' (key 38) and '(' (key 40)!
                //    Must NOT be hijacked by KeyUp(38) / KeyDown(40)!
                CreatePersonaViaFlowB(machineB, "LocalAdmin", specialPass);
                Assert.Equal(0u, ReadRamU32(machineB, 8));   // Unlocked cleanly!
                Assert.Equal(1u, ReadRamU32(machineB, 352)); // slot 0 occupied
                Assert.Equal(1u, ReadRamU32(machineB, 376)); // is_machine_admin == 1
                // Relock & unlock with specialPass to prove '&' and '(' work in UnlockLocal too!
                machineB.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 8));
                TypePassphraseAndSubmit(machineB, specialPass);
                Assert.Equal(0u, ReadRamU32(machineB, 8)); // Unlocked cleanly!

                // Create Alice on Machine A so we can capture genuine signed HPA1 & HVR1 frames!
                CreatePersonaViaFlowB(machineA, "Alice", alicePass);
                Assert.Equal(0u, ReadRamU32(machineA, 8));

                // 2. [HIGH-1] Unsolicited HPA1 while Machine B is UNLOCKED MUST be rejected!
                //    Send a valid HPQ1 to Machine A directly from a probe address to capture a genuine signed HPA1.
                var probeQ = new byte[48];
                BinaryPrimitives.WriteUInt32LittleEndian(probeQ.AsSpan(0, 4), 0x3151_5048u); // "HPQ1"
                BinaryPrimitives.WriteUInt32LittleEndian(probeQ.AsSpan(4, 4), 5u);
                Encoding.ASCII.GetBytes("alice").CopyTo(probeQ.AsSpan(8, 5));
                switchBackend.CapturedFrames.Clear();
                switchBackend.InjectRawFrame(0x0248_4A00_0000_0099UL, aliceHw, 0x88F1, probeQ);
                _ = machineA.StepFrameTick();
                var genuineHpa1 = switchBackend.CapturedFrames
                    .First(static f => f.Proto == 0x88F1 && f.Payload.Length >= 244 && BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(0, 4)) == 0x3141_5048u)
                    .Payload;

                var rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, genuineHpa1);
                _ = machineB.StepFrameTick();
                Assert.True(ReadRamU32(machineB, 276) > rejBefore, "Unsolicited HPA1 while unlocked must be rejected.");
                Assert.Equal(0u, ReadRamU32(machineB, 380));

                // 3. [HIGH-1] Lock Machine B; unsolicited HPA1 with search_len == 0 MUST be rejected!
                machineB.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 8));

                rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, genuineHpa1);
                _ = machineB.StepFrameTick();
                Assert.True(ReadRamU32(machineB, 276) > rejBefore, "Unsolicited HPA1 with empty search must be rejected.");
                Assert.Equal(0u, ReadRamU32(machineB, 380));

                // 4. [CRITICAL-1 + HIGH-1] Crafted HVR1 with blob_len = 0xFFFF_FFE0u32 MUST NOT crash/trap the chip!
                //    Also unsolicited HVR1 (no pending HVF1) must increment flip_auth_reject_count!
                var overflowHvr1 = new byte[120];
                BinaryPrimitives.WriteUInt32LittleEndian(overflowHvr1.AsSpan(0, 4), 0x3152_5648u); // "HVR1"
                BinaryPrimitives.WriteUInt32LittleEndian(overflowHvr1.AsSpan(4, 4), 0xFFFF_FFE0u); // 40 + blob_len would wrap/overflow u32!
                rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, overflowHvr1);
                var stepOk = machineB.StepFrameTick();
                Assert.True(stepOk > 0UL, "Chip must survive crafted HVR1 blob_len=0xFFFFFFE0 without trapping!");
                Assert.True(ReadRamU32(machineB, 276) > rejBefore);
                Assert.Equal(0u, ReadRamU32(machineB, 492));

                // 5. [HIGH-1] Focus Search on Machine B and type "zzzz" (non-matching) -> genuine HPA1 for "Alice" MUST be rejected!
                machineB.InjectPointerEvent(NativeMachineHost.EventPointerDown, 200, 92, buttons: 1u);
                _ = machineB.StepFrameTick();
                TypeAscii(machineB, "zzzz");
                _ = machineB.StepFrameTick();
                rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, genuineHpa1);
                _ = machineB.StepFrameTick();
                Assert.True(ReadRamU32(machineB, 276) > rejBefore, "HPA1 not matching active search query must be rejected.");
                Assert.Equal(0u, ReadRamU32(machineB, 380));

                // Clear search back to empty via 4 Backspaces, then type "ali" to match Alice!
                for (var b = 0; b < 4; b++)
                {
                    machineB.InjectKeyEvent(8u, 0u, isPressed: true);
                }

                TypeAscii(machineB, "ali");
                _ = machineB.StepFrameTick();

                // 6. [HIGH-1] Tampered HPA1 domain_id byte (offset 208) MUST be rejected by Ed25519 verification!
                var tamperedDomainHpa1 = (byte[])genuineHpa1.Clone();
                tamperedDomainHpa1[208] ^= 0x01;
                rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, tamperedDomainHpa1);
                _ = machineB.StepFrameTick();
                Assert.True(ReadRamU32(machineB, 276) > rejBefore, "Tampered HPA1 domain_id must fail Ed25519 signature verification!");
                Assert.Equal(0u, ReadRamU32(machineB, 380));

                // 7. Let Machine A answer the genuine HPQ1 so Machine B populates remote slot 0 ("Alice")!
                _ = machineA.StepFrameTick();
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 380));

                // Select remote Alice via pointer click (1 local row drawn -> remote header +18 -> y=191..229)
                // Or via keyboard Down arrow from Search (also verifies LOW-1!).
                // Since Machine B has 1 local row and 1 remote row, clicking remote row 0 (list_y=131 + 1*42=173, +18=191..229)
                // sends HVF1 and sets pending_vault_fetch (ram[504]) == 1!
                switchBackend.CapturedFrames.Clear();
                machineB.InjectPointerEvent(NativeMachineHost.EventPointerDown, 200, 208, buttons: 1u);
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 364)); // LoginModeEnrollRemote
                Assert.Equal(1u, ReadRamU32(machineB, 504)); // pending_vault_fetch == 1!

                // Capture Machine A's genuine HVR1, and BEFORE Machine B consumes it, inject a 1-bit-flipped HVR1 ciphertext
                // AND a crafted blob_len = 0xFFFF_FFE0u32 HVR1 while pending_vault_fetch == 1!
                // First test overflow HVR1 WHILE pending_vault_fetch == 1 (passes all early gates straight to CRITICAL-1 check!).
                rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, overflowHvr1);
                stepOk = machineB.StepFrameTick();
                Assert.True(stepOk > 0UL, "Chip must survive HVR1 blob_len=0xFFFFFFE0 even while pending_vault_fetch == 1!");
                Assert.True(ReadRamU32(machineB, 276) > rejBefore);
                Assert.Equal(0u, ReadRamU32(machineB, 492));
                Assert.Equal(1u, ReadRamU32(machineB, 504)); // still pending!

                // Now let Machine A answer HVF1; capture its HVR1 frame.
                _ = machineA.StepFrameTick();
                var genuineHvr1 = switchBackend.CapturedFrames
                    .First(static f => f.Proto == 0x88F1 && f.Payload.Length == 184 && BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(0, 4)) == 0x3152_5648u)
                    .Payload;

                // Consume genuine HVR1 first, then test 1-bit-flipped HVR1 by triggering a fresh fetch?
                // Even simpler: Machine B ALREADY has genuine HVR1 queued in its NIC RX from Machine A;
                // let's test 1-bit-flipped HVR1 by clicking LocalAdmin -> clicking remote Alice again? No, we can test
                // 1-bit-flipped HVR1 on a fresh fetch after Backspacing search? Even simpler: let's inject flipped HVR1
                // after clicking Local row 0 -> clicking Remote row 0 (or BEFORE stepping Machine A!).
                // Wait: Machine B already has genuine HVR1 in its NIC RX queue right now. Let's step Machine B to receive it,
                // then click Local row 0 -> click Remote row 0 (without stepping Machine A!) so pending_vault_fetch == 1
                // with an EMPTY RX queue, and inject the 1-bit-flipped HVR1!
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 492)); // genuine HVR1 accepted!
                Assert.Equal(0u, ReadRamU32(machineB, 504)); // pending_vault_fetch consumed!

                // Re-inject genuine HVR1 while pending_vault_fetch == 0 -> unsolicited HVR1 MUST be rejected!
                rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, genuineHvr1);
                _ = machineB.StepFrameTick();
                Assert.True(ReadRamU32(machineB, 276) > rejBefore, "Unsolicited HVR1 with pending_vault_fetch == 0 must be rejected!");

                // Click "+ NEW PERSONA" (y=445) -> click Remote row 0 (y=208) to open fresh pending_vault_fetch == 1!
                // (Do NOT step Machine A, so only our 1-bit-flipped HVR1 arrives!)
                machineB.InjectPointerEvent(NativeMachineHost.EventPointerDown, 200, 445, buttons: 1u);
                _ = machineB.StepFrameTick();
                Assert.Equal(2u, ReadRamU32(machineB, 364)); // LoginModeCreateNew
                Assert.Equal(0u, ReadRamU32(machineB, 504)); // pending cleared on switch!
                machineB.InjectPointerEvent(NativeMachineHost.EventPointerDown, 200, 208, buttons: 1u);
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 364)); // LoginModeEnrollRemote
                Assert.Equal(1u, ReadRamU32(machineB, 504)); // pending_vault_fetch == 1!
                Assert.Equal(0u, ReadRamU32(machineB, 492)); // blob cleared!

                // Inject 1-bit-flipped HVR1 ciphertext -> SHA-256 mismatch MUST reject!
                var flippedHvr1 = (byte[])genuineHvr1.Clone();
                flippedHvr1[100] ^= 0x01;
                rejBefore = ReadRamU32(machineB, 276);
                switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F1, flippedHvr1);
                _ = machineB.StepFrameTick();
                Assert.True(ReadRamU32(machineB, 276) > rejBefore, "1-bit-flipped HVR1 ciphertext must fail SHA-256 verification!");
                Assert.Equal(0u, ReadRamU32(machineB, 492));

                // Now let Machine A deliver the genuine HVR1 and enroll Alice as Machine B's SECOND Persona!
                _ = machineA.StepFrameTick();
                _ = machineB.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(machineB, 492));

                // 8. [LOW-2 #4] Enroll remote Alice onto NON-EMPTY Machine B -> MUST receive is_machine_admin == 0
                //    while slot 0 (LocalAdmin) retains is_machine_admin == 1!
                TypePassphraseAndSubmit(machineB, alicePass);
                Assert.Equal(0u, ReadRamU32(machineB, 8));             // Unlocked!
                Assert.Equal(2u, ReadRamU32(machineB, 352));           // local_persona_count == 2!
                Assert.Equal(1u, ReadRamU32(machineB, 356));           // active_slot_idx == 1!
                Assert.Equal(0u, ReadRamU32(machineB, 376));           // Second remote Persona gets is_machine_admin == 0!
                Assert.Equal(1u, ReadRamU32(machineB, 10240 + 4));     // Slot 0 retains is_machine_admin == 1!
                Assert.Equal(0u, ReadRamU32(machineB, 10240 + 320 + 4)); // Slot 1 has is_machine_admin == 0!
            }

            // 9. [CRITICAL-3] Corrupt BOTH dual-slot HPRS Blocks 2 & 3 on diskBPath while leaving valid HDSK (Blocks 0..1) intact!
            //    Cold-reboot MUST FAIL CLOSED (roster_corrupt == 1, AuthErrRosterCorrupt == 7, NO Fresh Boot slot-0 takeover)!
            using (var fs = new FileStream(diskBPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var corruptBuf = new byte[4096];
                corruptBuf.AsSpan().Fill(0xA5);
                fs.Position = 2L * 4096L; // Block 2 (HPRS A)
                fs.Write(corruptBuf);
                fs.Position = 3L * 4096L; // Block 3 (HPRS B)
                fs.Write(corruptBuf);
                fs.Flush();
            }

            using var hostCorrupt = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskBPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x5EC0_0000_0000_0099UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: 960,
                InitialHeight: 540));

            var corruptBoot = hostCorrupt.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
            Assert.True(corruptBoot.Succeeded, corruptBoot.ErrorReason);
            Assert.Equal(1u, ReadRamU32(hostCorrupt, 8));   // Strictly locked!
            Assert.Equal(1u, ReadRamU32(hostCorrupt, 508)); // roster_corrupt == 1!
            Assert.Equal(7u, ReadRamU32(hostCorrupt, 284)); // AuthErrRosterCorrupt == 7!
            Assert.Equal(2u, ReadRamU32(hostCorrupt, 352)); // Preserves local_persona_count == 2 (NOT reset to 0!)
            Assert.Equal(0u, ReadRamU32(hostCorrupt, 364)); // NOT LoginModeCreateNew!
            Assert.Equal(0UL, hostCorrupt.Disk.TotalBlocksWritten); // Zero disk writes on corrupt boot!

            // Attempting to click "+ NEW PERSONA" (lx=132..381, new_btn_y=65+410-44=431..463) MUST be refused!
            hostCorrupt.InjectPointerEvent(NativeMachineHost.EventPointerDown, 200, 445, buttons: 1u);
            _ = hostCorrupt.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(hostCorrupt, 364)); // Still NOT CreateNew!
            Assert.Equal(7u, ReadRamU32(hostCorrupt, 284)); // Still AuthErrRosterCorrupt!
            Assert.Equal(0UL, hostCorrupt.Disk.TotalBlocksWritten);
        }
        finally
        {
            if (File.Exists(diskAPath))
            {
                File.Delete(diskAPath);
            }

            if (File.Exists(diskBPath))
            {
                File.Delete(diskBPath);
            }
        }
    }

    // =========================================================================
    // GATE 9: R8-06 UX Polish — Mixed-Case Glyphs, U3 Busy-Disabled Controls,
    //         Primary Gallery Lock Button & 16x16 / 1920x1080 Defaults
    // =========================================================================
    [Fact]
    public void UxPolish_MixedCaseGlyphs_U3BusyDisabledControls_GalleryLockButton_And_16x16_1920x1080_Defaults()
    {
        // 1. Verify R8-04 defaults & --peer CLI validation!
        var defaultOpts = new NativeDesktopOptions();
        Assert.Equal(ChipProfileKind.HighScale, defaultOpts.MeshProfile);

        var defaultCfg = new NativeMachineConfig();
        Assert.Equal(ChipProfileKind.HighScale, defaultCfg.Profile);
        Assert.Equal(1920u, defaultCfg.InitialWidth);
        Assert.Equal(1080u, defaultCfg.InitialHeight);
        Assert.False(defaultCfg.EnableAutoUdpDiscovery);
        Assert.Null(defaultCfg.BootstrapPeers);

        var parsedOpts = NativeDesktopOptions.Parse(["--peer", "127.0.0.1:4319", "--peer", "localhost:4320"]);
        Assert.Equal(ChipProfileKind.HighScale, parsedOpts.MeshProfile);
        Assert.Equal(["127.0.0.1:4319", "localhost:4320"], parsedOpts.PeerEndPoints);
        Assert.Throws<ArgumentException>(() => NativeDesktopOptions.Parse(["--peer", "0.0.0.0:4318"]));
        Assert.Throws<ArgumentException>(() => NativeDesktopOptions.Parse(["--peer", "[::]:4318"]));

        // 2. Boot on real 16x16 (256 tiles) at 1920x1080!
        const int vpW = 1920;
        const int vpH = 1080;
        const string alicePass = "PolishPass!9";
        using var host = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.HighScale,
            DeterministicEntropySeed: 0x0086_0009_1616_1080UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        Assert.Equal(256, host.Chip.TileCount);
        Assert.Equal((uint)vpW, host.Display.ActiveMode.Width);
        Assert.Equal((uint)vpH, host.Display.ActiveMode.Height);

        var boot = host.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
        Assert.True(boot.Succeeded, boot.ErrorReason);
        Assert.Equal(256u, ReadRamU32(host, 404)); // RamTileCountOff == 256
        Assert.NotEqual(ContentHash.Zero, host.Display.ComputeFrontBufferSha256());

        var flowB = ComputeFlowBGeometry(vpW, vpH);

        // 3. Mixed-case glyph distinction (non-vacuous RGBA8888 framebuffer SHA-256 check)!
        //    Fresh boot starts locked in CreateNew mode with focus in Persona Name.
        TypeAscii(host, "Alice");
        _ = host.StepFrameTick();
        var hashMixedCase = host.Display.ComputeFrontBufferSha256();
        Assert.NotEqual(ContentHash.Zero, hashMixedCase);

        for (var i = 0; i < 5; i++)
        {
            host.InjectKeyEvent(8u, 0u, isPressed: true); // Backspace
        }

        TypeAscii(host, "ALICE");
        _ = host.StepFrameTick();
        var hashUpperCase = host.Display.ComputeFrontBufferSha256();
        Assert.NotEqual(ContentHash.Zero, hashUpperCase);
        Assert.NotEqual(hashMixedCase, hashUpperCase);

        // Restore "Alice" for creation.
        for (var i = 0; i < 5; i++)
        {
            host.InjectKeyEvent(8u, 0u, isPressed: true);
        }

        TypeAscii(host, "Alice");
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Domain
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Passphrase
        TypeAscii(host, alicePass);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Confirm Passphrase
        TypeAscii(host, alicePass);
        _ = host.StepFrameTick();
        var preCreateClickHash = host.Display.ComputeFrontBufferSha256();

        // 4. U3 Busy-Disabled Controls on CreateNew (positive visual transition + stale HID suppression)!
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.CreateBtnCenterX, flowB.CreateBtnCenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.CreateBtnCenterX, flowB.CreateBtnCenterY, buttons: 0u);
        _ = host.StepFrameTick(); // Tick N: busy-disabled frame presented
        Assert.Equal(3u, ReadRamU32(host, 396)); // PendingSubmitCreateNew
        Assert.Equal(1u, ReadRamU32(host, 8));   // Still locked while busy
        var busyCreateHash = host.Display.ComputeFrontBufferSha256();
        Assert.NotEqual(preCreateClickHash, busyCreateHash);

        // Inject stale clicks (+ New Persona & Submit again) + extra keystrokes ('X','Y','Z') while busy!
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY, buttons: 0u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.CreateBtnCenterX, flowB.CreateBtnCenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.CreateBtnCenterX, flowB.CreateBtnCenterY, buttons: 0u);
        TypeAscii(host, "XYZ");
        _ = host.StepFrameTick(); // Tick N+1: executes Argon2id/AEAD/disk & discards stale busy HID events!

        Assert.Equal(0u, ReadRamU32(host, 396));
        Assert.Equal(0u, ReadRamU32(host, 8));   // Unlocked!
        Assert.Equal(1u, ReadRamU32(host, 352)); // NOT double-created!
        Assert.Equal("Alice", ReadRosterString(host, 10240, 0, 136, 8)); // NOT mutated by stale XYZ!
        Assert.Contains(ReadRamSlice(host, 32, 32), static b => b != 0);
        Assert.Contains(ReadRamSlice(host, 288, 64), static b => b != 0);

        // 5. Integrated "Primary Gallery" HUD "Lock" Button (negative control on label half + positive click on Lock button)!
        var (labelX, labelY, lockX, lockY) = ComputeGalleryHudPillCenters(vpW, vpH);
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, labelX, labelY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, labelX, labelY, buttons: 0u);
        _ = host.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(host, 8)); // Clicking "Primary Gallery" label half MUST NOT lock the vault!

        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, lockX, lockY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, lockX, lockY, buttons: 0u);
        _ = host.StepFrameTick();

        Assert.Equal(1u, ReadRamU32(host, 8));   // Locked!
        Assert.Equal(0u, ReadRamU32(host, 364)); // LoginModeUnlockLocal
        Assert.Equal(0u, ReadRamU32(host, 360)); // Slot 0 pre-selected
        Assert.All(ReadRamSlice(host, 4096, 1280), static b => Assert.Equal(0, b)); // RamFlipPeersOff zeroized!
        Assert.All(ReadRamSlice(host, 288, 64), static b => Assert.Equal(0, b));    // RamActiveEd25519Off zeroized!
        Assert.All(ReadRamSlice(host, 32, 32), static b => Assert.Equal(0, b));     // Active NodeId zeroized!
        var lbcAfterLock = new byte[8192];
        host.ReadLbcCoprocessorBytes(0, lbcAfterLock);
        Assert.All(lbcAfterLock, static b => Assert.Equal(0, b));                   // lbc_buf zeroized!

        // 6. Verify case-insensitive Search ("alice" matches mixed-case "Alice", "zzz" filters it out)!
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY, buttons: 0u);
        _ = host.StepFrameTick();
        Assert.Equal(2u, ReadRamU32(host, 364)); // CreateNew

        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.SearchCenterX, flowB.SearchCenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.SearchCenterX, flowB.SearchCenterY, buttons: 0u);
        TypeAscii(host, "zzz");
        _ = host.StepFrameTick();
        // Clicking row 0 while "zzz" filters out "Alice" MUST NOT switch to UnlockLocal!
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.Row0CenterX, flowB.Row0CenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.Row0CenterX, flowB.Row0CenterY, buttons: 0u);
        _ = host.StepFrameTick();
        Assert.Equal(2u, ReadRamU32(host, 364));

        // Clear "zzz" and search lowercase "alice" -> clicking row 0 selects mixed-case "Alice" (slot 0)!
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.SearchCenterX, flowB.SearchCenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.SearchCenterX, flowB.SearchCenterY, buttons: 0u);
        for (var i = 0; i < 3; i++)
        {
            host.InjectKeyEvent(8u, 0u, isPressed: true);
        }

        TypeAscii(host, "alice");
        _ = host.StepFrameTick();
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.Row0CenterX, flowB.Row0CenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.Row0CenterX, flowB.Row0CenterY, buttons: 0u);
        _ = host.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(host, 364)); // LoginModeUnlockLocal
        Assert.Equal(0u, ReadRamU32(host, 360)); // Slot 0 ("Alice") matched case-insensitively!

        // 7. U3 Busy-Disabled Frame for UnlockLocal (RamPendingSubmitOpOff == 1u)!
        TypeAscii(host, alicePass);
        _ = host.StepFrameTick();
        var preUnlockClickHash = host.Display.ComputeFrontBufferSha256();

        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.UnlockBtnCenterX, flowB.UnlockBtnCenterY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.UnlockBtnCenterX, flowB.UnlockBtnCenterY, buttons: 0u);
        _ = host.StepFrameTick(); // Tick N: busy-disabled frame
        Assert.Equal(1u, ReadRamU32(host, 396)); // PendingSubmitUnlockLocal
        Assert.Equal(1u, ReadRamU32(host, 8));   // Still locked while busy
        Assert.NotEqual(preUnlockClickHash, host.Display.ComputeFrontBufferSha256());

        // Stale clicks & keystrokes while busy are discarded on Tick N+1!
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY, buttons: 1u);
        TypeAscii(host, "Q");
        _ = host.StepFrameTick(); // Tick N+1: unlocks cleanly!
        Assert.Equal(0u, ReadRamU32(host, 396));
        Assert.Equal(0u, ReadRamU32(host, 8));
        Assert.Equal(1u, ReadRamU32(host, 352));
    }

    // =========================================================================
    // GATE 10: Live 2-Instance Real Loopback UDP Auto-Discovery, Flow B Search,
    //          Autonomous HDP2 -> PQ-FLIP Contacts, & Gallery Lock+Re-Unlock Recovery
    // =========================================================================
    [Fact]
    public void LiveTwoInstance_RealLoopbackUdpAutoDiscovery_FlowBSearch_Contacts_And_LockReUnlockRecovery()
    {
        const int vpW = 640;
        const int vpH = 360;
        const string alicePass = "UdpMesh!1";
        const string bobPass = "UdpMesh!2";

        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: true,
            DeterministicEntropySeed: 0x0806_000A_0001_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: true,
            DeterministicEntropySeed: 0x0806_000B_0002_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        // Verify zero-config localhost UDP auto-discovery ports & unique hardware NIC addresses!
        Assert.InRange(hostA.BoundUdpPort, NativeMachineHost.DefaultLocalDiscoveryPortStart, NativeMachineHost.DefaultLocalDiscoveryPortEnd);
        Assert.InRange(hostB.BoundUdpPort, NativeMachineHost.DefaultLocalDiscoveryPortStart, NativeMachineHost.DefaultLocalDiscoveryPortEnd);
        Assert.NotEqual(hostA.BoundUdpPort, hostB.BoundUdpPort);
        Assert.NotEqual(hostA.EffectiveNicHwAddr, hostB.EffectiveNicHwAddr);

        Assert.True(hostA.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor).Succeeded);

        // --- PART A: Live Real Loopback UDP Flow B Mesh Search ---
        CreatePersonaViaFlowB(hostA, "AliceMesh", alicePass);
        Assert.Equal(0u, ReadRamU32(hostA, 8));
        Assert.Equal("AliceMesh", ReadRosterString(hostA, 10240, 0, 136, 8));

        // hostB (blank disk, locked) clicks Flow B Search and types lowercase "alicemesh"!
        var flowB = ComputeFlowBGeometry(vpW, vpH);
        hostB.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.SearchCenterX, flowB.SearchCenterY, buttons: 1u);
        hostB.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.SearchCenterX, flowB.SearchCenterY, buttons: 0u);
        _ = hostB.StepFrameTick();
        Assert.Equal(0u, ReadRamU32(hostB, 368)); // LoginFocusSearch

        TypeAscii(hostB, "alicemesh");
        _ = hostB.StepFrameTick();
        Assert.True(ReadRamU32(hostB, 476) >= 1u, "Expected hostB to broadcast HPQ1 over real loopback UDP.");

        var sw = Stopwatch.StartNew();
        var searchRounds = 0;
        for (; searchRounds < 20 && sw.Elapsed < TimeSpan.FromMinutes(5); searchRounds++)
        {
            if (ReadRamU32(hostB, 380) >= 1u)
            {
                break;
            }

            Thread.Sleep(10);
            _ = hostA.StepFrameTick();
            Thread.Sleep(10);
            _ = hostB.StepFrameTick();
        }

        Assert.True(
            ReadRamU32(hostB, 380) == 1u,
            $"Expected hostB remote_hit_count == 1 over real loopback UDP (actual={ReadRamU32(hostB, 380)}, rounds={searchRounds}, elapsed={sw.Elapsed}).");
        Assert.Equal("AliceMesh", ReadRosterString(hostB, 13312, 0, 136, 8));
        Assert.Equal("alicemesh.personal", ReadRosterString(hostB, 13312, 0, 168, 12));

        // --- PART B: Autonomous HDP2 Discovery -> PQ-FLIP -> Live Contacts -> Lock + Re-Unlock Recovery ---
        // Switch hostB back to CreateNew and create "BobMesh" (zero manual TrigNicBeacon calls anywhere!)
        hostB.InjectPointerEvent(NativeMachineHost.EventPointerDown, flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY, buttons: 1u);
        hostB.InjectPointerEvent(NativeMachineHost.EventPointerUp, flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY, buttons: 0u);
        _ = hostB.StepFrameTick();
        Assert.Equal(2u, ReadRamU32(hostB, 364)); // LoginModeCreateNew

        CreatePersonaViaFlowB(hostB, "BobMesh", bobPass);
        Assert.Equal(0u, ReadRamU32(hostB, 8));
        Assert.Equal("BobMesh", ReadRosterString(hostB, 10240, 0, 136, 8));

        // Pump ticks purely on autonomous HDP2 beacons (crossing up to the 30-tick periodic beacon) until BOTH establish PQ-FLIP!
        sw.Restart();
        var establishedBoth = false;
        var estRounds = 0;
        ulong preLockLocalA = 0;
        ulong preLockRemoteA = 0;
        ulong preLockLocalB = 0;
        ulong preLockRemoteB = 0;
        for (; estRounds < 45 && sw.Elapsed < TimeSpan.FromMinutes(10); estRounds++)
        {
            Thread.Sleep(5);
            _ = hostA.StepFrameTick();
            Thread.Sleep(5);
            _ = hostB.StepFrameTick();

            if (ReadRamU32(hostA, 140) >= 1u
                && ReadRamU32(hostB, 140) >= 1u
                && TryGetEstablishedPeerSession(hostA, out preLockLocalA, out preLockRemoteA)
                && TryGetEstablishedPeerSession(hostB, out preLockLocalB, out preLockRemoteB)
                && preLockLocalA != 0UL
                && preLockLocalB != 0UL
                && preLockLocalA == preLockRemoteB
                && preLockLocalB == preLockRemoteA)
            {
                establishedBoth = true;
                break;
            }
        }

        Assert.True(
            establishedBoth,
            $"Expected autonomous HDP2 -> PQ-FLIP establishment over real loopback UDP " +
            $"(rounds={estRounds}, elapsed={sw.Elapsed}, hostA est={ReadRamU32(hostA, 140)}, hostB est={ReadRamU32(hostB, 140)}, " +
            $"localA={preLockLocalA}, remoteA={preLockRemoteA}, localB={preLockLocalB}, remoteB={preLockRemoteB}).");
        Assert.NotEqual(0UL, preLockLocalA);
        Assert.NotEqual(0UL, preLockLocalB);
        Assert.Equal(preLockLocalA, preLockRemoteB);
        Assert.Equal(preLockLocalB, preLockRemoteA);

        // Identify whichever host has the HIGHER NodeId -> lock via Primary Gallery HUD Lock button!
        var nodeCmp = CompareNodeId(hostA, hostB);
        Assert.NotEqual(0, nodeCmp);
        var aIsHigher = nodeCmp > 0;
        var higherHost = aIsHigher ? hostA : hostB;
        var lowerHost = aIsHigher ? hostB : hostA;
        var higherPass = aIsHigher ? alicePass : bobPass;
        var preLockLowerSid = aIsHigher ? preLockLocalB : preLockLocalA;
        var preLockHigherSid = aIsHigher ? preLockLocalA : preLockLocalB;

        var (_, _, lockX, lockY) = ComputeGalleryHudPillCenters(vpW, vpH);
        higherHost.InjectPointerEvent(NativeMachineHost.EventPointerDown, lockX, lockY, buttons: 1u);
        higherHost.InjectPointerEvent(NativeMachineHost.EventPointerUp, lockX, lockY, buttons: 0u);
        _ = higherHost.StepFrameTick();

        Assert.Equal(1u, ReadRamU32(higherHost, 8)); // Locked!
        Assert.Equal(0u, ReadRamU32(higherHost, 140));
        Assert.All(ReadRamSlice(higherHost, 4096, 1280), static b => Assert.Equal(0, b)); // RamFlipPeersOff wiped!

        // Re-unlock the higher-NodeId host via Flow B!
        TypePassphraseAndSubmit(higherHost, higherPass);
        Assert.Equal(0u, ReadRamU32(higherHost, 8));

        // Pump ticks across periodic HDP2 intervals (up to 2x30 ticks) until BOTH hosts re-establish a fresh PQ-FLIP session!
        sw.Restart();
        var recoveredBoth = false;
        var recoveryRounds = 0;
        ulong postRecoveryHigherLocalSid = 0;
        ulong postRecoveryHigherRemoteSid = 0;
        ulong postRecoveryLowerLocalSid = 0;
        ulong postRecoveryLowerRemoteSid = 0;
        for (; recoveryRounds < 80 && sw.Elapsed < TimeSpan.FromMinutes(10); recoveryRounds++)
        {
            Thread.Sleep(5);
            _ = lowerHost.StepFrameTick();
            Thread.Sleep(5);
            _ = higherHost.StepFrameTick();

            if (ReadRamU32(higherHost, 140) >= 1u
                && ReadRamU32(lowerHost, 140) >= 1u
                && TryGetEstablishedPeerSession(higherHost, out postRecoveryHigherLocalSid, out postRecoveryHigherRemoteSid)
                && TryGetEstablishedPeerSession(lowerHost, out postRecoveryLowerLocalSid, out postRecoveryLowerRemoteSid)
                && postRecoveryHigherLocalSid != 0UL
                && postRecoveryLowerLocalSid != 0UL
                && postRecoveryHigherLocalSid == postRecoveryLowerRemoteSid
                && postRecoveryLowerLocalSid == postRecoveryHigherRemoteSid
                && postRecoveryLowerLocalSid != preLockLowerSid
                && postRecoveryHigherLocalSid != preLockHigherSid)
            {
                recoveredBoth = true;
                break;
            }
        }

        Assert.True(
            recoveredBoth,
            $"Expected autonomous periodic HDP2 PQ-FLIP recovery after higher-NodeId Lock+Re-Unlock " +
            $"(rounds={recoveryRounds}, elapsed={sw.Elapsed}, higher est={ReadRamU32(higherHost, 140)}, lower est={ReadRamU32(lowerHost, 140)}, " +
            $"preLockHigherSid={preLockHigherSid}, preLockLowerSid={preLockLowerSid}, " +
            $"postHigherLocal={postRecoveryHigherLocalSid}, postHigherRemote={postRecoveryHigherRemoteSid}, " +
            $"postLowerLocal={postRecoveryLowerLocalSid}, postLowerRemote={postRecoveryLowerRemoteSid}).");
        Assert.NotEqual(0UL, postRecoveryHigherLocalSid);
        Assert.NotEqual(0UL, postRecoveryLowerLocalSid);
        Assert.Equal(postRecoveryHigherLocalSid, postRecoveryLowerRemoteSid);
        Assert.Equal(postRecoveryLowerLocalSid, postRecoveryHigherRemoteSid);
        Assert.NotEqual(preLockHigherSid, postRecoveryHigherLocalSid);
        Assert.NotEqual(preLockLowerSid, postRecoveryLowerLocalSid);
    }

    // =========================================================================
    // GATE 11: R8-07 True Proportional Noto Sans + Noto Sans Mono "HSDF" Atlases
    //          & Bilinear H3DC SDF Rasterization Acceptance Gate
    // =========================================================================
    [Fact]
    public void NativeTypography_ProportionalNotoSansAndMono_HsdfAtlases_BilinearSdf_And_ProportionalSpan_OnChip()
    {
        var built = SharedImage;

        // 1. Verify all 5 immutable assets (2 HVGF + 2 baked 32x32 HSDF atlases + R9 HGOV anchor) are embedded & SHA-256 verified in "HNBI".
        var parsed = NativeBootImageCodec.VerifyAndParse(built.SignedHnbiBytes.Span, built.TrustAnchor);
        Assert.True(parsed.Succeeded, parsed.ErrorReason);
        Assert.Equal(5, parsed.Image!.Assets.Length);
        var sansHsdf = Assert.Single(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansSdfAtlasAssetId);
        var monoHsdf = Assert.Single(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansMonoSdfAtlasAssetId);
        Assert.Equal((int)HsdfAtlasBaker.TotalBytes, sansHsdf.Data.Length);
        Assert.Equal((int)HsdfAtlasBaker.TotalBytes, monoHsdf.Data.Length);

        // Verify real Noto Sans proportional advances vs Noto Sans Mono equal advances directly in the baked HSDF headers/metrics!
        static short ReadHsdfAdvance(ReadOnlySpan<byte> hsdf, char c)
        {
            var slot = c - 32;
            var mOff = (int)HsdfAtlasBaker.MetricsOffset + (slot * (int)HsdfAtlasBaker.MetricRecordBytes);
            return BinaryPrimitives.ReadInt16LittleEndian(hsdf.Slice(mOff, 2));
        }

        var sansAdvI = ReadHsdfAdvance(sansHsdf.Data.Span, 'i');
        var sansAdvL = ReadHsdfAdvance(sansHsdf.Data.Span, 'l');
        var sansAdvM = ReadHsdfAdvance(sansHsdf.Data.Span, 'm');
        var sansAdvW = ReadHsdfAdvance(sansHsdf.Data.Span, 'W');
        Assert.True(sansAdvI > 0 && sansAdvI < sansAdvM, $"Expected Noto Sans advance('i')={sansAdvI} < advance('m')={sansAdvM}.");
        Assert.True(sansAdvL > 0 && sansAdvL < sansAdvW, $"Expected Noto Sans advance('l')={sansAdvL} < advance('W')={sansAdvW}.");

        var monoAdvI = ReadHsdfAdvance(monoHsdf.Data.Span, 'i');
        var monoAdvM = ReadHsdfAdvance(monoHsdf.Data.Span, 'm');
        var monoAdvW = ReadHsdfAdvance(monoHsdf.Data.Span, 'W');
        Assert.True(monoAdvI > 0 && monoAdvI == monoAdvM && monoAdvM == monoAdvW,
            $"Expected Noto Sans Mono equal advances, got i={monoAdvI}, m={monoAdvM}, W={monoAdvW}.");

        // 2. Boot native machine at 1280x720 and verify os_runtime discovered & cached BOTH "HSDF" atlases in os_ram[608..623]!
        const int vpW = 1280;
        const int vpH = 720;
        using var host = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            DeterministicEntropySeed: 0x0080_0700_0000_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        var boot = host.BootFromSignedImage(built.SignedHnbiBytes.Span, built.TrustAnchor);
        Assert.True(boot.Succeeded, boot.ErrorReason);
        Assert.True(ReadRamU32(host, 80) > 0u); // Initial commands_emitted > 0

        var sansOff = ReadRamU32(host, 608);
        var sansLen = ReadRamU32(host, 612);
        var monoOff = ReadRamU32(host, 616);
        var monoLen = ReadRamU32(host, 620);
        Assert.True(sansOff > 0u, "Expected os_runtime to cache non-zero NotoSans-SdfAtlas.hsdf offset in os_ram[608].");
        Assert.Equal(HsdfAtlasBaker.TotalBytes, sansLen);
        Assert.True(monoOff > 0u, "Expected os_runtime to cache non-zero NotoSansMono-SdfAtlas.hsdf offset in os_ram[616].");
        Assert.Equal(HsdfAtlasBaker.TotalBytes, monoLen);

        // 3. Measure rendered proportional pixel span of "iiiiii" vs "WWWWWW" inside the Flow B Persona Name input!
        static (int SpanPx, int AntiAliasedLevels) MeasurePersonaNameInk(NativeMachineHost h, int w, int ht)
        {
            h.Display.CopyFrontBufferSnapshot(out var mode, out var pixels);
            var stride = (int)mode.StrideBytes;
            var cw = Math.Clamp((w * 88) / 100, 320, 720);
            var ch = Math.Clamp((ht * 82) / 100, 240, 410);
            var cx = (w - cw) / 2;
            var cy = (ht - ch) / 2;
            var railW = (cw * 38) / 100;
            var px0 = cx + railW + 22 + 4;
            var px1 = cx + railW + 22 + (cw - railW - 44) - 4;
            var py0 = cy + 66 + 4;
            var py1 = cy + 66 + 28;

            var minX = int.MaxValue;
            var maxX = int.MinValue;
            var levels = new HashSet<byte>();
            for (var py = py0; py < py1; py++)
            {
                var row = py * stride;
                for (var px = px0; px < px1; px++)
                {
                    var r = pixels[row + (px * 4)];
                    var b = pixels[row + (px * 4) + 2];
                    // Exclude light content-well background (>240) and blue accent caret (b - r > 40).
                    if (r < 235 && (b - r) < 40)
                    {
                        if (px < minX)
                        {
                            minX = px;
                        }

                        if (px > maxX)
                        {
                            maxX = px;
                        }

                        if (r is > 45 and < 235)
                        {
                            levels.Add(r);
                        }
                    }
                }
            }

            return (maxX >= minX ? (maxX - minX + 1) : 0, levels.Count);
        }

        // Initial focus is LoginFocusCreateName — type "iiiiii" and render!
        TypeAscii(host, "iiiiii");
        var iCmds = host.StepFrameTick();
        Assert.True(iCmds > 0UL, "Flow B Lock Screen render failed (has_error) after typing 'iiiiii'.");
        var (spanI, aaLevelsI) = MeasurePersonaNameInk(host, vpW, vpH);
        Assert.True(spanI > 6, $"Expected non-empty rendered ink for 'iiiiii', got span={spanI}px.");
        Assert.True(aaLevelsI >= 1, $"Expected anti-aliased edge levels (>= 1) for vertical-stem 'iiiiii', got {aaLevelsI}.");

        // Backspace 6 times and type "WWWWWW"!
        for (var k = 0; k < 6; k++)
        {
            host.InjectKeyEvent(8u, 0u, isPressed: true);
        }

        TypeAscii(host, "WWWWWW");
        var wCmds = host.StepFrameTick();
        Assert.True(wCmds > 0UL, "Flow B Lock Screen render failed (has_error) after typing 'WWWWWW'.");
        var (spanW, aaLevelsW) = MeasurePersonaNameInk(host, vpW, vpH);
        Assert.True(spanW > spanI * 2,
            $"Expected proportional Noto Sans 'WWWWWW' ({spanW}px) to be > 2x wider than 'iiiiii' ({spanI}px)!");
        Assert.True(aaLevelsW >= 15, $"Expected smooth bilinear anti-aliased ink levels (>= 15) for diagonal 'WWWWWW', got {aaLevelsW}.");

        // 4. Clear name, create a real Persona via Flow B, unlock into 3D Gallery, and verify smooth bilinear rendering
        //    with zero H3DC errors across 1280x720, 1920x1080, and compact 640x360!
        for (var k = 0; k < 6; k++)
        {
            host.InjectKeyEvent(8u, 0u, isPressed: true);
        }

        _ = host.StepFrameTick();
        CreatePersonaViaFlowB(host, "Gordon", "typography-pass-1");
        Assert.Equal(0u, ReadRamU32(host, 8)); // Unlocked!
        Assert.True(ReadRamU32(host, 80) > 0u); // commands_emitted > 0
        Assert.True(ReadRamU32(host, 84) > 50u); // glyph_commands > 50

        // Verify unlocked 3D Gallery framebuffer has smooth anti-aliased pixels!
        host.Display.CopyFrontBufferSnapshot(out _, out var galPixels);
        var galLevels = new HashSet<byte>();
        for (var p = 0; p < galPixels.Length; p += 16)
        {
            galLevels.Add(galPixels[p]);
        }

        Assert.True(galLevels.Count >= 40, $"Expected smooth anti-aliased unlocked 3D Gallery pixels (>= 40 distinct R values), got {galLevels.Count}.");

        // Verify zero H3DC errors on 1920x1080 AND compact 640x360!
        Assert.True(host.ResizeDisplay(1920, 1080));
        Assert.True(host.StepFrameTick() > 0UL, "Unlocked 3D Gallery failed at 1920x1080.");
        Assert.True(host.ResizeDisplay(640, 360));
        Assert.True(host.StepFrameTick() > 0UL, "Unlocked 3D Gallery failed at compact 640x360.");
    }

    [Fact]
    public void HsdfAtlasBaker_MalformedHvgfNegativeControls_SyntheticBullet_And_CacheIsolation()
    {
        // Build a minimal self-contained valid HVGF v1 binary (2 glyphs: .notdef + 'A', NO U+2022 -> triggers synthetic bullet fallback!).
        static byte[] BuildMinimalHvgf(
            uint magic = 0x4647_5648u,
            short glyph1Advance = 640,
            int glyph1ContourStart = 0,
            int glyph1ContourCount = 5,
            byte contour0Kind = 1,
            float contour1X1 = 500f)
        {
            const uint glyphCount = 2u;
            const uint cmapEntries = 1u;
            const uint totalContours = 5u;
            const int headerBytes = 40;
            const int cmapBytes = (int)(cmapEntries * 8u);
            const int glyphsBytes = (int)(glyphCount * 24u);
            const int contoursBytes = (int)(totalContours * 28u);
            const int shapingHdrBytes = 12;
            var buf = new byte[headerBytes + cmapBytes + glyphsBytes + contoursBytes + shapingHdrBytes];

            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), magic);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), 1); // version
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), 1000); // units_per_em
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(8, 2), 1000); // ascender
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(10, 2), -250); // descender
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), glyphCount);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), cmapEntries);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), 0u); // shaping rules
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(32, 4), 4.0f);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), totalContours);

            // cmap[0]: 'A' (65) -> glyph 1
            var cur = headerBytes;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(cur, 4), (uint)'A');
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(cur + 4, 4), 1u);
            cur += 8;

            // glyph 0 (.notdef): empty
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(cur, 4), 0u);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(cur + 4, 2), 500);
            cur += 24;

            // glyph 1 ('A'): square contour
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(cur, 4), 1u);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(cur + 4, 2), glyph1Advance);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(cur + 8, 2), 50);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(cur + 10, 2), 0);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(cur + 12, 2), 500);
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(cur + 14, 2), 700);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(cur + 16, 4), glyph1ContourStart);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(cur + 20, 4), glyph1ContourCount);
            cur += 24;

            static void WriteContour(Span<byte> dst, byte kind, float x1, float y1, float x2 = 0f, float y2 = 0f, float x3 = 0f, float y3 = 0f)
            {
                dst[0] = kind;
                BinaryPrimitives.WriteSingleLittleEndian(dst[4..8], x1);
                BinaryPrimitives.WriteSingleLittleEndian(dst[8..12], y1);
                BinaryPrimitives.WriteSingleLittleEndian(dst[12..16], x2);
                BinaryPrimitives.WriteSingleLittleEndian(dst[16..20], y2);
                BinaryPrimitives.WriteSingleLittleEndian(dst[20..24], x3);
                BinaryPrimitives.WriteSingleLittleEndian(dst[24..28], y3);
            }

            WriteContour(buf.AsSpan(cur + (0 * 28), 28), contour0Kind, 50f, 0f);
            WriteContour(buf.AsSpan(cur + (1 * 28), 28), 2, contour1X1, 0f);
            WriteContour(buf.AsSpan(cur + (2 * 28), 28), 3, 500f, 350f, 500f, 700f);
            WriteContour(buf.AsSpan(cur + (3 * 28), 28), 4, 350f, 700f, 200f, 700f, 50f, 700f);
            WriteContour(buf.AsSpan(cur + (4 * 28), 28), 5, 0f, 0f);

            return buf;
        }

        // 1. Valid minimal HVGF bakes cleanly, synthesizes U+2022 bullet (slot 95), and isolates memoized cache from caller mutation!
        var validHvgf = BuildMinimalHvgf();
        var baked1 = HsdfAtlasBaker.BakeFromHvgfBytes(validHvgf);
        Assert.Equal((int)HsdfAtlasBaker.TotalBytes, baked1.Length);
        Assert.Equal(HsdfAtlasBaker.HsdfMagic, BinaryPrimitives.ReadUInt32LittleEndian(baked1.AsSpan(0, 4)));

        var bulletMetricOff = (int)HsdfAtlasBaker.MetricsOffset + (95 * (int)HsdfAtlasBaker.MetricRecordBytes);
        Assert.Equal(HsdfAtlasBaker.FlagHasInk, BinaryPrimitives.ReadUInt16LittleEndian(baked1.AsSpan(bulletMetricOff + 10, 2)));
        Assert.Equal(95u, BinaryPrimitives.ReadUInt32LittleEndian(baked1.AsSpan(bulletMetricOff + 12, 4)));
        var bulletTileOff = (int)HsdfAtlasBaker.TilesOffset + (95 * (int)HsdfAtlasBaker.TileByteSize);
        var bulletInsideCount = 0;
        for (var i = 0; i < (int)HsdfAtlasBaker.TileByteSize; i++)
        {
            if (baked1[bulletTileOff + i] >= 128)
            {
                bulletInsideCount++;
            }
        }

        Assert.True(bulletInsideCount > 20, $"Expected synthetic bullet SDF interior texels > 20, got {bulletInsideCount}.");

        // Mutate returned byte[] in-place and confirm cached entry is completely unaffected!
        var cleanSnapshot = (byte[])baked1.Clone();
        baked1[0] ^= 0xFF;
        baked1[bulletTileOff + 512] ^= 0xFF;
        var baked2 = HsdfAtlasBaker.BakeFromHvgfBytes(validHvgf);
        Assert.Equal(cleanSnapshot, baked2);

        // 2. Malformed HVGF negative controls MUST all fail closed with InvalidDataException!
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(magic: 0x2144_4142u)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(validHvgf.AsSpan(0, validHvgf.Length - 20)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour1X1: float.NaN)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour1X1: float.PositiveInfinity)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour1X1: 50_000f)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour0Kind: 0)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour0Kind: 6)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour0Kind: 2))); // orphan LineTo before MoveTo
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour0Kind: 3))); // orphan QuadTo before MoveTo
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(contour0Kind: 4))); // orphan CubicTo before MoveTo
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(glyph1Advance: -1)));
        Assert.Throws<InvalidDataException>(() => HsdfAtlasBaker.BakeFromHvgfBytes(BuildMinimalHvgf(glyph1ContourStart: 3, glyph1ContourCount: 4)));
    }

    // =========================================================================
    // GATE 12: R8-10 Initial Gallery Option C Default, Interactive System
    //          (3 Tabs + Multi-Persona Drag-to-Add Argon2id U3 + Partial Lock),
    //          Interactive Directory (4 Tabs + Query/Sort/Forms/Notes/Tools/DnD),
    //          & Full Volatile Zeroization on Real 16x16 Chip at 1920x1080
    // =========================================================================
    [Fact]
    public void R8_10_InitialGalleryOptionC_SystemMultiPersonaArgon2id_DirectoryFormsToolsDragDrop_And_Zeroization_OnChip()
    {
        const int vpW = 1920;
        const int vpH = 1080;
        const string gordonPass = "GordonAtelier!10";
        const string researchPass = "ResearchLab!10";
        var diskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r810-{Guid.NewGuid():N}.hdsk");

        static (int X, int Y, int W, int H) ProjectOptionCSlot(int col, int row, int span, int w, int h)
        {
            const double radius = 5.0;
            const double slotPitchDeg = 16.0;
            const double slotWidth = 1.222;
            const double slotHeight = 1.62;
            const double halfRowH = 0.76;
            const double halfRowGap = 0.10;
            const double halfRowPitch = 0.86;
            const double fovDeg = 48.0;

            var relRad = (col * slotPitchDeg) * (Math.PI / 180.0);
            var vx = radius * Math.Sin(relRad);
            var vz = radius * Math.Cos(relRad);
            var halfW = w * 0.5;
            var halfH = h * 0.5;
            var focal = halfW / Math.Tan((fovDeg * 0.5) * (Math.PI / 180.0));
            var cx = halfW + ((vx / vz) * focal);
            var projW = (slotWidth / vz) * focal;
            var slotH = (halfRowH * span) + (halfRowGap * (span - 1));
            var hh = slotH * 0.5;
            var yTop = (slotHeight * 0.5) - (row * halfRowPitch);
            var yc = yTop - hh;
            var yTopPx = halfH - (((yc + hh) / vz) * focal);
            var yBotPx = halfH - (((yc - hh) / vz) * focal);
            return (
                (int)Math.Floor(cx - (projW * 0.5)),
                (int)Math.Floor(yTopPx),
                Math.Max(24, (int)Math.Floor(projW)),
                Math.Max(24, (int)Math.Floor(yBotPx - yTopPx)));
        }

        static (int X, int Y) SurfacePx((int X, int Y, int W, int H) rect, double surfX, double surfY, double surfH = 244.0) =>
            (rect.X + (int)Math.Round((surfX / 390.0) * rect.W),
             rect.Y + (int)Math.Round((surfY / surfH) * rect.H));

        static void ClickAt(NativeMachineHost h, (int X, int Y) pt)
        {
            h.InjectPointerEvent(NativeMachineHost.EventPointerDown, pt.X, pt.Y, buttons: 1u);
            h.InjectPointerEvent(NativeMachineHost.EventPointerUp, pt.X, pt.Y, buttons: 0u);
            _ = h.StepFrameTick();
        }

        static void DragBetween(NativeMachineHost h, (int X, int Y) from, (int X, int Y) to)
        {
            h.InjectPointerEvent(NativeMachineHost.EventPointerDown, from.X, from.Y, buttons: 1u);
            _ = h.StepFrameTick();
            var midX = (from.X + to.X) / 2;
            var midY = (from.Y + to.Y) / 2;
            h.InjectPointerEvent(NativeMachineHost.EventPointerMove, midX, midY, buttons: 1u);
            _ = h.StepFrameTick();
            h.InjectPointerEvent(NativeMachineHost.EventPointerMove, to.X, to.Y, buttons: 1u);
            _ = h.StepFrameTick();
            h.InjectPointerEvent(NativeMachineHost.EventPointerUp, to.X, to.Y, buttons: 0u);
            _ = h.StepFrameTick();
        }

        try
        {
            var sysRect = ProjectOptionCSlot(-1, 0, 1, vpW, vpH);
            var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
            var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
            var flowB = ComputeFlowBGeometry(vpW, vpH);

            // 1. Fresh boot on 16x16 at 1920x1080: enroll Gordon (Admin, slot 0) + Research (Standard, slot 1)!
            using (var host1 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x008A_0010_1616_1080UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                var boot1 = host1.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
                Assert.True(boot1.Succeeded, boot1.ErrorReason);

                CreatePersonaViaFlowB(host1, "Gordon", gordonPass);
                Assert.Equal(0u, ReadRamU32(host1, 8)); // Unlocked!
                Assert.Equal(4u, ReadRamU32(host1, 88)); // Canonical 4-compartment Option C Gallery!
                Assert.Equal(3u, ReadRamU32(host1, 116)); // Documentation (comp_id=3) focused!
                Assert.True(ReadRamU32(host1, 84) > 200u, $"Expected rich Atelier Option C glyphs (>200), got {ReadRamU32(host1, 84)}.");

                // Lock via Super+L -> click "+ New Persona" -> enroll 2nd local Persona "Research"!
                host1.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                _ = host1.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host1, 8));

                ClickAt(host1, (flowB.NewPersonaBtnCenterX, flowB.NewPersonaBtnCenterY));
                Assert.Equal(2u, ReadRamU32(host1, 364)); // LoginModeCreateNew
                CreatePersonaViaFlowB(host1, "Research", researchPass);
                Assert.Equal(0u, ReadRamU32(host1, 8));
                Assert.Equal(2u, ReadRamU32(host1, 352)); // 2 local Personas persisted!
            }

            // 2. Cold reboot from .hdsk: unlock "Gordon" (slot 0) and verify Option C HGAL v2 persistence + full System/Directory workflows!
            using var host = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x008A_0010_1616_2080UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));

            var boot2 = host.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
            Assert.True(boot2.Succeeded, boot2.ErrorReason);
            Assert.Equal(2u, ReadRamU32(host, 4));   // ColdReboot
            Assert.Equal(2u, ReadRamU32(host, 352)); // 2 local Personas
            Assert.Equal(1u, ReadRamU32(host, 8));   // Strictly locked on reboot

            // Select slot 0 ("Gordon") in Flow B left rail (last active before reboot was "Research" slot 1)
            ClickAt(host, (flowB.Row0CenterX, flowB.Row0CenterY));
            Assert.Equal(0u, ReadRamU32(host, 360));   // Slot 0 ("Gordon") selected
            TypePassphraseAndSubmit(host, gordonPass);
            Assert.Equal(0u, ReadRamU32(host, 8));     // Unlocked Gordon!
            Assert.Equal(4u, ReadRamU32(host, 88));    // Persisted Option C 4-compartment Gallery!
            Assert.Equal(3u, ReadRamU32(host, 116));   // Documentation focused!
            Assert.Equal(1u, ReadRamU32(host, 16388)); // active_persona_mask == bit 0 (Gordon)
            Assert.Equal(1u, ReadRamU32(host, 16392)); // active_persona_count == 1
            Assert.Equal(0u, ReadRamU32(host, 16396)); // default_creation_slot == 0

            // 3. System 3 Tabs (Personas -> Network -> Machine) + Open System Log Layer-2 Sheet!
            ClickAt(host, SurfacePx(sysRect, 100.0, 40.0)); // Network tab
            Assert.Equal(1u, ReadRamU32(host, 16384));
            ClickAt(host, SurfacePx(sysRect, 160.0, 40.0)); // Machine tab
            Assert.Equal(2u, ReadRamU32(host, 16384));
            ClickAt(host, SurfacePx(sysRect, 90.0, 172.0)); // Open System Log button
            Assert.Equal(1u, ReadRamU32(host, 100));        // Layer-2 SystemLog sheet open!
            Assert.Equal(1u, ReadRamU32(host, 16420));      // sys_log_open == 1
            host.InjectKeyEvent(27u, 0u, isPressed: true);  // Esc closes transient sheet
            _ = host.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(host, 100));        // Sheet closed!
            ClickAt(host, SurfacePx(sysRect, 40.0, 40.0));  // Back to Personas tab
            Assert.Equal(0u, ReadRamU32(host, 16384));

            // 4. Multi-Persona Drag-from-Directory -> System: Fail-Closed Argon2id U3 Unlock!
            //    Directory -> Personas default ascending sort: row 0 = Gordon, row 1 = Research (y = 128..153 -> center 140)
            DragBetween(host, SurfacePx(dirRect, 120.0, 140.0), SurfacePx(sysRect, 195.0, 120.0));
            Assert.Equal(1u, ReadRamU32(host, 16400)); // sys_unlock_prompt_active == 1 (Local)
            Assert.Equal(1u, ReadRamU32(host, 16404)); // sys_unlock_target_slot == 1 ("Research")
            Assert.Equal(0u, ReadRamU32(host, 16412)); // no error yet

            // 4-pre. Regression (Finding 2): typing passphrase then clicking Network tab MUST close prompt & zeroize all 256 B!
            TypeAscii(host, "wipe-on-tab-switch");
            _ = host.StepFrameTick();
            Assert.Equal(18u, ReadRamU32(host, 16408)); // prompt_pass_len == 18
            ClickAt(host, SurfacePx(sysRect, 100.0, 40.0)); // Switch to Network tab
            Assert.Equal(1u, ReadRamU32(host, 16384));      // Network tab active
            Assert.Equal(0u, ReadRamU32(host, 16400));      // Unlock prompt closed!
            Assert.Equal(0u, ReadRamU32(host, 16408));      // Pass len reset to 0!
            Assert.All(ReadRamSlice(host, 16640, 256), static b => Assert.Equal(0, b)); // 256 B RamSysUnlockPassOff wiped!
            ClickAt(host, SurfacePx(sysRect, 40.0, 40.0));  // Back to Personas tab
            DragBetween(host, SurfacePx(dirRect, 120.0, 140.0), SurfacePx(sysRect, 195.0, 120.0));
            Assert.Equal(1u, ReadRamU32(host, 16400));
            Assert.Equal(1u, ReadRamU32(host, 16404));

            // 4a. Negative control: wrong passphrase -> U3 Tick N busy, Tick N+1 rejected + passphrase wiped!
            TypeAscii(host, "wrong-research-pass");
            host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
            _ = host.StepFrameTick(); // Tick N: busy-disabled
            Assert.Equal(4u, ReadRamU32(host, 396));   // PendingSubmitSystemAddLocal
            Assert.Equal(1u, ReadRamU32(host, 16416)); // prompt_busy == 1
            _ = host.StepFrameTick(); // Tick N+1: Argon2id/AEAD verify fails closed!
            Assert.Equal(0u, ReadRamU32(host, 396));
            Assert.Equal(0u, ReadRamU32(host, 16416));
            Assert.Equal(1u, ReadRamU32(host, 16412)); // AuthErrWrongPassphrase (1)
            Assert.Equal(1u, ReadRamU32(host, 16392)); // Still ONLY 1 active Persona!
            Assert.Equal(1u, ReadRamU32(host, 16388)); // Mask still bit 0 only!
            Assert.All(ReadRamSlice(host, 16640, 256), static b => Assert.Equal(0, b)); // Passphrase buffer wiped!
            Assert.All(ReadRamSlice(host, 16960, 64), static b => Assert.Equal(0, b));  // Slot 1 key slot remains zero!

            // 4b. Positive control: real Research passphrase -> U3 Tick N busy, Tick N+1 cryptographically adds Research!
            TypeAscii(host, researchPass);
            host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
            _ = host.StepFrameTick(); // Tick N: busy-disabled
            Assert.Equal(4u, ReadRamU32(host, 396));   // PendingSubmitSystemAddLocal
            _ = host.StepFrameTick(); // Tick N+1: real Argon2id + ChaCha20-Poly1305 unseal succeeds!
            Assert.Equal(0u, ReadRamU32(host, 396));
            Assert.Equal(0u, ReadRamU32(host, 16400)); // Prompt closed
            Assert.Equal(2u, ReadRamU32(host, 16392)); // active_persona_count == 2!
            Assert.Equal(3u, ReadRamU32(host, 16388)); // active_persona_mask == bits 0 & 1!
            Assert.All(ReadRamSlice(host, 16640, 256), static b => Assert.Equal(0, b)); // Passphrase buffer wiped!
            Assert.Contains(ReadRamSlice(host, 16960, 64), static b => b != 0);         // Slot 1 Ed25519 key loaded!

            // Optional 1920x1080 live visual preview PNG export for human/agent inspection!
            var previewPath = Environment.GetEnvironmentVariable("HERMJOLL_SAVE_R810_PREVIEW");
            if (!string.IsNullOrWhiteSpace(previewPath))
            {
                host.Display.CopyFrontBufferSnapshot(out var mode, out var rgba);
                WriteRgbaPng(previewPath, (int)mode.Width, (int)mode.Height, rgba);
            }

            // 4c. System row controls: toggle [ON]/[OFF] on row 1 (Research), select default creation Persona,
            //     and Regression (Finding 1 CRITICAL): Lock PRIMARY Persona (row 0 = Gordon) while Research stays active ->
            //     verifies Gordon's key is zeroed in os_ram AND vault_dma[5120..6144] is wiped & synced to Research's key!
            ClickAt(host, SurfacePx(sysRect, 295.0, 108.0)); // Row 1 [ON] -> [OFF]
            Assert.Equal(0u, ReadRamU32(host, 16384 + 128 + 4));
            ClickAt(host, SurfacePx(sysRect, 295.0, 108.0)); // Row 1 [OFF] -> [ON]
            Assert.Equal(1u, ReadRamU32(host, 16384 + 128 + 4));
            ClickAt(host, SurfacePx(sysRect, 80.0, 108.0));  // Select Research as default creation Persona
            Assert.Equal(1u, ReadRamU32(host, 16396));

            var gordonKey = ReadRamSlice(host, 16896, 64);
            var researchKey = ReadRamSlice(host, 16960, 64);
            Assert.NotEqual(gordonKey, researchKey);
            ClickAt(host, SurfacePx(sysRect, 345.0, 74.0));  // Lock PRIMARY Persona (row 0 = Gordon)!
            Assert.Equal(0u, ReadRamU32(host, 8));           // Session stays unlocked (Research still active)!
            Assert.Equal(1u, ReadRamU32(host, 16392));       // 1 active Persona (Research)
            Assert.Equal(2u, ReadRamU32(host, 16388));       // Mask == bit 1 only!
            Assert.Equal(1u, ReadRamU32(host, 356));         // active_slot == 1 (Research)
            Assert.Equal(1u, ReadRamU32(host, 408));         // last_active_slot == 1 (Research)
            Assert.Equal(1u, ReadRamU32(host, 16396));       // default_creation_slot == 1 (Research)
            Assert.Equal(0u, ReadRamU32(host, 376));         // MachineAdminCapSet dropped cleanly when Admin Gordon locked!
            Assert.All(ReadRamSlice(host, 16896, 64), static b => Assert.Equal(0, b));     // Gordon's key slot zeroized!
            Assert.Equal(researchKey, ReadRamSlice(host, 288, 64));                        // RamActiveEd25519Off == Research!
            Assert.Equal(researchKey, ReadVaultDmaSlice(host, 5120, 64));                  // vault_dma OffsetActiveKeySlot == Research!
            Assert.All(ReadVaultDmaSlice(host, 5184, 960), static b => Assert.Equal(0, b)); // Remaining 960 B of OffsetActiveKeySlot zeroed!

            // Re-unlock Gordon (row 0 in Directory -> Personas) and then Lock Research so Gordon is primary again!
            DragBetween(host, SurfacePx(dirRect, 120.0, 114.0), SurfacePx(sysRect, 195.0, 120.0));
            Assert.Equal(1u, ReadRamU32(host, 16400));
            Assert.Equal(0u, ReadRamU32(host, 16404)); // Gordon (slot 0)
            TypeAscii(host, gordonPass);
            host.InjectKeyEvent(13u, 0u, isPressed: true);
            _ = host.StepFrameTick(); // U3 Tick N
            _ = host.StepFrameTick(); // U3 Tick N+1
            Assert.Equal(2u, ReadRamU32(host, 16392)); // Both active again!
            Assert.Equal(3u, ReadRamU32(host, 16388));
            Assert.Equal(1u, ReadRamU32(host, 376));   // MachineAdminCapSet restored!
            ClickAt(host, SurfacePx(sysRect, 345.0, 108.0)); // Lock Research (row 1) -> primary falls back to Gordon (slot 0)!
            Assert.Equal(0u, ReadRamU32(host, 8));
            Assert.Equal(1u, ReadRamU32(host, 16392));
            Assert.Equal(1u, ReadRamU32(host, 16388));
            Assert.Equal(0u, ReadRamU32(host, 16396));
            Assert.All(ReadRamSlice(host, 16960, 64), static b => Assert.Equal(0, b));
            Assert.Equal(gordonKey, ReadVaultDmaSlice(host, 5120, 64));

            // 5-pre. Regression (Finding 7b): Directory header micro-pill ("Log") on Personas tab opens Layer-2 companion sheet!
            ClickAt(host, SurfacePx(dirRect, 294.0, 14.0));
            Assert.Equal(1u, ReadRamU32(host, 100)); // Layer-2 Log sheet open!
            host.InjectKeyEvent(27u, 0u, isPressed: true);
            _ = host.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(host, 100));

            // 5. Directory 4 Tabs: Domains (+ New Domain sub-domain + dup reject + Search/Scope/Sort + Note), Meshes (+ New Mesh), Tools (Open), Contacts DnD!
            ClickAt(host, SurfacePx(dirRect, 95.0, 40.0));   // Domains tab
            Assert.Equal(1u, ReadRamU32(host, 17664));
            ClickAt(host, SurfacePx(dirRect, 345.0, 14.0));  // + Domain button
            Assert.Equal(1u, ReadRamU32(host, 17688));       // DirFormNewDomain
            ClickAt(host, SurfacePx(dirRect, 100.0, 166.0)); // Submit empty -> error
            Assert.Equal(1u, ReadRamU32(host, 17704));       // DirFormErrNameRequired

            TypeAscii(host, "dev");
            _ = host.StepFrameTick();
            ClickAt(host, SurfacePx(dirRect, 100.0, 116.0)); // Toggle parent -> gordon.personal
            ClickAt(host, SurfacePx(dirRect, 280.0, 116.0)); // Toggle policy -> Mutual
            ClickAt(host, SurfacePx(dirRect, 100.0, 166.0)); // Submit -> creates dev.gordon.personal!
            Assert.Equal(0u, ReadRamU32(host, 17688));       // Form closed
            Assert.Equal(4u, ReadRamU32(host, 17708));       // domain_count == 4!

            // Live search + sort + scope toggle + right-edge Note glyph -> Layer-2 Annotation sheet!
            ClickAt(host, SurfacePx(dirRect, 100.0, 66.0));  // Focus Search
            TypeAscii(host, "atelier");
            _ = host.StepFrameTick();
            Assert.Equal(7u, ReadRamU32(host, 17680));       // search_len == 7
            ClickAt(host, SurfacePx(dirRect, 366.0, 66.0));  // Clear Search ('x')
            Assert.Equal(0u, ReadRamU32(host, 17680));
            ClickAt(host, SurfacePx(dirRect, 340.0, 40.0));  // Cycle scope -> Local -> back to All (4 clicks total)
            Assert.Equal(1u, ReadRamU32(host, 17668));
            ClickAt(host, SurfacePx(dirRect, 340.0, 40.0));
            ClickAt(host, SurfacePx(dirRect, 340.0, 40.0));
            ClickAt(host, SurfacePx(dirRect, 340.0, 40.0));
            Assert.Equal(0u, ReadRamU32(host, 17668));       // Back to All
            ClickAt(host, SurfacePx(dirRect, 60.0, 88.0));   // Toggle sort desc on col 0
            Assert.Equal(1u, ReadRamU32(host, 17676));
            ClickAt(host, SurfacePx(dirRect, 60.0, 88.0));   // Toggle sort back asc
            Assert.Equal(0u, ReadRamU32(host, 17676));
            ClickAt(host, SurfacePx(dirRect, 356.0, 114.0)); // Click right-edge Note glyph -> Layer-2 Annotation!
            Assert.Equal(1u, ReadRamU32(host, 100));         // Transient sheet open!
            Assert.Equal(1u, ReadRamU32(host, 21568));       // Persisted Annotation active!
            host.InjectKeyEvent(27u, 0u, isPressed: true);   // Esc closes Annotation sheet
            _ = host.StepFrameTick();
            Assert.Equal(0u, ReadRamU32(host, 100));

            // Meshes tab: + New Mesh ("Chip Notes", Domain visibility)
            ClickAt(host, SurfacePx(dirRect, 155.0, 40.0));  // Meshes tab
            Assert.Equal(2u, ReadRamU32(host, 17664));
            ClickAt(host, SurfacePx(dirRect, 345.0, 14.0));  // + Mesh button
            TypeAscii(host, "Chip Notes");
            _ = host.StepFrameTick();
            ClickAt(host, SurfacePx(dirRect, 190.0, 116.0)); // Domain visibility
            ClickAt(host, SurfacePx(dirRect, 100.0, 166.0)); // Create Mesh!
            Assert.Equal(3u, ReadRamU32(host, 17712));       // mesh_count == 3!

            // Tools tab: click [Open] on row 1 (Live Verdandi Code) -> spawns live compartment!
            ClickAt(host, SurfacePx(dirRect, 205.0, 40.0));  // Tools tab
            Assert.Equal(3u, ReadRamU32(host, 17664));
            ClickAt(host, SurfacePx(dirRect, 312.0, 140.0)); // [Open] on Live Verdandi Code
            Assert.Equal(5u, ReadRamU32(host, 17724));       // last_spawned_comp_id == 5!

            // Personas tab: drag "Research" onto Contacts -> non-focus-stealing Notification Drawer (Offline Passphrase)!
            ClickAt(host, SurfacePx(dirRect, 40.0, 40.0));   // Personas tab
            DragBetween(host, SurfacePx(dirRect, 120.0, 140.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
            Assert.Equal(1u, ReadRamU32(host, 21592));                  // Notification drawer count == 1!
            Assert.Equal(4u, ReadRamU32(host, 21600));                  // Anchored on Contacts (comp_id == 4)!
            Assert.Equal(1u, ReadRamU32(host, 21612) & 0xFFFFu);        // NotifActionOfflinePassphrase (1)!

            // Regression (Finding 4): clicking Notification Drawer Dismiss button handles ONLY the drawer (no click-through)!
            // Contacts surf_h = 520: drawer y = 520 - 52 = 468, Dismiss button x in [318..374], y in [490..510]
            ClickAt(host, SurfacePx(contactsRect, 346.0, 500.0, 520.0));
            Assert.Equal(0u, ReadRamU32(host, 21592));                  // Notification drawer dismissed cleanly!

            // 6. Super+L Lock: verify FULL zeroization of ALL 8192 bytes of os_ram[16384..24575] + active keys!
            host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
            _ = host.StepFrameTick();
            Assert.Equal(1u, ReadRamU32(host, 8)); // Strictly locked!
            Assert.All(ReadRamSlice(host, 16384, 8192), static b => Assert.Equal(0, b)); // Full 8 KiB atelier wipe!
            Assert.All(ReadRamSlice(host, 288, 64), static b => Assert.Equal(0, b));     // Active Ed25519 key wiped!
            Assert.All(ReadRamSlice(host, 32, 32), static b => Assert.Equal(0, b));      // Active NodeId wiped!
        }
        finally
        {
            if (File.Exists(diskPath))
            {
                File.Delete(diskPath);
            }
        }
    }

    private static void WriteRgbaPng(string path, int width, int height, ReadOnlySpan<byte> rgba)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        static uint Crc32(ReadOnlySpan<byte> data)
        {
            var crc = 0xFFFF_FFFFu;
            foreach (var b in data)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1u) != 0u ? (crc >> 1) ^ 0xEDB8_8320u : (crc >> 1);
                }
            }

            return ~crc;
        }

        static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> payload)
        {
            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)payload.Length);
            s.Write(lenBuf);
            var typeBytes = Encoding.ASCII.GetBytes(type);
            var crcInput = new byte[4 + payload.Length];
            typeBytes.CopyTo(crcInput, 0);
            payload.CopyTo(crcInput.AsSpan(4));
            s.Write(crcInput);
            Span<byte> crcBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crcBuf, Crc32(crcInput));
            s.Write(crcBuf);
        }

        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rowStride = width * 4;
            var scanline = new byte[1 + rowStride];
            for (var y = 0; y < height; y++)
            {
                scanline[0] = 0; // Filter type None
                rgba.Slice(y * rowStride, rowStride).CopyTo(scanline.AsSpan(1));
                zlib.Write(scanline);
            }
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write([137, 80, 78, 71, 13, 10, 26, 10]); // PNG signature
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8; // 8-bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(fs, "IHDR", ihdr);
        WriteChunk(fs, "IDAT", ms.ToArray());
        WriteChunk(fs, "IEND", []);
    }

    private static void StageRawCoprocessorRequest(NativeMachineHost host, byte[] lbcBytes)
    {
        Span<byte> hdr = stackalloc byte[24];
        hdr.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], (uint)lbcBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], 1u); // exec_request_flag = 1
        host.WriteLbcCoprocessorBytes(0, hdr);
        host.WriteLbcCoprocessorBytes(64, lbcBytes);
    }

    private sealed class CapturingSwitchBackend : INicLinkBackend
    {
        private readonly VirtualSwitchBackend _inner = new();

        public List<(ulong SrcHw, ulong DstHw, ushort Proto, byte[] Payload)> CapturedFrames { get; } = [];

        public bool IsLinkUp => _inner.IsLinkUp;

        public uint LinkSpeedMbps => _inner.LinkSpeedMbps;

        public void AttachEndpoint(ulong hwAddr, ushort mtu, Action<NicFrameHeader, ReadOnlyMemory<byte>> onReceive) =>
            _inner.AttachEndpoint(hwAddr, mtu, onReceive);

        public void DetachEndpoint(ulong hwAddr) => _inner.DetachEndpoint(hwAddr);

        public TxStatus Transmit(NicFrameHeader header, ReadOnlySpan<byte> payload, ulong timestampTicks)
        {
            CapturedFrames.Add((header.SrcAddr, header.DstAddr, header.ProtocolTag, payload.ToArray()));
            return _inner.Transmit(header, payload, timestampTicks);
        }

        public void InjectRawFrame(ulong srcHwAddr, ulong dstHwAddr, ushort protocolTag, ReadOnlySpan<byte> payload)
        {
            var hdr = new NicFrameHeader(dstHwAddr, srcHwAddr, protocolTag, (ushort)payload.Length, 0);
            _inner.Transmit(hdr, payload, 0);
        }
    }

    private sealed class NativeOsFrameTickScalingBenchmark : IScalingBenchmark, IDisposable
    {
        private readonly BuiltNativeBootImage _image;
        private readonly List<NativeMachineHost> _hosts = [];

        public NativeOsFrameTickScalingBenchmark(BuiltNativeBootImage image) => _image = image;

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "R7-08.NativeOs.FrameTicks.8x8Bsp",
            BaseSize: 1,
            WarmupIterations: 1,
            MeasuredIterations: 3,
            MaxWorkRatio: 9.0,
            MaxAllocationRatio: 9.0);

        public object Prepare(int size)
        {
            var host = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DeterministicEntropySeed: 0x005C_A1E0_0000_0000UL + (ulong)size,
                UtcClockSource: FixedClockSource,
                InitialWidth: 640,
                InitialHeight: 360));
            var boot = host.BootFromSignedImage(_image.SignedHnbiBytes.Span, _image.TrustAnchor);
            if (!boot.Succeeded)
            {
                host.Dispose();
                throw new InvalidOperationException($"Scaling benchmark boot failed: {boot.ErrorReason}");
            }

            CreatePersonaViaFlowB(host, "BenchUser", "scaling-bench-pass");
            if (ReadRamU32(host, 8) != 0u)
            {
                host.Dispose();
                throw new InvalidOperationException("Scaling benchmark vault enrollment/unlock failed.");
            }

            _hosts.Add(host);
            return host;
        }

        public long Run(int size, object? state)
        {
            var host = (NativeMachineHost)state!;
            var framesBefore = host.Display.FrameSequence;
            long acc = 0;
            for (var i = 0; i < size; i++)
            {
                host.InjectPointerEvent(NativeMachineHost.EventPointerWheel, 320, 180, wheelDeltaY: (i & 1) == 0 ? 60 : -60);
                acc ^= (long)host.StepFrameTick();
            }

            if (host.Display.FrameSequence != framesBefore + (ulong)size)
            {
                throw new InvalidOperationException($"Expected {size} presented frames during scaling run.");
            }

            return acc;
        }

        public void Dispose()
        {
            foreach (var h in _hosts)
            {
                h.Dispose();
            }

            _hosts.Clear();
        }
    }
}
