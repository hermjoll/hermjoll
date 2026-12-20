using System.Buffers.Binary;
using System.Text;
using Hermjoll.Native.BootImage;
using Hermjoll.NativeDesktop;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// On-chip end-to-end Pass-1 security &amp; crypto audit regression tests directly against the real
/// PQ-signed <c>"HNBI"</c> <c>os_runtime.vrd</c> boot image on <see cref="NativeMachineHost"/>:
/// fail-closed unprovisioned offline passphrase (no hardcoded secret!), 5-attempt lockout burn
/// surviving Cancel/Re-drag, single-use nonce non-replay, same-tick full-lock &amp; partial-lock
/// orthogonal <c>"HANT"</c> flush-before-wipe, and on-disk AAD <c>persona_id</c> tamper rejection.
/// </summary>
public sealed class R811AuditRegressionTests
{
    private const int TrigProvisionOfflineIntroHash = 7;

    private static readonly Lazy<BuiltNativeBootImage> CachedBootImage = new(() =>
        NativeOsBootImageBuilder.BuildSignedImage(signingKey: null, bootRollbackEpoch: 1));

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 12, 20, 30, 0, TimeSpan.Zero);

    private static Func<JulianDate> FixedClockSource => static () => JulianDate.FromDateTimeOffset(FixedUtcTimestamp);

    private static uint ReadRamU32(NativeMachineHost host, int offset)
    {
        Span<byte> buf = stackalloc byte[4];
        host.ReadRamBytes(offset, buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    private static byte[] ReadRamSlice(NativeMachineHost host, int offset, int length)
    {
        var buf = new byte[length];
        host.ReadRamBytes(offset, buf);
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
        host.InjectKeyEvent(13u, 0u, isPressed: true);
        _ = host.StepFrameTick();
        _ = host.StepFrameTick();
    }

    private static void CreatePersonaViaFlowB(NativeMachineHost host, string name, string passphrase)
    {
        TypeAscii(host, name);
        host.InjectKeyEvent(9u, 0u, isPressed: true);
        host.InjectKeyEvent(9u, 0u, isPressed: true);
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(9u, 0u, isPressed: true);
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(13u, 0u, isPressed: true);
        _ = host.StepFrameTick();
        _ = host.StepFrameTick();
    }

    private static (int X, int Y, int W, int H) ProjectOptionCSlot(int col, int row, int span, int w, int h)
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

    private static (int X, int Y) SurfacePx((int X, int Y, int W, int H) rect, double surfX, double surfY, double surfH = 244.0) =>
        (rect.X + (int)Math.Round((surfX / 390.0) * rect.W),
         rect.Y + (int)Math.Round((surfY / surfH) * rect.H));

    private static void ClickAt(NativeMachineHost h, (int X, int Y) pt)
    {
        h.InjectPointerEvent(NativeMachineHost.EventPointerDown, pt.X, pt.Y, buttons: 1u);
        h.InjectPointerEvent(NativeMachineHost.EventPointerUp, pt.X, pt.Y, buttons: 0u);
        _ = h.StepFrameTick();
    }

    private static void DragBetween(NativeMachineHost h, (int X, int Y) from, (int X, int Y) to)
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

    [Fact]
    public void R8_11_OsRuntime_OfflinePassFailClosed_PersistBeforePartialAndFullLock_And_HantAadTamperRejection_OnChip()
    {
        const int vpW = 1920;
        const int vpH = 1080;
        const string gordonPass = "GordonAudit!11";
        const string researchPass = "ResearchAudit!11";
        const string frankPass = "FrankAudit!11";
        var diskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r811-audit-{Guid.NewGuid():N}.hdsk");

        var image = CachedBootImage.Value;
        var sysRect = ProjectOptionCSlot(-1, 0, 1, vpW, vpH);
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var docRect = ProjectOptionCSlot(0, 0, 2, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        var cardW = Math.Clamp(vpW - 120, 620, 740);
        var cardH = Math.Clamp(vpH - 120, 390, 440);
        var cardX = (vpW - cardW) / 2;
        var cardY = (vpH - cardH) / 2;
        var railX = cardX + 20;
        var railW = 216;
        var newPersonaBtn = (railX + (railW / 2), cardY + cardH - 36);
        var row0 = (railX + (railW / 2), cardY + 94);
        var row1 = (railX + (railW / 2), cardY + 138);

        try
        {
            // 1. Fresh boot on 8x8 BSP: enroll Gordon (0), Research (1), Frank (2).
            using (var host1 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0811_AD17_0000_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                var b1 = host1.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
                Assert.True(b1.Succeeded, b1.ErrorReason);
                CreatePersonaViaFlowB(host1, "Gordon", gordonPass);
                Assert.Equal(0u, ReadRamU32(host1, 8));

                host1.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                _ = host1.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host1, 8));

                // Provisioning offline intro commitment while LOCKED MUST be strictly ignored!
                var lockedNonce = Encoding.ASCII.GetBytes("locked-probe-99");
                host1.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: lockedNonce);
                _ = host1.StepFrameTick();
                Assert.All(ReadRamSlice(host1, 25184, 32), static b => Assert.Equal(0, b));

                ClickAt(host1, newPersonaBtn);
                CreatePersonaViaFlowB(host1, "Research", researchPass);
                Assert.Equal(0u, ReadRamU32(host1, 8));

                host1.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                _ = host1.StepFrameTick();
                ClickAt(host1, newPersonaBtn);
                CreatePersonaViaFlowB(host1, "Frank", frankPass);
                Assert.Equal(0u, ReadRamU32(host1, 8));
                Assert.Equal(3u, ReadRamU32(host1, 352));
            }

            // 2. Cold reboot: unlock Gordon -> test fail-closed unprovisioned offline passphrase,
            //    5-attempt lockout burn + Cancel/Re-drag persistence, single-use redemption + non-replay,
            //    partial-lock persist-before-wipe, and same-tick edit + Super+L persist-before-wipe!
            using (var host = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0811_AD17_0000_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                var b2 = host.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
                Assert.True(b2.Succeeded, b2.ErrorReason);
                ClickAt(host, row0); // Gordon (slot 0)
                TypePassphraseAndSubmit(host, gordonPass);
                Assert.Equal(0u, ReadRamU32(host, 8));

                // Directory -> Personas ascending sort: row 0 = Frank (slot 2), row 1 = Gordon (slot 0), row 2 = Research (slot 1)!
                // Drag Research (row 2: y = 102 + 2*26 + 12 = 166) onto Contacts -> opens Notification Drawer!
                DragBetween(host, SurfacePx(dirRect, 120.0, 166.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
                Assert.Equal(1u, ReadRamU32(host, 21592));
                Assert.Equal(1u, ReadRamU32(host, 24832 + 56)); // target item_idx == 1 (Research)

                // Click [Offline Passphrase] -> opens inline drawer; expected hash MUST remain all-zero (no hardcoded fallback!)
                ClickAt(host, SurfacePx(contactsRect, 195.0, 500.0, 520.0));
                Assert.Equal(1u, ReadRamU32(host, 24832 + 48));
                Assert.All(ReadRamSlice(host, 25184, 32), static b => Assert.Equal(0, b));

                // Attempt #1 with former hardcoded "amber-mesh-42" MUST FAIL CLOSED and wipe RamOfflinePassOff!
                ClickAt(host, SurfacePx(contactsRect, 150.0, 420.0, 520.0));
                TypeAscii(host, "amber-mesh-42");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                _ = host.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host, 24832 + 48)); // Still open (refused!)
                Assert.Equal(1u, ReadRamU32(host, 24832 + 76)); // attempts == 1
                Assert.All(ReadRamSlice(host, 25120, 64), static b => Assert.Equal(0, b));

                // Provision a real commitment for Research, then burn attempts #2..#5 with wrong passphrases!
                var realNonce = Encoding.ASCII.GetBytes("oob-vouch-9876");
                host.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: realNonce);
                _ = host.StepFrameTick();
                Assert.Contains(ReadRamSlice(host, 25184, 32), static b => b != 0);

                for (var attempt = 2; attempt <= 5; attempt++)
                {
                    TypeAscii(host, $"wrong-try-{attempt}");
                    host.InjectKeyEvent(13u, 0u, isPressed: true);
                    _ = host.StepFrameTick();
                    Assert.All(ReadRamSlice(host, 25120, 64), static b => Assert.Equal(0, b));
                }

                Assert.Equal(1u, ReadRamU32(host, 24832 + 80)); // burned == 1!
                Assert.Equal(3u, ReadRamU32(host, 24832 + 88)); // OfflineErrBurned (3)!
                Assert.NotEqual(0u, ReadRamU32(host, 25312) & (1u << 1)); // target bit 1 burned!
                Assert.All(ReadRamSlice(host, 25184, 32), static b => Assert.Equal(0, b)); // Expected hash wiped on burn!

                // Cancel -> Re-drag Research -> Re-open Offline Passphrase -> re-provision WITHOUT clearing target burn ->
                // 6th attempt EVEN WITH matching realNonce MUST FAIL CLOSED!
                ClickAt(host, SurfacePx(contactsRect, 300.0, 450.0, 520.0)); // Cancel
                Assert.Equal(0u, ReadRamU32(host, 24832 + 48));
                DragBetween(host, SurfacePx(dirRect, 120.0, 166.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
                ClickAt(host, SurfacePx(contactsRect, 195.0, 500.0, 520.0)); // Re-open drawer
                Assert.Equal(1u, ReadRamU32(host, 24832 + 80)); // STILL burned!
                host.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: realNonce);
                _ = host.StepFrameTick();
                ClickAt(host, SurfacePx(contactsRect, 150.0, 420.0, 520.0));
                TypeAscii(host, "oob-vouch-9876");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                _ = host.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host, 24832 + 80)); // STILL burned!
                Assert.Equal(3u, ReadRamU32(host, 24832 + 88)); // OfflineErrBurned!

                // Provision fresh single-use nonce explicitly clearing Research's burn bit (u64Arg = (1 + 1) << 8 = 0x0200) -> succeeds once!
                var freshNonce = Encoding.ASCII.GetBytes("fresh-one-time-77");
                host.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0x0200UL, auxPayload: freshNonce);
                _ = host.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host, 24832 + 80)); // Fresh commitment unburned!
                TypeAscii(host, "fresh-one-time-77");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                _ = host.StepFrameTick();
                Assert.Equal(0u, ReadRamU32(host, 24832 + 48)); // Succeeded & closed!
                Assert.Equal(5u, ReadRamU32(host, 24832 + 92)); // IntroResOfflineSucceeded!
                Assert.All(ReadRamSlice(host, 25184, 32), static b => Assert.Equal(0, b)); // Single-use commitment wiped!

                // Replay attack against Frank (row 0 in Directory: y=114) using the same consumed freshNonce MUST FAIL CLOSED!
                DragBetween(host, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
                ClickAt(host, SurfacePx(contactsRect, 195.0, 500.0, 520.0));
                ClickAt(host, SurfacePx(contactsRect, 150.0, 420.0, 520.0));
                TypeAscii(host, "fresh-one-time-77");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                _ = host.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host, 24832 + 48)); // Replay strictly rejected!
                ClickAt(host, SurfacePx(contactsRect, 300.0, 450.0, 520.0)); // Cancel

                // 3. Partial-lock orthogonal flush-before-wipe:
                //    Add Research (row 2: y=166) to System via Argon2id -> select Research as active creation Persona ->
                //    open Doc p.0 annotation -> type "ResPartialLock" AND click Research's [Lock] button in the SAME tick!
                DragBetween(host, SurfacePx(dirRect, 120.0, 166.0, 244.0), SurfacePx(sysRect, 195.0, 120.0, 244.0));
                TypeAscii(host, researchPass);
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                _ = host.StepFrameTick(); // U3 Tick N
                _ = host.StepFrameTick(); // U3 Tick N+1
                Assert.Equal(2u, ReadRamU32(host, 16392)); // 2 active Personas (Gordon + Research)

                ClickAt(host, SurfacePx(sysRect, 80.0, 108.0, 244.0)); // Select Research (slot 1) as default creation Persona
                Assert.Equal(1u, ReadRamU32(host, 16396));
                ClickAt(host, SurfacePx(docRect, 20.0, 82.0, 520.0)); // Open Overview p.0 annotation for Research
                Assert.Equal(1u, ReadRamU32(host, 30208 + 16)); // owner_slot == 1 (Research)

                // SAME TICK: type "ResPartialLock" + click [Lock] on Research (row 1: x=345, y=108)!
                var lockResPt = SurfacePx(sysRect, 345.0, 108.0, 244.0);
                TypeAscii(host, "ResPartialLock");
                host.InjectPointerEvent(NativeMachineHost.EventPointerDown, lockResPt.X, lockResPt.Y, buttons: 1u);
                host.InjectPointerEvent(NativeMachineHost.EventPointerUp, lockResPt.X, lockResPt.Y, buttons: 0u);
                _ = host.StepFrameTick();

                Assert.Equal(0u, ReadRamU32(host, 8)); // Gordon stays unlocked!
                Assert.Equal(1u, ReadRamU32(host, 16392)); // Only Gordon active!
                Assert.All(ReadRamSlice(host, 16960, 64), static b => Assert.Equal(0, b)); // Research key wiped!
                Assert.DoesNotContain("ResPartialLock", Encoding.ASCII.GetString(ReadRamSlice(host, 30464, 24 * 160)), StringComparison.Ordinal);

                // 4. Full-lock (Super+L) same-tick edit flush-before-wipe for Gordon (slot 0):
                ClickAt(host, SurfacePx(docRect, 20.0, 126.0, 520.0)); // Open Overview p.1 annotation for Gordon
                Assert.Equal(0u, ReadRamU32(host, 30208 + 16)); // owner_slot == 0 (Gordon)
                TypeAscii(host, "GorSameTickLock");
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L in the EXACT SAME TICK!
                _ = host.StepFrameTick();
                Assert.Equal(1u, ReadRamU32(host, 8)); // Strictly locked!
                Assert.All(ReadRamSlice(host, 16384, 24576), static b => Assert.Equal(0, b)); // Full 24 KiB wiped!
            }

            // 3. Cold reboot: verify BOTH Research's partial-lock note AND Gordon's same-tick Super+L note survived!
            using (var host3 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0811_AD17_0000_0003UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                var b3 = host3.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
                Assert.True(b3.Succeeded, b3.ErrorReason);
                ClickAt(host3, row1); // Research (slot 1)
                TypePassphraseAndSubmit(host3, researchPass);
                Assert.Equal(0u, ReadRamU32(host3, 8));
                var resNotes = Encoding.ASCII.GetString(ReadRamSlice(host3, 30464, 24 * 160));
                Assert.Contains("ResPartialLock", resNotes, StringComparison.Ordinal);
                Assert.DoesNotContain("GorSameTickLock", resNotes, StringComparison.Ordinal);

                host3.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                _ = host3.StepFrameTick();
                ClickAt(host3, row0); // Gordon (slot 0)
                TypePassphraseAndSubmit(host3, gordonPass);
                Assert.Equal(0u, ReadRamU32(host3, 8));
                var gorNotes = Encoding.ASCII.GetString(ReadRamSlice(host3, 30464, 24 * 160));
                Assert.Contains("GorSameTickLock", gorNotes, StringComparison.Ordinal);
                Assert.DoesNotContain("ResPartialLock", gorNotes, StringComparison.Ordinal);
            }

            // 4. Direct on-disk AAD header persona_id tamper on LBA = 18 (Gordon's HANT block):
            //    Flip byte +32 (persona_id_w0) on disk -> cold reboot -> LoadPersonaHantFromDisk MUST fail closed,
            //    increment hant_reject_count (30208 + 76) to 1, and load ZERO tampered notes!
            using (var fs = new FileStream(diskPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                const long lba18ByteOffset = 18L * 4096L;
                fs.Position = lba18ByteOffset + 32L;
                var orig = fs.ReadByte();
                Assert.True(orig >= 0);
                fs.Position = lba18ByteOffset + 32L;
                fs.WriteByte((byte)(orig ^ 0xFF));
                fs.Flush(flushToDisk: true);
            }

            using (var host4 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0811_AD17_0000_0004UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                var b4 = host4.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
                Assert.True(b4.Succeeded, b4.ErrorReason);
                ClickAt(host4, row0); // Gordon (slot 0)
                TypePassphraseAndSubmit(host4, gordonPass);
                Assert.Equal(0u, ReadRamU32(host4, 8));

                Assert.Equal(1u, ReadRamU32(host4, 30208 + 76)); // hant_reject_count == 1!
                Assert.Equal(0u, ReadRamU32(host4, 30208 + 72)); // hant_load_count == 0!
                var tamperedNotes = Encoding.ASCII.GetString(ReadRamSlice(host4, 30464, 24 * 160));
                Assert.DoesNotContain("GorSameTickLock", tamperedNotes, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (File.Exists(diskPath))
            {
                File.Delete(diskPath);
            }
        }
    }
}
