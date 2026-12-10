using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Hermjoll.Network.CacheEngine.Store;
using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.Persistence.ChipMem;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Hermjoll.OS.UxShell.Shell;
using Laeradr.Isa.Model;
using Laeradr.Simulator.Memory;
using Laeradr.Simulator.Tile;

namespace Hermjoll.SystemAcceptance.Tests.Showcase;

/// <summary>
/// Result of the scripted <c>Guide</c> interactive tutorial walkthrough scenario.
/// </summary>
internal sealed record GuideWalkthroughReport(
    int ChaptersDiscovered,
    bool CoachMarkPlaced,
    RenderedFrameReport HighlightFrame,
    RenderedFrameReport DismissedFrame);

/// <summary>
/// Result of the two-machine Remote Gallery attachment + lazy compartment migration scenario.
/// </summary>
internal sealed record RemoteMigrationShowcaseReport(
    RenderedFrameReport RemoteAttachedFrame,
    RenderedFrameReport MigratingDimmedFrame,
    RenderedFrameReport MigratedLocalFrame,
    ContentHash TransferredCheckpointHash,
    ulong RestoredRegionInteractions);

/// <summary>
/// Reusable scripted end-to-end showcase scenarios exercising real Verdandi <c>.vrd</c> apps
/// inside 3D HermjollOS across single- and multi-machine clusters.
/// </summary>
internal static class HermjollShowcaseScenarios
{
    /// <summary>
    /// Real runnable Verdandi v1 Financial / EnergyCredit Calculator app using Wirthian syntax,
    /// mandatory named arguments, explicit parenthesized mixed operators, and lazy <c>0..=n</c> range loops.
    /// Result: sum for i = 0..=5 of ((i * 15) + 10) = 10 + 25 + 40 + 55 + 70 + 85 = 285.
    /// </summary>
    public const string VerdandiFinancialCalculatorSource = """
        func ComputeEnergyLedgerTotal
            rate : i32
            baseFee : i32
            epochs : i32
        needs
            epochs >= 0
        yields i32
            var total : i32 = 0
            for i in 0..=epochs do
                total = total + ((i * rate) + baseFee)
            end
            ret total
        end

        func Main yields i32
            let rate = 15
            let baseFee = 10
            ret ComputeEnergyLedgerTotal
                (
                    rate,
                    baseFee = baseFee,
                    epochs = 5
                )
        end
        """;

    /// <summary>
    /// Real runnable Verdandi v1 Embedded Interactive Document Diagram widget computing
    /// waveform bar heights deterministically. Result: (4 * 12) + (3 * 8) = 72.
    /// </summary>
    public const string VerdandiDiagramWidgetSource = """
        func DiagramPeak
            amplitude : i32
            harmonics : i32
        yields i32
            ret (amplitude * 12) + (harmonics * 8)
        end

        func Main yields i32
            ret DiagramPeak(amplitude = 4, harmonics = 3)
        end
        """;

    /// <summary>
    /// Upgraded Verdandi v1 Live-Coding fork source (v2) tested in CoW Preview, Commit, Rollback, and Upstream PR.
    /// Result: 285 + 15 = 300.
    /// </summary>
    public const string VerdandiLiveForkV2Source = """
        func ComputeEnergyLedgerTotalV2
            rate : i32
            baseFee : i32
            epochs : i32
            bonus : i32
        yields i32
            var total : i32 = bonus
            for i in 0..=epochs do
                total = total + ((i * rate) + baseFee)
            end
            ret total
        end

        func Main yields i32
            ret ComputeEnergyLedgerTotalV2(rate = 15, baseFee = 10, epochs = 5, bonus = 15)
        end
        """;

    /// <summary>
    /// Candidate Verdandi v1 TCB kernel module compiled &amp; booted inside <see cref="TcbPreviewSandbox"/>.
    /// </summary>
    public const string VerdandiTcbCandidateSource = """
        func TcbEpochCheck
            epoch : i32
        yields i32
            ret (epoch * 2) + 40
        end

        func Main yields i32
            ret TcbEpochCheck(epoch = 2)
        end
        """;

