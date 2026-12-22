using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.Native.BootImage;
using Hermjoll.NativeDesktop;
using Laeradr.Peripherals.Nic;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack zero-mock on-chip acceptance verification for Ring <c>R8-16</c>
/// (<b>Gate 17</b> — Live Directory-to-Contacts Drag-and-Drop, Zero Demo Contacts,
/// and Live Peer-to-Peer <c>+ Invite</c> / <c>"HIO1"</c> / <c>"HIO2"</c> Introduction):
/// <list type="bullet">
///   <item>Clean <c>0</c>-contact / <c>0</c>-message boot on <c>16×16</c> silicon (<c>1920×1080</c> &amp; <c>1280×720</c>),
///     disabled resting compose bar when empty, high-rate pointer-move coalescing (<c>120</c> moves + <c>EventPointerUp</c>
///     in a single tick never drops release), self-drop guard (<c>0x8411</c>), locked-local fail-closed refusal,
///     and already-unlocked local Persona direct add (<c>IntroResLocalUnlocked</c>).</item>
///   <item>Live 2-instance real loopback UDP PQ-FLIP peer-to-peer <c>+ Invite</c> (<c>xxxx-xxxx</c>),
///     wrong-code rejection, case-insensitive uppercase code redemption, encrypted <c>"HIO1"</c>/<c>"HIO2"</c>
///     reciprocal contact addition with bound 256-bit <c>persona_id</c>, bidirectional <c>"HMSG"</c> delivery,
///     <c>Super+L</c> 24 KiB volatile wipe, and cold-reboot <c>"HANT"</c> persistence + post-reboot messaging.</item>
///   <item>Cryptographic &amp; protocol security negative controls: unsolicited <c>"HIO2"</c> ignored,
///     wrong-peer <c>"HIO2"</c> rejected by <c>node_id</c> binding, single-use <c>"HIO1"</c> replay rejected,
///     and 5-wrong-attempt remote invite lockout burn.</item>
/// </list>
/// </summary>
public sealed class R816LiveDirectoryContactsAcceptanceTests
{
    private const int RamLocalRosterOff = 10240;
    private const int RamRemoteRosterOff = 13312;
    private const int RosterStride = 320;
    private const int RamSysUiOff = 16384;
    private const int RamDirUiOff = 17664;
    private const int RamDragStateOff = 19968;
    private const int RamContactsUiOff = 24832;
    private const int RamOfflinePassOff = 25024;
    private const int RamContactsTableOff = 25344;
    private const int ContactStride = 192;
    private const int ContactPersonaIdOff = 160;
    private const int RamMessagesOff = 27648;
    private const int MessageStride = 160;
    private const int RamMessageBodiesOff = 34560;
    private const int MessageBodyStride = 256;
    private const int RamContactsComposeUiOff = 38912;
    private const int RamOfflineInviteOff = 38976;
    private const int RamFlipPeersOff = 4096;
    private const int FlipPeerStride = 320;

