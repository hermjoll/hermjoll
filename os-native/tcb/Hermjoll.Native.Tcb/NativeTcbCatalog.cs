using System.Reflection;
using Laeradr.Isa.Asm;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Laeradr.Isa.Validator;

namespace Hermjoll.Native.Tcb;

/// <summary>
/// Standardized HermjollOS microkernel error codes (SPEC-HERMJOLLOS-MICROKERNEL-ABI Section 5).
/// </summary>
public static class NativeKernelErrorCodes
{
    public const ushort BootVerificationFailed = 0x8240;
    public const ushort QuotaExceeded = 0x8241;
    public const ushort InvalidBudget = 0x8242;
    public const ushort CompartmentNotFound = 0x8243;
    public const ushort CompartmentFrozen = 0x8244;
    public const ushort MailboxFull = 0x8245;
    public const ushort InvalidCodeBundle = 0x8246;
    public const ushort RestartLimitExceeded = 0x8247;
}

/// <summary>
/// Loads, assembles, and validates the minimal Tier-0 bare-metal <c>.lasm</c> TCB (<c>tcb_core.lasm</c>).
/// </summary>
public static class NativeTcbCatalog
{
    public const string TcbModuleName = "tcb/core";

    public static readonly IReadOnlyList<string> RequiredExportedSymbols =
    [
        "tcb_boot",
        "tcb_io_send",
        "tcb_buf_load_u8",
        "tcb_buf_store_u8",
        "tcb_buf_load_u32",
        "tcb_buf_store_u32",
        "tcb_buf_load_u64",
        "tcb_buf_store_u64",
        "tcb_cap_attenuate",
        "tcb_extmem_copy",
        "tcb_extmem_fill_zero",
        "tcb_spawn_actor",
        "tcb_revoke_generation",
        "tcb_freeze_resume_region",
        "tcb_hot_swap",
    ];

    private static readonly Lazy<string> LazyLasmSource = new(LoadEmbeddedLasm);
    private static readonly Lazy<AssembledTcbBundle> LazyBundle = new(AssembleAndValidateCore);

    public static string TcbLasmSource => LazyLasmSource.Value;

    public static AssembledTcbBundle CoreBundle => LazyBundle.Value;

    public static AssembledTcbBundle AssembleAndValidate(string lasmSource)
    {
        ArgumentNullException.ThrowIfNull(lasmSource);
        var asm = LasmAssembler.Assemble(lasmSource);
        if (!asm.IsSuccess || asm.Value is null)
        {
            var summary = string.Join("; ", asm.Diagnostics.Select(static d => $"{d.Code} (L{d.Line}): {d.Message}"));
            throw new InvalidOperationException($"Failed to assemble tcb_core.lasm: {summary}");
        }

        var container = asm.Value;
        // Core TCB must contain zero unauthenticated CAP literal nodes (all root CAPs are injected by Boot ROM).
        var val = IsaValidator.Validate(
            container,
            new ValidationOptions(VerifyContentHashes: true, AllowPrivilegedCapConstruction: false));
        if (!val.IsSuccess)
        {
            var summary = string.Join("; ", val.Diagnostics.Select(static d => $"{d.Code} (T{d.TemplateIndex}): {d.Message}"));
            throw new InvalidOperationException($"Failed IsaValidator on tcb_core.lasm: {summary}");
        }

        var encoded = LbcCodec.Encode(container);
        if (!encoded.IsSuccess || encoded.Value is null)
        {
            var summary = string.Join("; ", encoded.Diagnostics.Select(static d => $"{d.Code}: {d.Message}"));
            throw new InvalidOperationException($"Failed to encode tcb_core.lasm to .lbc: {summary}");
        }

        var hash = LbcCodec.ComputeContainerHash(encoded.Value);
        return new AssembledTcbBundle(container, encoded.Value, hash);
    }

    private static AssembledTcbBundle AssembleAndValidateCore() => AssembleAndValidate(TcbLasmSource);

    private static string LoadEmbeddedLasm()
    {
        var assembly = typeof(NativeTcbCatalog).GetTypeInfo().Assembly;
        const string resourceName = "Hermjoll.Native.Tcb.Sources.tcb_core.lasm";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded TCB assembly resource '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// Validated Tier-0 bare-metal <c>.lasm</c> TCB container and canonical <c>.lbc</c> bytes.
/// </summary>
public sealed record AssembledTcbBundle(
    LaeradrContainer Container,
    ReadOnlyMemory<byte> LbcBytes,
    ContentHash ContentHash)
{
    public uint FindTemplateIndex(string templateName)
    {
        ArgumentNullException.ThrowIfNull(templateName);
        var normalized = templateName.Length > 0 && templateName[0] == '@' ? templateName[1..] : templateName;
        for (var i = 0; i < Container.Templates.Length; i++)
        {
            if (string.Equals(Container.Templates[i].Name, normalized, StringComparison.Ordinal))
            {
                return (uint)i;
            }
        }

        throw new InvalidOperationException($"TCB template '@{normalized}' not found.");
    }
}
