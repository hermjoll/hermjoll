using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Hermjoll.NativeDesktop;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Nic;
using Laeradr.Peripherals.Storage;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.NativeOsAcceptance.Tests;

/// <summary>
/// Full-stack zero-mock on-chip acceptance verification for Ring <c>R8-17</c>
/// (<b>Gate 18</b> — Live 3-Party Mutual-Persona Introductions over PQ-FLIP:
/// Auto-Probe Online Contacts, Explicit <c>[Vouch]</c> on Introducer &amp; Explicit <c>[Accept]</c> on Target):
/// <list type="bullet">
///   <item>Live 3-machine loopback UDP (<c>Gordon1</c>, <c>Gordon2</c>, <c>Gordon3</c> on <c>16×16</c> silicon):
///     connect <c>Gordon1 &lt;-&gt; Gordon2</c> and <c>Gordon2 &lt;-&gt; Gordon3</c> via <c>+ Invite</c>,
///     then drag <c>Gordon3</c> onto <c>Contacts</c> on <c>Gordon1</c> -&gt; automatic private <c>"HIMQ"</c>/<c>"HIMR"</c>
///     probing discovers <c>Gordon2</c> -&gt; <c>Gordon1</c> clicks <c>[Request Vouch]</c> (<c>"HIRQ"</c>) -&gt;
///     <c>Gordon2</c> clicks <c>[Vouch]</c> (Ed25519-signed <c>"HIVH"</c>) -&gt; <c>Gordon3</c> clicks <c>[Accept]</c>
///     (Ed25519-signed <c>"HIAC"</c>) -&gt; reciprocal <c>Contacts</c> bound to 256-bit <c>persona_id</c> with
///     <c>intro_flags == 2</c>, preserving focus (<c>U2</c>) across all 3 machines, live bidirectional <c>"HMSG"</c>,
///     and cold-reboot <c>"HANT"</c> persistence.</item>
///   <item>Unintroduced empty-slot drag auto-probe &amp; in-place transition upon <c>Vouch</c> + <c>Accept</c>.</item>
///   <item>Full cryptographic &amp; privacy security negative controls across 4 nodes: stranger <c>"HIMQ"</c> probe
///     zero-disclosure, voucher <c>[Decline]</c>, target <c>[Decline]</c>, secondary <c>[Offline]</c> fallback,
///     non-contact Ed25519-signed <c>"HIVH"</c> rejection, 1-bit signature tamper on <c>"HIVH"</c> &amp; <c>"HIAC"</c>,
///     compromised-voucher <c>"HIAC"</c> forgery rejection, stale-nonce &amp; replay rejection, spoofed <c>"HIDC"</c>
///     rejection, and <c>Super+L</c> 1024 B <c>RamMutualIntroOff</c> volatile zeroization.</item>
/// </list>
/// </summary>
[Collection("NativeLoopbackUdp")]
public sealed class R817MutualPersonaIntroAcceptanceTests
{
    private const int RamLocalRosterOff = 10240;
    private const int RamRemoteRosterOff = 13312;
    private const int RosterStride = 320;
    private const int RamSysActiveKeysOff = 16896;
    private const int RamSpawnMetaOff = 20480;
    private const int RamContactsUiOff = 24832;
    private const int RamContactsTableOff = 25344;
    private const int ContactStride = 192;
    private const int ContactPersonaIdOff = 160;
    private const int RamMessagesOff = 27648;
    private const int MessageStride = 160;
    private const int RamMessageBodiesOff = 34560;
    private const int MessageBodyStride = 256;
    private const int RamOfflineInviteOff = 38976;
    private const int RamMutualIntroOff = 39104;
    private const int RamFlipPeersOff = 4096;
    private const int FlipPeerStride = 320;
    private const int RamNotif0ActionCodeOff = 21612;

    private static readonly DateTimeOffset FixedUtcTimestamp = new(2026, 12, 22, 16, 30, 0, TimeSpan.Zero);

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

    private static string ReadAsciiString(NativeMachineHost host, int offset, int len) =>
        len <= 0 ? string.Empty : Encoding.ASCII.GetString(ReadRamSlice(host, offset, len));

    private static byte[] ReadRosterPersonaId(NativeMachineHost host, int rosterBase, int slot) =>
        ReadRamSlice(host, rosterBase + (slot * RosterStride) + 40, 32);

    private static List<(int Slot, uint ContactId, string Petname, string Domain, uint IntroFlags, uint VouchCid, byte[] PersonaId)> ReadAllContacts(NativeMachineHost host)
    {
        var list = new List<(int, uint, string, string, uint, uint, byte[])>();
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
            var vcid = ReadRamU32(host, off + 148);
            var pid = ReadRamSlice(host, off + ContactPersonaIdOff, 32);
            list.Add((i, cid, name, dom, iflags, vcid, pid));
        }

