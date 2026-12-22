using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Hermjoll.NativeDesktop;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack on-chip acceptance verification for Ring <c>R8-12</c> (<c>SPEC-UX-INITIAL-GALLERY</c> §6):
/// <list type="bullet">
///   <item><b>Gate 13:</b> Complete Option C 4-compartment interactive workflow on <c>16×16</c> (<c>1920×1080</c> + <c>1280×720</c>)
///     covering <c>Documentation</c> (new-tab / Shift+Click / drag-link spawn / 4-step <c>TransientOverlayCap</c> Guided Tour +
///     <c>CapabilityAttenuationCard</c> suppression), <c>Contacts</c> (<c>#tag</c> filter &amp; message-tree narrowing, inline tag CRUD,
///     thread collapse/expand, <c>From: Gordon</c> compose, <c>Unintroduced</c> empty-slot spawn + <c>Offline Passphrase</c> in-place
///     transition, Mesh-drop <c>CapabilityAttenuationCard</c>), and universal private <c>Annotations</c> across all 4 target classes
///     (<c>Directory</c>, <c>Documentation</c>, <c>Contacts</c>, <c>Messages</c>) with <c>[Pin]</c>, <c>[Share Cap]</c>,
///     AEAD <c>"HANT"</c> cold-reboot persistence, ciphertext-only <c>LBA = 18</c>, and cross-Persona isolation.</item>
///   <item><b>Gate 14:</b> Live 2-instance real loopback <c>UdpEncapBackend</c> mesh discovery (<c>Alice</c> + <c>Bob</c>),
///     autonomous <c>HDP2</c> -&gt; PQ-FLIP <c>StateEstablished</c> -&gt; <c>Directory -&gt; Personas (Scope: Mesh)</c>,
///     non-focus-stealing Notification Drawer + single-use <c>Offline Passphrase</c> introduction (with fail-closed wrong-pass &amp;
///     replay controls), and encrypted PQ-FLIP <c>ActorSend</c> messaging (<c>flip_msgs_rx &gt;= 1</c>) received on Machine B.</item>
/// </list>
/// </summary>
[Collection("NativeLoopbackUdp")]
public sealed class R812InitialGalleryAcceptanceTests
{
    private const byte AppKindSystem = 10;
    private const byte AppKindDirectory = 11;
    private const byte AppKindDocumentation = 12;
    private const byte AppKindContactsV2 = 13;
    private const byte AppKindAnnotation = 14;

    private const int TrigProvisionOfflineIntroHash = 7;

