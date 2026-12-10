using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Hermjoll.OS.Host;
using Hermjoll.OS.UxShell.Input;
using Hermjoll.OS.UxShell.Scene;
using Laeradr.Peripherals.Display;
using Laeradr.Peripherals.Input;

namespace Hermjoll.Desktop;

/// <summary>
/// Headless-testable ViewModel for the dedicated <c>Hermjoll.Desktop</c> launcher.
/// Wraps a live <see cref="HermjollOsHostSession"/> and exposes Vault Unlock/Lock,
/// 3D Gallery controls, live FLIP peer discovery/messaging/HJOB note sharing, and Verdandi execution.
/// </summary>
internal sealed class DesktopViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Action<Action> _uiDispatcher;
    private string _vaultPassphraseInput;
    private string _peerEndPointInput = "127.0.0.1:4319";
    private string _peerMessageInput = "Hello from HermjollOS over PQ FLIP!";
    private string _noteTitleInput = "Shared Atelier Note";
    private string _noteBodyInput = "Signed content-addressed HJOB object synced over FLIP.";
    private ConnectedPeerInfo? _selectedPeer;
    private string _statusMessage;
    private string _windowTitle;
    private bool _isNetworkDrawerOpen = true;
    private bool _disposed;

    public DesktopViewModel(HermjollOsHostOptions? options = null, Action<Action>? uiDispatcher = null)
    {
        _uiDispatcher = uiDispatcher ?? (static a => a());
        Session = new HermjollOsHostSession(options);
        _vaultPassphraseInput = Session.Options.VaultPassphrase;
        _peerEndPointInput = Session.LocalUdpEndPoint.Port == 4318 ? "127.0.0.1:4319" : "127.0.0.1:4318";
        _windowTitle = $"HermjollOS Desktop — {Session.MachineName} ({Session.LocalUdpEndPoint})";
        _statusMessage = Session.IsVaultUnlocked
            ? $"Booted {Session.MachineName} on {Session.LocalUdpEndPoint}. Scanning localhost ports 4318..4325 for peers."
            : $"Vault Locked ({Session.MachineName} @ {Session.LocalUdpEndPoint}). Enter passphrase (default: \"{Session.Options.VaultPassphrase}\") and click Unlock.";

        Session.StateChanged += OnSessionStateChanged;
        RefreshReadouts();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public HermjollOsHostSession Session { get; }

    public DisplayEdgeActor Display => Session.Display;

    public ObservableCollection<ConnectedPeerInfo> Peers { get; } = [];

    public ObservableCollection<PeerFeedEntry> PeerFeed { get; } = [];

    public string WindowTitle
    {
        get => _windowTitle;
        private set => SetField(ref _windowTitle, value);
    }

    public string MachineHeader => $"{Session.MachineName}  [{Session.FlipNodeId.ToString()[..12]}]";

    public string LocalEndPointLabel => $"UDP {Session.LocalUdpEndPoint}";

    public bool IsDiskBacked => !string.IsNullOrWhiteSpace(Session.PersistentDirectory);

    public string DiskStatusLabel => string.IsNullOrWhiteSpace(Session.PersistentDirectory)
        ? "Disk: Ephemeral RAM"
        : $"Disk: Boot #{Session.BootCount} ({Path.GetFileName(Session.PersistentDirectory)})";

    public string VaultStatusLabel => Session.IsVaultUnlocked ? "Vault: UNLOCKED" : "Vault: LOCKED (Pre-3D Gate)";

    public bool IsVaultLocked => !Session.IsVaultUnlocked;

    public bool IsVaultUnlocked => Session.IsVaultUnlocked;

    public string FramebufferSha256 => Session.LastFrameReport.FramebufferSha256.ToString()[..16];

    public string TelemetrySummary => Session.GetStatusSummary();

    public string VerdandiSummary => Session.LastVerdandiResultSummary;

    public string VaultPassphraseInput
    {
        get => _vaultPassphraseInput;
        set => SetField(ref _vaultPassphraseInput, value);
    }

    public string PeerEndPointInput
    {
        get => _peerEndPointInput;
        set => SetField(ref _peerEndPointInput, value);
    }

    public string PeerMessageInput
    {
        get => _peerMessageInput;
        set => SetField(ref _peerMessageInput, value);
    }

    public string NoteTitleInput
    {
        get => _noteTitleInput;
        set => SetField(ref _noteTitleInput, value);
    }

    public string NoteBodyInput
    {
        get => _noteBodyInput;
        set => SetField(ref _noteBodyInput, value);
    }

    public ConnectedPeerInfo? SelectedPeer
    {
        get => _selectedPeer;
        set => SetField(ref _selectedPeer, value);
    }

    public bool IsNetworkDrawerOpen
    {
        get => _isNetworkDrawerOpen;
        set => SetField(ref _isNetworkDrawerOpen, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public void Tick(long elapsedMs = 33) => Session.Tick(elapsedMs);

    public void UnlockVault()
    {
        if (Session.TryUnlockVault(VaultPassphraseInput, out var msg))
        {
            StatusMessage = msg;
        }
        else
        {
            StatusMessage = msg;
        }

        RefreshReadouts();
    }

    public void LockVault()
    {
        Session.LockVault();
        StatusMessage = "Vault locked & compositor surfaces zeroized.";
        RefreshReadouts();
    }

    public void RotateLeft() => Session.RotateGallery(-Session.Shell.SceneGraph.State.SlotAngularWidthDeg);

    public void RotateRight() => Session.RotateGallery(Session.Shell.SceneGraph.State.SlotAngularWidthDeg);

    public void SetProfile(DeviceProfile profile)
    {
        Session.SetDeviceProfile(profile);
        StatusMessage = $"Display profile switched to {profile}.";
    }

    public void SetTheme(ThemeTokenSet theme)
    {
        Session.SetTheme(theme);
        StatusMessage = $"Theme switched to {theme.Kind}.";
    }

    public void ToggleStructureOverlay() => Session.ToggleStructureOverlay();

    public void ToggleCompanionSheet(CompanionSheetKind kind) => Session.ToggleCompanionSheet(kind);

    public void FocusPersonaPicker()
    {
        if (Session.FocusPersonaPicker())
        {
            StatusMessage = "Focused Persona Picker.";
            RefreshReadouts();
        }
    }

    public void RunVerdandiApp()
    {
        var (_, summary, _) = Session.CompileAndRunVerdandiApp();
        StatusMessage = $"Verdandi on 4x4 chip: {summary}";
        RefreshReadouts();
    }

    public void SaveDiskState()
    {
        StatusMessage = Session.SaveDiskState()
            ? $"Saved persistent machine disk state to {Session.PersistentDirectory}."
            : "Running in ephemeral RAM mode (launch with --data-dir <path> or --persist to enable disk persistence).";
    }

    public async Task ConnectPeerAsync()
    {
        if (!HermjollOsHostOptions.TryParseEndPoint(PeerEndPointInput, out var ep))
        {
            StatusMessage = $"Invalid peer endpoint \"{PeerEndPointInput}\" (expected host:port, e.g. 127.0.0.1:4319).";
            return;
        }

        StatusMessage = $"Discovering & handshaking PQ FLIP with {ep}...";
        var peer = await Session.ConnectPeerAsync(ep).ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshReadouts();
            if (peer is not null)
            {
                SelectedPeer = Peers.FirstOrDefault(p => p.NodeId == peer.NodeId) ?? peer;
                StatusMessage = $"Connected PQ-FLIP session with {peer.MachineName} @ {peer.EndPointLabel} ({peer.SessionSuite}).";
            }
            else
            {
                StatusMessage = $"No response from {ep} within 5 s (ensure the peer instance is running on that UDP port).";
            }
        });
    }

    public async Task PingSelectedPeerAsync()
    {
        var target = SelectedPeer ?? Peers.FirstOrDefault();
        if (target is null)
        {
            StatusMessage = "No connected peer yet. Launch a 2nd Hermjoll instance or click Connect.";
            return;
        }

        var rtt = await Session.PingPeerAsync(target.NodeId).ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshReadouts();
            StatusMessage = rtt.HasValue
                ? $"Encrypted FLIP Ping to {target.MachineName}: {rtt.Value} ms."
                : $"Ping to {target.MachineName} timed out.";
        });
    }

    public async Task SendPeerMessageAsync()
    {
        var target = SelectedPeer ?? Peers.FirstOrDefault();
        if (target is null)
        {
            StatusMessage = "No connected peer yet. Launch a 2nd Hermjoll instance or click Connect.";
            return;
        }

        if (string.IsNullOrWhiteSpace(PeerMessageInput))
        {
            return;
        }

        var ok = await Session.SendPeerMessageAsync(target.NodeId, PeerMessageInput).ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshReadouts();
            StatusMessage = ok
                ? $"Delivered encrypted FLIP ActorMessage to {target.MachineName}."
                : $"Failed to deliver message to {target.MachineName}.";
        });
    }

    public async Task ShareSignedNoteAsync()
    {
        var target = SelectedPeer ?? Peers.FirstOrDefault();
        if (target is null)
        {
            StatusMessage = "No connected peer yet. Launch a 2nd Hermjoll instance or click Connect.";
            return;
        }

        var title = string.IsNullOrWhiteSpace(NoteTitleInput) ? "Shared Note" : NoteTitleInput;
        var body = string.IsNullOrWhiteSpace(NoteBodyInput) ? "Hello from HermjollOS" : NoteBodyInput;
        var (ok, hash, decision) = await Session.ShareSignedNoteAsync(target.NodeId, title, body).ConfigureAwait(false);
        _uiDispatcher(() =>
        {
            RefreshReadouts();
            StatusMessage = ok
                ? $"Pushed signed HJOB note #{hash.ToString()[..12]} to {target.MachineName} ({decision})."
                : $"Failed to share note to {target.MachineName} ({decision}).";
        });
    }

    public void OnViewportResized(double widthPx, double heightPx)
    {
        if (!double.IsFinite(widthPx) || !double.IsFinite(heightPx) || widthPx <= 0 || heightPx <= 0)
        {
            return;
        }

        var safeW = (int)Math.Clamp(Math.Round(widthPx), 1.0, 16384.0);
        var safeH = (int)Math.Clamp(Math.Round(heightPx), 1.0, 16384.0);
        Session.ResizeViewport(safeW, safeH);
    }

    public void OnViewportMiddleDrag(double deltaX, double deltaY = 0.0)
    {
        var hasX = double.IsFinite(deltaX) && Math.Abs(deltaX) >= 1e-4;
        var hasY = double.IsFinite(deltaY) && Math.Abs(deltaY) >= 1e-4;
        if (!hasX && !hasY)
        {
            return;
        }

        Session.OrbitAndPanGallery(
            hasX ? (float)(-deltaX * 0.10) : 0f,
            hasY ? (float)(deltaY * 0.0034) : 0f);
    }

    public void OnViewportClick(double normX, double normY)
    {
        var hit = Session.HandlePointerClick(normX, normY);
        if (!hit.Hit)
        {
            return;
        }

        if (hit.HudControl == HudControlKind.VaultUnlockCard && !Session.IsVaultUnlocked)
        {
            var mode = Session.Display.ActiveMode;
            var cardW = MathF.Min(360f, mode.Width * 0.6f);
            if (hit.LocalU >= 20f && hit.LocalU <= cardW - 20f && hit.LocalV >= 124f && hit.LocalV <= 158f)
            {
                UnlockVault();
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(Session.LastControlActionSummary))
        {
            StatusMessage = Session.LastControlActionSummary;
            RefreshReadouts();
        }
        else
        {
            StatusMessage = $"Hit {hit.Layer} (target={hit.TargetId}, hud={hit.HudControl}).";
        }
    }

    public bool TryBeginCompartmentDrag(double normX, double normY)
    {
        var started = Session.TryBeginCompartmentDrag(normX, normY);
        if (started && !string.IsNullOrWhiteSpace(Session.LastControlActionSummary))
        {
            StatusMessage = Session.LastControlActionSummary;
            RefreshReadouts();
        }

        return started;
    }

    public void UpdateCompartmentDrag(double normX, double normY)
    {
        if (Session.UpdateCompartmentDrag(normX, normY) && !string.IsNullOrWhiteSpace(Session.LastControlActionSummary))
        {
            StatusMessage = Session.LastControlActionSummary;
        }
    }

    public void CommitCompartmentDrag()
    {
        if (Session.CommitCompartmentDrag() && !string.IsNullOrWhiteSpace(Session.LastControlActionSummary))
        {
            StatusMessage = Session.LastControlActionSummary;
            RefreshReadouts();
        }
    }

    public void CancelCompartmentDrag()
    {
        if (Session.CancelCompartmentDrag() && !string.IsNullOrWhiteSpace(Session.LastControlActionSummary))
        {
            StatusMessage = Session.LastControlActionSummary;
            RefreshReadouts();
        }
    }

    public void OnViewportWheel(double deltaX, double deltaY) => Session.HandlePointerWheel(deltaX, deltaY);

    public void OnViewportKey(ushort hidUsage, KeyAction action, KeyModifiers mods, uint codepoint = 0) =>
        Session.HandleKeyEvent(hidUsage, action, mods, codepoint);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Session.StateChanged -= OnSessionStateChanged;
        Session.Dispose();
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _uiDispatcher(RefreshReadouts);
    }

    private void RefreshReadouts()
    {
        if (_disposed)
        {
            return;
        }

        var selectedId = _selectedPeer?.NodeId;
        var snapshotPeers = Session.SnapshotPeers();
        Peers.Clear();
        foreach (var p in snapshotPeers)
        {
            Peers.Add(p);
        }

        if (selectedId.HasValue)
        {
            SelectedPeer = Peers.FirstOrDefault(p => p.NodeId == selectedId.Value) ?? Peers.FirstOrDefault();
        }
        else if (SelectedPeer is null && Peers.Count > 0)
        {
            SelectedPeer = Peers[0];
        }

        var feed = Session.SnapshotPeerFeed();
        PeerFeed.Clear();
        for (var i = feed.Count - 1; i >= 0; i--)
        {
            PeerFeed.Add(feed[i]);
        }

        OnPropertyChanged(nameof(VaultStatusLabel));
        OnPropertyChanged(nameof(IsVaultLocked));
        OnPropertyChanged(nameof(IsVaultUnlocked));
        OnPropertyChanged(nameof(FramebufferSha256));
        OnPropertyChanged(nameof(TelemetrySummary));
        OnPropertyChanged(nameof(VerdandiSummary));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