        return list;
    }

    private static List<(int Slot, uint MsgId, uint ContactId, string Sender, string FullBody)> ReadAllMessages(NativeMachineHost host)
    {
        var list = new List<(int, uint, uint, string, string)>();
        for (var i = 0; i < 16; i++)
        {
            var off = RamMessagesOff + (i * MessageStride);
            if (ReadRamU32(host, off) == 0u)
            {
                continue;
            }

            var mid = ReadRamU32(host, off + 4);
            var cid = ReadRamU32(host, off + 12);
            var slen = (int)Math.Min(ReadRamU32(host, off + 136), 20u);
            var sender = ReadAsciiString(host, off + 140, slen);
            var bBuf = ReadRamSlice(host, RamMessageBodiesOff + (i * MessageBodyStride), MessageBodyStride);
            var blen = (int)bBuf[0];
            var body = blen > 0 ? Encoding.ASCII.GetString(bBuf, 1, blen) : string.Empty;
            list.Add((i, mid, cid, sender, body));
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

    private static (int X, int Y) SurfacePx((int X, int Y, int W, int H) rect, double px, double py, double surfH = 520.0) =>
        (rect.X + (int)Math.Round((px / 390.0) * rect.W), rect.Y + (int)Math.Round((py / surfH) * rect.H));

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
        Assert.Equal(0u, ReadRamU32(host, 8));
    }

    private static void TypePassphraseAndSubmit(NativeMachineHost host, string passphrase)
    {
        TypeAscii(host, passphrase);
        host.InjectKeyEvent(13u, 0u, isPressed: true);
        Assert.True(host.StepFrameTick() > 0UL);
        Assert.True(host.StepFrameTick() > 0UL);
        Assert.Equal(0u, ReadRamU32(host, 8));
    }

    private static void DragBetween(NativeMachineHost host, (int X, int Y) from, (int X, int Y) to, int moveSteps = 30)
    {
        host.InjectPointerEvent(NativeMachineHost.EventPointerDown, from.X, from.Y, buttons: 1u);
        for (var i = 1; i <= moveSteps; i++)
        {
            var t = (double)i / moveSteps;
            var mx = from.X + (int)Math.Round((to.X - from.X) * t);
            var my = from.Y + (int)Math.Round((to.Y - from.Y) * t);
            host.InjectPointerEvent(NativeMachineHost.EventPointerMove, mx, my, buttons: 1u);
        }

        host.InjectPointerEvent(NativeMachineHost.EventPointerUp, to.X, to.Y, buttons: 0u);
        Assert.True(host.StepFrameTick() > 0UL);
    }

    private static int FindPeerSlotByNodeId(NativeMachineHost host, byte[] nodeId)
    {
        for (var i = 0; i < 4; i++)
        {
            var off = RamFlipPeersOff + (i * FlipPeerStride);
            if (ReadRamU32(host, off) == 0u)
            {
                continue;
            }

            if (ReadRamSlice(host, off + 72, 32).AsSpan().SequenceEqual(nodeId))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindRemoteMeshRowIndex(NativeMachineHost host, string targetName)
    {
        var names = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var off = RamRemoteRosterOff + (i * RosterStride);
            if (ReadRamU32(host, off) == 0u)
            {
                continue;
            }

            var len = (int)Math.Min(ReadRamU32(host, off + 8), 24u);
            names.Add(ReadAsciiString(host, off + 136, len));
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names.FindIndex(n => string.Equals(n, targetName, StringComparison.OrdinalIgnoreCase));
    }

    private static void SetDirectoryScopeMesh(NativeMachineHost host, (int X, int Y, int W, int H) dirRect)
    {
        InjectClick(host, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        InjectClick(host, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        InjectClick(host, SurfacePx(dirRect, 340.0, 40.0, 244.0));
        Assert.True(host.StepFrameTick() > 0UL);
    }

    private static void ConnectPairViaOfflineInvite(
        NativeMachineHost inviter,
        NativeMachineHost joiner,
        string inviterName,
        (int X, int Y, int W, int H) dirRect,
        (int X, int Y, int W, int H) contactsRect,
        bool isUdp)
    {
        ClickAt(inviter, SurfacePx(contactsRect, 202.0, 14.0));
        Assert.Equal(1u, ReadRamU32(inviter, RamOfflineInviteOff + 0));
        var code = ReadAsciiString(inviter, RamOfflineInviteOff + 32, 9);
        Assert.Equal('-', code[4]);

        var rowIdx = FindRemoteMeshRowIndex(joiner, inviterName);
        Assert.True(rowIdx >= 0, $"Remote persona '{inviterName}' not found in joiner's Directory Mesh roster.");
        var rowY = 114.0 + (rowIdx * 26.0);

        DragBetween(joiner, SurfacePx(dirRect, 120.0, rowY, 244.0), SurfacePx(contactsRect, 195.0, 260.0));
        ClickAt(joiner, SurfacePx(contactsRect, 195.0, 499.0)); // [Offline Passphrase]
        Assert.Equal(1u, ReadRamU32(joiner, RamContactsUiOff + 48));

        ClickAt(joiner, SurfacePx(contactsRect, 150.0, 420.0));
        TypeAscii(joiner, code);
        joiner.InjectKeyEvent(13u, 0u, isPressed: true);
        Assert.True(joiner.StepFrameTick() > 0UL);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 15_000)
        {
            Assert.True(inviter.StepFrameTick() > 0UL);
            Assert.True(joiner.StepFrameTick() > 0UL);
            var invHasJoiner = ReadAllContacts(inviter).Any(c => c.PersonaId.AsSpan().SequenceEqual(ReadRosterPersonaId(joiner, RamLocalRosterOff, 0)));
            var joinHasInv = ReadAllContacts(joiner).Any(c => c.PersonaId.AsSpan().SequenceEqual(ReadRosterPersonaId(inviter, RamLocalRosterOff, 0)));
            if (invHasJoiner && joinHasInv)
            {
                return;
            }

            if (isUdp)
            {
                Thread.Sleep(5);
            }
        }

        Assert.Fail($"Timed out completing + Invite handshake with '{inviterName}'.");
    }

    private static byte[] SealFlipSessionPacket(byte[] sessionKey, ulong dstSessionId, ulong packetSeq, byte[] innerPlaintext)
    {
        var header = new byte[32];
        // Exact FlipWireHeader encoding (net_flip_codec.vrd:209-225):
        //   [0..3]: magic("HF"=0x4648) | version(1) | packet_kind(PktSessionData=4)
        //   [4..7]: flags(FlagEncrypted=1 | FlagUnderlayL2=8 = 9) | hop_limit(8) | reserved(0)
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 0x0401_4648u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 0x0008_0009u);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8, 8), dstSessionId);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16, 8), packetSeq);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(24, 2), (ushort)innerPlaintext.Length);

        // 96-bit AEAD nonce = 0x00000000 || packet_seq_le (net_flip_codec.vrd:873-874)
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(0, 4), 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4, 8), packetSeq);

        var ct = new byte[innerPlaintext.Length];
        var tag = new byte[16];
        using (var aead = new ChaCha20Poly1305(sessionKey))
        {
            aead.Encrypt(nonce, innerPlaintext, ct, tag, header);
        }

        var packet = new byte[32 + innerPlaintext.Length + 16];
        header.CopyTo(packet, 0);
        ct.CopyTo(packet, 32);
        tag.CopyTo(packet, 32 + innerPlaintext.Length);
        return packet;
    }

    private static byte[] SignEd25519Transcript(byte[] privKey32, bool isAccept, byte[] reqPid, byte[] tgtPid, byte[] introPid, ulong nonce)
    {
        var transcript = new byte[128];
        Encoding.ASCII.GetBytes(isAccept ? "HERMJOLL-INTRO-ACCPT-V1\0" : "HERMJOLL-INTRO-VOUCH-V1\0").CopyTo(transcript, 0);
        reqPid.CopyTo(transcript, 24);
        tgtPid.CopyTo(transcript, 56);
        introPid.CopyTo(transcript, 88);
        BinaryPrimitives.WriteUInt64LittleEndian(transcript.AsSpan(120, 8), nonce);

        var crypto = new CryptoEdgeActor(1u, new BufferCapTable());
        var resp = crypto.HandleMessage(new EdgeIoRequest(
            1u,
            0,
            0UL,
            0u,
            CryptoCommandIds.Ed25519Sign,
            CryptoDispatchMode.Inline,
            CryptoWireCodec.EncodeEd25519Sign(privKey32, transcript),
            CapPermissions.Send | CapPermissions.Write));
        Assert.True(resp.Succeeded);
        return resp.PayloadBytes.ToArray();
    }

    private static byte[] BuildHimqPlaintext(ulong causalSeq, uint probeNonce, byte[] targetPid)
    {
        var buf = new byte[88];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0020u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 80u);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), 100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), causalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 0x4849_4D51_0000_0001UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), 0x514D_4948UL | ((ulong)probeNonce << 32));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x514D_4948u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), probeNonce);
        targetPid.CopyTo(buf.AsSpan(56, 32));
        return buf;
    }

    private static byte[] BuildHivhPlaintext(
        ulong causalSeq,
        byte[] reqPid,
        byte[] tgtPid,
        byte[] introPid,
        byte[] introPub,
        byte[] vouchSig,
        string reqName,
        string reqDom,
        ulong reqNonce)
    {
        var buf = new byte[304];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0020u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 296u);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), 100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), causalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 0x4849_5648_0000_0001UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), reqNonce);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x4856_4948u);
        var nb = Encoding.ASCII.GetBytes(reqName);
        var db = Encoding.ASCII.GetBytes(reqDom);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), (uint)nb.Length | ((uint)db.Length << 16));
        reqPid.CopyTo(buf.AsSpan(56, 32));
        tgtPid.CopyTo(buf.AsSpan(88, 32));
        introPid.CopyTo(buf.AsSpan(120, 32));
        introPub.CopyTo(buf.AsSpan(152, 32));
        vouchSig.CopyTo(buf.AsSpan(184, 64));
        nb.CopyTo(buf.AsSpan(248, nb.Length));
        db.CopyTo(buf.AsSpan(272, db.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(296, 8), reqNonce);
        return buf;
    }

    private static byte[] BuildHiacPlaintext(
        ulong causalSeq,
        byte[] reqPid,
        byte[] tgtPid,
        byte[] introPid,
        byte[] tgtPub,
        byte[] acceptSig,
        ulong reqNonce)
    {
        var buf = new byte[256];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0020u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 248u);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), 100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), causalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 0x4849_4143_0000_0001UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), reqNonce);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x4341_4948u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), 0u);
        reqPid.CopyTo(buf.AsSpan(56, 32));
        tgtPid.CopyTo(buf.AsSpan(88, 32));
        introPid.CopyTo(buf.AsSpan(120, 32));
        tgtPub.CopyTo(buf.AsSpan(152, 32));
        acceptSig.CopyTo(buf.AsSpan(184, 64));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(248, 8), reqNonce);
        return buf;
    }

    private static byte[] BuildHidcPlaintext(ulong causalSeq, uint reason, byte[] tgtPid, byte[] introPid, ulong reqNonce)
    {
        var buf = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x0020u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 120u);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), 100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16, 8), 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), causalSeq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), 0x4849_4443_0000_0001UL);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), reqNonce);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 0x4344_4948u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), reason);
        tgtPid.CopyTo(buf.AsSpan(56, 32));
        introPid.CopyTo(buf.AsSpan(88, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(120, 8), reqNonce);
        return buf;
    }

    private static void SendInjectedFlip(VirtualSwitchBackend sw, NativeMachineHost targetHost, ulong targetHw, ulong senderHw, byte[] senderPid, byte[] plaintext)
    {
        var slot = FindPeerSlotByNodeId(targetHost, senderPid);
        Assert.True(slot >= 0);
        var pOff = RamFlipPeersOff + (slot * FlipPeerStride);
        var rxKey = ReadRamSlice(targetHost, pOff + 136, 32);
        var localSid = ReadRamU64(targetHost, pOff + 24);
        var rxSeq = ReadRamU64(targetHost, pOff + 56);
        var delivBefore = ReadRamU32(targetHost, 144);
        var rejBefore = ReadRamU32(targetHost, 280);
        var wire = SealFlipSessionPacket(rxKey, localSid, rxSeq + 1UL, plaintext);
        sw.Transmit(new NicFrameHeader(targetHw, senderHw, NicProtocolTags.Flip, (ushort)wire.Length, 0), wire, 0);
        Assert.True(targetHost.StepFrameTick() > 0UL);
        // Non-vacuity proof: EVERY injected frame MUST pass FLIP header decoding, ChaCha20-Poly1305 AEAD open,
        // replay window, and causal ActorSend delivery right into HandleFlipMutualIntroRx!
        Assert.Equal(delivBefore + 1u, ReadRamU32(targetHost, 144));
        Assert.Equal(rejBefore, ReadRamU32(targetHost, 280));
    }

    private static ulong NextCausalFor(NativeMachineHost targetHost, byte[] senderPid)
    {
        var slot = FindPeerSlotByNodeId(targetHost, senderPid);
        Assert.True(slot >= 0);
        return ReadRamU64(targetHost, RamFlipPeersOff + (slot * FlipPeerStride) + 64);
    }

    /// <summary>
    /// <b>Gate 18A:</b> Live 3-machine loopback UDP end-to-end mutual-Persona introduction
    /// (<c>Gordon1 &lt;-&gt; Gordon2 &lt;-&gt; Gordon3</c>) matching the exact human-architect scenario:
    /// auto-probe online contacts -&gt; <c>[Request Vouch]</c> -&gt; explicit <c>[Vouch]</c> (Ed25519) -&gt;
    /// explicit <c>[Accept]</c> (Ed25519) -&gt; reciprocal <c>Contacts</c>, <c>U2</c> focus preservation,
    /// live bidirectional <c>"HMSG"</c>, and cold-reboot <c>"HANT"</c> persistence.
    /// </summary>
    [Fact]
    public void R8_17_Gate18_LiveThreeMachine_Gordon1_Gordon2_Gordon3_MutualVouch_Accept_And_Reboot_OnChip()
    {
        var image = NativeOsAcceptanceTests.SharedImage;
        const int vpW = 1920;
        const int vpH = 1080;
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var docRect = ProjectOptionCSlot(0, 0, 2, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        var tempDir = Path.Combine(Path.GetTempPath(), $"hermjoll-r817-gate18a-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var disk1 = Path.Combine(tempDir, "gordon1.hdsk");
        var disk2 = Path.Combine(tempDir, "gordon2.hdsk");
        var disk3 = Path.Combine(tempDir, "gordon3.hdsk");

        try
        {
            byte[] g1Pid;
            byte[] g2Pid;
            byte[] g3Pid;

            using (var host1 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative, DiskImagePath: disk1, DiskBlockCount: 256,
                UdpPort: 0, EnableAutoUdpDiscovery: true, DeterministicEntropySeed: 0x0817_18A0_1111_0001UL,
                UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH)))
            using (var host2 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative, DiskImagePath: disk2, DiskBlockCount: 256,
                UdpPort: 0, EnableAutoUdpDiscovery: true, DeterministicEntropySeed: 0x0817_18A0_2222_0002UL,
                UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH)))
            using (var host3 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative, DiskImagePath: disk3, DiskBlockCount: 256,
                UdpPort: 0, EnableAutoUdpDiscovery: true, DeterministicEntropySeed: 0x0817_18A0_3333_0003UL,
                UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH)))
            {
                Assert.True(host1.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
                Assert.True(host2.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
                Assert.True(host3.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

                CreatePersonaViaFlowB(host1, "Gordon1", "g1-vault-pass");
                CreatePersonaViaFlowB(host2, "Gordon2", "g2-vault-pass");
                CreatePersonaViaFlowB(host3, "Gordon3", "g3-vault-pass");

                g1Pid = ReadRosterPersonaId(host1, RamLocalRosterOff, 0);
                g2Pid = ReadRosterPersonaId(host2, RamLocalRosterOff, 0);
                g3Pid = ReadRosterPersonaId(host3, RamLocalRosterOff, 0);

                Assert.Empty(ReadAllContacts(host1));
                Assert.Empty(ReadAllContacts(host2));
                Assert.Empty(ReadAllContacts(host3));

                // Autonomous loopback UDP discovery -> 2 established PQ-FLIP peers & 2 remote personas each
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 30_000)
                {
                    Assert.True(host1.StepFrameTick() > 0UL);
                    Assert.True(host2.StepFrameTick() > 0UL);
                    Assert.True(host3.StepFrameTick() > 0UL);
                    if (ReadRamU32(host1, 140) >= 2u && ReadRamU32(host2, 140) >= 2u && ReadRamU32(host3, 140) >= 2u &&
                        ReadRamU32(host1, 380) >= 2u && ReadRamU32(host2, 380) >= 2u && ReadRamU32(host3, 380) >= 2u)
                    {
                        break;
                    }

                    Thread.Sleep(5);
                }

                Assert.Equal(2u, ReadRamU32(host1, 140));
                Assert.Equal(2u, ReadRamU32(host2, 140));
                Assert.Equal(2u, ReadRamU32(host3, 140));

                SetDirectoryScopeMesh(host1, dirRect);
                SetDirectoryScopeMesh(host2, dirRect);

                // Step 1: Connect Gordon1 <-> Gordon2 via + Invite
                ConnectPairViaOfflineInvite(host2, host1, "Gordon2", dirRect, contactsRect, isUdp: true);
                // Step 2: Connect Gordon2 <-> Gordon3 via + Invite
                ConnectPairViaOfflineInvite(host3, host2, "Gordon3", dirRect, contactsRect, isUdp: true);

                Assert.Single(ReadAllContacts(host1));
                Assert.Equal(2, ReadAllContacts(host2).Count);
                Assert.Single(ReadAllContacts(host3));

                // Focus Documentation (comp_id = 3) on all 3 machines to prove U2 (zero focus steal!)
                ClickAt(host1, SurfacePx(docRect, 195.0, 260.0));
                ClickAt(host2, SurfacePx(docRect, 195.0, 260.0));
                ClickAt(host3, SurfacePx(docRect, 195.0, 260.0));
                Assert.Equal(3u, ReadRamU32(host1, 116));
                Assert.Equal(3u, ReadRamU32(host2, 116));
                Assert.Equal(3u, ReadRamU32(host3, 116));

                // Step 3: Gordon1 drags Gordon3 from Directory -> Contacts!
                // PointerDown on Directory (comp_id = 2) legitimately focuses Directory (2); dropping on Contacts (4)
                // and interacting with Contacts' Notification Drawer MUST preserve focused_comp_id == 2 (Invariant U2!).
                var g3Row = FindRemoteMeshRowIndex(host1, "Gordon3");
                Assert.True(g3Row >= 0);
                DragBetween(host1, SurfacePx(dirRect, 120.0, 114.0 + (g3Row * 26.0), 244.0), SurfacePx(contactsRect, 195.0, 260.0));
                Assert.Equal(1u, ReadRamU32(host1, RamMutualIntroOff + 0)); // MutualStateProbing (1)
                Assert.Equal(2u, ReadRamU32(host1, 116));                  // U2 focus preserved (did NOT steal to Contacts=4)!

                // Pump UDP ticks until Gordon1 discovers mutual voucher Gordon2 via HIMQ/HIMR!
                sw.Restart();
                while (sw.ElapsedMilliseconds < 15_000 && ReadRamU32(host1, RamMutualIntroOff + 0) != 2u)
                {
                    Assert.True(host2.StepFrameTick() > 0UL);
                    Assert.True(host3.StepFrameTick() > 0UL);
                    Assert.True(host1.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                }

                Assert.Equal(2u, ReadRamU32(host1, RamMutualIntroOff + 0)); // MutualStateFoundVoucher (2)!
                Assert.Equal(g2Pid, ReadRamSlice(host1, RamMutualIntroOff + 96, 32));
                Assert.Equal("Gordon2", ReadAsciiString(host1, RamMutualIntroOff + 176, (int)ReadRamU32(host1, RamMutualIntroOff + 48)));
                Assert.Equal(4u, ReadRamU32(host1, RamNotif0ActionCodeOff) & 0xFFFFu); // NotifActionRequestMutualVouch (4)!
                Assert.Equal(2u, ReadRamU32(host1, 116));                               // U2 preserved!
                Assert.Single(ReadAllContacts(host1));
                Assert.Single(ReadAllContacts(host3));

                // Step 4: Gordon1 clicks [Request Vouch] (Primary action on Drawer, x=195, y=499) -> sends HIRQ to Gordon2!
                ClickAt(host1, SurfacePx(contactsRect, 195.0, 499.0));
                Assert.Equal(3u, ReadRamU32(host1, RamMutualIntroOff + 0)); // MutualStateWaitingVouch (3)!
                Assert.Equal(2u, ReadRamU32(host1, 116));                   // U2 preserved!

                // Pump UDP until Gordon2 receives HIRQ and opens NotifActionApproveVouch (5)!
                sw.Restart();
                while (sw.ElapsedMilliseconds < 15_000 && ReadRamU32(host2, RamMutualIntroOff + 320) == 0u)
                {
                    Assert.True(host2.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                }

                Assert.Equal(1u, ReadRamU32(host2, RamMutualIntroOff + 320));
                Assert.Equal("Gordon1", ReadAsciiString(host2, RamMutualIntroOff + 416, (int)ReadRamU32(host2, RamMutualIntroOff + 332)));
                Assert.Equal("Gordon3", ReadAsciiString(host2, RamMutualIntroOff + 440, (int)ReadRamU32(host2, RamMutualIntroOff + 336)));
                Assert.Equal(5u, ReadRamU32(host2, RamNotif0ActionCodeOff) & 0xFFFFu); // NotifActionApproveVouch (5)!
                Assert.Equal(3u, ReadRamU32(host2, 116));                               // U2 preserved on Gordon2!

                // Step 5: Gordon2 clicks [Vouch] -> signs Ed25519 HIVH and sends to Gordon3!
                ClickAt(host2, SurfacePx(contactsRect, 195.0, 499.0));
                Assert.Equal(0u, ReadRamU32(host2, RamMutualIntroOff + 320)); // Section B wiped after TX!
                Assert.Equal(3u, ReadRamU32(host2, 116));                     // U2 preserved!

                // Pump UDP until Gordon3 verifies Ed25519 HIVH and opens NotifActionAcceptVouch (6)!
                sw.Restart();
                while (sw.ElapsedMilliseconds < 15_000 && ReadRamU32(host3, RamMutualIntroOff + 576) == 0u)
                {
                    Assert.True(host3.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                }

                Assert.Equal(1u, ReadRamU32(host3, RamMutualIntroOff + 576));
                Assert.Equal("Gordon2", ReadAsciiString(host3, RamMutualIntroOff + 688, (int)ReadRamU32(host3, RamMutualIntroOff + 592)));
                Assert.Equal("Gordon1", ReadAsciiString(host3, RamMutualIntroOff + 712, (int)ReadRamU32(host3, RamMutualIntroOff + 596)));
                Assert.Equal(6u, ReadRamU32(host3, RamNotif0ActionCodeOff) & 0xFFFFu); // NotifActionAcceptVouch (6)!
                Assert.Equal(3u, ReadRamU32(host3, 116));                               // U2 preserved on Gordon3!
                Assert.Single(ReadAllContacts(host1));
                Assert.Single(ReadAllContacts(host3));

                // Step 6: Gordon3 clicks [Accept] -> adds Gordon1 & sends Ed25519-signed HIAC to Gordon1!
                ClickAt(host3, SurfacePx(contactsRect, 195.0, 499.0));
                Assert.Equal(0u, ReadRamU32(host3, RamMutualIntroOff + 576)); // Section C wiped after TX!
                var g3Contacts = ReadAllContacts(host3);
                Assert.Equal(2, g3Contacts.Count);
                var g1OnG3 = Assert.Single(g3Contacts, c => c.PersonaId.AsSpan().SequenceEqual(g1Pid));
                Assert.Equal("Gordon1", g1OnG3.Petname);
                Assert.Equal(2u, g1OnG3.IntroFlags);
                Assert.True(g1OnG3.VouchCid > 0u);

                // Pump UDP until Gordon1 verifies Ed25519 HIAC and reciprocally adds Gordon3!
                sw.Restart();
                while (sw.ElapsedMilliseconds < 15_000 && ReadAllContacts(host1).Count < 2)
                {
                    Assert.True(host1.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                }

                var g1Contacts = ReadAllContacts(host1);
                Assert.Equal(2, g1Contacts.Count);
                var g3OnG1 = Assert.Single(g1Contacts, c => c.PersonaId.AsSpan().SequenceEqual(g3Pid));
                Assert.Equal("Gordon3", g3OnG1.Petname);
                Assert.Equal(2u, g3OnG1.IntroFlags);
                Assert.True(g3OnG1.VouchCid > 0u);
                Assert.Equal(0u, ReadRamU32(host1, RamMutualIntroOff + 0));

                // Step 7: Live bidirectional encrypted PQ-FLIP messaging between Gordon1 and Gordon3!
                ClickAt(host1, SurfacePx(contactsRect, 150.0, 132.0)); // Gordon3 row (alphabetical: Gordon2=0, Gordon3=1)
                Assert.Equal(g3OnG1.ContactId, ReadRamU32(host1, RamContactsUiOff + 0));
                ClickAt(host1, SurfacePx(contactsRect, 200.0, 490.0));
                for (var s = 0; s < 3; s++)
                {
                    Assert.True(host1.StepFrameTick() > 0UL);
                }

                TypeAsciiChunked(host1, "Thanks Gordon2 for introducing us!");
                ClickAt(host1, SurfacePx(contactsRect, 330.0, 488.0));

                sw.Restart();
                while (sw.ElapsedMilliseconds < 15_000 && !ReadAllMessages(host3).Any(m => m.FullBody == "Thanks Gordon2 for introducing us!"))
                {
                    Assert.True(host3.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                }

                Assert.Contains(ReadAllMessages(host3), m => m.Sender == "Gordon1" && m.FullBody == "Thanks Gordon2 for introducing us!");

                ClickAt(host3, SurfacePx(contactsRect, 150.0, 98.0)); // Gordon1 row (alphabetical: Gordon1=0, Gordon2=1)
                Assert.Equal(g1OnG3.ContactId, ReadRamU32(host3, RamContactsUiOff + 0));
                ClickAt(host3, SurfacePx(contactsRect, 200.0, 490.0));
                for (var s = 0; s < 3; s++)
                {
                    Assert.True(host3.StepFrameTick() > 0UL);
                }

                TypeAsciiChunked(host3, "Great to connect directly!");
                ClickAt(host3, SurfacePx(contactsRect, 330.0, 488.0));

                sw.Restart();
                while (sw.ElapsedMilliseconds < 15_000 && !ReadAllMessages(host1).Any(m => m.FullBody == "Great to connect directly!"))
                {
                    Assert.True(host1.StepFrameTick() > 0UL);
                    Thread.Sleep(5);
                }

                Assert.Contains(ReadAllMessages(host1), m => m.Sender == "Gordon3" && m.FullBody == "Great to connect directly!");

                // Super+L flushes HANT & wipes all 1024 B of RamMutualIntroOff
                host1.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                host3.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
                Assert.True(host1.StepFrameTick() > 0UL);
                Assert.True(host3.StepFrameTick() > 0UL);
                Assert.All(ReadRamSlice(host1, RamMutualIntroOff, 1024), static b => Assert.Equal(0, b));
                Assert.All(ReadRamSlice(host3, RamMutualIntroOff, 1024), static b => Assert.Equal(0, b));
            }

            // Step 8: Cold reboot Gordon1 and Gordon3 from disk -> verify persisted mutual contacts & messages!
            using var reboot1 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative, DiskImagePath: disk1, DiskBlockCount: 256,
                UdpPort: 0, EnableAutoUdpDiscovery: true, DeterministicEntropySeed: 0x0817_18A0_1111_0009UL,
                UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
            using var reboot3 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.DesktopNative, DiskImagePath: disk3, DiskBlockCount: 256,
                UdpPort: 0, EnableAutoUdpDiscovery: true, DeterministicEntropySeed: 0x0817_18A0_3333_0009UL,
                UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
            Assert.True(reboot1.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.True(reboot3.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.All(ReadRamSlice(reboot1, RamMutualIntroOff, 1024), static b => Assert.Equal(0, b));
            Assert.All(ReadRamSlice(reboot3, RamMutualIntroOff, 1024), static b => Assert.Equal(0, b));

            TypePassphraseAndSubmit(reboot1, "g1-vault-pass");
            TypePassphraseAndSubmit(reboot3, "g3-vault-pass");

            var r1Contacts = ReadAllContacts(reboot1);
            var r3Contacts = ReadAllContacts(reboot3);
            Assert.Equal(2, r1Contacts.Count);
            Assert.Equal(2, r3Contacts.Count);
            Assert.Contains(r1Contacts, c => c.Petname == "Gordon3" && c.IntroFlags == 2u && c.PersonaId.AsSpan().SequenceEqual(g3Pid));
            Assert.Contains(r3Contacts, c => c.Petname == "Gordon1" && c.IntroFlags == 2u && c.PersonaId.AsSpan().SequenceEqual(g1Pid));
            Assert.Contains(ReadAllMessages(reboot1), m => m.FullBody == "Great to connect directly!");
            Assert.Contains(ReadAllMessages(reboot3), m => m.FullBody == "Thanks Gordon2 for introducing us!");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    /// <summary>
    /// <b>Gate 18B:</b> Dragging <c>Gordon3</c> onto an empty Gallery grid slot spawns <c>Unintroduced</c>,
    /// automatically probes <c>Gordon2</c>, reveals <c>[Request Mutual Intro]</c>, and smoothly transitions
    /// the spawned compartment in-place to <c>SpawnMetaContactsIntroduced</c> after <c>Vouch</c> + <c>Accept</c>.
    /// </summary>
    [Fact]
    public void R8_17_UnintroducedEmptySlot_AutoProbe_And_InPlaceTransition_OnChip()
    {
        var image = NativeOsAcceptanceTests.SharedImage;
        const int vpW = 1920;
        const int vpH = 1080;
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        var sw = new VirtualSwitchBackend();
        using var host1 = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative, NicBackend: sw, NicHwAddr: 0x0248_4A00_0000_17A1UL,
            DeterministicEntropySeed: 0x0817_18B0_1111_0001UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
        using var host2 = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative, NicBackend: sw, NicHwAddr: 0x0248_4A00_0000_17B2UL,
            DeterministicEntropySeed: 0x0817_18B0_2222_0002UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
        using var host3 = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative, NicBackend: sw, NicHwAddr: 0x0248_4A00_0000_17C3UL,
            DeterministicEntropySeed: 0x0817_18B0_3333_0003UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));

        Assert.True(host1.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(host2.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(host3.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        CreatePersonaViaFlowB(host1, "Gordon1", "g1-pass");
        CreatePersonaViaFlowB(host2, "Gordon2", "g2-pass");
        CreatePersonaViaFlowB(host3, "Gordon3", "g3-pass");

        for (var t = 0; t < 20; t++)
        {
            Assert.True(host1.StepFrameTick() > 0UL);
            Assert.True(host2.StepFrameTick() > 0UL);
            Assert.True(host3.StepFrameTick() > 0UL);
            if (ReadRamU32(host1, 140) >= 2u && ReadRamU32(host2, 140) >= 2u && ReadRamU32(host3, 140) >= 2u &&
                ReadRamU32(host1, 380) >= 2u && ReadRamU32(host2, 380) >= 2u && ReadRamU32(host3, 380) >= 2u)
            {
                break;
            }
        }

        SetDirectoryScopeMesh(host1, dirRect);
        SetDirectoryScopeMesh(host2, dirRect);
        ConnectPairViaOfflineInvite(host2, host1, "Gordon2", dirRect, contactsRect, isUdp: false);
        ConnectPairViaOfflineInvite(host3, host2, "Gordon3", dirRect, contactsRect, isUdp: false);

        // Rotate Gordon1 left so Directory is at relCol=0 and empty slot (-2,0) is at relCol=-1
        ClickAt(host1, (24, vpH / 2));
        var dirCenter = ProjectOptionCSlot(0, 1, 1, vpW, vpH);
        var unintroRect = ProjectOptionCSlot(-1, 0, 2, vpW, vpH);
        var g3Row = FindRemoteMeshRowIndex(host1, "Gordon3");
        Assert.True(g3Row >= 0);

        DragBetween(
            host1,
            SurfacePx(dirCenter, 120.0, 114.0 + (g3Row * 26.0), 244.0),
            (unintroRect.X + (unintroRect.W / 2), unintroRect.Y + (unintroRect.H / 2)));

        Assert.Equal(1u, ReadRamU32(host1, RamSpawnMetaOff + (4 * 64) + 0)); // SpawnMetaContactsUnintroduced!
        Assert.Equal(1u, ReadRamU32(host1, RamMutualIntroOff + 0));         // Auto-probing!

        // Gordon2 replies HIMR -> Gordon1's Unintroduced compartment now offers [Request Mutual Intro]!
        Assert.True(host2.StepFrameTick() > 0UL);
        Assert.True(host1.StepFrameTick() > 0UL);
        Assert.Equal(2u, ReadRamU32(host1, RamMutualIntroOff + 0));         // MutualStateFoundVoucher!

        // Click [Request Mutual Intro] inside spawned Unintroduced view (x=195, y=155 -> CntHitUnintroMutual)
        ClickAt(host1, SurfacePx(unintroRect, 195.0, 155.0));
        Assert.Equal(3u, ReadRamU32(host1, RamMutualIntroOff + 0));         // MutualStateWaitingVouch!

        // Gordon2 receives HIRQ -> clicks [Vouch]
        Assert.True(host2.StepFrameTick() > 0UL);
        Assert.Equal(1u, ReadRamU32(host2, RamMutualIntroOff + 320));
        ClickAt(host2, SurfacePx(contactsRect, 195.0, 499.0));

        // Gordon3 receives verified HIVH -> clicks [Accept]
        Assert.True(host3.StepFrameTick() > 0UL);
        Assert.Equal(1u, ReadRamU32(host3, RamMutualIntroOff + 576));
        ClickAt(host3, SurfacePx(contactsRect, 195.0, 499.0));

        // Gordon1 receives verified HIAC -> spawned Unintroduced compartment transitions IN-PLACE to Introduced!
        Assert.True(host1.StepFrameTick() > 0UL);
        Assert.Equal(2u, ReadRamU32(host1, RamSpawnMetaOff + (4 * 64) + 0)); // SpawnMetaContactsIntroduced!
        var g3Pid = ReadRosterPersonaId(host3, RamLocalRosterOff, 0);
        Assert.Contains(ReadAllContacts(host1), c => c.PersonaId.AsSpan().SequenceEqual(g3Pid) && c.IntroFlags == 2u);
    }

    /// <summary>
    /// <b>Gate 18C (Security Negative Controls):</b> Verifies all fail-closed privacy, consent,
    /// Ed25519 signature, replay, cross-peer forgery, and Lock wipe guarantees on 4 live nodes.
    /// </summary>
    [Fact]
    public void R8_17_SecurityNegControls_StrangerProbe_Decline_ForgedEd25519VouchAccept_And_Replay_OnChip()
    {
        var image = NativeOsAcceptanceTests.SharedImage;
        const int vpW = 1920;
        const int vpH = 1080;
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        const ulong aliceHw = 0x0248_4A00_0000_18A1UL;
        const ulong bobHw = 0x0248_4A00_0000_18B2UL;
        const ulong carolHw = 0x0248_4A00_0000_18C3UL;
        const ulong malloryHw = 0x0248_4A00_0000_18D4UL;

        var sw = new VirtualSwitchBackend();
        using var hostA = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative, NicBackend: sw, NicHwAddr: aliceHw,
            DeterministicEntropySeed: 0x0817_5EC0_AAAA_0001UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
        using var hostB = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative, NicBackend: sw, NicHwAddr: bobHw,
            DeterministicEntropySeed: 0x0817_5EC0_BBBB_0002UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
        using var hostC = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative, NicBackend: sw, NicHwAddr: carolHw,
            DeterministicEntropySeed: 0x0817_5EC0_CCCC_0003UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
        using var hostM = new NativeMachineHost(new NativeMachineConfig(
            Profile: ChipProfileKind.DesktopNative, NicBackend: sw, NicHwAddr: malloryHw,
            DeterministicEntropySeed: 0x0817_5EC0_DDDD_0004UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));

        Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostC.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
        Assert.True(hostM.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

        CreatePersonaViaFlowB(hostA, "Alice", "alice-pass");
        CreatePersonaViaFlowB(hostB, "Bob", "bob-pass");
        CreatePersonaViaFlowB(hostC, "Carol", "carol-pass");
        CreatePersonaViaFlowB(hostM, "Mallory", "mallory-pass");

        var alicePid = ReadRosterPersonaId(hostA, RamLocalRosterOff, 0);
        var bobPid = ReadRosterPersonaId(hostB, RamLocalRosterOff, 0);
        var carolPid = ReadRosterPersonaId(hostC, RamLocalRosterOff, 0);
        var malloryPid = ReadRosterPersonaId(hostM, RamLocalRosterOff, 0);

        for (var t = 0; t < 35; t++)
        {
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostC.StepFrameTick() > 0UL);
            Assert.True(hostM.StepFrameTick() > 0UL);
            if (ReadRamU32(hostA, 140) >= 3u && ReadRamU32(hostB, 140) >= 3u &&
                ReadRamU32(hostC, 140) >= 3u && ReadRamU32(hostM, 140) >= 3u &&
                ReadRamU32(hostA, 380) >= 3u && ReadRamU32(hostB, 380) >= 3u &&
                ReadRamU32(hostC, 380) >= 3u && ReadRamU32(hostM, 380) >= 3u)
            {
                break;
            }
        }

        Assert.Equal(3u, ReadRamU32(hostA, 140));
        Assert.Equal(3u, ReadRamU32(hostB, 140));
        Assert.Equal(3u, ReadRamU32(hostC, 140));
        Assert.Equal(3u, ReadRamU32(hostM, 140));

        SetDirectoryScopeMesh(hostA, dirRect);
        SetDirectoryScopeMesh(hostB, dirRect);
        ConnectPairViaOfflineInvite(hostC, hostB, "Carol", dirRect, contactsRect, isUdp: false);

        // --- (1) Stranger HIMQ Probe Zero-Disclosure: Mallory is NOT a Contact of Bob -> Bob MUST NOT reply! ---
        {
            var mRxBefore = ReadRamU32(hostM, 144);
            var himq = BuildHimqPlaintext(NextCausalFor(hostB, malloryPid), probeNonce: 77u, targetPid: carolPid);
            SendInjectedFlip(sw, hostB, bobHw, malloryHw, malloryPid, himq);
            Assert.Equal(0u, ReadRamU32(hostB, RamMutualIntroOff + 832));
            Assert.True(hostM.StepFrameTick() > 0UL);
            Assert.Equal(mRxBefore, ReadRamU32(hostM, 144));
        }

        // Now connect Alice <-> Bob via + Invite (so Bob knows both Alice and Carol!)
        ConnectPairViaOfflineInvite(hostB, hostA, "Bob", dirRect, contactsRect, isUdp: false);

        // --- (2) Secondary [Offline] fallback button on NotifActionRequestMutualVouch + Voucher [Decline] ---
        {
            var carolRow = FindRemoteMeshRowIndex(hostA, "Carol");
            DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0 + (carolRow * 26.0), 244.0), SurfacePx(contactsRect, 195.0, 260.0));
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(2u, ReadRamU32(hostA, RamMutualIntroOff + 0));
            Assert.Equal(4u, ReadRamU32(hostA, RamNotif0ActionCodeOff) & 0xFFFFu); // NotifActionRequestMutualVouch

            // Click secondary [Offline] button (x=60, y=499) -> opens Offline Passphrase prompt & clears mutual state!
            ClickAt(hostA, SurfacePx(contactsRect, 60.0, 499.0));
            Assert.Equal(1u, ReadRamU32(hostA, RamContactsUiOff + 48));
            Assert.Equal(0u, ReadRamU32(hostA, RamMutualIntroOff + 0));
            ClickAt(hostA, SurfacePx(contactsRect, 300.0, 451.0)); // Cancel offline prompt

            // Drag Carol again -> auto-probes with incremented probe_nonce -> Request Vouch -> Bob clicks [Decline]!
            DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0 + (carolRow * 26.0), 244.0), SurfacePx(contactsRect, 195.0, 260.0));
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(2u, ReadRamU32(hostA, RamMutualIntroOff + 0));
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 499.0)); // [Request Vouch]
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(hostB, RamMutualIntroOff + 320));

            // Bob clicks [Decline] (Dismiss button, x=330, y=499) -> sends HIDC(reason=1) to Alice, ZERO HIVH to Carol!
            ClickAt(hostB, SurfacePx(contactsRect, 330.0, 499.0));
            Assert.True(hostC.StepFrameTick() > 0UL);
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576));
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(4u, ReadRamU32(hostA, RamMutualIntroOff + 0)); // MutualStateDeclinedByVoucher (4)!
            Assert.Single(ReadAllContacts(hostA));
            Assert.Single(ReadAllContacts(hostC));
        }

        // --- (3) Target [Decline] (Carol clicks [Decline]) -> records last_done_nonce & sends HIDC(reason=2) ---
        ulong declinedNonce;
        {
            var carolRow = FindRemoteMeshRowIndex(hostA, "Carol");
            DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0 + (carolRow * 26.0), 244.0), SurfacePx(contactsRect, 195.0, 260.0));
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostA.StepFrameTick() > 0UL);
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 499.0)); // [Request Vouch]
            declinedNonce = ReadRamU64(hostA, RamMutualIntroOff + 32);
            Assert.True(declinedNonce >= 2UL);

            Assert.True(hostB.StepFrameTick() > 0UL);
            ClickAt(hostB, SurfacePx(contactsRect, 195.0, 499.0)); // Bob clicks [Vouch]
            Assert.True(hostC.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(hostC, RamMutualIntroOff + 576)); // Verified HIVH!

            // Carol clicks [Decline] (x=330, y=499)!
            ClickAt(hostC, SurfacePx(contactsRect, 330.0, 499.0));
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.Equal(5u, ReadRamU32(hostA, RamMutualIntroOff + 0)); // MutualStateDeclinedByTarget (5)!
            Assert.Equal(declinedNonce, ReadRamU64(hostC, RamMutualIntroOff + 616)); // Replay guard recorded!
            Assert.Single(ReadAllContacts(hostA));
            Assert.Single(ReadAllContacts(hostC));
        }

        // --- (4) Forged / Tampered / Non-Contact / Control-Char / A-B-A Replay HIVH on Carol MUST ALL FAIL CLOSED! ---
        {
            var malloryPub = ReadRamSlice(hostM, RamSysActiveKeysOff + 0, 32);
            var malloryPriv = ReadRamSlice(hostM, RamSysActiveKeysOff + 32, 32);
            var bobPub = ReadRamSlice(hostB, RamSysActiveKeysOff + 0, 32);
            var bobPriv = ReadRamSlice(hostB, RamSysActiveKeysOff + 32, 32);
            // Non-vacuity proof: extracted Ed25519 public keys MUST hash directly to each node's self-certifying PersonaId!
            Assert.Equal(malloryPid, SHA256.HashData(malloryPub));
            Assert.Equal(bobPid, SHA256.HashData(bobPub));

            // (4a) Non-contact voucher spoof: Mallory signs a VALID Ed25519 HIVH with Mallory's own key -> Carol REJECTS!
            var mSig = SignEd25519Transcript(malloryPriv, isAccept: false, alicePid, carolPid, malloryPid, nonce: 901UL);
            var mHivh = BuildHivhPlaintext(NextCausalFor(hostC, malloryPid), alicePid, carolPid, malloryPid, malloryPub, mSig, "Alice", "alice.personal", 901UL);
            SendInjectedFlip(sw, hostC, carolHw, malloryHw, malloryPid, mHivh);
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576));

            // (4b) Wrong-pubkey identity spoof: valid Ed25519 signature under Mallory's key sent over Bob's session claiming bobPid -> Carol REJECTS (SHA-256(pub) != bobPid)!
            var wrongKeySig = SignEd25519Transcript(malloryPriv, isAccept: false, alicePid, carolPid, bobPid, nonce: 9015UL);
            var wrongKeyHivh = BuildHivhPlaintext(NextCausalFor(hostC, bobPid), alicePid, carolPid, bobPid, malloryPub, wrongKeySig, "Alice", "alice.personal", 9015UL);
            SendInjectedFlip(sw, hostC, carolHw, bobHw, bobPid, wrongKeyHivh);
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576));

            // (4c) 1-bit signature tamper on real contact Bob's HIVH -> Carol REJECTS via CryptoEd25519VerifyDma!
            var badBobSig = SignEd25519Transcript(bobPriv, isAccept: false, alicePid, carolPid, bobPid, nonce: 902UL);
            badBobSig[0] ^= 0x01;
            var tamperedHivh = BuildHivhPlaintext(NextCausalFor(hostC, bobPid), alicePid, carolPid, bobPid, bobPub, badBobSig, "Alice", "alice.personal", 902UL);
            SendInjectedFlip(sw, hostC, carolHw, bobHw, bobPid, tamperedHivh);
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576));

            // (4d) Direct replay of declinedNonce with valid Bob Ed25519 signature -> Carol REJECTS!
            var replaySig = SignEd25519Transcript(bobPriv, isAccept: false, alicePid, carolPid, bobPid, nonce: declinedNonce);
            var replayHivh = BuildHivhPlaintext(NextCausalFor(hostC, bobPid), alicePid, carolPid, bobPid, bobPub, replaySig, "Alice", "alice.personal", declinedNonce);
            SendInjectedFlip(sw, hostC, carolHw, bobHw, bobPid, replayHivh);
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576));

            // (4e) Control-char / NUL injection in wire req_name for an unknown-to-roster requester -> Carol REJECTS!
            var synthReqPid = SHA256.HashData(Encoding.ASCII.GetBytes("synthetic-unrostered-requester-r817"));
            var ctrlSig = SignEd25519Transcript(bobPriv, isAccept: false, synthReqPid, carolPid, bobPid, nonce: 903UL);
            var ctrlHivh = BuildHivhPlaintext(NextCausalFor(hostC, bobPid), synthReqPid, carolPid, bobPid, bobPub, ctrlSig, "Bad\x07Name", "bad.personal", 903UL);
            SendInjectedFlip(sw, hostC, carolHw, bobHw, bobPid, ctrlHivh);
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576));

            // (4f) Positive control + A-B-A Replay Attack (C-2):
            //      1. Valid injected Bob HIVH (nonce=904) IS ACCEPTED by Carol -> proves our injector & Ed25519 verifier are 100% genuine!
            //      2. Carol declines nonce=904 (now last_done=904, ring has [declinedNonce, 904]).
            //      3. Replaying the OLDER declinedNonce (A-B-A replay) MUST STILL BE REJECTED by the 8-entry replay ring!
            var validPosSig = SignEd25519Transcript(bobPriv, isAccept: false, alicePid, carolPid, bobPid, nonce: 904UL);
            var validPosHivh = BuildHivhPlaintext(NextCausalFor(hostC, bobPid), alicePid, carolPid, bobPid, bobPub, validPosSig, "Alice", "alice.personal", 904UL);
            SendInjectedFlip(sw, hostC, carolHw, bobHw, bobPid, validPosHivh);
            Assert.Equal(1u, ReadRamU32(hostC, RamMutualIntroOff + 576));
            Assert.Equal(6u, ReadRamU32(hostC, RamNotif0ActionCodeOff) & 0xFFFFu); // NotifActionAcceptVouch!
            ClickAt(hostC, SurfacePx(contactsRect, 330.0, 499.0)); // Carol clicks [Decline] on nonce=904
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576));
            Assert.Equal(904UL, ReadRamU64(hostC, RamMutualIntroOff + 616));

            var abaReplayHivh = BuildHivhPlaintext(NextCausalFor(hostC, bobPid), alicePid, carolPid, bobPid, bobPub, replaySig, "Alice", "alice.personal", declinedNonce);
            SendInjectedFlip(sw, hostC, carolHw, bobHw, bobPid, abaReplayHivh);
            Assert.Equal(0u, ReadRamU32(hostC, RamMutualIntroOff + 576)); // A-B-A replay blocked by 8-entry ring!
        }

        // --- (5) Forged / Tampered / Stale-Nonce HIAC & Spoofed HIDC on Alice MUST ALL FAIL CLOSED! ---
        ulong session1Salt;
        {
            var carolRow = FindRemoteMeshRowIndex(hostA, "Carol");
            DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0 + (carolRow * 26.0), 244.0), SurfacePx(contactsRect, 195.0, 260.0));
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostA.StepFrameTick() > 0UL);
            ClickAt(hostA, SurfacePx(contactsRect, 195.0, 499.0)); // Alice waiting on Carol via Bob!
            var liveNonce = ReadRamU64(hostA, RamMutualIntroOff + 32);
            session1Salt = liveNonce >> 32;
            Assert.True(session1Salt != 0UL); // Hardware entropy session salt populated in upper 32 bits!
            Assert.Equal(3u, ReadRamU32(hostA, RamMutualIntroOff + 0));

            var carolPub = ReadRamSlice(hostC, RamSysActiveKeysOff + 0, 32);
            var carolPriv = ReadRamSlice(hostC, RamSysActiveKeysOff + 32, 32);
            Assert.Equal(carolPid, SHA256.HashData(carolPub));

            // (5a) Compromised voucher Bob tries to forge Carol's HIAC over Bob's session -> Alice REJECTS!
            var realCarolSig = SignEd25519Transcript(carolPriv, isAccept: true, alicePid, carolPid, bobPid, liveNonce);
            var bobForgedHiac = BuildHiacPlaintext(NextCausalFor(hostA, bobPid), alicePid, carolPid, bobPid, carolPub, realCarolSig, liveNonce);
            SendInjectedFlip(sw, hostA, aliceHw, bobHw, bobPid, bobForgedHiac);
            Assert.Equal(3u, ReadRamU32(hostA, RamMutualIntroOff + 0));
            Assert.Single(ReadAllContacts(hostA));

            // (5b) 1-bit signature tamper on HIAC sent over Carol's session -> Alice REJECTS!
            var badCarolSig = (byte[])realCarolSig.Clone();
            badCarolSig[31] ^= 0x80;
            var tamperedHiac = BuildHiacPlaintext(NextCausalFor(hostA, carolPid), alicePid, carolPid, bobPid, carolPub, badCarolSig, liveNonce);
            SendInjectedFlip(sw, hostA, aliceHw, carolHw, carolPid, tamperedHiac);
            Assert.Equal(3u, ReadRamU32(hostA, RamMutualIntroOff + 0));
            Assert.Single(ReadAllContacts(hostA));

            // (5c) Stale-nonce HIAC with valid Carol signature -> Alice REJECTS!
            var staleSig = SignEd25519Transcript(carolPriv, isAccept: true, alicePid, carolPid, bobPid, liveNonce - 1UL);
            var staleHiac = BuildHiacPlaintext(NextCausalFor(hostA, carolPid), alicePid, carolPid, bobPid, carolPub, staleSig, liveNonce - 1UL);
            SendInjectedFlip(sw, hostA, aliceHw, carolHw, carolPid, staleHiac);
            Assert.Equal(3u, ReadRamU32(hostA, RamMutualIntroOff + 0));
            Assert.Single(ReadAllContacts(hostA));

            // (5d) Spoofed HIDC from Mallory (both reason=1 & reason=2) -> Alice REJECTS!
            var spoofHidc1 = BuildHidcPlaintext(NextCausalFor(hostA, malloryPid), 1u, carolPid, bobPid, liveNonce);
            SendInjectedFlip(sw, hostA, aliceHw, malloryHw, malloryPid, spoofHidc1);
            var spoofHidc2 = BuildHidcPlaintext(NextCausalFor(hostA, malloryPid), 2u, carolPid, bobPid, liveNonce);
            SendInjectedFlip(sw, hostA, aliceHw, malloryHw, malloryPid, spoofHidc2);
            Assert.Equal(3u, ReadRamU32(hostA, RamMutualIntroOff + 0));
            Assert.Single(ReadAllContacts(hostA));
        }

        // --- (6) Super+L Full Vault Lock MUST atomically wipe all 1024 B of RamMutualIntroOff! ---
        hostA.InjectKeyEvent(76u, 0u, isPressed: true, modifiers: 8u);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(1u, ReadRamU32(hostA, 8));
        Assert.All(ReadRamSlice(hostA, RamMutualIntroOff, 1024), static b => Assert.Equal(0, b));

        // --- (7) Cross-Session Nonce Salt Uniqueness (C-2): Re-unlock Alice -> fresh hardware salt -> NO replay collision on Bob! ---
        TypePassphraseAndSubmit(hostA, "alice-pass");
        for (var t = 0; t < 25; t++)
        {
            Assert.True(hostA.StepFrameTick() > 0UL);
            Assert.True(hostB.StepFrameTick() > 0UL);
            Assert.True(hostC.StepFrameTick() > 0UL);
            if (ReadRamU32(hostA, 140) >= 2u && ReadRamU32(hostA, 380) >= 2u && FindRemoteMeshRowIndex(hostA, "Carol") >= 0)
            {
                break;
            }
        }

        // Clear Bob's pending HIRQ from step (5) via Decline so Bob is ready for Alice's post-reunlock request
        if (ReadRamU32(hostB, RamMutualIntroOff + 320) != 0u)
        {
            ClickAt(hostB, SurfacePx(contactsRect, 330.0, 499.0));
        }

        SetDirectoryScopeMesh(hostA, dirRect);
        var carolRow2 = FindRemoteMeshRowIndex(hostA, "Carol");
        Assert.True(carolRow2 >= 0);
        DragBetween(hostA, SurfacePx(dirRect, 120.0, 114.0 + (carolRow2 * 26.0), 244.0), SurfacePx(contactsRect, 195.0, 260.0));
        Assert.True(hostB.StepFrameTick() > 0UL);
        Assert.True(hostA.StepFrameTick() > 0UL);
        Assert.Equal(2u, ReadRamU32(hostA, RamMutualIntroOff + 0));
        ClickAt(hostA, SurfacePx(contactsRect, 195.0, 499.0)); // Fresh HIRQ with new session salt!
        var session2Nonce = ReadRamU64(hostA, RamMutualIntroOff + 32);
        var session2Salt = session2Nonce >> 32;
        Assert.True(session2Salt != 0UL);
        Assert.NotEqual(session1Salt, session2Salt); // Fresh entropy salt prevents cross-session collision!
        Assert.True(hostB.StepFrameTick() > 0UL);
        Assert.Equal(1u, ReadRamU32(hostB, RamMutualIntroOff + 320)); // Bob accepts fresh salted HIRQ cleanly!
    }

    private static (uint State, ulong LocalSid, ulong RemoteSid, byte[] TxKey, byte[] RxKey) ReadPeerSession(NativeMachineHost host, byte[] peerNodeId)
    {
        var slot = FindPeerSlotByNodeId(host, peerNodeId);
        Assert.True(slot >= 0, "Peer not found in FlipPeerTable.");
        var off = RamFlipPeersOff + (slot * FlipPeerStride);
        return (
            ReadRamU32(host, off + 4),
            ReadRamU64(host, off + 24),
            ReadRamU64(host, off + 32),
            ReadRamSlice(host, off + 104, 32),
            ReadRamSlice(host, off + 136, 32));
    }

    private static bool IsNodeIdLess(byte[] a, byte[] b)
    {
        for (var q = 0; q < 4; q++)
        {
            var av = BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(q * 8, 8));
            var bv = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(q * 8, 8));
            if (av != bv)
            {
                return av < bv;
            }
        }

        return false;
    }

    private static void AssertPeerPairSessionSynchronized(NativeMachineHost a, byte[] aPid, NativeMachineHost b, byte[] bPid)
    {
        var sa = ReadPeerSession(a, bPid);
        var sb = ReadPeerSession(b, aPid);
        Assert.Equal(2u, sa.State);
        Assert.Equal(2u, sb.State);
        Assert.NotEqual(0UL, sa.LocalSid);
        Assert.NotEqual(0UL, sb.LocalSid);
        Assert.Equal(sa.LocalSid, sb.RemoteSid);
        Assert.Equal(sb.LocalSid, sa.RemoteSid);
        Assert.Equal(sa.TxKey, sb.RxKey);
        Assert.Equal(sb.TxKey, sa.RxKey);
    }

    /// <summary>
    /// <b>Regression — Live 3-Machine Staggered Boot &amp; Duplicate HDP2 / Simultaneous ClientHello Race:</b>
    /// Reproduces the exact live failure where <c>Gordon1</c> &amp; <c>Gordon2</c> are already connected and running,
    /// then <c>Gordon3</c> (lower <c>NodeId</c>) joins and receives back-to-back <c>HDP2</c> beacons (periodic broadcast
    /// + immediate unicast reply) before <c>ServerHello #1</c> arrives — plus simultaneous <c>ClientHello</c> collision,
    /// mismatched <c>ServerHello</c> transcript rejection without wiping <c>lprv</c>, and delayed/reordered <c>ClientHello</c>
    /// rejection against an established session. Proves <c>Gordon2 &lt;-&gt; Gordon3</c> <c>+ Invite</c> completes cleanly
    /// without hanging on <c>"Verifying with peer..."</c>!
    /// </summary>
    [Fact]
    public void R8_17_Regression_BackToBackHdp2_And_SimultaneousClientHello_NeverDesyncs_Gordon2_Gordon3_Invite_OnChip()
    {
        var image = NativeOsAcceptanceTests.SharedImage;
        const int vpW = 1920;
        const int vpH = 1080;
        var dirRect = ProjectOptionCSlot(-1, 1, 1, vpW, vpH);
        var contactsRect = ProjectOptionCSlot(1, 0, 2, vpW, vpH);

        // --- Part 1: Back-to-back HDP2 beacons (periodic broadcast + unicast reply) on staggered 3rd-node join ---
        // Previously: lower-NodeId peer sent ClientHello #1 then IMMEDIATELY sent ClientHello #2 overwriting lprv & local_sid,
        // paired ServerHello #1 with Priv #2 -> BOTH peers reached StateEstablished with mismatched SIDs & garbage keys,
        // BOTH appeared in Directory via HPA1, and + Invite hung forever on "Verifying with peer..." in EITHER direction!
        {
            var sw = new VirtualSwitchBackend();
            const ulong hw1 = 0x0248_4A00_0088_0001UL;
            const ulong hw2 = 0x0248_4A00_0088_0002UL;
            const ulong hw3 = 0x0248_4A00_0088_0003UL;

            using var host1 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.CompactTest, NicBackend: sw, NicHwAddr: hw1,
                DeterministicEntropySeed: 0x0817_DEAD_1111_0001UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
            using var host2 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.CompactTest, NicBackend: sw, NicHwAddr: hw2,
                DeterministicEntropySeed: 0x0817_DEAD_2222_0002UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
            using var host3 = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.CompactTest, NicBackend: sw, NicHwAddr: hw3,
                DeterministicEntropySeed: 0x0817_DEAD_3333_0003UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));

            Assert.True(host1.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.True(host2.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.True(host3.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

            // Gordon1 & Gordon2 unlock first and connect via + Invite while Gordon3 is still on the lock screen!
            CreatePersonaViaFlowB(host1, "Gordon1", "g1-pass");
            CreatePersonaViaFlowB(host2, "Gordon2", "g2-pass");
            var g1Pid = ReadRosterPersonaId(host1, RamLocalRosterOff, 0);
            var g2Pid = ReadRosterPersonaId(host2, RamLocalRosterOff, 0);

            for (var t = 0; t < 10; t++)
            {
                Assert.True(host1.StepFrameTick() > 0UL);
                Assert.True(host2.StepFrameTick() > 0UL);
                if (ReadRamU32(host1, 140) >= 1u && ReadRamU32(host2, 140) >= 1u &&
                    ReadRamU32(host1, 380) >= 1u && ReadRamU32(host2, 380) >= 1u)
                {
                    break;
                }
            }

            AssertPeerPairSessionSynchronized(host1, g1Pid, host2, g2Pid);
            SetDirectoryScopeMesh(host1, dirRect);
            SetDirectoryScopeMesh(host2, dirRect);
            ConnectPairViaOfflineInvite(host2, host1, "Gordon2", dirRect, contactsRect, isUdp: false);
            Assert.Single(ReadAllContacts(host1));
            Assert.Single(ReadAllContacts(host2));

            // Advance host1 & host2 right up to a periodic HDP2 beacon boundary (tick 29), THEN unlock Gordon3!
            while ((ReadRamU32(host2, 400) % 30u) != 29u)
            {
                Assert.True(host1.StepFrameTick() > 0UL);
                Assert.True(host2.StepFrameTick() > 0UL);
            }

            CreatePersonaViaFlowB(host3, "Gordon3", "g3-pass");
            var g3Pid = ReadRosterPersonaId(host3, RamLocalRosterOff, 0);

            // Deliver TWO back-to-back HDP2 beacons from host2 AND host3 BEFORE either completes handshake
            // (exact live race: periodic HDP2 broadcast + immediate unicast HDP2 reply landing in the same RX batch)!
            host2.InjectHardwareSignal(1); // TrigNicBeacon #1
            Assert.True(host2.StepFrameTick() > 0UL);
            host2.InjectHardwareSignal(1); // TrigNicBeacon #2 (arrives while host3 is already queued/handshaking!)
            Assert.True(host2.StepFrameTick() > 0UL);
            host3.InjectHardwareSignal(1);
            Assert.True(host3.StepFrameTick() > 0UL);

            // Pump ticks until all 3 nodes are established and appear in each other's Directory!
            for (var t = 0; t < 20; t++)
            {
                Assert.True(host1.StepFrameTick() > 0UL);
                Assert.True(host2.StepFrameTick() > 0UL);
                Assert.True(host3.StepFrameTick() > 0UL);
            }

            Assert.Equal(2u, ReadRamU32(host1, 140));
            Assert.Equal(2u, ReadRamU32(host2, 140));
            Assert.Equal(2u, ReadRamU32(host3, 140));

            // Critical invariant: ALL 3 pairs MUST have strictly matching session IDs AND directional ChaCha20 keys!
            AssertPeerPairSessionSynchronized(host1, g1Pid, host2, g2Pid);
            AssertPeerPairSessionSynchronized(host2, g2Pid, host3, g3Pid);
            AssertPeerPairSessionSynchronized(host1, g1Pid, host3, g3Pid);

            // Now connect Gordon2 <-> Gordon3 via + Invite (MUST complete immediately without hanging on "Verifying with peer...")!
            SetDirectoryScopeMesh(host3, dirRect);
            ConnectPairViaOfflineInvite(host2, host3, "Gordon2", dirRect, contactsRect, isUdp: false);
            Assert.Equal(2, ReadAllContacts(host2).Count);
            Assert.Single(ReadAllContacts(host3));
        }

        // --- Part 2: Simultaneous ClientHello collision + stale ServerHello transcript mismatch + delayed ClientHello replay ---
        {
            var sw = new VirtualSwitchBackend();
            var captured = new List<(NicFrameHeader Header, byte[] Payload)>();
            const ulong hwA = 0x0248_4A00_0099_0001UL;
            const ulong hwB = 0x0248_4A00_0099_0002UL;
            const ulong tapHw = 0x0248_4A00_0099_00FFUL;

            using var hostA = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.CompactTest, NicBackend: sw, NicHwAddr: hwA,
                DeterministicEntropySeed: 0x0817_51A0_AAAA_0001UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));
            using var hostB = new NativeMachineHost(new NativeMachineConfig(
                Profile: ChipProfileKind.CompactTest, NicBackend: sw, NicHwAddr: hwB,
                DeterministicEntropySeed: 0x0817_51A0_BBBB_0002UL, UtcClockSource: FixedClockSource, InitialWidth: vpW, InitialHeight: vpH));

            Assert.True(hostA.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);
            Assert.True(hostB.BootFromSignedImage(image.SignedHnbiBytes.Span, image.TrustAnchor).Succeeded);

            CreatePersonaViaFlowB(hostA, "NodeA", "pass-a");
            CreatePersonaViaFlowB(hostB, "NodeB", "pass-b");
            var pidA = ReadRosterPersonaId(hostA, RamLocalRosterOff, 0);
            var pidB = ReadRosterPersonaId(hostB, RamLocalRosterOff, 0);

            var aIsLower = IsNodeIdLess(pidA, pidB);
            var lowerHost = aIsLower ? hostA : hostB;
            var higherHost = aIsLower ? hostB : hostA;
            var lowerPid = aIsLower ? pidA : pidB;
            var higherPid = aIsLower ? pidB : pidA;
            var lowerHw = aIsLower ? hwA : hwB;
            var higherHw = aIsLower ? hwB : hwA;

            // Craft a valid Ed25519-signed ClientHello from higherHost (simulating simultaneous open) and capture lowerHost's ClientHello!
            byte[] BuildSignedClientHello(NativeMachineHost signerHost, byte[] signerPid, ulong sid, ulong bootEpoch, ulong tsTicks)
            {
                var pub = ReadRamSlice(signerHost, RamSysActiveKeysOff + 0, 32);
                var priv = ReadRamSlice(signerHost, RamSysActiveKeysOff + 32, 32);
                var pkt = new byte[256];
                BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), 0x0101_4648u); // HF v1 PktHandshakeInit
                BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), 0x0008_0008u); // UNDERLAY_L2, hop=8
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(24, 2), 224);
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(32, 2), 1); // SuitePqHybridChaCha
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(34, 2), 3); // SigAlgHybrid
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(36, 2), 32); // x25519_len
                BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(40, 8), sid);
                BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(48, 8), bootEpoch);
                BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(56, 8), tsTicks);
                signerPid.CopyTo(pkt.AsSpan(64, 32));
                var tagPreimage = new byte[62];
                Encoding.ASCII.GetBytes("HERMJOLL-FLIP-INIT-V1\0").CopyTo(tagPreimage.AsSpan(0, 22));
                BinaryPrimitives.WriteUInt32LittleEndian(tagPreimage.AsSpan(22, 4), 0x484D_4A31u);
                BinaryPrimitives.WriteUInt32LittleEndian(tagPreimage.AsSpan(26, 4), 1u);
                signerPid.CopyTo(tagPreimage.AsSpan(30, 32));
                SHA256.HashData(tagPreimage).CopyTo(pkt.AsSpan(96, 32));
                // Non-zero synthetic X25519 pubkey at [128..160]
                for (var i = 0; i < 32; i++)
                {
                    pkt[128 + i] = (byte)(0x41 + i);
                }

                pub.CopyTo(pkt.AsSpan(160, 32));
                var crypto = new CryptoEdgeActor(1u, new BufferCapTable());
                var resp = crypto.HandleMessage(new EdgeIoRequest(
                    1u, 0, 0UL, 0u, CryptoCommandIds.Ed25519Sign, CryptoDispatchMode.Inline,
                    CryptoWireCodec.EncodeEd25519Sign(priv, pkt.AsSpan(0, 192)),
                    CapPermissions.Send | CapPermissions.Write));
                Assert.True(resp.Succeeded);
                resp.PayloadBytes.Span.CopyTo(pkt.AsSpan(192, 64));
                return pkt;
            }

            byte[] BuildSignedServerHello(NativeMachineHost signerHost, byte[] signerPid, ulong respSid, ulong bootEpoch, byte[] fakeTranscriptHash)
            {
                var pub = ReadRamSlice(signerHost, RamSysActiveKeysOff + 0, 32);
                var priv = ReadRamSlice(signerHost, RamSysActiveKeysOff + 32, 32);
                var pkt = new byte[256];
                BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), 0x0201_4648u); // HF v1 PktHandshakeResp
                BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), 0x0008_0008u);
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(24, 2), 224);
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(32, 2), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(34, 2), 3);
                BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(36, 2), 32);
                BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(40, 8), respSid);
                BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(48, 8), bootEpoch);
                BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(56, 8), 999UL);
                signerPid.CopyTo(pkt.AsSpan(64, 32));
                fakeTranscriptHash.CopyTo(pkt.AsSpan(96, 32));
                for (var i = 0; i < 32; i++)
                {
                    pkt[128 + i] = (byte)(0x71 + i);
                }

                pub.CopyTo(pkt.AsSpan(160, 32));
                var crypto = new CryptoEdgeActor(1u, new BufferCapTable());
                var resp = crypto.HandleMessage(new EdgeIoRequest(
                    1u, 0, 0UL, 0u, CryptoCommandIds.Ed25519Sign, CryptoDispatchMode.Inline,
                    CryptoWireCodec.EncodeEd25519Sign(priv, pkt.AsSpan(0, 192)),
                    CapPermissions.Send | CapPermissions.Write));
                Assert.True(resp.Succeeded);
                resp.PayloadBytes.Span.CopyTo(pkt.AsSpan(192, 64));
                return pkt;
            }

            sw.AttachEndpoint(tapHw, 0, (hdr, payload) => captured.Add((hdr, payload.ToArray())));
            // Pause higherHost by not stepping it yet: let lowerHost receive higherHost's HDP2 and enter StateHandshaking!
            higherHost.InjectHardwareSignal(1);
            Assert.True(higherHost.StepFrameTick() > 0UL);
            Assert.True(lowerHost.StepFrameTick() > 0UL);
            var lowerSlot = FindPeerSlotByNodeId(lowerHost, higherPid);
            Assert.True(lowerSlot >= 0);
            Assert.Equal(1u, ReadRamU32(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 4)); // StateHandshaking!
            var lowerInitSid = ReadRamU64(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 24);
            var lowerLprvBefore = ReadRamSlice(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 168, 32);
            Assert.Contains(lowerLprvBefore, static b => b != 0);

            // (2a) Simultaneous ClientHello from higherHost arrives while lowerHost is StateHandshaking:
            //      lowerHost MUST keep StateHandshaking & NOT overwrite its Initiator session or wipe lprv!
            var collidingHigherInit = BuildSignedClientHello(higherHost, higherPid, sid: 0xC011_0001UL, bootEpoch: 1UL << 16, tsTicks: 500UL);
            sw.Transmit(new NicFrameHeader(lowerHw, higherHw, NicProtocolTags.Flip, (ushort)collidingHigherInit.Length, 0), collidingHigherInit, 0);
            Assert.True(lowerHost.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 4)); // STILL StateHandshaking!
            Assert.Equal(lowerInitSid, ReadRamU64(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 24));
            Assert.Equal(lowerLprvBefore, ReadRamSlice(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 168, 32));

            // (2b) Valid Ed25519-signed ServerHello from higherHost with WRONG transcript_hash (stale ClientHello #1):
            //      lowerHost MUST reject it WITHOUT wiping lprv and stay StateHandshaking!
            var staleServerHello = BuildSignedServerHello(higherHost, higherPid, respSid: 0xBAD5_0001UL, bootEpoch: 1UL << 16, fakeTranscriptHash: lowerPid);
            sw.Transmit(new NicFrameHeader(lowerHw, higherHw, NicProtocolTags.Flip, (ushort)staleServerHello.Length, 0), staleServerHello, 0);
            Assert.True(lowerHost.StepFrameTick() > 0UL);
            Assert.Equal(1u, ReadRamU32(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 4)); // STILL StateHandshaking!
            Assert.Equal(lowerLprvBefore, ReadRamSlice(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 168, 32));

            // (2c) Now let higherHost step to process lowerHost's REAL ClientHello and send its real ServerHello -> BOTH establish synchronously!
            Assert.True(higherHost.StepFrameTick() > 0UL);
            Assert.True(lowerHost.StepFrameTick() > 0UL);
            AssertPeerPairSessionSynchronized(lowerHost, lowerPid, higherHost, higherPid);
            Assert.All(ReadRamSlice(lowerHost, RamFlipPeersOff + (lowerSlot * FlipPeerStride) + 168, 32), static b => Assert.Equal(0, b)); // lprv wiped AFTER real DH!

            // (2d) Delayed/reordered stale ClientHello (same bootEpoch, tsTicks = 1 <= accepted ts) arriving at higherHost:
            //      higherHost MUST ignore it and keep the healthy established session intact!
            var preReplayHigher = ReadPeerSession(higherHost, lowerPid);
            var staleLowerInit = BuildSignedClientHello(lowerHost, lowerPid, sid: 0xDEAD_0001UL, bootEpoch: 1UL << 16, tsTicks: 1UL);
            sw.Transmit(new NicFrameHeader(higherHw, lowerHw, NicProtocolTags.Flip, (ushort)staleLowerInit.Length, 0), staleLowerInit, 0);
            Assert.True(higherHost.StepFrameTick() > 0UL);
            var postReplayHigher = ReadPeerSession(higherHost, lowerPid);
            Assert.Equal(preReplayHigher.LocalSid, postReplayHigher.LocalSid);
            Assert.Equal(preReplayHigher.RemoteSid, postReplayHigher.RemoteSid);
            Assert.Equal(preReplayHigher.TxKey, postReplayHigher.TxKey);
            Assert.Equal(preReplayHigher.RxKey, postReplayHigher.RxKey);
            AssertPeerPairSessionSynchronized(lowerHost, lowerPid, higherHost, higherPid);
        }
    }
}