    private const string InviteAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 22, 1, 0, 0, TimeSpan.Zero);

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

    private static string ReadAsciiString(NativeMachineHost host, int offset, int len)
    {
        if (len <= 0)
        {
            return string.Empty;
        }

        return Encoding.ASCII.GetString(ReadRamSlice(host, offset, len));
    }

    private static string ReadRosterString(NativeMachineHost host, int rosterBase, int slot, int strOff, int lenOff)
    {
        var baseOff = rosterBase + (slot * RosterStride);
        var len = (int)Math.Min(ReadRamU32(host, baseOff + lenOff), 24u);
        return ReadAsciiString(host, baseOff + strOff, len);
    }

    private static byte[] ReadRosterPersonaId(NativeMachineHost host, int rosterBase, int slot) =>
        ReadRamSlice(host, rosterBase + (slot * RosterStride) + 40, 32);

    private static byte[] ReadContactPersonaId(NativeMachineHost host, int contactSlot) =>
        ReadRamSlice(host, RamContactsTableOff + (contactSlot * ContactStride) + ContactPersonaIdOff, 32);

    private static List<(int Slot, uint ContactId, string Petname, string Domain, uint IntroFlags, byte[] PersonaId)> ReadAllContacts(NativeMachineHost host)
    {
        var list = new List<(int, uint, string, string, uint, byte[])>();
        for (var i = 0; i < 12; i++)
        {
            var off = RamContactsTableOff + (i * ContactStride);
            if (ReadRamU32(host, off) == 0u)
            {
                continue;
            }

            var cid = ReadRamU32(host, off + 4);
            var plen = (int)Math.Min(ReadRamU32(host, off + 24), 24u);
            var dlen = (int)Math.Min(ReadRamU32(host, off + 28), 24u);
            var name = ReadAsciiString(host, off + 32, plen);
            var dom = ReadAsciiString(host, off + 56, dlen);
            var iflags = ReadRamU32(host, off + 144);
            var pid = ReadContactPersonaId(host, i);
            list.Add((i, cid, name, dom, iflags, pid));
        }

        return list;
    }

    private static List<(int Slot, uint MsgId, uint ContactId, uint Collapsed, string Sender, string FullBody)> ReadAllMessages(NativeMachineHost host)
    {
        var list = new List<(int, uint, uint, uint, string, string)>();
        for (var i = 0; i < 16; i++)
        {
            var off = RamMessagesOff + (i * MessageStride);
            if (ReadRamU32(host, off) == 0u)
            {
                continue;
            }

            var mid = ReadRamU32(host, off + 4);
            var cid = ReadRamU32(host, off + 12);
            var collapsed = ReadRamU32(host, off + 20);
            var slen = (int)Math.Min(ReadRamU32(host, off + 136), 20u);
            var sender = ReadAsciiString(host, off + 140, slen);
            var bBuf = ReadRamSlice(host, RamMessageBodiesOff + (i * MessageBodyStride), MessageBodyStride);
            var blen = (int)bBuf[0];
            var body = blen > 0 ? Encoding.ASCII.GetString(bBuf, 1, blen) : string.Empty;
            list.Add((i, mid, cid, collapsed, sender, body));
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
        for (var i = 0; i < text.Length; i += 28)
        {
            var chunk = text.Substring(i, Math.Min(28, text.Length - i));
            TypeAscii(host, chunk);
            Assert.True(host.StepFrameTick() > 0UL);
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
        host.InjectKeyEvent(9u, 0u, isPressed: true);
        host.InjectKeyEvent(9u, 0u, isPressed: true);
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(9u, 0u, isPressed: true);
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(13u, 0u, isPressed: true);
        Assert.True(host.StepFrameTick() > 0UL);
        Assert.True(host.StepFrameTick() > 0UL);
    }

    private static void InjectClick(NativeMachineHost host, (int X, int Y) pt)
    {
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, pt.X, pt.Y, buttons: 1u);
        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, pt.X, pt.Y, buttons: 0u);
    }

    private static void ClickAt(NativeMachineHost host, (int X, int Y) pt)
    {
        InjectClick(host, pt);
        Assert.True(host.StepFrameTick() > 0UL);
    }

    private static void HighRateDragBetween(NativeMachineHost host, (int X, int Y) from, (int X, int Y) to, int moveSteps)
    {
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, from.X, from.Y, buttons: 1u);
        var prevX = from.X;
        var prevY = from.Y;
        for (var i = 1; i <= moveSteps; i++)
        {
            var t = i / (double)moveSteps;
            var nx = from.X + (int)Math.Round((to.X - from.X) * t);
            var ny = from.Y + (int)Math.Round((to.Y - from.Y) * t);
            host.InjectPointerEvent(NativeMachineHost.EventPointerMove, nx, ny, buttons: 1u, dx: nx - prevX, dy: ny - prevY);
            prevX = nx;
            prevY = ny;
        }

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
        var xMin = Math.Clamp(p0.X, 0, (int)mode.Width - 1);
        var xMax = Math.Clamp(p1.X, xMin + 1, (int)mode.Width);
        var yMin = Math.Clamp(p0.Y, 0, (int)mode.Height - 1);
        var yMax = Math.Clamp(p1.Y, yMin + 1, (int)mode.Height);
        var strideBytes = (int)mode.StrideBytes;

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

    private static byte[] ComputeOfflineIntroHash(string code)
    {
        var prefix = Encoding.ASCII.GetBytes("HERMJOLL-OFFLINE-INTRO-V1\0");
        var combined = new byte[prefix.Length + code.Length];
        prefix.CopyTo(combined, 0);
        for (var i = 0; i < code.Length; i++)
        {
            var b = (byte)code[i];
            if (b is >= (byte)'A' and <= (byte)'Z')
            {
                b = (byte)(b + 32);
            }

            combined[prefix.Length + i] = b;
        }

        return SHA256.HashData(combined);
    }

    private static byte[] BuildHio1Plaintext(ulong causalSeq, ReadOnlySpan<byte> claimHash)
    {
        const uint bodyLen = 48u;
        const uint innerLen = 32u + bodyLen;
        var buf = new byte[8 + innerLen];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0020u); // InnerActorSend
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), innerLen);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), 100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), causalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 0x4849_4F31_0000_0001UL); // "HIO1"
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), 0x314F_4948UL);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x314F_4948u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), 0u);
        claimHash.CopyTo(buf.AsSpan(56, 32));
        return buf;
    }

    private static byte[] BuildHio2Plaintext(ulong causalSeq, uint status, uint claimNonce = 1u)
    {
        const uint bodyLen = 16u;
        const uint innerLen = 32u + bodyLen;
        var buf = new byte[8 + innerLen];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0020u); // InnerActorSend
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), innerLen);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), 100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), causalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 0x4849_4F32_0000_0001UL); // "HIO2"
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), status | ((ulong)(claimNonce & 0x00FF_FFFFu) << 32));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x324F_4948u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), status);
        return buf;
    }

    private static byte[] SealFlipSessionPacket(ReadOnlySpan<byte> key, ulong sessionId, ulong packetSeq, ReadOnlySpan<byte> plaintext)
    {
        var wire = new byte[32 + plaintext.Length + 16];
        var hdr = wire.AsSpan(0, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], 0x0001_4648u | (4u << 24));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 1u | (8u << 16));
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

    private static int FindPeerSlotByNodeId(NativeMachineHost host, ReadOnlySpan<byte> expectedNodeId)
    {
        for (var i = 0; i < 4; i++)
        {
            var off = RamFlipPeersOff + (i * FlipPeerStride);
            if (ReadRamU32(host, off) == 0u)
            {
                continue;
            }

            var nid = ReadRamSlice(host, off + 72, 32);
            if (nid.AsSpan().SequenceEqual(expectedNodeId))
            {
                return i;
            }
        }

        return -1;
    }

    // =========================================================================
    // GATE 17A: Clean Zero-Demo Boot, 120-Move High-Rate Coalesced Drag,
    //           Self-Drop Guard (0x8411), Locked-Local Fail-Closed Refusal,
    //           and Already-Unlocked Local Persona Direct Add on 16x16 Silicon
    // =========================================================================
    [Fact]
    public void R8_16_Gate17_ZeroDemoBoot_HighRateDragCoalesce_SelfGuard_And_LocalUnlockedIntro_On16x16Chip()
    {
        const int vpW = 1920;
        const int vpH = 1080;
        const string gordonPass = "GordonR816!17";
        const string workPass = "WorkR816!17";
        var image = NativeOsAcceptanceTests.SharedImage;

        var sysRect = ProjectOptionCSlot(-1, 0, 1, vpW, vpH);
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
        var rail = ComputeFlowBLeftRail(vpW, vpH);

        using var host = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.HighScale,
            DeterministicEntropySeed: 0x0816_0017_1616_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        Assert.Equal(256, host.Chip.TileCount);
        var boot = host.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor);
        Assert.True(boot.Succeeded, boot.ErrorReason);

        CreatePersonaViaFlowB(host, "Gordon", gordonPass);
        host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
        InjectClick(host, (rail.NewBtnX, rail.NewBtnY));
        Assert.True(host.StepFrameTick() > 0UL);
        CreatePersonaViaFlowB(host, "Work", workPass);

        host.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u); // Super+L
        InjectClick(host, (rail.Row0X, rail.Row0Y)); // Gordon (slot 0)
        Assert.True(host.StepFrameTick() > 0UL);
        TypePassphraseAndSubmit(host, gordonPass);
        Assert.Equal(0u, ReadRamU32(host, 8));

        // 1. Clean zero-demo boot: ZERO contacts, ZERO messages, zero H3DC errors at 1920x1080 & 1280x720,
        //    and clicking resting compose bar when empty MUST NOT open the compose modal!
        Assert.Empty(ReadAllContacts(host));
        Assert.Empty(ReadAllMessages(host));
        Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 0));
        Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 120));
        Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 124));
        Assert.True(ReadRamU32(host, 80) > 0u);

        ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0));
        Assert.Equal(0u, ReadRamU32(host, RamContactsComposeUiOff + 0)); // Blocked while 0 contacts!

        Assert.True(host.ResizeDisplay(1280, 720));
        Assert.True(host.StepFrameTick() > 0UL);
        Assert.True(ReadRamU32(host, 80) > 0u);
        Assert.True(host.ResizeDisplay(vpW, vpH));
        Assert.True(host.StepFrameTick() > 0UL);

        // 2. High-rate pointer-move coalescing (120 moves + EventPointerUp in ONE tick — >MaxQueuedEventsPerTick=64!)
        //    on Self-Drop (Gordon at Directory -> Personas row 0 -> Contacts):
        //    EventPointerUp MUST NOT be dropped, drag clears cleanly, self is rejected with info drawer 0x8411!
        HighRateDragBetween(
            host,
            SurfacePx(dirRect, 120.0, 114.0, 244.0), // Gordon (row 0 alphabetically: Gordon, Work)
            SurfacePx(contactsRect, 195.0, 260.0),
            moveSteps: 120);

        Assert.Equal(0u, ReadRamU32(host, RamDragStateOff + 0));    // Drag completed & cleared (never stuck!)
        Assert.Equal(6u, ReadRamU32(host, RamContactsUiOff + 92));  // IntroResSelfRejected (6)!
        Assert.Equal(0u, ReadRamU32(host, RamContactsUiOff + 48));  // Offline Passphrase NOT opened!
        Assert.Equal(1u, ReadRamU32(host, 21592));                  // Info Notification Drawer opened!
        Assert.Equal(0x8411u, ReadRamU32(host, 21612) >> 16);       // code == 0x8411
        Assert.Equal(0u, ReadRamU32(host, 21612) & 0xFFFFu);        // NotifActionNone (0)
        Assert.Empty(ReadAllContacts(host));

        // 3. High-rate drag of LOCKED local Persona "Work" (row 1, y=140) onto Contacts ->
        //    strictly refused (IntroResRefusedNeedsOffline == 4) -> Notification Drawer [Offline Passphrase]!
        HighRateDragBetween(
            host,
            SurfacePx(dirRect, 120.0, 140.0, 244.0), // Work (locked!)
            SurfacePx(contactsRect, 195.0, 260.0),
            moveSteps: 100);

        Assert.Equal(0u, ReadRamU32(host, RamDragStateOff + 0));
        Assert.Equal(4u, ReadRamU32(host, RamContactsUiOff + 92));  // IntroResRefusedNeedsOffline!
        Assert.Equal(0x8410u, ReadRamU32(host, 21612) >> 16);       // code == 0x8410
        Assert.Equal(1u, ReadRamU32(host, 21612) & 0xFFFFu);        // NotifActionOfflinePassphrase (1)
        Assert.Empty(ReadAllContacts(host));

        // 4. Drag "Work" onto System -> Personas to unlock Work with its real Argon2id passphrase!
        HighRateDragBetween(
            host,
            SurfacePx(dirRect, 120.0, 140.0, 244.0),
            SurfacePx(sysRect, 195.0, 120.0, 244.0),
            moveSteps: 80);

        Assert.Equal(1u, ReadRamU32(host, RamSysUiOff + 16)); // Local Argon2id unlock prompt open!
        TypePassphraseAndSubmit(host, workPass);
        Assert.Equal(3u, ReadRamU32(host, RamSysUiOff + 4));  // Both slot 0 (Gordon) & slot 1 (Work) unlocked!

        // 5. Drag ALREADY-UNLOCKED "Work" from Directory -> Personas onto Contacts ->
        //    succeeds directly (IntroResLocalUnlocked == 7), binds Work's 256-bit persona_id,
        //    and re-dragging Work returns IntroResAlreadyContact (1) with zero duplicates!
        var workPid = ReadRosterPersonaId(host, RamLocalRosterOff, 1);
        Assert.Contains(workPid, static b => b != 0);

        HighRateDragBetween(
            host,
            SurfacePx(dirRect, 120.0, 140.0, 244.0),
            SurfacePx(contactsRect, 195.0, 260.0),
            moveSteps: 90);

        Assert.Equal(7u, ReadRamU32(host, RamContactsUiOff + 92)); // IntroResLocalUnlocked (7)!
        var workContact = Assert.Single(ReadAllContacts(host));
        Assert.Equal(1u, workContact.ContactId);
        Assert.Equal("Work", workContact.Petname);
        Assert.Equal(8u, workContact.IntroFlags);
        Assert.Equal(workPid, workContact.PersonaId);
        var welcomeMsg = Assert.Single(ReadAllMessages(host));
        Assert.Equal("Introduced Local", welcomeMsg.FullBody);

        // Re-dragging already-introduced Work returns IntroResAlreadyContact (1) without duplicating!
        HighRateDragBetween(
            host,
            SurfacePx(dirRect, 120.0, 140.0, 244.0),
            SurfacePx(contactsRect, 195.0, 260.0),
            moveSteps: 60);
        Assert.Equal(1u, ReadRamU32(host, RamContactsUiOff + 92)); // IntroResAlreadyContact (1)
        Assert.Single(ReadAllContacts(host));

        // Now that Contacts has >= 1 contact, clicking resting compose bar opens slide-up compose modal!
        ClickAt(host, SurfacePx(contactsRect, 200.0, 490.0));
        Assert.Equal(1u, ReadRamU32(host, RamContactsComposeUiOff + 0));
    }

    // =========================================================================
    // GATE 17B: Live 2-Instance Real Loopback UDP Peer "+ Invite" ("HIO1"/"HIO2"),
    //           Wrong-Code Rejection, Uppercase Redemption, Reciprocal Contacts
    //           with Bound 256-Bit persona_id, Bidirectional "HMSG", Super+L Wipe,
    //           and Cold-Reboot "HANT" Persistence + Post-Reboot Messaging
    // =========================================================================
    [Fact]
    public void R8_16_Gate17_LiveTwoInstance_LoopbackUdp_PeerInvite_Hio1Hio2_ReciprocalContacts_And_RebootPersistence()
    {
        const int vpW = 960;
        const int vpH = 540;
        const string alicePass = "AliceR816!17";
        const string bobPass = "BobR816!17";
        var diskA = Path.Combine(Path.GetTempPath(), $"hermjoll-r816-a-{Guid.NewGuid():N}.hdsk");
        var diskB = Path.Combine(Path.GetTempPath(), $"hermjoll-r816-b-{Guid.NewGuid():N}.hdsk");
        var image = NativeOsAcceptanceTests.SharedImage;

        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);
        var rail = ComputeFlowBLeftRail(vpW, vpH);

        byte[] alicePid;
        byte[] bobPid;

        try
        {
            using (var hostA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskA,
                DiskBlockCount: 256,
                UdpPort: 0,
                EnableAutoUdpDiscovery: true,
                DeterministicEntropySeed: 0x0816_0017_AAAA_0001UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            using (var hostB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskB,
                DiskBlockCount: 256,
                UdpPort: 0,
                EnableAutoUdpDiscovery: true,
                DeterministicEntropySeed: 0x0816_0017_BBBB_0002UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH)))
            {
                Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
                Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

                CreatePersonaViaFlowB(hostA, "Alice", alicePass);
                CreatePersonaViaFlowB(hostB, "Bob", bobPass);
                Assert.Empty(ReadAllContacts(hostA));
                Assert.Empty(ReadAllContacts(hostB));
                Assert.Empty(ReadAllMessages(hostA));
                Assert.Empty(ReadAllMessages(hostB));

                alicePid = ReadRosterPersonaId(hostA, RamLocalRosterOff, 0);
                bobPid = ReadRosterPersonaId(hostB, RamLocalRosterOff, 0);
                Assert.Contains(alicePid, static b => b != 0);
                Assert.Contains(bobPid, static b => b != 0);
                Assert.NotEqual(alicePid, bobPid);

                // 1. Autonomous HDP2 + PQ-FLIP StateEstablished + Mesh discovery over real loopback UDP!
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

                Assert.True(discovered, "Expected live loopback UDP PQ-FLIP establishment & mutual Mesh discovery.");
                Assert.Equal("Bob", ReadRosterString(hostA, RamRemoteRosterOff, 0, 136, 8));
                Assert.Equal("Alice", ReadRosterString(hostB, RamRemoteRosterOff, 0, 136, 8));

                // 2. Bob tests "+ Invite" -> [New] -> [Close] -> "+ Invite" lifecycle + pixel render delta!
                var bobBeforeInviteHash = HashFrontBufferSurfaceRegion(hostB, contactsRect, 12.0, 200.0, 378.0, 232.0);
                ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0)); // [+ Invite]
                Assert.Equal(1u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
                Assert.Equal(9u, ReadRamU32(hostB, RamOfflineInviteOff + 12));
                var code1 = ReadAsciiString(hostB, RamOfflineInviteOff + 32, 9);
                Assert.Equal('-', code1[4]);
                for (var ci = 0; ci < 9; ci++)
                {
                    if (ci != 4)
                    {
                        Assert.Contains(code1[ci], InviteAlphabet);
                    }
                }

                Assert.Contains(ReadRamSlice(hostB, RamOfflineInviteOff + 64, 32), static b => b != 0);
                var bobWithInviteHash = HashFrontBufferSurfaceRegion(hostB, contactsRect, 12.0, 200.0, 378.0, 232.0);
                Assert.NotEqual(bobBeforeInviteHash, bobWithInviteHash);

                ClickAt(hostB, SurfacePx(contactsRect, 308.0, 216.0)); // [New]
                var code2 = ReadAsciiString(hostB, RamOfflineInviteOff + 32, 9);
                Assert.NotEqual(code1, code2);

                ClickAt(hostB, SurfacePx(contactsRect, 355.0, 216.0)); // [Close]
                Assert.Equal(0u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
                Assert.All(ReadRamSlice(hostB, RamOfflineInviteOff + 32, 16), static b => Assert.Equal(0, b));
                Assert.All(ReadRamSlice(hostB, RamOfflineInviteOff + 64, 32), static b => Assert.Equal(0, b));

                ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0)); // Re-open fresh active invite
                Assert.Equal(1u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
                var bobInviteCode = ReadAsciiString(hostB, RamOfflineInviteOff + 32, 9);

                // 3. Alice filters Directory -> Personas to Scope: Mesh, high-rate drags Bob onto Contacts!
                InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
                InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
                InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
                Assert.True(hostA.StepFrameTick() > 0UL);
                Assert.Equal(3u, ReadRamU32(hostA, RamDirUiOff + 4));

                HighRateDragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0), moveSteps: 100);
                Assert.Equal(4u, ReadRamU32(hostA, RamContactsUiOff + 92)); // IntroResRefusedNeedsOffline
                Assert.Equal(2u, ReadRamU32(hostA, 116));                   // U2: focus NOT stolen from Directory!

                ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0));      // [Offline Passphrase]
                Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 48));
                ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0));      // Focus input

                // 4. Negative control: wrong code "zzzz-zzzz" -> encrypted "HIO1" rejected by Bob,
                //    "HIO2" reject received by Alice, plaintext wiped, 0 contacts added on either side!
                TypeAscii(hostA, "zzzz-zzzz");
                hostA.InjectKeyEvent(13u, 0u, isPressed: true);
                Assert.True(hostA.StepFrameTick() > 0UL);
                Assert.Equal(5u, ReadRamU32(hostA, RamContactsUiOff + 88)); // OfflineErrWaitingPeer
                Assert.All(ReadRamSlice(hostA, RamOfflinePassOff, 64), static b => Assert.Equal(0, b));

                for (var r = 0; r < 16; r++)
                {
                    Thread.Sleep(5);
                    Assert.True(hostB.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                    Assert.True(hostA.StepFrameTick() > 0UL);
                    if (ReadRamU32(hostA, RamContactsUiOff + 88) == 2u)
                    {
                        break;
                    }
                }

                Assert.Equal(1u, ReadRamU32(hostB, RamOfflineInviteOff + 16)); // Bob recorded 1 failed attempt
                Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 76));    // Alice attempts == 1
                Assert.Equal(2u, ReadRamU32(hostA, RamContactsUiOff + 88));    // OfflineErrMismatch
                Assert.Empty(ReadAllContacts(hostA));
                Assert.Empty(ReadAllContacts(hostB));

                // 5. Alice enters Bob's real invite code in UPPERCASE -> encrypted "HIO1" ->
                //    Bob burns & wipes invite immediately, reciprocally adds Alice (cid=1, alicePid),
                //    and replies encrypted "HIO2" -> Alice adds Bob (cid=1, bobPid)!
                TypeAscii(hostA, bobInviteCode.ToUpperInvariant());
                hostA.InjectKeyEvent(13u, 0u, isPressed: true);
                Assert.True(hostA.StepFrameTick() > 0UL);
                Assert.All(ReadRamSlice(hostA, RamOfflinePassOff, 64), static b => Assert.Equal(0, b));

                for (var r = 0; r < 20; r++)
                {
                    Thread.Sleep(5);
                    Assert.True(hostB.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                    Assert.True(hostA.StepFrameTick() > 0UL);
                    if (ReadRamU32(hostA, RamContactsUiOff + 92) == 5u && ReadRamU32(hostB, RamOfflineInviteOff + 0) == 0u)
                    {
                        break;
                    }
                }

                // Bob's single-use invite is BURNED & WIPED!
                Assert.Equal(0u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
                Assert.Equal(1u, ReadRamU32(hostB, RamOfflineInviteOff + 28)); // invite_redeemed_count == 1
                Assert.All(ReadRamSlice(hostB, RamOfflineInviteOff + 32, 16), static b => Assert.Equal(0, b));
                Assert.All(ReadRamSlice(hostB, RamOfflineInviteOff + 64, 32), static b => Assert.Equal(0, b));

                // BOTH Alice AND Bob reciprocally have each other with exact 256-bit persona_id bound!
                var aliceContactBob = Assert.Single(ReadAllContacts(hostA));
                Assert.Equal(1u, aliceContactBob.ContactId);
                Assert.Equal("Bob", aliceContactBob.Petname);
                Assert.Equal(bobPid, aliceContactBob.PersonaId);

                var bobContactAlice = Assert.Single(ReadAllContacts(hostB));
                Assert.Equal(1u, bobContactAlice.ContactId);
                Assert.Equal("Alice", bobContactAlice.Petname);
                Assert.Equal(alicePid, bobContactAlice.PersonaId);

                // 6. Bidirectional live "HMSG" messaging (Alice -> Bob AND Bob -> Alice)!
                const string msgAtoB = "Hello Bob from live Directory drag and invite!";
                ClickAt(hostA, SurfacePx(contactsRect, 200.0, 490.0));
                Assert.True(hostA.StepFrameTick() > 0UL);
                Assert.True(hostA.StepFrameTick() > 0UL);
                TypeAsciiChunked(hostA, msgAtoB);
                ClickAt(hostA, SurfacePx(contactsRect, 350.0, 488.0));

                var rxB = false;
                for (var r = 0; r < 20; r++)
                {
                    Thread.Sleep(5);
                    Assert.True(hostB.StepFrameTick() > 0UL);
                    if (ReadAllMessages(hostB).Any(static m => m.FullBody == msgAtoB))
                    {
                        rxB = true;
                        break;
                    }

                    Thread.Sleep(5);
                    Assert.True(hostA.StepFrameTick() > 0UL);
                }

                Assert.True(rxB, "Bob must receive Alice's live PQ-FLIP message after reciprocal invite.");
                Assert.Equal("Alice", ReadAllMessages(hostB).Single(static m => m.FullBody == msgAtoB).Sender);

                const string msgBtoA = "Hi Alice! Reciprocal invite works both ways!";
                ClickAt(hostB, SurfacePx(contactsRect, 200.0, 490.0));
                Assert.True(hostB.StepFrameTick() > 0UL);
                Assert.True(hostB.StepFrameTick() > 0UL);
                TypeAsciiChunked(hostB, msgBtoA);
                ClickAt(hostB, SurfacePx(contactsRect, 350.0, 488.0));

                var rxA = false;
                for (var r = 0; r < 20; r++)
                {
                    Thread.Sleep(5);
                    Assert.True(hostA.StepFrameTick() > 0UL);
                    if (ReadAllMessages(hostA).Any(static m => m.FullBody == msgBtoA))
                    {
                        rxA = true;
                        break;
                    }

                    Thread.Sleep(5);
                    Assert.True(hostB.StepFrameTick() > 0UL);
                }

                Assert.True(rxA, "Alice must receive Bob's reciprocal reply over PQ-FLIP.");
                Assert.Equal("Bob", ReadAllMessages(hostA).Single(static m => m.FullBody == msgBtoA).Sender);

                // 7. Super+L flushes encrypted "HANT" (including 256-bit persona_id) & wipes full 24 KiB RAM (including RamOfflineInviteOff)!
                ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0)); // Open an invite right before lock to prove wipe!
                Assert.Equal(1u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
                hostA.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                hostB.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                Assert.True(hostA.StepFrameTick() > 0UL);
                Assert.True(hostB.StepFrameTick() > 0UL);
                Assert.All(ReadRamSlice(hostA, 16384, 24576), static b => Assert.Equal(0, b));
                Assert.All(ReadRamSlice(hostB, 16384, 24576), static b => Assert.Equal(0, b));
            }

            // 8. Cold reboot BOTH machines on fresh chips -> unlock -> persisted Contacts, 256-bit persona_id,
            //    and messages survive encrypted "HANT", AND post-reboot PQ-FLIP messaging works immediately!
            using var rebootA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskA,
                DiskBlockCount: 256,
                UdpPort: 0,
                EnableAutoUdpDiscovery: true,
                DeterministicEntropySeed: 0x0816_0017_AAAA_0003UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));
            using var rebootB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative,
                DiskImagePath: diskB,
                DiskBlockCount: 256,
                UdpPort: 0,
                EnableAutoUdpDiscovery: true,
                DeterministicEntropySeed: 0x0816_0017_BBBB_0004UL,
                UtcClockSource: FixedClockSource,
                InitialWidth: vpW,
                InitialHeight: vpH));

            Assert.True(rebootA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.True(rebootB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            ClickAt(rebootA, (rail.Row0X, rail.Row0Y));
            TypePassphraseAndSubmit(rebootA, alicePass);
            ClickAt(rebootB, (rail.Row0X, rail.Row0Y));
            TypePassphraseAndSubmit(rebootB, bobPass);

            var recBobOnA = Assert.Single(ReadAllContacts(rebootA));
            Assert.Equal("Bob", recBobOnA.Petname);
            Assert.Equal(bobPid, recBobOnA.PersonaId);
            Assert.Contains(ReadAllMessages(rebootA), static m => m.FullBody == "Hi Alice! Reciprocal invite works both ways!");

            var recAliceOnB = Assert.Single(ReadAllContacts(rebootB));
            Assert.Equal("Alice", recAliceOnB.Petname);
            Assert.Equal(alicePid, recAliceOnB.PersonaId);
            Assert.Contains(ReadAllMessages(rebootB), static m => m.FullBody == "Hello Bob from live Directory drag and invite!");

            // Re-establish PQ-FLIP over UDP after reboot & send a post-reboot message routed by bound persona_id!
            var reconnected = false;
            for (var r = 0; r < 45; r++)
            {
                Thread.Sleep(5);
                Assert.True(rebootA.StepFrameTick() > 0UL);
                Thread.Sleep(5);
                Assert.True(rebootB.StepFrameTick() > 0UL);
                if (ReadRamU32(rebootA, 140) >= 1u
                    && ReadRamU32(rebootB, 140) >= 1u
                    && ReadRamU32(rebootB, 380) >= 1u)
                {
                    reconnected = true;
                    break;
                }
            }

            Assert.True(reconnected, "Expected post-reboot PQ-FLIP reconnection over loopback UDP.");
            const string postRebootMsg = "Post-reboot message routed strictly by persisted 256-bit persona_id!";
            ClickAt(rebootA, SurfacePx(contactsRect, 200.0, 490.0));
            Assert.True(rebootA.StepFrameTick() > 0UL);
            Assert.True(rebootA.StepFrameTick() > 0UL);
            TypeAsciiChunked(rebootA, postRebootMsg);
            ClickAt(rebootA, SurfacePx(contactsRect, 350.0, 488.0));

            var postRx = false;
            for (var r = 0; r < 20; r++)
            {
                Thread.Sleep(5);
                Assert.True(rebootB.StepFrameTick() > 0UL);
                if (ReadAllMessages(rebootB).Any(static m => m.FullBody == postRebootMsg))
                {
                    postRx = true;
                    break;
                }

                Thread.Sleep(5);
                Assert.True(rebootA.StepFrameTick() > 0UL);
            }

            Assert.True(postRx, "Expected Bob to receive Alice's post-reboot PQ-FLIP message via persisted persona_id.");
        }
        finally
        {
            if (File.Exists(diskA))
            {
                File.Delete(diskA);
            }

            if (File.Exists(diskB))
            {
                File.Delete(diskB);
            }
        }
    }

    // =========================================================================
    // GATE 17C: Security Negative Controls for "HIO1" / "HIO2" Protocol:
    //   1. Unsolicited "HIO2" (accept) when remote_intro_waiting == 0 -> IGNORED.
    //   2. Wrong-peer "HIO2" (accept) from Carol while Alice waits for Bob -> IGNORED.
    //   3. Single-use "HIO1" replay from Carol after Alice redeems Bob's invite -> REJECTED.
    //   4. 5-wrong-attempt remote burn -> permanently wipes Bob's invite; valid code on
    //      attempt 6 fails closed!
    // =========================================================================
    [Fact]
    public void R8_16_SecurityNegControls_Hio1ReplayBurn_And_SpoofedHio2_OnChip()
    {
        const int vpW = 960;
        const int vpH = 540;
        const ulong aliceHw = 0x0248_4A00_0000_16A1UL;
        const ulong bobHw = 0x0248_4A00_0000_16B2UL;
        const ulong carolHw = 0x0248_4A00_0000_16C3UL;
        var image = NativeOsAcceptanceTests.SharedImage;
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        var sw = new VirtualSwitchBackend();
        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: sw,
            NicHwAddr: aliceHw,
            DeterministicEntropySeed: 0x0816_5EC0_AAAA_0001UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));
        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: sw,
            NicHwAddr: bobHw,
            DeterministicEntropySeed: 0x0816_5EC0_BBBB_0002UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));
        using var hostC = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative,
            NicBackend: sw,
            NicHwAddr: carolHw,
            DeterministicEntropySeed: 0x0816_5EC0_CCCC_0003UL,
            UtcClockSource: FixedClockSource,
            InitialWidth: vpW,
            InitialHeight: vpH));

        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostC.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        CreatePersonaViaFlowB(hostA, "Alice", "AliceSecR816!17");
        CreatePersonaViaFlowB(hostB, "Bob", "BobSecR816!17");
        CreatePersonaViaFlowB(hostC, "Carol", "CarolSecR816!17");

        var alicePid = ReadRosterPersonaId(hostA, RamLocalRosterOff, 0);
        var bobPid = ReadRosterPersonaId(hostB, RamLocalRosterOff, 0);
        var carolPid = ReadRosterPersonaId(hostC, RamLocalRosterOff, 0);

        for (var r = 0; r < 15; r++)
        {
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostC.StepFrameTick() > 0UL);
            if (ReadRamU32(hostA, 140) >= 2u
                && ReadRamU32(hostB, 140) >= 2u
                && ReadRamU32(hostC, 140) >= 2u
                && ReadRamU32(hostA, 380) >= 2u
                && ReadRamU32(hostB, 380) >= 2u)
            {
                break;
            }
        }

        Assert.Equal(2u, ReadRamU32(hostA, 140));
        Assert.Equal(2u, ReadRamU32(hostB, 140));

        // --- (1) Unsolicited "HIO2" (accept) from established peer Carol when Alice is NOT waiting -> IGNORED! ---
        {
            var carolSlotOnA = FindPeerSlotByNodeId(hostA, carolPid);
            Assert.True(carolSlotOnA >= 0);
            var pOff = RamFlipPeersOff + (carolSlotOnA * FlipPeerStride);
            var aRxKey = ReadRamSlice(hostA, pOff + 136, 32);
            var aLocalSid = ReadRamU64(hostA, pOff + 24);
            var aRxSeq = ReadRamU64(hostA, pOff + 56);
            var aCausal = ReadRamU64(hostA, pOff + 64);

            var spoofHio2 = BuildHio2Plaintext(aCausal, status: 1u);
            var wire = SealFlipSessionPacket(aRxKey, aLocalSid, aRxSeq + 1UL, spoofHio2);
            sw.Transmit(new NicFrameHeader(aliceHw, carolHw, NicProtocolTags.Flip, (ushort)wire.Length, 0), wire, 0);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Empty(ReadAllContacts(hostA));
            Assert.Equal(0u, ReadRamU32(hostA, RamOfflineInviteOff + 56));
        }

        // --- (2) Wrong-peer "HIO2" (accept) from Carol while Alice IS waiting for Bob -> IGNORED! ---
        {
            // Alice filters Directory -> Personas to Scope: Mesh (rows alphabetically: Bob=0, Carol=1)
            InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            InjectClick(hostA, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            Assert.True(hostA.StepFrameTick() > 0UL);

            HighRateDragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0), moveSteps: 40);
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0)); // [Offline Passphrase]
            ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0));
            // Submit a code while Bob has NOT stepped yet -> Alice enters remote_intro_waiting == 1 bound to bobPid!
            TypeAscii(hostA, "aaaa-bbbb");
            hostA.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(hostA, RamOfflineInviteOff + 20)); // remote_intro_waiting == 1

            var carolSlotOnA = FindPeerSlotByNodeId(hostA, carolPid);
            Assert.True(carolSlotOnA >= 0);
            var pOffC = RamFlipPeersOff + (carolSlotOnA * FlipPeerStride);
            var aRxKeyC = ReadRamSlice(hostA, pOffC + 136, 32);
            var aLocalSidC = ReadRamU64(hostA, pOffC + 24);
            var aRxSeqC = ReadRamU64(hostA, pOffC + 56);
            var aCausalC = ReadRamU64(hostA, pOffC + 64);

            var spoofFromCarol = BuildHio2Plaintext(aCausalC, status: 1u, claimNonce: ReadRamU32(hostA, RamOfflineInviteOff + 60));
            var wireC = SealFlipSessionPacket(aRxKeyC, aLocalSidC, aRxSeqC + 1UL, spoofFromCarol);
            sw.Transmit(new NicFrameHeader(aliceHw, carolHw, NicProtocolTags.Flip, (ushort)wireC.Length, 0), wireC, 0);
            Assert.True(hostA.StepFrameTick() > 0UL);

            // Alice MUST reject Carol's spoofed HIO2 and remain waiting with 0 contacts!
            Assert.Equal(1u, ReadRamU32(hostA, RamOfflineInviteOff + 20));
            Assert.Empty(ReadAllContacts(hostA));

            // Drain Bob's rejection of "aaaa-bbbb" so Alice cleanly clears waiting state!
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(0u, ReadRamU32(hostA, RamOfflineInviteOff + 20));
            Assert.Empty(ReadAllContacts(hostA));
        }

        // --- (2b) CRITICAL-1 + Monotonic Nonce Regressions:
        //          (i) Pre-RX switch to Carol's Unintroduced [Offline Passphrase] BEFORE Bob's real HIO2(accept)
        //              arrives -> Bob's delayed HIO2(accept) MUST BE REJECTED (zero contacts added)!
        //          (ii) Same-peer stale-nonce HIO2(accept) from Carol's OWN PQ-FLIP session (matching node_id, ridx,
        //               ui_bound, status=accept — ONLY claim_nonce stale!) MUST BE REJECTED!
        //          (iii) Same-tick real HIO2(accept) from Bob + click Carol's Unintroduced [Offline Passphrase] ->
        //                Section 1.2 settles Bob's intro BEFORE Section 2 opens Carol's prompt (adds Bob, NEVER Carol,
        //                and Bob deduplicates Alice cleanly by persona_id)! ---
        {
            // Spawn Carol's Unintroduced Contacts compartment on empty slot (-2, 0) via Directory -> Empty Slot!
            ClickAt(hostA, (24, vpH / 2)); // HudRotateLeft -> Directory at relCol=0, empty (-2,0) at relCol=-1
            var dirCenter = ProjectOptionCSlot(0, 1, 1, vpW, vpH);
            var unintroRect = ProjectOptionCSlot(-1, 0, 2, vpW, vpH);
            HighRateDragBetween(
                hostA,
                SurfacePx(dirCenter, 120.0, 140.0, 244.0), // Carol (Scope: Mesh row 1)
                (unintroRect.X + (unintroRect.W / 2), unintroRect.Y + (unintroRect.H / 2)),
                moveSteps: 40);
            Assert.Equal(1u, ReadRamU32(hostA, 20480 + (4 * 64) + 0)); // SpawnMetaContactsUnintroduced on slot 4!

            // (i) Pre-RX switch: Bob generates invite, Alice submits Bob's REAL code, THEN switches to Carol BEFORE Bob ticks!
            ClickAt(hostA, (vpW - 24, vpH / 2)); // HudRotateRight -> yaw = 0
            ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0)); // Bob [+ Invite]
            var bobValidCode1 = ReadAsciiString(hostB, RamOfflineInviteOff + 32, 9);

            HighRateDragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0), moveSteps: 40);
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0)); // [Offline Passphrase] for Bob
            ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0));
            TypeAscii(hostA, bobValidCode1);
            hostA.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostA.StepFrameTick() > 0UL);
            var bobNonce1 = ReadRamU32(hostA, RamOfflineInviteOff + 60);
            Assert.True(bobNonce1 >= 2u);
            Assert.Equal(1u, ReadRamU32(hostA, RamOfflineInviteOff + 20));

            // Alice rotates left and clicks Carol's Unintroduced [Offline Passphrase] BEFORE Bob replies!
            ClickAt(hostA, (24, vpH / 2));
            ClickAt(hostA, SurfacePx(unintroRect, 195.0, 156.0));
            Assert.Equal(2u, ReadRamU32(hostA, RamContactsUiOff + 48));    // Carol's prompt open
            Assert.Equal(0u, ReadRamU32(hostA, RamOfflineInviteOff + 20)); // Waiting wiped!
            Assert.Equal(bobNonce1, ReadRamU32(hostA, RamOfflineInviteOff + 60)); // Monotonic nonce preserved!

            // Bob now ticks -> accepts Alice & sends delayed HIO2(accept, bobNonce1) to Alice; Alice MUST REJECT IT!
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.Single(ReadAllContacts(hostB));
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(hostA, 20480 + (4 * 64) + 0)); // Carol STILL SpawnMetaContactsUnintroduced!
            Assert.Empty(ReadAllContacts(hostA));                      // ZERO contacts added on Alice!

            // (ii) Same-peer stale-nonce rejection: Alice submits a code to Carol (nonce = bobNonce1 + 1);
            //      injecting a forged HIO2(accept, claimNonce = bobNonce1) from Carol's OWN PQ-FLIP session MUST BE REJECTED!
            ClickAt(hostA, SurfacePx(unintroRect, 150.0, 224.0)); // Focus Carol's Unintroduced input
            TypeAscii(hostA, "mmmm-nnnn");
            hostA.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostA.StepFrameTick() > 0UL);
            var carolNonce = ReadRamU32(hostA, RamOfflineInviteOff + 60);
            Assert.Equal(bobNonce1 + 1u, carolNonce);
            Assert.Equal(1u, ReadRamU32(hostA, RamOfflineInviteOff + 20));

            var carolSlotOnA = FindPeerSlotByNodeId(hostA, carolPid);
            Assert.True(carolSlotOnA >= 0);
            var pOffCa = RamFlipPeersOff + (carolSlotOnA * FlipPeerStride);
            var aRxKeyC = ReadRamSlice(hostA, pOffCa + 136, 32);
            var aLocalSidC = ReadRamU64(hostA, pOffCa + 24);
            var aRxSeqC = ReadRamU64(hostA, pOffCa + 56);
            var aCausalC = ReadRamU64(hostA, pOffCa + 64);

            var staleNonceHio2 = BuildHio2Plaintext(aCausalC, status: 1u, claimNonce: bobNonce1);
            var staleWire = SealFlipSessionPacket(aRxKeyC, aLocalSidC, aRxSeqC + 1UL, staleNonceHio2);
            sw.Transmit(new NicFrameHeader(aliceHw, carolHw, NicProtocolTags.Flip, (ushort)staleWire.Length, 0), staleWire, 0);
            Assert.True(hostA.StepFrameTick() > 0UL);

            // Alice MUST reject Carol's stale-nonce accept (still waiting on carolNonce, 0 contacts, Carol unintroduced)!
            Assert.Equal(1u, ReadRamU32(hostA, RamOfflineInviteOff + 20));
            Assert.Equal(1u, ReadRamU32(hostA, 20480 + (4 * 64) + 0));
            Assert.Empty(ReadAllContacts(hostA));

            // Close Carol's prompt & drain Carol's tick (note: Alice's manual seq bump only affected Carol->Alice session).
            ClickAt(hostA, SurfacePx(unintroRect, 300.0, 280.0)); // Cancel Carol prompt
            Assert.True(hostC.StepFrameTick() > 0UL);             // Drain Alice's HIO1 on Carol
            ClickAt(hostA, (vpW - 24, vpH / 2));                  // Rotate back to center

            // (iii) Same-tick race: Bob generates fresh invite #2; Alice submits Bob's valid code #2; Bob ticks ->
            //       Bob deduplicates Alice (still 1 contact!) and puts REAL HIO2(accept) into Alice's RX ring;
            //       SAME TICK Alice clicks Carol's Unintroduced [Offline Passphrase] -> Section 1.2 settles Bob
            //       BEFORE Section 2 opens Carol's prompt: Bob is added (NEVER Carol!), Carol stays Unintroduced!
            ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0));
            var bobValidCode2 = ReadAsciiString(hostB, RamOfflineInviteOff + 32, 9);
            HighRateDragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0), moveSteps: 40);
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 500.0)); // [Offline Passphrase] for Bob
            ClickAt(hostA, SurfacePx(contactsRect, 150.0, 420.0));
            TypeAscii(hostA, bobValidCode2);
            hostA.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(hostA, RamOfflineInviteOff + 20));

            ClickAt(hostA, (24, vpH / 2)); // Rotate left to view Carol's Unintroduced compartment
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.Single(ReadAllContacts(hostB)); // Bob deduplicated Alice cleanly by persona_id (still 1, not 2)!

            // SAME TICK on Alice: Section 1 receives Bob's HIO2(accept), Section 1.2 settles Bob, Section 2 opens Carol!
            ClickAt(hostA, SurfacePx(unintroRect, 195.0, 156.0));
            Assert.Equal(2u, ReadRamU32(hostA, RamContactsUiOff + 48));    // Carol's prompt open
            Assert.Equal(0u, ReadRamU32(hostA, RamOfflineInviteOff + 20)); // Waiting cleared
            Assert.Equal(0u, ReadRamU32(hostA, RamOfflineInviteOff + 56)); // hio2_rx_res cleared
            Assert.Equal(1u, ReadRamU32(hostA, 20480 + (4 * 64) + 0));     // Carol STILL SpawnMetaContactsUnintroduced!
            var aliceContactsAfter = ReadAllContacts(hostA);
            Assert.Single(aliceContactsAfter);                             // ONLY Bob added (NEVER Carol!)
            Assert.Equal("Bob", aliceContactsAfter[0].Petname);
            Assert.Equal(bobPid, aliceContactsAfter[0].PersonaId);

            // Close Carol's prompt & rotate back to center!
            ClickAt(hostA, SurfacePx(unintroRect, 300.0, 280.0));
            ClickAt(hostA, (vpW - 24, vpH / 2));
        }

        // --- (3) MEDIUM-3 Regression (Monotonic Nonce Correlation across Rapid Same-Tick Retries) & Single-Use Replay:
        //         Bob creates invite -> Carol submits wrong code #1 -> Bob replies HIO2(reject, N) ->
        //         Carol sends wrong #2 (N+1) on SAME tick reject #1 arrives -> sends valid #3 (N+2) on SAME tick
        //         reject #2 arrives -> Bob accepts & burns single-use invite; Carol's exact-hash replay FAILS CLOSED! ---
        {
            Assert.Single(ReadAllContacts(hostA)); // Alice has Bob (from 2b-iii)
            Assert.Single(ReadAllContacts(hostB)); // Bob has Alice (deduped across 2b-i & 2b-iii)

            // Carol filters Directory -> Personas to Scope: Mesh (rows alphabetically: Alice=0, Bob=1)
            InjectClick(hostC, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            InjectClick(hostC, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            InjectClick(hostC, SurfacePx(dirRect, 340.0, 40.0, 244.0));
            Assert.True(hostC.StepFrameTick() > 0UL);

            ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0)); // Bob [+ Invite]
            Assert.Equal(1u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
            var bobCode = ReadAsciiString(hostB, RamOfflineInviteOff + 32, 9);
            var exactHash = ComputeOfflineIntroHash(bobCode);

            // Carol drags Bob (Scope: Mesh row 1, y=140) onto Contacts & opens [Offline Passphrase]
            HighRateDragBetween(hostC, SurfacePx(dirRect, 120.0, 140.0, 244.0), SurfacePx(contactsRect, 195.0, 260.0), moveSteps: 40);
            ClickAt(hostC, SurfacePx(contactsRect, 195.0, 500.0));
            ClickAt(hostC, SurfacePx(contactsRect, 150.0, 420.0));

            // Carol sends wrong code #1 (nonce 1) -> Bob replies HIO2(reject, nonce=1) onto Carol's RX ring!
            TypeAscii(hostC, "zzzz-zzzz");
            hostC.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostC.StepFrameTick() > 0UL);
            var nonce1 = ReadRamU32(hostC, RamOfflineInviteOff + 60);
            Assert.True(nonce1 >= 1u);
            Assert.True(hostB.StepFrameTick() > 0UL); // Bob sends HIO2(reject, nonce=1)

            // Carol sends wrong code #2 (nonce 2) -> drains reject #1 and sends HIO1(wwww-wwww, nonce=2)!
            TypeAscii(hostC, "wwww-wwww");
            hostC.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostC.StepFrameTick() > 0UL);
            var nonce2 = ReadRamU32(hostC, RamOfflineInviteOff + 60);
            Assert.Equal(nonce1 + 1u, nonce2);

            // Bob steps -> sends HIO2(reject, nonce=2) onto Carol's RX ring.
            Assert.True(hostB.StepFrameTick() > 0UL);

            // Immediately submit REAL bobCode (nonce=3) on Carol (Section 1 processes reject #2, Section 2 types bobCode,
            // Section 2.5 sends HIO1(bobCode, nonce=3)), AND also prove a stale HIO2(reject, nonce=2) injected AFTER
            // nonce=3 is sent is STRICTLY IGNORED by Carol while waiting for nonce=3!
            TypeAscii(hostC, bobCode);
            hostC.InjectKeyEvent(13u, 0u, isPressed: true);
            Assert.True(hostC.StepFrameTick() > 0UL);
            var nonce3 = ReadRamU32(hostC, RamOfflineInviteOff + 60);
            Assert.Equal(nonce2 + 1u, nonce3);
            Assert.Equal(1u, ReadRamU32(hostC, RamOfflineInviteOff + 20)); // Waiting on nonce3!

            // Now Bob steps -> accepts nonce=3, burns invite, adds Carol, sends HIO2(accept, nonce=3)!
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostC.StepFrameTick() > 0UL); // Carol receives HIO2(accept, nonce=3) -> adds Bob!
            Assert.Equal(0u, ReadRamU32(hostB, RamOfflineInviteOff + 0)); // Burned!
            Assert.Single(ReadAllContacts(hostC));                        // Bob added on Carol!
            Assert.Equal(2, ReadAllContacts(hostB).Count);                // Alice + Carol on Bob!

            // Replay exact same claim hash from Carol again -> Bob MUST reject (still strictly 2 contacts on Bob)!
            var carolSlotOnB = FindPeerSlotByNodeId(hostB, carolPid);
            Assert.True(carolSlotOnB >= 0);
            var pOffCb = RamFlipPeersOff + (carolSlotOnB * FlipPeerStride);
            var bRxKeyC = ReadRamSlice(hostB, pOffCb + 136, 32);
            var bLocalSidC = ReadRamU64(hostB, pOffCb + 24);
            var bRxSeqC = ReadRamU64(hostB, pOffCb + 56);
            var bCausalC = ReadRamU64(hostB, pOffCb + 64);

            var replayHio1 = BuildHio1Plaintext(bCausalC, exactHash);
            var wireReplay = SealFlipSessionPacket(bRxKeyC, bLocalSidC, bRxSeqC + 1UL, replayHio1);
            sw.Transmit(new NicFrameHeader(bobHw, carolHw, NicProtocolTags.Flip, (ushort)wireReplay.Length, 0), wireReplay, 0);
            Assert.True(hostB.StepFrameTick() > 0UL);

            Assert.Equal(2, ReadAllContacts(hostB).Count);
        }

        // --- (4) 5-wrong-attempt remote burn: 5 bad "HIO1" claims permanently burn Bob's invite; valid code on try 6 FAILS CLOSED! ---
        {
            ClickAt(hostB, SurfacePx(contactsRect, 202.0, 14.0)); // Bob generates fresh [+ Invite]
            Assert.Equal(1u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
            var freshCode = ReadAsciiString(hostB, RamOfflineInviteOff + 32, 9);
            var freshHash = ComputeOfflineIntroHash(freshCode);
            var badHash = ComputeOfflineIntroHash("xxxx-yyyy");

            var carolSlotOnB = FindPeerSlotByNodeId(hostB, carolPid);
            var pOffCb = RamFlipPeersOff + (carolSlotOnB * FlipPeerStride);
            var bRxKeyC = ReadRamSlice(hostB, pOffCb + 136, 32);
            var bLocalSidC = ReadRamU64(hostB, pOffCb + 24);

            for (var attempt = 0; attempt < 5; attempt++)
            {
                var seq = ReadRamU64(hostB, pOffCb + 56) + 1UL;
                var causal = ReadRamU64(hostB, pOffCb + 64);
                var badPt = BuildHio1Plaintext(causal, badHash);
                var badWire = SealFlipSessionPacket(bRxKeyC, bLocalSidC, seq, badPt);
                sw.Transmit(new NicFrameHeader(bobHw, carolHw, NicProtocolTags.Flip, (ushort)badWire.Length, 0), badWire, 0);
                Assert.True(hostB.StepFrameTick() > 0UL);
            }

            // After 5 wrong guesses, Bob's invite is PERMANENTLY BURNED & WIPED (including attempts == 0, zero write race!)
            Assert.Equal(0u, ReadRamU32(hostB, RamOfflineInviteOff + 0));
            Assert.Equal(0u, ReadRamU32(hostB, RamOfflineInviteOff + 16));
            Assert.All(ReadRamSlice(hostB, RamOfflineInviteOff + 32, 16), static b => Assert.Equal(0, b));
            Assert.All(ReadRamSlice(hostB, RamOfflineInviteOff + 64, 32), static b => Assert.Equal(0, b));

            // Attempt 6 with the FORMERLY VALID hash MUST FAIL CLOSED (redeemed count unchanged)!
            var redeemedBefore = ReadRamU32(hostB, RamOfflineInviteOff + 28);
            var seq6 = ReadRamU64(hostB, pOffCb + 56) + 1UL;
            var causal6 = ReadRamU64(hostB, pOffCb + 64);
            var latePt = BuildHio1Plaintext(causal6, freshHash);
            var lateWire = SealFlipSessionPacket(bRxKeyC, bLocalSidC, seq6, latePt);
            sw.Transmit(new NicFrameHeader(bobHw, carolHw, NicProtocolTags.Flip, (ushort)lateWire.Length, 0), lateWire, 0);
            Assert.True(hostB.StepFrameTick() > 0UL);

            Assert.Equal(redeemedBefore, ReadRamU32(hostB, RamOfflineInviteOff + 28));
            Assert.Equal(2, ReadAllContacts(hostB).Count);
        }
    }
}
