using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Laeradr.Isa.Model;
using Verdandi.Frontend;
using Verdandi.Frontend.Linearity;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Compiler.Linearize;

public readonly record struct ExternalTemplateRef(
    ContentHash ModuleHash,
    uint MemberIndex,
    string Alias);

public sealed class ExternalModuleRegistry
{
    private readonly Dictionary<string, ExternalTemplateRef> _byKey = new(StringComparer.Ordinal);

    public void Register(string namespaceName, string symbolName, ContentHash moduleHash, uint memberIndex, string? alias = null)
    {
        ArgumentNullException.ThrowIfNull(namespaceName);
        ArgumentNullException.ThrowIfNull(symbolName);
        var key = MakeKey(namespaceName, symbolName);
        _byKey[key] = new ExternalTemplateRef(moduleHash, memberIndex, alias ?? $"{namespaceName}.{symbolName}");
    }

    public void RegisterExternLasm(string targetName, ContentHash moduleHash, uint memberIndex)
    {
        ArgumentNullException.ThrowIfNull(targetName);
        _byKey[targetName] = new ExternalTemplateRef(moduleHash, memberIndex, targetName);
    }

    public bool TryGet(string namespaceName, string symbolName, out ExternalTemplateRef target) =>
        _byKey.TryGetValue(MakeKey(namespaceName, symbolName), out target);

    public bool TryGetExternLasm(string targetName, out ExternalTemplateRef target) =>
        _byKey.TryGetValue(targetName, out target);

    private static string MakeKey(string namespaceName, string symbolName) => $"{namespaceName}::{symbolName}";
}

/// <summary>
/// Immutable cross-project symbol and declaration index built once in O(total declarations)
/// and shared across all per-module <see cref="VerdandiLinearizer"/> runs in <see cref="VerdandiCompiler.CompileProject"/>.
/// </summary>
public sealed class ProjectSymbolIndex
{
    internal IReadOnlyDictionary<string, TypeSymbol> TypesByShortName { get; }

    internal IReadOnlyDictionary<string, (string NamespaceName, StructDecl Decl)> StructDeclsByQualifiedName { get; }

    internal IReadOnlyDictionary<string, (string NamespaceName, SingletonDecl Decl)> SingletonDeclsByQualifiedName { get; }

    internal IReadOnlyDictionary<string, (string NamespaceName, FuncDecl Decl)> FuncDeclsByQualifiedName { get; }

    private ProjectSymbolIndex(
        Dictionary<string, TypeSymbol> typesByShortName,
        Dictionary<string, (string NamespaceName, StructDecl Decl)> structDeclsByQualifiedName,
        Dictionary<string, (string NamespaceName, SingletonDecl Decl)> singletonDeclsByQualifiedName,
        Dictionary<string, (string NamespaceName, FuncDecl Decl)> funcDeclsByQualifiedName)
    {
        TypesByShortName = typesByShortName;
        StructDeclsByQualifiedName = structDeclsByQualifiedName;
        SingletonDeclsByQualifiedName = singletonDeclsByQualifiedName;
        FuncDeclsByQualifiedName = funcDeclsByQualifiedName;
    }

    public static ProjectSymbolIndex Build(CompilationResult frontend)
    {
        ArgumentNullException.ThrowIfNull(frontend);
        var typesByShortName = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
        if (frontend.Resolved is not null)
        {
            foreach (var ns in frontend.Resolved.Namespaces.Values)
            {
                foreach (var kv in ns.Types)
                {
                    typesByShortName.TryAdd(kv.Key, kv.Value);
                }
            }
        }

        var structs = new Dictionary<string, (string, StructDecl)>(StringComparer.Ordinal);
        var singletons = new Dictionary<string, (string, SingletonDecl)>(StringComparer.Ordinal);
        var funcs = new Dictionary<string, (string, FuncDecl)>(StringComparer.Ordinal);
        var allUnits = frontend.AllUnits ?? [frontend.Ast];

        foreach (var u in allUnits)
        {
            foreach (var decl in u.Declarations)
            {
                switch (decl)
                {
                    case StructDecl s:
                        structs[$"{u.NamespaceName}.{s.Name}"] = (u.NamespaceName, s);
                        break;
                    case SingletonDecl sg:
                        singletons[$"{u.NamespaceName}.{sg.Name}"] = (u.NamespaceName, sg);
                        break;
                    case FuncDecl fn:
                        funcs[$"{u.NamespaceName}.{fn.Name}"] = (u.NamespaceName, fn);
                        break;
                }
            }
        }

        return new ProjectSymbolIndex(typesByShortName, structs, singletons, funcs);
    }
}

/// <summary>
/// Lowers a type-checked and linearity-checked Verdandi <see cref="CompilationResult"/>
/// into a strictly linear <see cref="LinearNetGraph"/> of Laeradr net templates and 64-byte chunks.
/// </summary>
public sealed partial class VerdandiLinearizer
{
    private readonly CompilationResult _frontend;
    private readonly CompilationUnit _targetUnit;
    private readonly ExternalModuleRegistry? _externalModules;
    private readonly ResolveResult? _resolved;
    private readonly TypeCheckResult? _typed;
    private readonly IReadOnlyDictionary<string, TypeSymbol> _typesByQualifiedName;
    private readonly IReadOnlyDictionary<string, TypeSymbol> _typesByShortName;

    private readonly List<LinearTemplate?> _templates = [];
    private readonly Dictionary<string, int> _templateIndexByName = new(StringComparer.Ordinal);
    private readonly List<ImportEntry> _imports = [];
    private readonly Dictionary<(ContentHash Hash, uint MemberIndex, string? Alias), uint> _importIndexByKey = [];
    private readonly List<ConstantChunk> _chunks = [];
    private readonly Dictionary<ContentHash, uint> _chunkIndexByHash = [];

