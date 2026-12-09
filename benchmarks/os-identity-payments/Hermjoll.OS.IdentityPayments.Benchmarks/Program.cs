using Hermjoll.Benchmarks.Harness;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.IdentityPayments.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new PrincipalAndPetnameLookupBenchmark(),
            new CertChainVerifyBenchmark(),
            new VoucherSpendAcceptBenchmark(),
            new ChannelBatchSettleBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x identity/payments scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static (IdentityService Service, VirtualNetworkClock Clock, PrincipalId Owner) CreateUnlockedIdentity(ulong seed)
    {
        var clock = new VirtualNetworkClock(10_000);
        var rng = new DeterministicNetworkRng(seed);
        var service = new IdentityService(clock, rng);
        var pass = "bench-vault-passphrase"u8;
        var (owner, _) = service.InitializeLocalVault(pass, Argon2IdParameters.FastInteractive);
        var unlock = service.UnlockDeviceVault(AuthFactorKind.Passphrase, pass, owner);
        if (!unlock.Succeeded)
        {
            throw new InvalidOperationException("Failed to unlock benchmark IdentityService vault.");
        }

        return (service, clock, owner);
    }

    /// <summary>
    /// 1. O(1) PrincipalId resolution, Zooko-safe PetnameBook/Directory lookup, and bounded Domain ancestry checks.
    /// </summary>
    private sealed class PrincipalAndPetnameLookupBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            IdentityService Service,
            PrincipalId ViewerId,
            PrincipalId RootDomainId,
            PrincipalId LeafDomainId,
            PrincipalId[] Targets);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-idpay-principal-and-petname-lookup",
            BaseSize: 512,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var (service, _, _) = CreateUnlockedIdentity(0x1001UL + (ulong)size);
            var rootDomain = service.CreateDomain(autoIntroPolicy: AutoIntroPolicy.AllowMembersToContact, sigAlg: SigAlg.Ed25519).Value!.DomainId;
            var curDomain = rootDomain;
            for (var depth = 2; depth <= 8; depth++)
            {
                curDomain = service.CreateDomain(parentDomainId: curDomain, sigAlg: SigAlg.Ed25519).Value!.DomainId;
            }

            var viewer = service.CreatePersona(rootDomain, sigAlg: SigAlg.Ed25519, selfClaimName: "Viewer").Value!.PersonaId;
            service.SetPetname(viewer, rootDomain, "org");

            var targets = new PrincipalId[size];
            for (var i = 0; i < size; i++)
            {
                var p = service.CreatePersona(rootDomain, sigAlg: SigAlg.Ed25519, selfClaimName: $"User{i}").Value!.PersonaId;
                targets[i] = p;
                if ((i & 1) == 0)
                {
                    service.SetPetname(viewer, p, $"Peer-{i}");
                }
                else if ((i & 3) == 1)
                {
                    service.RegisterDomainDirectoryEntry(rootDomain, p, $"dir{i}");
                }
            }

            return new BenchState(service, viewer, rootDomain, curDomain, targets);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            long checksum = 0;
            for (var i = 0; i < size; i++)
            {
                var target = s.Targets[i];
                var resolved = s.Service.ResolveDisplayIdentity(s.ViewerId, target);
                checksum += resolved.Succeeded ? resolved.Value!.DisplayText.Length : -1;
                checksum += s.Service.TryGetPersonaManifest(target, out _) ? 1 : 0;
                checksum += s.Service.IsDomainDescendantOrEqual(s.LeafDomainId, s.RootDomainId) ? 1 : 0;
            }

            return checksum;
        }
    }

    /// <summary>
    /// 2. 3-tier PQ DeviceDelegationCert -> SigningSubkeyCert -> CapToken/digest verification scaling.
    /// </summary>
    private sealed class CertChainVerifyBenchmark : IScalingBenchmark
    {
        private sealed record Entry(
            byte[] EncodedDeviceCert,
            byte[] EncodedSigningCert,
            byte[] Digest,
            byte[] Signature,
            byte[] EncodedCapToken);

        private sealed record BenchState(
            IdentityService Service,
            PrincipalId PersonaId,
            FlipAddr TargetAddr,
            Entry[] Entries);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-idpay-cert-chain-verify",
            BaseSize: 16,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var (service, _, _) = CreateUnlockedIdentity(0x2002UL + (ulong)size);
            var dom = service.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
            var persona = service.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
            var targetAddr = FlipAddr.Derive(SigAlg.Ed25519, SigningKeyPair.Generate(SigAlg.Ed25519).PublicKey.Span);

            var entries = new Entry[size];
            Span<byte> rawNode = stackalloc byte[32];
            for (var i = 0; i < size; i++)
            {
                rawNode.Clear();
                rawNode[0] = (byte)(i & 0xFF);
                rawNode[1] = (byte)((i >> 8) & 0xFF);
                rawNode[2] = 0x5A;
                var nodeId = NodeId.FromBytes(rawNode);

                var enrolled = service.EnrollDevice(persona, nodeId, 500_000, 250_000, SigAlg.Ed25519).Value!;
                var digest = ContentHash.ComputeSha256(rawNode);
                var digestBytes = new byte[32];
                digest.WriteTo(digestBytes);

                var signed = service.SignPayload(persona, digestBytes, nodeId).Value!;
                var minted = service.MintCapToken(
                    persona,
                    targetAddr,
                    CapPermissions.Send | CapPermissions.Read,
                    notAfterTicks: 200_000,
                    OsResourceKind.StorageScope,
                    CapTokenFlags.Bearer,
                    ContentHash.Zero,
                    [Caveat.CreateNamespacePrefix("/bench/")],
                    nodeId).Value!;

                entries[i] = new Entry(
                    enrolled.DeviceCert.Encode(),
                    enrolled.SigningCert.Encode(),
                    digestBytes,
                    signed.Signature.ToArray(),
                    minted.Token.Encode());
            }

            return new BenchState(service, persona, targetAddr, entries);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var ctx = new CaveatEvaluationContext(ClockTicks: 10_000, NamespacePath: "/bench/item");
            long checksum = 0;

            for (var i = 0; i < size; i++)
            {
                var e = s.Entries[i];
                if (DeviceDelegationCert.TryDecode(e.EncodedDeviceCert, out var devCert) &&
                    SigningSubkeyCert.TryDecode(e.EncodedSigningCert, out var signCert))
                {
                    var chainRes = s.Service.VerifyThreeTierChain(s.PersonaId, devCert, signCert, e.Digest, e.Signature, nowTicks: 10_000);
                    checksum += chainRes.Succeeded ? 1 : 0;
                }

                if (CapToken.TryDecode(e.EncodedCapToken, out var token, out _))
                {
                    var tokRes = token.Verify(ctx, CapPermissions.Send | CapPermissions.Read, s.TargetAddr);
                    checksum += tokRes.Succeeded ? (long)tokRes.Value!.DelegationDepth : -1;
                }
            }

            return checksum;
        }
    }

    /// <summary>
    /// 3. AuthorizeSpend + canonical "HVCH" PaymentVoucher encode/decode/verify + O(1) AcceptVoucher ledger update scaling.
    /// </summary>
    private sealed class VoucherSpendAcceptBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            IdentityService Identity,
            VirtualNetworkClock Clock,
            PrincipalId PayerId,
            PrincipalId PayeeId,
            PriceQuote Quote,
            ContentHash[] ReceiptHashes,
            byte[] ChannelNonce);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-idpay-voucher-spend-accept",
            BaseSize: 32,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var (identity, clock, _) = CreateUnlockedIdentity(0x3003UL + (ulong)size);
            var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
            var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
            var payee = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

            var tmpAdapter = new InMemorySettlementAdapter();
            var tmpPayments = new PaymentService(identity, tmpAdapter, clock, new DeterministicNetworkRng(7));
            var quote = tmpPayments.CreateSignedPriceQuote(
                payee,
                MeteredResourceKind.BandwidthBlock,
                CurrencyIds.MicroUsd,
                unitSize: 65_536,
                pricePerUnitMicrounits: 10,
                validUntilTicks: 500_000).Value!;

            var receipts = new ContentHash[size];
            Span<byte> raw = stackalloc byte[8];
            for (var i = 0; i < size; i++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(raw, i + 1);
                receipts[i] = ContentHash.ComputeSha256(raw);
            }

            var nonce = new byte[16];
            nonce[0] = 0x42;
            return new BenchState(identity, clock, payer, payee, quote, receipts, nonce);
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            var deposit = (ulong)size * 100UL;
            var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
            adapter.FundAccount(s.PayerId, CurrencyIds.MicroUsd, deposit);
            var payments = new PaymentService(s.Identity, adapter, s.Clock);

            var ch = payments.OpenChannel(s.PayerId, s.PayeeId, CurrencyIds.MicroUsd, deposit, 500_000, s.ChannelNonce).Value!;
            var (cap, _) = payments.MintPaymentCap(s.PayerId, CurrencyIds.MicroUsd, deposit).Value;

            long checksum = 0;
            for (var i = 0; i < size; i++)
            {
                var v = payments.AuthorizeSpend(cap, ch.ChannelId, s.Quote, units: 1, s.ReceiptHashes[i]).Value!;
                var wire = v.Encode();
                var accepted = payments.AcceptEncodedVoucher(wire, s.Quote, expectedMinDeltaMicrounits: 10);
                checksum += accepted.Succeeded ? (long)accepted.Value : -1;
            }

            return checksum;
        }
    }

    /// <summary>
    /// 4. Multi-channel OpenChannel -> AuthorizeSpend -> O(1) batch SettleChannel double-entry conservation scaling.
    /// </summary>
    private sealed class ChannelBatchSettleBenchmark : IScalingBenchmark
    {
        private sealed record BenchState(
            IdentityService Identity,
            VirtualNetworkClock Clock,
            PrincipalId PayerId,
            PrincipalId PayeeId,
            PriceQuote Quote,
            byte[][] ChannelNonces,
            ContentHash ReceiptHash);

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-idpay-channel-batch-settle",
            BaseSize: 32,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var (identity, clock, _) = CreateUnlockedIdentity(0x4004UL + (ulong)size);
            var dom = identity.CreateDomain(sigAlg: SigAlg.Ed25519).Value!.DomainId;
            var payer = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;
            var payee = identity.CreatePersona(dom, sigAlg: SigAlg.Ed25519).Value!.PersonaId;

            var tmpAdapter = new InMemorySettlementAdapter();
            var tmpPayments = new PaymentService(identity, tmpAdapter, clock);
            var quote = tmpPayments.CreateSignedPriceQuote(
                payee,
                MeteredResourceKind.StoragePinEpoch,
                CurrencyIds.MicroUsd,
                unitSize: 4096,
                pricePerUnitMicrounits: 25,
                validUntilTicks: 500_000).Value!;

            var nonces = new byte[size][];
            for (var i = 0; i < size; i++)
            {
                var n = new byte[16];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(n, i + 1);
                nonces[i] = n;
            }

            return new BenchState(identity, clock, payer, payee, quote, nonces, ContentHash.ComputeSha256("batch-receipt"u8));
        }

        public long Run(int size, object? state)
        {
            var s = (BenchState)state!;
            const ulong depositPerChannel = 1_000;
            var totalFunds = (ulong)size * depositPerChannel;

            var adapter = new InMemorySettlementAdapter(disputeWindowTicks: 0);
            adapter.FundAccount(s.PayerId, CurrencyIds.MicroUsd, totalFunds);
            var payments = new PaymentService(s.Identity, adapter, s.Clock);
            var (cap, _) = payments.MintPaymentCap(s.PayerId, CurrencyIds.MicroUsd, totalFunds).Value;

            long checksum = 0;
            for (var i = 0; i < size; i++)
            {
                var ch = payments.OpenChannel(s.PayerId, s.PayeeId, CurrencyIds.MicroUsd, depositPerChannel, 500_000, s.ChannelNonces[i]).Value!;
                _ = payments.AuthorizeSpend(cap, ch.ChannelId, s.Quote, units: 2, s.ReceiptHash).Value!;
                var v2 = payments.AuthorizeSpend(cap, ch.ChannelId, s.Quote, units: 3, s.ReceiptHash, isFinalClose: true).Value!;
                _ = payments.AcceptVoucher(v2, s.Quote, expectedMinDeltaMicrounits: 75);
                var receipt = payments.SettleChannel(ch.ChannelId, v2).Value!;
                checksum += (long)(receipt.SettledMicrounits + receipt.RefundedToPayerMicrounits);
            }

            var snap = adapter.GetConservationSnapshot(CurrencyIds.MicroUsd);
            return checksum + (long)snap.GrandTotalMicrounits;
        }
    }
}