    /// <summary>
    /// Builds deterministic retained 2D <see cref="SurfaceCommandList"/> bytes rendering a live Verdandi app
    /// inside its 3D Gallery compartment (with anti-flat tactile panels, HVGF glyph runs, and StructureOverlay boxes).
    /// </summary>
    public static byte[] BuildVerdandiAppSurfaceCommands(
        string appTitle,
        string subtitle,
        int computedValue,
        HvgfFont font)
    {
        ArgumentNullException.ThrowIfNull(font);
        var builder = new SurfaceCommandBuilder();
        builder.FillRect(0f, 0f, 252f, 168f, 0f, 0xFFFDFCF9);
        builder.NineSliceTactile(8f, 8f, 236f, 36f, TactileStyleToken.Frame, TactileState.Focused);
        builder.NineSliceTactile(8f, 52f, 236f, 56f, TactileStyleToken.RecessedWell, TactileState.None);
        builder.NineSliceTactile(8f, 118f, 110f, 34f, TactileStyleToken.Button, TactileState.Hover);
        builder.NineSliceTactile(134f, 118f, 110f, 34f, TactileStyleToken.Badge, TactileState.None);

        var titleGlyphs = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font,
            [new SemanticTextBlock(appTitle, 1, 1, "AppTitle")],
            14f,
            16f,
            220f,
            14f);
        var valueText = string.Format(CultureInfo.InvariantCulture, "{0}: {1}", subtitle, computedValue);
        var bodyGlyphs = HvgfTextLayoutEngine.LayoutSemanticBlocks(
            font,
            [new SemanticTextBlock(valueText, 2, 1, "AppValue")],
            14f,
            66f,
            220f,
            13f);

        var titleTuples = titleGlyphs.Glyphs.Select(static g => (g.GlyphId, g.X - 14f, g.Y - 16f)).ToArray();
        var bodyTuples = bodyGlyphs.Glyphs.Select(static g => (g.GlyphId, g.X - 14f, g.Y - 66f)).ToArray();