    private readonly Dictionary<string, uint> _typeTagIds = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> _typeTagKeyById = [];
    private readonly Dictionary<string, uint> _singletonTagIds = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> _singletonTagKeyById = [];
    private readonly Dictionary<string, ushort> _effectErrorCodes = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ActorName, string MethodName), uint> _actorMethodIndices = [];
    private readonly Dictionary<string, FuncDecl> _funcDeclsByName = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, (string NamespaceName, FuncDecl Decl)> _funcDeclsByQualifiedName;
    private readonly Dictionary<string, FuncDecl> _externLasmByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _handledTemplateIndexByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _monomorphizedTemplates = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, (string NamespaceName, StructDecl Decl)> _structDeclsByQualifiedName;
    private readonly IReadOnlyDictionary<string, (string NamespaceName, SingletonDecl Decl)> _singletonDeclsByQualifiedName;

    private ushort _nextUserErrorCode = ErrCodes.UserBase;
    private ushort _nextDupLabel = 1;
    private int _nextChildTemplateId;

    private VerdandiLinearizer(
        CompilationResult frontend,
        CompilationUnit? targetUnit,
        ExternalModuleRegistry? externalModules,
        ProjectSymbolIndex? sharedIndex)
    {
        _frontend = frontend;
        _targetUnit = targetUnit ?? frontend.Ast;
        _externalModules = externalModules;
        _resolved = frontend.Resolved;
        _typed = frontend.TypeChecked;
        _typesByQualifiedName = _resolved?.TypesByQualifiedName
            ?? new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);

        var index = sharedIndex ?? ProjectSymbolIndex.Build(frontend);
        _typesByShortName = index.TypesByShortName;
        _structDeclsByQualifiedName = index.StructDeclsByQualifiedName;
        _singletonDeclsByQualifiedName = index.SingletonDeclsByQualifiedName;
        _funcDeclsByQualifiedName = index.FuncDeclsByQualifiedName;

        _singletonTagIds["None"] = 0;
        _singletonTagKeyById[0] = "None";
        _effectErrorCodes["Overflow.Throw"] = ErrCodes.Overflow;
        _effectErrorCodes["DivByZero.Throw"] = ErrCodes.DivByZero;
        _effectErrorCodes["ContractViolation.Throw"] = ErrCodes.ContractViolation;
        _effectErrorCodes["Revoked.Throw"] = ErrCodes.Revoked;
    }

    public static LinearNetGraph Linearize(
        CompilationResult frontend,
        CompilationUnit? targetUnit = null,
        ExternalModuleRegistry? externalModules = null,
        ProjectSymbolIndex? sharedIndex = null)
    {
        ArgumentNullException.ThrowIfNull(frontend);
        var linearizer = new VerdandiLinearizer(frontend, targetUnit, externalModules, sharedIndex);
        return linearizer.Run();
    }

    private LinearNetGraph Run()
    {
        var unitsToLower = _externalModules is null && _frontend.AllUnits is { Count: > 1 }
            ? _frontend.AllUnits
            : [_targetUnit];

        // Index only the current target unit's local functions in O(|unit|) (cross-unit symbols come from shared ProjectSymbolIndex).
        foreach (var decl in _targetUnit.Declarations)
        {
            if (decl is FuncDecl fn)
            {
                _funcDeclsByName[fn.Name] = fn;
                if (fn.ExternLasmTarget is not null)
                {
                    _externLasmByName[fn.Name] = fn;
                }
            }
        }

        // Pass 1: Assign deterministic type tags, singleton tags, effect codes, and reserve template indices.
        foreach (var unit in unitsToLower)
        {
            var isEntryUnit = string.Equals(unit.NamespaceName, _targetUnit.NamespaceName, StringComparison.Ordinal);
            foreach (var decl in unit.Declarations)
            {
                switch (decl)
                {
                    case StructDecl s:
                        GetOrCreateTypeTag($"{unit.NamespaceName}.{s.Name}");
                        if (!HasTypeWhereParams(s.WhereParams))
                        {
                            ReserveMethods(s.Name, s.Methods, LinearTemplateRole.Method);
                            foreach (var impl in s.ImplementsBlocks)
                            {
                                ReserveMethods(s.Name, impl.Methods, LinearTemplateRole.Method);
                            }
                        }

                        break;

                    case SingletonDecl sg:
                        GetOrCreateSingletonTag($"{unit.NamespaceName}.{sg.Name}");
                        GetOrCreateTypeTag($"{unit.NamespaceName}.{sg.Name}");
                        ReserveMethods(sg.Name, sg.Methods, LinearTemplateRole.Method);
                        foreach (var impl in sg.ImplementsBlocks)
                        {
                            ReserveMethods(sg.Name, impl.Methods, LinearTemplateRole.Method);
                        }

                        break;

                    case EffectDecl eff:
                        foreach (var op in eff.Operations)
                        {
                            GetOrCreateEffectErrorCode(eff.Name, op.Name);
                        }

                        break;

                    case ActorDecl act:
                        GetOrCreateTypeTag($"{unit.NamespaceName}.{act.Name}");
                        ReserveTemplate(MakeActorMailboxName(act.Name));
                        ReserveMethods(act.Name, act.Methods, LinearTemplateRole.ActorMethod);
                        for (var mi = 0; mi < act.Methods.Count; mi++)
                        {
                            _actorMethodIndices[(act.Name, act.Methods[mi].Name)] = (uint)mi;
                        }

                        break;

                    case FuncDecl fn:
                        if (fn.ExternLasmTarget is not null)
                        {
                            RegisterExternLasmImport(fn.ExternLasmTarget);
                            break;
                        }

                        if (isEntryUnit)
                        {
                            _funcDeclsByName[fn.Name] = fn;
                        }

                        if (!HasTypeWhereParams(fn.WhereParams))
                        {
                            ReserveTemplate(MakeFunctionTemplateName(unit.NamespaceName, fn.Name, isEntryUnit));
                        }

                        break;
                }
            }
        }

        // Pass 2: Lower every top-level non-generic function, method, and actor.
        foreach (var unit in unitsToLower)
        {
            var isEntryUnit = string.Equals(unit.NamespaceName, _targetUnit.NamespaceName, StringComparison.Ordinal);
            foreach (var decl in unit.Declarations)
            {
                switch (decl)
                {
                    case StructDecl s:
                        if (!HasTypeWhereParams(s.WhereParams))
                        {
                            LowerTypeMethods(unit.NamespaceName, s.Name, s.Annotations, s.Methods, LinearTemplateRole.Method);
                            foreach (var impl in s.ImplementsBlocks)
                            {
                                LowerTypeMethods(unit.NamespaceName, s.Name, s.Annotations, impl.Methods, LinearTemplateRole.Method);
                            }
                        }

                        break;

                    case SingletonDecl sg:
                        LowerTypeMethods(unit.NamespaceName, sg.Name, sg.Annotations, sg.Methods, LinearTemplateRole.Method);
                        foreach (var impl in sg.ImplementsBlocks)
                        {
                            LowerTypeMethods(unit.NamespaceName, sg.Name, sg.Annotations, impl.Methods, LinearTemplateRole.Method);
                        }

                        break;

                    case ActorDecl act:
                        LowerActor(unit.NamespaceName, act);
                        break;

                    case FuncDecl fn:
                        if (fn.ExternLasmTarget is not null || HasTypeWhereParams(fn.WhereParams))
                        {
                            break;
                        }

                        var fnTplName = MakeFunctionTemplateName(unit.NamespaceName, fn.Name, isEntryUnit);
                        LowerFunction(
                            templateIndex: _templateIndexByName[fnTplName],
                            templateName: fnTplName,
                            role: LinearTemplateRole.Function,
                            ownerTypeName: null,
                            ownerAnnotations: [],
                            fn: fn,
                            currentNamespaceName: unit.NamespaceName);
                        break;
                }
            }
        }

        var finalized = ImmutableArray.CreateBuilder<LinearTemplate>(_templates.Count);
        for (var i = 0; i < _templates.Count; i++)
        {
            finalized.Add(_templates[i]!);
        }

        uint? entryIndex = null;
        if (_templateIndexByName.TryGetValue("Main", out var mainIdx))
        {
            entryIndex = (uint)mainIdx;
        }
        else if (finalized.Count > 0)
        {
            entryIndex = 0;
        }

        return new LinearNetGraph(
            finalized.MoveToImmutable(),
            [.. _chunks],
            entryIndex,
            _templateIndexByName,
            [.. _imports]);
    }

    private void ReserveMethods(string ownerName, IReadOnlyList<FuncDecl> methods, LinearTemplateRole _)
    {
        foreach (var m in methods)
        {
            if (m.Body is not null)
            {
                ReserveTemplate(MakeMethodName(ownerName, m.Name));
            }
        }
    }

    private int ReserveTemplate(string name)
    {
        if (_templateIndexByName.TryGetValue(name, out var existing))
        {
            return existing;
        }

        var idx = _templates.Count;
        _templates.Add(null);
        _templateIndexByName[name] = idx;
        return idx;
    }

    private void LowerTypeMethods(
        string namespaceName,
        string ownerName,
        IReadOnlyList<Annotation> ownerAnnotations,
        IReadOnlyList<FuncDecl> methods,
        LinearTemplateRole role)
    {
        foreach (var m in methods)
        {
            if (m.Body is null)
            {
                continue;
            }

            var name = MakeMethodName(ownerName, m.Name);
            LowerFunction(
                templateIndex: _templateIndexByName[name],
                templateName: name,
                role: role,
                ownerTypeName: ownerName,
                ownerAnnotations: ownerAnnotations,
                fn: m,
                currentNamespaceName: namespaceName);
        }
    }

    private void LowerActor(string namespaceName, ActorDecl act)
    {
        var hint = ExtractPlacementHint(act.Annotations);
        var mailboxName = MakeActorMailboxName(act.Name);
        var mailboxIdx = _templateIndexByName[mailboxName];

        // Lower actor methods first so their template indices are populated.
        LowerTypeMethods(namespaceName, act.Name, act.Annotations, act.Methods, LinearTemplateRole.ActorMethod);

        // Emit the actor mailbox template using a hardware MERGE node (hard seam).
        // root.0 = CON(incomingMsgA, incomingMsgB), root.1 = merged dispatch output.
        var builder = new LinearTemplateBuilder(
            mailboxName,
            LinearTemplateRole.ActorMailbox,
            rootPortCount: 2,
            placementHint: hint,
            parentTemplateIndex: -1);

        var merge = builder.AddNode(NodeDescriptor.Merge());
        var incoming = builder.UnpackTuple(PortRef.Root(0), 2);
        builder.AddWire(PortRef.Node(merge, PortSlot.Principal), incoming[0]);
        builder.AddWire(PortRef.Node(merge, PortSlot.Aux0), incoming[1]);

        var mergedStream = PortRef.Node(merge, PortSlot.Aux1);
        if (act.Methods.Count == 0)
        {
            builder.AddWire(mergedStream, PortRef.Root(1));
        }
        else if (act.Methods.Count == 1)
        {
            var onlyMethodIdx = (uint)_templateIndexByName[MakeMethodName(act.Name, act.Methods[0].Name)];
            var parts = builder.UnpackTuple(mergedStream, 2);
            builder.Erase(parts[0]);
            var result = builder.EmitRefCall(onlyMethodIdx, parts[1]);
            builder.AddWire(result, PortRef.Root(1));
        }
        else
        {
            // Dispatch merged message `(denseMethodIdx, payload)` across ALL actor methods (0..Count-1).
            var currentTplIdx = EmitActorFallbackDispatch(
                mailboxIdx,
                mailboxName,
                (uint)_templateIndexByName[MakeMethodName(act.Name, act.Methods[^1].Name)]);

            for (var mi = act.Methods.Count - 2; mi >= 0; mi--)
            {
                var targetMethodIdx = (uint)_templateIndexByName[MakeMethodName(act.Name, act.Methods[mi].Name)];
                currentTplIdx = EmitActorMethodSwitchTemplate(
                    mailboxIdx,
                    mailboxName,
                    (uint)mi,
                    targetMethodIdx,
                    currentTplIdx);
            }

            var result = builder.EmitRefCall((uint)currentTplIdx, mergedStream);
            builder.AddWire(result, PortRef.Root(1));
        }

        _templates[mailboxIdx] = builder.Build();
    }

    private int EmitActorFallbackDispatch(int parentIdx, string parentName, uint targetMethodIdx)
    {
        var name = AllocateChildTemplateName(parentName, "dispatch_last");
        var idx = ReserveTemplate(name);
        var b = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, parentIdx);
        var parts = b.UnpackTuple(PortRef.Root(0), 2);
        b.Erase(parts[0]);
        var res = b.EmitRefCall(targetMethodIdx, parts[1]);
        b.AddWire(res, PortRef.Root(1));
        _templates[idx] = b.Build();
        return idx;
    }

    private int EmitActorMethodSwitchTemplate(
        int parentIdx,
        string parentName,
        uint denseMethodIndex,
        uint targetMethodIdx,
        int nextDispatchIdx)
    {
        var name = AllocateChildTemplateName(parentName, string.Create(CultureInfo.InvariantCulture, $"dispatch_{denseMethodIndex}"));
        var idx = ReserveTemplate(name);
        var b = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, parentIdx);

        // root.0 = (methodIdx, payload)
        var parts = b.UnpackTuple(PortRef.Root(0), 2);
        var dupTag = b.AddNode(NodeDescriptor.Dup(AllocateDupLabel()));
        b.AddWire(parts[0], PortRef.Node(dupTag, PortSlot.Principal));

        var expected = b.EmitLeaf(NodeDescriptor.ImmU32(denseMethodIndex));
        var isMatch = b.EmitBinaryOp(NodeDescriptor.OpCmp(CmpOp.Eq), PortRef.Node(dupTag, PortSlot.Aux0), expected);

        // Matched arm unpacks (unusedTag, payload) -> calls targetMethodIdx(payload).
        var matchName = AllocateChildTemplateName(parentName, string.Create(CultureInfo.InvariantCulture, $"arm_{denseMethodIndex}"));
        var matchIdx = ReserveTemplate(matchName);
        var mb = new LinearTemplateBuilder(matchName, LinearTemplateRole.Branch, 2, PlacementHint.None, idx);
        var mParts = mb.UnpackTuple(PortRef.Root(0), 2);
        mb.Erase(mParts[0]);
        var mRes = mb.EmitRefCall(targetMethodIdx, mParts[1]);
        mb.AddWire(mRes, PortRef.Root(1));
        _templates[matchIdx] = mb.Build();

        var env = b.PackTuple([PortRef.Node(dupTag, PortSlot.Aux1), parts[1]]);
        var outPort = b.EmitSwitchApply(
            isMatch,
            b.EmitRefClosure((uint)nextDispatchIdx),
            b.EmitRefClosure((uint)matchIdx),
            env);
        b.AddWire(outPort, PortRef.Root(1));
        _templates[idx] = b.Build();
        return idx;
    }

    private bool TryGetOrEmitHandledFunction(string fnName, out int templateIndex)
    {
        if (_handledTemplateIndexByName.TryGetValue(fnName, out templateIndex))
        {
            return true;
        }

        if (!_funcDeclsByName.TryGetValue(fnName, out var fn) || fn.Effects.Count == 0 || fn.Body is null)
        {
            templateIndex = -1;
            return false;
        }

        var handledName = $"{SanitizeName(fn.Name)}__handled";
        templateIndex = ReserveTemplate(handledName);
        _handledTemplateIndexByName[fnName] = templateIndex;
        LowerFunction(
            templateIndex: templateIndex,
            templateName: handledName,
            role: LinearTemplateRole.Handler,
            ownerTypeName: null,
            ownerAnnotations: [],
            fn: fn,
            isInsideHandle: true);
        return true;
    }

    private void LowerFunction(
        int templateIndex,
        string templateName,
        LinearTemplateRole role,
        string? ownerTypeName,
        IReadOnlyList<Annotation> ownerAnnotations,
        FuncDecl fn,
        bool isInsideHandle = false,
        string? currentNamespaceName = null,
        IReadOnlyDictionary<string, VerdandiType>? typeParamBindings = null)
    {
        var hint = ExtractPlacementHint(fn.Annotations);
        if (hint == PlacementHint.None)
        {
            hint = ExtractPlacementHint(ownerAnnotations);
        }

        var builder = new LinearTemplateBuilder(
            templateName,
            role,
            rootPortCount: 2,
            placementHint: hint,
            parentTemplateIndex: -1);

        // Determine parameter list and return-threaded parameters (`mut func` self, read-only `func` on linear type, and `borrow!` params).
        var paramEntries = new List<(string Name, VerdandiType Type, bool IsReturnThreaded)>(fn.Parameters.Count + 1);
        var returnThreadedParams = new List<string>();
        if (ownerTypeName is not null)
        {
            var ownerType = LookupNominalType(ownerTypeName);
            var returnThreadSelf = fn.Receiver == ReceiverMode.Mutable
                || (fn.Receiver == ReceiverMode.ReadOnly && IsLinearType(ownerType));
            paramEntries.Add(("self", ownerType, returnThreadSelf));
            if (returnThreadSelf)
            {
                returnThreadedParams.Add("self");
            }
        }

        foreach (var p in fn.Parameters)
        {
            var pType = ResolveTypeExprFallback(p.Type);
            if (typeParamBindings is not null && typeParamBindings.Count > 0)
            {
                pType = SubstituteTypeParams(pType, typeParamBindings);
            }

            var isBorrowMut = p.Type is BorrowTypeExpr { IsMutable: true };
            paramEntries.Add((p.Name, pType, isBorrowMut));
            if (isBorrowMut)
            {
                returnThreadedParams.Add(p.Name);
            }
        }

        var expectedReturnType = ResolveFunctionReturnType(ownerTypeName, fn);
        if (typeParamBindings is not null && typeParamBindings.Count > 0)
        {
            expectedReturnType = SubstituteTypeParams(expectedReturnType, typeParamBindings);
        }

        var ctx = new FunctionLoweringContext(
            this,
            builder,
            templateIndex,
            templateName,
            ownerTypeName,
            fn,
            returnThreadedParams,
            expectedReturnType,
            isInsideHandle: isInsideHandle,
            statusEnvelopeBindings: null,
            currentNamespaceName: currentNamespaceName ?? _targetUnit.NamespaceName,
            typeParamBindings: typeParamBindings);

        // Unpack root.0 into parameter bindings.
        var paramPorts = builder.UnpackTuple(PortRef.Root(0), paramEntries.Count);
        for (var i = 0; i < paramEntries.Count; i++)
        {
            var (name, type, _) = paramEntries[i];
            ctx.Bind(name, paramPorts[i], type, IsLinearType(type));
        }

        // Lower `needs` precondition clauses: on violation, emit ERR(ContractViolation).
        PortRef? preconditionGuard = null;
        foreach (var needsExpr in fn.NeedsClauses)
        {
            var condPort = ctx.LowerExpr(needsExpr);
            preconditionGuard = preconditionGuard is null
                ? condPort
                : builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), preconditionGuard.Value, condPort);
        }

        // Lower function body (which packs return-threaded parameters uniformly on every return path!).
        PortRef finalOut;
        if (fn.Body is not null)
        {
            var blockRes = ctx.LowerBlockStatements(fn.Body, runNormalDefersOnExit: true);
            finalOut = blockRes.AlreadyPackedWithReturnThreads
                ? blockRes.Value
                : ctx.PackReturnWithThreaded(blockRes.Value);
        }
        else
        {
            finalOut = ctx.PackReturnWithThreaded(builder.EmitLeaf(NodeDescriptor.ImmSingleton(0)));
        }

        // Close any remaining unused Free bindings with ERA.
        ctx.CloseAllScopes();

        // If preconditions exist, wrap finalOut in a SWI that emits ERR(ContractViolation) when false.
        if (preconditionGuard is PortRef guardPort)
        {
            var errTplIdx = CreateErrorTemplate(templateIndex, templateName, "needs_fail", ErrCodes.ContractViolation);
            var passTplIdx = CreateIdentityTemplate(templateIndex, templateName, "needs_ok");
            finalOut = builder.EmitSwitchApply(
                guardPort,
                builder.EmitRefClosure((uint)errTplIdx),
                builder.EmitRefClosure((uint)passTplIdx),
                finalOut);
        }

        builder.AddWire(finalOut, PortRef.Root(1));
        _templates[templateIndex] = builder.Build();
    }

    private VerdandiType ResolveFunctionReturnType(string? ownerTypeName, FuncDecl fn)
    {
        if (ownerTypeName is not null)
        {
            var sym = LookupTypeSymbol(ownerTypeName);
            if (sym is not null && sym.Methods.TryGetValue(fn.Name, out var ms))
            {
                return ms.ReturnType;
            }
        }
        else if (_resolved is not null
            && _resolved.Namespaces.TryGetValue(_frontend.Ast.NamespaceName, out var ns)
            && ns.Functions.TryGetValue(fn.Name, out var fs))
        {
            return fs.ReturnType;
        }

        return ResolveTypeExprFallback(fn.ReturnType);
    }

    private uint GetVariantTagId(VerdandiType type)
    {
        var unwrapped = type switch
        {
            MutType m => m.Inner,
            BorrowType b => b.Inner,
            _ => type,
        };

        return unwrapped switch
        {
            PrimitiveType p => GetOrCreateTypeTag(p.Name),
            NoneType => GetOrCreateTypeTag("None"),
            NominalType n => GetOrCreateTypeTag(n.QualifiedName),
            _ => GetOrCreateTypeTag(unwrapped.CanonicalKey),
        };
    }

    private static string ExtractShortName(string qualifiedName)
    {
        var dot = qualifiedName.AsSpan().LastIndexOf('.');
        return dot >= 0 ? qualifiedName[(dot + 1)..] : qualifiedName;
    }

    private int CreateErrorTemplate(int parentIdx, string parentName, string suffix, ushort errCode)
    {
        var name = AllocateChildTemplateName(parentName, suffix);
        var idx = ReserveTemplate(name);
        var b = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, parentIdx);
        b.Erase(PortRef.Root(0));
        var err = b.EmitLeaf(NodeDescriptor.Err(errCode));
        b.AddWire(err, PortRef.Root(1));
        _templates[idx] = b.Build();
        return idx;
    }

    private int CreateIdentityTemplate(int parentIdx, string parentName, string suffix)
    {
        var name = AllocateChildTemplateName(parentName, suffix);
        var idx = ReserveTemplate(name);
        var b = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, parentIdx);
        b.AddWire(PortRef.Root(0), PortRef.Root(1));
        _templates[idx] = b.Build();
        return idx;
    }

    private string AllocateChildTemplateName(string parentName, string suffix)
    {
        var id = _nextChildTemplateId++;
        return string.Create(CultureInfo.InvariantCulture, $"{parentName}__{suffix}_{id}");
    }

    private ushort AllocateDupLabel()
    {
        var label = _nextDupLabel;
        _nextDupLabel = _nextDupLabel == ushort.MaxValue ? (ushort)1 : (ushort)(_nextDupLabel + 1);
        return label;
    }

    private uint GetOrCreateStringChunk(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        var rawLen = 4 + utf8.Length;
        var alignedLen = ((rawLen + ConstantChunk.AlignmentBytes - 1) / ConstantChunk.AlignmentBytes) * ConstantChunk.AlignmentBytes;
        var buffer = new byte[alignedLen];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), utf8.Length);
        utf8.CopyTo(buffer.AsSpan(4));

        var hash = ContentHash.ComputeSha256(buffer);
        if (_chunkIndexByHash.TryGetValue(hash, out var existing))
        {
            return existing;
        }

        var idx = checked((uint)_chunks.Count);
        var chunkName = string.Create(CultureInfo.InvariantCulture, $"c{idx}");
        _chunks.Add(new ConstantChunk(hash, buffer, chunkName));
        _chunkIndexByHash[hash] = idx;
        return idx;
    }

    private string CanonicalizeTagKey(string typeName)
    {
        if (_typesByQualifiedName.TryGetValue(typeName, out var exactSym))
        {
            return exactSym.QualifiedName;
        }

        if (_typesByShortName.TryGetValue(typeName, out var shortSym))
        {
            return shortSym.QualifiedName;
        }

        return typeName;
    }

    private static uint ComputeDeterministicTagId(string domainPrefix, string canonicalKey, Dictionary<uint, string> keyById)
    {
        var input = Encoding.UTF8.GetBytes($"{domainPrefix}:{canonicalKey}");
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(input, digest);
        var raw = BinaryPrimitives.ReadUInt32LittleEndian(digest) & 0x7FFF_FFFFu;
        var id = raw == 0u ? 1u : raw;

        while (keyById.TryGetValue(id, out var existingKey) && !string.Equals(existingKey, canonicalKey, StringComparison.Ordinal))
        {
            id = id == 0x7FFF_FFFFu ? 1u : id + 1u;
        }

        keyById[id] = canonicalKey;
        return id;
    }

    private uint GetOrCreateTypeTag(string typeName)
    {
        var canonical = CanonicalizeTagKey(typeName);
        if (_typeTagIds.TryGetValue(canonical, out var existing))
        {
            return existing;
        }

        var id = ComputeDeterministicTagId("verdandi:type", canonical, _typeTagKeyById);
        _typeTagIds[canonical] = id;
        return id;
    }

    private uint GetOrCreateSingletonTag(string singletonName)
    {
        if (string.Equals(singletonName, "None", StringComparison.Ordinal))
        {
            return 0u;
        }

        var canonical = CanonicalizeTagKey(singletonName);
        if (_singletonTagIds.TryGetValue(canonical, out var existing))
        {
            return existing;
        }

        var id = ComputeDeterministicTagId("verdandi:singleton", canonical, _singletonTagKeyById);
        _singletonTagIds[canonical] = id;
        return id;
    }

    private ushort GetOrCreateEffectErrorCode(string effectName, string opName)
    {
        var key = $"{effectName}.{opName}";
        if (_effectErrorCodes.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var code = _nextUserErrorCode;
        _nextUserErrorCode = _nextUserErrorCode == ushort.MaxValue ? ErrCodes.UserBase : (ushort)(_nextUserErrorCode + 1);
        _effectErrorCodes[key] = code;
        return code;
    }

    private bool IsLinearType(VerdandiType type) =>
        LinearityChecker.ComputeUniverse(type, _typesByQualifiedName) != TypeUniverse.Free;

    private VerdandiType GetExprType(Expr expr)
    {
        if (_typed is not null && _typed.ExpressionTypes.TryGetValue(expr, out var t))
        {
            return t;
        }

        return AnyType.Instance;
    }

    private NominalType LookupNominalType(string typeName)
    {
        if (_typesByShortName.TryGetValue(typeName, out var sym))
        {
            var kind = sym.Kind switch
            {
                SymbolKind.Singleton => NominalKind.Singleton,
                SymbolKind.Interface => NominalKind.Interface,
                SymbolKind.Effect => NominalKind.Effect,
                SymbolKind.Actor => NominalKind.Actor,
                _ => NominalKind.Struct,
            };
            return new NominalType(sym.QualifiedName, kind, sym.IsLinear);
        }

        return new NominalType(typeName, NominalKind.Struct, false);
    }

    private VerdandiType ResolveTypeExprFallback(TypeExpr? typeExpr)
    {
        if (typeExpr is null)
        {
            return AnyType.Instance;
        }

        return typeExpr switch
        {
            NamedTypeExpr n when n.Path.Count > 0 && PrimitiveType.TryFromName(n.Path[^1], out var prim) && prim is not null => prim,
            NamedTypeExpr n when n.Path.Count > 0 && n.Path[^1] == "None" => NoneType.Instance,
            NamedTypeExpr n when n.Path.Count > 0 && n.Path[^1] == "Never" => NeverType.Instance,
            NamedTypeExpr n when n.Path.Count > 0 && n.Path[^1] == "Any" => AnyType.Instance,
            NamedTypeExpr n when n.Path.Count > 0 => ResolveNamedTypeFallback(n.Path[^1]),
            MutTypeExpr m => new MutType(ResolveTypeExprFallback(m.Inner)),
            BorrowTypeExpr b => new BorrowType(ResolveTypeExprFallback(b.Inner), b.IsMutable),
            TupleTypeExpr t => new TupleType([.. t.Elements.Select(ResolveTypeExprFallback)]),
            UnionTypeExpr u => new UnionType([.. u.Members.Select(ResolveTypeExprFallback)]),
            IntersectionTypeExpr i => new IntersectionType([.. i.Members.Select(ResolveTypeExprFallback)]),
            _ => AnyType.Instance,
        };
    }

    private VerdandiType ResolveNamedTypeFallback(string name)
    {
        var sym = LookupTypeSymbol(name);
        if (sym is { Kind: SymbolKind.TypeAlias, ExpandedAliasType: not null })
        {
            return sym.ExpandedAliasType;
        }

        return LookupNominalType(name);
    }

    private TypeSymbol? LookupTypeSymbol(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName))
        {
            return null;
        }

        if (_typesByShortName.TryGetValue(typeName, out var sym))
        {
            return sym;
        }

        if (_typesByQualifiedName.TryGetValue(typeName, out sym))
        {
            return sym;
        }

        var dot = typeName.AsSpan().LastIndexOf('.');
        if (dot >= 0 && _typesByShortName.TryGetValue(typeName[(dot + 1)..], out sym))
        {
            return sym;
        }

        return null;
    }

    private static PlacementHint ExtractPlacementHint(IReadOnlyList<Annotation> annotations)
    {
        foreach (var ann in annotations)
        {
            var hint = ann.Name switch
            {
                "together" => PlacementHint.Together,
                "spread" => PlacementHint.Spread,
                "pin" => PlacementHint.Pin,
                "frozen" => PlacementHint.Frozen,
                _ => PlacementHint.None,
            };

            if (hint != PlacementHint.None)
            {
                return hint;
            }
        }

        return PlacementHint.None;
    }

    private static string SanitizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }

        return sb.Length > 0 ? sb.ToString() : "unnamed";
    }

    private static string MakeMethodName(string owner, string method) =>
        $"{SanitizeName(owner)}__{SanitizeName(method)}";

    private static string MakeActorMailboxName(string actorName) =>
        $"{SanitizeName(actorName)}__mailbox";

    private sealed class VarBinding
    {
        public VarBinding(string name, PortRef port, VerdandiType type, bool isLinear)
        {
            Name = name;
            Port = port;
            Type = type;
            IsLinear = isLinear;
        }

        public string Name { get; }

        public PortRef Port { get; set; }

        public VerdandiType Type { get; }

        public bool IsLinear { get; }

        public bool IsConsumed { get; set; }
    }

    private sealed class LexicalScope
    {
        public LexicalScope(ushort dupLabel)
        {
            DupLabel = dupLabel;
        }

        public ushort DupLabel { get; }

        public List<VarBinding> Bindings { get; } = [];

        public Dictionary<string, VarBinding> ByName { get; } = new(StringComparer.Ordinal);

        public List<DeferStmt> Defers { get; } = [];
    }

    private enum BlockExitKind
    {
        Fallthrough = 0,
        Return = 1,
        Abort = 2,
    }

    private readonly record struct BlockLoweringResult(
        BlockExitKind Kind,
        PortRef Value,
        bool AlreadyPackedWithReturnThreads,
        bool IsStatusEnvelope = false,
        bool IsHandleEnvelope = false);

    private sealed partial class FunctionLoweringContext
    {
        private readonly VerdandiLinearizer _owner;
        private readonly LinearTemplateBuilder _builder;
        private readonly int _templateIndex;
        private readonly string _templateName;
        private readonly string? _ownerTypeName;
        private readonly FuncDecl? _funcDecl;
        private readonly IReadOnlyList<string> _returnThreadedParams;
        private readonly VerdandiType _expectedReturnType;
        private readonly bool _isInsideHandle;
        private readonly List<VarBinding>? _statusEnvelopeBindings;
        private readonly string _currentNamespaceName;
        private readonly IReadOnlyDictionary<string, VerdandiType>? _typeParamBindings;
        private readonly List<LexicalScope> _scopes = [];

        public FunctionLoweringContext(
            VerdandiLinearizer owner,
            LinearTemplateBuilder builder,
            int templateIndex,
            string templateName,
            string? ownerTypeName,
            FuncDecl? funcDecl,
            IReadOnlyList<string> returnThreadedParams,
            VerdandiType expectedReturnType,
            bool isInsideHandle,
            List<VarBinding>? statusEnvelopeBindings = null,
            string? currentNamespaceName = null,
            IReadOnlyDictionary<string, VerdandiType>? typeParamBindings = null)
        {
            _owner = owner;
            _builder = builder;
            _templateIndex = templateIndex;
            _templateName = templateName;
            _ownerTypeName = ownerTypeName;
            _funcDecl = funcDecl;
            _returnThreadedParams = returnThreadedParams;
            _expectedReturnType = expectedReturnType;
            _isInsideHandle = isInsideHandle;
            _statusEnvelopeBindings = statusEnvelopeBindings;
            _currentNamespaceName = currentNamespaceName ?? owner._targetUnit.NamespaceName;
            _typeParamBindings = typeParamBindings;
            PushScope();
        }

        public PortRef PackReturnWithThreaded(PortRef resultPort)
        {
            if (_returnThreadedParams.Count == 0)
            {
                return resultPort;
            }

            var ports = new List<PortRef>(1 + _returnThreadedParams.Count) { resultPort };
            foreach (var name in _returnThreadedParams)
            {
                if (TryConsumeForReturnThread(name, out var updatedPort))
                {
                    ports.Add(updatedPort);
                }
                else
                {
                    ports.Add(_builder.EmitLeaf(NodeDescriptor.ImmSingleton(0)));
                }
            }

            return _builder.PackTuple(ports);
        }

        private PortRef WrapUnionValueIfNeeded(PortRef valuePort, VerdandiType sourceType, VerdandiType targetType)
        {
            var unwrappedTarget = UnwrapMutBorrow(targetType);
            var unwrappedSource = UnwrapMutBorrow(sourceType);

            if (unwrappedTarget is UnionType)
            {
                if (unwrappedSource is UnionType or AnyType or NeverType)
                {
                    return valuePort;
                }

                var tagId = _owner.GetVariantTagId(unwrappedSource);
                return _builder.PackTuple([_builder.EmitLeaf(NodeDescriptor.ImmU32(tagId)), valuePort]);
            }

            // Existential interface coercion: wrap concrete struct/singleton as `(typeTagId, receiverPayload)`.
            if (unwrappedTarget is NominalType { Kind: NominalKind.Interface })
            {
                if (unwrappedSource is NominalType { Kind: NominalKind.Interface } or AnyType or NeverType or TypeVarType)
                {
                    return valuePort;
                }

                var tagId = _owner.GetVariantTagId(unwrappedSource);
                return _builder.PackTuple([_builder.EmitLeaf(NodeDescriptor.ImmU32(tagId)), valuePort]);
            }

            return valuePort;
        }

        private LexicalScope CurrentScope => _scopes[^1];

        public void PushScope() => _scopes.Add(new LexicalScope(_owner.AllocateDupLabel()));

        public void PopScope(bool runNormalDefers)
        {
            var scope = _scopes[^1];
            if (runNormalDefers)
            {
                RunDefersInScope(scope, includeErrDefers: false);
            }

            foreach (var binding in scope.Bindings)
            {
                if (!binding.IsConsumed)
                {
                    _builder.Erase(binding.Port);
                    binding.IsConsumed = true;
                }
            }

            _scopes.RemoveAt(_scopes.Count - 1);
        }

        public void CloseAllScopes()
        {
            while (_scopes.Count > 0)
            {
                PopScope(runNormalDefers: false);
            }
        }

        public void Bind(string name, PortRef port, VerdandiType type, bool isLinear)
        {
            var scope = CurrentScope;
            if (scope.ByName.TryGetValue(name, out var existing))
            {
                if (!existing.IsConsumed)
                {
                    _builder.Erase(existing.Port);
                }

                existing.Port = port;
                existing.IsConsumed = false;
                return;
            }

            var binding = new VarBinding(name, port, type, isLinear);
            scope.Bindings.Add(binding);
            scope.ByName[name] = binding;
        }

        public bool TryConsumeForReturnThread(string name, out PortRef port)
        {
            var binding = LookupBinding(name);
            if (binding is not null && !binding.IsConsumed)
            {
                binding.IsConsumed = true;
                port = binding.Port;
                return true;
            }

            port = default;
            return false;
        }

        public BlockLoweringResult LowerBlockStatements(IReadOnlyList<Stmt> statements, bool runNormalDefersOnExit)
        {
            PortRef? returned = null;

            for (var i = 0; i < statements.Count; i++)
            {
                var stmt = statements[i];
                switch (stmt)
                {
                    case LetStmt letStmt:
                        {
                            if (_isInsideHandle
                                && letStmt.Initializer is CallExpr { Callee: IdentExpr letCallIdent } letCall
                                && _owner.TryGetOrEmitHandledFunction(letCallIdent.Name, out var handledLetIdx))
                            {
                                var envEnvelope = LowerDirectFunctionCall(letCallIdent.Name, (uint)handledLetIdx, letCall.Arguments);
                                var initType = letStmt.TypeAnnotation is not null
                                    ? _owner.ResolveTypeExprFallback(letStmt.TypeAnnotation)
                                    : _owner.GetExprType(letStmt.Initializer);
                                var handledExit = LowerHandledLetContinuation(
                                    envEnvelope,
                                    letStmt.Pattern,
                                    initType,
                                    statements,
                                    i,
                                    runNormalDefersOnExit);
                                if (returned is PortRef prevLet)
                                {
                                    _builder.Erase(prevLet);
                                }

                                return handledExit;
                            }

                            var initPort = LowerExpr(letStmt.Initializer);
                            var exprType = _owner.GetExprType(letStmt.Initializer);
                            var initType2 = letStmt.TypeAnnotation is not null
                                ? _owner.ResolveTypeExprFallback(letStmt.TypeAnnotation)
                                : exprType;
                            initPort = WrapUnionValueIfNeeded(initPort, exprType, initType2);
                            BindPattern(letStmt.Pattern, initPort, initType2);
                            break;
                        }

                    case AssignStmt assignStmt:
                        {
                            var valPort = LowerExpr(assignStmt.Value);
                            var valType = _owner.GetExprType(assignStmt.Value);
                            if (assignStmt.Target is IdentExpr assignId && LookupBinding(assignId.Name) is VarBinding targetBinding)
                            {
                                valPort = WrapUnionValueIfNeeded(valPort, valType, targetBinding.Type);
                            }

                            LowerAssignment(assignStmt.Target, valPort);
                            break;
                        }

                    case RetStmt retStmt:
                        {
                            var valPort = retStmt.Value is not null
                                ? WrapUnionValueIfNeeded(LowerExpr(retStmt.Value), _owner.GetExprType(retStmt.Value), _expectedReturnType)
                                : _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
                            if (runNormalDefersOnExit)
                            {
                                RunAllDefers(includeErrDefers: false);
                            }

                            if (_isInsideHandle)
                            {
                                valPort = _builder.PackTuple([_builder.EmitLeaf(NodeDescriptor.ImmU32(0)), valPort]);
                            }

                            if (returned is PortRef prev)
                            {
                                _builder.Erase(prev);
                            }

                            return new BlockLoweringResult(BlockExitKind.Return, valPort, AlreadyPackedWithReturnThreads: false);
                        }

                    case ExprStmt exprStmt:
                        {
                            if (_isInsideHandle && i == statements.Count - 1 && returned is null && _funcDecl is null)
                            {
                                if (exprStmt.Expression is CallExpr { Callee: IdentExpr callIdent } handledCall
                                    && _owner.TryGetOrEmitHandledFunction(callIdent.Name, out var handledFnIdx))
                                {
                                    var handledResult = LowerDirectFunctionCall(callIdent.Name, (uint)handledFnIdx, handledCall.Arguments);
                                    if (runNormalDefersOnExit)
                                    {
                                        RunAllDefers(includeErrDefers: false);
                                    }

                                    return new BlockLoweringResult(
                                        BlockExitKind.Fallthrough,
                                        handledResult,
                                        AlreadyPackedWithReturnThreads: false,
                                        IsHandleEnvelope: true);
                                }

                                if (exprStmt.Expression is BinaryExpr { Op: BinaryOp.Divide or BinaryOp.Modulo } divExpr
                                    && _owner.GetExprType(divExpr.Left) is not PrimitiveType { IsFloat: true })
                                {
                                    var guardedDiv = LowerHandledCheckedDivOrRem(divExpr);
                                    if (runNormalDefersOnExit)
                                    {
                                        RunAllDefers(includeErrDefers: false);
                                    }

                                    return new BlockLoweringResult(
                                        BlockExitKind.Fallthrough,
                                        guardedDiv,
                                        AlreadyPackedWithReturnThreads: false,
                                        IsHandleEnvelope: true);
                                }
                            }

                            var exprPort = LowerExpr(exprStmt.Expression);
                            if (exprStmt.Expression is PerformExpr)
                            {
                                if (returned is PortRef prev)
                                {
                                    _builder.Erase(prev);
                                }

                                return new BlockLoweringResult(BlockExitKind.Abort, exprPort, AlreadyPackedWithReturnThreads: false);
                            }

                            // If this is the final expression in a handler/block without `ret`, keep it if needed; otherwise erase.
                            if (i == statements.Count - 1 && returned is null && _funcDecl is null)
                            {
                                returned = exprPort;
                            }
                            else
                            {
                                _builder.Erase(exprPort);
                            }

                            break;
                        }

                    case DeferStmt deferStmt:
                        CurrentScope.Defers.Add(deferStmt);
                        break;

                    case IfStmt ifStmt:
                        {
                            var branchExit = LowerIfStmt(ifStmt, statements, i, runNormalDefersOnExit);
                            if (branchExit is BlockLoweringResult r)
                            {
                                if (returned is PortRef prev)
                                {
                                    _builder.Erase(prev);
                                }

                                return r;
                            }

                            break;
                        }

                    case MatchStmt matchStmt:
                        {
                            var matchExit = LowerMatchStmt(matchStmt, statements, i, runNormalDefersOnExit);
                            if (matchExit is BlockLoweringResult r)
                            {
                                if (returned is PortRef prev)
                                {
                                    _builder.Erase(prev);
                                }

                                return r;
                            }

                            break;
                        }

                    case ForStmt forStmt:
                        {
                            var forExit = LowerForStmt(forStmt, statements, i, runNormalDefersOnExit);
                            if (forExit is BlockLoweringResult r)
                            {
                                if (returned is PortRef prev)
                                {
                                    _builder.Erase(prev);
                                }

                                return r;
                            }

                            break;
                        }

                    case WhileStmt whileStmt:
                        {
                            var whileExit = LowerWhileStmt(whileStmt, statements, i, runNormalDefersOnExit);
                            if (whileExit is BlockLoweringResult r)
                            {
                                if (returned is PortRef prev)
                                {
                                    _builder.Erase(prev);
                                }

                                return r;
                            }

                            break;
                        }

                    case BorrowStmt borrowStmt:
                        LowerBorrowStmt(borrowStmt);
                        break;

                    case LocalTypeAliasStmt:
                        break;
                }
            }

            if (runNormalDefersOnExit)
            {
                RunAllDefers(includeErrDefers: false);
            }

            return new BlockLoweringResult(
                BlockExitKind.Fallthrough,
                returned ?? _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0)),
                AlreadyPackedWithReturnThreads: false);
        }

        private void RunAllDefers(bool includeErrDefers)
        {
            for (var s = _scopes.Count - 1; s >= 0; s--)
            {
                RunDefersInScope(_scopes[s], includeErrDefers);
            }
        }

        private void RunDefersInScope(LexicalScope scope, bool includeErrDefers)
        {
            for (var i = scope.Defers.Count - 1; i >= 0; i--)
            {
                var defer = scope.Defers[i];
                if (defer.IsErrDefer && !includeErrDefers)
                {
                    continue;
                }

                var deferRes = LowerBlockStatements(defer.Body, runNormalDefersOnExit: false);
                _builder.Erase(deferRes.Value);
            }

            scope.Defers.Clear();
        }

        private List<DeferStmt> SnapshotActiveDefers()
        {
            var result = new List<DeferStmt>();
            for (var s = 0; s < _scopes.Count; s++)
            {
                result.AddRange(_scopes[s].Defers);
            }

            return result;
        }

        private void ClearActiveDefers()
        {
            for (var s = 0; s < _scopes.Count; s++)
            {
                _scopes[s].Defers.Clear();
            }
        }

        private static bool BlockContainsReturnOrPerform(IReadOnlyList<Stmt> stmts)
        {
            for (var i = 0; i < stmts.Count; i++)
            {
                switch (stmts[i])
                {
                    case RetStmt:
                        return true;
                    case ExprStmt { Expression: PerformExpr }:
                        return true;
                    case IfStmt ifs:
                        if (BlockContainsReturnOrPerform(ifs.ThenBranch)
                            || ifs.ElsifBranches.Any(static b => BlockContainsReturnOrPerform(b.Body))
                            || (ifs.ElseBranch is not null && BlockContainsReturnOrPerform(ifs.ElseBranch)))
                        {
                            return true;
                        }

                        break;
                    case MatchStmt ms:
                        if (ms.Cases.Any(static c => BlockContainsReturnOrPerform(c.Body)))
                        {
                            return true;
                        }

                        break;
                    case ForStmt fs:
                        if (BlockContainsReturnOrPerform(fs.Body))
                        {
                            return true;
                        }

                        break;
                    case WhileStmt ws:
                        if (BlockContainsReturnOrPerform(ws.Body))
                        {
                            return true;
                        }

                        break;
                    case BorrowStmt bs:
                        if (BlockContainsReturnOrPerform(bs.Body))
                        {
                            return true;
                        }

                        break;
                }
            }

            return false;
        }

        private void BindPattern(Pattern pattern, PortRef port, VerdandiType type)
        {
            switch (pattern)
            {
                case IdentPattern id:
                    Bind(id.Name, port, type, _owner.IsLinearType(type));
                    break;

                case TypedPattern tp:
                    {
                        var resolved = _owner.ResolveTypeExprFallback(tp.Type);
                        Bind(tp.Name, port, resolved, _owner.IsLinearType(resolved));
                        break;
                    }

                case TuplePattern tup:
                    {
                        var unpacked = _builder.UnpackTuple(port, tup.Elements.Count);
                        var elemTypes = type is TupleType tt ? tt.Elements : null;
                        for (var i = 0; i < tup.Elements.Count; i++)
                        {
                            var elemType = elemTypes is not null && i < elemTypes.Count
                                ? elemTypes[i]
                                : AnyType.Instance;
                            BindPattern(tup.Elements[i], unpacked[i], elemType);
                        }

                        break;
                    }

                case WildcardPattern:
                case TypeOnlyPattern:
                default:
                    _builder.Erase(port);
                    break;
            }
        }

        private void LowerAssignment(Expr target, PortRef valuePort)
        {
            if (target is IdentExpr id)
            {
                var binding = LookupBinding(id.Name);
                if (binding is not null)
                {
                    if (!binding.IsConsumed)
                    {
                        _builder.Erase(binding.Port);
                    }

                    binding.Port = valuePort;
                    binding.IsConsumed = false;
                    return;
                }

                // Field assignment on implicit `self` inside a `mut func` (e.g., `n = n + delta`, `total = total + amount`).
                if (_ownerTypeName is not null && TryUpdateSelfField(id.Name, valuePort))
                {
                    return;
                }
            }

            if (target is MemberAccessExpr or IndexExpr)
            {
                if (TryLowerNestedAssignment(target, valuePort))
                {
                    return;
                }
            }

            _builder.Erase(valuePort);
        }

        private bool TryUpdateSelfField(string fieldName, PortRef newValue)
        {
            var selfBinding = LookupBinding("self");
            if (selfBinding is null || selfBinding.IsConsumed)
            {
                return false;
            }

            var ownerSym = _owner.LookupTypeSymbol(_ownerTypeName);
            return ownerSym is not null && TryUpdateStructField(selfBinding, ownerSym, fieldName, newValue);
        }

        private bool TryUpdateStructField(VarBinding binding, TypeSymbol sym, string fieldName, PortRef newValue)
        {
            if (!sym.Fields.ContainsKey(fieldName))
            {
                return false;
            }

            var fieldNames = sym.Fields.Keys.ToList();
            var fieldIdx = fieldNames.IndexOf(fieldName);
            var tagNode = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(sym.QualifiedName)));
            _builder.AddWire(binding.Port, PortRef.Node(tagNode, PortSlot.Principal));
            var fieldPorts = _builder.UnpackTuple(PortRef.Node(tagNode, PortSlot.Aux0), fieldNames.Count);
            _builder.Erase(fieldPorts[fieldIdx]);
            fieldPorts[fieldIdx] = newValue;

            var repacked = _builder.PackTuple(fieldPorts);
            var outTag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(sym.QualifiedName)));
            _builder.AddWire(PortRef.Node(outTag, PortSlot.Aux0), repacked);
            binding.Port = PortRef.Node(outTag, PortSlot.Principal);
            return true;
        }

        /// <summary>
        /// Dispatches a `(status, value, env)` continuation envelope returned from a non-exhaustive
        /// branch or loop containing early `ret` or `perform`:
        /// - When nested inside an enclosing status-envelope context (`_statusEnvelopeBindings != null`),
        ///   threads `(status, value, outerEnv)` through remaining statements without flattening.
        /// - At the outermost function level, `status == 0` runs remaining statements + normal defers,
        ///   `status == 1` (Return) runs normal defers only (no `errdefer`), and `status == 2` (Abort)
        ///   runs both `defer` and `errdefer`.
        /// </summary>
        private BlockLoweringResult LowerStatusContinuation(
            PortRef statusEnvelopePort,
            List<VarBinding> liveBindings,
            IReadOnlyList<Stmt> parentStatements,
            int currentStmtIndex,
            bool runNormalDefersOnExit)
        {
            var envParts = _builder.UnpackTuple(statusEnvelopePort, 3);
            var statusPort = envParts[0];
            var valuePort = envParts[1];
            var liveEnvPort = envParts[2];

            var activeDefers = SnapshotActiveDefers();
            ClearActiveDefers();

            var remainingStmts = currentStmtIndex + 1 < parentStatements.Count
                ? parentStatements.Skip(currentStmtIndex + 1).ToList()
                : [];

            var dupStatus = _builder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            _builder.AddWire(statusPort, PortRef.Node(dupStatus, PortSlot.Principal));

            var isNestedEnvelope = _statusEnvelopeBindings is not null;

            // 1. Fallthrough template (status == 0): erase status+dummy value, run remaining statements.
            var contName = _owner.AllocateChildTemplateName(_templateName, "cont");
            var contIdx = _owner.ReserveTemplate(contName);
            var contB = new LinearTemplateBuilder(contName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var contCtx = CreateChildContext(contB, contIdx, contName, _isInsideHandle, _statusEnvelopeBindings);

            var contInput = contB.UnpackTuple(PortRef.Root(0), 3);
            contB.Erase(contInput[0]); // status == 0
            contB.Erase(contInput[1]); // unused dummy value
            var contEnvPorts = contB.UnpackTuple(contInput[2], liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                contCtx.Bind(liveBindings[i].Name, contEnvPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            foreach (var d in activeDefers)
            {
                contCtx.CurrentScope.Defers.Add(d);
            }

            var contRes = contCtx.LowerBlockStatements(remainingStmts, runNormalDefersOnExit);
            PortRef contOut;
            if (isNestedEnvelope)
            {
                if (contRes.IsStatusEnvelope)
                {
                    contOut = contRes.Value;
                }
                else
                {
                    var outEnv = contCtx.CollectLiveOutputs(_statusEnvelopeBindings!);
                    contOut = contB.PackTuple([
                        contB.EmitLeaf(NodeDescriptor.ImmI32((int)contRes.Kind)),
                        contRes.Value,
                        outEnv,
                    ]);
                }
            }
            else
            {
                contOut = contRes.AlreadyPackedWithReturnThreads
                    ? contRes.Value
                    : contCtx.PackReturnWithThreaded(contRes.Value);
            }

            contCtx.CloseAllScopes();
            contB.AddWire(contOut, PortRef.Root(1));
            _owner._templates[contIdx] = contB.Build();

            // 2. Early-exit dispatcher (status != 0): distinguishes Return (1, defer only) vs Abort (2, defer + errdefer).
            var retExitIdx = EmitEarlyExitLeafTemplate("early_ret", liveBindings, activeDefers, includeErrDefers: false, isNestedEnvelope);
            var abortExitIdx = EmitEarlyExitLeafTemplate("early_abort", liveBindings, activeDefers, includeErrDefers: true, isNestedEnvelope);

            var exitName = _owner.AllocateChildTemplateName(_templateName, "early_exit");
            var exitIdx = _owner.ReserveTemplate(exitName);
            var exitB = new LinearTemplateBuilder(exitName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var exitIn = exitB.UnpackTuple(PortRef.Root(0), 3);

            var dupExitStatus = exitB.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            exitB.AddWire(exitIn[0], PortRef.Node(dupExitStatus, PortSlot.Principal));

            var isAbort = exitB.EmitBinaryOp(
                NodeDescriptor.OpCmp(CmpOp.Eq),
                PortRef.Node(dupExitStatus, PortSlot.Aux0),
                exitB.EmitLeaf(NodeDescriptor.ImmI32((int)BlockExitKind.Abort)));

            var exitSwitched = exitB.EmitSwitchApply(
                isAbort,
                exitB.EmitRefClosure((uint)retExitIdx),
                exitB.EmitRefClosure((uint)abortExitIdx),
                exitB.PackTuple([PortRef.Node(dupExitStatus, PortSlot.Aux1), exitIn[1], exitIn[2]]));
            exitB.AddWire(exitSwitched, PortRef.Root(1));
            _owner._templates[exitIdx] = exitB.Build();

            var switched = _builder.EmitSwitchApply(
                PortRef.Node(dupStatus, PortSlot.Aux0),
                _builder.EmitRefClosure((uint)contIdx),
                _builder.EmitRefClosure((uint)exitIdx),
                _builder.PackTuple([PortRef.Node(dupStatus, PortSlot.Aux1), valuePort, liveEnvPort]));

            return isNestedEnvelope
                ? new BlockLoweringResult(BlockExitKind.Fallthrough, switched, AlreadyPackedWithReturnThreads: false, IsStatusEnvelope: true)
                : new BlockLoweringResult(BlockExitKind.Return, switched, AlreadyPackedWithReturnThreads: true);
        }

        private int EmitEarlyExitLeafTemplate(
            string suffix,
            List<VarBinding> liveBindings,
            List<DeferStmt> activeDefers,
            bool includeErrDefers,
            bool isNestedEnvelope)
        {
            var name = _owner.AllocateChildTemplateName(_templateName, suffix);
            var idx = _owner.ReserveTemplate(name);
            var b = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var ctx = CreateChildContext(b, idx, name, _isInsideHandle, _statusEnvelopeBindings);

            var input = b.UnpackTuple(PortRef.Root(0), 3);
            var statusPort = input[0];
            var valPort = input[1];
            var envPorts = b.UnpackTuple(input[2], liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                ctx.Bind(liveBindings[i].Name, envPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            foreach (var d in activeDefers)
            {
                ctx.CurrentScope.Defers.Add(d);
            }

            ctx.RunAllDefers(includeErrDefers);
            PortRef outPort;
            if (isNestedEnvelope)
            {
                var outEnv = ctx.CollectLiveOutputs(_statusEnvelopeBindings!);
                outPort = b.PackTuple([statusPort, valPort, outEnv]);
            }
            else
            {
                b.Erase(statusPort);
                outPort = ctx.PackReturnWithThreaded(valPort);
            }

            ctx.CloseAllScopes();
            b.AddWire(outPort, PortRef.Root(1));
            _owner._templates[idx] = b.Build();
            return idx;
        }

        private BlockLoweringResult? LowerIfStmt(
            IfStmt ifStmt,
            IReadOnlyList<Stmt> parentStatements,
            int currentStmtIndex,
            bool runNormalDefersOnExit)
        {
            var alwaysReturns = _statusEnvelopeBindings is null
                && BlockEndsWithReturn(ifStmt.ThenBranch)
                && ifStmt.ElsifBranches.All(static b => BlockEndsWithReturn(b.Body))
                && ifStmt.ElseBranch is not null
                && BlockEndsWithReturn(ifStmt.ElseBranch);

            var hasEarlyExit = !alwaysReturns
                && (BlockContainsReturnOrPerform(ifStmt.ThenBranch)
                    || ifStmt.ElsifBranches.Any(static b => BlockContainsReturnOrPerform(b.Body))
                    || (ifStmt.ElseBranch is not null && BlockContainsReturnOrPerform(ifStmt.ElseBranch)));

            var condPort = LowerExpr(ifStmt.Condition);
            var (liveBindings, envIn) = CaptureLiveEnvironment();

            var thenTplIdx = LowerBranchTemplate(
                "if_then",
                ifStmt.ThenBranch,
                liveBindings,
                returnsDirectly: alwaysReturns,
                emitStatusEnvelope: hasEarlyExit);

            int elseTplIdx;
            if (ifStmt.ElsifBranches.Count > 0)
            {
                var nestedIf = new IfStmt(
                    ifStmt.ElsifBranches[0].Condition,
                    ifStmt.ElsifBranches[0].Body,
                    ifStmt.ElsifBranches.Skip(1).ToList(),
                    ifStmt.ElseBranch,
                    ifStmt.ElsifBranches[0].Span);
                elseTplIdx = LowerBranchTemplate(
                    "if_elsif",
                    [nestedIf],
                    liveBindings,
                    returnsDirectly: alwaysReturns,
                    emitStatusEnvelope: hasEarlyExit);
            }
            else if (ifStmt.ElseBranch is not null)
            {
                elseTplIdx = LowerBranchTemplate(
                    "if_else",
                    ifStmt.ElseBranch,
                    liveBindings,
                    returnsDirectly: alwaysReturns,
                    emitStatusEnvelope: hasEarlyExit);
            }
            else
            {
                elseTplIdx = LowerBranchTemplate(
                    "if_empty",
                    [],
                    liveBindings,
                    returnsDirectly: false,
                    emitStatusEnvelope: hasEarlyExit);
            }

            var outPort = _builder.EmitSwitchApply(
                condPort,
                _builder.EmitRefClosure((uint)elseTplIdx),
                _builder.EmitRefClosure((uint)thenTplIdx),
                envIn);

            if (alwaysReturns)
            {
                return new BlockLoweringResult(BlockExitKind.Return, outPort, AlreadyPackedWithReturnThreads: true);
            }

            if (hasEarlyExit)
            {
                return LowerStatusContinuation(outPort, liveBindings, parentStatements, currentStmtIndex, runNormalDefersOnExit);
            }

            RestoreLiveEnvironment(liveBindings, outPort);
            return null;
        }

        private BlockLoweringResult? LowerMatchStmt(
            MatchStmt matchStmt,
            IReadOnlyList<Stmt> parentStatements,
            int currentStmtIndex,
            bool runNormalDefersOnExit)
        {
            var scrutineePort = LowerExpr(matchStmt.Scrutinee);
            var scrutineeType = _owner.GetExprType(matchStmt.Scrutinee);
            if (matchStmt.Cases.Count == 0)
            {
                _builder.Erase(scrutineePort);
                return null;
            }

            var isUnionScrutinee = UnwrapMutBorrow(scrutineeType) is UnionType;
            var alwaysReturns = _statusEnvelopeBindings is null && matchStmt.Cases.All(static c => BlockEndsWithReturn(c.Body));
            var hasEarlyExit = !alwaysReturns && matchStmt.Cases.Any(static c => BlockContainsReturnOrPerform(c.Body));
            var (liveBindings, envIn) = CaptureLiveEnvironment();

            // Pack (scrutinee, envIn) into the dispatch chain.
            var packedInput = _builder.PackTuple([scrutineePort, envIn]);

            // Build right-to-left chain of SWI dispatch templates for match cases.
            var lastCase = matchStmt.Cases[^1];
            var fallbackTplIdx = LowerMatchArmTemplate(
                matchStmt.Cases.Count - 1,
                lastCase,
                scrutineeType,
                isUnionScrutinee,
                liveBindings,
                alwaysReturns,
                hasEarlyExit);

            var currentTplIdx = fallbackTplIdx;
            for (var i = matchStmt.Cases.Count - 2; i >= 0; i--)
            {
                var matchCase = matchStmt.Cases[i];
                var armTplIdx = LowerMatchArmTemplate(
                    i,
                    matchCase,
                    scrutineeType,
                    isUnionScrutinee,
                    liveBindings,
                    alwaysReturns,
                    hasEarlyExit);

                // Irrefutable patterns (wildcard / ident / tuple) match unconditionally.
                if (matchCase.Pattern is WildcardPattern or IdentPattern or TuplePattern)
                {
                    currentTplIdx = armTplIdx;
                }
                else
                {
                    currentTplIdx = EmitMatchDispatchTemplate(
                        i,
                        matchCase.Pattern,
                        isUnionScrutinee,
                        armTplIdx,
                        currentTplIdx);
                }
            }

            var outPort = _builder.EmitRefCall((uint)currentTplIdx, packedInput);
            if (alwaysReturns)
            {
                return new BlockLoweringResult(BlockExitKind.Return, outPort, AlreadyPackedWithReturnThreads: true);
            }

            if (hasEarlyExit)
            {
                return LowerStatusContinuation(outPort, liveBindings, parentStatements, currentStmtIndex, runNormalDefersOnExit);
            }

            RestoreLiveEnvironment(liveBindings, outPort);
            return null;
        }

        private int LowerMatchArmTemplate(
            int armIndex,
            MatchCase matchCase,
            VerdandiType scrutineeType,
            bool isUnionScrutinee,
            List<VarBinding> liveBindings,
            bool returnsDirectly,
            bool emitStatusEnvelope)
        {
            var name = _owner.AllocateChildTemplateName(_templateName, string.Create(CultureInfo.InvariantCulture, $"match_arm_{armIndex}"));
            var idx = _owner.ReserveTemplate(name);
            var childBuilder = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var childCtx = CreateChildContext(childBuilder, idx, name, _isInsideHandle, emitStatusEnvelope ? liveBindings : null);

            var topParts = childBuilder.UnpackTuple(PortRef.Root(0), 2);
            var scrutPort = topParts[0];
            if (isUnionScrutinee)
            {
                // Unpack union discriminator `(variantTag, payload)` and bind pattern to payload.
                var unionParts = childBuilder.UnpackTuple(scrutPort, 2);
                childBuilder.Erase(unionParts[0]);
                scrutPort = unionParts[1];
            }

            var envPorts = childBuilder.UnpackTuple(topParts[1], liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                childCtx.Bind(liveBindings[i].Name, envPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            childCtx.BindPattern(matchCase.Pattern, scrutPort, scrutineeType);
            var bodyRes = childCtx.LowerBlockStatements(matchCase.Body, runNormalDefersOnExit: true);

            if (returnsDirectly)
            {
                var packed = bodyRes.AlreadyPackedWithReturnThreads
                    ? bodyRes.Value
                    : childCtx.PackReturnWithThreaded(bodyRes.Value);
                childCtx.CloseAllScopes();
                childBuilder.AddWire(packed, PortRef.Root(1));
            }
            else if (emitStatusEnvelope)
            {
                if (bodyRes.IsStatusEnvelope)
                {
                    childCtx.CloseAllScopes();
                    childBuilder.AddWire(bodyRes.Value, PortRef.Root(1));
                }
                else
                {
                    var statusImm = childBuilder.EmitLeaf(NodeDescriptor.ImmI32((int)bodyRes.Kind));
                    var updated = childCtx.CollectLiveOutputs(liveBindings);
                    childCtx.CloseAllScopes();
                    childBuilder.AddWire(childBuilder.PackTuple([statusImm, bodyRes.Value, updated]), PortRef.Root(1));
                }
            }
            else
            {
                childBuilder.Erase(bodyRes.Value);
                var updated = childCtx.CollectLiveOutputs(liveBindings);
                childCtx.CloseAllScopes();
                childBuilder.AddWire(updated, PortRef.Root(1));
            }

            _owner._templates[idx] = childBuilder.Build();
            return idx;
        }

        private int EmitMatchDispatchTemplate(
            int armIndex,
            Pattern pattern,
            bool isUnionScrutinee,
            int matchTplIdx,
            int nextTplIdx)
        {
            var name = _owner.AllocateChildTemplateName(_templateName, string.Create(CultureInfo.InvariantCulture, $"match_swi_{armIndex}"));
            var idx = _owner.ReserveTemplate(name);
            var b = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);

            // Duplicate root.0 so one copy tests the union discriminator tag and the other passes (scrutinee, env) into the chosen arm.
            var dup = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(PortRef.Root(0), PortRef.Node(dup, PortSlot.Principal));

            var testParts = b.UnpackTuple(PortRef.Node(dup, PortSlot.Aux0), 2);
            b.Erase(testParts[1]); // env unused for tag test

            PortRef tagPort;
            if (isUnionScrutinee)
            {
                // Extract the explicit `ImmU32(variantTag)` from `(variantTag, payload)`.
                var unionParts = b.UnpackTuple(testParts[0], 2);
                tagPort = unionParts[0];
                b.Erase(unionParts[1]);
            }
            else
            {
                tagPort = testParts[0];
            }

            var expectedTag = ComputePatternTagId(pattern);
            var tagImm = b.EmitLeaf(NodeDescriptor.ImmU32(expectedTag));
            var cond = b.EmitBinaryOp(NodeDescriptor.OpCmp(CmpOp.Eq), tagPort, tagImm);

            var outPort = b.EmitSwitchApply(
                cond,
                b.EmitRefClosure((uint)nextTplIdx),
                b.EmitRefClosure((uint)matchTplIdx),
                PortRef.Node(dup, PortSlot.Aux1));

            b.AddWire(outPort, PortRef.Root(1));
            _owner._templates[idx] = b.Build();
            return idx;
        }

        private uint ComputePatternTagId(Pattern pattern)
        {
            if (_owner._typed is not null && _owner._typed.PatternTypes.TryGetValue(pattern, out var resolvedPatType))
            {
                return _owner.GetVariantTagId(resolvedPatType);
            }

            return pattern switch
            {
                TypedPattern tp => ComputeTypeExprTagId(tp.Type),
                TypeOnlyPattern to => ComputeTypeExprTagId(to.Type),
                _ => 0u,
            };
        }

        private uint ComputeTypeExprTagId(TypeExpr typeExpr)
        {
            if (typeExpr is NamedTypeExpr named && named.Path.Count > 0)
            {
                return _owner.GetOrCreateTypeTag(named.Path[^1]);
            }

            return 0u;
        }

        private BlockLoweringResult? LowerForStmt(
            ForStmt forStmt,
            IReadOnlyList<Stmt> parentStatements,
            int currentStmtIndex,
            bool runNormalDefersOnExit)
        {
            PortRef startPort;
            PortRef endPort;
            PortRef? dynamicIsInclusivePort = null;
            bool staticIsInclusive = false;

            if (forStmt.Iterable is RangeExpr range)
            {
                startPort = LowerExpr(range.Start);
                endPort = LowerExpr(range.End);
                staticIsInclusive = range.IsInclusive;
            }
            else
            {
                // Unpack runtime `Range` value `(start, end, isInclusive)` cleanly.
                var iterPort = LowerExpr(forStmt.Iterable);
                var rangeParts = _builder.UnpackTuple(iterPort, 3);
                startPort = rangeParts[0];
                endPort = rangeParts[1];
                dynamicIsInclusivePort = rangeParts[2];
            }

            var hasEarlyExit = BlockContainsReturnOrPerform(forStmt.Body);
            var (liveBindings, envIn) = CaptureLiveEnvironment();
            var loopName = _owner.AllocateChildTemplateName(_templateName, "for");
            var loopIdx = _owner.ReserveTemplate(loopName);

            var stateTupleArity = dynamicIsInclusivePort is not null ? 4 : 3;

            // Loop template: root.0 = (i, limit, [isInclusive,] env), root.1 = finalEnv or (status, val, finalEnv).
            var loopBuilder = new LinearTemplateBuilder(loopName, LinearTemplateRole.Loop, 2, PlacementHint.None, _templateIndex);
            var loopParts = loopBuilder.UnpackTuple(PortRef.Root(0), stateTupleArity);

            var dupI = loopBuilder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            loopBuilder.AddWire(loopParts[0], PortRef.Node(dupI, PortSlot.Principal));

            var dupLim = loopBuilder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            loopBuilder.AddWire(loopParts[1], PortRef.Node(dupLim, PortSlot.Principal));

            PortRef cond;
            PortRef? passIncPort = null;
            if (dynamicIsInclusivePort is not null)
            {
                var dupInc = loopBuilder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                loopBuilder.AddWire(loopParts[2], PortRef.Node(dupInc, PortSlot.Principal));
                passIncPort = PortRef.Node(dupInc, PortSlot.Aux1);

                var dupI2 = loopBuilder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                loopBuilder.AddWire(PortRef.Node(dupI, PortSlot.Aux0), PortRef.Node(dupI2, PortSlot.Principal));
                var dupLim2 = loopBuilder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                loopBuilder.AddWire(PortRef.Node(dupLim, PortSlot.Aux0), PortRef.Node(dupLim2, PortSlot.Principal));

                var lt = loopBuilder.EmitBinaryOp(NodeDescriptor.OpCmp(CmpOp.LtSigned), PortRef.Node(dupI2, PortSlot.Aux0), PortRef.Node(dupLim2, PortSlot.Aux0));
                var eq = loopBuilder.EmitBinaryOp(NodeDescriptor.OpCmp(CmpOp.Eq), PortRef.Node(dupI2, PortSlot.Aux1), PortRef.Node(dupLim2, PortSlot.Aux1));
                var incEq = loopBuilder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), PortRef.Node(dupInc, PortSlot.Aux0), eq);
                cond = loopBuilder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Or), lt, incEq);
            }
            else
            {
                var cmpOp = staticIsInclusive ? CmpOp.LeSigned : CmpOp.LtSigned;
                cond = loopBuilder.EmitBinaryOp(
                    NodeDescriptor.OpCmp(cmpOp),
                    PortRef.Node(dupI, PortSlot.Aux0),
                    PortRef.Node(dupLim, PortSlot.Aux0));
            }

            // Done branch: erase (i, limit[, isInclusive]) and return env (or status=0 envelope).
            var doneName = _owner.AllocateChildTemplateName(loopName, "done");
            var doneIdx = _owner.ReserveTemplate(doneName);
            var doneB = new LinearTemplateBuilder(doneName, LinearTemplateRole.Branch, 2, PlacementHint.None, loopIdx);
            var doneParts = doneB.UnpackTuple(PortRef.Root(0), stateTupleArity);
            doneB.Erase(doneParts[0]);
            doneB.Erase(doneParts[1]);
            if (dynamicIsInclusivePort is not null)
            {
                doneB.Erase(doneParts[2]);
            }

            var doneEnv = doneParts[^1];
            if (hasEarlyExit)
            {
                doneB.AddWire(
                    doneB.PackTuple([
                        doneB.EmitLeaf(NodeDescriptor.ImmI32((int)BlockExitKind.Fallthrough)),
                        doneB.EmitLeaf(NodeDescriptor.ImmSingleton(0)),
                        doneEnv,
                    ]),
                    PortRef.Root(1));
            }
            else
            {
                doneB.AddWire(doneEnv, PortRef.Root(1));
            }

            _owner._templates[doneIdx] = doneB.Build();

            // Step branch: execute body with i bound, increment i, tail-call REF(loopIdx) (or short-circuit on early exit).
            var stepName = _owner.AllocateChildTemplateName(loopName, "step");
            var stepIdx = _owner.ReserveTemplate(stepName);
            var stepB = new LinearTemplateBuilder(stepName, LinearTemplateRole.Branch, 2, PlacementHint.None, loopIdx);
            var stepCtx = CreateChildContext(stepB, stepIdx, stepName, _isInsideHandle, hasEarlyExit ? liveBindings : null);
            var stepParts = stepB.UnpackTuple(PortRef.Root(0), stateTupleArity);

            var dupIter = stepB.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            stepB.AddWire(stepParts[0], PortRef.Node(dupIter, PortSlot.Principal));

            var stepEnvPorts = stepB.UnpackTuple(stepParts[^1], liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                stepCtx.Bind(liveBindings[i].Name, stepEnvPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            stepCtx.Bind(forStmt.Variable, PortRef.Node(dupIter, PortSlot.Aux0), PrimitiveType.I32, isLinear: false);
            var bodyRes = stepCtx.LowerBlockStatements(forStmt.Body, runNormalDefersOnExit: true);

            if (hasEarlyExit && bodyRes.IsStatusEnvelope)
            {
                // Body returned a `(status, val, nextEnv)` envelope: on status == 0 increment & tail-call REF(loopIdx);
                // on status != 0 short-circuit out of the loop preserving `(status, val, nextEnv)`!
                stepCtx.CloseAllScopes();
                var envParts = stepB.UnpackTuple(bodyRes.Value, 3);
                var dupBodyStatus = stepB.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                stepB.AddWire(envParts[0], PortRef.Node(dupBodyStatus, PortSlot.Principal));

                var nextIterName = _owner.AllocateChildTemplateName(stepName, "next");
                var nextIterIdx = _owner.ReserveTemplate(nextIterName);
                var nextB = new LinearTemplateBuilder(nextIterName, LinearTemplateRole.Branch, 2, PlacementHint.None, stepIdx);
                var nextIn = nextB.UnpackTuple(PortRef.Root(0), dynamicIsInclusivePort is not null ? 6 : 5);
                nextB.Erase(nextIn[0]); // status == 0
                nextB.Erase(nextIn[1]); // dummy val
                var one = nextB.EmitLeaf(NodeDescriptor.ImmI32(1));
                var nextI = nextB.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), nextIn[2], one);
                var tailArgs = dynamicIsInclusivePort is not null
                    ? nextB.PackTuple([nextI, nextIn[3], nextIn[4], nextIn[5]])
                    : nextB.PackTuple([nextI, nextIn[3], nextIn[4]]);
                var tailResult = nextB.EmitRefCall((uint)loopIdx, tailArgs);
                nextB.AddWire(tailResult, PortRef.Root(1));
                _owner._templates[nextIterIdx] = nextB.Build();

                var breakName = _owner.AllocateChildTemplateName(stepName, "break");
                var breakIdx = _owner.ReserveTemplate(breakName);
                var brkB = new LinearTemplateBuilder(breakName, LinearTemplateRole.Branch, 2, PlacementHint.None, stepIdx);
                var brkIn = brkB.UnpackTuple(PortRef.Root(0), dynamicIsInclusivePort is not null ? 6 : 5);
                brkB.Erase(brkIn[2]); // i
                brkB.Erase(brkIn[3]); // limit
                if (dynamicIsInclusivePort is not null)
                {
                    brkB.Erase(brkIn[4]); // isInclusive
                }

                brkB.AddWire(brkB.PackTuple([brkIn[0], brkIn[1], brkIn[^1]]), PortRef.Root(1));
                _owner._templates[breakIdx] = brkB.Build();

                var stepDispatchEnv = dynamicIsInclusivePort is not null
                    ? stepB.PackTuple([
                        PortRef.Node(dupBodyStatus, PortSlot.Aux1),
                        envParts[1],
                        PortRef.Node(dupIter, PortSlot.Aux1),
                        stepParts[1],
                        stepParts[2],
                        envParts[2],
                    ])
                    : stepB.PackTuple([
                        PortRef.Node(dupBodyStatus, PortSlot.Aux1),
                        envParts[1],
                        PortRef.Node(dupIter, PortSlot.Aux1),
                        stepParts[1],
                        envParts[2],
                    ]);

                var stepSwitched = stepB.EmitSwitchApply(
                    PortRef.Node(dupBodyStatus, PortSlot.Aux0),
                    stepB.EmitRefClosure((uint)nextIterIdx),
                    stepB.EmitRefClosure((uint)breakIdx),
                    stepDispatchEnv);
                stepB.AddWire(stepSwitched, PortRef.Root(1));
            }
            else if (hasEarlyExit && bodyRes.Kind != BlockExitKind.Fallthrough)
            {
                var nextEnv = stepCtx.CollectLiveOutputs(liveBindings);
                stepCtx.CloseAllScopes();
                stepB.Erase(PortRef.Node(dupIter, PortSlot.Aux1));
                stepB.Erase(stepParts[1]);
                if (dynamicIsInclusivePort is not null)
                {
                    stepB.Erase(stepParts[2]);
                }

                stepB.AddWire(
                    stepB.PackTuple([
                        stepB.EmitLeaf(NodeDescriptor.ImmI32((int)bodyRes.Kind)),
                        bodyRes.Value,
                        nextEnv,
                    ]),
                    PortRef.Root(1));
            }
            else
            {
                var nextEnv = stepCtx.CollectLiveOutputs(liveBindings);
                stepCtx.CloseAllScopes();
                stepB.Erase(bodyRes.Value);
                var one = stepB.EmitLeaf(NodeDescriptor.ImmI32(1));
                var nextI = stepB.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), PortRef.Node(dupIter, PortSlot.Aux1), one);
                var tailArgs = dynamicIsInclusivePort is not null
                    ? stepB.PackTuple([nextI, stepParts[1], stepParts[2], nextEnv])
                    : stepB.PackTuple([nextI, stepParts[1], nextEnv]);
                var tailResult = stepB.EmitRefCall((uint)loopIdx, tailArgs);
                stepB.AddWire(tailResult, PortRef.Root(1));
            }

            _owner._templates[stepIdx] = stepB.Build();

            var loopState = dynamicIsInclusivePort is not null
                ? loopBuilder.PackTuple([
                    PortRef.Node(dupI, PortSlot.Aux1),
                    PortRef.Node(dupLim, PortSlot.Aux1),
                    passIncPort!.Value,
                    loopParts[3],
                ])
                : loopBuilder.PackTuple([
                    PortRef.Node(dupI, PortSlot.Aux1),
                    PortRef.Node(dupLim, PortSlot.Aux1),
                    loopParts[2],
                ]);
            var loopOut = loopBuilder.EmitSwitchApply(
                cond,
                loopBuilder.EmitRefClosure((uint)doneIdx),
                loopBuilder.EmitRefClosure((uint)stepIdx),
                loopState);
            loopBuilder.AddWire(loopOut, PortRef.Root(1));
            _owner._templates[loopIdx] = loopBuilder.Build();

            var initialLoopArgs = dynamicIsInclusivePort is not null
                ? _builder.PackTuple([startPort, endPort, dynamicIsInclusivePort.Value, envIn])
                : _builder.PackTuple([startPort, endPort, envIn]);
            var finalOut = _builder.EmitRefCall((uint)loopIdx, initialLoopArgs);

            if (hasEarlyExit)
            {
                return LowerStatusContinuation(finalOut, liveBindings, parentStatements, currentStmtIndex, runNormalDefersOnExit);
            }

            RestoreLiveEnvironment(liveBindings, finalOut);
            return null;
        }

        private BlockLoweringResult? LowerWhileStmt(
            WhileStmt whileStmt,
            IReadOnlyList<Stmt> parentStatements,
            int currentStmtIndex,
            bool runNormalDefersOnExit)
        {
            var hasEarlyExit = BlockContainsReturnOrPerform(whileStmt.Body);
            var (liveBindings, envIn) = CaptureLiveEnvironment();
            var loopName = _owner.AllocateChildTemplateName(_templateName, "while");
            var loopIdx = _owner.ReserveTemplate(loopName);

            var loopBuilder = new LinearTemplateBuilder(loopName, LinearTemplateRole.Loop, 2, PlacementHint.None, _templateIndex);
            var loopCtx = CreateChildContext(loopBuilder, loopIdx, loopName, _isInsideHandle, statusEnvelopeBindings: null);

            var envPorts = loopBuilder.UnpackTuple(PortRef.Root(0), liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                loopCtx.Bind(liveBindings[i].Name, envPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            var condPort = loopCtx.LowerExpr(whileStmt.Condition);
            var stateForBranch = loopCtx.CollectLiveOutputs(liveBindings);
            loopCtx.CloseAllScopes();

            int doneIdx;
            if (hasEarlyExit)
            {
                var doneName = _owner.AllocateChildTemplateName(loopName, "done");
                doneIdx = _owner.ReserveTemplate(doneName);
                var doneB = new LinearTemplateBuilder(doneName, LinearTemplateRole.Branch, 2, PlacementHint.None, loopIdx);
                doneB.AddWire(
                    doneB.PackTuple([
                        doneB.EmitLeaf(NodeDescriptor.ImmI32((int)BlockExitKind.Fallthrough)),
                        doneB.EmitLeaf(NodeDescriptor.ImmSingleton(0)),
                        PortRef.Root(0),
                    ]),
                    PortRef.Root(1));
                _owner._templates[doneIdx] = doneB.Build();
            }
            else
            {
                doneIdx = _owner.CreateIdentityTemplate(loopIdx, loopName, "done");
            }

            var stepName = _owner.AllocateChildTemplateName(loopName, "step");
            var stepIdx = _owner.ReserveTemplate(stepName);
            var stepB = new LinearTemplateBuilder(stepName, LinearTemplateRole.Branch, 2, PlacementHint.None, loopIdx);
            var stepCtx = CreateChildContext(stepB, stepIdx, stepName, _isInsideHandle, hasEarlyExit ? liveBindings : null);
            var stepEnvPorts = stepB.UnpackTuple(PortRef.Root(0), liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                stepCtx.Bind(liveBindings[i].Name, stepEnvPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            var bodyRes = stepCtx.LowerBlockStatements(whileStmt.Body, runNormalDefersOnExit: true);

            if (hasEarlyExit && bodyRes.IsStatusEnvelope)
            {
                stepCtx.CloseAllScopes();
                var envParts = stepB.UnpackTuple(bodyRes.Value, 3);
                var dupBodyStatus = stepB.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                stepB.AddWire(envParts[0], PortRef.Node(dupBodyStatus, PortSlot.Principal));

                var nextIterName = _owner.AllocateChildTemplateName(stepName, "next");
                var nextIterIdx = _owner.ReserveTemplate(nextIterName);
                var nextB = new LinearTemplateBuilder(nextIterName, LinearTemplateRole.Branch, 2, PlacementHint.None, stepIdx);
                var nextIn = nextB.UnpackTuple(PortRef.Root(0), 3);
                nextB.Erase(nextIn[0]); // status == 0
                nextB.Erase(nextIn[1]); // dummy val
                var tailResult = nextB.EmitRefCall((uint)loopIdx, nextIn[2]);
                nextB.AddWire(tailResult, PortRef.Root(1));
                _owner._templates[nextIterIdx] = nextB.Build();

                var breakIdx = _owner.CreateIdentityTemplate(stepIdx, stepName, "break");

                var stepSwitched = stepB.EmitSwitchApply(
                    PortRef.Node(dupBodyStatus, PortSlot.Aux0),
                    stepB.EmitRefClosure((uint)nextIterIdx),
                    stepB.EmitRefClosure((uint)breakIdx),
                    stepB.PackTuple([PortRef.Node(dupBodyStatus, PortSlot.Aux1), envParts[1], envParts[2]]));
                stepB.AddWire(stepSwitched, PortRef.Root(1));
            }
            else if (hasEarlyExit && bodyRes.Kind != BlockExitKind.Fallthrough)
            {
                var nextEnv = stepCtx.CollectLiveOutputs(liveBindings);
                stepCtx.CloseAllScopes();
                stepB.AddWire(
                    stepB.PackTuple([
                        stepB.EmitLeaf(NodeDescriptor.ImmI32((int)bodyRes.Kind)),
                        bodyRes.Value,
                        nextEnv,
                    ]),
                    PortRef.Root(1));
            }
            else
            {
                var nextEnv = stepCtx.CollectLiveOutputs(liveBindings);
                stepCtx.CloseAllScopes();
                stepB.Erase(bodyRes.Value);
                var tailResult = stepB.EmitRefCall((uint)loopIdx, nextEnv);
                stepB.AddWire(tailResult, PortRef.Root(1));
            }

            _owner._templates[stepIdx] = stepB.Build();

            var loopOut = loopBuilder.EmitSwitchApply(
                condPort,
                loopBuilder.EmitRefClosure((uint)doneIdx),
                loopBuilder.EmitRefClosure((uint)stepIdx),
                stateForBranch);
            loopBuilder.AddWire(loopOut, PortRef.Root(1));
            _owner._templates[loopIdx] = loopBuilder.Build();

            var finalOut = _builder.EmitRefCall((uint)loopIdx, envIn);
            if (hasEarlyExit)
            {
                return LowerStatusContinuation(finalOut, liveBindings, parentStatements, currentStmtIndex, runNormalDefersOnExit);
            }

            RestoreLiveEnvironment(liveBindings, finalOut);
            return null;
        }

        private void LowerBorrowStmt(BorrowStmt borrowStmt)
        {
            var targetPort = LowerExpr(borrowStmt.Target);
            var targetType = _owner.GetExprType(borrowStmt.Target);
            PushScope();
            Bind(borrowStmt.Alias, targetPort, targetType, isLinear: false);
            var res = LowerBlockStatements(borrowStmt.Body, runNormalDefersOnExit: true);
            _builder.Erase(res.Value);
            if (borrowStmt.IsMutable && TryConsumeForReturnThread(borrowStmt.Alias, out var returnedPort))
            {
                LowerAssignment(borrowStmt.Target, returnedPort);
            }

            PopScope(runNormalDefers: false);
        }

        private int LowerBranchTemplate(
            string suffix,
            IReadOnlyList<Stmt> body,
            List<VarBinding> liveBindings,
            bool returnsDirectly,
            bool emitStatusEnvelope)
        {
            var name = _owner.AllocateChildTemplateName(_templateName, suffix);
            var idx = _owner.ReserveTemplate(name);
            var childBuilder = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var childCtx = CreateChildContext(childBuilder, idx, name, _isInsideHandle, emitStatusEnvelope ? liveBindings : null);

            var envPorts = childBuilder.UnpackTuple(PortRef.Root(0), liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                childCtx.Bind(liveBindings[i].Name, envPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            var bodyRes = childCtx.LowerBlockStatements(body, runNormalDefersOnExit: true);
            if (returnsDirectly)
            {
                var packed = bodyRes.AlreadyPackedWithReturnThreads
                    ? bodyRes.Value
                    : childCtx.PackReturnWithThreaded(bodyRes.Value);
                childCtx.CloseAllScopes();
                childBuilder.AddWire(packed, PortRef.Root(1));
            }
            else if (emitStatusEnvelope)
            {
                if (bodyRes.IsStatusEnvelope)
                {
                    childCtx.CloseAllScopes();
                    childBuilder.AddWire(bodyRes.Value, PortRef.Root(1));
                }
                else
                {
                    var statusImm = childBuilder.EmitLeaf(NodeDescriptor.ImmI32((int)bodyRes.Kind));
                    var updated = childCtx.CollectLiveOutputs(liveBindings);
                    childCtx.CloseAllScopes();
                    childBuilder.AddWire(childBuilder.PackTuple([statusImm, bodyRes.Value, updated]), PortRef.Root(1));
                }
            }
            else
            {
                childBuilder.Erase(bodyRes.Value);
                var updated = childCtx.CollectLiveOutputs(liveBindings);
                childCtx.CloseAllScopes();
                childBuilder.AddWire(updated, PortRef.Root(1));
            }

            _owner._templates[idx] = childBuilder.Build();
            return idx;
        }

        private (List<VarBinding> Bindings, PortRef PackedEnv) CaptureLiveEnvironment()
        {
            var live = new List<VarBinding>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var s = _scopes.Count - 1; s >= 0; s--)
            {
                foreach (var b in _scopes[s].Bindings)
                {
                    if (!b.IsConsumed && seen.Add(b.Name))
                    {
                        live.Add(b);
                    }
                }
            }

            var ports = new PortRef[live.Count];
            for (var i = 0; i < live.Count; i++)
            {
                ports[i] = live[i].Port;
                live[i].IsConsumed = true;
            }

            return (live, _builder.PackTuple(ports));
        }

        private void RestoreLiveEnvironment(List<VarBinding> liveBindings, PortRef envPort)
        {
            var ports = _builder.UnpackTuple(envPort, liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                liveBindings[i].Port = ports[i];
                liveBindings[i].IsConsumed = false;
            }
        }

        private PortRef CollectLiveOutputs(List<VarBinding> liveBindings)
        {
            var ports = new PortRef[liveBindings.Count];
            for (var i = 0; i < liveBindings.Count; i++)
            {
                var binding = LookupBinding(liveBindings[i].Name);
                if (binding is not null && !binding.IsConsumed)
                {
                    ports[i] = binding.Port;
                    binding.IsConsumed = true;
                }
                else
                {
                    ports[i] = _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
                }
            }

            return _builder.PackTuple(ports);
        }

        private static bool BlockEndsWithReturn(IReadOnlyList<Stmt> stmts)
        {
            if (stmts.Count == 0)
            {
                return false;
            }

            return stmts[^1] switch
            {
                RetStmt => true,
                IfStmt ifs => BlockEndsWithReturn(ifs.ThenBranch)
                    && ifs.ElsifBranches.All(static b => BlockEndsWithReturn(b.Body))
                    && ifs.ElseBranch is not null
                    && BlockEndsWithReturn(ifs.ElseBranch),
                MatchStmt ms => ms.Cases.Count > 0 && ms.Cases.All(static c => BlockEndsWithReturn(c.Body)),
                _ => false,
            };
        }

        public PortRef LowerExpr(Expr expr)
        {
            switch (expr)
            {
                case IntLiteralExpr intLit:
                    return LowerIntLiteral(intLit);

                case FloatLiteralExpr fltLit:
                    return LowerFloatLiteral(fltLit);

                case BoolLiteralExpr boolLit:
                    return _builder.EmitLeaf(NodeDescriptor.ImmBool(boolLit.Value));

                case CharLiteralExpr charLit:
                    return _builder.EmitLeaf(NodeDescriptor.ImmU32(charLit.Value));

                case StringLiteralExpr strLit:
                    {
                        var chunkIdx = _owner.GetOrCreateStringChunk(strLit.Value);
                        return _builder.EmitLeaf(NodeDescriptor.ChunkConst(chunkIdx));
                    }

                case IdentExpr ident:
                    return LowerIdent(ident);

                case UnaryExpr unary:
                    return LowerUnary(unary);

                case BinaryExpr binary:
                    return LowerBinary(binary);

                case RangeExpr range:
                    return _builder.PackTuple([
                        LowerExpr(range.Start),
                        LowerExpr(range.End),
                        _builder.EmitLeaf(NodeDescriptor.ImmBool(range.IsInclusive)),
                    ]);

                case TupleExpr tuple:
                    {
                        var elems = new PortRef[tuple.Elements.Count];
                        for (var i = 0; i < tuple.Elements.Count; i++)
                        {
                            elems[i] = LowerExpr(tuple.Elements[i]);
                        }

                        return _builder.PackTuple(elems);
                    }

                case TupleIndexExpr tupIdx:
                    return LowerTupleIndex(tupIdx);

                case ArrayLiteralExpr arrLit:
                    return LowerArrayLiteral(arrLit);

                case ArrayRepeatExpr arrRep:
                    return LowerArrayRepeat(arrRep);

                case IndexExpr idxExpr:
                    return LowerIndexExpr(idxExpr);

                case StructConstructExpr ctor:
                    return LowerStructConstruct(ctor);

                case MemberAccessExpr member:
                    return LowerMemberAccess(member);

                case BorrowExpr borrow:
                    return LowerBorrowExpr(borrow);

                case CallExpr call:
                    return LowerCall(call);

                case PerformExpr perform:
                    return LowerPerform(perform);

                case HandleExpr handle:
                    return LowerHandle(handle);

                default:
                    return _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
            }
        }

        private PortRef LowerIntLiteral(IntLiteralExpr lit)
        {
            var node = GetEffectiveExprType(lit) switch
            {
                PrimitiveType p when p == PrimitiveType.I8 => NodeDescriptor.ImmI8(unchecked((sbyte)lit.Value)),
                PrimitiveType p when p == PrimitiveType.I16 => NodeDescriptor.ImmI16(unchecked((short)lit.Value)),
                PrimitiveType p when p == PrimitiveType.U8 => NodeDescriptor.ImmU8(unchecked((byte)(lit.UnsignedValue ?? unchecked((ulong)lit.Value)))),
                PrimitiveType p when p == PrimitiveType.U16 => NodeDescriptor.ImmU16(unchecked((ushort)(lit.UnsignedValue ?? unchecked((ulong)lit.Value)))),
                PrimitiveType p when p == PrimitiveType.U32 => NodeDescriptor.ImmU32(unchecked((uint)(lit.UnsignedValue ?? unchecked((ulong)lit.Value)))),
                PrimitiveType p when p == PrimitiveType.I64 => NodeDescriptor.Num64I64(lit.Value),
                PrimitiveType p when p == PrimitiveType.U64 => NodeDescriptor.Num64U64(lit.UnsignedValue ?? unchecked((ulong)lit.Value)),
                _ => lit.Value is >= int.MinValue and <= int.MaxValue
                    ? NodeDescriptor.ImmI32((int)lit.Value)
                    : NodeDescriptor.Num64I64(lit.Value),
            };
            return _builder.EmitLeaf(node);
        }

        private PortRef LowerFloatLiteral(FloatLiteralExpr lit)
        {
            var t = GetEffectiveExprType(lit);
            if (t is PrimitiveType prim && prim == PrimitiveType.F32)
            {
                return _builder.EmitLeaf(NodeDescriptor.ImmF32((float)lit.Value));
            }

            return _builder.EmitLeaf(NodeDescriptor.Num64F64(lit.Value));
        }

        private PortRef LowerIdent(IdentExpr ident)
        {
            var binding = LookupBinding(ident.Name);
            if (binding is not null && !binding.IsConsumed)
            {
                if (binding.IsLinear)
                {
                    binding.IsConsumed = true;
                    return binding.Port;
                }

                var dup = _builder.AddNode(NodeDescriptor.Dup(CurrentScope.DupLabel));
                _builder.AddWire(PortRef.Node(dup, PortSlot.Principal), binding.Port);
                binding.Port = PortRef.Node(dup, PortSlot.Aux1);
                return PortRef.Node(dup, PortSlot.Aux0);
            }

            if (string.Equals(ident.Name, "None", StringComparison.Ordinal))
            {
                return _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
            }

            if (_owner._singletonTagIds.TryGetValue(_owner.CanonicalizeTagKey(ident.Name), out var sgTag))
            {
                return _builder.EmitLeaf(NodeDescriptor.ImmSingleton(sgTag));
            }

            // Implicit `self` field access inside a struct/singleton/actor method.
            if (_ownerTypeName is not null && TryReadSelfField(ident.Name, out var fieldPort))
            {
                return fieldPort;
            }

            if (_owner._templateIndexByName.TryGetValue(SanitizeName(ident.Name), out var fnIdx))
            {
                return _builder.EmitRefClosure((uint)fnIdx);
            }

            return _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
        }

        private bool TryReadSelfField(string fieldName, out PortRef result)
        {
            var ownerSym = _owner.LookupTypeSymbol(_ownerTypeName);
            if (ownerSym is null || !ownerSym.Fields.TryGetValue(fieldName, out var fieldSym))
            {
                result = default;
                return false;
            }

            // If this is a singleton field with a default value, emit the field value directly
            // without untagging `self` (singletons are lowered as ImmSingleton, not TAG structs).
            if (ownerSym.Kind == SymbolKind.Singleton && fieldSym.Declaration.DefaultValue is not null)
            {
                result = LowerExpr(fieldSym.Declaration.DefaultValue);
                return true;
            }

            var selfBinding = LookupBinding("self");
            if (selfBinding is null || selfBinding.IsConsumed)
            {
                if (fieldSym.Declaration.DefaultValue is not null)
                {
                    result = LowerExpr(fieldSym.Declaration.DefaultValue);
                    return true;
                }

                result = default;
                return false;
            }

            var fieldNames = ownerSym.Fields.Keys.ToList();
            var fieldIdx = fieldNames.IndexOf(fieldName);

            // For a read-only `func` or `mut func` on a linear struct, preserve `self` by untagging, duplicating the read field, and retagging `self`!
            if (selfBinding.IsLinear && _funcDecl?.Receiver is ReceiverMode.ReadOnly or ReceiverMode.Mutable)
            {
                var inTag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(ownerSym.QualifiedName)));
                _builder.AddWire(selfBinding.Port, PortRef.Node(inTag, PortSlot.Principal));
                var fields = _builder.UnpackTuple(PortRef.Node(inTag, PortSlot.Aux0), fieldNames.Count);

                var dup = _builder.AddNode(NodeDescriptor.Dup(CurrentScope.DupLabel));
                _builder.AddWire(fields[fieldIdx], PortRef.Node(dup, PortSlot.Principal));
                fields[fieldIdx] = PortRef.Node(dup, PortSlot.Aux1);

                var outTag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(ownerSym.QualifiedName)));
                _builder.AddWire(PortRef.Node(outTag, PortSlot.Aux0), _builder.PackTuple(fields));
                selfBinding.Port = PortRef.Node(outTag, PortSlot.Principal);
                result = PortRef.Node(dup, PortSlot.Aux0);
                return true;
            }

            PortRef selfPort;
            if (selfBinding.IsLinear)
            {
                selfBinding.IsConsumed = true;
                selfPort = selfBinding.Port;
            }
            else
            {
                var dup = _builder.AddNode(NodeDescriptor.Dup(CurrentScope.DupLabel));
                _builder.AddWire(PortRef.Node(dup, PortSlot.Principal), selfBinding.Port);
                selfBinding.Port = PortRef.Node(dup, PortSlot.Aux1);
                selfPort = PortRef.Node(dup, PortSlot.Aux0);
            }

            result = ProjectStructField(selfPort, ownerSym.QualifiedName, fieldIdx, fieldNames.Count);
            return true;
        }

        private PortRef ProjectStructField(PortRef structPort, string typeName, int fieldIdx, int fieldCount)
        {
            var tag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(typeName)));
            _builder.AddWire(structPort, PortRef.Node(tag, PortSlot.Principal));
            var fields = _builder.UnpackTuple(PortRef.Node(tag, PortSlot.Aux0), fieldCount);
            for (var i = 0; i < fieldCount; i++)
            {
                if (i != fieldIdx)
                {
                    _builder.Erase(fields[i]);
                }
            }

            return fields[fieldIdx];
        }

        private PortRef LowerUnary(UnaryExpr unary)
        {
            var type = GetEffectiveExprType(unary.Operand);
            if (unary.Op == UnaryOp.Negate && unary.Operand is IntLiteralExpr il && type is PrimitiveType { IsSignedInt: true } signedPrim)
            {
                var negated = il.UnsignedValue == 9_223_372_036_854_775_808UL ? long.MinValue : unchecked(-il.Value);
                var leaf = signedPrim.Name switch
                {
                    "i8" => NodeDescriptor.ImmI8(unchecked((sbyte)negated)),
                    "i16" => NodeDescriptor.ImmI16(unchecked((short)negated)),
                    "i32" => NodeDescriptor.ImmI32(unchecked((int)negated)),
                    _ => NodeDescriptor.Num64I64(negated),
                };
                return _builder.EmitLeaf(leaf);
            }

            var operand = LowerExpr(unary.Operand);
            if (unary.Op == UnaryOp.Not)
            {
                var one = _builder.EmitLeaf(NodeDescriptor.ImmBool(true));
                return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Xor), operand, one);
            }

            if (type is PrimitiveType prim && prim.IsFloat)
            {
                var zero = prim == PrimitiveType.F32
                    ? _builder.EmitLeaf(NodeDescriptor.ImmF32(0f))
                    : _builder.EmitLeaf(NodeDescriptor.Num64F64(0.0));
                return _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Sub), zero, operand);
            }

            var intZero = type switch
            {
                PrimitiveType p when p == PrimitiveType.I8 => _builder.EmitLeaf(NodeDescriptor.ImmI8(0)),
                PrimitiveType p when p == PrimitiveType.I16 => _builder.EmitLeaf(NodeDescriptor.ImmI16(0)),
                PrimitiveType p when p == PrimitiveType.I64 => _builder.EmitLeaf(NodeDescriptor.Num64I64(0)),
                _ => _builder.EmitLeaf(NodeDescriptor.ImmI32(0)),
            };
            return _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.SubChecked), intZero, operand);
        }

        private PortRef LowerBinary(BinaryExpr binary)
        {
            var left = LowerExpr(binary.Left);
            var right = LowerExpr(binary.Right);
            var leftType = GetEffectiveExprType(binary.Left);
            var prim = leftType as PrimitiveType;

            switch (binary.Op)
            {
                case BinaryOp.Add:
                    return prim switch
                    {
                        { IsFloat: true } => _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Add), left, right),
                        { IsUnsignedInt: true } => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.UAddChecked), left, right),
                        _ => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), left, right),
                    };

                case BinaryOp.Subtract:
                    return prim switch
                    {
                        { IsFloat: true } => _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Sub), left, right),
                        { IsUnsignedInt: true } => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.USubChecked), left, right),
                        _ => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.SubChecked), left, right),
                    };

                case BinaryOp.Multiply:
                    return prim switch
                    {
                        { IsFloat: true } => _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Mul), left, right),
                        { IsUnsignedInt: true } => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.UMulChecked), left, right),
                        _ => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.MulChecked), left, right),
                    };

                case BinaryOp.Divide:
                    return prim switch
                    {
                        { IsFloat: true } => _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Div), left, right),
                        { IsUnsignedInt: true } => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.UDivChecked), left, right),
                        _ => _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.DivChecked), left, right),
                    };

                case BinaryOp.Modulo:
                    return prim is { IsUnsignedInt: true }
                        ? _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.URemChecked), left, right)
                        : _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.RemChecked), left, right);

                case BinaryOp.Equal:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpCmp(prim is { IsFloat: true } ? CmpOp.EqFloat : CmpOp.Eq),
                        left,
                        right);

                case BinaryOp.NotEqual:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpCmp(prim is { IsFloat: true } ? CmpOp.NeFloat : CmpOp.Ne),
                        left,
                        right);

                case BinaryOp.Less:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpCmp(prim switch
                        {
                            { IsFloat: true } => CmpOp.LtFloat,
                            { IsUnsignedInt: true } => CmpOp.LtUnsigned,
                            _ => CmpOp.LtSigned,
                        }),
                        left,
                        right);

                case BinaryOp.LessEqual:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpCmp(prim switch
                        {
                            { IsFloat: true } => CmpOp.LeFloat,
                            { IsUnsignedInt: true } => CmpOp.LeUnsigned,
                            _ => CmpOp.LeSigned,
                        }),
                        left,
                        right);

                case BinaryOp.Greater:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpCmp(prim switch
                        {
                            { IsFloat: true } => CmpOp.GtFloat,
                            { IsUnsignedInt: true } => CmpOp.GtUnsigned,
                            _ => CmpOp.GtSigned,
                        }),
                        left,
                        right);

                case BinaryOp.GreaterEqual:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpCmp(prim switch
                        {
                            { IsFloat: true } => CmpOp.GeFloat,
                            { IsUnsignedInt: true } => CmpOp.GeUnsigned,
                            _ => CmpOp.GeSigned,
                        }),
                        left,
                        right);

                case BinaryOp.And:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), left, right);

                case BinaryOp.Or:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Or), left, right);

                default:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.AddChecked), left, right);
            }
        }

        private PortRef LowerTupleIndex(TupleIndexExpr tupIdx)
        {
            var targetPort = LowerExpr(tupIdx.Target);
            var targetType = _owner.GetExprType(tupIdx.Target);
            var arity = targetType is TupleType tt ? tt.Elements.Count : Math.Max(tupIdx.Index + 1, 2);
            var parts = _builder.UnpackTuple(targetPort, arity);
            var safeIndex = Math.Clamp(tupIdx.Index, 0, arity - 1);
            for (var i = 0; i < arity; i++)
            {
                if (i != safeIndex)
                {
                    _builder.Erase(parts[i]);
                }
            }

            return parts[safeIndex];
        }

        private PortRef LowerStructConstruct(StructConstructExpr ctor)
        {
            var typeName = ctor.StructType is NamedTypeExpr named && named.Path.Count > 0
                ? named.Path[^1]
                : "AnonStruct";
            var sym = _owner.LookupTypeSymbol(typeName);
            var initByName = new Dictionary<string, Expr>(StringComparer.Ordinal);
            foreach (var f in ctor.Fields)
            {
                initByName[f.Name] = f.Value;
            }

            var fieldPorts = new List<PortRef>();
            if (sym is not null && sym.Fields.Count > 0)
            {
                foreach (var kv in sym.Fields)
                {
                    if (initByName.TryGetValue(kv.Key, out var expr))
                    {
                        var fieldVal = LowerExpr(expr);
                        fieldVal = WrapUnionValueIfNeeded(fieldVal, GetEffectiveExprType(expr), kv.Value.ResolvedType);
                        fieldPorts.Add(fieldVal);
                    }
                    else if (kv.Value.Declaration.DefaultValue is not null)
                    {
                        var defVal = LowerExpr(kv.Value.Declaration.DefaultValue);
                        defVal = WrapUnionValueIfNeeded(defVal, GetEffectiveExprType(kv.Value.Declaration.DefaultValue), kv.Value.ResolvedType);
                        fieldPorts.Add(defVal);
                    }
                    else
                    {
                        fieldPorts.Add(_builder.EmitLeaf(NodeDescriptor.ImmSingleton(0)));
                    }
                }
            }
            else
            {
                foreach (var f in ctor.Fields)
                {
                    fieldPorts.Add(LowerExpr(f.Value));
                }
            }

            var packed = _builder.PackTuple(fieldPorts);
            var tag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(sym?.QualifiedName ?? typeName)));
            _builder.AddWire(PortRef.Node(tag, PortSlot.Aux0), packed);
            return PortRef.Node(tag, PortSlot.Principal);
        }

        private PortRef LowerMemberAccess(MemberAccessExpr member)
        {
            var targetPort = LowerExpr(member.Target);
            var targetType = UnwrapMutBorrow(_owner.GetExprType(member.Target));
            if (targetType is NominalType nom)
            {
                var sym = _owner.LookupTypeSymbol(nom.QualifiedName);
                if (sym is not null && sym.Fields.ContainsKey(member.Member))
                {
                    if (sym.Kind == SymbolKind.Singleton && sym.Fields[member.Member].Declaration.DefaultValue is not null)
                    {
                        _builder.Erase(targetPort);
                        return LowerExpr(sym.Fields[member.Member].Declaration.DefaultValue!);
                    }

                    var fieldNames = sym.Fields.Keys.ToList();
                    var idx = fieldNames.IndexOf(member.Member);
                    return ProjectStructField(targetPort, sym.QualifiedName, idx, fieldNames.Count);
                }
            }

            // Generic projection via TAG for polymorphic/unknown member access.
            var tag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(member.Member)));
            _builder.AddWire(targetPort, PortRef.Node(tag, PortSlot.Principal));
            return PortRef.Node(tag, PortSlot.Aux0);
        }

        private PortRef LowerBorrowExpr(BorrowExpr borrow)
        {
            // For `borrow! x` or `borrow x`, pass the wire of `x` (returning updated wire on mutable calls).
            return LowerExpr(borrow.Target);
        }

        private PortRef LowerCall(CallExpr call)
        {
            // Built-in `Later()` linear promise constructor -> CON(slot, future) wire pair.
            if (call.Callee is IdentExpr { Name: "Later" })
            {
                var slot = _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
                var future = _builder.EmitLeaf(NodeDescriptor.ImmBool(false));
                return _builder.PackTuple([slot, future]);
            }

            // Direct named function call: `FnName(arg1 = ..., arg2 = ...)`
            if (call.Callee is IdentExpr fnIdent)
            {
                if (TryLowerDirectOrGenericOrExternCall(_currentNamespaceName, fnIdent.Name, call.Arguments, out var directPort))
                {
                    return directPort;
                }
            }

            // Method call or qualified imported namespace call: `target.Method(args...)` / `dep.Func(args...)`
            if (call.Callee is MemberAccessExpr ma)
            {
                if (ma.Target is IdentExpr qualIdent && TryLowerImportedNamespaceCall(qualIdent.Name, ma.Member, call.Arguments, out var importedPort))
                {
                    return importedPort;
                }

                return LowerMethodCall(ma, call.Arguments);
            }

            // Higher-order call via Lafont application CON(arg, result).
            var calleePort = LowerExpr(call.Callee);
            var argPorts = LowerCallArgs(call.Arguments, paramOrder: null);
            var packedArgs = _builder.PackTuple(argPorts);
            var apply = _builder.AddNode(NodeDescriptor.Con());
            _builder.AddWire(PortRef.Node(apply, PortSlot.Principal), calleePort);
            _builder.AddWire(PortRef.Node(apply, PortSlot.Aux0), packedArgs);
            return PortRef.Node(apply, PortSlot.Aux1);
        }

        private PortRef LowerDirectFunctionCall(string fnName, uint templateIdx, IReadOnlyList<CallArg> args)
        {
            FuncSymbol? funcSym = null;
            if (_owner._resolved is not null
                && _owner._resolved.Namespaces.TryGetValue(_owner._frontend.Ast.NamespaceName, out var ns))
            {
                ns.Functions.TryGetValue(fnName, out funcSym);
            }

            var paramTypes = funcSym?.ParameterTypes;
            var borrowMutTargets = new List<Expr>();
            var orderedArgs = ReorderArguments(args, paramTypes);
            var argPorts = new List<PortRef>(orderedArgs.Count);

            for (var i = 0; i < orderedArgs.Count; i++)
            {
                var arg = orderedArgs[i];
                if (arg.Value is BorrowExpr { IsMutable: true } b)
                {
                    borrowMutTargets.Add(b.Target);
                }

                var argPort = LowerExpr(arg.Value);
                if (paramTypes is not null && i < paramTypes.Count)
                {
                    argPort = WrapUnionValueIfNeeded(argPort, _owner.GetExprType(arg.Value), paramTypes[i].Type);
                }

                argPorts.Add(argPort);
            }

            var packed = _builder.PackTuple(argPorts);
            var rawResult = _builder.EmitRefCall(templateIdx, packed);

            if (borrowMutTargets.Count == 0)
            {
                return rawResult;
            }

            // Unpack return-threaded `(result, updatedBorrow0, ...)` and rebind mutated targets!
            var unpacked = _builder.UnpackTuple(rawResult, 1 + borrowMutTargets.Count);
            for (var i = 0; i < borrowMutTargets.Count; i++)
            {
                LowerAssignment(borrowMutTargets[i], unpacked[1 + i]);
            }

            return unpacked[0];
        }

        private PortRef LowerMethodCall(MemberAccessExpr ma, IReadOnlyList<CallArg> args)
        {
            var targetType = UnwrapMutBorrow(GetEffectiveExprType(ma.Target));

            // Zero-overhead typed systems intrinsics on integer, float, string, and Array primitives.
            if (VerdandiIntrinsics.TryResolve(targetType, ma.Member, out var intrinsic) && intrinsic is not null)
            {
                return LowerIntrinsicCall(intrinsic, ma.Target, targetType, args);
            }

            TypeSymbol? typeSym = targetType is NominalType nom ? _owner.LookupTypeSymbol(nom.QualifiedName) : null;

            // Handle `Later` promise methods (`Fill`, `Read`, `IsReady`) only when target is a `Later[T]` or untyped `Any`
            // (never hijack struct/singleton/actor methods like `Counter.Read()`).
            if (ma.Member is "Fill" or "Read" or "IsReady"
                && (targetType is NominalType { Kind: NominalKind.Later } or AnyType)
                && typeSym is null)
            {
                return LowerLaterMethodCall(ma, args);
            }

            // Monomorphized method call on a generic struct instantiation (e.g., `Box[u64].Get()`).
            if (targetType is NominalType genNom
                && typeSym is { Declaration: StructDecl genStructDecl }
                && HasTypeWhereParams(genStructDecl.WhereParams)
                && TryLowerMonomorphizedStructMethodCall(genNom, typeSym, genStructDecl, ma, args, out var monoMethodPort))
            {
                return monoMethodPort;
            }

            FuncSymbol? methodSym = null;
            typeSym?.Methods.TryGetValue(ma.Member, out methodSym);

            var receiverIsMut = methodSym?.Receiver == ReceiverMode.Mutable;
            var receiverIsConsume = methodSym?.Receiver == ReceiverMode.Consume;
            var returnThreadsSelf = receiverIsMut
                || (methodSym?.Receiver == ReceiverMode.ReadOnly && typeSym?.IsLinear == true);
            var isActor = typeSym?.Kind == SymbolKind.Actor;

            // Evaluate receiver: for return-threaded (`mut func` or read-only `func` on linear) or `consume func`,
            // take the binding's wire directly so we rebind it on return (or consume it on `consume func`).
            PortRef receiverPort;
            if ((returnThreadsSelf || receiverIsConsume) && ma.Target is IdentExpr recvIdent)
            {
                var binding = LookupBinding(recvIdent.Name);
                if (binding is not null && !binding.IsConsumed)
                {
                    receiverPort = binding.Port;
                    binding.IsConsumed = true;
                }
                else
                {
                    receiverPort = LowerExpr(ma.Target);
                }
            }
            else
            {
                receiverPort = LowerExpr(ma.Target);
            }

            var paramTypes = methodSym?.ParameterTypes;
            var orderedArgs = ReorderArguments(args, paramTypes);
            var borrowMutTargets = new List<Expr>();
            var argPorts = new List<PortRef>(orderedArgs.Count);
            for (var i = 0; i < orderedArgs.Count; i++)
            {
                var arg = orderedArgs[i];
                if (arg.Value is BorrowExpr { IsMutable: true } b)
                {
                    borrowMutTargets.Add(b.Target);
                }

                var argPort = LowerExpr(arg.Value);
                if (paramTypes is not null && i < paramTypes.Count)
                {
                    argPort = WrapUnionValueIfNeeded(argPort, GetEffectiveExprType(arg.Value), paramTypes[i].Type);
                }

                argPorts.Add(argPort);
            }

            if (isActor)
            {
                // Actor method call lowers via hardware SEND node using dense 0-based actor method index (no forged CAP literal!).
                var denseMethodIdx = typeSym is not null && _owner._actorMethodIndices.TryGetValue((typeSym.Name, ma.Member), out var mIdx)
                    ? mIdx
                    : 0u;
                var methodTag = _builder.EmitLeaf(NodeDescriptor.ImmU32(denseMethodIdx));
                var msgPayload = _builder.PackTuple([methodTag, _builder.PackTuple(argPorts)]);
                var send = _builder.AddNode(NodeDescriptor.Send());
                _builder.AddWire(PortRef.Node(send, PortSlot.Principal), receiverPort);
                _builder.AddWire(PortRef.Node(send, PortSlot.Aux0), msgPayload);
                var sendOut = PortRef.Node(send, PortSlot.Aux1);

                if (returnThreadsSelf)
                {
                    var dup = _builder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                    _builder.AddWire(sendOut, PortRef.Node(dup, PortSlot.Principal));
                    LowerAssignment(ma.Target, PortRef.Node(dup, PortSlot.Aux0));
                    return PortRef.Node(dup, PortSlot.Aux1);
                }

                return sendOut;
            }

            if (typeSym is not null)
            {
                var methodTplName = MakeMethodName(typeSym.Name, ma.Member);
                if (_owner._templateIndexByName.TryGetValue(methodTplName, out var methodIdx))
                {
                    return EmitResolvedMethodCall((uint)methodIdx, isExternal: false, ma.Target, receiverPort, argPorts, returnThreadsSelf, borrowMutTargets);
                }

                if (_owner._externalModules is not null
                    && _owner._externalModules.TryGet(typeSym.OwnerNamespace, methodTplName, out var extMethod))
                {
                    var importIdx = _owner.RegisterExternalImport(extMethod);
                    return EmitResolvedMethodCall(importIdx, isExternal: true, ma.Target, receiverPort, argPorts, returnThreadsSelf, borrowMutTargets);
                }
            }

            // Multi-implementation interface / existential dispatch (zero runtime vtables: specialized TAG switch!).
            if (TryLowerMultiImplInterfaceDispatch(targetType, ma.Member, ma.Target, receiverPort, argPorts, returnThreadsSelf, borrowMutTargets, out var ifacePort))
            {
                return ifacePort;
            }

            var fallbackPayload = _builder.PackTuple([receiverPort, .. argPorts]);
            var tag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(ma.Member)));
            _builder.AddWire(fallbackPayload, PortRef.Node(tag, PortSlot.Principal));
            return PortRef.Node(tag, PortSlot.Aux0);
        }

        private FunctionLoweringContext CreateChildContext(
            LinearTemplateBuilder builder,
            int templateIndex,
            string templateName,
            bool isInsideHandle,
            List<VarBinding>? statusEnvelopeBindings) =>
            new(
                _owner,
                builder,
                templateIndex,
                templateName,
                _ownerTypeName,
                _funcDecl,
                _returnThreadedParams,
                _expectedReturnType,
                isInsideHandle,
                statusEnvelopeBindings,
                _currentNamespaceName,
                _typeParamBindings);

        private PortRef LowerLaterMethodCall(MemberAccessExpr ma, IReadOnlyList<CallArg> args)
        {
            var promisePort = LowerExpr(ma.Target);
            if (ma.Member == "Fill")
            {
                var valPort = args.Count > 0
                    ? LowerExpr(args[0].Value)
                    : _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
                var send = _builder.AddNode(NodeDescriptor.Send());
                _builder.AddWire(PortRef.Node(send, PortSlot.Principal), promisePort);
                _builder.AddWire(PortRef.Node(send, PortSlot.Aux0), valPort);
                return PortRef.Node(send, PortSlot.Aux1);
            }

            var parts = _builder.UnpackTuple(promisePort, 2);
            if (ma.Member == "Read")
            {
                _builder.Erase(parts[1]);
                return parts[0];
            }

            // IsReady
            _builder.Erase(parts[0]);
            return parts[1];
        }

        private List<PortRef> LowerCallArgs(IReadOnlyList<CallArg> args, IReadOnlyList<(string Name, VerdandiType Type)>? paramOrder)
        {
            var ordered = ReorderArguments(args, paramOrder);
            var ports = new List<PortRef>(ordered.Count);
            foreach (var arg in ordered)
            {
                ports.Add(LowerExpr(arg.Value));
            }

            return ports;
        }

        private static IReadOnlyList<CallArg> ReorderArguments(
            IReadOnlyList<CallArg> args,
            IReadOnlyList<(string Name, VerdandiType Type)>? paramOrder)
        {
            if (paramOrder is null || paramOrder.Count == 0 || args.Count <= 1)
            {
                return args;
            }

            // Fast path: arguments already match parameter declaration order (zero allocations).
            if (args.Count == paramOrder.Count)
            {
                var inOrder = true;
                for (var i = 0; i < args.Count; i++)
                {
                    if (!string.IsNullOrEmpty(args[i].Name)
                        && !string.Equals(args[i].Name, paramOrder[i].Name, StringComparison.Ordinal))
                    {
                        inOrder = false;
                        break;
                    }
                }

                if (inOrder)
                {
                    return args;
                }
            }

            var byName = new Dictionary<string, CallArg>(args.Count, StringComparer.Ordinal);
            var unnamed = new List<CallArg>();
            foreach (var arg in args)
            {
                if (!string.IsNullOrEmpty(arg.Name))
                {
                    byName[arg.Name] = arg;
                }
                else
                {
                    unnamed.Add(arg);
                }
            }

            var ordered = new List<CallArg>(args.Count);
            var unnamedIdx = 0;
            foreach (var (pName, _) in paramOrder)
            {
                if (byName.TryGetValue(pName, out var namedArg))
                {
                    ordered.Add(namedArg);
                }
                else if (unnamedIdx < unnamed.Count)
                {
                    ordered.Add(unnamed[unnamedIdx++]);
                }
            }

            while (unnamedIdx < unnamed.Count)
            {
                ordered.Add(unnamed[unnamedIdx++]);
            }

            return ordered;
        }

        private PortRef LowerPerform(PerformExpr perform)
        {
            var errCode = _owner.GetOrCreateEffectErrorCode(perform.EffectName, perform.OpName);

            // Resolve effect operation parameter order so named arguments map to handler parameters by name.
            IReadOnlyList<(string Name, VerdandiType Type)>? opParams = null;
            var effSym = _owner.LookupTypeSymbol(perform.EffectName);
            if (effSym is not null && effSym.Operations.TryGetValue(perform.OpName, out var opSym))
            {
                opParams = opSym.ParameterTypes;
            }

            var orderedArgs = ReorderArguments(perform.Arguments, opParams);
            var argPorts = new List<PortRef>(orderedArgs.Count);
            foreach (var arg in orderedArgs)
            {
                argPorts.Add(LowerExpr(arg.Value));
            }

            // Execute all active defer & errdefer cleanup blocks in LIFO order before aborting.
            RunAllDefers(includeErrDefers: true);

            if (_isInsideHandle)
            {
                // Inside a `handle` catch boundary, emit an explicit tagged error envelope `(1, (errCode, args))`
                // so OpCmp/SWI dispatch never short-circuits or collides with normal integer values.
                var packedArgs = _builder.PackTuple(argPorts);
                return _builder.PackTuple([
                    _builder.EmitLeaf(NodeDescriptor.ImmU32(1)),
                    _builder.PackTuple([_builder.EmitLeaf(NodeDescriptor.ImmU32(errCode)), packedArgs]),
                ]);
            }

            foreach (var p in argPorts)
            {
                _builder.Erase(p);
            }

            return _builder.EmitLeaf(NodeDescriptor.Err(errCode));
        }

        private PortRef LowerHandle(HandleExpr handle)
        {
            // Both `handle ... on ... end` and `\` right-rail sugar parse to the exact same HandleExpr AST,
            // so lowering here guarantees byte-identical `.lbc` output for both forms!
            var (liveBindings, envIn) = CaptureLiveEnvironment();

            // 1. Lower the handled body into a child template emitting a tagged envelope:
            //    normal -> ((0, normalVal), liveOut)
            //    abort  -> ((1, (errCode, errArgs)), liveOut)
            var bodyName = _owner.AllocateChildTemplateName(_templateName, "handle_body");
            var bodyIdx = _owner.ReserveTemplate(bodyName);
            var bodyB = new LinearTemplateBuilder(bodyName, LinearTemplateRole.Handler, 2, PlacementHint.None, _templateIndex);
            var bodyCtx = new FunctionLoweringContext(
                _owner,
                bodyB,
                bodyIdx,
                bodyName,
                _ownerTypeName,
                funcDecl: null,
                returnThreadedParams: [],
                expectedReturnType: AnyType.Instance,
                isInsideHandle: true,
                statusEnvelopeBindings: null,
                currentNamespaceName: _currentNamespaceName,
                typeParamBindings: _typeParamBindings);

            var bodyEnvPorts = bodyB.UnpackTuple(PortRef.Root(0), liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                bodyCtx.Bind(liveBindings[i].Name, bodyEnvPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            var bodyRes = bodyCtx.LowerBlockStatements(handle.Body, runNormalDefersOnExit: true);
            var bodyLiveOut = bodyCtx.CollectLiveOutputs(liveBindings);
            bodyCtx.CloseAllScopes();

            // Inside handle_body, `ret` already wrapped as `(0, val)`, `perform` already wrapped as `(1, (errCode, args))`,
            // and handled callee/checked-div calls already return `(isErr, payload)` envelopes.
            var taggedEnvelope = (bodyRes.Kind == BlockExitKind.Fallthrough && !bodyRes.IsHandleEnvelope)
                ? bodyB.PackTuple([bodyB.EmitLeaf(NodeDescriptor.ImmU32(0)), bodyRes.Value])
                : bodyRes.Value;

            bodyB.AddWire(bodyB.PackTuple([taggedEnvelope, bodyLiveOut]), PortRef.Root(1));
            _owner._templates[bodyIdx] = bodyB.Build();

            // 2. Normal pass-through template (isErr == 0): root.0 = ((normalVal, bodyLiveOut), unusedCatchEnv) -> (normalVal, bodyLiveOut).
            var normalName = _owner.AllocateChildTemplateName(_templateName, "handle_ok");
            var normalPassIdx = _owner.ReserveTemplate(normalName);
            var normalB = new LinearTemplateBuilder(normalName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var normalParts = normalB.UnpackTuple(PortRef.Root(0), 2);
            normalB.Erase(normalParts[1]);
            normalB.AddWire(normalParts[0], PortRef.Root(1));
            _owner._templates[normalPassIdx] = normalB.Build();

            // 3. Build right-to-left SWI dispatch chain across ALL handle.Clauses (isErr == 1):
            //    input to error dispatcher is (((errCode, errArgs), bodyLiveOut), catchEnv).
            var unhandledIdx = EmitHandleUnhandledTemplate(liveBindings);
            var currentCatchIdx = unhandledIdx;
            for (var ci = handle.Clauses.Count - 1; ci >= 0; ci--)
            {
                var clause = handle.Clauses[ci];
                var clauseBodyIdx = EmitHandleClauseTemplate(ci, clause, liveBindings);
                var clauseErrCode = _owner.GetOrCreateEffectErrorCode(clause.EffectName, clause.OpName);
                currentCatchIdx = EmitHandleClauseSwitchTemplate(ci, clauseErrCode, clauseBodyIdx, currentCatchIdx);
            }

            // 4. Wire top-level tag switch: `SWI` on `isErrTag` (0 -> normalPassIdx, 1 -> currentCatchIdx).
            var dupEnv = _builder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            _builder.AddWire(envIn, PortRef.Node(dupEnv, PortSlot.Principal));

            var bodyOut = _builder.EmitRefCall((uint)bodyIdx, PortRef.Node(dupEnv, PortSlot.Aux0));
            var bodyParts = _builder.UnpackTuple(bodyOut, 2);
            var envParts = _builder.UnpackTuple(bodyParts[0], 2);
            var isErrTag = envParts[0];
            var payload = envParts[1];

            var dispatchInput = _builder.PackTuple([
                _builder.PackTuple([payload, bodyParts[1]]),
                PortRef.Node(dupEnv, PortSlot.Aux1),
            ]);

            var switched = _builder.EmitSwitchApply(
                isErrTag,
                _builder.EmitRefClosure((uint)normalPassIdx),
                _builder.EmitRefClosure((uint)currentCatchIdx),
                dispatchInput);

            var finalParts = _builder.UnpackTuple(switched, 2);
            RestoreLiveEnvironment(liveBindings, finalParts[1]);
            return finalParts[0];
        }

        private PortRef LowerHandledCheckedDivOrRem(BinaryExpr divExpr)
        {
            var left = LowerExpr(divExpr.Left);
            var right = LowerExpr(divExpr.Right);
            var leftType = _owner.GetExprType(divExpr.Left) as PrimitiveType;

            var dupRight = _builder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            _builder.AddWire(right, PortRef.Node(dupRight, PortSlot.Principal));

            var zero = leftType switch
            {
                { IsUnsignedInt: true } when leftType == PrimitiveType.U64 => _builder.EmitLeaf(NodeDescriptor.Num64U64(0)),
                { IsUnsignedInt: true } => _builder.EmitLeaf(NodeDescriptor.ImmU32(0)),
                { IsSignedInt: true } when leftType == PrimitiveType.I64 => _builder.EmitLeaf(NodeDescriptor.Num64I64(0)),
                _ => _builder.EmitLeaf(NodeDescriptor.ImmI32(0)),
            };

            var isZero = _builder.EmitBinaryOp(
                NodeDescriptor.OpCmp(CmpOp.Eq),
                PortRef.Node(dupRight, PortSlot.Aux0),
                zero);

            var okName = _owner.AllocateChildTemplateName(_templateName, "div_ok");
            var okIdx = _owner.ReserveTemplate(okName);
            var okB = new LinearTemplateBuilder(okName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var okParts = okB.UnpackTuple(PortRef.Root(0), 2);
            var opNode = (divExpr.Op, leftType) switch
            {
                (BinaryOp.Divide, { IsFloat: true }) => NodeDescriptor.OpFlt(FltOp.Div),
                (BinaryOp.Divide, { IsUnsignedInt: true }) => NodeDescriptor.OpInt(IntOp.UDivChecked),
                (BinaryOp.Divide, _) => NodeDescriptor.OpInt(IntOp.DivChecked),
                (_, { IsUnsignedInt: true }) => NodeDescriptor.OpInt(IntOp.URemChecked),
                _ => NodeDescriptor.OpInt(IntOp.RemChecked),
            };
            var quotient = okB.EmitBinaryOp(opNode, okParts[0], okParts[1]);
            okB.AddWire(okB.PackTuple([okB.EmitLeaf(NodeDescriptor.ImmU32(0)), quotient]), PortRef.Root(1));
            _owner._templates[okIdx] = okB.Build();

            var errName = _owner.AllocateChildTemplateName(_templateName, "div_zero");
            var errIdx = _owner.ReserveTemplate(errName);
            var errB = new LinearTemplateBuilder(errName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var errParts = errB.UnpackTuple(PortRef.Root(0), 2);
            errB.Erase(errParts[0]);
            errB.Erase(errParts[1]);
            var divZeroEnvelope = errB.PackTuple([
                errB.EmitLeaf(NodeDescriptor.ImmU32(1)),
                errB.PackTuple([errB.EmitLeaf(NodeDescriptor.ImmU32(ErrCodes.DivByZero)), errB.EmitLeaf(NodeDescriptor.ImmSingleton(0))]),
            ]);
            errB.AddWire(divZeroEnvelope, PortRef.Root(1));
            _owner._templates[errIdx] = errB.Build();

            return _builder.EmitSwitchApply(
                isZero,
                _builder.EmitRefClosure((uint)okIdx),
                _builder.EmitRefClosure((uint)errIdx),
                _builder.PackTuple([left, PortRef.Node(dupRight, PortSlot.Aux1)]));
        }

        private BlockLoweringResult LowerHandledLetContinuation(
            PortRef handledEnvelope,
            Pattern pattern,
            VerdandiType bindingType,
            IReadOnlyList<Stmt> parentStatements,
            int currentStmtIndex,
            bool runNormalDefersOnExit)
        {
            var envParts = _builder.UnpackTuple(handledEnvelope, 2);
            var isErrPort = envParts[0];
            var payloadPort = envParts[1];

            var (liveBindings, envIn) = CaptureLiveEnvironment();
            var activeDefers = SnapshotActiveDefers();
            ClearActiveDefers();

            var remainingStmts = currentStmtIndex + 1 < parentStatements.Count
                ? parentStatements.Skip(currentStmtIndex + 1).ToList()
                : [];

            // Normal branch (isErr == 0): bind pattern to payload, run remaining statements, return (envelope, liveOut).
            var okName = _owner.AllocateChildTemplateName(_templateName, "hlet_ok");
            var okIdx = _owner.ReserveTemplate(okName);
            var okB = new LinearTemplateBuilder(okName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var okCtx = CreateChildContext(okB, okIdx, okName, isInsideHandle: true, _statusEnvelopeBindings);

            var okIn = okB.UnpackTuple(PortRef.Root(0), 2);
            var okEnvPorts = okB.UnpackTuple(okIn[1], liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                okCtx.Bind(liveBindings[i].Name, okEnvPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            foreach (var d in activeDefers)
            {
                okCtx.CurrentScope.Defers.Add(d);
            }

            okCtx.BindPattern(pattern, okIn[0], bindingType);
            var okRes = okCtx.LowerBlockStatements(remainingStmts, runNormalDefersOnExit);
            var okVal = okRes.Value;
            if (okRes.AlreadyPackedWithReturnThreads && _returnThreadedParams.Count > 0)
            {
                var unpacked = okB.UnpackTuple(okVal, 1 + _returnThreadedParams.Count);
                okVal = unpacked[0];
                for (var tIdx = 0; tIdx < _returnThreadedParams.Count; tIdx++)
                {
                    var rtName = _returnThreadedParams[tIdx];
                    var liveMatch = liveBindings.Find(b => string.Equals(b.Name, rtName, StringComparison.Ordinal));
                    if (liveMatch is not null)
                    {
                        okCtx.Bind(rtName, unpacked[1 + tIdx], liveMatch.Type, liveMatch.IsLinear);
                    }
                    else
                    {
                        okB.Erase(unpacked[1 + tIdx]);
                    }
                }
            }

            var okLiveOut = okCtx.CollectLiveOutputs(liveBindings);
            okCtx.CloseAllScopes();
            var okEnvelope = (okRes.Kind == BlockExitKind.Fallthrough && !okRes.IsHandleEnvelope)
                ? okB.PackTuple([okB.EmitLeaf(NodeDescriptor.ImmU32(0)), okVal])
                : okVal;
            okB.AddWire(okB.PackTuple([okEnvelope, okLiveOut]), PortRef.Root(1));
            _owner._templates[okIdx] = okB.Build();

            // Abort branch (isErr == 1): run defers + errdefers, propagate (1, errPayload), return liveOut.
            var abortName = _owner.AllocateChildTemplateName(_templateName, "hlet_abort");
            var abortIdx = _owner.ReserveTemplate(abortName);
            var abortB = new LinearTemplateBuilder(abortName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var abortCtx = CreateChildContext(abortB, abortIdx, abortName, isInsideHandle: true, _statusEnvelopeBindings);

            var abortIn = abortB.UnpackTuple(PortRef.Root(0), 2);
            var abortEnvPorts = abortB.UnpackTuple(abortIn[1], liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                abortCtx.Bind(liveBindings[i].Name, abortEnvPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            foreach (var d in activeDefers)
            {
                abortCtx.CurrentScope.Defers.Add(d);
            }

            abortCtx.RunAllDefers(includeErrDefers: true);
            var abortLiveOut = abortCtx.CollectLiveOutputs(liveBindings);
            abortCtx.CloseAllScopes();
            var abortEnvelope = abortB.PackTuple([abortB.EmitLeaf(NodeDescriptor.ImmU32(1)), abortIn[0]]);
            abortB.AddWire(abortB.PackTuple([abortEnvelope, abortLiveOut]), PortRef.Root(1));
            _owner._templates[abortIdx] = abortB.Build();

            var switched = _builder.EmitSwitchApply(
                isErrPort,
                _builder.EmitRefClosure((uint)okIdx),
                _builder.EmitRefClosure((uint)abortIdx),
                _builder.PackTuple([payloadPort, envIn]));

            var outParts = _builder.UnpackTuple(switched, 2);
            RestoreLiveEnvironment(liveBindings, outParts[1]);
            return new BlockLoweringResult(
                BlockExitKind.Fallthrough,
                outParts[0],
                AlreadyPackedWithReturnThreads: false,
                IsHandleEnvelope: true);
        }

        private int EmitHandleUnhandledTemplate(List<VarBinding> liveBindings)
        {
            var name = _owner.AllocateChildTemplateName(_templateName, "handle_unhandled");
            var idx = _owner.ReserveTemplate(name);
            var b = new LinearTemplateBuilder(name, LinearTemplateRole.Handler, 2, PlacementHint.None, _templateIndex);
            var outer = b.UnpackTuple(PortRef.Root(0), 2);
            var payloadAndLive = b.UnpackTuple(outer[0], 2);
            b.Erase(payloadAndLive[1]);
            PortRef errVal;
            if (_isInsideHandle)
            {
                // Re-wrap for enclosing handle.
                errVal = b.PackTuple([b.EmitLeaf(NodeDescriptor.ImmU32(1)), payloadAndLive[0]]);
            }
            else
            {
                b.Erase(payloadAndLive[0]);
                errVal = b.EmitLeaf(NodeDescriptor.Err(ErrCodes.UserBase));
            }

            b.AddWire(b.PackTuple([errVal, outer[1]]), PortRef.Root(1));
            _owner._templates[idx] = b.Build();
            return idx;
        }

        private int EmitHandleClauseTemplate(int clauseIndex, HandleClause clause, List<VarBinding> liveBindings)
        {
            var name = _owner.AllocateChildTemplateName(_templateName, string.Create(CultureInfo.InvariantCulture, $"handle_clause_{clauseIndex}"));
            var idx = _owner.ReserveTemplate(name);
            var catchB = new LinearTemplateBuilder(name, LinearTemplateRole.Handler, 2, PlacementHint.None, _templateIndex);
            var catchCtx = new FunctionLoweringContext(
                _owner,
                catchB,
                idx,
                name,
                _ownerTypeName,
                funcDecl: null,
                returnThreadedParams: [],
                expectedReturnType: AnyType.Instance,
                isInsideHandle: _isInsideHandle,
                statusEnvelopeBindings: null,
                currentNamespaceName: _currentNamespaceName,
                typeParamBindings: _typeParamBindings);

            // root.0 = (((errCode, errArgs), bodyLiveOut), catchEnv)
            var outer = catchB.UnpackTuple(PortRef.Root(0), 2);
            var payloadAndLive = catchB.UnpackTuple(outer[0], 2);
            catchB.Erase(payloadAndLive[1]);
            var errPair = catchB.UnpackTuple(payloadAndLive[0], 2);
            catchB.Erase(errPair[0]); // errCode already matched

            var catchEnvPorts = catchB.UnpackTuple(outer[1], liveBindings.Count);
            for (var i = 0; i < liveBindings.Count; i++)
            {
                catchCtx.Bind(liveBindings[i].Name, catchEnvPorts[i], liveBindings[i].Type, liveBindings[i].IsLinear);
            }

            var argPorts = catchB.UnpackTuple(errPair[1], clause.ParamNames.Count);
            for (var i = 0; i < clause.ParamNames.Count; i++)
            {
                catchCtx.Bind(clause.ParamNames[i], argPorts[i], AnyType.Instance, isLinear: false);
            }

            var handlerRes = catchCtx.LowerBlockStatements(clause.Body, runNormalDefersOnExit: true);
            var catchLiveOut = catchCtx.CollectLiveOutputs(liveBindings);
            catchCtx.CloseAllScopes();
            catchB.AddWire(catchB.PackTuple([handlerRes.Value, catchLiveOut]), PortRef.Root(1));
            _owner._templates[idx] = catchB.Build();
            return idx;
        }

        private int EmitHandleClauseSwitchTemplate(int clauseIndex, ushort clauseErrCode, int matchClauseIdx, int nextClauseIdx)
        {
            var name = _owner.AllocateChildTemplateName(_templateName, string.Create(CultureInfo.InvariantCulture, $"handle_swi_{clauseIndex}"));
            var idx = _owner.ReserveTemplate(name);
            var b = new LinearTemplateBuilder(name, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);

            // root.0 = (((errCode, errArgs), bodyLiveOut), catchEnv)
            var outer = b.UnpackTuple(PortRef.Root(0), 2);
            var payloadAndLive = b.UnpackTuple(outer[0], 2);
            var errPair = b.UnpackTuple(payloadAndLive[0], 2);

            var dupCode = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(errPair[0], PortRef.Node(dupCode, PortSlot.Principal));

            var isMatch = b.EmitBinaryOp(
                NodeDescriptor.OpCmp(CmpOp.Eq),
                PortRef.Node(dupCode, PortSlot.Aux0),
                b.EmitLeaf(NodeDescriptor.ImmU32(clauseErrCode)));

            var forwarded = b.PackTuple([
                b.PackTuple([b.PackTuple([PortRef.Node(dupCode, PortSlot.Aux1), errPair[1]]), payloadAndLive[1]]),
                outer[1],
            ]);

            var outPort = b.EmitSwitchApply(
                isMatch,
                b.EmitRefClosure((uint)nextClauseIdx),
                b.EmitRefClosure((uint)matchClauseIdx),
                forwarded);
            b.AddWire(outPort, PortRef.Root(1));
            _owner._templates[idx] = b.Build();
            return idx;
        }

        private VarBinding? LookupBinding(string name)
        {
            for (var s = _scopes.Count - 1; s >= 0; s--)
            {
                if (_scopes[s].ByName.TryGetValue(name, out var binding))
                {
                    return binding;
                }
            }

            return null;
        }

        private static VerdandiType UnwrapMutBorrow(VerdandiType type) => type switch
        {
            MutType m => UnwrapMutBorrow(m.Inner),
            BorrowType b => UnwrapMutBorrow(b.Inner),
            _ => type,
        };
    }
}
