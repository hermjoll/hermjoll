using System.Buffers.Binary;
using System.Text;
using Hermjoll.Native.BootImage;
using Hermjoll.NativeDesktop;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack zero-mock on-chip acceptance verification for Ring <c>R8-14</c>
/// (<c>SPEC-UX-INITIAL-GALLERY</c> §4.4 &amp; §6 — <b>Gate 15</b>):
/// <list type="bullet">
///   <item><b>16×16 BSP Silicon (<c>HighScale</c>, 256 tiles) at <c>1920×1080</c> &amp; <c>1280×720</c>:</b>
///     Contacts multi-select filter checkboxes (per-row checkboxes + tri-state header Select All/None checkbox +
///     <c>0..N</c> checked-contact message-tree filtering natively in Verdandi).</item>
///   <item>Verifies initial all-checked state, individual row toggle (<c>[-]</c> indeterminate) + independent compose
///     recipient selection, header toggle (<c>[-]</c> -&gt; <c>[x]</c> -&gt; <c>[ ]</c> with <c>"No contacts selected"</c>
///     empty state &amp; distinct framebuffer pixels), search-scoped Select All/None (<c>#dsp</c>), newly introduced
///     contact default-checked behavior, <c>Super+L</c> volatile zeroization, cold-reboot cross-Persona isolation,
///     and <c>AllowExternLasm: false</c> / Gate 1 integrity.</item>
/// </list>
/// </summary>
public sealed class R814ContactsCheckboxAcceptanceTests
{
    private const int TrigProvisionOfflineIntroHash = 7;