        builder.DrawGlyphRun(font.FontHash, 14f, 16f, 14f, 0xFF1E1D1B, 0, titleTuples);
        builder.DrawGlyphRun(font.FontHash, 14f, 66f, 13f, 0xFF2B6CB0, 0, bodyTuples);
        builder.StructureOverlayBox(8f, 8f, 236f, 36f, 1, 1, "VerdandiAppHeader");
        builder.StructureOverlayBox(8f, 52f, 236f, 56f, 2, 1, "VerdandiOutputWell");
        return builder.ToArray();
    }

    /// <summary>
    /// Creates a deterministic <see cref="RegionImage"/> representing live compartment memory for persistence/migration tests.
    /// </summary>
    public static RegionImage CreateDeterministicRegionImage(byte regionId, int seed, int slotCount = 8)
    {
        var slots = new NodeSlot[slotCount];
        var raw = MemoryMarshal.AsBytes(slots.AsSpan());
        for (var i = 0; i < slotCount; i++)
        {
            var off = i * NodeSlot.ByteSize;
            raw[off] = (byte)NodeKind.ImmI32;
            raw[off + 1] = (byte)(regionId << 2);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.Slice(off + 2, 2), (ushort)(i + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(raw.Slice(off + 4, 4), PortValue.UnwiredRaw);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.Slice(off + 8, 8), (ulong)((seed * 97) + i));
        }

        return new RegionImage(
            regionId,
            sourceTileId: 0,
            MemoryTier.TileSram,
            PlacementHint.None,
            baseSlotOffset: 0,
            slots,
            [],
            [],
            interactions: (ulong)seed,
            residencySteps: 16,
            spillCount: 0);
    }

    /// <summary>
    /// Executes the built-in <c>Guide</c> interactive tutorial walk-through on a live unlocked machine.
    /// </summary>
    public static GuideWalkthroughReport RunGuideTutorialWalkthrough(FullStackHermjollMachine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var chapters = machine.Shell.Guide.QueryItems(new MetadataQuery(SearchText: "Gallery"));
        var allChapters = machine.Shell.Guide.QueryItems(new MetadataQuery());
        var targetComp = machine.Shell.SceneGraph.State.Compartments.Values.First();

        var placed = machine.Shell.Guide.ShowCoachMark(
            targetComp.CompartmentId,
            new RectF(140f, 110f, 260f, 44f),
            chapters.Count > 0 ? chapters[0].Title : "Welcome to the Curved Gallery");
        var highlightFrame = machine.Shell.RenderFrame();

        machine.Shell.Guide.OverlayCap.ClearOverlays();
        var dismissedFrame = machine.Shell.RenderFrame();

        return new GuideWalkthroughReport(
            allChapters.Count,
            placed.Succeeded,
            highlightFrame,
            dismissedFrame);
    }

    /// <summary>
    /// Executes two-machine Remote Gallery attachment + lazy per-compartment migration over
    /// real <see cref="FlipPeerNode"/> + <see cref="VirtualSwitchBackend"/>:
    /// Machine B attaches to Machine A's live Gallery, renders remote <c>SurfaceCommandList</c> revisions locally,
    /// dims the migrating compartment in transit (<see cref="MigrationTransitState.MigratingInTransit"/>),
    /// transfers its <c>"HCHK"</c> checkpoint, encrypted region blocks, and <c>SignedRoot</c> over FLIP, and resumes live locally on Machine B!
    /// </summary>
    public static async Task<RemoteMigrationShowcaseReport> RunRemoteGalleryAndLazyMigrationAsync(
        FullStackCluster cluster,
        FlipSession[][] sessions,
        int hostIndex,
        int clientIndex,
        ulong hostCompartmentId,
        ulong persistentCompartmentId,
        byte[] sharedStorageKey,
        uint sharedNamespaceTag)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        var host = cluster[hostIndex];
        var client = cluster[clientIndex];

        // 1. Machine B attaches to Machine A's live Gallery without bulk migration (all remote compartments = RemoteNetworked).
        var hostComps = host.Shell.SceneGraph.State.Compartments.Values.ToArray();
        var remoteGallery = client.Shell.GalleryRegistry.AttachRemoteGallery(
            "MachineA Live Gallery (Remote)",
            host.FlipNodeId,
            hostComps,
            makeActive: true);
        client.Shell.SceneGraph.BindState(remoteGallery);
        var remoteFrame = client.Shell.RenderFrame();

        // 2. Begin lazy migration of target compartment: mark MigratingInTransit (visually dimmed in compositor!).
        var clientComp = remoteGallery.Compartments[hostCompartmentId];
        clientComp.MigrationState = MigrationTransitState.MigratingInTransit;
        clientComp.SurfaceRevision++;
        var dimmedFrame = client.Shell.RenderFrame();

        // 3. Checkpoint host persistent compartment ("HCHK") + append HDLT record + replicate over FLIP + VirtualSwitchBackend!
        var hostChkTask = host.Persistence.TriggerCheckpointAsync(
            persistentCompartmentId,
            replicateToT3: true,
            replicationPeers: [sessions[hostIndex][clientIndex]]);
        var hostChk = await cluster.RunWithDrainAsync(hostChkTask).ConfigureAwait(false);
        if (!hostChk.Succeeded || hostChk.Value is null)
        {
            throw new InvalidOperationException($"Host checkpoint replication failed: 0x{hostChk.ErrorCode:X4}.");
        }

        // Push SignedRoot explicitly to ensure Machine B ingests the exact causal head over FLIP.
        host.T2Store.TryGet(hostChk.Value.SignedRootHash, out var rootObj);
        await cluster.RunWithDrainAsync(host.FlipNode.PushBlockAsync(sessions[hostIndex][clientIndex], rootObj!)).ConfigureAwait(false);

        // 4. Register compartment on Machine B, ingest SignedRoot, and restore live checkpoint state!
        client.Persistence.RegisterCompartment(new PersistentCompartmentConfig(
            CompartmentId: persistentCompartmentId,
            CodeBundleHash: host.ServiceCodeBundleHash,
            MaxNodeSlots: 2_048,
            StorageKey: sharedStorageKey,
            Signer: host.FlipIdentity,
            NamespaceTag: sharedNamespaceTag,
            EncryptRegions: true));

        var ingestRes = client.Persistence.IngestRemoteSignedRoot(persistentCompartmentId, rootObj!);
        if (!ingestRes.Succeeded)
        {
            throw new InvalidOperationException($"Machine B failed to ingest migrated SignedRoot: 0x{ingestRes.ErrorCode:X4}.");
        }

        var restoreRes = await cluster.RunWithDrainAsync(
            client.Persistence.RestoreCheckpointAsync(persistentCompartmentId, hostChk.Value.CheckpointHash)).ConfigureAwait(false);
        if (!restoreRes.Succeeded)
        {
            throw new InvalidOperationException($"Machine B failed to restore migrated checkpoint: 0x{restoreRes.ErrorCode:X4}.");
        }

        var restoredRegion = client.Pager.CaptureRegionImageForCheckpoint(persistentCompartmentId, regionId: 0);
        var restoredInteractions = restoredRegion.Succeeded && restoredRegion.Value is not null
            ? restoredRegion.Value.Interactions
            : 0UL;

        // 5. Flip compartment on Machine B to Local execution and render crisp live frame!
        clientComp.MigrationState = MigrationTransitState.Local;
        clientComp.RemoteHostNodeId = null;
        clientComp.SurfaceRevision++;
        var localFrame = client.Shell.RenderFrame();

        return new RemoteMigrationShowcaseReport(
            remoteFrame,
            dimmedFrame,
            localFrame,
            hostChk.Value.CheckpointHash,
            restoredInteractions);
    }
}
