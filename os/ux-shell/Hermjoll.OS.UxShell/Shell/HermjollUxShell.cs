using Hermjoll.OS.IdentityPayments.Identity;
using Hermjoll.OS.IdentityPayments.Payments;
using Hermjoll.OS.Microkernel.Capabilities;
using Hermjoll.OS.Microkernel.Isolation;
using Hermjoll.OS.Persistence.Checkpoints;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Renderer;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Audio.Mixer;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;
using Laeradr.Simulator.Observability;

namespace Hermjoll.OS.UxShell.Shell;

/// <summary>
/// Top-level HermjollOS 3D Spatial UX Shell orchestrator unifying the Gallery Scene Graph,
/// Software 3D Compositor, HVGF Typography, InputRouter, Typed Drag-and-Drop, Vault Gate,
/// Persona Picker, Attention Royalty Engine, Offline Introductions, MachineAdminCapSet,
/// and all 7 foundational native system objects wired directly to sealed R3/R4 services.
/// </summary>
public sealed class HermjollUxShell
{
    public HermjollUxShell(
        IdentityService identityService,
        PrincipalId vaultOwner,
        PrincipalId primaryPersonaId,
        PrincipalId primaryDomainId,
        string primaryPersonaPetname = "Owner",
        string primaryDomainLabel = "personal",
        DisplayEdgeActor? display = null,
        BufferCapTable? bufferTable = null,
        AudioDspEdgeActor? audioDsp = null,
        ImuEdgeActor? imu = null,
        PaymentService? paymentService = null,
        PersistenceManager? persistenceManager = null,
        CompartmentManager? compartmentManager = null,
        HvgfFont? font = null)
    {
        ArgumentNullException.ThrowIfNull(identityService);

        IdentityService = identityService;
        Display = display;
        BufferTable = bufferTable;
        AudioDsp = audioDsp;
        Imu = imu;
        PaymentService = paymentService;
        PersistenceManager = persistenceManager;
        CompartmentManager = compartmentManager;

        Font = font ?? HvgfBuiltinFontBuilder.CreateDefaultFont();
        GlyphAtlas = new HvgfGlyphAtlas(Font);
        Compositor = new GalleryCompositor(GlyphAtlas);

        VaultGate = new VaultUnlockController(identityService, vaultOwner);
        RoyaltyEngine = new AttentionRoyaltyEngine();
        PersonaPicker = new PersonaPickerController(RoyaltyEngine);
        PersonaPicker.RegisterPersona(primaryPersonaId, primaryDomainId, primaryPersonaPetname, primaryDomainLabel);
        AttenuationController = new CapabilityAttenuationController();
        OfflineIntroductions = new OfflineIntroductionManager();
        MachineAdminCaps = MachineAdminCapSet.ProvisionAtFirstBoot(primaryPersonaId);

        GalleryRegistry = new GalleryRegistry();
        var defaultGallery = GalleryRegistry.CreateGallery("Primary Gallery", primaryPersonaId, primaryDomainId, spawnDefaultGuide: true);
        SceneGraph = new GallerySceneGraph(defaultGallery);

        Focus = new FocusManager();
        LockGuard = new InputLockGuard();
        InputRouter = new InputRouter(Focus, LockGuard);
        KeyboardController = new KeyboardAndVirtualInputController(Focus);
        DragAndDrop = new TypedDragAndDropBroker();
        PersonaPickerApp = new PersonaPickerApp(PersonaPicker, primaryPersonaId, Focus);

        SystemLog = new SystemLogService();
        DefaultSystemLogReadCap = new SystemLogReadCap(primaryPersonaId);
        SystemStatus = new SystemStatusApp(SystemLog);

        // Bind exclusive TransientOverlayCap solely to the default Guide compartment!
        var guideComp = defaultGallery.Compartments.Values.First(static c => c.AppKind == "hermjoll/utility/guide");
        GuideOverlayCap = new TransientOverlayCap(guideComp.CompartmentId);
        Guide = new GuideApp(guideComp.CompartmentId, GuideOverlayCap);

        JournalAndMesh = new JournalAndMeshApp();
        Contacts = new ContactsApp(
            GalleryRegistry.AllocateCompartmentId(),
            identityService,
            PersonaPicker,
            OfflineIntroductions,
            JournalAndMesh,
            new CapabilityTable())
        {
            ActiveViewerPersona = primaryPersonaId,
        };
        Clipboard = new MultiItemClipboardApp(GalleryRegistry.AllocateCompartmentId(), new CapabilityTable());
        Directory = new DirectoryApp(PersonaPicker);
        LiveCodeBrowser = new LiveCodeBrowserApp();
        DocumentEngine = new DocumentEngine();

        Theme = ThemeTokenSet.LightAtelier;
        Accessibility = new AccessibilitySettings();
    }

