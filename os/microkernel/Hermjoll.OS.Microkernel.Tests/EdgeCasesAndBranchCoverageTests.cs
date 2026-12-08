using System.Collections.Immutable;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Microkernel.Boot;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator;
using Laeradr.Simulator.Interconnect;
using Laeradr.Simulator.Tile;
using Xunit;

namespace Hermjoll.OS.Microkernel.Tests;

public sealed class EdgeCasesAndBranchCoverageTests
{
    private const string TinyProgram = """
        func Main yields i32
            ret 5 + 6
        end
        """;

    [Fact]
    public void Caveat_And_Descriptor_And_OsCap_Edge_Cases_Are_Fully_Covered()
    {
        // CapResult non-generic helpers.
        Assert.True(CapResult.Ok().Succeeded);
        Assert.Equal(CapErrorCodes.Revoked, CapResult.Fail(CapErrorCodes.Revoked).ErrorCode);

        // Stateless caveat edge branches.
        var ctx = new CaveatEvaluationContext(ClockTicks: 500, CommandOpcode: 5, TransferBytes: 100, NamespacePath: "/a/b", CurrencyId: 1, SpendMicrounits: 50, TargetDisplayRegion: new DisplayRect(0, 0, 10, 10));
        Assert.Equal(CapErrorCodes.Exhausted, Caveat.CreateMaxUses(0).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.None, Caveat.CreateMaxUses(2).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.RateLimited, Caveat.CreateRateLimit(0, 10).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.RateLimited, Caveat.CreateRateLimit(2, 0).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.None, Caveat.CreateRateLimit(2, 10).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.None, Caveat.CreateQuotaBytes(100).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.QuotaExceeded, Caveat.CreateQuotaBytes(99).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.None, Caveat.CreateBudgetCap(1, 50).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.None, Caveat.CreateBudgetCap(1, 50).EvaluateStateless(ctx with { SpendMicrounits = 0 }));
        Assert.Equal(CapErrorCodes.ScopeViolation, Caveat.CreateBudgetCap(2, 50).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.QuotaExceeded, Caveat.CreateBudgetCap(1, 49).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.None, Caveat.CreateNotAfter(500).EvaluateStateless(ctx));
        Assert.Equal(CapErrorCodes.ScopeViolation, Caveat.CreateDisplayRegion(0, 0, 10, 10).EvaluateStateless(ctx with { TargetDisplayRegion = null }));

        // Stateful zero-limit RateLimit & zero-spend BudgetCap.
        var st = new CaveatEnforcementState();
        Assert.Equal(CapErrorCodes.RateLimited, Caveat.EvaluateChain([Caveat.CreateRateLimit(0, 10)], ctx, st));
        Assert.Equal(CapErrorCodes.None, Caveat.EvaluateChain([Caveat.CreateBudgetCap(1, 10)], ctx with { SpendMicrounits = 0 }, st));
        Assert.Equal(CapErrorCodes.None, Caveat.EvaluateChain([], ctx, st));

        // Equality, accessors on mismatched kinds, and monotonicity mismatches.
        var c1 = Caveat.CreateNotAfter(100);
        Assert.True(c1.Equals((object)c1));
        Assert.False(c1.Equals("not-a-caveat"));
        Assert.False(EqualityComparer<Caveat>.Default.Equals(c1, null));
        Assert.Equal(0UL, c1.MaxUses);
        Assert.Equal(0u, c1.RateLimitMaxOps);
        Assert.Equal(0UL, c1.RateLimitWindowTicks);
        Assert.Equal(0UL, c1.QuotaBytes);
        Assert.Equal(string.Empty, c1.NamespacePrefix);
        Assert.True(c1.MethodAllowlist.IsEmpty);
        Assert.Equal(0u, c1.BudgetCurrencyId);
        Assert.Equal(0UL, c1.BudgetMaxMicrounits);
        Assert.Equal(default, c1.DisplayRegion);
        Assert.Equal(0UL, Caveat.CreateMaxUses(1).NotAfterTicks);
        Assert.True(c1.IsKnownStandardKind);
        Assert.False(c1.IsServiceCustomKind);

        Assert.False(Caveat.IsNarrowerOrEqual(c1, Caveat.CreateMaxUses(1)));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateRateLimit(5, 100), Caveat.CreateRateLimit(6, 100)));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateRateLimit(5, 100), Caveat.CreateRateLimit(4, 50)));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateBudgetCap(1, 100), Caveat.CreateBudgetCap(2, 50)));
        Assert.True(Caveat.IsNarrowerOrEqual(Caveat.CreateRaw(0x8001, [1]), Caveat.CreateRaw(0x8001, [1])));
        Assert.False(Caveat.IsNarrowerOrEqual(Caveat.CreateRaw(0x8001, [1]), Caveat.CreateRaw(0x8001, [2])));
        Assert.Throws<ArgumentException>(() => c1.WriteTo(new byte[2]));

        // DisplayRect boundary check.
        Assert.False(new DisplayRect(10, 10, 50, 50).Contains(new DisplayRect(5, 10, 10, 10)));
        Assert.False(new DisplayRect(10, 10, 50, 50).Contains(new DisplayRect(10, 5, 10, 10)));

        // OsCap multi-byte UTF-8 label truncation > 64 bytes and NotAfter minimization.
        var longLabel = new string('é', 40); // 80 UTF-8 bytes
        var hwCap = OsCap.FromHardware(new CapabilityToken(1, 1, CapPermissions.Send), OsResourceKind.Actor, longLabel);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(hwCap.DisplayLabel) <= CapDescriptor.DisplayLabelBytes);

        var desc = hwCap.ToDescriptor(additionalCaveats: [Caveat.CreateNotAfter(999), Caveat.CreateNotAfter(500)]);
        Assert.Equal(500UL, desc.EffectiveNotAfterTicks);

        // CapDescriptor decode failure branches (truncated, invalid caveat, trailing bytes).
        Assert.False(CapDescriptor.TryDecode(new byte[10], out _));
        var encodedDesc = desc.Encode();
        var withTrailing = new byte[encodedDesc.Length + 2];
        encodedDesc.CopyTo(withTrailing, 0);
        Assert.False(CapDescriptor.TryDecode(withTrailing, out _));

        var badCavDesc = (byte[])encodedDesc.Clone();
        badCavDesc[^1] = 0; // truncate by slicing 1 byte off
        Assert.False(CapDescriptor.TryDecode(badCavDesc.AsSpan(0, badCavDesc.Length - 1), out _));
    }

    [Fact]
    public void CapToken_And_CapabilityTable_Error_And_Reuse_Branches_Are_Covered()
    {
        var issuer = SigningKeyPair.Generate(SigAlg.Ed25519);
        var holder = SigningKeyPair.Generate(SigAlg.Ed25519);
        var other = SigningKeyPair.Generate(SigAlg.Ed25519);
        var target = FlipAddr.Derive(SigAlg.Ed25519, issuer.PublicKey.Span);
        var otherTarget = FlipAddr.Derive(SigAlg.Ed25519, other.PublicKey.Span);

        // IssueRoot negative cases.
        Assert.Equal(CapErrorCodes.InvalidToken, CapToken.IssueRoot(issuer, target, CapPermissions.Send, 1, notAfterTicks: 0, 1, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero).ErrorCode);
        Assert.Equal(CapErrorCodes.InvalidToken, CapToken.IssueRoot(issuer, target, (CapPermissions)0x8000, 1, 1000, 1, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero).ErrorCode);
        Assert.Equal(CapErrorCodes.InvalidToken, CapToken.IssueRoot(issuer, target, CapPermissions.Send, 1, 1000, 1, OsResourceKind.Actor, (CapTokenFlags)0x80, ContentHash.Zero).ErrorCode);
        var tooManyCaveats = Enumerable.Range(0, 65).Select(static i => Caveat.CreateNotAfter((ulong)(1000 + i))).ToImmutableArray();
        Assert.Equal(CapErrorCodes.InvalidToken, CapToken.IssueRoot(issuer, target, CapPermissions.Send, 1, 1000, 1, OsResourceKind.Actor, CapTokenFlags.None, ContentHash.Zero, tooManyCaveats).ErrorCode);

        // Valid root & Delegate negative cases.
        var root = CapToken.IssueRoot(issuer, target, CapPermissions.All, 1, 10_000, 1, OsResourceKind.Actor, CapTokenFlags.Delegatable, CapToken.ComputeKeyHash(holder)).Value!;
        Assert.Equal(CapErrorCodes.InvalidToken, root.Delegate(holder, (CapPermissions)0x8000, 5000, ContentHash.Zero).ErrorCode);
        Assert.Equal(CapErrorCodes.InvalidToken, root.Delegate(other, CapPermissions.Send, 5000, ContentHash.Zero).ErrorCode); // wrong holder signer
        Assert.Equal(CapErrorCodes.InvalidToken, root.Delegate(holder, CapPermissions.Send, 5000, ContentHash.Zero, tooManyCaveats).ErrorCode);

        // TryDecode negative cases.
        var wire = root.Encode();
        Assert.False(CapToken.TryDecode(new byte[10], out _, out _));

        var badMagic = (byte[])wire.Clone();
        badMagic[0] = (byte)'Z';
        Assert.False(CapToken.TryDecode(badMagic, out _, out _));

        var badVer = (byte[])wire.Clone();
        badVer[4] = 9;
        Assert.False(CapToken.TryDecode(badVer, out _, out _));

        var badFlags = (byte[])wire.Clone();
        badFlags[5] = 0x80;
        Assert.False(CapToken.TryDecode(badFlags, out _, out _));

        var badBasePerms = (byte[])wire.Clone();
        badBasePerms[7] = 0xFF;
        Assert.False(CapToken.TryDecode(badBasePerms, out _, out _));

        Assert.False(CapToken.TryDecode(wire.AsSpan(0, CapTokenHeader.ByteSize + 10), out _, out _));
        Assert.False(CapToken.TryDecode(wire.AsSpan(0, wire.Length - 2), out _, out _));

        var trailing = new byte[wire.Length + 4];
        wire.CopyTo(trailing, 0);
        Assert.False(CapToken.TryDecode(trailing, out _, out _));

        // Verify negative cases: wrong target, unauthorized issuer, forged wrong link 1 signer.
        var ctx = new CaveatEvaluationContext(ClockTicks: 100);
        Assert.Equal(CapErrorCodes.ScopeViolation, root.Verify(ctx, expectedTargetFlipAddr: otherTarget).ErrorCode);
        Assert.Equal(CapErrorCodes.InvalidToken, root.Verify(ctx, authorizedIssuerIds: new HashSet<ContentHash> { CapToken.ComputeKeyHash(other) }).ErrorCode);

        var wrongHolderLink = CapToken.CreateSignedLink(root.Links[0].LinkHash, CapPermissions.Send, 5000, ContentHash.Zero, [], other);
        var wrongHolderWire = CapToken.EncodeRaw(root.Header with { LinkCount = 2 }, [root.Links[0], wrongHolderLink]);
        Assert.True(CapToken.TryDecode(wrongHolderWire, out var wrongHolderTok, out _));
        Assert.Equal(CapErrorCodes.InvalidToken, wrongHolderTok!.Verify(ctx).ErrorCode);

        // CapabilityTable edge branches: L2 ReadCap, L3 CapToken insert, slot reuse, non-delegatable attenuate,
        // CapBridge error propagation, Membrane returning derived cap through CapBridge, RevokeAll.
        var actors = new ActorDirectory();
        actors.RegisterActor(400, 0, 1);
        actors.RegisterActor(401, 0, 1);
        var table = new CapabilityTable(actors);

        var hTok = table.Insert(OsCap.FromToken(root, "DirectToken"));
        Assert.True(table.InspectCap(hTok).Succeeded);
        Assert.True(table.Attenuate(hTok, CapPermissions.Send | CapPermissions.Read, overrideLabel: "AttenToken").Succeeded);

        var leaf = HermjollObject.CreateRawLeaf("rc-data"u8);
        var (_, rc) = ObjectEncryption.Encrypt(leaf);
        var hRc = table.Insert(OsCap.FromReadCap(rc, "RC"));
        Assert.Equal(CapErrorCodes.NonDelegatable, table.Attenuate(hRc, CapPermissions.Read).ErrorCode);

        var hHw = table.Insert(OsCap.FromHardware(new CapabilityToken(400, 1, CapPermissions.All), OsResourceKind.Actor, "HW"));
        Assert.Equal(CapErrorCodes.InvalidToken, table.Attenuate(hHw, (CapPermissions)0x8000).ErrorCode);
        Assert.True(table.RevokeHandleSlot(hHw));
        Assert.Equal(CapErrorCodes.Revoked, table.Attenuate(hHw, CapPermissions.Send).ErrorCode);
        Assert.Equal(CapErrorCodes.Revoked, table.WrapInMembrane([hHw]).ErrorCode);

        // Slot reuse via _freeSlots.
        var reused = table.Insert(OsCap.FromHardware(new CapabilityToken(400, 1, CapPermissions.Read), OsResourceKind.Actor, "NoSend"));
        Assert.Equal(CapErrorCodes.PermissionDenied, table.InspectCap(reused).ErrorCode);
        Assert.Equal(CapErrorCodes.PermissionDenied, table.AuthorizeAndInvoke(reused, CapPermissions.Read, ctx with { CommandOpcode = CapErrorCodes.InspectCapOpcode }).ErrorCode);

        // Local handler returning failure propagates error cleanly.
        var hLive = table.Insert(OsCap.FromHardware(new CapabilityToken(400, 1, CapPermissions.All), OsResourceKind.Actor, "Live"));
        var localFail = table.AuthorizeAndInvoke(hLive, CapPermissions.Send, ctx, static _ => CapResult.Fail<CapInvocationResponse>(CapErrorCodes.ScopeViolation));
        Assert.Equal(CapErrorCodes.ScopeViolation, localFail.ErrorCode);

        // CapBridge Authorize + remote error + Membrane transitive wrap on remote returned cap.
        var failRemote = false;
        var (bridgeH, _) = table.RegisterCapBridge(new CapBridgeBinding(
            root,
            _ => failRemote
                ? CapResult.Fail<CapInvocationResponse>(CapErrorCodes.RateLimited)
                : CapResult.Ok(new CapInvocationResponse(
                    new byte[] { 1 },
                    OsCap.FromHardware(new CapabilityToken(401, 1, CapPermissions.Send), OsResourceKind.Actor, "RemoteReturned")))));

        Assert.Equal(CapErrorCodes.None, table.Authorize(bridgeH, CapPermissions.Send, ctx));
        Assert.Equal(CapErrorCodes.Expired, table.Authorize(bridgeH, CapPermissions.Send, ctx with { ClockTicks = 99_999 }));

        var wrappedBridge = table.WrapInMembrane([bridgeH]).Value;
        var remoteOk = table.AuthorizeAndInvoke(wrappedBridge.WrappedHandles[0], CapPermissions.Send, ctx);
        Assert.True(remoteOk.Succeeded);
        Assert.NotNull(remoteOk.Value.ReturnedCapHandle);
        failRemote = true;
        Assert.Equal(CapErrorCodes.RateLimited, table.AuthorizeAndInvoke(wrappedBridge.WrappedHandles[0], CapPermissions.Send, ctx).ErrorCode);

        wrappedBridge.RevokeHandle.Revoke();
        Assert.Equal(CapErrorCodes.Revoked, table.Authorize(remoteOk.Value.ReturnedCapHandle!.Value, CapPermissions.Send, ctx));

        // RevokeAll clears all live slots.
        table.RevokeAll();
        Assert.Equal(0, table.LiveCount);
    }

    [Fact]
    public void BootManifest_And_KernelBoot_Additional_Validation_Branches_Are_Covered()
    {
        var key1 = SigningKeyPair.Generate(SigAlg.Ed25519);
        var key2 = SigningKeyPair.Generate(SigAlg.Ed25519);
        var anchor = new BootTrustAnchor(key1.Algorithm, key1.PublicKey.Span);
        anchor.AddTrustedKey(key2.Algorithm, key2.PublicKey.Span);
        Assert.Equal(2, anchor.TrustedKeyCount);
        Assert.True(anchor.IsTrusted(key2.Algorithm, key2.PublicKey.Span));
        Assert.Throws<ArgumentException>(() => anchor.AddTrustedKey(SigAlg.Ed25519, new byte[4]));

        // BootServiceEntry negative decode cases.
        var validEntry = new BootServiceEntry(
            "CacheDaemon",
            ContentHash.ComputeSha256("x"u8),
            new BudgetSlice(1024, 256, 4096, 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread),
            BootDeviceGrants.Clock | BootDeviceGrants.Entropy,
            RestartPolicy.OneForOne,
            PriorityClass.Interactive);
        var entryBytes = new byte[BootServiceEntry.ByteSize];
        validEntry.WriteTo(entryBytes);
        Assert.Throws<ArgumentException>(() => validEntry.WriteTo(new byte[10]));
        Assert.False(BootServiceEntry.TryReadFrom(new byte[10], out _, out _));

        var emptyName = (byte[])entryBytes.Clone();
        Array.Clear(emptyName, 0, BootServiceEntry.ServiceNameBytes);
        Assert.False(BootServiceEntry.TryReadFrom(emptyName, out _, out _));

        var badGrants = (byte[])entryBytes.Clone();
        badGrants[107] = 0xFF;
        Assert.False(BootServiceEntry.TryReadFrom(badGrants, out _, out _));

        var badPolicy = (byte[])entryBytes.Clone();
        badPolicy[108] = 9;
        Assert.False(BootServiceEntry.TryReadFrom(badPolicy, out _, out _));

        var badEntryReserved = (byte[])entryBytes.Clone();
        badEntryReserved[110] = 1;
        Assert.False(BootServiceEntry.TryReadFrom(badEntryReserved, out _, out _));

        var badBudgetInEntry = (byte[])entryBytes.Clone();
        badBudgetInEntry[64 + 30] = 1;
        Assert.False(BootServiceEntry.TryReadFrom(badBudgetInEntry, out _, out _));

        // BootManifest 0 entries throws on EncodePayload.
        var emptyManifest = new BootManifest(1, 0, 1, []);
        Assert.Throws<ArgumentOutOfRangeException>(() => emptyManifest.EncodePayload());

        // KernelBoot fail-closed branches: missing manifest, non-SignedRoot, duplicate service names, priority mismatch, missing bundle, over-budget.
        var emptyContainer = new LaeradrContainer(1, 0, [], [], [], null);
        var sim = new ChipSimulator(emptyContainer, new SimulatorConfig(MeshWidth: 1, MeshHeight: 1, ValidateContainer: false));
        var store = new InMemoryContentStore();
        var (codeHash, _, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, TinyProgram);
        var rootBudget = VerifiedBootTests.CreateGenerousRootBudget();
        var svcBudget = new BudgetSlice(1024, 512, 4096, 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);

        // Missing manifest hash.
        var bus1 = new PeripheralBus(sim);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, KernelBoot.Boot(bus1, store, ContentHash.Zero, anchor, rootBudget).ErrorCode);

        // Non-SignedRoot object as manifest.
        var rawObj = HermjollObject.CreateRawLeaf("not-a-root"u8);
        store.Put(rawObj);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, KernelBoot.Boot(new PeripheralBus(sim), store, rawObj.Hash, anchor, rootBudget).ErrorCode);

        // Duplicate service names in manifest.
        var dupManifest = new BootManifest(1, 0, 1, [
            new BootServiceEntry("DupSvc", codeHash, svcBudget, BootDeviceGrants.None, RestartPolicy.OneForOne, PriorityClass.Interactive),
            new BootServiceEntry("DupSvc", codeHash, svcBudget, BootDeviceGrants.None, RestartPolicy.OneForOne, PriorityClass.Interactive),
        ]);
        var dupRoot = dupManifest.SignAndStore(key1, store);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, KernelBoot.Boot(new PeripheralBus(sim), store, dupRoot.Hash, anchor, rootBudget).ErrorCode);

        // Entry priority mismatch vs budget priority.
        var mismatchManifest = new BootManifest(1, 0, 1, [
            new BootServiceEntry("BadPrioSvc", codeHash, svcBudget, BootDeviceGrants.None, RestartPolicy.OneForOne, PriorityClass.Background),
        ]);
        var mismatchRoot = mismatchManifest.SignAndStore(key1, store);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, KernelBoot.Boot(new PeripheralBus(sim), store, mismatchRoot.Hash, anchor, rootBudget).ErrorCode);

        // Missing CodeBundle hash.
        var missingBundleManifest = new BootManifest(1, 0, 1, [
            new BootServiceEntry("MissingBundleSvc", ContentHash.ComputeSha256("absent"u8), svcBudget, BootDeviceGrants.None, RestartPolicy.OneForOne, PriorityClass.Interactive),
        ]);
        var missingBundleRoot = missingBundleManifest.SignAndStore(key1, store);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, KernelBoot.Boot(new PeripheralBus(sim), store, missingBundleRoot.Hash, anchor, rootBudget).ErrorCode);

        // Budget exceeding root budget.
        var hugeBudget = new BudgetSlice(999_999_999, 512, 4096, 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        var hugeManifest = new BootManifest(1, 0, 1, [
            new BootServiceEntry("TooBigSvc", codeHash, hugeBudget, BootDeviceGrants.None, RestartPolicy.OneForOne, PriorityClass.Interactive),
        ]);
        var hugeRoot = hugeManifest.SignAndStore(key1, store);
        Assert.Equal(KernelErrorCodes.BootVerificationFailed, KernelBoot.Boot(new PeripheralBus(sim), store, hugeRoot.Hash, anchor, rootBudget).ErrorCode);

        // CacheDaemon alias + FlipRouter topological wiring succeeds cleanly.
        var aliasManifest = new BootManifest(1, 0, 2, [
            new BootServiceEntry(KernelBoot.CacheDaemonServiceName, codeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
            new BootServiceEntry(KernelBoot.FlipRouterServiceName, codeHash, svcBudget, BootDeviceGrants.Clock, RestartPolicy.OneForOne, PriorityClass.Interactive),
        ]);
        var aliasRoot = aliasManifest.SignAndStore(key2, store);
        var aliasBoot = KernelBoot.Boot(new PeripheralBus(sim), store, aliasRoot.Hash, anchor, rootBudget);
        Assert.True(aliasBoot.Succeeded);
        Assert.Equal(2, aliasBoot.Value!.Services.Count);
    }

    [Fact]
    public void BudgetSlice_CompartmentManager_Scheduler_LogStream_And_Supervisor_Edge_Branches()
    {
        // BudgetSlice edge branches.
        var defSteps = new BudgetSlice(0, 100, 1024, 2, 0, PriorityClass.Interactive, TilePlacement.AutoSpread);
        Assert.Equal(BudgetSlice.DefaultMinStepsPerEpoch, defSteps.EffectiveStepsPerEpoch);
        Assert.Throws<ArgumentException>(() => defSteps.WriteTo(new byte[4]));
        Assert.Equal(1UL, BudgetSlice.ComputeAllTilesMask(0));
        Assert.Equal(ulong.MaxValue, BudgetSlice.ComputeAllTilesMask(64));

        var parentTotal = new BudgetSlice(10_000, 1000, 10_000, 10, 16, PriorityClass.RealtimeUi, TilePlacement.AutoSpread);
        Assert.Equal(KernelErrorCodes.InvalidBudget, BudgetSlice.ValidateCarveOut(parentTotal, parentTotal, new BudgetSlice(1024, 100, 100, 1, 1, PriorityClass.Interactive, TilePlacement.PinTile, TileMask: 0x3UL), 4, out _));
        Assert.Equal(KernelErrorCodes.InvalidBudget, BudgetSlice.ValidateCarveOut(parentTotal, parentTotal, new BudgetSlice(1024, 100, 100, 1, 1, PriorityClass.Interactive, TilePlacement.AutoSpread, Reserved: 1), 4, out _));

        // BudgetAccounting.TryResize growth failure for slots, buffer, actors + shrinking EpochStepsRemaining.
        var pAcc = new BudgetAccounting(new BudgetSlice(10_000, 100, 1000, 4, 8, PriorityClass.RealtimeUi, TilePlacement.AutoSpread));
        var cInit = new BudgetSlice(2000, 50, 500, 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        pAcc.CarveOut(cInit);
        var cAcc = new BudgetAccounting(cInit) { EpochStepsRemaining = 2000 };
        Assert.Equal(KernelErrorCodes.QuotaExceeded, cAcc.TryResize(cInit with { MaxNodeSlots = 200 }, pAcc));
        Assert.Equal(KernelErrorCodes.QuotaExceeded, cAcc.TryResize(cInit with { MaxBufferBytes = 2000 }, pAcc));
        Assert.Equal(KernelErrorCodes.QuotaExceeded, cAcc.TryResize(cInit with { MaxActors = 10 }, pAcc));
        Assert.Equal(KernelErrorCodes.None, cAcc.TryResize(cInit with { StepsPerEpoch = 1500 }, pAcc));
        Assert.Equal(1500UL, cAcc.EpochStepsRemaining);

        // CompartmentManager & DiagnosticPorts edge branches.
        var store = new InMemoryContentStore();
        var (codeHash, entryIdx, _) = VerifiedBootTests.CompileAndStoreServiceBundle(store, TinyProgram);
        var mgr = new CompartmentManager(VerifiedBootTests.CreateGenerousRootBudget(), store, chipTileCount: 4);

        Assert.Equal(CapErrorCodes.PermissionDenied, mgr.TerminateCompartment(mgr.RootControlCap, 0).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.TerminateCompartment(mgr.RootControlCap, 999).ErrorCode);
        Assert.Equal(CapErrorCodes.PermissionDenied, mgr.AdjustBudget(mgr.RootControlCap, 0, cInit).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.AdjustBudget(mgr.RootControlCap, 999, cInit).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.BindSupervisor(mgr.RootControlCap, 999, mgr.RootControlCap, RestartPolicy.Escalate).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.FreezeCompartment(mgr.RootControlCap, 999).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.ResumeCompartment(mgr.RootControlCap, 999).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.UpgradeCode(mgr.RootControlCap, 999, codeHash, 0).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.RollbackCode(mgr.RootControlCap, 999).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.OpenInspectPort(mgr.RootControlCap, 999).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.OpenLogStream(mgr.RootControlCap, 999).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.SendMessage(999, 0, 1, ReadOnlyMemory<byte>.Empty).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.SpawnActorInCompartment(999).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.AllocateBuffer(999, 64, CapPermissions.Read).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentNotFound, mgr.TriggerFault(999, 1, "x").ErrorCode);
        Assert.False(mgr.TryDequeueMessage(999, out _));

        // Spawn with MaxNodeSlots = 0 triggers rollback QuotaExceeded when loading into simulator.
        var zeroSlotBudget = new BudgetSlice(1024, MaxNodeSlots: 0, 4096, 2, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, zeroSlotBudget, RestartPolicy.TerminateSilent, [], "ZeroSlots")).ErrorCode);

        // Spawn with MaxActors = 0 fails InvalidBudget.
        var zeroActorBudget = new BudgetSlice(1024, 100, 4096, MaxActors: 0, 8, PriorityClass.Interactive, TilePlacement.AutoSpread);
        Assert.Equal(KernelErrorCodes.InvalidBudget, mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, zeroActorBudget, RestartPolicy.TerminateSilent, [], "ZeroActors", LoadIntoSimulator: false)).ErrorCode);

        // Spawn a valid compartment to test RollbackCode empty history, SpawnActor limits, AllocateBuffer limits, ABI AdjustBudget & UpgradeCode.
        var b = new BudgetSlice(2048, 512, 512, MaxActors: 2, 8, PriorityClass.Interactive, TilePlacement.TileMask, TileMask: 0x3UL);
        var sp = mgr.SpawnCompartment(new SpawnRequest(0, codeHash, entryIdx, b, RestartPolicy.OneForOne, [], "EdgeComp", LoadIntoSimulator: false)).Value!;
        Assert.Equal(KernelErrorCodes.InvalidCodeBundle, mgr.RollbackCode(sp.UpgradeCap, sp.CompartmentId).ErrorCode);

        // SpawnActor allowed tile succeeds, disallowed tile fails InvalidBudget, exceeding MaxActors fails QuotaExceeded.
        Assert.Equal(KernelErrorCodes.InvalidBudget, mgr.SpawnActorInCompartment(sp.CompartmentId, preferredTileId: 3).ErrorCode);
        Assert.True(mgr.SpawnActorInCompartment(sp.CompartmentId, preferredTileId: 1).Succeeded);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.SpawnActorInCompartment(sp.CompartmentId, preferredTileId: 0).ErrorCode);

        // AllocateBuffer 0 bytes fails InvalidBudget; > MaxBufferBytes fails QuotaExceeded.
        Assert.Equal(KernelErrorCodes.InvalidBudget, mgr.AllocateBuffer(sp.CompartmentId, 0, CapPermissions.Read).ErrorCode);
        Assert.Equal(KernelErrorCodes.QuotaExceeded, mgr.AllocateBuffer(sp.CompartmentId, 1024, CapPermissions.Read).ErrorCode);

        // BindSupervisor with untagged cap fails PermissionDenied.
        Assert.Equal(CapErrorCodes.PermissionDenied, mgr.BindSupervisor(sp.ControlCap, sp.CompartmentId, new CapabilityToken(1, 1, CapPermissions.Send, IsCapabilityTagged: false), RestartPolicy.Escalate).ErrorCode);

        // ABI dispatch AdjustBudget, UpgradeCode, and invalid payloads.
        Assert.Equal(ErrCodes.ContractViolation, mgr.DispatchAbiCommand(mgr.RootControlCap, CompartmentManagerCommandIds.SpawnCompartment, 0, "bad").ErrorCode);
        Assert.Equal(ErrCodes.ContractViolation, mgr.DispatchAbiCommand(sp.ControlCap, CompartmentManagerCommandIds.AdjustBudget, sp.CompartmentId, "bad").ErrorCode);
        Assert.Equal(ErrCodes.ContractViolation, mgr.DispatchAbiCommand(sp.ControlCap, CompartmentManagerCommandIds.BindSupervisor, sp.CompartmentId, "bad").ErrorCode);
        Assert.Equal(ErrCodes.ContractViolation, mgr.DispatchAbiCommand(sp.UpgradeCap, CompartmentManagerCommandIds.UpgradeCode, sp.CompartmentId, "bad").ErrorCode);
        Assert.True(mgr.DispatchAbiCommand(sp.ControlCap, CompartmentManagerCommandIds.AdjustBudget, sp.CompartmentId, b with { StepsPerEpoch = 1500 }).Succeeded);
        Assert.True(mgr.DispatchAbiCommand(sp.UpgradeCap, CompartmentManagerCommandIds.UpgradeCode, sp.CompartmentId, (codeHash, entryIdx, true)).Succeeded);

        // Frozen compartment rejects UpgradeCode & RollbackCode & child SpawnCompartment with CompartmentFrozen.
        Assert.True(mgr.FreezeCompartment(sp.ControlCap, sp.CompartmentId).Succeeded);
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.UpgradeCode(sp.UpgradeCap, sp.CompartmentId, codeHash, entryIdx).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.RollbackCode(sp.UpgradeCap, sp.CompartmentId).ErrorCode);
        Assert.Equal(KernelErrorCodes.CompartmentFrozen, mgr.SpawnCompartment(new SpawnRequest(sp.CompartmentId, codeHash, entryIdx, b with { StepsPerEpoch = 1024 }, RestartPolicy.TerminateSilent, [], "ChildOfFrozen", LoadIntoSimulator: false)).ErrorCode);

        // LogStream edge branches: wrong subId & oversized entry drop.
        var log = new LogStream(64);
        Assert.False(log.GrantCredits(999, 1));
        Assert.False(log.Unsubscribe(999));
        log.Append(1, LogSeverity.Error, 1, new string('X', 200));
        Assert.Equal(1UL, log.DroppedCount);

        // HierarchicalScheduler edge branches: invalid tile count, double enqueue, epoch limit parking.
        Assert.Throws<ArgumentOutOfRangeException>(() => new HierarchicalScheduler(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HierarchicalScheduler(65));
        Assert.True(mgr.ResumeCompartment(sp.ControlCap, sp.CompartmentId).Succeeded);
        mgr.TryGetCompartment(sp.CompartmentId, out var comp);
        comp!.SyntheticPendingSteps = 200;
        Assert.True(mgr.Scheduler.EnqueueReady(comp));
        Assert.False(mgr.Scheduler.EnqueueReady(comp)); // already queued
        var partialEpoch = mgr.RunSchedulingEpoch(maxTotalStepsOverride: 64);
        Assert.Equal(64UL, partialEpoch.TotalStepsExecuted);
        var nextEpoch = mgr.RunSchedulingEpoch();
        Assert.Equal(136UL, nextEpoch.TotalStepsExecuted);

        // SupervisorMailbox MaxRestartsPerWindow == 0 and sliding window expiration.
        var sup = new SupervisorMailbox();
        Assert.False(sup.TryRecordRestart(1, 100, new SupervisorConfig(MaxRestartsPerWindow: 0, RestartWindowTicks: 100)));
        Assert.True(sup.TryRecordRestart(1, 100, new SupervisorConfig(MaxRestartsPerWindow: 1, RestartWindowTicks: 50)));
        Assert.False(sup.TryRecordRestart(1, 120, new SupervisorConfig(MaxRestartsPerWindow: 1, RestartWindowTicks: 50)));
        Assert.True(sup.TryRecordRestart(1, 160, new SupervisorConfig(MaxRestartsPerWindow: 1, RestartWindowTicks: 50)));
    }
}
