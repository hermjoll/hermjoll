using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Capabilities;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Microkernel.Tests;

public sealed class CapabilityModelTests
{
    [Fact]
    public void Empty_CapabilityTable_Enforces_Zero_Ambient_Authority()
    {
        var table = new CapabilityTable();
        Assert.Equal(0, table.LiveCount);
        Assert.Empty(table.ReadInventory());

        var ctx = new CaveatEvaluationContext(ClockTicks: 100, CommandOpcode: 1);
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(0x0001_0000u, CapPermissions.Send, ctx));
        Assert.False(table.InspectCap(0x0001_0000u).Succeeded);
        Assert.False(table.RevokeHandleSlot(0x0001_0000u));
    }

    [Fact]
    public void Caveat_Binary_RoundTrip_And_Evaluation_Cover_All_Standard_And_Custom_Kinds()
    {
        var caveats = new[]
        {
            Caveat.CreateNotAfter(5_000),
            Caveat.CreateMaxUses(3),
            Caveat.CreateRateLimit(maxOps: 2, windowTicks: 100),
            Caveat.CreateQuotaBytes(1024),
            Caveat.CreateNamespacePrefix("/workspace/home"),
            Caveat.CreateMethodAllowlist([10UL, 20UL, 30UL]),
            Caveat.CreateBudgetCap(currencyId: 7, maxMicrounits: 500),
            Caveat.CreateDisplayRegion(10, 20, 640, 480),
            Caveat.CreateRaw(0x8001, [0xDE, 0xAD, 0xBE, 0xEF]),
        };

        foreach (var caveat in caveats)
        {
            var encoded = caveat.ToBytes();
            Assert.True(Caveat.TryDecode(encoded, out var decoded, out var consumed, out var err));
            Assert.Equal(CapErrorCodes.None, err);
            Assert.Equal(encoded.Length, consumed);
            Assert.Equal(caveat, decoded);
            Assert.Equal(caveat.GetHashCode(), decoded!.GetHashCode());
        }

        // Verify malformed caveat decodes fail closed with InvalidToken.
        Assert.False(Caveat.TryDecode([0x01, 0x00], out _, out _, out var shortErr));
        Assert.Equal(CapErrorCodes.InvalidToken, shortErr);

        // NotAfter with wrong length (4 instead of 8).
        Assert.False(Caveat.TryDecode([0x01, 0x00, 0x04, 0x00, 1, 2, 3, 4], out _, out _, out var badLenErr));
        Assert.Equal(CapErrorCodes.InvalidToken, badLenErr);

        // RateLimit wrong length.
        Assert.False(Caveat.TryDecode([0x03, 0x00, 0x04, 0x00, 1, 2, 3, 4], out _, out _, out _));

        // DisplayRegion wrong length.
        Assert.False(Caveat.TryDecode([0x08, 0x00, 0x04, 0x00, 1, 2, 3, 4], out _, out _, out _));

        // Invalid UTF-8 in NamespacePrefix.
        Assert.False(Caveat.TryDecode([0x05, 0x00, 0x02, 0x00, 0xFF, 0xFE], out _, out _, out _));

        // MethodAllowlist truncated / count mismatch.
        Assert.False(Caveat.TryDecode([0x06, 0x00, 0x01, 0x00, 0x01], out _, out _, out _));
        Assert.False(Caveat.TryDecode([0x06, 0x00, 0x04, 0x00, 0x02, 0x00, 0x00, 0x00], out _, out _, out _));
    }

    [Fact]
    public void Stateful_Caveats_Enforce_MaxUses_RateLimit_QuotaBytes_BudgetCap_Scope_And_Unknown_FailClosed()
    {
        var state = new CaveatEnforcementState();
        var chain = new[]
        {
            Caveat.CreateNotAfter(1000),
            Caveat.CreateMaxUses(2),
            Caveat.CreateRateLimit(maxOps: 2, windowTicks: 100),
            Caveat.CreateQuotaBytes(500),
            Caveat.CreateNamespacePrefix("/docs/"),
            Caveat.CreateMethodAllowlist([42UL, 99UL]),
            Caveat.CreateBudgetCap(currencyId: 1, maxMicrounits: 100),
            Caveat.CreateDisplayRegion(0, 0, 800, 600),
        };

        var goodCtx = new CaveatEvaluationContext(
            ClockTicks: 500,
            CommandOpcode: 42,
            TransferBytes: 200,
            NamespacePath: "/docs/report.md",
            CurrencyId: 1,
            SpendMicrounits: 40,
            TargetDisplayRegion: new DisplayRect(10, 10, 100, 100));

        // Failed evaluations MUST NOT burn MaxUses or quotas!
        Assert.Equal(CapErrorCodes.Expired, Caveat.EvaluateChain(chain, goodCtx with { ClockTicks = 1001 }, state));
        Assert.Equal(CapErrorCodes.ScopeViolation, Caveat.EvaluateChain(chain, goodCtx with { NamespacePath = "/etc/passwd" }, state));
        Assert.Equal(CapErrorCodes.PermissionDenied, Caveat.EvaluateChain(chain, goodCtx with { CommandOpcode = 7 }, state));
        Assert.Equal(CapErrorCodes.ScopeViolation, Caveat.EvaluateChain(chain, goodCtx with { TargetDisplayRegion = new DisplayRect(750, 0, 100, 100) }, state));
        Assert.Equal(CapErrorCodes.ScopeViolation, Caveat.EvaluateChain(chain, goodCtx with { CurrencyId = 2 }, state));
        Assert.Equal(CapErrorCodes.QuotaExceeded, Caveat.EvaluateChain(chain, goodCtx with { SpendMicrounits = 101 }, state));
        Assert.Equal(CapErrorCodes.QuotaExceeded, Caveat.EvaluateChain(chain, goodCtx with { TransferBytes = 501 }, state));

        // Now execute 2 valid calls under MaxUses(2): calls 1 and 2 succeed; call 3 fails Exhausted!
        Assert.Equal(CapErrorCodes.None, Caveat.EvaluateChain(chain, goodCtx, state));
        Assert.Equal(CapErrorCodes.None, Caveat.EvaluateChain(chain, goodCtx, state));
        Assert.Equal(CapErrorCodes.Exhausted, Caveat.EvaluateChain(chain, goodCtx, state));

        // RateLimit window enforcement + reset after windowTicks elapse.
        var rlState = new CaveatEnforcementState();
        var rlChain = new[] { Caveat.CreateRateLimit(maxOps: 1, windowTicks: 50) };
        Assert.Equal(CapErrorCodes.None, Caveat.EvaluateChain(rlChain, new CaveatEvaluationContext(ClockTicks: 100), rlState));
        Assert.Equal(CapErrorCodes.RateLimited, Caveat.EvaluateChain(rlChain, new CaveatEvaluationContext(ClockTicks: 120), rlState));
        Assert.Equal(CapErrorCodes.None, Caveat.EvaluateChain(rlChain, new CaveatEvaluationContext(ClockTicks: 150), rlState));

        // Unknown CaveatKind = 0x7FFF MUST fail closed with UnsupportedCaveat!
        var unknownCaveat = Caveat.CreateRaw(0x7FFF, [1, 2, 3]);
        Assert.Equal(CapErrorCodes.UnsupportedCaveat, unknownCaveat.EvaluateStateless(goodCtx));

        // Service-custom 0x8001 fails closed without custom evaluator, succeeds with evaluator.
        var customCaveat = Caveat.CreateRaw(0x8001, [0x42]);
        Assert.Equal(CapErrorCodes.UnsupportedCaveat, customCaveat.EvaluateStateless(goodCtx));
        var withEval = goodCtx with { CustomCaveatEvaluator = static (cav, _) => cav.Body.Span[0] == 0x42 ? CapErrorCodes.None : CapErrorCodes.ScopeViolation };
        Assert.Equal(CapErrorCodes.None, customCaveat.EvaluateStateless(withEval));
    }

    [Fact]
    public void Caveat_Monotonicity_Rejects_Widening_Or_Dropping_Parent_Caveats()
    {
        var parent = new[]
        {
            Caveat.CreateNotAfter(1000),
            Caveat.CreateMaxUses(10),
            Caveat.CreateRateLimit(5, 100),
            Caveat.CreateQuotaBytes(4096),
            Caveat.CreateNamespacePrefix("/org/team/"),
            Caveat.CreateMethodAllowlist([1UL, 2UL, 3UL]),
            Caveat.CreateBudgetCap(1, 1000),
            Caveat.CreateDisplayRegion(0, 0, 500, 500),
        };

        var validChild = new[]
        {
            Caveat.CreateNotAfter(900),
            Caveat.CreateMaxUses(5),
            Caveat.CreateRateLimit(3, 200),
            Caveat.CreateQuotaBytes(2048),
            Caveat.CreateNamespacePrefix("/org/team/proj/"),
            Caveat.CreateMethodAllowlist([1UL, 2UL]),
            Caveat.CreateBudgetCap(1, 500),
            Caveat.CreateDisplayRegion(50, 50, 200, 200),
        };

        Assert.True(Caveat.IsMonotonicNarrowing(parent, validChild));
        // Dropping parent caveat fails.
        Assert.False(Caveat.IsMonotonicNarrowing(parent, validChild[..^1]));
        // Widening each individual caveat fails.
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateNotAfter(1000), Caveat.CreateNotAfter(1001)));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateMaxUses(10), Caveat.CreateMaxUses(11)));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateQuotaBytes(100), Caveat.CreateQuotaBytes(101)));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateNamespacePrefix("/org/team/"), Caveat.CreateNamespacePrefix("/org/")));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateMethodAllowlist([1UL, 2UL]), Caveat.CreateMethodAllowlist([1UL, 99UL])));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateBudgetCap(1, 500), Caveat.CreateBudgetCap(1, 600)));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateDisplayRegion(10, 10, 100, 100), Caveat.CreateDisplayRegion(0, 10, 100, 100)));
    }

    [Theory]
    [InlineData(SigAlg.Ed25519)]
    [InlineData(SigAlg.MlDsa65)]
    [InlineData(SigAlg.HybridEd25519MlDsa65)]
    public void CapToken_PQ_Agile_RoundTrip_Delegation_And_Verification_Succeed(SigAlg alg)
    {
        var issuer = SigningKeyPair.Generate(alg);
        var delegate1 = SigningKeyPair.Generate(alg);
        var delegate2 = SigningKeyPair.Generate(alg);
        var targetAddr = FlipAddr.Derive(alg, issuer.PublicKey.Span);

        var rootRes = CapToken.IssueRoot(
            issuer,
            targetAddr,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Write | CapPermissions.Attenuate,
            revocationEpoch: 5,
            notAfterTicks: 10_000,
            tokenNonce: 1234,
            OsResourceKind.StorageScope,
            CapTokenFlags.Delegatable,
            CapToken.ComputeKeyHash(delegate1),
            [Caveat.CreateNamespacePrefix("/users/alice/")]);

        Assert.True(rootRes.Succeeded);
        var delegatedRes = rootRes.Value!.Delegate(
            delegate1,
            CapPermissions.Send | CapPermissions.Read,
            delegatedNotAfterTicks: 5_000,
            CapToken.ComputeKeyHash(delegate2),
            [Caveat.CreateNamespacePrefix("/users/alice/photos/"), Caveat.CreateMaxUses(3)]);
        Assert.True(delegatedRes.Succeeded);

        var wire = delegatedRes.Value!.Encode();
        Assert.True(CapToken.TryDecode(wire, out var decoded, out var decodeErr));
        Assert.Equal(CapErrorCodes.None, decodeErr);
        Assert.Equal((ushort)2, decoded!.Header.LinkCount);

        var authorizedIssuers = new HashSet<ContentHash> { CapToken.ComputeKeyHash(issuer) };
        var state = new CaveatEnforcementState();
        var ctx = new CaveatEvaluationContext(ClockTicks: 4_000, NamespacePath: "/users/alice/photos/pic.png");

        var verify = decoded.Verify(
            ctx,
            CapPermissions.Send | CapPermissions.Read,
            expectedTargetFlipAddr: targetAddr,
            authorizedIssuerIds: authorizedIssuers,
            currentServiceRevocationEpoch: 5,
            caveatState: state);

        Assert.True(verify.Succeeded);
        Assert.Equal(CapPermissions.Send | CapPermissions.Read, verify.Value!.EffectivePerms);
        Assert.Equal(5_000UL, verify.Value.EffectiveNotAfterTicks);
        Assert.Equal((ushort)2, verify.Value.DelegationDepth);

        // Revocation epoch bump immediately invalidates with ERR(Revoked).
        var revoked = decoded.Verify(ctx, CapPermissions.Send, targetAddr, authorizedIssuers, currentServiceRevocationEpoch: 6);
        Assert.False(revoked.Succeeded);
        Assert.Equal(CapErrorCodes.Revoked, revoked.ErrorCode);

        // Expiry past 5_000 fails with ERR(Expired).
        var expired = decoded.Verify(ctx with { ClockTicks = 5_001 }, CapPermissions.Send, targetAddr, authorizedIssuers, 5);
        Assert.False(expired.Succeeded);
        Assert.Equal(CapErrorCodes.Expired, expired.ErrorCode);

        // Write was stripped by link 1 -> PermissionDenied.
        var noWrite = decoded.Verify(ctx, CapPermissions.Write, targetAddr, authorizedIssuers, 5);
        Assert.False(noWrite.Succeeded);
        Assert.Equal(CapErrorCodes.PermissionDenied, noWrite.ErrorCode);
    }

    [Fact]
    public void CapToken_Negative_Controls_Reject_Widening_NonDelegatable_BadSig_Depth17_And_UnknownCaveat()
    {
        var issuer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var holder = SigningKeyPair.Generate(SigAlg.Ed25519);
        var attacker = SigningKeyPair.Generate(SigAlg.Ed25519);
        var targetAddr = FlipAddr.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
        var ctx = new CaveatEvaluationContext(ClockTicks: 100);

        // 1. Attempting to delegate without DELEGATABLE -> ERR(NonDelegatable).
        var nonDeleg = CapToken.IssueRoot(
            issuer,
            targetAddr,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate,
            revocationEpoch: 1,
            notAfterTicks: 1_000,
            tokenNonce: 1,
            OsResourceKind.Actor,
            CapTokenFlags.None,
            CapToken.ComputeKeyHash(holder)).Value!;

        var delegFail = nonDeleg.Delegate(holder, CapPermissions.Send, 500, CapToken.ComputeKeyHash(attacker));
        Assert.False(delegFail.Succeeded);
        Assert.Equal(CapErrorCodes.NonDelegatable, delegFail.ErrorCode);

        // Even forged on the wire, Verify rejects link 1 when DELEGATABLE is missing -> NonDelegatable.
        var forgedLink = CapToken.CreateSignedLink(
            nonDeleg.Links[0].LinkHash,
            CapPermissions.Send,
            500,
            CapToken.ComputeKeyHash(attacker),
            [],
            holder);
        var forgedNonDelegWire = CapToken.EncodeRaw(nonDeleg.Header with { LinkCount = 2 }, [nonDeleg.Links[0], forgedLink]);
        Assert.True(CapToken.TryDecode(forgedNonDelegWire, out var forgedNonDeleg, out _));
        Assert.Equal(CapErrorCodes.NonDelegatable, forgedNonDeleg!.Verify(ctx).ErrorCode);

        // 2. Forged link widening Read -> Read | Write -> ERR(InvalidToken).
        var rootReadOnly = CapToken.IssueRoot(
            issuer,
            targetAddr,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate,
            revocationEpoch: 1,
            notAfterTicks: 1_000,
            tokenNonce: 2,
            OsResourceKind.Actor,
            CapTokenFlags.Delegatable,
            CapToken.ComputeKeyHash(holder)).Value!;

        // Delegate API refuses widening.
        Assert.Equal(CapErrorCodes.InvalidToken, rootReadOnly.Delegate(holder, CapPermissions.Send | CapPermissions.Read | CapPermissions.Write, 500, CapToken.ComputeKeyHash(attacker)).ErrorCode);
        // Delegate API refuses extending NotAfter.
        Assert.Equal(CapErrorCodes.InvalidToken, rootReadOnly.Delegate(holder, CapPermissions.Send | CapPermissions.Read, 2_000, CapToken.ComputeKeyHash(attacker)).ErrorCode);

        // Forged wire link widening permissions fails Verify with InvalidToken.
        var widenedLink = CapToken.CreateSignedLink(
            rootReadOnly.Links[0].LinkHash,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Write,
            500,
            CapToken.ComputeKeyHash(attacker),
            [],
            holder);
        var widenedWire = CapToken.EncodeRaw(rootReadOnly.Header with { LinkCount = 2 }, [rootReadOnly.Links[0], widenedLink]);
        Assert.True(CapToken.TryDecode(widenedWire, out var widenedTok, out _));
        Assert.Equal(CapErrorCodes.InvalidToken, widenedTok!.Verify(ctx).ErrorCode);

        // Forged wire link extending NotAfter fails Verify with InvalidToken.
        var extendedLink = CapToken.CreateSignedLink(
            rootReadOnly.Links[0].LinkHash,
            CapPermissions.Send | CapPermissions.Read,
            1_500,
            CapToken.ComputeKeyHash(attacker),
            [],
            holder);
        var extendedWire = CapToken.EncodeRaw(rootReadOnly.Header with { LinkCount = 2 }, [rootReadOnly.Links[0], extendedLink]);
        Assert.True(CapToken.TryDecode(extendedWire, out var extendedTok, out _));
        Assert.Equal(CapErrorCodes.InvalidToken, extendedTok!.Verify(ctx).ErrorCode);

        // 3. Forged signature (1-byte bit flip in signature) -> ERR(InvalidToken).
        var tamperedWire = rootReadOnly.Encode();
        tamperedWire[^1] ^= 0xFF;
        Assert.True(CapToken.TryDecode(tamperedWire, out var tamperedTok, out _));
        Assert.Equal(CapErrorCodes.InvalidToken, tamperedTok!.Verify(ctx).ErrorCode);

        // 4. Unknown CaveatKind = 0x7FFF inside CapToken -> ERR(UnsupportedCaveat).
        var withUnknownCav = rootReadOnly.Delegate(
            holder,
            CapPermissions.Send | CapPermissions.Read,
            500,
            CapToken.ComputeKeyHash(attacker),
            [Caveat.CreateRaw(0x7FFF, [0x01, 0x02])]).Value!;
        Assert.Equal(CapErrorCodes.UnsupportedCaveat, withUnknownCav.Verify(ctx).ErrorCode);

        // 5. Chain depth > 16 fails Delegate and TryDecode with ERR(InvalidToken).
        var cur = CapToken.IssueRoot(
            issuer,
            targetAddr,
            CapPermissions.All,
            1,
            10_000,
            99,
            OsResourceKind.Actor,
            CapTokenFlags.Delegatable | CapTokenFlags.Bearer,
            ContentHash.Zero).Value!;
        for (var i = 1; i < CapToken.MaxDelegationDepth; i++)
        {
            var next = cur.Delegate(issuer, CapPermissions.All, 10_000 - (ulong)i, ContentHash.Zero);
            Assert.True(next.Succeeded);
            cur = next.Value!;
        }

        Assert.Equal(CapToken.MaxDelegationDepth, cur.Links.Length);
        Assert.Equal(CapErrorCodes.InvalidToken, cur.Delegate(issuer, CapPermissions.Send, 5_000, ContentHash.Zero).ErrorCode);

        // Wire with link_count = 17 fails TryDecode.
        var badDepth = cur.Encode();
        badDepth[94] = 17;
        badDepth[95] = 0;
        Assert.False(CapToken.TryDecode(badDepth, out _, out var depthErr));
        Assert.Equal(CapErrorCodes.InvalidToken, depthErr);
    }

    [Fact]
    public void Transitive_Membrane_And_Linear_RevokeHandle_Cut_Root_And_Derived_Child_Caps_In_O1()
    {
        var actors = new ActorDirectory();
        actors.RegisterActor(500, hostTileId: 0, initialGeneration: 1);
        actors.RegisterActor(501, hostTileId: 0, initialGeneration: 1);

        var table = new CapabilityTable(actors);
        var rootCap = OsCap.FromHardware(new CapabilityToken(500, 1, CapPermissions.All), OsResourceKind.StorageScope, "RootStorage");
        var rootHandle = table.Insert(rootCap);

        var wrapRes = table.WrapInMembrane([rootHandle]);
        Assert.True(wrapRes.Succeeded);
        var (wrappedHandles, revokeHandle, membrane) = wrapRes.Value;
        var wrappedRoot = wrappedHandles[0];

        var ctx = new CaveatEvaluationContext(ClockTicks: 250, CommandOpcode: 1);

        // Invoke through wrappedRoot and return a newly derived child capability (actor 501).
        var invokeRes = table.AuthorizeAndInvoke(
            wrappedRoot,
            CapPermissions.Send | CapPermissions.Read,
            ctx,
            _ => CapResult.Ok(new CapInvocationResponse(
                new byte[] { 0xAA },
                ReturnedCapability: OsCap.FromHardware(
                    new CapabilityToken(501, 1, CapPermissions.Send | CapPermissions.Read),
                    OsResourceKind.Actor,
                    "DerivedChild"))));

        Assert.True(invokeRes.Succeeded);
        Assert.NotNull(invokeRes.Value.ReturnedCapHandle);
        var childHandle = invokeRes.Value.ReturnedCapHandle!.Value;

        // Both wrappedRoot and transitively-wrapped childHandle succeed before Revoke().
        Assert.Equal(CapErrorCodes.None, table.Authorize(wrappedRoot, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.None, table.Authorize(childHandle, CapPermissions.Send | CapPermissions.Read, ctx));

        // Linear RevokeHandle: first Revoke() succeeds; second call returns false (already consumed).
        Assert.False(revokeHandle.IsConsumed);
        Assert.True(revokeHandle.Revoke());
        Assert.True(revokeHandle.IsConsumed);
        Assert.False(revokeHandle.Revoke());
        Assert.True(membrane.IsRevoked);

        // Both wrappedRoot AND transitively derived childHandle MUST immediately fail with ERR(Revoked)!
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(wrappedRoot, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(childHandle, CapPermissions.Send | CapPermissions.Read, ctx));

        // Unwrapped original rootHandle remains unaffected!
        Assert.Equal(CapErrorCodes.None, table.Authorize(rootHandle, CapPermissions.Send, ctx));
    }

    [Fact]
    public void CapBridge_And_InspectCap_Unify_Remote_CapTokens_And_Expose_Zero_Secrets()
    {
        var issuer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var targetAddr = FlipAddr.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
        var remoteNodeId = NodeId.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
        ulong serviceRevEpoch = 1;

        var token = CapToken.IssueRoot(
            issuer,
            targetAddr,
            CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate,
            revocationEpoch: 1,
            notAfterTicks: 50_000,
            tokenNonce: 77,
            OsResourceKind.SignedRoot,
            CapTokenFlags.Delegatable | CapTokenFlags.Bearer,
            ContentHash.Zero,
            [Caveat.CreateNamespacePrefix("/shared/"), Caveat.CreateMaxUses(2)]).Value!;

        var actors = new ActorDirectory();
        var table = new CapabilityTable(actors);
        var remoteCalls = 0;

        var (bridgeHandle, localProxyHwCap) = table.RegisterCapBridge(
            new CapBridgeBinding(
                token,
                req =>
                {
                    remoteCalls++;
                    Assert.Equal(targetAddr, req.TargetFlipAddr);
                    Assert.Equal(remoteNodeId, req.ExpectedResponderNodeId);
                    return CapResult.Ok(new CapInvocationResponse(new byte[] { 0x42 }));
                },
                currentRevocationEpochProvider: () => serviceRevEpoch,
                authorizedIssuerIds: new HashSet<ContentHash> { CapToken.ComputeKeyHash(issuer) },
                expectedResponderNodeId: remoteNodeId),
            displayLabel: "RemoteWorkspaceRoot");

        Assert.True(localProxyHwCap.IsCapabilityTagged);
        Assert.Equal(CapPermissions.Send | CapPermissions.Read | CapPermissions.Attenuate, localProxyHwCap.Permissions);

        // Standard 0x0008 InspectCap query returns truthful CapDescriptor with IsRemote = true and ZERO secrets.
        var inspectCtx = new CaveatEvaluationContext(ClockTicks: 100, CommandOpcode: CapErrorCodes.InspectCapOpcode);
        var inspectViaSend = table.AuthorizeAndInvoke(bridgeHandle, CapPermissions.Send, inspectCtx);
        Assert.True(inspectViaSend.Succeeded);
        Assert.True(CapDescriptor.TryDecode(inspectViaSend.Value.Payload.Span, out var decodedDesc));
        Assert.True(decodedDesc!.IsRemote);
        Assert.True(decodedDesc.IsRevocable);
        Assert.Equal(OsResourceKind.SignedRoot, decodedDesc.ResourceKind);
        Assert.Equal(50_000UL, decodedDesc.EffectiveNotAfterTicks);
        Assert.Equal("RemoteWorkspaceRoot", decodedDesc.DisplayLabel);
        Assert.Equal(2, decodedDesc.Caveats.Length);

        // Invoke remote service through CapBridge proxy handle.
        var sendCtx = new CaveatEvaluationContext(ClockTicks: 200, CommandOpcode: 1, NamespacePath: "/shared/doc");
        var res1 = table.AuthorizeAndInvoke(bridgeHandle, CapPermissions.Send | CapPermissions.Read, sendCtx);
        Assert.True(res1.Succeeded);
        Assert.Equal(1, remoteCalls);

        // Bumping remote service revocation epoch causes CapBridge to fail with ERR(Revoked).
        serviceRevEpoch = 2;
        var res2 = table.AuthorizeAndInvoke(bridgeHandle, CapPermissions.Send | CapPermissions.Read, sendCtx);
        Assert.False(res2.Succeeded);
        Assert.Equal(CapErrorCodes.Revoked, res2.ErrorCode);

        // L2 ReadCap descriptor also exposes zero AEAD key bytes.
        var leaf = HermjollObject.CreateRawLeaf("secret payload"u8);
        var (_, readCap) = ObjectEncryption.Encrypt(leaf);
        var rcHandle = table.Insert(OsCap.FromReadCap(readCap, "EncryptedNote"));
        var rcDescRes = table.InspectCap(rcHandle);
        Assert.True(rcDescRes.Succeeded);
        Assert.Equal(OsResourceKind.ReadOnlyObject, rcDescRes.Value!.ResourceKind);
        Assert.Equal(CapPermissions.Read, rcDescRes.Value.EffectivePerms);
        Assert.False(rcDescRes.Value.IsRemote);
    }

    [Fact]
    public void Caretaker_Attenuation_And_Hardware_Generation_Bump_Enforce_Local_Revocation()
    {
        var actors = new ActorDirectory();
        actors.RegisterActor(800, hostTileId: 0, initialGeneration: 1);
        var table = new CapabilityTable(actors);

        var baseHandle = table.Insert(OsCap.FromHardware(
            new CapabilityToken(800, 1, CapPermissions.All),
            OsResourceKind.Device,
            "DisplayRoot"));

        var atten = table.Attenuate(
            baseHandle,
            CapPermissions.Send | CapPermissions.Write | CapPermissions.Attenuate,
            [Caveat.CreateDisplayRegion(0, 0, 400, 300), Caveat.CreateMaxUses(2)],
            createCaretakerRevokeHandle: true,
            overrideLabel: "WindowSurface");
        Assert.True(atten.Succeeded);
        var (caretakerHandle, revokeHandle) = atten.Value;
        Assert.NotNull(revokeHandle);

        var okCtx = new CaveatEvaluationContext(ClockTicks: 10, TargetDisplayRegion: new DisplayRect(10, 10, 100, 100));
        Assert.Equal(CapErrorCodes.None, table.Authorize(caretakerHandle, CapPermissions.Send | CapPermissions.Write, okCtx));
        // Read was stripped by CAP_ATTENUATE.
        Assert.Equal(CapErrorCodes.PermissionDenied, table.Authorize(caretakerHandle, CapPermissions.Read, okCtx));

        // Revoke via caretaker RevokeHandle cuts caretakerHandle in O(1) while baseHandle stays alive.
        Assert.True(revokeHandle!.Revoke());
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(caretakerHandle, CapPermissions.Send, okCtx));
        Assert.Equal(CapErrorCodes.None, table.Authorize(baseHandle, CapPermissions.Send, okCtx));

        // Hardware generation bump in ActorDirectory revokes baseHandle in O(1).
        actors.RevokeActorCapabilities(800);
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(baseHandle, CapPermissions.Send, okCtx));
    }
}