    public IdentityService IdentityService { get; }

    public DisplayEdgeActor? Display { get; }

    public BufferCapTable? BufferTable { get; }

    public AudioDspEdgeActor? AudioDsp { get; }

    public ImuEdgeActor? Imu { get; }

    public PaymentService? PaymentService { get; }

    public PersistenceManager? PersistenceManager { get; }

    public CompartmentManager? CompartmentManager { get; }

    public HvgfFont Font { get; }

    public HvgfGlyphAtlas GlyphAtlas { get; }

    public GalleryCompositor Compositor { get; }

    public GalleryRegistry GalleryRegistry { get; }

    public GallerySceneGraph SceneGraph { get; }

    public FocusManager Focus { get; }

    public InputLockGuard LockGuard { get; }

    public InputRouter InputRouter { get; }

    public KeyboardAndVirtualInputController KeyboardController { get; }

    public TypedDragAndDropBroker DragAndDrop { get; }

    public VaultUnlockController VaultGate { get; }

    public AttentionRoyaltyEngine RoyaltyEngine { get; }

    public PersonaPickerController PersonaPicker { get; }

    public PersonaPickerApp PersonaPickerApp { get; }

    public CapabilityAttenuationController AttenuationController { get; }

    public OfflineIntroductionManager OfflineIntroductions { get; }

    public MachineAdminCapSet MachineAdminCaps { get; }

    public SystemLogService SystemLog { get; }

    public SystemLogReadCap DefaultSystemLogReadCap { get; }

    public TransientOverlayCap GuideOverlayCap { get; }

    public SystemStatusApp SystemStatus { get; }

    public ClockEdgeActor? Clock { get; set; }

    public bool ShowUtcClockHud { get; set; }

    public GuideApp Guide { get; }

    public JournalAndMeshApp JournalAndMesh { get; }

    public ContactsApp Contacts { get; }

    public MultiItemClipboardApp Clipboard { get; }

    public DirectoryApp Directory { get; }

    public LiveCodeBrowserApp LiveCodeBrowser { get; }

    public DocumentEngine DocumentEngine { get; }

    public ThemeTokenSet Theme { get; set; }

    public AccessibilitySettings Accessibility { get; set; }

    /// <summary>
    /// Switches the active Gallery cleanly, preserving orthogonal persistence state and re-binding SceneGraph.
    /// </summary>
    public UxResult SwitchGallery(ulong galleryId, ulong nowMs)
    {
        var res = GalleryRegistry.SwitchGallery(galleryId);
        if (!res.Succeeded)
        {
            return res;
        }

        SceneGraph.BindState(GalleryRegistry.ActiveGallery);
        LockGuard.BeginLayoutTransition(nowMs, Accessibility.ReducedMotion);
        if (AudioDsp is not null)
        {
            SceneGraph.SyncAudioDsp(AudioDsp, Imu);
        }

        return UxResult.Ok();
    }

    /// <summary>
    /// Renders one complete deterministic 3D frame (enforcing VaultLockState, Z-layers, Audio DSP sync,
    /// and DisplayEdgeActor presentation).
    /// </summary>
    public RenderedFrameReport RenderFrame(bool triggerVBlank = true)
    {
        if (AudioDsp is not null && VaultGate.IsUnlocked)
        {
            SceneGraph.SyncAudioDsp(AudioDsp, Imu);
        }

        var context = new CompositorFrameContext(
            VaultLockState: VaultGate.LockState,
            Theme: Theme,
            Accessibility: Accessibility,
            StructureOverlayActive: KeyboardController.IsStructureOverlayActive,
            VirtualKeyboardVisible: KeyboardController.IsVirtualKeyboardVisible,
            AttenuationCardActive: DragAndDrop.PendingAttenuation is not null,
            GuideOverlays: GuideOverlayCap.ActiveOverlays,
            FocusedCompartmentId: Focus.FocusedTarget.Kind == FocusTargetKind.Compartment ? Focus.FocusedTarget.TargetId : null,
            HorizontalFovDeg: SceneGraph.State.CameraFovDeg,
            FocusedTransientSheetId: Focus.FocusedTarget.Kind == FocusTargetKind.TransientSheet ? Focus.FocusedTarget.TargetId : null,
            CurrentUtcJulianDate: ShowUtcClockHud && Clock is not null ? Clock.ReadUtcJulianDate().UtcJulianDate : null);

        return Compositor.RenderFrame(SceneGraph, context, Display, BufferTable, triggerVBlank);
    }

