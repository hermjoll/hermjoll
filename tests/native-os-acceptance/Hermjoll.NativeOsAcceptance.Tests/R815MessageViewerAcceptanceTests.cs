using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.NativeDesktop;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack zero-mock on-chip acceptance verification for Ring <c>R8-15</c>
/// (<c>SPEC-UX-INITIAL-GALLERY</c> §4.4 item 2 &amp; §6 invariant 7 — <b>Gate 16</b>):
/// <list type="bullet">
///   <item><b>16×16 BSP Silicon (<c>HighScale</c>, 256 tiles) at <c>1920×1080</c> &amp; <c>1280×720</c>:</b>
///     Contacts inline message content viewer with shared <c>▸</c>/<c>▾</c> disclosure chevrons on both root
///     and child replies, simultaneous multi-open wrapped bodies, auto-derived first-few-words subjects
///     (zero separate subject input), slide-up modal compose overlay with <c>U3</c> mid-slide input lock,
///     zero click bleed-through, <c>Esc</c>/<c>Cancel</c>/scrim draft zeroization, <c>Super+L</c> volatile wipe,
///     and cold-reboot AEAD <c>"HANT"</c> cross-Persona isolation.</item>
///   <item><b>Live 2-Instance Real Loopback UDP (<c>UdpEncapBackend</c>):</b>
///     Alice composes a <c>&gt;90</c>-byte multi-sentence message inside the slide-up modal composer -&gt;
///     encrypted PQ-FLIP <c>ActorSend</c> (<c>"HMSG"</c>) delivers the full body to Bob -&gt; Bob toggles
///     the <c>▸</c> chevron to expand the full wrapped body inline with distinct framebuffer pixels.</item>
/// </list>
/// </summary>
[Collection("NativeLoopbackUdp")]
public sealed class R815MessageViewerAcceptanceTests
{
    private const int TrigProvisionOfflineIntroHash = 7;