    private const int RamHgalOff = 1024;
    private const int RamTransientUxOff = 960;
    private const int RamDirUiOff = 17664;
    private const int RamSpawnMetaOff = 20480;
    private const int RamDocUiOff = 24576;
    private const int RamContactsUiOff = 24832;
    private const int RamOfflinePassOff = 25120;
    private const int RamOfflineExpectedHashOff = 25184;
    private const int RamOfflineTargetNameOff = 25216;
    private const int RamContactsTableOff = 25344;
    private const int RamMessagesOff = 27648;
    private const int RamAnnotUiOff = 30208;
    private const int RamAnnotStoreOff = 30464;

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);

    private static Func<JulianDate> FixedClockSource => static () => JulianDate.FromDateTimeOffset(FixedUtcTimestamp);

    private readonly record struct HgalCompartmentSlot(
        ulong CompId,
        uint GalleryId,
        uint PersonaId,
        int Col,
        int Row,
        byte AppKind,
        int RowSpan);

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

    private static string ReadAsciiString(NativeMachineHost host, int offset, int length)
    {
        if (length <= 0)
        {
            return string.Empty;
        }

        return Encoding.ASCII.GetString(ReadRamSlice(host, offset, length));
    }

    private static string ReadRosterString(NativeMachineHost host, int rosterBaseOffset, int slot, int strOffset, int lenOffset)
    {
        var entryOff = rosterBaseOffset + (slot * 320);
        var len = (int)Math.Min(ReadRamU32(host, entryOff + lenOffset), 32u);
        return ReadAsciiString(host, entryOff + strOffset, len);
    }

    private static HgalCompartmentSlot[] ReadHgalSlots(NativeMachineHost host)
    {
        var hgalLen = (int)ReadRamU32(host, 76);
        Assert.InRange(hgalLen, 48, 2048);
        var hgal = ReadRamSlice(host, RamHgalOff, hgalLen);
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(hgal.AsSpan(0, 4));
        var version = BinaryPrimitives.ReadUInt16LittleEndian(hgal.AsSpan(4, 2));
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(hgal.AsSpan(40, 4));
        Assert.Equal(0x4C41_4748u, magic); // "HGAL"
        Assert.Equal((ushort)2, version);
        Assert.InRange(count, 1, 16);

        var slots = new HgalCompartmentSlot[count];
        for (var i = 0; i < count; i++)
        {
            var off = 48 + (i * 36);
            slots[i] = new HgalCompartmentSlot(
                CompId: BinaryPrimitives.ReadUInt64LittleEndian(hgal.AsSpan(off + 0, 8)),
                GalleryId: BinaryPrimitives.ReadUInt32LittleEndian(hgal.AsSpan(off + 8, 4)),
                PersonaId: BinaryPrimitives.ReadUInt32LittleEndian(hgal.AsSpan(off + 12, 4)),
                Col: BinaryPrimitives.ReadInt32LittleEndian(hgal.AsSpan(off + 16, 4)),
                Row: BinaryPrimitives.ReadInt32LittleEndian(hgal.AsSpan(off + 20, 4)),
                AppKind: hgal[off + 24],
                RowSpan: hgal[off + 27]);
        }

        return slots;
    }

    private static void AssertZeroPairwiseOverlap(HgalCompartmentSlot[] slots)
    {
        for (var i = 0; i < slots.Length; i++)
        {
            for (var j = i + 1; j < slots.Length; j++)
            {
                if (slots[i].GalleryId == slots[j].GalleryId && slots[i].Col == slots[j].Col)
                {
                    var aStart = slots[i].Row;
                    var aEnd = slots[i].Row + slots[i].RowSpan;
                    var bStart = slots[j].Row;
                    var bEnd = slots[j].Row + slots[j].RowSpan;
                    var overlaps = aStart < bEnd && bStart < aEnd;
                    Assert.False(
                        overlaps,
                        $"Compartments {slots[i].CompId} ({slots[i].Col},{aStart}..{aEnd}) and {slots[j].CompId} ({slots[j].Col},{bStart}..{bEnd}) overlap!");
                }
            }
        }
    }

    private static int CountDistinctFrontBufferRedLevels(NativeMachineHost host)
    {
        host.Display.CopyFrontBufferSnapshot(out _, out var pixels);
        var levels = new HashSet<byte>();
        for (var i = 0; i < pixels.Length; i += 16)
        {
            levels.Add(pixels[i]);
        }

        return levels.Count;
    }

    private static (int X, int Y, int W, int H) ProjectOptionCSlot(int relCol, int row, int span, int w, int h)
    {
        const double radius = 5.0;
        const double slotPitchDeg = 16.0;
        const double slotWidth = 1.222;
        const double slotHeight = 1.62;
        const double halfRowH = 0.76;
        const double halfRowGap = 0.10;
        const double halfRowPitch = 0.86;
        const double fovDeg = 48.0;

        var relRad = (relCol * slotPitchDeg) * (Math.PI / 180.0);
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

    private static (int Row0X, int Row0Y, int Row1X, int Row1Y, int NewBtnX, int NewBtnY) ComputeFlowBLeftRail(int vpW, int vpH)
    {
        var cw = Math.Clamp((vpW * 88) / 100, 320, 720);
        var ch = Math.Clamp((vpH * 82) / 100, 240, 410);
        var cx = (vpW - cw) / 2;
        var cy = (vpH - ch) / 2;
        var railW = (cw * 38) / 100;
        var lx = cx + 12;
        var lw = railW - 24;
        var compact = ch < 350;
        var listY = compact ? cy + 56 : cy + 66;
        var rowH = compact ? 30 : 38;
        var rowStep = compact ? 34 : 42;
        var newH = compact ? 28 : 32;
        var newY = (cy + ch) - (newH + (compact ? 10 : 12));
        var midX = lx + (lw / 2);
        return (midX, listY + (rowH / 2), midX, listY + rowStep + (rowH / 2), midX, newY + (newH / 2));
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
        Assert.True(host.StepFrameTick() > 0UL);
        Assert.True(host.StepFrameTick() > 0UL);
    }

    private static void CreatePersonaViaFlowB(NativeMachineHost host, string name, string passphrase)
    {
        TypeAscii(host, name);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Domain
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Passphrase
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(9u, 0u, isPressed: true); // Tab -> Confirm
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
        Assert.True(host.StepFrameTick() > 0UL); // U3 Tick N
        Assert.True(host.StepFrameTick() > 0UL); // U3 Tick N+1
    }

    private static void InjectClick(NativeMachineHost host, (int X, int Y) pt)
    {
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, pt.X, pt.Y, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, pt.X, pt.Y, buttons: 0u);
    }

    private static void ClickAt(NativeMachineHost host, (int X, int Y) pt)
    {
        InjectClick(host, pt);
        Assert.True(host.StepFrameTick() > 0UL, $"Frame render failed after click at ({pt.X}, {pt.Y}).");
    }

    private static void DragBetween(NativeMachineHost host, (int X, int Y) from, (int X, int Y) to)
    {
        var midX = (from.X + to.X) / 2;
        var midY = (from.Y + to.Y) / 2;
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, from.X, from.Y, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerMove, midX, midY, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerMove, to.X, to.Y, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, to.X, to.Y, buttons: 0u);
        Assert.True(host.StepFrameTick() > 0UL);
    }

    private static List<(uint OwnerSlot, byte AnchorKind, ulong AnchorId, byte IsShared, string Text)> ReadLiveAnnotations(NativeMachineHost host)
    {
        var list = new List<(uint, byte, ulong, byte, string)>();
        for (var i = 0; i < 24; i++)
        {
            var off = RamAnnotStoreOff + (i * 160);
            var hdr = ReadRamSlice(host, off, 16);
            if (hdr[0] == 0)
            {
                continue;
            }

            var owner = (uint)hdr[1];
            var kind = hdr[2];
            var isShared = hdr[3];
            var textLen = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4)), 128u);
            var anchorId = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(8, 8));
            var text = ReadAsciiString(host, off + 32, textLen);
            list.Add((owner, kind, anchorId, isShared, text));
        }

        return list;
    }

    private static List<(uint MsgId, uint ContactId, uint OwnerSlot, uint Direction, uint FromSlot, string Body, string Sender)> ReadLiveMessages(NativeMachineHost host)
    {
        var list = new List<(uint, uint, uint, uint, uint, string, string)>();
        for (var i = 0; i < 16; i++)
        {
            var off = RamMessagesOff + (i * 160);
            if (ReadRamU32(host, off) == 0u)
            {
                continue;
            }

            var mid = ReadRamU32(host, off + 4);
            var cid = ReadRamU32(host, off + 12);
            var owner = ReadRamU32(host, off + 16);
            var dir = ReadRamU32(host, off + 24);
            var fromSlot = ReadRamU32(host, off + 28);
            var bodyLen = (int)Math.Min(ReadRamU32(host, off + 36), 96u);
            var senderLen = (int)Math.Min(ReadRamU32(host, off + 136), 20u);
            list.Add((mid, cid, owner, dir, fromSlot, ReadAsciiString(host, off + 40, bodyLen), ReadAsciiString(host, off + 140, senderLen)));
        }

        return list;
    }

    // =========================================================================
    // GATE 13: Full End-to-End Option C 4-Compartment Interactive Workflow
    //          (Documentation + Contacts + Universal Private Annotations +
    //           AEAD "HANT" Cold-Reboot & Cross-Persona Isolation on 16x16)
    // =========================================================================
    [Fact]
    public void R8_12_Gate13_InitialGallery_DocsContactsAnnotations_ColdRebootIsolation_On16x16Chip()
    {
        const int vpW = 1920;
        const int vpH = 1080;
        const string gordonPass = "GordonR812!13";
        const string researchPass = "ResearchR812!13";
        var diskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r812-g13-{Guid.NewGuid():N}.hdsk");
        var image = NativeOsAcceptanceTests.SharedImage;

        var sysRect = ProjectOptionCSlot(-1, 0, 1, vpW, vpH);
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var docRect = ProjectOptionCSlot(0, 0, 2, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
        var rail = ComputeFlowBLeftRail(vpW, vpH);

        // Centered Layer-2 CapabilityAttenuationCard (360x240)
        const int attX = (vpW - 360) / 2;
        const int attY = (vpH - 240) / 2;
        var attCommentPill = (attX + 179, attY + 134);
        var attGrantBtn = (attX + 118, attY + 200);
        var attCancelBtn = (attX + 283, attY + 200);

        // Centered Layer-2 Guided Tour Card (440x84, bottom-centered y = vpH - 84 - 24)
        const int tourX = (vpW - 440) / 2;
        const int tourY = vpH - 84 - 24;
        var tourNextBtn = (tourX + 440 - 150 + 34, tourY + 84 - 30 + 11);

        try
        {
            // --- SESSION 1: FRESH 16x16 BOOT ON BLANK .hdsk (1920x1080 + 1280x720) ---
            using (var host = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0812_0013_1616_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                Assert.Equal(256, host.Chip.TileCount);
                var boot = host.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
                Assert.True(boot.Succeeded, boot.ErrorReason);

                // Enroll Gordon (Admin, slot 0) and verify exact Option C 4-compartment default layout!
                CreatePersonaViaFlowB(host, "Gordon", gordonPass);
                Assert.Equal(0u, ReadRamU32(host, 8));   // Unlocked
                Assert.Equal(1u, ReadRamU32(host, 376)); // MachineAdminCapSet
                Assert.Equal(4u, ReadRamU32(host, 88));  // 4 rendered compartment cards
                Assert.Equal(3u, ReadRamU32(host, 116)); // Documentation focused
                Assert.True(ReadRamU32(host, 80) > 0u);  // Zero H3DC error (commands_emitted > 0)
                Assert.True(ReadRamU32(host, 84) > 200u);

                var initialSlots = ReadHgalSlots(host);
                Assert.Equal(4, initialSlots.Length);
                AssertZeroPairwiseOverlap(initialSlots);
                Assert.Contains(initialSlots, static s => s is { CompId: 1, AppKind: AppKindSystem, Col: -1, Row: 0, RowSpan: 1 });
                Assert.Contains(initialSlots, static s => s is { CompId: 2, AppKind: AppKindDirectory, Col: -1, Row: 1, RowSpan: 1 });
                Assert.Contains(initialSlots, static s => s is { CompId: 3, AppKind: AppKindDocumentation, Col: 0, Row: 0, RowSpan: 2 });
                Assert.Contains(initialSlots, static s => s is { CompId: 4, AppKind: AppKindContactsV2, Col: 1, Row: 0, RowSpan: 2 });

                // Smooth bilinear anti-aliased HSDF pixels at BOTH 1920x1080 and 1280x720 with zero H3DC errors!
                Assert.True(CountDistinctFrontBufferRedLevels(host) >= 40, "Expected smooth anti-aliased HSDF pixels at 1920x1080.");
                Assert.True(host.ResizeDisplay(1280, 720));
                Assert.True(host.StepFrameTick() > 0UL, "Zero H3DC error required at 1280x720.");
                Assert.True(CountDistinctFrontBufferRedLevels(host) >= 40, "Expected smooth anti-aliased HSDF pixels at 1280x720.");
                Assert.True(host.ResizeDisplay(vpW, vpH));
                Assert.True(host.StepFrameTick() > 0UL);

                // Enroll Research (slot 1, Standard), Alice (slot 2), Bob (slot 3), then unlock Gordon (slot 0)!
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Research", researchPass);
                Assert.Equal(2u, ReadRamU32(host, 352));
                Assert.Equal(0u, ReadRamU32(host, 376)); // Standard (non-admin)

                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Alice", "AliceR812!13");
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Bob", "BobR812!13");
                Assert.Equal(4u, ReadRamU32(host, 352));

                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.Row0X, rail.Row0Y)); // Select Gordon (slot 0)
                Assert.True(host.StepFrameTick() > 0UL);
                TypePassphraseAndSubmit(host, gordonPass);
                Assert.Equal(0u, ReadRamU32(host, 8));
                Assert.Equal(0u, ReadRamU32(host, 356)); // Active slot 0 (Gordon)

                // R8-16 clean boot: ZERO pre-seeded demo contacts & ZERO demo messages!
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 124));
                Assert.Empty(ReadLiveMessages(host));

                // Introduce Alice (Directory -> Personas row 0, cid=1) & Bob (row 1, cid=2) via live DnD + Offline Passphrase!
                void IntroduceDirRow(int dirRowIdx, string nonceText)
                {
                    var rowY = 114.0 + (dirRowIdx * 26.0);
                    DragBetween(host, SurfacePx(dirRect, 120.0, rowY, 244.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
                    ClickAt(host, SurfacePx(contactsRect, 195.0, 500.0, 520.0)); // [Offline Passphrase]
                    host.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: Encoding.ASCII.GetBytes(nonceText));
                    ClickAt(host, SurfacePx(contactsRect, 150.0, 420.0, 520.0)); // Focus offline input
                    TypeAscii(host, nonceText);
                    host.InjectKeyEvent(13u, 0u, isPressed: true);
                    Assert.True(host.StepFrameTick() > 0UL);
                    Assert.Equal(5u, ReadRamU32(host, RamContactsUiOff + 92)); // IntroResOfflineSucceeded
                }

                IntroduceDirRow(0, "g13-intro-alice"); // Alice -> cid=1, msg 1 ("Introduced Offline")
                IntroduceDirRow(1, "g13-intro-bob");   // Bob   -> cid=2, msg 2 ("Introduced Offline")
                // Add #core tag to Alice (row 0) so #tag filtering & message-tree narrowing run on live Contacts!
                InjectClick(host, SurfacePx(contactsRect, 322.0, 94.0, 520.0));
                TypeAscii(host, "core");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u, ReadRamU32(host, RamContactsTableOff + 80));
                // Select Alice (row 0, cid=1) so capability drop targets Alice!
                ClickAt(host, SurfacePx(contactsRect, 80.0, 100.0, 520.0));
                Assert.Equal(1u, ReadRamU32(host, RamContactsUiOff + 0));
                // Re-focus Documentation (comp_id=3) before Section 1!
                ClickAt(host, SurfacePx(docRect, 195.0, 80.0, 520.0));

                // =============================================================
                // 1. DOCUMENTATION END-TO-END (Tabs, Shift+Click, Drag-Spawn, Guided Tour + AttenuationCard Suppression)
                // =============================================================
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 0));  // tab_count == 1
                Assert.Equal(0u, ReadRamU32(host, RamDocUiOff + 4));  // active_tab == 0
                Assert.Equal(0u, ReadRamU32(host, RamDocUiOff + 28)); // tabs[0] == Overview (0)
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 20)); // has_transient_overlay_cap == 1

                // 1a. Click Technical Reference link #0 (Verdandi, page_id=1) -> opens NEW tab (1 -> 2)!
                ClickAt(host, SurfacePx(docRect, 100.0, 259.0, 520.0));
                Assert.Equal(2u, ReadRamU32(host, RamDocUiOff + 0));  // tab_count == 2!
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 4));  // active_tab == 1
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 32)); // tabs[1] == Verdandi (1)

                // 1b. Shift+Click Related Link #0 (Laeradr, page_id=2) on page 1 -> navigates IN-PLACE without adding 3rd tab!
                var relLink0Pt = SurfacePx(docRect, 100.0, 385.0, 520.0);
                host.InjectKeyEvent(16u, 0u, isPressed: true, modifiers: 1u); // Shift down
                host.InjectPointerEvent(NativeMachineHost.EventPointerDown, relLink0Pt.X, relLink0Pt.Y, buttons: 1u);
                host.InjectPointerEvent(NativeMachineHost.EventPointerUp, relLink0Pt.X, relLink0Pt.Y, buttons: 0u);
                host.InjectKeyEvent(16u, 0u, isPressed: false, modifiers: 0u); // Shift up
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(2u, ReadRamU32(host, RamDocUiOff + 0));  // STILL 2 tabs!
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 4));  // active_tab == 1
                Assert.Equal(2u, ReadRamU32(host, RamDocUiOff + 32)); // tabs[1] navigated in-place to Laeradr (2)!

                // 1c. Drag Documentation link (Related Link #1 -> Kernel, page_id=3) onto empty Gallery slot (+2, 0)!
                // Rotate camera right once (yaw = +16 deg) so Doc (col=0) is at relCol=-1 and empty slot (+2,0) is at relCol=+1!
                ClickAt(host, (vpW - 24, vpH / 2)); // HudRotateRight
                Assert.Equal(16.0f, ReadRamF32(host, 104), precision: 1);
                var docAtLeft = ProjectOptionCSlot(-1, 0, 2, vpW, vpH);
                var emptyAtRight = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
                DragBetween(
                    host,
                    SurfacePx(docAtLeft, 100.0, 413.0, 520.0), // Related Link #1 on page 2 -> Kernel (page_id=3)
                    (emptyAtRight.X + (emptyAtRight.W / 2), emptyAtRight.Y + (emptyAtRight.H / 2)));

                var slotsAfterDocSpawn = ReadHgalSlots(host);
                Assert.Equal(5, slotsAfterDocSpawn.Length);
                AssertZeroPairwiseOverlap(slotsAfterDocSpawn);
                var spawnedDoc = Assert.Single(slotsAfterDocSpawn, static s => s.CompId == 5);
                Assert.Equal(AppKindDocumentation, spawnedDoc.AppKind);
                Assert.Equal(2, spawnedDoc.Col);
                Assert.Equal(0, spawnedDoc.Row);
                Assert.Equal(6u, ReadRamU32(host, RamSpawnMetaOff + (4 * 64) + 0)); // SpawnMetaDocPage
                Assert.Equal(3u, ReadRamU32(host, RamSpawnMetaOff + (4 * 64) + 4)); // Initialized to Kernel (page_id=3)!

                // Rotate camera back to center (yaw = 0 deg)
                ClickAt(host, (24, vpH / 2)); // HudRotateLeft
                Assert.Equal(0.0f, ReadRamF32(host, 104), precision: 1);

                // 1d. Start Guided Tour (TransientOverlayCap), verify U2 zero focus steal, AND verify suppression under AttenuationCard!
                ClickAt(host, SurfacePx(docRect, 45.0, 15.0, 520.0));  // Switch back to Tab 0 (Overview)
                Assert.Equal(0u, ReadRamU32(host, RamDocUiOff + 4));
                ClickAt(host, SurfacePx(docRect, 286.0, 467.0, 520.0)); // [Start Guided Tour]
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 12));  // tour_active == 1
                Assert.Equal(0u, ReadRamU32(host, RamDocUiOff + 16));  // step 0 (1/4)

                // Focus System (comp_id=1) before advancing tour so U2 non-focus-steal is strictly verified!
                ClickAt(host, SurfacePx(sysRect, 40.0, 40.0, 244.0));
                Assert.Equal(1u, ReadRamU32(host, 116)); // focused_comp_id == 1 (System)
                ClickAt(host, tourNextBtn);              // Step 1/4 -> 2/4
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 16));
                Assert.Equal(1u, ReadRamU32(host, 116)); // Focus NEVER stolen!

                // Drag a Directory Mesh onto Contacts -> opens mandatory unspoofable CapabilityAttenuationCard!
                ClickAt(host, SurfacePx(dirRect, 155.0, 40.0, 244.0)); // Directory -> Meshes tab
                Assert.Equal(2u, ReadRamU32(host, RamDirUiOff + 0));
                DragBetween(host, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
                Assert.Equal(1u, ReadRamU32(host, RamTransientUxOff + 12)); // scene.attenuation_card_active persisted across ticks!
                Assert.Equal(1u, ReadRamU32(host, RamContactsUiOff + 96));  // AttenPendingCapDropContact

                // While AttenuationCard is open: Guided Tour overlay MUST be suppressed AND background clicks MUST be rejected!
                ClickAt(host, tourNextBtn);
                Assert.Equal(1u, ReadRamU32(host, RamDocUiOff + 16));       // Tour step DID NOT advance!
                Assert.Equal(1u, ReadRamU32(host, RamTransientUxOff + 12)); // AttenuationCard stays modal!
                ClickAt(host, SurfacePx(dirRect, 205.0, 40.0, 244.0));      // Background Directory -> Tools click rejected!
                Assert.Equal(2u, ReadRamU32(host, RamDirUiOff + 0));        // Still on Meshes tab!

                // Select Comment scope & click [Grant & Send] -> appends capability message and closes cleanly!
                ClickAt(host, attCommentPill);
                Assert.Equal(1u, ReadRamU32(host, RamContactsUiOff + 108)); // Scope = Comment
                ClickAt(host, attGrantBtn);
                Assert.Equal(0u, ReadRamU32(host, RamTransientUxOff + 12)); // AttenuationCard closed!
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 96));  // AttenPendingNone
                Assert.Contains(ReadLiveMessages(host), static m => m.Direction == 2u && m.Body.Contains("Cap Grant [Comment]", StringComparison.Ordinal));

                // Re-focus System (comp_id=1) and finish Guided Tour steps 2/4 -> 3/4 -> 4/4 -> Done with zero focus steal (U2)!
                ClickAt(host, SurfacePx(sysRect, 40.0, 40.0, 244.0));
                Assert.Equal(1u, ReadRamU32(host, 116));
                ClickAt(host, tourNextBtn); // 2/4 -> 3/4
                Assert.Equal(2u, ReadRamU32(host, RamDocUiOff + 16));
                Assert.Equal(1u, ReadRamU32(host, 116));
                ClickAt(host, tourNextBtn); // 3/4 -> 4/4
                Assert.Equal(3u, ReadRamU32(host, RamDocUiOff + 16));
                Assert.Equal(1u, ReadRamU32(host, 116));
                ClickAt(host, tourNextBtn); // 4/4 -> Done
                Assert.Equal(0u, ReadRamU32(host, RamDocUiOff + 12)); // tour_active == 0!
                Assert.Equal(0u, ReadRamU32(host, RamDocUiOff + 16));
                Assert.Equal(1u, ReadRamU32(host, 116)); // U2 strictly upheld across all 4 steps!

                // =============================================================
                // 2. CONTACTS END-TO-END (#tag Filter & Message-Tree Narrowing, Inline Tag CRUD,
                //    Thread Collapse/Expand, Compose From: Gordon, Unintroduced -> Offline Intro)
                // =============================================================
                // Unfiltered: row 0 = Alice intro (mid=1), row 1 = Bob intro (mid=2), row 2 = Alice Cap Grant (mid=3)
                // (each starts collapsed at height 25: y=240, 265, 290).
                ClickAt(host, SurfacePx(contactsRect, 150.0, 275.0, 520.0));
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 4)); // Bob's msg 2 selected when unfiltered!

                // Filter Contacts by #core -> narrows BOTH Contacts AND bottom message tree strictly to Alice (cid=1)!
                InjectClick(host, SurfacePx(contactsRect, 150.0, 47.0, 520.0)); // Focus Contacts search
                TypeAscii(host, "#core");
                InjectClick(host, SurfacePx(contactsRect, 80.0, 100.0, 520.0)); // Click row 0 (Alice) -> updates visible mask
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(5u, ReadRamU32(host, RamContactsUiOff + 16));
                Assert.Equal(1u << 1, ReadRamU32(host, RamContactsUiOff + 124)); // ONLY Alice visible!

                // Message row 1 selects Alice's Cap Grant (mid=3), NOT Bob's (mid=2)! Row 2 is empty (no hit)!
                ClickAt(host, SurfacePx(contactsRect, 150.0, 275.0, 520.0));
                Assert.Equal(3u, ReadRamU32(host, RamContactsUiOff + 4));
                ClickAt(host, SurfacePx(contactsRect, 150.0, 298.0, 520.0));
                Assert.Equal(3u, ReadRamU32(host, RamContactsUiOff + 4)); // Bob thread excluded!

                // Clear #core filter + inline #tag CRUD: [+] on Alice (row 0) -> type "vip" + Enter!
                InjectClick(host, SurfacePx(contactsRect, 366.0, 47.0, 520.0));
                InjectClick(host, SurfacePx(contactsRect, 322.0, 94.0, 520.0));
                TypeAscii(host, "vip");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 16));
                Assert.Equal(2u, ReadRamU32(host, RamContactsTableOff + 80)); // Alice now has 2 tags (#core, #vip)!
                Assert.Equal("vip", ReadAsciiString(host, RamContactsTableOff + 112, (int)ReadRamU32(host, RamContactsTableOff + 88)));

                InjectClick(host, SurfacePx(contactsRect, 150.0, 47.0, 520.0));
                TypeAscii(host, "#vip");
                InjectClick(host, SurfacePx(contactsRect, 80.0, 100.0, 520.0));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u << 1, ReadRamU32(host, RamContactsUiOff + 124)); // Filtered cleanly on #vip!

                InjectClick(host, SurfacePx(contactsRect, 366.0, 47.0, 520.0));  // Clear search
                InjectClick(host, SurfacePx(contactsRect, 250.0, 94.0, 520.0));  // Click Tag1 pill (#vip) -> remove!
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u, ReadRamU32(host, RamContactsTableOff + 80));    // Back to 1 tag (#core)!

                // Expand & collapse message row 0 (▸/▾ on Alice's root thread: starts collapsed==1 -> 0 -> 1)
                Assert.Equal(1u, ReadRamU32(host, RamMessagesOff + 20));
                ClickAt(host, SurfacePx(contactsRect, 20.0, 250.0, 520.0));
                Assert.Equal(0u, ReadRamU32(host, RamMessagesOff + 20)); // expanded == 0
                ClickAt(host, SurfacePx(contactsRect, 20.0, 250.0, 520.0));
                Assert.Equal(1u, ReadRamU32(host, RamMessagesOff + 20)); // collapsed == 1

                // Compose & send a live message using From: Gordon (let slide-up modal settle step 1 -> 2 -> 3 under U3!)
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 24)); // compose_from_slot == 0 (Gordon)
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0, 520.0));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(host.StepFrameTick() > 0UL);
                TypeAscii(host, "Hello from Gordon");
                InjectClick(host, SurfacePx(contactsRect, 352.0, 490.0, 520.0));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Contains(
                    ReadLiveMessages(host),
                    static m => m.Body == "Hello from Gordon" && m.Sender == "Gordon" && m.FromSlot == 0u);

                // Drag unintroduced Persona "Research" (Directory -> Personas row 3, y=192) -> Empty Gallery Slot (-2, 0)!
                InjectClick(host, SurfacePx(dirRect, 40.0, 40.0, 244.0)); // Directory -> Personas tab
                InjectClick(host, (24, vpH / 2)); // HudRotateLeft -> yaw = -16 deg (Directory at relCol=0, empty (-2,0) at relCol=-1)
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(-16.0f, ReadRamF32(host, 104), precision: 1);
                var dirCenter = ProjectOptionCSlot(0, 1, 1, vpW, vpH);
                var unintroRect = ProjectOptionCSlot(-1, 0, 2, vpW, vpH);
                DragBetween(
                    host,
                    SurfacePx(dirCenter, 120.0, 192.0, 244.0), // Research (row 3 alphabetically: Alice, Bob, Gordon, Research)
                    (unintroRect.X + (unintroRect.W / 2), unintroRect.Y + (unintroRect.H / 2)));

                var slotsAfterUnintro = ReadHgalSlots(host);
                Assert.Equal(6, slotsAfterUnintro.Length);
                AssertZeroPairwiseOverlap(slotsAfterUnintro);
                var unintroComp = Assert.Single(slotsAfterUnintro, static s => s.CompId == 6);
                Assert.Equal(AppKindContactsV2, unintroComp.AppKind);
                Assert.Equal(-2, unintroComp.Col);
                Assert.Equal(1u, ReadRamU32(host, RamSpawnMetaOff + (5 * 64) + 0)); // SpawnMetaContactsUnintroduced!

                // Negative control: BOTH pointer Compose/Send AND keyboard Enter MUST send 0 messages while Unintroduced!
                var msgIdBeforeBlocked = ReadRamU32(host, RamContactsUiOff + 44);
                InjectClick(host, SurfacePx(unintroRect, 200.0, 490.0, 520.0));
                TypeAscii(host, "BlockedUnintro");
                host.InjectKeyEvent(13u, 0u, isPressed: true); // Enter
                InjectClick(host, SurfacePx(unintroRect, 352.0, 490.0, 520.0));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(msgIdBeforeBlocked, ReadRamU32(host, RamContactsUiOff + 44)); // Strictly 0 messages sent!

                // Complete Offline Passphrase introduction in-place on the spawned Unintroduced compartment!
                ClickAt(host, SurfacePx(unintroRect, 195.0, 156.0, 520.0)); // [Complete Offline Passphrase]
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 48));  // offline_prompt_active == 2 (Unintroduced mode)
                host.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: Encoding.ASCII.GetBytes("gallery-intro-2026"));
                TypeAscii(host, "gallery-intro-2026");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 48));          // Closed cleanly!
                Assert.Equal(5u, ReadRamU32(host, RamContactsUiOff + 92));          // IntroResOfflineSucceeded!
                Assert.Equal(2u, ReadRamU32(host, RamSpawnMetaOff + (5 * 64) + 0)); // Transitioned in-place -> SpawnMetaContactsIntroduced!
                Assert.Equal(3u, ReadRamU32(host, RamSpawnMetaOff + (5 * 64) + 4)); // Filtered to Research (cid=3)!
                Assert.All(ReadRamSlice(host, RamOfflinePassOff, 64), static b => Assert.Equal(0, b));

                // Now messaging inside the newly introduced filtered Contacts compartment WORKS!
                ClickAt(host, SurfacePx(unintroRect, 200.0, 490.0, 520.0));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(host.StepFrameTick() > 0UL);
                TypeAscii(host, "Now introduced!");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                InjectClick(host, (vpW - 24, vpH / 2)); // HudRotateRight back to center (yaw = 0 deg)
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Contains(
                    ReadLiveMessages(host),
                    static m => m.Body == "Now introduced!" && m.ContactId == 3u && m.FromSlot == 0u);
                Assert.Equal(0.0f, ReadRamF32(host, 104), precision: 1);

                // =============================================================
                // 3. UNIVERSAL PRIVATE ANNOTATIONS ACROSS ALL 4 TARGET CLASSES
                //    + [Share Cap] AttenuationCard + [Pin] to Layer 1 + U1 Non-Shift
                // =============================================================
                var slotsBeforeAnnot = ReadHgalSlots(host);

                // (a) Directory object (Domains tab, row 0 Note column)
                InjectClick(host, SurfacePx(dirRect, 95.0, 40.0, 244.0));   // Domains tab
                InjectClick(host, SurfacePx(dirRect, 356.0, 114.0, 244.0)); // Row 0 Note glyph
                TypeAscii(host, "DirNote-Gordon");
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(ReadRamU32(host, 100) >= 1u);                   // Layer-2 sheet open
                Assert.Equal(0u, ReadRamU32(host, RamAnnotUiOff + 16));     // Owned by Gordon (slot 0)
                Assert.Equal(slotsBeforeAnnot, ReadHgalSlots(host));        // U1: Layer-1 neighbors NEVER shifted!

                // (b) Documentation paragraph (Overview p.0 left-gutter ○ -> ● 1) + [Share Cap] -> mandatory AttenuationCard!
                InjectClick(host, SurfacePx(docRect, 20.0, 82.0, 520.0));
                TypeAscii(host, "DocNote-Gordon");
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(ReadRamU32(host, 100) >= 1u);
                Assert.Equal(slotsBeforeAnnot, ReadHgalSlots(host));        // U1

                // Click [Share Cap] on Layer-2 Annotation Sheet (parent=3 -> sx=(1920*54)/100=1036, sy=(1080*19)/100=205, sw=320)
                const int docAnnotSx = (vpW * 54) / 100;
                const int docAnnotSy = (vpH * 19) / 100;
                ClickAt(host, (docAnnotSx + 320 - 63, docAnnotSy + 14)); // [Share Cap]
                Assert.Equal(1u, ReadRamU32(host, RamTransientUxOff + 12)); // Mandatory AttenuationCard opened!
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 96));  // AttenPendingShareAnnot
                Assert.Contains(ReadLiveAnnotations(host), static a => a.Text == "DocNote-Gordon" && a.IsShared == 0); // Never shares silently!
                ClickAt(host, attCancelBtn); // Cancel cleanly
                Assert.Equal(0u, ReadRamU32(host, RamTransientUxOff + 12));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 96));

                // (c) Contacts contact row (row 0 Note column) + [Pin] to permanent Layer-1 Gallery slot!
                InjectClick(host, SurfacePx(contactsRect, 356.0, 100.0, 520.0));
                TypeAscii(host, "CntNote-Gordon");
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(ReadRamU32(host, 100) >= 1u);
                Assert.Equal(slotsBeforeAnnot, ReadHgalSlots(host));        // U1

                // Click [Pin] on Layer-2 Annotation Sheet (parent=4 -> sx=(1920*36)/100=691, sy=(1080*28)/100=302, sw=320)
                const int cntAnnotSx = (vpW * 36) / 100;
                const int cntAnnotSy = (vpH * 28) / 100;
                ClickAt(host, (cntAnnotSx + 320 - 117, cntAnnotSy + 14)); // [Pin]
                var slotsAfterPin = ReadHgalSlots(host);
                Assert.Equal(7, slotsAfterPin.Length);
                AssertZeroPairwiseOverlap(slotsAfterPin);
                Assert.Contains(slotsAfterPin, static s => s.AppKind == AppKindAnnotation);

                // (d) Contacts message row (msg row 0 Note column) + Super+L same-tick flush-before-wipe!
                InjectClick(host, SurfacePx(contactsRect, 356.0, 254.0, 520.0));
                TypeAscii(host, "MsgNote-Gordon");
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(ReadRamU32(host, 100) >= 1u);
                Assert.Equal(slotsAfterPin, ReadHgalSlots(host));           // U1

                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L -> flushes dirty AEAD "HANT" BEFORE 24 KiB wipe!
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u, ReadRamU32(host, 8)); // Strictly locked!
                Assert.Equal(0u, ReadRamU32(host, RamTransientUxOff + 12)); // attenuation_card_active cleared!
                Assert.All(ReadRamSlice(host, RamTransientUxOff + 16, 48), static b => Assert.Equal(0, b)); // Stale transient sheet descriptors wiped!
                Assert.All(ReadRamSlice(host, 16384, 24576), static b => Assert.Equal(0, b)); // Full 24 KiB volatile wipe!
            }

            // =================================================================
            // 4. CIPHERTEXT-ONLY ON-DISK CHECK (LBA = 18 = Gordon's "HANT")
            // =================================================================
            var lba18 = new byte[4096];
            using (var fs = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Position = 18L * 4096L;
                fs.ReadExactly(lba18);
            }

            Assert.Equal(0x544E_4148u, BinaryPrimitives.ReadUInt32LittleEndian(lba18.AsSpan(0, 4))); // "HANT" header magic
            var lba18Text = Encoding.Latin1.GetString(lba18);
            Assert.DoesNotContain("DirNote-Gordon", lba18Text, StringComparison.Ordinal);
            Assert.DoesNotContain("DocNote-Gordon", lba18Text, StringComparison.Ordinal);
            Assert.DoesNotContain("CntNote-Gordon", lba18Text, StringComparison.Ordinal);
            Assert.DoesNotContain("MsgNote-Gordon", lba18Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Hello from Gordon", lba18Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Now introduced!", lba18Text, StringComparison.Ordinal);

            // =================================================================
            // 5. COLD REBOOT ON BRAND-NEW 16x16 SILICON: CROSS-PERSONA ISOLATION
            //    (Research sees ZERO Gordon data; Gordon recovers ALL 4 Annotations + Messages!)
            // =================================================================
            using var rebootHost = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0812_0013_1616_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));

            Assert.Equal(256, rebootHost.Chip.TileCount);
            var reboot = rebootHost.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
            Assert.True(reboot.Succeeded, reboot.ErrorReason);
            Assert.Equal(2u, ReadRamU32(rebootHost, 4)); // ColdReboot

            // Unlock Research (slot 1): MUST see ZERO of Gordon's private annotations or messages!
            ClickAt(rebootHost, (rail.Row1X, rail.Row1Y));
            TypePassphraseAndSubmit(rebootHost, researchPass);
            Assert.Equal(0u, ReadRamU32(rebootHost, 8));
            Assert.Empty(ReadLiveAnnotations(rebootHost));
            var researchMsgs = ReadLiveMessages(rebootHost);
            Assert.DoesNotContain(researchMsgs, static m => m.Body == "Hello from Gordon");
            Assert.DoesNotContain(researchMsgs, static m => m.Body == "Now introduced!");
            Assert.DoesNotContain(researchMsgs, static m => m.Body.Contains("Cap Grant", StringComparison.Ordinal));

            // Lock Research & unlock Gordon (slot 0): ALL 4 private annotations + messages survive cold reboot!
            rebootHost.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
            Assert.True(rebootHost.StepFrameTick() > 0UL);
            ClickAt(rebootHost, (rail.Row0X, rail.Row0Y));
            TypePassphraseAndSubmit(rebootHost, gordonPass);
            Assert.Equal(0u, ReadRamU32(rebootHost, 8));
            Assert.Equal(1u, ReadRamU32(rebootHost, RamAnnotUiOff + 72)); // hant_load_count == 1
            Assert.Equal(0u, ReadRamU32(rebootHost, RamAnnotUiOff + 76)); // hant_reject_count == 0

            var gordonAnnots = ReadLiveAnnotations(rebootHost);
            Assert.Contains(gordonAnnots, static a => a.OwnerSlot == 0u && a.AnchorKind == 2 && a.Text == "DirNote-Gordon");
            Assert.Contains(gordonAnnots, static a => a.OwnerSlot == 0u && a.AnchorKind == 5 && a.Text == "DocNote-Gordon");
            Assert.Contains(gordonAnnots, static a => a.OwnerSlot == 0u && a.AnchorKind == 6 && a.Text == "CntNote-Gordon");
            Assert.Contains(gordonAnnots, static a => a.OwnerSlot == 0u && a.AnchorKind == 7 && a.Text == "MsgNote-Gordon");

            var gordonMsgs = ReadLiveMessages(rebootHost);
            Assert.Contains(gordonMsgs, static m => m.Body == "Hello from Gordon" && m.Sender == "Gordon");
            Assert.Contains(gordonMsgs, static m => m.Body == "Now introduced!" && m.ContactId == 3u);
            Assert.Contains(gordonMsgs, static m => m.Direction == 2u && m.Body.Contains("Cap Grant [Comment]", StringComparison.Ordinal));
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
    // GATE 14: Live 2-Instance Real Loopback UDP Mesh Discovery +
    //          Offline Passphrase Introduction + PQ-FLIP Contacts Messaging
    // =========================================================================
    [Fact]
    public void R8_12_Gate14_LiveTwoInstance_RealLoopbackUdp_MeshDiscovery_OfflineIntro_And_PqFlipMessaging()
    {
        const int vpW = 960;
        const int vpH = 540;
        const string alicePass = "AliceUdpR812!14";
        const string davePass = "DaveUdpR812!14";
        const string bobPass = "BobUdpR812!14";
        var image = NativeOsAcceptanceTests.SharedImage;

        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
        var rail = ComputeFlowBLeftRail(vpW, vpH);

        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: true,
            DeterministicEntropySeed: 0x0812_0014_AAAA_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: true,
            DeterministicEntropySeed: 0x0812_0014_BBBB_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        // Verify zero-config real host loopback UDP ports & distinct NIC hardware addresses (ZERO VirtualSwitchBackend!).
        Assert.InRange(hostA.BoundUdpPort, NativeMachineHost.DefaultLocalDiscoveryPortStart, NativeMachineHost.DefaultLocalDiscoveryPortEnd);
        Assert.InRange(hostB.BoundUdpPort, NativeMachineHost.DefaultLocalDiscoveryPortStart, NativeMachineHost.DefaultLocalDiscoveryPortEnd);
        Assert.NotEqual(hostA.BoundUdpPort, hostB.BoundUdpPort);
        Assert.NotEqual(hostA.EffectiveNicHwAddr, hostB.EffectiveNicHwAddr);

        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        // Machine A: enroll Alice (slot 0) + Dave (slot 1, for single-use replay control), then unlock Alice!
        CreatePersonaViaFlowB(hostA, "Alice", alicePass);
        Assert.Equal(0u, ReadRamU32(hostA, 8));
        hostA.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
        Assert.True(hostA.StepFrameTick() > 0UL);
        ClickAt(hostA, (rail.NewBtnX, rail.NewBtnY));
        CreatePersonaViaFlowB(hostA, "Dave", davePass);
        hostA.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
        Assert.True(hostA.StepFrameTick() > 0UL);
        ClickAt(hostA, (rail.Row0X, rail.Row0Y)); // Select Alice (slot 0)
        TypePassphraseAndSubmit(hostA, alicePass);
        Assert.Equal(0u, ReadRamU32(hostA, 8));

        // Machine B: enroll & unlock Bob!
        CreatePersonaViaFlowB(hostB, "Bob", bobPass);
        Assert.Equal(0u, ReadRamU32(hostB, 8));

        // 1. Pump ticks over real loopback UDP until autonomous HDP2 -> PQ-FLIP StateEstablished AND Bob appears in Alice's Mesh roster!
        var sw = Stopwatch.StartNew();
        var discovered = false;
        var rounds = 0;
        for (; rounds < 45 && sw.Elapsed < TimeSpan.FromMinutes(5); rounds++)
        {
            Thread.Sleep(5);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Thread.Sleep(5);
            Assert.True(hostB.StepFrameTick() > 0UL);

            if (ReadRamU32(hostA, 140) >= 1u
                && ReadRamU32(hostB, 140) >= 1u
                && ReadRamU32(hostA, 380) >= 1u)
            {
                discovered = true;
                break;
            }
        }

        Assert.True(
            discovered,
            $"Expected autonomous HDP2 + PQ-FLIP StateEstablished + remote Mesh peer Bob over real loopback UDP " +
            $"(rounds={rounds}, elapsed={sw.Elapsed}, hostA est={ReadRamU32(hostA, 140)}, hostB est={ReadRamU32(hostB, 140)}, " +
            $"hostA remoteHits={ReadRamU32(hostA, 380)}, hostB remoteHits={ReadRamU32(hostB, 380)}).");

        Assert.Equal("Bob", ReadRosterString(hostA, 13312, 0, 136, 8));
        Assert.Equal("bob.personal", ReadRosterString(hostA, 13312, 0, 168, 12));

        // 2. On Machine A, filter Directory -> Personas to Scope: Mesh (All->Local->Domains->Mesh = 3 clicks),
        //    so row 0 is unambiguously remote mesh peer Bob (bob.personal)!
        InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(3u, ReadRamU32(hostA, RamDirUiOff + 4)); // DirScopeMesh (3)!
        Assert.Equal(2u, ReadRamU32(hostA, 116));             // focused_comp_id == 2 (Directory)

        // 3. Drag remote mesh peer Bob (row 0) from Directory -> Personas onto Contacts!
        //    Without mutual contact, Contacts MUST refuse, open Notification Drawer (NotifActionOfflinePassphrase),
        //    and NEVER steal keyboard focus (U2: focused_comp_id remains 2)!
        DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
        Assert.Equal(4u, ReadRamU32(hostA, RamContactsUiOff + 92)); // IntroResRefusedNeedsOffline!
        Assert.Equal(1u, ReadRamU32(hostA, 21592));                 // Notification drawer count == 1!
        Assert.Equal(4u, ReadRamU32(hostA, 21600));                 // Anchored on Contacts (comp_id == 4)
        Assert.Equal(1u, ReadRamU32(hostA, 21612) & 0xFFFFu);       // NotifActionOfflinePassphrase (1)
        Assert.Equal(2u, ReadRamU32(hostA, 116));                   // U2: focused_comp_id STILL 2 (Directory)!
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 60)); // Target is remote peer!
        Assert.Equal("Bob", ReadAsciiString(hostA, RamOfflineTargetNameOff, (int)ReadRamU32(hostA, RamContactsUiOff + 64)));

        // 4. Click [Offline Passphrase] on Notification Drawer (still zero focus steal!), provision OOB nonce,
        //    verify wrong passphrase fails closed + wipes RamOfflinePassOff, then succeed with matching single-use nonce!
        ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0, 520.0));
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 48)); // offline_prompt_active == 1
        Assert.Equal(0u, ReadRamU32(hostA, 21592));                 // Notification drawer dismissed
        Assert.Equal(2u, ReadRamU32(hostA, 116));                   // U2: focus STILL not stolen!

        hostA.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: Encoding.ASCII.GetBytes("udp-mesh-vouch-42"));
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Contains(ReadRamSlice(hostA, RamOfflineExpectedHashOff, 32), static b => b != 0);

        // Focus Offline Passphrase input & try wrong passphrase first -> fail closed + wipe!
        ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0, 520.0));
        TypeAscii(hostA, "wrong-mesh-nonce");
        hostA.InjectKeyEvent(13u, 0u, isPressed: true);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 48)); // Still open!
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 76)); // attempts == 1
        Assert.Equal(2u, ReadRamU32(hostA, RamContactsUiOff + 88)); // OfflineErrMismatch
        Assert.All(ReadRamSlice(hostA, RamOfflinePassOff, 64), static b => Assert.Equal(0, b));

        // Enter matching single-use nonce -> introduces Bob into Alice's Contacts & wipes both pass & commitment!
        TypeAscii(hostA, "udp-mesh-vouch-42");
        hostA.InjectKeyEvent(13u, 0u, isPressed: true);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(0u, ReadRamU32(hostA, RamContactsUiOff + 48)); // Closed cleanly!
        Assert.Equal(5u, ReadRamU32(hostA, RamContactsUiOff + 92)); // IntroResOfflineSucceeded!
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 0));  // Newly introduced Bob selected (cid=1, zero demo contacts!)
        Assert.All(ReadRamSlice(hostA, RamOfflinePassOff, 64), static b => Assert.Equal(0, b));
        Assert.All(ReadRamSlice(hostA, RamOfflineExpectedHashOff, 32), static b => Assert.Equal(0, b));

        // 5. Negative control: replaying the EXACT SAME consumed nonce against unintroduced Dave MUST fail closed!
        ClickAt(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0)); // Scope: Mesh -> All (Alice=row 0, Bob=row 1, Dave=row 2)
        Assert.Equal(0u, ReadRamU32(hostA, RamDirUiOff + 4));
        DragBetween(hostA, SurfacePx(dirRect, 120.0, 166.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0, 520.0));
        ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0, 520.0)); // [Offline Passphrase]
        ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0, 520.0)); // Focus input
        TypeAscii(hostA, "udp-mesh-vouch-42");
        hostA.InjectKeyEvent(13u, 0u, isPressed: true);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 48)); // Replay strictly rejected!
        Assert.All(ReadRamSlice(hostA, RamOfflinePassOff, 64), static b => Assert.Equal(0, b));
        ClickAt(hostA, SurfacePx(contactsRect, 300.0, 450.0, 520.0)); // Cancel cleanly
        Assert.Equal(0u, ReadRamU32(hostA, RamContactsUiOff + 48));

        // 6. Compose & send a live message from Alice (From: Alice) to newly introduced Bob (cid=1, row 0) ->
        //    step ticks over real loopback UDP -> Machine B receives encrypted PQ-FLIP ActorSend (flip_msgs_rx >= 1)!
        ClickAt(hostA, SurfacePx(contactsRect, 80.0, 100.0, 520.0)); // Select newly introduced Bob (bob.personal, cid=1)
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 0));
        Assert.Equal(0u, ReadRamU32(hostA, RamContactsUiOff + 24)); // From: Alice (slot 0)

        ClickAt(hostA, SurfacePx(contactsRect, 200.0, 490.0, 520.0));
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.True(hostA.StepFrameTick() > 0UL);
        TypeAscii(hostA, "Live PQ-FLIP hi Bob!");
        var sendPt = SurfacePx(contactsRect, 352.0, 490.0, 520.0);
        hostA.InjectPointerEvent(NativeMachineHost.EventPointerDown, sendPt.X, sendPt.Y, buttons: 1u);
        hostA.InjectPointerEvent(NativeMachineHost.EventPointerUp, sendPt.X, sendPt.Y, buttons: 0u);
        Assert.True(hostA.StepFrameTick() > 0UL);

        var sentMsgId = ReadRamU32(hostA, RamContactsUiOff + 4);
        Assert.Contains(
            ReadLiveMessages(hostA),
            m => m.MsgId == sentMsgId && m.ContactId == 1u && m.FromSlot == 0u && m.Body == "Live PQ-FLIP hi Bob!");

        sw.Restart();
        var delivered = false;
        var rxRounds = 0;
        for (; rxRounds < 20 && sw.Elapsed < TimeSpan.FromMinutes(2); rxRounds++)
        {
            Thread.Sleep(5);
            Assert.True(hostB.StepFrameTick() > 0UL);
            if (ReadRamU32(hostB, 144) >= 1u)
            {
                delivered = true;
                break;
            }

            Thread.Sleep(5);
            Assert.True(hostA.StepFrameTick() > 0UL);
        }

        Assert.True(
            delivered,
            $"Expected Machine B to receive encrypted PQ-FLIP ActorSend from Alice over real loopback UDP " +
            $"(rxRounds={rxRounds}, elapsed={sw.Elapsed}, hostB flip_msgs_rx={ReadRamU32(hostB, 144)}, hostB aead_rejects={ReadRamU32(hostB, 280)}).");
        Assert.True(ReadRamU32(hostB, 144) >= 1u);
        Assert.Equal((ulong)sentMsgId, ReadRamU64(hostB, 152));
    }

    // =========================================================================
    // PASS-1 SECURITY NEGATIVE CONTROLS:
    //   (a) Zero-length HPQ1 (pq_len == 0) to LOCKED host AND to UNLOCKED host from
    //       non-established src_hw emits 0 HPA1 frames (zero active Persona disclosure),
    //       while an ESTABLISHED peer receives the signed HPA1 (non-vacuous positive control).
    //   (b) An ESTABLISHED PQ-FLIP peer (src_hw == bobHw) injecting a valid Ed25519-signed
    //       HPA1 belonging to a DIFFERENT Persona C (derived_pid != pt.node_id[pidx_B])
    //       while unlocked MUST fail closed (ram[276] increments, Carol NOT inserted!).
    // =========================================================================
    [Fact]
    public void R8_12_SecurityNegControls_UnlockedHpa1PeerBindingSpoof_And_ZeroLenHpq1NoDisclosure_OnChip()
    {
        const int vpW = 640;
        const int vpH = 360;
        const ulong aliceHw = 0x0248_4A00_0000_0812UL;
        const ulong bobHw = 0x0248_4A00_0000_0813UL;
        const ulong carolHw = 0x0248_4A00_0000_0814UL;
        const ulong rogueHw = 0x0248_4A00_0000_0899UL;
        const uint hpa1Magic = 0x3141_5048u;
        const uint hpq1Magic = 0x3151_5048u;
        var image = NativeOsAcceptanceTests.SharedImage;

        // 1. Harvest a genuine Ed25519-signed 244 B HPA1 for Persona "Carol" from an isolated hostC!
        byte[] genuineCarolHpa1;
        var switchC = new CapturingSwitchBackend();
        using (var hostC = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: switchC,
            NicHwAddr: carolHw,
            DeterministicEntropySeed: 0x0812_5EC0_CCCC_0003UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH)))
        {
            Assert.True(hostC.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            CreatePersonaViaFlowB(hostC, "Carol", "CarolPass!12");
            Assert.Equal(0u, ReadRamU32(hostC, 8));

            var carolQuery = new byte[48];
            BinaryPrimitives.WriteUInt32LittleEndian(carolQuery.AsSpan(0, 4), hpq1Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(carolQuery.AsSpan(4, 4), 5u);
            Encoding.ASCII.GetBytes("carol").CopyTo(carolQuery.AsSpan(8, 5));
            switchC.CapturedFrames.Clear();
            switchC.InjectRawFrame(rogueHw, carolHw, 0x88F1, carolQuery);
            Assert.True(hostC.StepFrameTick() > 0UL);
            genuineCarolHpa1 = switchC.CapturedFrames
                .First(static f => f.Proto == 0x88F1 && f.Payload.Length >= 244 && BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(0, 4)) == hpa1Magic)
                .Payload;
        }

        // Build a 48 B zero-length HPQ1 (pq_len == 0)
        var zeroLenHpq1 = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(zeroLenHpq1.AsSpan(0, 4), hpq1Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroLenHpq1.AsSpan(4, 4), 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(zeroLenHpq1.AsSpan(40, 8), 1UL);

        var switchAb = new CapturingSwitchBackend();
        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: switchAb,
            NicHwAddr: aliceHw,
            DeterministicEntropySeed: 0x0812_5EC0_AAAA_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        CreatePersonaViaFlowB(hostA, "Alice", "AliceSec!12");
        Assert.Equal(0u, ReadRamU32(hostA, 8));

        // 2a. Negative control: zero-length HPQ1 to LOCKED hostA MUST emit 0 HPA1 frames!
        hostA.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(1u, ReadRamU32(hostA, 8));

        switchAb.CapturedFrames.Clear();
        switchAb.InjectRawFrame(rogueHw, aliceHw, 0x88F1, zeroLenHpq1);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.DoesNotContain(
            switchAb.CapturedFrames,
            static f => f.SrcHw == aliceHw && f.Proto == 0x88F1 && f.Payload.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(0, 4)) == hpa1Magic);

        // 2b. Negative control: zero-length HPQ1 to UNLOCKED hostA from non-established rogueHw MUST emit 0 HPA1 frames!
        TypePassphraseAndSubmit(hostA, "AliceSec!12");
        Assert.Equal(0u, ReadRamU32(hostA, 8));
        Assert.Equal(0u, ReadRamU32(hostA, 140)); // 0 established PQ-FLIP peers

        switchAb.CapturedFrames.Clear();
        switchAb.InjectRawFrame(rogueHw, aliceHw, 0x88F1, zeroLenHpq1);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.DoesNotContain(
            switchAb.CapturedFrames,
            static f => f.SrcHw == aliceHw && f.Proto == 0x88F1 && f.Payload.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(0, 4)) == hpa1Magic);

        // 3. Establish real PQ-FLIP session between hostA (Alice) and hostB (Bob) on switchAb!
        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: switchAb,
            NicHwAddr: bobHw,
            DeterministicEntropySeed: 0x0812_5EC0_BBBB_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        CreatePersonaViaFlowB(hostB, "Bob", "BobSec!12");
        Assert.Equal(0u, ReadRamU32(hostB, 8));

        for (var r = 0; r < 6; r++)
        {
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.True(hostB.StepFrameTick() > 0UL);
            if (ReadRamU32(hostA, 140) >= 1u && ReadRamU32(hostB, 140) >= 1u && ReadRamU32(hostA, 380) == 1u)
            {
                break;
            }
        }

        Assert.Equal(1u, ReadRamU32(hostA, 140));
        Assert.Equal(1u, ReadRamU32(hostB, 140));
        Assert.Equal(1u, ReadRamU32(hostA, 380));
        Assert.Equal("Bob", ReadRosterString(hostA, 13312, 0, 136, 8));

        // 3a. Positive falsifiability control: zero-length HPQ1 from ESTABLISHED bobHw DOES elicit Alice's signed HPA1!
        switchAb.CapturedFrames.Clear();
        switchAb.InjectRawFrame(bobHw, aliceHw, 0x88F1, zeroLenHpq1);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Contains(
            switchAb.CapturedFrames,
            static f => f.SrcHw == aliceHw && f.DstHw == bobHw && f.Proto == 0x88F1 && f.Payload.Length >= 244 && BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(0, 4)) == hpa1Magic);

        // 3b. Negative control (Peer-Binding Spoof): ESTABLISHED peer bobHw injects valid Ed25519-signed HPA1 for DIFFERENT
        //     Persona Carol (derived_pid != pt.node_id[pidx_B]) while hostA is unlocked -> MUST fail closed!
        var rejectsBefore = ReadRamU32(hostA, 276);
        switchAb.InjectRawFrame(bobHw, aliceHw, 0x88F1, genuineCarolHpa1);
        Assert.True(hostA.StepFrameTick() > 0UL);

        Assert.True(ReadRamU32(hostA, 276) > rejectsBefore, "Expected unlocked peer-binding spoof (Carol HPA1 from established Bob) to increment ram[276] reject count!");
        Assert.Equal(1u, ReadRamU32(hostA, 380)); // Carol MUST NOT be inserted into RamRemoteRosterOff!
        Assert.Equal("Bob", ReadRosterString(hostA, 13312, 0, 136, 8));
        Assert.All(ReadRamSlice(hostA, 13312 + 320, 960), static b => Assert.Equal(0, b));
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
}