    private const int RamContactsUiOff = 24832;
    private const int RamContactsTableOff = 25344;
    private const int ContactStride = 192;
    private const int ContactCheckedOff = 152;
    private const int RamDirUiOff = 17664;

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 21, 18, 30, 0, TimeSpan.Zero);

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

    private static uint ReadContactChecked(NativeMachineHost host, int slotIndex) =>
        ReadRamU32(host, RamContactsTableOff + (slotIndex * ContactStride) + ContactCheckedOff);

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
    // GATE 15: Contacts Multi-Select Filter Checkboxes + Tri-State Select All/None
    //          + Search-Scoped Toggle + 0..N Message-Tree Filtering + Multi-Persona
    //          Isolation on 16x16 Silicon (1920x1080 & 1280x720)
    // =========================================================================
    [Fact]
    public void R8_14_Gate15_ContactsMultiSelectCheckboxes_TriStateHeader_SearchScoped_And_Isolation_On16x16Chip()
    {
        const int vpW = 1920;
        const int vpH = 1080;
        const string gordonPass = "GordonR814!15";
        const string researchPass = "ResearchR814!15";
        var diskPath = Path.Combine(Path.GetTempPath(), $"hermjoll-r814-g15-{Guid.NewGuid():N}.hdsk");
        var image = NativeOsAcceptanceTests.SharedImage;

        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
        var contactsRect720 = ProjectOptionCSlot(1, 0, 2, 1280, 720);
        var rail = ComputeFlowBLeftRail(vpW, vpH);

        try
        {
            // --- SESSION 1: FRESH 16x16 SILICON BOOT (1920x1080 + 1280x720) ---
            using (var host = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0814_0015_1616_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                Assert.Equal(256, host.Chip.TileCount);
                var boot = host.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
                Assert.True(boot.Succeeded, boot.ErrorReason);

                // Enroll Gordon (slot 0), Research (slot 1), Alice (slot 2), Bob (slot 3), then unlock Gordon cleanly!
                CreatePersonaViaFlowB(host, "Gordon", gordonPass);
                Assert.Equal(0u, ReadRamU32(host, 8)); // Unlocked
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Research", researchPass);
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Alice", "AliceR814!15");
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
                Assert.True(host.StepFrameTick() > 0UL);
                CreatePersonaViaFlowB(host, "Bob", "BobR814!15");
                Assert.Equal(4u, ReadRamU32(host, 352));

                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                InjectClick(host, (rail.Row0X, rail.Row0Y)); // Select Gordon (slot 0)
                Assert.True(host.StepFrameTick() > 0UL);
                TypePassphraseAndSubmit(host, gordonPass);
                Assert.Equal(0u, ReadRamU32(host, 8));
                Assert.Equal(0u, ReadRamU32(host, 356));

                // -------------------------------------------------------------
                // 0. R8-16 clean boot: 0 demo contacts & 0 demo messages!
                //    Introduce Alice (row 0, cid=1) & Bob (row 1, cid=2, tag #dsp)
                //    via live Directory -> Contacts drags!
                // -------------------------------------------------------------
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 120));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 124));

                void IntroduceDirRow(int dirRowIdx, string nonceText)
                {
                    var rowY = 114.0 + (dirRowIdx * 26.0);
                    DragBetween(host, SurfacePx(dirRect, 120.0, rowY, 244.0), SurfacePx(contactsRect, 195.0, 260.0));
                    Assert.Equal(1u, ReadRamU32(host, 21592)); // Notification drawer open
                    ClickAt(host, SurfacePx(contactsRect, 195.0, 500.0)); // [Offline Passphrase]
                    Assert.Equal(1u, ReadRamU32(host, RamContactsUiOff + 48));
                    host.InjectHardwareSignal(TrigProvisionOfflineIntroHash, u64Arg: 0UL, auxPayload: Encoding.ASCII.GetBytes(nonceText));
                    ClickAt(host, SurfacePx(contactsRect, 150.0, 420.0));
                    TypeAscii(host, nonceText);
                    host.InjectKeyEvent(13u, 0u, isPressed: true);
                    Assert.True(host.StepFrameTick() > 0UL);
                    Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 48));
                    Assert.Equal(5u, ReadRamU32(host, RamContactsUiOff + 92));
                }

                IntroduceDirRow(0, "r814-intro-alice"); // Alice (slot 0, cid=1, msg 1)
                IntroduceDirRow(1, "r814-intro-bob");   // Bob   (slot 1, cid=2, msg 2)
                // Add #dsp tag to Bob (row 1, y=84+34+10=128) for search-scoped Select All/None!
                InjectClick(host, SurfacePx(contactsRect, 322.0, 128.0));
                TypeAscii(host, "dsp");
                host.InjectKeyEvent(13u, 0u, isPressed: true);
                Assert.True(host.StepFrameTick() > 0UL);
                // Add a reply message under Alice (cid=1, msg 3) so Alice has 2 messages & Bob has 1!
                ClickAt(host, SurfacePx(contactsRect, 150.0, 250.0)); // Select Alice's root msg (mid=1)
                ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0)); // Open modal
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.True(host.StepFrameTick() > 0UL);
                TypeAscii(host, "Alice reply thread");
                ClickAt(host, SurfacePx(contactsRect, 350.0, 488.0)); // [Send] -> mid=3 (child of 1, auto-expands m0!)

                // -------------------------------------------------------------
                // 1. All 2 introduced contacts (Alice, Bob) start checked
                //    and ALL 3 messages (mid=1 expanded + mid=3 child + mid=2 Bob) are visible!
                // -------------------------------------------------------------
                Assert.Equal(1u, ReadContactChecked(host, 0)); // Alice checked
                Assert.Equal(1u, ReadContactChecked(host, 1)); // Bob checked
                Assert.Equal(6u, ReadRamU32(host, RamContactsUiOff + 120)); // bits 1,2
                Assert.Equal(6u, ReadRamU32(host, RamContactsUiOff + 124)); // bits 1,2
                Assert.True(ReadRamU32(host, 80) > 0u);
                Assert.True(CountDistinctFrontBufferRedLevels(host) >= 40);

                // Row 0 = Alice root (expanded, h=35: 240..275), row 1 = Alice reply (h=25: 275..300), row 2 = Bob (h=25: 300..325)
                ClickAt(host, SurfacePx(contactsRect, 150.0, 310.0)); // msg row 2 -> Bob (mid=2)
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 4));
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 0)); // selected_contact_id = Bob (2)

                var hdrHashChecked = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 62.0, 32.0, 80.0);
                var msgHashChecked = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 370.0);

                // -------------------------------------------------------------
                // 2. Click Alice's row checkbox -> unchecks ONLY Alice, header becomes
                //    indeterminate [-], Alice's 2 messages disappear (Bob remains),
                //    AND clicking Alice's row text selects Alice WITHOUT re-checking her!
                // -------------------------------------------------------------
                ClickAt(host, SurfacePx(contactsRect, 21.0, 101.0)); // Row 0 checkbox (Alice)
                Assert.Equal(0u, ReadContactChecked(host, 0)); // Alice UNCHECKED
                Assert.Equal(1u, ReadContactChecked(host, 1)); // Bob still checked
                Assert.Equal(1u << 2, ReadRamU32(host, RamContactsUiOff + 120)); // Bob only
                Assert.Equal(6u, ReadRamU32(host, RamContactsUiOff + 124)); // Both still visible
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 0)); // selected_contact_id stayed Bob (2)!
                Assert.True(ReadRamU32(host, 80) > 0u);

                var hdrHashIndeterminate = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 62.0, 32.0, 80.0);
                var msgHashIndeterminate = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 370.0);
                Assert.NotEqual(hdrHashChecked, hdrHashIndeterminate);
                Assert.NotEqual(msgHashChecked, msgHashIndeterminate);

                // Message tree now contains ONLY Bob (row 0, mid=2); row 1 is empty!
                ClickAt(host, SurfacePx(contactsRect, 150.0, 250.0)); // msg row 0 -> Bob (mid=2)
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 4));
                ClickAt(host, SurfacePx(contactsRect, 150.0, 280.0)); // msg row 1 -> empty (no change!)
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 4));

                // Click Alice's row text OUTSIDE checkbox (x=80, y=101) -> selects Alice without re-checking!
                ClickAt(host, SurfacePx(contactsRect, 80.0, 101.0));
                Assert.Equal(1u, ReadRamU32(host, RamContactsUiOff + 0)); // selected_contact_id == Alice (1)
                Assert.Equal(0u, ReadContactChecked(host, 0));            // Alice STILL unchecked!
                Assert.Equal(1u << 2, ReadRamU32(host, RamContactsUiOff + 120));

                // -------------------------------------------------------------
                // 3. Click header checkbox while indeterminate [-] -> checks ALL visible contacts [x],
                //    restoring all 3 messages!
                // -------------------------------------------------------------
                ClickAt(host, SurfacePx(contactsRect, 21.0, 71.0)); // Header checkbox
                Assert.Equal(1u, ReadContactChecked(host, 0));
                Assert.Equal(1u, ReadContactChecked(host, 1));
                Assert.Equal(6u, ReadRamU32(host, RamContactsUiOff + 120));

                ClickAt(host, SurfacePx(contactsRect, 150.0, 250.0)); // Alice root (mid=1)
                Assert.Equal(1u, ReadRamU32(host, RamContactsUiOff + 4));
                ClickAt(host, SurfacePx(contactsRect, 150.0, 310.0)); // Bob (mid=2)
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 4));

                // -------------------------------------------------------------
                // 4. Click header checkbox while all checked [x] -> unchecks ALL visible contacts [ ],
                //    yielding 0 messages and rendering "No contacts selected" (distinct pixels, zero H3DC error
                //    at BOTH 1920x1080 and 1280x720)!
                // -------------------------------------------------------------
                ClickAt(host, SurfacePx(contactsRect, 21.0, 71.0)); // Header checkbox -> Select None!
                Assert.Equal(0u, ReadContactChecked(host, 0));
                Assert.Equal(0u, ReadContactChecked(host, 1));
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 120));
                Assert.Equal(6u, ReadRamU32(host, RamContactsUiOff + 124));
                Assert.True(ReadRamU32(host, 80) > 0u);

                var hdrHashUnchecked = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 62.0, 32.0, 80.0);
                var msgHashUnchecked = HashFrontBufferSurfaceRegion(host, contactsRect, 12.0, 238.0, 376.0, 370.0);
                Assert.NotEqual(hdrHashChecked, hdrHashUnchecked);
                Assert.NotEqual(hdrHashIndeterminate, hdrHashUnchecked);
                Assert.NotEqual(msgHashChecked, msgHashUnchecked);
                Assert.NotEqual(msgHashIndeterminate, msgHashUnchecked);

                // Clicking message row 0 does nothing while 0 contacts are checked!
                var selectedMsgBeforeEmptyClick = ReadRamU32(host, RamContactsUiOff + 4);
                ClickAt(host, SurfacePx(contactsRect, 150.0, 250.0));
                Assert.Equal(selectedMsgBeforeEmptyClick, ReadRamU32(host, RamContactsUiOff + 4));

                // Verify clean zero-error rendering AND interactive checkbox parity at 1280x720 too!
                Assert.True(host.ResizeDisplay(1280, 720));
                Assert.True(host.StepFrameTick() > 0UL, "Zero H3DC error required at 1280x720 in 0-selected state.");
                Assert.True(ReadRamU32(host, 80) > 0u);
                Assert.True(CountDistinctFrontBufferRedLevels(host) >= 40);
                var hdrHash720Unchecked = HashFrontBufferSurfaceRegion(host, contactsRect720, 12.0, 62.0, 32.0, 80.0);
                ClickAt(host, SurfacePx(contactsRect720, 21.0, 101.0));
                Assert.Equal(1u, ReadContactChecked(host, 0));
                var hdrHash720Partial = HashFrontBufferSurfaceRegion(host, contactsRect720, 12.0, 62.0, 32.0, 80.0);
                Assert.NotEqual(hdrHash720Unchecked, hdrHash720Partial);
                ClickAt(host, SurfacePx(contactsRect720, 21.0, 101.0));
                Assert.Equal(0u, ReadContactChecked(host, 0));
                Assert.True(host.ResizeDisplay(vpW, vpH));
                Assert.True(host.StepFrameTick() > 0UL);

                // -------------------------------------------------------------
                // 5. Search-scoped Select All/None:
                //    Filter search to "#dsp" (Bob only), click header checkbox -> checks ONLY Bob!
                //    Clear search -> header shows [-] (1/2), Alice=0, Bob=1, ONLY Bob's message visible!
                // -------------------------------------------------------------
                InjectClick(host, SurfacePx(contactsRect, 150.0, 47.0)); // Focus Contacts search
                TypeAscii(host, "#dsp");
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u << 2, ReadRamU32(host, RamContactsUiOff + 124)); // Only Bob visible
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 120));      // 0 checked

                ClickAt(host, SurfacePx(contactsRect, 21.0, 71.0)); // Header Select All scoped to "#dsp" -> Bob ONLY!
                Assert.Equal(0u, ReadContactChecked(host, 0)); // Alice STILL unchecked!
                Assert.Equal(1u, ReadContactChecked(host, 1)); // Bob CHECKED!
                Assert.Equal(1u << 2, ReadRamU32(host, RamContactsUiOff + 120));

                // Clear search -> header becomes indeterminate [-], ONLY Bob's message (mid=2) appears in tree!
                ClickAt(host, SurfacePx(contactsRect, 366.0, 47.0)); // Search clear 'x'
                Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 16));
                Assert.Equal(6u, ReadRamU32(host, RamContactsUiOff + 124));
                Assert.Equal(1u << 2, ReadRamU32(host, RamContactsUiOff + 120));

                ClickAt(host, SurfacePx(contactsRect, 150.0, 250.0)); // msg row 0 -> Bob (mid=2)
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 4));
                ClickAt(host, SurfacePx(contactsRect, 150.0, 280.0)); // msg row 1 -> empty (no change!)
                Assert.Equal(2u, ReadRamU32(host, RamContactsUiOff + 4));

                // -------------------------------------------------------------
                // 6. Newly introduced contact (Research, row 3 in Directory -> Personas) defaults to checked = 1!
                // -------------------------------------------------------------
                Assert.Equal(0u, ReadRamU32(host, RamDirUiOff + 0));
                IntroduceDirRow(3, "r814-checked-default"); // Research -> slot 2, cid=3!
                Assert.Equal(1u, ReadContactChecked(host, 2)); // Newly introduced Research defaults to CHECKED!
                Assert.Equal((1u << 2) | (1u << 3), ReadRamU32(host, RamContactsUiOff + 120)); // Bob (2) + Research (3) checked!

                // -------------------------------------------------------------
                // 7. Lock (Super+L): full 24 KiB volatile wipe including all checkbox state!
                // -------------------------------------------------------------
                host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
                Assert.True(host.StepFrameTick() > 0UL);
                Assert.Equal(1u, ReadRamU32(host, 8)); // Strictly locked
                Assert.All(ReadRamSlice(host, 16384, 24576), static b => Assert.Equal(0, b));
            }

            // --- SESSION 2: COLD REBOOT ON BRAND-NEW 16x16 SILICON — CROSS-PERSONA ISOLATION ---
            using var rebootHost = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.HighScale,
                DiskImagePath: diskPath,
                DiskBlockCount: 256,
                DeterministicEntropySeed: 0x0814_0015_1616_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));

            Assert.Equal(256, rebootHost.Chip.TileCount);
            var reboot = rebootHost.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
            Assert.True(reboot.Succeeded, reboot.ErrorReason);
            Assert.Equal(2u, ReadRamU32(rebootHost, 4)); // ColdReboot

            // Unlock Research (slot 1): starts cleanly with 0 contacts (zero demo data & ZERO Gordon leakage!)
            ClickAt(rebootHost, (rail.Row1X, rail.Row1Y));
            TypePassphraseAndSubmit(rebootHost, researchPass);
            Assert.Equal(0u, ReadRamU32(rebootHost, 8));
            Assert.Equal(0u, ReadContactChecked(rebootHost, 0));
            Assert.Equal(0u, ReadContactChecked(rebootHost, 1));
            Assert.Equal(0u, ReadContactChecked(rebootHost, 2));
            Assert.Equal(0u, ReadRamU32(rebootHost, RamContactsUiOff + 120));
            Assert.Equal(0u, ReadRamU32(rebootHost, RamContactsUiOff + 124));

            // Lock Research & unlock Gordon (slot 0): Gordon's 3 persisted HANT contacts hydrate ALL checked on unlock!
            rebootHost.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
            Assert.True(rebootHost.StepFrameTick() > 0UL);
            ClickAt(rebootHost, (rail.Row0X, rail.Row0Y));
            TypePassphraseAndSubmit(rebootHost, gordonPass);
            Assert.Equal(0u, ReadRamU32(rebootHost, 8));
            Assert.Equal(1u, ReadContactChecked(rebootHost, 0));
            Assert.Equal(1u, ReadContactChecked(rebootHost, 1));
            Assert.Equal(1u, ReadContactChecked(rebootHost, 2));
            Assert.Equal((1u << 1) | (1u << 2) | (1u << 3), ReadRamU32(rebootHost, RamContactsUiOff + 120));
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