    private const int RamFlipPeersOff = 4096;
    private const int RamDirUiOff = 17664;
    private const int RamContactsUiOff = 24832;
    private const int RamContactsComposeOff = 24992;
    private const int RamContactsTableOff = 25344;
    private const int ContactStride = 192;
    private const int ContactCheckedOff = 152;
    private const int RamMessagesOff = 27648;
    private const int MessageStride = 160;
    private const int RamAnnotUiOff = 30208;
    private const int RamMessageBodiesOff = 34560;
    private const int MessageBodyStride = 256;
    private const int RamContactsComposeModalOff = 38656;
    private const int RamContactsComposeUiOff = 38912;

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 21, 20, 0, 0, TimeSpan.Zero);

    private static Func<JulianDate> FixedClockSource => static () => JulianDate.FromDateTimeOffset(FixedUtcTimestamp);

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

    private static byte[] ReadRamSlice(NativeMachineHost host, int offset, int length)
    {
        var buf = new byte[length];
        host.ReadRamBytes(offset, buf);
        return buf;
    }

    private static string ReadAsciiString(NativeMachineHost host, int offset, int length) =>
        length <= 0 ? string.Empty : Encoding.ASCII.GetString(ReadRamSlice(host, offset, length));

    private static string ReadRosterString(NativeMachineHost host, int rosterBaseOffset, int slot, int strOffset, int lenOffset)
    {
        var entryOff = rosterBaseOffset + (slot * 320);
        var len = (int)Math.Min(ReadRamU32(host, entryOff + lenOffset), 32u);
        return ReadAsciiString(host, entryOff + strOffset, len);
    }

    private static uint ReadContactChecked(NativeMachineHost host, int slotIndex) =>
        ReadRamU32(host, RamContactsTableOff + (slotIndex * ContactStride) + ContactCheckedOff);

    private static uint ReadMsgCollapsed(NativeMachineHost host, int slotIndex) =>
        ReadRamU32(host, RamMessagesOff + (slotIndex * MessageStride) + 20);

    private static string ReadMsgDerivedSubject(NativeMachineHost host, int slotIndex)
    {
        var moff = RamMessagesOff + (slotIndex * MessageStride);
        var len = (int)Math.Min(ReadRamU32(host, moff + 36), 96u);
        return ReadAsciiString(host, moff + 40, len);
    }

    private static string ReadMsgFullBody(NativeMachineHost host, int slotIndex)
    {
        var boff = RamMessageBodiesOff + (slotIndex * MessageBodyStride);
        var lenByte = ReadRamSlice(host, boff, 1)[0];
        return ReadAsciiString(host, boff + 1, lenByte);
    }

    private static List<(int Slot, uint MsgId, uint ContactId, uint Collapsed, string Subject, string FullBody, string Sender)> ReadAllMessages(NativeMachineHost host)
    {
        var list = new List<(int, uint, uint, uint, string, string, string)>();
        for (var i = 0; i < 16; i++)
        {
            var moff = RamMessagesOff + (i * MessageStride);
            if (ReadRamU32(host, moff) == 0u)
            {
                continue;
            }

            var mid = ReadRamU32(host, moff + 4);
            var cid = ReadRamU32(host, moff + 12);
            var collapsed = ReadRamU32(host, moff + 20);
            var slen = (int)Math.Min(ReadRamU32(host, moff + 136), 20u);
            var sender = ReadAsciiString(host, moff + 140, slen);
            list.Add((i, mid, cid, collapsed, ReadMsgDerivedSubject(host, i), ReadMsgFullBody(host, i), sender));
        }

        return list;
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

    private static (int X, int Y) SurfacePx((int X, int Y, int W, int H) rect, double surfX, double surfY, double surfH = 520.0) =>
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

    private static void TypeAsciiChunked(NativeMachineHost host, string text)
    {
        // Hardware event queue processes up to 64 events per tick -> chunk long >60-char drafts across ticks cleanly!
        var offset = 0;
        while (offset < text.Length)
        {
            var chunk = Math.Min(48, text.Length - offset);
            TypeAscii(host, text.Substring(offset, chunk));
            Assert.True(host.StepFrameTick() > 0UL);
            offset += chunk;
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

    private static ulong HashFrontBufferSurfaceRegion(
        NativeMachineHost host,
        (int X, int Y, int W, int H) compRect,
        double surfX0,
        double surfY0,
        double surfX1,
        double surfY1,
        double surfH = 520.0)
    {
        host.Display.CopyFrontBufferSnapshot(out var mode, out var pixels);
        var p0 = SurfacePx(compRect, surfX0, surfY0, surfH);
        var p1 = SurfacePx(compRect, surfX1, surfY1, surfH);
        var modeW = (int)mode.Width;
        var modeH = (int)mode.Height;
        var strideBytes = (int)mode.StrideBytes;
        var xMin = Math.Clamp(p0.X, 0, modeW - 1);
        var xMax = Math.Clamp(p1.X, xMin + 1, modeW);
        var yMin = Math.Clamp(p0.Y, 0, modeH - 1);
        var yMax = Math.Clamp(p1.Y, yMin + 1, modeH);

        ulong hash = 14695981039346656037UL;
        for (var y = yMin; y < yMax; y++)
        {
            var rowBase = y * strideBytes;
            for (var x = xMin; x < xMax; x++)
            {
                var off = rowBase + (x * 4);
                var rgba = BinaryPrimitives.ReadUInt32LittleEndian(pixels.AsSpan(off, 4));
                hash ^= rgba;
                hash *= 1099511628211UL;
            }
        }

        return hash;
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

    // =========================================================================
    // GATE 16A: Inline Message Viewer (Simultaneous Multi-Open, Root/Child ▸/▾,
    //           Auto-Derived Subjects, Dynamic Hit-Test Parity, Slide-Up Modal
    //           Composer with U3 Lock & Zero Bleed-Through, Esc/Cancel/Lock Wipe,
    //           and Cold-Reboot Cross-Persona Isolation on 16x16 Silicon)
    // =========================================================================
    [Fact]
    public void R8_15_Gate16_InlineMessageViewer_MultiOpen_SlideUpModalCompose_And_Isolation_On16x16Chip()
    {
        const int vpW = 1920;
        const int vpH = 1080;
        const string gordonPass = "GordonR815!16";
        const string researchPass = "ResearchR815!16";
        const string composedLongBody =
            "Quarterly architecture sync complete across all tiles. Inline message threads and modal compose work cleanly now!";
        var diskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r815-g16-{Guid.NewGuid():N}.hdsk");
        var image = NativeOsAcceptanceTests.SharedImage;

        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
        var rail = ComputeFlowBLeftRail(vpW, vpH);

        try
        {
            // --- SESSION 1: FRESH 16x16 SILICON BOOT (1920x1080 + 1280x720) ---
            using (var host = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0815_0016_1616_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                Assert.Equal(256, host.Chip.TileCount);
                var boot = host.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
                Assert.True(boot.Succeeded, boot.ErrorReason);

                CreatePersonaViaFlowB(host, "Gordon", gordonPass);
                Assert.Equal(0u, ReadRamU32(host, 8));
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Research", researchPass);
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Alice", "AliceR815!16");
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Bob", "BobR815!16");
                Assert.Equal(4u, ReadRamU32(host, 352));

                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.Row0X, rail.Row0Y)); // Gordon (slot 0)
                Assert.True(host.StepFrameTick() > 0UL);
                TypePassphraseAndSubmit(host, gordonPass);
                Assert.Equal(0u, ReadRamU32(host, 8));
                Assert.Equal(0u, ReadRamU32(host, 356));

                // -------------------------------------------------------------
                // 0. R8-16 clean boot: ZERO pre-seeded demo contacts & messages!
                //    Introduce Alice (row 0, cid=1) & Bob (row 1, cid=2) via live DnD!
                // -------------------------------------------------------------
                Assert.Empty(ReadAllMessages(host));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 124));

                void IntroduceDirRow(int dirRowIdx, string nonceText)
                {
                    var rowY = 114.0 + (dirRowIdx * 26.0);
                    DragBetween(host, SurfacePx(dirRect, 120.0, rowY, 244.0), SurfacePx(contactsRect, 195.0, 260.0));
                    ClickAt(host, SurfacePx(contactsRect, 195.0, 500.0));
                    host.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: Encoding.ASCII.GetBytes(nonceText));
                    ClickAt(host, SurfacePx(contactsRect, 150.0, 420.0));
                    TypeAscii(host, nonceText);
                    host.InjectKeyEvent(13u, 0u, isPressed: true);
                    Assert.True(host.StepFrameTick() > 0UL);
                    Assert.Equal(5u, ReadRamU32(host, RamContactsUiOff + 92));
                }

                IntroduceDirRow(0, "r815-intro-alice"); // Alice (cid=1, slot 0 msg 1)
                IntroduceDirRow(1, "r815-intro-bob");   // Bob   (cid=2, slot 1 msg 2)

                // Compose a child reply under Alice (slot 2, mid=3, >90 B) so Alice has a root + child thread!
                const string aliceReplyBody =
                    "Ready to test PQ-FLIP? The post-quantum tunnel negotiated cleanly over loopback UDP with zero replay errors.";
                ClickAt(host, SurfacePx(contactsRect, 150.0, 250.0)); // Select Alice root (mid=1)
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0)); // Open modal
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(host.StepFrameTick() > 0UL);
                TypeAsciiChunked(host, aliceReplyBody);
                ClickAt(host, SurfacePx(contactsRect, 350.0, 488.0)); // [Send] -> slot 2 (mid=3, child of 1; auto-expands m0!)

                // -------------------------------------------------------------
                // 1. Live messages: m0 (Alice root, expanded, h=35), m2 (Alice child reply,
                //    collapsed, h=25, >100 B body with derived subject), m1 (Bob root, collapsed, h=25)!
                // -------------------------------------------------------------
                Assert.Equal(0u, ReadMsgCollapsed(host, 0)); // m0 expanded
                Assert.Equal(1u, ReadMsgCollapsed(host, 2)); // m2 child collapsed
                Assert.Equal(1u, ReadMsgCollapsed(host, 1)); // m1 Bob collapsed

                var subReply = ReadMsgDerivedSubject(host, 2);
                var bodyReply = ReadMsgFullBody(host, 2);
                Assert.Equal("Ready to test PQ-FLIP?...", subReply);
                Assert.Equal(aliceReplyBody, bodyReply);
                Assert.True(bodyReply.Length >= 80 && bodyReply.Length > subReply.Length);
                Assert.True(ReadRamU32(host, 80) > 0u);
                Assert.True(CountDistinctFrontBufferRedLevels(host) >= 40);

                var msgHashInitial = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 466.0);

                // -------------------------------------------------------------
                // 2. Simultaneous multi-open:
                //    Row 0 = m0 (expanded, 1 line body -> h=35: y=240..275)
                //    Row 1 = m2 (child of m0, collapsed -> y=275..300) -> click child chevron (29, 285)!
                //    Once m2 expands (3 lines -> h=57: y=275..332), Row 2 = m1 (Bob root) shifts to y=332..357!
                //    Click Bob root chevron at shifted Y (20, 342) -> ALL 3 expanded simultaneously!
                //    Then click Bob's Note glyph at shifted Y (354, 342) -> opens anchor_id == 2!
                // -------------------------------------------------------------
                ClickAt(host, SurfacePx(contactsRect, 29.0, 285.0)); // child m2 chevron
                Assert.Equal(0u, ReadMsgCollapsed(host, 0));
                Assert.Equal(0u, ReadMsgCollapsed(host, 2));
                Assert.Equal(1u, ReadMsgCollapsed(host, 1));

                ClickAt(host, SurfacePx(contactsRect, 20.0, 342.0)); // Bob root m1 chevron (240+35+57=332..357)
                Assert.Equal(0u, ReadMsgCollapsed(host, 0));
                Assert.Equal(0u, ReadMsgCollapsed(host, 2));
                Assert.Equal(0u, ReadMsgCollapsed(host, 1));
                Assert.True(ReadRamU32(host, 80) > 0u);

                var msgHashMultiOpen = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 466.0);
                Assert.NotEqual(msgHashInitial, msgHashMultiOpen);

                // Pixel-exact dynamic hit-test parity below expanded m0 (35px) & m2 (57px):
                // clicking Bob's Note glyph at (354, 342) opens Layer-2 Annotation anchored specifically to m1 (mid=2)!
                ClickAt(host, SurfacePx(contactsRect, 354.0, 342.0));
                Assert.True(ReadRamU32(host, 100) >= 1u);
                Assert.Equal(7u, ReadRamU32(host, RamAnnotUiOff + 4)); // AnnotKindMessage (7)
                Assert.Equal(2UL, ReadRamU64(host, RamAnnotUiOff + 8)); // Anchor == m1 (mid=2)!
                host.InjectKeyEvent(27u, 0u, isPressed: true);
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(0u, ReadRamU32(host, 100));

                // -------------------------------------------------------------
                // 3. Collapsing root m0 collapses BOTH m0's inline body AND hides child m2
                //    (while m1 stays expanded!), and re-expanding m0 restores m0 & m2 expanded!
                // -------------------------------------------------------------
                ClickAt(host, SurfacePx(contactsRect, 20.0, 250.0)); // Collapse m0
                Assert.Equal(1u, ReadMsgCollapsed(host, 0));
                Assert.Equal(0u, ReadMsgCollapsed(host, 2)); // m2 remembers its own expanded state!
                Assert.Equal(0u, ReadMsgCollapsed(host, 1)); // m1 stays expanded!
                var msgHashRootCollapsed = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 466.0);
                Assert.NotEqual(msgHashMultiOpen, msgHashRootCollapsed);

                ClickAt(host, SurfacePx(contactsRect, 20.0, 250.0)); // Re-expand m0
                Assert.Equal(0u, ReadMsgCollapsed(host, 0));
                Assert.Equal(0u, ReadMsgCollapsed(host, 2));
                Assert.Equal(0u, ReadMsgCollapsed(host, 1));
                var msgHashRestored = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 466.0);
                Assert.Equal(msgHashMultiOpen, msgHashRestored);

                // Collapse m1 & m2 cleanly before composing so our newly composed message fits with room to expand!
                ClickAt(host, SurfacePx(contactsRect, 20.0, 342.0)); // Collapse m1
                ClickAt(host, SurfacePx(contactsRect, 29.0, 285.0)); // Collapse m2
                Assert.Equal(1u, ReadMsgCollapsed(host, 1));
                Assert.Equal(1u, ReadMsgCollapsed(host, 2));

                // Select Bob (row 1: y=84+34+16=134) as compose recipient (so composed message starts a new root thread on Bob!)
                ClickAt(host, SurfacePx(contactsRect, 80.0, 134.0));
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 0));

                // -------------------------------------------------------------
                // 4. Slide-up modal compose overlay:
                //    - Mid-slide U3 lock rejects premature clicks (steps 1 & 2)
                //    - Settles at step 3 with distinct animated frames
                //    - Zero bleed-through over hidden message rows
                //    - Type >100-char multi-sentence body (NO separate subject field!)
                //    - Send -> closes, zeroizes draft, derives subject, expandable via ▸!
                // -------------------------------------------------------------
                var modalHashResting = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 506.0);

                // Tick T: Click resting compose input (200, 490) -> opens at slide_step == 1!
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0));
                Assert.Equal(1u, ReadRamU32(host, RamContactsComposeUiOff + 0)); // open == 1
                Assert.Equal(1u, ReadRamU32(host, RamContactsComposeUiOff + 4)); // slide_step == 1 (mid-slide!)
                var modalHashStep1 = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 506.0);
                Assert.NotEqual(modalHashResting, modalHashStep1);

                // Tick T+1 (advances 1 -> 2, STILL mid-slide!): premature pointer clicks (Cancel, Send, Alice checkbox,
                // AND Contacts chrome Notes pill) PLUS premature keyboard typing + Enter MUST ALL be blocked by U3!
                InjectClick(host, SurfacePx(contactsRect, 278.0, 488.0)); // Premature [Cancel]
                InjectClick(host, SurfacePx(contactsRect, 350.0, 488.0)); // Premature [Send]
                InjectClick(host, SurfacePx(contactsRect, 21.0, 101.0));  // Premature Alice checkbox behind scrim
                InjectClick(host, SurfacePx(contactsRect, 256.0, 14.0));  // Premature Contacts chrome [Notes] pill
                TypeAscii(host, "MidSlideBlocked");
                host.InjectKeyEvent(13u, 0u, isPressed: true);            // Premature Enter
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u, ReadRamU32(host, RamContactsComposeUiOff + 0)); // STILL open!
                Assert.Equal(2u, ReadRamU32(host, RamContactsComposeUiOff + 4)); // slide_step == 2 (NOT bumped by typing!)
                Assert.True(ReadRamU32(host, RamContactsComposeUiOff + 8) >= 20u); // U3 recorded pointer + chrome + 15 chars + Enter!
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 28)); // Draft len STILL 0!
                Assert.All(ReadRamSlice(host, RamContactsComposeModalOff, 256), static b => Assert.Equal(0, b));
                Assert.Equal(0u, ReadRamU32(host, 100)); // Chrome Notes sheet NOT opened mid-slide!
                Assert.Equal(1u, ReadContactChecked(host, 0)); // Alice checkbox untouched!
                Assert.Equal(4u, ReadRamU32(host, RamContactsUiOff + 44)); // Zero messages sent (next_msg_id stayed 4)!
                var modalHashStep2 = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 506.0);
                Assert.NotEqual(modalHashStep1, modalHashStep2);

                // Tick T+2: settles to slide_step == 3!
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(3u, ReadRamU32(host, RamContactsComposeUiOff + 4)); // SETTLED!
                var modalHashSettled = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 506.0);
                Assert.NotEqual(modalHashStep2, modalHashSettled);

                // Zero bleed-through over hidden message rows behind settled modal: clicking (150, 324) hits modal editor, NOT Bob's row!
                var selMsgBefore = ReadRamU32(host, RamContactsUiOff + 4);
                ClickAt(host, SurfacePx(contactsRect, 150.0, 324.0));
                Assert.Equal(selMsgBefore, ReadRamU32(host, RamContactsUiOff + 4));

                // Type >100-char multi-sentence draft across chunks (max 255 B supported!)
                TypeAsciiChunked(host, composedLongBody);
                Assert.Equal((uint)composedLongBody.Length, ReadRamU32(host, RamContactsUiOff + 28));
                Assert.Equal(composedLongBody, ReadAsciiString(host, RamContactsComposeModalOff, composedLongBody.Length));

                // Verify clean 1280x720 rendering while settled modal holds >100-char wrapped draft!
                Assert.True(host.ResizeDisplay(1280, 720));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(ReadRamU32(host, 80) > 0u);
                Assert.True(CountDistinctFrontBufferRedLevels(host) >= 40);
                Assert.True(host.ResizeDisplay(vpW, vpH));
                Assert.True(host.StepFrameTick() > 0UL);

                // Click [Send] at (350, 488) -> modal closes, draft buffers 100% zeroized, message added with derived subject!
                ClickAt(host, SurfacePx(contactsRect, 350.0, 488.0));
                Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 0));
                Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 4));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 28));
                Assert.All(ReadRamSlice(host, RamContactsComposeModalOff, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadRamSlice(host, RamContactsComposeOff, 96), static b => Assert.Equal(0, b));

                var sentMsg = Assert.Single(ReadAllMessages(host), static m => m.FullBody == composedLongBody);
                Assert.Equal(2u, sentMsg.ContactId);
                Assert.Equal(1u, sentMsg.Collapsed); // Starts collapsed with ▸ chevron!
                Assert.Equal("Quarterly architecture...", sentMsg.Subject);

                // Expand the newly composed message via its ▸ chevron (row 3: m0=35 + m2=25 + m1=25 -> y=240+85=325 -> click 20, 336)!
                var hashBeforeNewExpand = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 322.0, 376.0, 466.0);
                ClickAt(host, SurfacePx(contactsRect, 20.0, 336.0));
                Assert.Equal(0u, ReadMsgCollapsed(host, sentMsg.Slot));
                var hashAfterNewExpand = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 322.0, 376.0, 466.0);
                Assert.NotEqual(hashBeforeNewExpand, hashAfterNewExpand);

                // -------------------------------------------------------------
                // 5. Esc AND scrim dismiss wipe volatile draft buffer cleanly with zero bleed-through!
                // -------------------------------------------------------------
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0)); // Open (step 1)
                Assert.True(host.StepFrameTick() > 0UL); // step 2
                Assert.True(host.StepFrameTick() > 0UL); // step 3
                TypeAscii(host, "EscDraftSecretToZero");
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(20u, ReadRamU32(host, RamContactsUiOff + 28));
                host.InjectKeyEvent(27u, 0u, isPressed: true); // Esc
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 0));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 28));
                Assert.All(ReadRamSlice(host, RamContactsComposeModalOff, 256), static b => Assert.Equal(0, b));
                Assert.All(ReadRamSlice(host, RamContactsComposeOff, 96), static b => Assert.Equal(0, b));

                // Scrim click over Alice's checkbox (21, 101): dismisses modal, wipes draft, Alice STILL checked!
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0)); // Open (step 1)
                // Negative control: Esc mid-slide (step 1) STILL cleanly closes modal!
                host.InjectKeyEvent(27u, 0u, isPressed: true);
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 0));

                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0)); // Re-open
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(host.StepFrameTick() > 0UL);
                TypeAscii(host, "ScrimDraftSecret");
                Assert.True(host.StepFrameTick() > 0UL);
                ClickAt(host, SurfacePx(contactsRect, 21.0, 101.0)); // Click scrim directly above Alice checkbox!
                Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 0));
                Assert.All(ReadRamSlice(host, RamContactsComposeModalOff, 256), static b => Assert.Equal(0, b));
                Assert.Equal(1u, ReadContactChecked(host, 0)); // ZERO bleed-through!

                // Defect 4 on-chip lifecycle checks:
                // (a) Clicking a DIFFERENT compartment (Documentation at col=0) while compose modal is open closes & zeroizes draft!
                var docRect = ProjectOptionCSlot(0, 0, 2, vpW, vpH);
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(host.StepFrameTick() > 0UL);
                TypeAscii(host, "CrossCompSecret");
                Assert.True(host.StepFrameTick() > 0UL);
                ClickAt(host, SurfacePx(docRect, 195.0, 260.0));
                Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 0));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 28));
                Assert.All(ReadRamSlice(host, RamContactsComposeModalOff, 256), static b => Assert.Equal(0, b));

                // (b) Clicking Contacts chrome [Notes] pill while settled closes & zeroizes compose modal BEFORE opening Notes sheet!
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0));
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(host.StepFrameTick() > 0UL);
                TypeAscii(host, "ChromeDismissSecret");
                Assert.True(host.StepFrameTick() > 0UL);
                ClickAt(host, SurfacePx(contactsRect, 256.0, 14.0)); // [Notes] chrome pill
                Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 0));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 28));
                Assert.All(ReadRamSlice(host, RamContactsComposeModalOff, 256), static b => Assert.Equal(0, b));
                Assert.True(ReadRamU32(host, 100) >= 1u); // Notes sheet opened cleanly!
                host.InjectKeyEvent(27u, 0u, isPressed: true);
                Assert.True(host.StepFrameTick() > 0UL);

                // -------------------------------------------------------------
                // 6. Super+L Lock: full 24 KiB volatile wipe (16384..40959) including
                //    RamMessageBodiesOff (34560..38655) & RamContactsComposeModalOff (38656..38975)!
                // -------------------------------------------------------------
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u, ReadRamU32(host, 8));
                Assert.All(ReadRamSlice(host, 16384, 24576), static b => Assert.Equal(0, b));
            }

            // Ciphertext-only on-disk check on LBA 18 (Gordon's AEAD "HANT"): zero plaintext body leakage!
            var lba18 = new byte[4096];
            using (var fs = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Position = 18L * 4096L;
                fs.ReadExactly(lba18);
            }

            Assert.Equal(0x544E_4148u, BinaryPrimitives.ReadUInt32LittleEndian(lba18.AsSpan(0, 4)));
            Assert.DoesNotContain("Quarterly architecture sync", Encoding.Latin1.GetString(lba18), StringComparison.Ordinal);

            // --- SESSION 2: COLD REBOOT ON BRAND-NEW 16x16 SILICON — CROSS-PERSONA ISOLATION ---
            using var rebootHost = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0815_0016_1616_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));

            Assert.Equal(256, rebootHost.Chip.TileCount);
            var reboot = rebootHost.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
            Assert.True(reboot.Succeeded, reboot.ErrorReason);
            Assert.Equal(2u, ReadRamU32(rebootHost, 4)); // ColdReboot

            // Unlock Research (slot 1): ZERO leakage of Gordon's >100-char message or bodies!
            ClickAt(rebootHost, (rail.Row1X, rail.Row1Y));
            TypePassphraseAndSubmit(rebootHost, researchPass);
            Assert.Equal(0u, ReadRamU32(rebootHost, 8));
            Assert.DoesNotContain(ReadAllMessages(rebootHost), static m => m.FullBody.Contains("Quarterly architecture sync", StringComparison.Ordinal));

            // Lock Research & unlock Gordon (slot 0): Gordon's full 113-byte body + derived subject survive cold reboot!
            rebootHost.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
            Assert.True(rebootHost.StepFrameTick() > 0UL);
            ClickAt(rebootHost, (rail.Row0X, rail.Row0Y));
            TypePassphraseAndSubmit(rebootHost, gordonPass);
            Assert.Equal(0u, ReadRamU32(rebootHost, 8));
            Assert.Equal(1u, ReadRamU32(rebootHost, RamAnnotUiOff + 72));
            Assert.Equal(0u, ReadRamU32(rebootHost, RamAnnotUiOff + 76));

            var recovered = Assert.Single(ReadAllMessages(rebootHost), static m => m.FullBody == composedLongBody);
            Assert.Equal("Quarterly architecture...", recovered.Subject);
            Assert.Equal(0u, recovered.Collapsed); // Expanded state persisted cleanly across cold reboot!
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
    // GATE 16B: Live 2-Instance Real Loopback UDP PQ-FLIP Full-Body Delivery
    //           (Alice composes >90-byte message via slide-up modal -> encrypted
    //            PQ-FLIP delivers full body to Bob -> Bob expands ▸ inline!)
    // =========================================================================
    [Fact]
    public void R8_15_Gate16_LiveTwoInstance_LoopbackUdp_PqFlip_FullBodyDelivery_And_InlineExpand()
    {
        const int vpW = 960;
        const int vpH = 540;
        const string alicePass = "AliceUdpR815!16";
        const string bobPass = "BobUdpR815!16";
        const string longPqBody =
            "Post-quantum delivery verified over live loopback UDP. Expanding this inline body proves full text arrival!";
        var image = NativeOsAcceptanceTests.SharedImage;

        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: true,
            DeterministicEntropySeed: 0x0815_0016_AAAA_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            UdpPort: 0,
            EnableAutoUdpDiscovery: true,
            DeterministicEntropySeed: 0x0815_0016_BBBB_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        Assert.InRange(hostA.BoundUdpPort, NativeMachineHost.DefaultLocalDiscoveryPortStart, NativeMachineHost.DefaultLocalDiscoveryPortEnd);
        Assert.InRange(hostB.BoundUdpPort, NativeMachineHost.DefaultLocalDiscoveryPortStart, NativeMachineHost.DefaultLocalDiscoveryPortEnd);
        Assert.NotEqual(hostA.BoundUdpPort, hostB.BoundUdpPort);

        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        CreatePersonaViaFlowB(hostA, "Alice", alicePass);
        CreatePersonaViaFlowB(hostB, "Bob", bobPass);
        Assert.Equal(0u, ReadRamU32(hostA, 8));
        Assert.Equal(0u, ReadRamU32(hostB, 8));

        // 1. Pump autonomous HDP2 + PQ-FLIP StateEstablished + Mesh discovery over real loopback UDP!
        var sw = Stopwatch.StartNew();
        var discovered = false;
        for (var r = 0; r < 45 && sw.Elapsed < TimeSpan.FromMinutes(5); r++)
        {
            Thread.Sleep(5);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Thread.Sleep(5);
            Assert.True(hostB.StepFrameTick() > 0UL);

            if (ReadRamU32(hostA, 140) >= 1u
                && ReadRamU32(hostB, 140) >= 1u
                && ReadRamU32(hostA, 380) >= 1u
                && ReadRamU32(hostB, 380) >= 1u)
            {
                discovered = true;
                break;
            }
        }

        Assert.True(discovered, "Expected autonomous HDP2 + PQ-FLIP StateEstablished + remote Bob over real loopback UDP.");
        Assert.Equal("Bob", ReadRosterString(hostA, 13312, 0, 136, 8));

        // 2. Bob clicks "+ Invite" in Contacts slim header -> Alice drags Bob from Directory -> Personas onto Contacts
        //    and redeems Bob's single-use code over encrypted PQ-FLIP ("HIO1"/"HIO2") -> RECIPROCAL Contacts on BOTH!
        ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0)); // [+ Invite]
        Assert.Equal(1u, ReadRamU32(hostB, 38976));           // invite_active == 1
        var bobInviteCode = ReadAsciiString(hostB, 38976 + 32, (int)ReadRamU32(hostB, 38976 + 12));
        Assert.Equal(9, bobInviteCode.Length);

        InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(3u, ReadRamU32(hostA, RamDirUiOff + 4));

        DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0));
        ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0)); // [Offline Passphrase]
        ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0));
        TypeAscii(hostA, bobInviteCode);
        hostA.InjectKeyEvent(13u, 0u, isPressed: true);
        Assert.True(hostA.StepFrameTick() > 0UL); // Sends encrypted "HIO1"

        // Pump loopback UDP ticks until Bob verifies "HIO1", reciprocally adds Alice, and replies "HIO2" to Alice!
        sw.Restart();
        for (var r = 0; r < 20 && sw.Elapsed < TimeSpan.FromMinutes(2); r++)
        {
            Thread.Sleep(5);
            Assert.True(hostB.StepFrameTick() > 0UL);
            Thread.Sleep(5);
            Assert.True(hostA.StepFrameTick() > 0UL);
            if (ReadRamU32(hostA, RamContactsUiOff + 92) == 5u && ReadRamU32(hostB, RamContactsUiOff + 124) != 0u)
            {
                break;
            }
        }

        Assert.Equal(5u, ReadRamU32(hostA, RamContactsUiOff + 92)); // IntroResOfflineSucceeded!
        Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 0));  // Bob (cid=1) selected on Alice!
        Assert.Equal(1u, ReadRamU32(hostB, RamContactsUiOff + 0));  // Alice (cid=1) reciprocally added on Bob!

        // 3. Alice opens slide-up modal composer, waits until settled, types >90-byte message, and clicks [Send]!
        ClickAt(hostA, SurfacePx(contactsRect, 200.0, 490.0)); // slide_step == 1
        Assert.True(hostA.StepFrameTick() > 0UL); // slide_step == 2
        Assert.True(hostA.StepFrameTick() > 0UL); // slide_step == 3 (settled)
        Assert.Equal(3u, ReadRamU32(hostA, RamContactsComposeUiOff + 4));

        TypeAsciiChunked(hostA, longPqBody);
        Assert.Equal((uint)longPqBody.Length, ReadRamU32(hostA, RamContactsUiOff + 28));
        ClickAt(hostA, SurfacePx(contactsRect, 350.0, 488.0)); // [Send]
        Assert.Equal(0u, ReadRamU32(hostA, RamContactsComposeUiOff + 0));
        Assert.All(ReadRamSlice(hostA, RamContactsComposeModalOff, 256), static b => Assert.Equal(0, b));

        var sentOnA = Assert.Single(ReadAllMessages(hostA), static m => m.FullBody == longPqBody);
        Assert.Equal("Post-quantum delivery...", sentOnA.Subject);

        // 4. Pump loopback UDP ticks until Machine B (Bob) receives & ingests the full body over PQ-FLIP!
        var bobRxBeforeMsg = ReadRamU32(hostB, 144);
        sw.Restart();
        var delivered = false;
        for (var rx = 0; rx < 20 && sw.Elapsed < TimeSpan.FromMinutes(2); rx++)
        {
            Thread.Sleep(5);
            Assert.True(hostB.StepFrameTick() > 0UL);
            if (ReadRamU32(hostB, 144) > bobRxBeforeMsg)
            {
                delivered = true;
                break;
            }

            Thread.Sleep(5);
            Assert.True(hostA.StepFrameTick() > 0UL);
        }

        Assert.True(delivered, $"Expected Bob to receive encrypted PQ-FLIP full-body message (hostB flip_msgs_rx={ReadRamU32(hostB, 144)}).");
        Assert.Equal((ulong)sentOnA.MsgId, ReadRamU64(hostB, 152));

        // 5. Verify Bob's inbox contains Alice's full 107-byte body + auto-derived subject, collapsed (▸),
        //    and clicking ▸ on Bob's screen expands the full wrapped body inline with distinct pixels!
        var receivedOnB = Assert.Single(ReadAllMessages(hostB), static m => m.FullBody == longPqBody);
        Assert.Equal("Post-quantum delivery...", receivedOnB.Subject);
        Assert.Equal("Alice", receivedOnB.Sender);
        Assert.Equal(1u, receivedOnB.ContactId);
        Assert.Equal(1u, receivedOnB.Collapsed);

        var hashBobBefore = HashFrontBufferSurfaceRegion(hostB, contactsRect, 12.0, 260.0, 376.0, 420.0);
        // Row 1 on Bob (m0 welcome=25 -> y=240+25=265..290): click ▸ at (20, 275)!
        ClickAt(hostB, SurfacePx(contactsRect, 20.0, 275.0));
        Assert.Equal(0u, ReadMsgCollapsed(hostB, receivedOnB.Slot));
        Assert.True(ReadRamU32(hostB, 80) > 0u);
        var hashBobAfter = HashFrontBufferSurfaceRegion(hostB, contactsRect, 12.0, 260.0, 376.0, 420.0);
        Assert.NotEqual(hashBobBefore, hashBobAfter);
    }

    // =========================================================================
    // DEFECT 3 SECURITY NEGATIVE CONTROLS (On-Chip PQ-FLIP "HMSG" RX & TX):
    //   1. Unintroduced established peer ("Eve") sending AEAD-valid "HMSG"
    //      claiming wire sender="Alice" is REJECTED (zero message inserted
    //      into Alice's thread / zero Introduction Protocol bypass).
    //   2. Introduced peer ("Alice") sending AEAD-valid "HMSG" containing
    //      embedded 0x00 or control byte (0x07) is REJECTED; positive control
    //      with printable ASCII + '\n' and spoofed wire sender="SpoofName"
    //      is ACCEPTED into Alice's thread displaying local Zooko petname "Alice"!
    //   3. Sending a private message to unconnected Clara (peer_roster_idx =
    //      0xFFFF_FFFF) or mismatched seeded Alice transmits ZERO PQ-FLIP
    //      packets to unrelated established peer Bob (Bob receives 0 leaks!).
    // =========================================================================
    [Fact]
    public void R8_15_SecurityNegControls_HmsgSenderSpoof_ControlBytes_And_TxPeerLeakage_OnChip()
    {
        const int vpW = 960;
        const int vpH = 540;
        const ulong eveHw = 0x0248_4A00_0000_15E1UL;
        const ulong bobHw = 0x0248_4A00_0000_15B2UL;
        const ulong aliceHw = 0x0248_4A00_0000_15A3UL;
        var image = NativeOsAcceptanceTests.SharedImage;
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        // --- PART 1: Unintroduced peer "Eve" spoofing wire sender="Alice" -> MUST FAIL CLOSED! ---
        {
            var switchEb = new CapturingSwitchBackend();
            using var hostE = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                NicBackend: switchEb,
                NicHwAddr: eveHw,
                DeterministicEntropySeed: 0x0815_5EC1_EEEE_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));
            using var hostB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                NicBackend: switchEb,
                NicHwAddr: bobHw,
                DeterministicEntropySeed: 0x0815_5EC1_BBBB_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));

            Assert.True(hostE.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            CreatePersonaViaFlowB(hostE, "Eve", "EveSecR815!16");
            CreatePersonaViaFlowB(hostB, "Bob", "BobSecR815!16");

            for (var r = 0; r < 8; r++)
            {
                Assert.True(hostE.StepFrameTick() > 0UL);
                Assert.True(hostB.StepFrameTick() > 0UL);
                if (ReadRamU32(hostE, 140) >= 1u && ReadRamU32(hostB, 140) >= 1u && ReadRamU32(hostB, 380) >= 1u)
                {
                    break;
                }
            }

            Assert.Equal(1u, ReadRamU32(hostB, 140));
            Assert.Equal("Eve", ReadRosterString(hostB, 13312, 0, 136, 8));

            var slotOffB = RamFlipPeersOff;
            var bobRxKey = ReadRamSlice(hostB, slotOffB + 136, 32);
            var localSidB = ReadRamU64(hostB, slotOffB + 24);
            var rxSeqBase = ReadRamU64(hostB, slotOffB + 56);
            var nextCausal = ReadRamU64(hostB, slotOffB + 64);

            var spoofPt = BuildHmsgActorSendPlaintext(
                causalSeq: nextCausal,
                msgId: 901u,
                hhmm: 720u,
                bodyBytes: Encoding.ASCII.GetBytes("Spoofed from unintroduced Eve claiming Alice"),
                wireSender: "Alice");
            var spoofWire = SealFlipSessionPacket(bobRxKey, localSidB, rxSeqBase + 1UL, spoofPt);
            switchEb.InjectRawFrame(eveHw, bobHw, NicProtocolTags.Flip, spoofWire);
            Assert.True(hostB.StepFrameTick() > 0UL);

            // AEAD & causal delivery genuinely reached HMSG ingestion (flip_msgs_rx == 1),
            // yet Contacts strictly REJECTED the unintroduced peer (0 messages added)!
            Assert.Equal(1u, ReadRamU32(hostB, 144));
            Assert.Empty(ReadAllMessages(hostB));
            Assert.DoesNotContain(ReadAllMessages(hostB), static m => m.FullBody.Contains("Spoofed", StringComparison.Ordinal));
        }

        // --- PART 2 & 3: Introduced peer "Alice" <-> "Bob":
        //     (a) Embedded 0x00 & 0x07 control bytes REJECTED; printable + '\n' with spoofed wire sender ACCEPTED as "Alice"!
        //     (b) Sending to unconnected local contact Clara (peer_roster_idx = 0xFFFF_FFFF) leaks ZERO PQ-FLIP packets to Bob! ---
        {
            var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
            var rail = ComputeFlowBLeftRail(vpW, vpH);
            var switchAb = new CapturingSwitchBackend();
            using var hostA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                NicBackend: switchAb,
                NicHwAddr: aliceHw,
                DeterministicEntropySeed: 0x0815_5EC2_AAAA_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));
            using var hostB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                NicBackend: switchAb,
                NicHwAddr: bobHw,
                DeterministicEntropySeed: 0x0815_5EC2_BBBB_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));

            Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            CreatePersonaViaFlowB(hostA, "Alice", "AliceSecR815!16");
            // Enroll an unconnected local persona "Clara" on hostA for TX peer-leakage negative control!
            hostA.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
            InjectClick(hostA, (rail.NewBtnX, rail.NewBtnY));
            Assert.True(hostA.StepFrameTick() > 0UL);
            CreatePersonaViaFlowB(hostA, "Clara", "ClaraSecR815!16");
            hostA.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
            InjectClick(hostA, (rail.Row0X, rail.Row0Y));
            Assert.True(hostA.StepFrameTick() > 0UL);
            TypePassphraseAndSubmit(hostA, "AliceSecR815!16");

            CreatePersonaViaFlowB(hostB, "Bob", "BobSecR815!16");

            for (var r = 0; r < 10; r++)
            {
                Assert.True(hostA.StepFrameTick() > 0UL);
                Assert.True(hostB.StepFrameTick() > 0UL);
                if (ReadRamU32(hostA, 140) >= 1u && ReadRamU32(hostB, 140) >= 1u
                    && ReadRamU32(hostA, 380) >= 1u && ReadRamU32(hostB, 380) >= 1u)
                {
                    break;
                }
            }

            Assert.Equal("Bob", ReadRosterString(hostA, 13312, 0, 136, 8));
            Assert.Equal("Alice", ReadRosterString(hostB, 13312, 0, 136, 8));

            // Reciprocally introduce Alice <-> Bob via live "+ Invite" ("HIO1"/"HIO2") so Bob legitimately has Alice (cid=1)!
            ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0));
            var bobInvite = ReadAsciiString(hostB, 38976 + 32, (int)ReadRamU32(hostB, 38976 + 12));
            InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            Assert.True(hostA.StepFrameTick() > 0UL);
            DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0));
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0));
            ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0));
            TypeAscii(hostA, bobInvite);
            hostA.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(hostB, RamContactsUiOff + 0)); // Alice (cid=1) on Bob!
            Assert.Single(ReadAllMessages(hostB));                     // 1 welcome message ("Introduced Offline")

            var slotOffB = RamFlipPeersOff;
            var bobRxKey = ReadRamSlice(hostB, slotOffB + 136, 32);
            var localSidB = ReadRamU64(hostB, slotOffB + 24);
            var rxSeqBase = ReadRamU64(hostB, slotOffB + 56);
            var nextCausal = ReadRamU64(hostB, slotOffB + 64);
            var rxCountBefore = ReadRamU32(hostB, 144);

            // (2a) Embedded NUL (0x00) byte from introduced Alice -> REJECTED!
            var nulBody = Encoding.ASCII.GetBytes("HelloXWorld");
            nulBody[5] = 0x00;
            var nulPt = BuildHmsgActorSendPlaintext(nextCausal, 910u, 725u, nulBody, "Alice");
            switchAb.InjectRawFrame(aliceHw, bobHw, NicProtocolTags.Flip, SealFlipSessionPacket(bobRxKey, localSidB, rxSeqBase + 1UL, nulPt));
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.Equal(rxCountBefore + 1u, ReadRamU32(hostB, 144));
            Assert.Single(ReadAllMessages(hostB));

            // (2b) Embedded control byte 0x07 (BEL) from introduced Alice -> REJECTED!
            var belBody = Encoding.ASCII.GetBytes("AlertXMsg");
            belBody[5] = 0x07;
            var belPt = BuildHmsgActorSendPlaintext(nextCausal + 1UL, 911u, 726u, belBody, "Alice");
            switchAb.InjectRawFrame(aliceHw, bobHw, NicProtocolTags.Flip, SealFlipSessionPacket(bobRxKey, localSidB, rxSeqBase + 2UL, belPt));
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.Equal(rxCountBefore + 2u, ReadRamU32(hostB, 144));
            Assert.Single(ReadAllMessages(hostB));

            // (2c) Positive falsifiability control: printable ASCII + '\n' from introduced Alice with spoofed wire
            //      sender="Impostor" -> ACCEPTED into Alice's thread displaying local Zooko petname "Alice"!
            var validBody = "Clean line 1\nClean line 2";
            var okPt = BuildHmsgActorSendPlaintext(nextCausal + 2UL, 912u, 727u, Encoding.ASCII.GetBytes(validBody), "Impostor");
            switchAb.InjectRawFrame(aliceHw, bobHw, NicProtocolTags.Flip, SealFlipSessionPacket(bobRxKey, localSidB, rxSeqBase + 3UL, okPt));
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.Equal(rxCountBefore + 3u, ReadRamU32(hostB, 144));
            var accepted = Assert.Single(ReadAllMessages(hostB), m => m.FullBody == validBody);
            Assert.Equal(1u, accepted.ContactId);
            Assert.Equal("Alice", accepted.Sender);

            // (3) TX Wrong-Peer Leakage Negative Control:
            //     Introduce unconnected local Clara (cid=2, peer_roster_idx=0xFFFF_FFFF) on hostA,
            //     then send a private message to Clara -> ZERO PQ-FLIP SessionData packets transmitted to Bob!
            ClickAt(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0)); // Scope: Mesh -> All (Alice=0, Bob=1, Clara=2)
            DragBetween(hostA, SurfacePx(dirRect, 120.0, 166.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0));
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0));
            hostA.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: Encoding.ASCII.GetBytes("clara-local-only"));
            ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0));
            TypeAscii(hostA, "clara-local-only");
            hostA.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(2u, ReadRamU32(hostA, RamContactsUiOff + 0)); // Clara (cid=2) selected!

            var bobRxBeforeTx = ReadRamU32(hostB, 144);
            switchAb.CapturedFrames.Clear();

            ClickAt(hostA, SurfacePx(contactsRect, 200.0, 490.0)); // Open modal
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.True(hostA.StepFrameTick() > 0UL);
            TypeAscii(hostA, "Private note strictly for Clara");
            ClickAt(hostA, SurfacePx(contactsRect, 350.0, 488.0)); // [Send]
            Assert.Contains(ReadAllMessages(hostA), static m => m.ContactId == 2u && m.FullBody == "Private note strictly for Clara");

            for (var t = 0; t < 4; t++)
            {
                Assert.True(hostB.StepFrameTick() > 0UL);
                Assert.True(hostA.StepFrameTick() > 0UL);
            }

            Assert.DoesNotContain(
                switchAb.CapturedFrames,
                static f => f.SrcHw == aliceHw && f.Proto == NicProtocolTags.Flip && f.Payload.Length >= 4 && f.Payload[3] == 4);
            Assert.Equal(bobRxBeforeTx, ReadRamU32(hostB, 144));
            Assert.DoesNotContain(ReadAllMessages(hostB), static m => m.FullBody.Contains("Clara", StringComparison.Ordinal));
        }
    }

    private static byte[] BuildHmsgActorSendPlaintext(ulong causalSeq, uint msgId, uint hhmm, byte[] bodyBytes, string wireSender)
    {
        var senderBytes = Encoding.ASCII.GetBytes(wireSender);
        var bodyLen = (uint)(16 + bodyBytes.Length + senderBytes.Length);
        var innerLen = 32u + bodyLen;
        var buf = new byte[8 + innerLen];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0020u); // InnerActorSend
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), innerLen);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), 100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), causalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 0x484D_5347_0000_0001UL); // "HMSG"
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), msgId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x4753_4D48u);
        var meta = (uint)bodyBytes.Length | ((uint)senderBytes.Length << 8) | ((hhmm & 0xFFFFu) << 16);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), meta);
        bodyBytes.CopyTo(buf.AsSpan(56));
        senderBytes.CopyTo(buf.AsSpan(56 + bodyBytes.Length));
        return buf;
    }

    private static byte[] SealFlipSessionPacket(ReadOnlySpan<byte> key, ulong sessionId, ulong packetSeq, ReadOnlySpan<byte> plaintext)
    {
        var wire = new byte[32 + plaintext.Length + 16];
        var hdr = wire.AsSpan(0, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], 0x0001_4648u | (4u << 24)); // "HF" | v1 | PktSessionData(4)
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 1u | (8u << 16));          // FlagEncrypted(1) | hop_limit(8)
        BinaryPrimitives.WriteUInt64LittleEndian(hdr[8..16], sessionId);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr[16..24], packetSeq);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[24..26], (ushort)plaintext.Length);

        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..12], packetSeq);

        using var aead = new ChaCha20Poly1305(key);
        aead.Encrypt(nonce, plaintext, wire.AsSpan(32, plaintext.Length), wire.AsSpan(32 + plaintext.Length, 16), hdr);
        return wire;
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
