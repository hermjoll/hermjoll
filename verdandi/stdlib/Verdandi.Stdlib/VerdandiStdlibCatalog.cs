using System.Collections.Immutable;
using System.Reflection;
using Laeradr.Isa.Codec;
using Laeradr.Isa.Model;
using Verdandi.Compiler;
using Verdandi.Compiler.Linking;

namespace Verdandi.Stdlib;

/// <summary>
/// Authoritative catalog exposing the native Verdandi (<c>.vrd</c>) systems standard library modules
/// (<c>Std.Bytes</c>, <c>Std.Codec</c>, <c>Std.Collections</c>, <c>Std.Math</c>, <c>Std.Io</c>)
/// and helper entrypoints for compiling and linking multi-module native Verdandi programs.
/// </summary>
public static class VerdandiStdlibCatalog
{
    public const string BytesNamespace = "std/bytes";
    public const string CodecNamespace = "std/codec";
    public const string CollectionsNamespace = "std/collections";
    public const string MathNamespace = "std/math";
    public const string IoNamespace = "std/io";

    private static readonly Lazy<string> LazyBytes = new(() => LoadEmbedded("Verdandi.Stdlib.Sources.std_bytes.vrd"));
    private static readonly Lazy<string> LazyCodec = new(() => LoadEmbedded("Verdandi.Stdlib.Sources.std_codec.vrd"));
    private static readonly Lazy<string> LazyCollections = new(() => LoadEmbedded("Verdandi.Stdlib.Sources.std_collections.vrd"));
    private static readonly Lazy<string> LazyMath = new(() => LoadEmbedded("Verdandi.Stdlib.Sources.std_math.vrd"));
    private static readonly Lazy<string> LazyIo = new(() => LoadEmbedded("Verdandi.Stdlib.Sources.std_io.vrd"));

    public static string BytesSource => LazyBytes.Value;

    public static string CodecSource => LazyCodec.Value;

    public static string CollectionsSource => LazyCollections.Value;

    public static string MathSource => LazyMath.Value;

    public static string IoSource => LazyIo.Value;

    /// <summary>
    /// All four pure Verdandi standard library modules (requiring zero <c>extern lasm</c> privileges).
    /// </summary>
    public static IReadOnlyList<VerdandiSourceModule> PureModules =>
    [
        new VerdandiSourceModule(BytesNamespace, BytesSource, "std_bytes.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(CodecNamespace, CodecSource, "std_codec.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(CollectionsNamespace, CollectionsSource, "std_collections.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
        new VerdandiSourceModule(MathNamespace, MathSource, "std_math.vrd", AllowExternLasm: false, LbcBundleKind.VerdandiService),
    ];

    /// <summary>
    /// Complete standard library including <c>Std.Io</c> (which declares restricted <c>extern lasm</c> TCB trampolines).
    /// </summary>
    public static IReadOnlyList<VerdandiSourceModule> AllModules =>
    [
        .. PureModules,
        new VerdandiSourceModule(IoNamespace, IoSource, "std_io.vrd", AllowExternLasm: true, LbcBundleKind.VerdandiService),
    ];

    /// <summary>
    /// Compiles all 5 native Verdandi stdlib modules into validated per-module <c>.lbc</c> containers.
    /// </summary>
    public static VerdandiProjectCompileResult CompileAllModules(CompilerOptions? options = null) =>
        VerdandiCompiler.CompileProject(AllModules, options, entryNamespace: CodecNamespace, linkSingleContainer: false);

    /// <summary>
    /// Compiles a user Verdandi module alongside the native stdlib modules (optionally linking into a single container).
    /// </summary>
    public static VerdandiProjectCompileResult CompileWithStdlib(
        string userSource,
        string userNamespace = "main",
        CompilerOptions? options = null,
        bool includeIo = false,
        bool linkSingleContainer = true,
        IReadOnlyList<LbcAssetBlob>? assets = null)
    {
        ArgumentNullException.ThrowIfNull(userSource);
        ArgumentNullException.ThrowIfNull(userNamespace);

        var modules = new List<VerdandiSourceModule>(includeIo ? AllModules : PureModules)
        {
            new(userNamespace, userSource, $"{userNamespace}.vrd", AllowExternLasm: false, LbcBundleKind.App),
        };

        return VerdandiCompiler.CompileProject(
            modules,
            options,
            entryNamespace: userNamespace,
            linkSingleContainer: linkSingleContainer,
            assets: assets);
    }

    /// <summary>
    /// Assembles a minimal link-time TCB stub <see cref="LaeradrContainer"/> exporting the
    /// <c>@tcb_*</c> template names referenced by <c>Std.Io</c> so full linking can be verified
    /// prior to the bare-metal <c>os-native/tcb/</c> bundle in <c>R7-04</c>.
    /// </summary>
    public static LaeradrContainer BuildTcbIntrinsicStubContainer()
    {
        static NetTemplate MakeStub(string name, NodeDescriptor returnNode)
        {
            var raw = new NetTemplate(
                Name: name,
                ContentHash: ContentHash.Zero,
                RootPortCount: 2,
                Seam: new SeamMetadata(2, 2, 2, PlacementHint.None),
                Nodes: [NodeDescriptor.Era(), returnNode],
                Wires:
                [
                    new Wire(PortRef.Root(0), PortRef.Node(0, PortSlot.Principal)),
                    new Wire(PortRef.Node(1, PortSlot.Principal), PortRef.Root(1)),
                ],
                ActivePairs: []);
            return raw with { ContentHash = LbcCodec.ComputeTemplateHash(raw) };
        }

        var templates = ImmutableArray.Create(
            MakeStub("@tcb_io_send", NodeDescriptor.Num64U64(0)),
            MakeStub("@tcb_buf_load_u8", NodeDescriptor.ImmU8(0)),
            MakeStub("@tcb_buf_store_u8", NodeDescriptor.Num64U64(0)),
            MakeStub("@tcb_buf_load_u32", NodeDescriptor.ImmU32(0)),
            MakeStub("@tcb_buf_store_u32", NodeDescriptor.Num64U64(0)),
            MakeStub("@tcb_buf_load_u64", NodeDescriptor.Num64U64(0)),
            MakeStub("@tcb_buf_store_u64", NodeDescriptor.Num64U64(0)),
            MakeStub("@tcb_cap_attenuate", NodeDescriptor.Num64U64(0)));

        return new LaeradrContainer(
            FormatVersion: LbcFormat.CurrentVersion,
            FeatureFlags: 0,
            Imports: [],
            Templates: templates,
            ConstantChunks: [],
            EntryTemplateIndex: 0);
    }

    private static string LoadEmbedded(string resourceName)
    {
        var assembly = typeof(VerdandiStdlibCatalog).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded Verdandi stdlib resource '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