    /// <summary>
    /// Dispatches a keyboard event through KeyboardAndVirtualInputController and executes shell-level spatial actions.
    /// Strictly enforces pre-3D Vault Lock isolation (zero Gallery/shell shortcuts processed while Locked!).
    /// </summary>
    public KeyboardDispatchResult DispatchKey(KeyEvent keyEvent, ulong nowMs)
    {
        if (VaultGate.LockState == VaultLockState.Locked)
        {
            // While Locked, reject ALL Gallery/shell shortcuts and route text strictly to VaultUnlock!
            if (keyEvent.Action == KeyAction.Up ||
                (keyEvent.Modifiers & (KeyModifiers.LMeta | KeyModifiers.RMeta)) != 0 ||
                keyEvent.HidUsage is KeyboardAndVirtualInputController.HidLeftAlt or KeyboardAndVirtualInputController.HidRightAlt)
            {
                return new KeyboardDispatchResult(KeyboardActionKind.None, Focus.FocusedTarget, StructureOverlayActive: false, Consumed: false);
            }

            if (Focus.FocusedTarget.Kind != FocusTargetKind.VaultUnlock)
            {
                Focus.FocusExplicitly(new FocusTarget(FocusTargetKind.VaultUnlock, 0));
            }

            var delivered = Focus.RouteKeystrokeToFocusedTarget(keyEvent.HidUsage, keyEvent.Utf8Codepoint);
            return new KeyboardDispatchResult(
                delivered ? KeyboardActionKind.TextInput : KeyboardActionKind.None,
                Focus.FocusedTarget,
                StructureOverlayActive: false,
                Consumed: delivered);
        }

        var res = KeyboardController.HandleKeyEvent(keyEvent, SceneGraph.State);
        switch (res.Action)
        {
            case KeyboardActionKind.LockVault:
                VaultGate.LockNow(SceneGraph, AudioDsp, GalleryRegistry, Compositor, Focus, DragAndDrop, GuideOverlayCap);
                break;

            case KeyboardActionKind.DismissOverlay:
                if (DragAndDrop.IsDragging || DragAndDrop.PendingAttenuation is not null)
                {
                    DragAndDrop.CancelDrag();
                }
                else if (SceneGraph.State.TransientSheets.Count > 0)
                {
                    var top = SceneGraph.State.TransientSheets[^1];
                    SceneGraph.CloseCompanionSheet(top.SheetId);
                    Focus.CloseSheetAndRestoreParent(top.SheetId, top.ParentCompartmentId, SceneGraph.State);
                }

                break;

            case KeyboardActionKind.FocusLeft:
                SceneGraph.RotateYaw(-SceneGraph.State.SlotAngularWidthDeg);
                LockGuard.BeginLayoutTransition(nowMs, Accessibility.ReducedMotion);
                break;

            case KeyboardActionKind.FocusRight:
                SceneGraph.RotateYaw(SceneGraph.State.SlotAngularWidthDeg);
                LockGuard.BeginLayoutTransition(nowMs, Accessibility.ReducedMotion);
                break;

            case KeyboardActionKind.ToggleNotes:
            case KeyboardActionKind.ToggleLog:
            case KeyboardActionKind.ToggleCode:
            case KeyboardActionKind.ToggleHistory:
                if (Focus.FocusedTarget.Kind == FocusTargetKind.Compartment)
                {
                    var kind = res.Action switch
                    {
                        KeyboardActionKind.ToggleNotes => CompanionSheetKind.Notes,
                        KeyboardActionKind.ToggleLog => CompanionSheetKind.Log,
                        KeyboardActionKind.ToggleCode => CompanionSheetKind.Code,
                        _ => CompanionSheetKind.History,
                    };
                    SceneGraph.OpenCompanionSheet(Focus.FocusedTarget.TargetId, kind);
                }

                break;
        }

        return res;
    }
}
