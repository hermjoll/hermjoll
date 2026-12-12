using System.Buffers.Binary;
using System.Collections.Immutable;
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

    private static BuiltNativeBootImage SharedImage => CachedBootImage.Value;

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

    private static void TypePassphraseAndSubmit(NativeMachineHost host, string passphrase)
    {
        foreach (var ch in passphrase)
        {
            host.InjectKeyEvent((uint)char.ToUpperInvariant(ch), ch, isPressed: true);
        }

        host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
        _ = host.StepFrameTick();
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
        Assert.Contains(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansAssetId && a.Data.Length > 100_000);
        Assert.Contains(parsed.Image.Assets, static a => a.AssetId == NativeOsBootImageBuilder.NotoSansMonoAssetId && a.Data.Length > 100_000);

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
    // GATE 3: Full 8x8 Cold Boot -> Interactive First-Boot Enrollment ->
    //         3D Gallery -> Super+L Relock & Zeroization -> Cold Reboot
    // =========================================================================
    [Fact]
    public void ColdBoot_VaultLock_Argon2idUnlock_Interactive3DGallery_And_ColdRebootPersistence_On_8x8_Chip()
    {
        const string userChosenPassphrase = "atelier-secret-2026";
        var diskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r708-{Guid.NewGuid():N}.hdsk");
        try
        {
            byte[] initialNodeId;
            float persistedYaw;
            float persistedY;
            float persistedFov;

            // --- SESSION 1: FIRST BOOT ON BLANK .hdsk DISK (INTERACTIVE ENROLLMENT, ZERO HARDCODED SECRET!) ---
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

                // Verify blank-disk first boot starts strictly Locked & un-enrolled with real NotoSans-Hermjoll.hvgf!
                Assert.Equal(0x534F_4A48u, ReadRamU32(host1, 0));   // "HJOS"
                Assert.Equal(1u, ReadRamU32(host1, 4));             // FirstBoot
                Assert.Equal(0u, ReadRamU32(host1, 272));           // vault_enrolled == 0 (no hardcoded secret!)
                Assert.Equal(1u, ReadRamU32(host1, 8));             // vault_locked == 1
                Assert.Equal(1u, ReadRamU32(host1, 92));            // vault_blank_mode == 1
                Assert.Equal(0u, ReadRamU32(host1, 88));            // 0 compartment cards while locked
                Assert.Equal(1u, ReadRamU32(host1, 220));           // NotoSans-Hermjoll.hvgf parsed from BootRomBufferCap!
                Assert.True(ReadRamU32(host1, 84) > 0u);            // Real HVGF glyph commands emitted!
                Assert.All(ReadRamSlice(host1, 32, 32), static b => Assert.Equal(0, b)); // Zero identity until enrolled!

                var lockedHash = host1.Display.ComputeFrontBufferSha256();
                Assert.NotEqual(ContentHash.Zero, lockedHash);

                // Top-left corner (16, 16) in locked Pre-3D mode MUST be pure LightAtelier backdrop (236, 233, 226, 255)!
                host1.Display.CopyFrontBufferSnapshot(out var lockedMode, out var lockedPixels);
                var tlOff = (16 * (int)lockedMode.StrideBytes) + (16 * 4);
                Assert.Equal(236, lockedPixels[tlOff + 0]);
                Assert.Equal(233, lockedPixels[tlOff + 1]);
                Assert.Equal(226, lockedPixels[tlOff + 2]);

                // [H-2 & M-6] While locked, Layer 1 shortcuts, pointer drag/wheel, TrigSetLiveCodeSrc, TrigRunLiveCode,
                // and empty Enter MUST all be blocked!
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
                host1.InjectKeyEvent(13u, 0u, isPressed: true); // Empty Enter
                _ = host1.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(0u, ReadRamU32(host1, 272)); // still un-enrolled
                Assert.Equal(0u, ReadRamU32(host1, 96));
                Assert.Equal(0u, ReadRamU32(host1, 100));
                Assert.Equal(lockedYaw, ReadRamF32(host1, 104));
                Assert.Equal(lockedY, ReadRamF32(host1, 108));
                Assert.Equal(lockedFov, ReadRamF32(host1, 112));
                Assert.Equal(49u, ReadRamU32(host1, 204)); // default live code source untouched!
                Assert.Equal(0u, ReadRamU32(host1, 200));  // run_count == 0

                // [H-3] Interactive First-Boot Enrollment with user-chosen passphrase -> generates real Ed25519 identity,
                // seals "HVLT" to Disk Block 4 with RFC 9106 Argon2id + ChaCha20-Poly1305, persists "HDSK"+"HGAL", unlocks!
                TypePassphraseAndSubmit(host1, userChosenPassphrase);
                Assert.Equal(1u, ReadRamU32(host1, 272)); // vault_enrolled == 1
                Assert.Equal(0u, ReadRamU32(host1, 8));   // vault_locked == 0
                Assert.Equal(0u, ReadRamU32(host1, 92));  // vault_blank_mode == 0
                Assert.True(ReadRamU32(host1, 88) >= 3u); // Visible 3:4 curved portrait compartments rendered!
                Assert.True(ReadRamU32(host1, 84) >= 20u);// Live UTC Clock HUD + NotoSans HVGF glyphs rendered!

                initialNodeId = ReadRamSlice(host1, 32, 32);
                Assert.Contains(initialNodeId, static b => b != 0);

                // ALL 256 passphrase RAM bytes + DMA passphrase slot MUST be strictly zeroized!
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadVaultDmaSlice(host1, 4096, 256), static b => Assert.Equal(0, b));

                var unlockedHash = host1.Display.ComputeFrontBufferSha256();
                Assert.NotEqual(lockedHash, unlockedHash);

                // Dynamic ResizeDisplay -> verify new mode!
                Assert.True(host1.ResizeDisplay(800, 450));
                _ = host1.StepFrameTick();
                Assert.Equal(800u, host1.Display.ActiveMode.Width);
                Assert.Equal(450u, host1.Display.ActiveMode.Height);

                // Middle-mouse drag yaw orbit + Y-pan!
                var yawBefore = ReadRamF32(host1, 104);
                var yBefore = ReadRamF32(host1, 108);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 400, 225, buttons: 4u);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerMove, 460, 265, buttons: 4u, dx: 60, dy: 40);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerUp, 460, 265, buttons: 0u);
                _ = host1.StepFrameTick();
                persistedYaw = ReadRamF32(host1, 104);
                persistedY = ReadRamF32(host1, 108);
                Assert.NotEqual(yawBefore, persistedYaw);
                Assert.NotEqual(yBefore, persistedY);

                // Mouse-wheel FOV zoom!
                var fovBefore = ReadRamF32(host1, 112);
                host1.InjectPointerEvent(NativeMachineHost.EventPointerWheel, 400, 225, wheelDeltaY: 120);
                _ = host1.StepFrameTick();
                persistedFov = ReadRamF32(host1, 112);
                Assert.True(persistedFov < fovBefore, $"Expected FOV zoom-in ({persistedFov} < {fovBefore}).");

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

                // Persist updated "HGAL" + "HDSK" checkpoint to .hdsk disk!
                host1.InjectHardwareSignal(TrigCheckpointSync);
                _ = host1.StepFrameTick();

                // Super+L immediate Vault Relock -> returns to Pre-3D blank space & zeroizes ALL secrets!
                host1.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                _ = host1.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(1u, ReadRamU32(host1, 92));
                Assert.Equal(0u, ReadRamU32(host1, 88));
                Assert.All(ReadRamSlice(host1, 288, 64), static b => Assert.Equal(0, b));     // Active Ed25519 keypair wiped!
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b));    // All 256 passphrase RAM bytes wiped!
                Assert.All(ReadVaultDmaSlice(host1, 4096, 4096), static b => Assert.Equal(0, b)); // Entire 4 KiB Vault DMA wiped!

                // Wrong passphrase MUST be rejected via live Argon2id + ChaCha20-Poly1305, set vault_auth_failed, and wipe ALL 256 passphrase bytes!
                TypePassphraseAndSubmit(host1, "wrong-passphrase-999");
                Assert.Equal(1u, ReadRamU32(host1, 8));
                Assert.Equal(1u, ReadRamU32(host1, 284)); // vault_auth_failed == 1
                Assert.True(ReadRamU32(host1, 12) >= 1u);
                Assert.All(ReadRamSlice(host1, 640, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadVaultDmaSlice(host1, 4096, 256), static b => Assert.Equal(0, b));

                // Typing + Backspace clears vault_auth_failed, deletes trailing byte, and clicking the amber Unlock button unlocks!
                foreach (var ch in userChosenPassphrase + "X")
                {
                    host1.InjectKeyEvent((uint)char.ToUpperInvariant(ch), ch, isPressed: true);
                }

                host1.InjectKeyEvent(8u, 0u, isPressed: true); // Backspace removes trailing 'X'
                _ = host1.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host1, 284)); // vault_auth_failed cleared on typing/backspace
                Assert.Equal((uint)userChosenPassphrase.Length, ReadRamU32(host1, 120));
                Assert.Equal(0, ReadRamSlice(host1, 640 + userChosenPassphrase.Length, 1)[0]);

                // Click inside the centered amber Unlock button on 800x450 viewport (card 420x236 at cx=190, cy=107 -> btn y=249..287).
                host1.InjectPointerEvent(NativeMachineHost.EventPointerDown, 400, 265, buttons: 1u);
                _ = host1.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host1, 8));
                Assert.Equal(0u, ReadRamU32(host1, 284));
            }

            // --- SESSION 2: BRAND-NEW SILICON COLD REBOOT AGAINST THE SAME .hdsk FILE ---
            using var host2 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x9999_8888_7777_6666UL, // DIFFERENT entropy seed proves NodeId came from .hdsk!
                UtcClockSource: FixedClockSource,
                InitialWidth: 800,
                InitialHeight: 450));

            Assert.Equal(0UL, host2.Chip.GlobalStep);
            var reboot = host2.BootFromSignedImage(SharedImage.SignedHnbiBytes.Span, SharedImage.TrustAnchor);
            Assert.True(reboot.Succeeded, reboot.ErrorReason);

            Assert.Equal(2u, ReadRamU32(host2, 4));    // boot_mode == ColdReboot
            Assert.Equal(1u, ReadRamU32(host2, 272));  // vault_enrolled == 1
            Assert.Equal(2UL, ReadRamU64(host2, 16));  // boot_count == 2
            Assert.Equal(1u, ReadRamU32(host2, 8));    // strictly Locked on cold reboot!
            Assert.Equal(1u, ReadRamU32(host2, 92));   // Pre-3D blank space!
            Assert.Equal(initialNodeId, ReadRamSlice(host2, 32, 32));
            Assert.All(ReadRamSlice(host2, 288, 64), static b => Assert.Equal(0, b));

            // Unlock with the enrolled passphrase -> verify persisted 3D Gallery camera pose survived cold reboot!
            TypePassphraseAndSubmit(host2, userChosenPassphrase);
            Assert.Equal(0u, ReadRamU32(host2, 8));
            Assert.Equal(0u, ReadRamU32(host2, 92));
            Assert.Equal(persistedYaw, ReadRamF32(host2, 104), precision: 3);
            Assert.Equal(persistedY, ReadRamF32(host2, 108), precision: 3);
            Assert.Equal(persistedFov, ReadRamF32(host2, 112), precision: 3);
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

        // Interactively enroll both nodes so each has a real hardware Ed25519 identity keypair!
        TypePassphraseAndSubmit(alice, "alice-pass-r708");
        TypePassphraseAndSubmit(bob, "bob-pass-r708");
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

        Assert.Equal(133u, ReadRamU32(bob, 144));
        // replay_w2 (offset 4096 + 248) MUST be non-zero, proving bits 128..191 persisted across ticks!
        Assert.NotEqual(0UL, ReadRamU64(bob, 4096 + 248));

        // Replaying packet_seq=1 (delta = 133, inside replay_w2!) MUST be rejected fail-closed!
        rejectsBefore = ReadRamU32(bob, 280);
        switchBackend.InjectRawFrame(aliceHw, bobHw, 0x88F0, capturedActorSendFrame);
        _ = bob.StepFrameTick();
        Assert.Equal(133u, ReadRamU32(bob, 144));
        Assert.True(ReadRamU32(bob, 280) > rejectsBefore);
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

        // Enroll & unlock vault!
        TypePassphraseAndSubmit(host, "live-code-pass");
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
                TypePassphraseAndSubmit(hostA, "replay-pass-r708");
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
                TypePassphraseAndSubmit(hostB, "replay-pass-r708");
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

            TypePassphraseAndSubmit(host, "scaling-bench-pass");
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
