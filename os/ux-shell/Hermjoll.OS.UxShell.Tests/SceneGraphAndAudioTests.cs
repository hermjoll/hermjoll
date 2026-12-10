using Hermjoll.Network.CacheEngine.Transport;
using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Audio.Core;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Observability;
using Xunit;

namespace Hermjoll.OS.UxShell.Tests;

public sealed class SceneGraphAndAudioTests
{
    private static PrincipalId MakePersona(byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)PrincipalKind.Persona;
        buf[1] = seed;
        buf[2] = (byte)(seed * 7);
        return PrincipalId.FromBytes(buf);
    }

    private static PrincipalId MakeDomain(byte seed)
    {
        Span<byte> buf = stackalloc byte[PrincipalId.ByteLength];
        buf[0] = (byte)PrincipalKind.Domain;
        buf[1] = seed;
        return PrincipalId.FromBytes(buf);
    }

    [Fact]
    public void SparseNonClumpingPlacement_AndForcedOverlapNegativeControl()
    {
        var p = MakePersona(1);
        var d = MakeDomain(1);
        var gallery = new GalleryState(1, "Architecture", rowCount: 3);
        var graph = new GallerySceneGraph(gallery);

        var compA = new CompartmentNode(1, "Comp A", p, d, new GallerySlot(0, -2, 1, 1));
        var compB = new CompartmentNode(2, "Comp B", p, d, new GallerySlot(1, 2, 1, 1));

        Assert.True(graph.TryPlaceCompartment(compA, compA.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(compB, compB.Slot, allowDisplace: false).Succeeded);

        // Intentional empty space preserved (never auto-packed).
        Assert.Equal(-2, compA.Slot.ColIndex);
        Assert.Equal(2, compB.Slot.ColIndex);
        Assert.True(graph.VerifyZeroSlotOverlap());

        // Negative control: forcing overlapping slot directly with allowDisplace=false MUST fail closed!
        var compC = new CompartmentNode(3, "Comp C", p, d, new GallerySlot(0, -2, 1, 1));
        var forced = graph.TryPlaceCompartment(compC, new GallerySlot(0, -2, 1, 1), allowDisplace: false);
        Assert.False(forced.Succeeded);
        Assert.Equal(UxErrorCodes.SlotOverlap, forced.ErrorCode);

        // With allowDisplace=true, neighbor slides cleanly aside preserving zero overlap.
        var displaced = graph.TryPlaceCompartment(compC, new GallerySlot(0, -2, 1, 1), allowDisplace: true);
        Assert.True(displaced.Succeeded);
        Assert.True(graph.VerifyZeroSlotOverlap());
        // Untouched sparse compartment B never moved!
        Assert.Equal(new GallerySlot(1, 2, 1, 1), compB.Slot);
    }

    [Fact]
    public void ReversibleDragPreview_SnapsBackDisplacedNeighbor_WhenMovedAway()
    {
        var p = MakePersona(2);
        var d = MakeDomain(2);
        var gallery = new GalleryState(1, "Morning", rowCount: 3);
        var graph = new GallerySceneGraph(gallery);

        var compA = new CompartmentNode(1, "Dragged", p, d, new GallerySlot(1, -1, 1, 1));
        var compB = new CompartmentNode(2, "StationaryNeighbor", p, d, new GallerySlot(1, 0, 1, 1));
        var compC = new CompartmentNode(3, "DistantSparse", p, d, new GallerySlot(2, 3, 1, 1));

        Assert.True(graph.TryPlaceCompartment(compA, compA.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(compB, compB.Slot, allowDisplace: false).Succeeded);
        Assert.True(graph.TryPlaceCompartment(compC, compC.Slot, allowDisplace: false).Succeeded);

        var origB = compB.Slot;
        var origC = compC.Slot;

        Assert.True(graph.BeginSlotDrag(compA.CompartmentId).Succeeded);
        Assert.True(graph.IsDraggingSlot);

        // Drag A directly over B's slot -> B temporarily shifts aside.
        Assert.True(graph.UpdateSlotDragPreview(compA.CompartmentId, new GallerySlot(1, 0, 1, 1)).Succeeded);
        Assert.NotEqual(origB, compB.Slot);
        Assert.Equal(origC, compC.Slot);
        Assert.True(graph.VerifyZeroSlotOverlap());

        // Move A further right to empty slot (1, 2) -> B MUST snap back to its exact remembered slot!
        Assert.True(graph.UpdateSlotDragPreview(compA.CompartmentId, new GallerySlot(1, 2, 1, 1)).Succeeded);
        Assert.Equal(origB, compB.Slot);
        Assert.Equal(origC, compC.Slot);
        Assert.True(graph.VerifyZeroSlotOverlap());

        Assert.True(graph.CommitSlotDrag(compA.CompartmentId).Succeeded);
        Assert.False(graph.IsDraggingSlot);
        Assert.Equal(new GallerySlot(1, 2, 1, 1), compA.RememberedSlot);
        Assert.Equal(origB, compB.RememberedSlot);

        // Resize A to 2x2 and verify non-overlap.
        Assert.True(graph.ResizeCompartment(compA.CompartmentId, 2, 2).Succeeded);
        Assert.True(graph.VerifyZeroSlotOverlap());
    }

    [Fact]
    public void TransientCompanionSheets_NeverBumpLayer1Slots_AndPinToSlotWorks()
    {
        var p = MakePersona(3);
        var d = MakeDomain(3);
        var gallery = new GalleryState(1, "Reading", rowCount: 3);
        var graph = new GallerySceneGraph(gallery);

        var parent = new CompartmentNode(10, "Journal", p, d, new GallerySlot(1, 0, 1, 1));
        var rightNeighbor = new CompartmentNode(11, "RightNeighbor", p, d, new GallerySlot(1, 1, 1, 1));
        graph.TryPlaceCompartment(parent, parent.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(rightNeighbor, rightNeighbor.Slot, allowDisplace: false);

        var rightBefore = rightNeighbor.Slot;

        // Opening Notes beside parent prefers empty left side without bumping rightNeighbor!
        var notesRes = graph.OpenCompanionSheet(parent.CompartmentId, CompanionSheetKind.Notes);
        Assert.True(notesRes.Succeeded);
        Assert.Equal(SheetDockPlacement.BesideLeft, notesRes.Value!.Placement);
        Assert.Equal(rightBefore, rightNeighbor.Slot);

        // Opening modal Log/Code/History never mutates any Layer 1 slot.
        var logRes = graph.OpenCompanionSheet(parent.CompartmentId, CompanionSheetKind.Log);
        Assert.True(logRes.Succeeded);
        Assert.Equal(SheetDockPlacement.OverParent, logRes.Value!.Placement);
        Assert.Equal(rightBefore, rightNeighbor.Slot);

        // Pinning Notes to Slot creates a Layer 1 compartment preserving non-overlap.
        var pinnedRes = graph.PinNotesSheetToSlot(notesRes.Value.SheetId, 99);
        Assert.True(pinnedRes.Succeeded);
        Assert.True(graph.VerifyZeroSlotOverlap());
        Assert.True(gallery.Compartments.ContainsKey(99));
    }

    [Fact]
    public void WorldAnchorsBehindCylinder_EdgeFade_PhoneMode_AndHgalPersistenceRoundTrip()
    {
        var p = MakePersona(4);
        var d = MakeDomain(4);
        var gallery = new GalleryState(7, "SpatialAR", rowCount: 4)
        {
            DeviceProfile = DeviceProfile.ArPassThrough,
        };
        var graph = new GallerySceneGraph(gallery);

        var center = new CompartmentNode(1, "Center", p, d, new GallerySlot(1, 0, 1, 1));
        var edge = new CompartmentNode(2, "Edge", p, d, new GallerySlot(1, 1, 1, 1)); // 45° (visible)
        var far = new CompartmentNode(3, "Far", p, d, new GallerySlot(1, 3, 1, 1));   // 135° -> culled
        graph.TryPlaceCompartment(center, center.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(edge, edge.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(far, far.Slot, allowDisplace: false);

        // Edge-fade curve checks: 0° -> 1.0, 82.5° -> ~0.5, 90° -> 0.0.
        Assert.Equal(1f, GallerySceneGraph.ComputeEdgeFadeAlpha(0f));
        Assert.Equal(1f, GallerySceneGraph.ComputeEdgeFadeAlpha(75f));
        Assert.InRange(GallerySceneGraph.ComputeEdgeFadeAlpha(82.5f), 0.45f, 0.55f);
        Assert.Equal(0f, GallerySceneGraph.ComputeEdgeFadeAlpha(90f));

        // AR Layer 0 world anchor placed inside cylinder radius is pushed strictly behind cylinder!
        var anchorRes = graph.AddWorldAnchor("Desk Lamp", new Vec3(0f, 0.1f, -0.5f), p, "Warm LED");
        Assert.True(anchorRes.Succeeded);
        Assert.True(MathF.Abs(anchorRes.Value!.WorldPosition.Z) > gallery.CylinderRadiusMeters);

        // Phone 1-compartment focus vs overview mode.
        gallery.DeviceProfile = DeviceProfile.Phone;
        gallery.PhoneOverviewMode = false;
        var vis = new List<SlotCylinderGeometry>();
        graph.CollectVisibleNodes(vis);
        Assert.Single(vis);
        var nextPhoneId = graph.StepPhoneCompartment(1);
        Assert.NotNull(nextPhoneId);
        gallery.PhoneOverviewMode = true;
        graph.CollectVisibleNodes(vis);
        Assert.True(vis.Count >= 2);

        // Binary orthogonal persistence "HGAL" round-trip + corruption rejection.
        gallery.DeviceProfile = DeviceProfile.ArPassThrough;
        gallery.SetPersonaEnabled(MakePersona(99), false);
        var encoded = graph.SerializeState();
        Assert.Equal("HGAL"u8.ToArray(), encoded[..4]);

        var decoded = GallerySceneGraph.DeserializeState(encoded);
        Assert.True(decoded.Succeeded);
        Assert.Equal(gallery.Name, decoded.Value!.Name);
        Assert.Equal(gallery.RowCount, decoded.Value.RowCount);
        Assert.Equal(gallery.Compartments.Count, decoded.Value.Compartments.Count);
        Assert.Equal(gallery.WorldAnchors.Count, decoded.Value.WorldAnchors.Count);
        Assert.False(decoded.Value.IsPersonaEnabled(MakePersona(99)));

        // Corrupted HGAL fails safely.
        Assert.False(GallerySceneGraph.DeserializeState("BAD!"u8).Succeeded);
        Assert.False(GallerySceneGraph.DeserializeState(encoded.AsSpan(0, 12)).Succeeded);
    }

    [Fact]
    public void GalleryRegistry_MultiGalleryAndRemoteAttachment()
    {
        var p = MakePersona(5);
        var d = MakeDomain(5);
        var registry = new GalleryRegistry();
        var g1 = registry.CreateGallery("Primary", p, d, spawnDefaultGuide: true);
        var g2 = registry.CreateGallery("Household", p, d, rowCount: 4, spawnDefaultGuide: false, makeActive: false);

        // Every new Gallery auto-spawns System Status.
        Assert.Contains(g1.Compartments.Values, static c => c.AppKind == "hermjoll/utility/system-status");
        Assert.Contains(g1.Compartments.Values, static c => c.AppKind == "hermjoll/utility/guide");
        Assert.Contains(g2.Compartments.Values, static c => c.AppKind == "hermjoll/utility/system-status");

        Assert.True(registry.SwitchGallery(g2.GalleryId).Succeeded);
        Assert.Equal(g2.GalleryId, registry.ActiveGalleryId);
        Assert.False(registry.SwitchGallery(9999).Succeeded);

        // Remote Gallery attachment without bulk migration.
        var remoteNodeId = NodeId.FromBytes(new byte[32]);
        var remote = registry.AttachRemoteGallery("Workstation B", remoteNodeId, g1.Compartments.Values.ToArray());
        Assert.True(remote.IsRemoteAttached);
        Assert.All(remote.Compartments.Values, static c => Assert.Equal(MigrationTransitState.RemoteNetworked, c.MigrationState));
    }

    [Fact]
    public void GalleryToAudioDsp_SpatialRotation_AndPersonaFilterMuteNegativeControl()
    {
        var clock = new ClockEdgeActor(1);
        var buffers = new BufferCapTable();
        var backend = new VirtualAudioClockBackend();
        var dsp = new AudioDspEdgeActor(2, buffers, clock, backend);
        var imu = new ImuEdgeActor(3, clock);

        // Create OutputBus + two InputStreams (Persona A unpinned, Persona B pinned) and routes.
        var outResp = dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 1, 0, AudioDspCommand.CreateNode, 0,
            new CreateNodeRequest(AudioNodeKind.OutputBus, 2, SampleFormat.Float32Planar, 0).Encode()));
        Assert.True(outResp.Succeeded);
        Assert.True(AudioNodeInfo.TryDecode(outResp.PayloadBytes.Span, out var outNode));

        var inAResp = dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 2, 0, AudioDspCommand.CreateNode, 0,
            new CreateNodeRequest(AudioNodeKind.InputStream, 1, SampleFormat.Float32Planar, 0).Encode()));
        Assert.True(AudioNodeInfo.TryDecode(inAResp.PayloadBytes.Span, out var inA));

        var inBResp = dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 3, 0, AudioDspCommand.CreateNode, 0,
            new CreateNodeRequest(AudioNodeKind.InputStream, 1, SampleFormat.Float32Planar, 0).Encode()));
        Assert.True(AudioNodeInfo.TryDecode(inBResp.PayloadBytes.Span, out var inB));

        dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 4, 0, AudioDspCommand.SetRoute, 0,
            new SetRouteRequest(inA.NodeId, outNode.NodeId, 1.0f, 0.0f, 64, SpatialMode.Spatial3D, Muted: false).Encode()));
        dsp.HandleMessage(new EdgeIoRequest(dsp.ActorId, dsp.EdgeTileId, 5, 0, AudioDspCommand.SetRoute, 0,
            new SetRouteRequest(inB.NodeId, outNode.NodeId, 1.0f, 0.0f, 64, SpatialMode.Spatial3D, Muted: false).Encode()));

        var personaA = MakePersona(10);
        var personaB = MakePersona(11);
        var domain = MakeDomain(10);
        var gallery = new GalleryState(1, "AudioGallery", rowCount: 3)
        {
            DeviceProfile = DeviceProfile.ArPassThrough,
        };
        var graph = new GallerySceneGraph(gallery);

        var compA = new CompartmentNode(1, "Voice Call", personaA, domain, new GallerySlot(1, 0, 1, 1))
        {
            AudioInputNodeId = inA.NodeId,
            AudioDestinationNodeId = outNode.NodeId,
            IsAudioPinned = false,
        };
        var compB = new CompartmentNode(2, "Music Player", personaB, domain, new GallerySlot(1, 1, 1, 1))
        {
            AudioInputNodeId = inB.NodeId,
            AudioDestinationNodeId = outNode.NodeId,
            IsAudioPinned = true,
        };
        graph.TryPlaceCompartment(compA, compA.Slot, allowDisplace: false);
        graph.TryPlaceCompartment(compB, compB.Slot, allowDisplace: false);

        // At yaw = 0°, compartment at theta = 0° maps to (0, 0, -R).
        var r = gallery.CylinderRadiusMeters;
        var g0 = graph.ComputeSlotGeometry(compA);
        Assert.InRange(g0.CenterPosition3D.X, -0.01f, 0.01f);
        Assert.InRange(g0.CenterPosition3D.Z, -r - 0.01f, -r + 0.01f);

        // Normative invariant: rotating Gallery by +90° shifts theta=0° to listener's left (x = -R, z = 0)!
        graph.RotateYaw(90f);
        var g90 = graph.ComputeSlotGeometry(compA);
        Assert.InRange(g90.CenterPosition3D.X, -r - 0.01f, -r + 0.01f);
        Assert.InRange(g90.CenterPosition3D.Z, -0.01f, 0.01f);

        var sentInitial = graph.SyncAudioDsp(dsp, imu);
        Assert.True(sentInitial >= 3);
        Assert.False(compA.LastAudioMutedState);
        Assert.False(compB.LastAudioMutedState);

        // Toggle Persona A off -> unpinned compA MUST mute; toggle Persona B off -> pinned compB stays unmuted!
        gallery.SetPersonaEnabled(personaA, false);
        gallery.SetPersonaEnabled(personaB, false);
        graph.SyncAudioDsp(dsp, imu);

        Assert.True(compA.LastAudioMutedState);
        Assert.False(compB.LastAudioMutedState);

        // Process 2 audio quanta to ensure AudioDsp processes the muted & spatial routes cleanly without error.
        dsp.ProcessQuantum();
        dsp.ProcessQuantum();
        Assert.True(dsp.QuantumSequence >= 2);
    }
}
