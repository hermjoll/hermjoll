using System.Collections.Immutable;
using System.Text;
using Hermjoll.Network.CacheEngine.Store;
using Laeradr.Peripherals.Bus;
using Laeradr.Simulator.Tile;

namespace Hermjoll.OS.Microkernel.Capabilities;

/// <summary>
/// Capability representation layer in the unified 3-layer HermjollOS capability model.
/// </summary>
public enum OsCapLayer
{
    None = 0,
    Hardware = 1,
    ReadCap = 2,
    Token = 3,
}

/// <summary>
/// Unified 3-layer HermjollOS capability wrapping either:
/// L1 HardwareCap (16-byte handle), L2 ReadCap (68-byte content key), or L3 CapToken (PQ-signed chain).
/// </summary>
public sealed class OsCap
{
    private OsCap(
        OsCapLayer layer,
        OsResourceKind resourceKind,
        string displayLabel,
        CapabilityToken hardwareCap,
        ReadCap readCap,
        CapToken? token)
    {
        Layer = layer;
        ResourceKind = resourceKind;
        DisplayLabel = NormalizeLabel(displayLabel);
        HardwareCap = hardwareCap;
        ReadCap = readCap;
        Token = token;
    }

    public OsCapLayer Layer { get; }

    public OsResourceKind ResourceKind { get; }

    public string DisplayLabel { get; }

    public CapabilityToken HardwareCap { get; }

    public ReadCap ReadCap { get; }

    public CapToken? Token { get; }

    public static OsCap FromHardware(
        CapabilityToken hardwareCap,
        OsResourceKind resourceKind = OsResourceKind.Actor,
        string displayLabel = "")
    {
        return new OsCap(
            OsCapLayer.Hardware,
            resourceKind,
            displayLabel,
            hardwareCap,
            default,
            token: null);
    }

    public static OsCap FromReadCap(ReadCap readCap, string displayLabel = "")
    {
        return new OsCap(
            OsCapLayer.ReadCap,
            OsResourceKind.ReadOnlyObject,
            displayLabel,
            default,
            readCap,
            token: null);
    }

    public static OsCap FromToken(CapToken token, string displayLabel = "")
    {
        ArgumentNullException.ThrowIfNull(token);
        return new OsCap(
            OsCapLayer.Token,
            token.Header.ResourceKind,
            displayLabel,
            default,
            default,
            token);
    }

    /// <summary>
    /// Computes a truthful, zero-secret CapDescriptor directly from this capability's enforced metadata.
    /// </summary>
    public CapDescriptor ToDescriptor(
        bool isRevocable = false,
        ushort extraDelegationDepth = 0,
        ImmutableArray<Caveat> additionalCaveats = default)
    {
        var extra = additionalCaveats.IsDefault ? [] : additionalCaveats;
        switch (Layer)
        {
            case OsCapLayer.Hardware:
                return new CapDescriptor(
                    ResourceKind,
                    HardwareCap.Permissions,
                    ComputeEffectiveNotAfter(ulong.MaxValue, extra),
                    extraDelegationDepth,
                    isRevocable,
                    IsRemote: false,
                    extra,
                    DisplayLabel);

            case OsCapLayer.ReadCap:
                return new CapDescriptor(
                    OsResourceKind.ReadOnlyObject,
                    CapPermissions.Read,
                    ComputeEffectiveNotAfter(ulong.MaxValue, extra),
                    extraDelegationDepth,
                    isRevocable,
                    IsRemote: false,
                    extra,
                    DisplayLabel);

            case OsCapLayer.Token:
                {
                    var tok = Token!;
                    var lastLink = tok.Links[^1];
                    var caveatsBuilder = ImmutableArray.CreateBuilder<Caveat>();
                    for (var i = 0; i < tok.Links.Length; i++)
                    {
                        caveatsBuilder.AddRange(tok.Links[i].Caveats);
                    }

                    caveatsBuilder.AddRange(extra);
                    var allCaveats = caveatsBuilder.ToImmutable();
                    var effectiveNotAfter = ComputeEffectiveNotAfter(lastLink.DelegatedNotAfterTicks, allCaveats);

                    return new CapDescriptor(
                        tok.Header.ResourceKind,
                        lastLink.AttenuatedPerms,
                        effectiveNotAfter,
                        (ushort)(tok.Links.Length + extraDelegationDepth),
                        IsRevocable: true,
                        IsRemote: true,
                        allCaveats,
                        DisplayLabel);
                }

            default:
                throw new InvalidOperationException($"Unsupported OsCapLayer '{Layer}'.");
        }
    }

    internal static ulong ComputeEffectiveNotAfter(ulong baseNotAfter, IReadOnlyList<Caveat> caveats)
    {
        var effective = baseNotAfter;
        for (var i = 0; i < caveats.Count; i++)
        {
            if (caveats[i].Kind == CaveatKind.NotAfter && caveats[i].NotAfterTicks < effective)
            {
                effective = caveats[i].NotAfterTicks;
            }
        }

        return effective;
    }

    internal static string NormalizeLabel(string? label)
    {
        if (string.IsNullOrEmpty(label))
        {
            return string.Empty;
        }

        var utf8 = Encoding.UTF8.GetBytes(label);
        if (utf8.Length <= CapDescriptor.DisplayLabelBytes)
        {
            return label;
        }

        var len = CapDescriptor.DisplayLabelBytes;
        while (len > 0 && (utf8[len] & 0xC0) == 0x80)
        {
            len--;
        }

        return Encoding.UTF8.GetString(utf8, 0, len);
    }
}
