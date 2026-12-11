using System.Globalization;
using System.Text;
using Laeradr.Isa.Model;
using Verdandi.Frontend.Parser;
using Verdandi.Frontend.Resolver;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Compiler.Linearize;

public sealed partial class VerdandiLinearizer
{
    private static bool HasTypeWhereParams(IReadOnlyList<WhereClauseItem> whereParams)
    {
        for (var i = 0; i < whereParams.Count; i++)
        {
            if (whereParams[i] is TypeWhereParam)
            {
                return true;
            }
        }

        return false;
    }

    private static string MakeFunctionTemplateName(string namespaceName, string funcName, bool isEntryUnit) =>
        isEntryUnit ? SanitizeName(funcName) : $"{SanitizeName(namespaceName)}__{SanitizeName(funcName)}";

    private uint RegisterExternalImport(ExternalTemplateRef extRef)
    {
        var key = (extRef.ModuleHash, extRef.MemberIndex, (string?)extRef.Alias);
        if (_importIndexByKey.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var idx = checked((uint)_imports.Count);
        _imports.Add(new ImportEntry(extRef.ModuleHash, extRef.MemberIndex, extRef.Alias));
        _importIndexByKey[key] = idx;
        return idx;
    }

    private uint RegisterExternLasmImport(string targetName)
    {
        if (_externalModules is not null && _externalModules.TryGetExternLasm(targetName, out var resolved))
        {
            return RegisterExternalImport(resolved);
        }

        // Unresolved link-time `@tcb_*` import: emit ContentHash.Zero so LbcLinker strictly enforces
        // SHA-256 pinning for all non-zero hashes and only resolves alias-only imports with Zero hash.
        return RegisterExternalImport(new ExternalTemplateRef(ContentHash.Zero, 0u, targetName));
    }

    private uint GetOrCreateByteChunk(ReadOnlySpan<byte> rawBytes)
    {
        var alignedLen = Math.Max(
            ConstantChunk.AlignmentBytes,
            ((rawBytes.Length + ConstantChunk.AlignmentBytes - 1) / ConstantChunk.AlignmentBytes) * ConstantChunk.AlignmentBytes);
        var buffer = new byte[alignedLen];
        rawBytes.CopyTo(buffer);

        var hash = ContentHash.ComputeSha256(buffer);
        if (_chunkIndexByHash.TryGetValue(hash, out var existing))
        {
            return existing;
        }

        var idx = checked((uint)_chunks.Count);
        var chunkName = string.Create(CultureInfo.InvariantCulture, $"b{idx}");
        _chunks.Add(new ConstantChunk(hash, buffer, chunkName));
        _chunkIndexByHash[hash] = idx;
        return idx;
    }

    private static VerdandiType SubstituteTypeParams(VerdandiType type, IReadOnlyDictionary<string, VerdandiType> bindings)
    {
        if (bindings.Count == 0)
        {
            return type;
        }

        return type switch
        {
            TypeVarType tv when bindings.TryGetValue(tv.Name, out var rep) => rep,
            MutType m => new MutType(SubstituteTypeParams(m.Inner, bindings)),
            BorrowType b => new BorrowType(SubstituteTypeParams(b.Inner, bindings), b.IsMutable),
            TupleType t => new TupleType([.. t.Elements.Select(e => SubstituteTypeParams(e, bindings))]),
            UnionType u => new UnionType([.. u.Clauses.Select(c => SubstituteTypeParams(c, bindings))]),
            IntersectionType i => new IntersectionType([.. i.Atoms.Select(a => SubstituteTypeParams(a, bindings))]),
            NominalType n when n.Args.Count > 0 => new NominalType(
                n.QualifiedName,
                n.Kind,
                n.IsDeclaredLinear,
                [.. n.Args.Select(a => a.TypeValue is not null ? TypeArg.FromType(SubstituteTypeParams(a.TypeValue, bindings)) : a)]),
            _ => type,
        };
    }

    private static void InferConcreteTypeBindings(
        VerdandiType paramType,
        VerdandiType actualType,
        Dictionary<string, VerdandiType> inferred)
    {
        var unwrappedActual = actualType switch
        {
            MutType m => m.Inner,
            BorrowType b => b.Inner,
            _ => actualType,
        };

        switch (paramType)
        {
            case TypeVarType tv:
                inferred.TryAdd(tv.Name, unwrappedActual);
                break;
            case BorrowType pb when actualType is BorrowType ab:
                InferConcreteTypeBindings(pb.Inner, ab.Inner, inferred);
                break;
            case MutType pm when actualType is MutType am:
                InferConcreteTypeBindings(pm.Inner, am.Inner, inferred);
                break;
            case TupleType pt when unwrappedActual is TupleType at && pt.Elements.Count == at.Elements.Count:
                for (var i = 0; i < pt.Elements.Count; i++)
                {
                    InferConcreteTypeBindings(pt.Elements[i], at.Elements[i], inferred);
                }

                break;
            case NominalType pn when unwrappedActual is NominalType an && pn.Args.Count == an.Args.Count:
                for (var i = 0; i < pn.Args.Count; i++)
                {
                    if (pn.Args[i].TypeValue is not null && an.Args[i].TypeValue is not null)
                    {
                        InferConcreteTypeBindings(pn.Args[i].TypeValue!, an.Args[i].TypeValue!, inferred);
                    }
                }

                break;
        }
    }

    private static string BuildMonomorphizedName(string baseName, IReadOnlyList<WhereClauseItem> whereParams, IReadOnlyDictionary<string, VerdandiType> bindings)
    {
        var sb = new StringBuilder(baseName.Length + 32);
        sb.Append(SanitizeName(baseName));
        sb.Append("__mono");
        foreach (var wp in whereParams)
        {
            if (wp is TypeWhereParam tp && bindings.TryGetValue(tp.Name, out var concrete))
            {
                sb.Append("__").Append(SanitizeName(concrete.CanonicalKey));
            }
        }

        return sb.ToString();
    }

    private int GetOrEmitMonomorphizedFunction(
        string namespaceName,
        FuncDecl fn,
        IReadOnlyDictionary<string, VerdandiType> bindings)
    {
        var isEntryUnit = string.Equals(namespaceName, _targetUnit.NamespaceName, StringComparison.Ordinal);
        var baseName = MakeFunctionTemplateName(namespaceName, fn.Name, isEntryUnit);
        var monoName = BuildMonomorphizedName(baseName, fn.WhereParams, bindings);

        if (_monomorphizedTemplates.TryGetValue(monoName, out var existing))
        {
            return existing;
        }

        var idx = ReserveTemplate(monoName);
        _monomorphizedTemplates[monoName] = idx;
        LowerFunction(
            templateIndex: idx,
            templateName: monoName,
            role: LinearTemplateRole.Function,
            ownerTypeName: null,
            ownerAnnotations: [],
            fn: fn,
            isInsideHandle: false,
            currentNamespaceName: namespaceName,
            typeParamBindings: bindings);
        return idx;
    }

    private int GetOrEmitMonomorphizedStructMethod(
        string namespaceName,
        StructDecl structDecl,
        FuncDecl methodDecl,
        IReadOnlyDictionary<string, VerdandiType> bindings)
    {
        var isEntryUnit = string.Equals(namespaceName, _targetUnit.NamespaceName, StringComparison.Ordinal);
        var rawMethodName = MakeMethodName(structDecl.Name, methodDecl.Name);
        var baseName = isEntryUnit ? rawMethodName : $"{SanitizeName(namespaceName)}__{rawMethodName}";
        List<WhereClauseItem> combinedWhere = [.. structDecl.WhereParams, .. methodDecl.WhereParams];
        var monoName = BuildMonomorphizedName(baseName, combinedWhere, bindings);

        if (_monomorphizedTemplates.TryGetValue(monoName, out var existing))
        {
            return existing;
        }

        var idx = ReserveTemplate(monoName);
        _monomorphizedTemplates[monoName] = idx;
        LowerFunction(
            templateIndex: idx,
            templateName: monoName,
            role: LinearTemplateRole.Method,
            ownerTypeName: structDecl.Name,
            ownerAnnotations: structDecl.Annotations,
            fn: methodDecl,
            isInsideHandle: false,
            currentNamespaceName: namespaceName,
            typeParamBindings: bindings);
        return idx;
    }

    private sealed partial class FunctionLoweringContext
    {
        private VerdandiType GetEffectiveExprType(Expr expr)
        {
            var raw = _owner.GetExprType(expr);
            return _typeParamBindings is not null && _typeParamBindings.Count > 0
                ? SubstituteTypeParams(raw, _typeParamBindings)
                : raw;
        }

        private bool TryLowerDirectOrGenericOrExternCall(
            string nsName,
            string funcName,
            IReadOnlyList<CallArg> args,
            out PortRef result)
        {
            // 1. Check `extern lasm` declarations in this namespace.
            if (_owner._funcDeclsByQualifiedName.TryGetValue($"{nsName}.{funcName}", out var qualifiedEntry)
                && qualifiedEntry.Decl.ExternLasmTarget is { } lasmTarget)
            {
                var importIdx = _owner.RegisterExternLasmImport(lasmTarget);
                result = LowerCallWithTarget(
                    nsName,
                    funcName,
                    targetIdx: importIdx,
                    isExternal: true,
                    args: args);
                return true;
            }

            // 2. Check generic functions requiring compile-time monomorphization.
            if (_owner._funcDeclsByQualifiedName.TryGetValue($"{nsName}.{funcName}", out var fnEntry)
                && HasTypeWhereParams(fnEntry.Decl.WhereParams))
            {
                var inferred = InferCallTypeBindings(nsName, funcName, args);
                if (inferred.Count > 0)
                {
                    var monoIdx = _owner.GetOrEmitMonomorphizedFunction(nsName, fnEntry.Decl, inferred);
                    result = LowerCallWithTarget(
                        nsName,
                        funcName,
                        targetIdx: (uint)monoIdx,
                        isExternal: false,
                        args: args);
                    return true;
                }
            }

            // 3. Regular local function in current namespace.
            var isEntryUnit = string.Equals(nsName, _owner._targetUnit.NamespaceName, StringComparison.Ordinal);
            var localName = MakeFunctionTemplateName(nsName, funcName, isEntryUnit);
            if (_owner._templateIndexByName.TryGetValue(localName, out var localIdx))
            {
                result = LowerCallWithTarget(nsName, funcName, (uint)localIdx, isExternal: false, args);
                return true;
            }

            // 4. Fallback to unsanitized/short name in template index.
            var shortName = SanitizeName(funcName);
            if (_owner._templateIndexByName.TryGetValue(shortName, out var shortIdx))
            {
                result = LowerCallWithTarget(nsName, funcName, (uint)shortIdx, isExternal: false, args);
                return true;
            }

            result = default;
            return false;
        }

        private bool TryLowerImportedNamespaceCall(
            string qualifier,
            string memberName,
            IReadOnlyList<CallArg> args,
            out PortRef result)
        {
            if (_owner._resolved is null
                || !_owner._resolved.Namespaces.TryGetValue(_currentNamespaceName, out var currentNs)
                || !currentNs.Imports.TryGetValue(qualifier, out var importedNs))
            {
                result = default;
                return false;
            }

            var targetNsName = importedNs.Name;

            // External `extern lasm` function imported from another namespace (e.g. `io.TcbSend`).
            if (_owner._funcDeclsByQualifiedName.TryGetValue($"{targetNsName}.{memberName}", out var fnEntry))
            {
                if (fnEntry.Decl.ExternLasmTarget is { } lasmTarget)
                {
                    var importIdx = _owner.RegisterExternLasmImport(lasmTarget);
                    result = LowerCallWithTarget(targetNsName, memberName, importIdx, isExternal: true, args);
                    return true;
                }

                // Generic function in imported namespace -> monomorphize into current container.
                if (HasTypeWhereParams(fnEntry.Decl.WhereParams))
                {
                    var inferred = InferCallTypeBindings(targetNsName, memberName, args);
                    if (inferred.Count > 0)
                    {
                        var monoIdx = _owner.GetOrEmitMonomorphizedFunction(targetNsName, fnEntry.Decl, inferred);
                        result = LowerCallWithTarget(targetNsName, memberName, (uint)monoIdx, isExternal: false, args);
                        return true;
                    }
                }
            }

            // Separate-module compilation: resolve via ExternalModuleRegistry -> RefTarget.ExternalImport!
            if (_owner._externalModules is not null
                && _owner._externalModules.TryGet(targetNsName, memberName, out var extRef))
            {
                var importIdx = _owner.RegisterExternalImport(extRef);
                result = LowerCallWithTarget(targetNsName, memberName, importIdx, isExternal: true, args);
                return true;
            }

            // Single-container multi-namespace compilation: resolve local template directly.
            var isTargetEntry = string.Equals(targetNsName, _owner._targetUnit.NamespaceName, StringComparison.Ordinal);
            var tplName = MakeFunctionTemplateName(targetNsName, memberName, isTargetEntry);
            if (_owner._templateIndexByName.TryGetValue(tplName, out var localIdx))
            {
                result = LowerCallWithTarget(targetNsName, memberName, (uint)localIdx, isExternal: false, args);
                return true;
            }

            result = default;
            return false;
        }

        private Dictionary<string, VerdandiType> InferCallTypeBindings(
            string nsName,
            string funcName,
            IReadOnlyList<CallArg> args)
        {
            var inferred = new Dictionary<string, VerdandiType>(StringComparer.Ordinal);
            if (_owner._resolved is null
                || !_owner._resolved.Namespaces.TryGetValue(nsName, out var ns)
                || !ns.Functions.TryGetValue(funcName, out var fnSym))
            {
                return inferred;
            }

            var orderedArgs = ReorderArguments(args, fnSym.ParameterTypes);
            for (var i = 0; i < Math.Min(orderedArgs.Count, fnSym.ParameterTypes.Count); i++)
            {
                var actual = GetEffectiveExprType(orderedArgs[i].Value);
                InferConcreteTypeBindings(fnSym.ParameterTypes[i].Type, actual, inferred);
            }

            return inferred;
        }

        private PortRef LowerCallWithTarget(
            string nsName,
            string funcName,
            uint targetIdx,
            bool isExternal,
            IReadOnlyList<CallArg> args)
        {
            FuncSymbol? funcSym = null;
            if (_owner._resolved is not null
                && _owner._resolved.Namespaces.TryGetValue(nsName, out var ns))
            {
                ns.Functions.TryGetValue(funcName, out funcSym);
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
                    argPort = WrapUnionValueIfNeeded(argPort, GetEffectiveExprType(arg.Value), paramTypes[i].Type);
                }

                argPorts.Add(argPort);
            }

            var packed = _builder.PackTuple(argPorts);
            var rawResult = isExternal
                ? _builder.EmitExternalRefCall(targetIdx, packed)
                : _builder.EmitRefCall(targetIdx, packed);

            if (borrowMutTargets.Count == 0)
            {
                return rawResult;
            }

            var unpacked = _builder.UnpackTuple(rawResult, 1 + borrowMutTargets.Count);
            for (var i = 0; i < borrowMutTargets.Count; i++)
            {
                LowerAssignment(borrowMutTargets[i], unpacked[1 + i]);
            }

            return unpacked[0];
        }

        private bool TryLowerMonomorphizedStructMethodCall(
            NominalType receiverNom,
            TypeSymbol typeSym,
            StructDecl structDecl,
            MemberAccessExpr ma,
            IReadOnlyList<CallArg> args,
            out PortRef result)
        {
            FuncDecl? methodDecl = structDecl.Methods.FirstOrDefault(m => string.Equals(m.Name, ma.Member, StringComparison.Ordinal));
            if (methodDecl is null)
            {
                foreach (var impl in structDecl.ImplementsBlocks)
                {
                    methodDecl = impl.Methods.FirstOrDefault(m => string.Equals(m.Name, ma.Member, StringComparison.Ordinal));
                    if (methodDecl is not null)
                    {
                        break;
                    }
                }
            }

            if (methodDecl is null || methodDecl.Body is null)
            {
                result = default;
                return false;
            }

            var bindings = new Dictionary<string, VerdandiType>(StringComparer.Ordinal);
            for (var i = 0; i < Math.Min(structDecl.WhereParams.Count, receiverNom.Args.Count); i++)
            {
                if (structDecl.WhereParams[i] is TypeWhereParam tp && receiverNom.Args[i].TypeValue is not null)
                {
                    bindings[tp.Name] = receiverNom.Args[i].TypeValue!;
                }
            }

            var monoIdx = _owner.GetOrEmitMonomorphizedStructMethod(typeSym.OwnerNamespace, structDecl, methodDecl, bindings);

            typeSym.Methods.TryGetValue(ma.Member, out var methodSym);
            var returnThreadsSelf = methodSym?.Receiver == ReceiverMode.Mutable
                || (methodSym?.Receiver == ReceiverMode.ReadOnly && typeSym.IsLinear);
            var receiverIsConsume = methodSym?.Receiver == ReceiverMode.Consume;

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
                if (orderedArgs[i].Value is BorrowExpr { IsMutable: true } b)
                {
                    borrowMutTargets.Add(b.Target);
                }

                argPorts.Add(LowerExpr(orderedArgs[i].Value));
            }

            result = EmitResolvedMethodCall((uint)monoIdx, isExternal: false, ma.Target, receiverPort, argPorts, returnThreadsSelf, borrowMutTargets);
            return true;
        }

        private PortRef EmitResolvedMethodCall(
            uint targetIdx,
            bool isExternal,
            Expr targetExpr,
            PortRef receiverPort,
            List<PortRef> argPorts,
            bool returnThreadsSelf,
            List<Expr> borrowMutTargets)
        {
            var allArgs = new List<PortRef>(1 + argPorts.Count) { receiverPort };
            allArgs.AddRange(argPorts);
            var packed = _builder.PackTuple(allArgs);
            var rawResult = isExternal
                ? _builder.EmitExternalRefCall(targetIdx, packed)
                : _builder.EmitRefCall(targetIdx, packed);

            var threadedCount = (returnThreadsSelf ? 1 : 0) + borrowMutTargets.Count;
            if (threadedCount == 0)
            {
                return rawResult;
            }

            var unpacked = _builder.UnpackTuple(rawResult, 1 + threadedCount);
            var nextIdx = 1;
            if (returnThreadsSelf)
            {
                LowerAssignment(targetExpr, unpacked[nextIdx++]);
            }

            for (var i = 0; i < borrowMutTargets.Count; i++)
            {
                LowerAssignment(borrowMutTargets[i], unpacked[nextIdx++]);
            }

            return unpacked[0];
        }

        /// <summary>
        /// Zero-vtable compile-time specialization for interface / existential method dispatch.
        /// Resolves all concrete types implementing the target interface (both local and imported)
        /// and emits direct unpacked dispatch (for 1 implementer) or a specialized TAG switch chain.
        /// </summary>
        private bool TryLowerMultiImplInterfaceDispatch(
            VerdandiType targetType,
            string methodName,
            Expr targetExpr,
            PortRef receiverPort,
            List<PortRef> argPorts,
            bool returnThreadsSelf,
            List<Expr> borrowMutTargets,
            out PortRef result)
        {
            var candidates = CollectConcreteImplementers(targetType, methodName);
            if (candidates.Count == 0)
            {
                result = default;
                return false;
            }

            var isExistentialInterface = UnwrapMutBorrow(targetType) is NominalType { Kind: NominalKind.Interface };
            var threadedCount = (returnThreadsSelf ? 1 : 0) + borrowMutTargets.Count;

            PortRef rawResult;
            if (candidates.Count == 1)
            {
                var cand = candidates[0];
                if (isExistentialInterface)
                {
                    // Existential receiver is `(typeTagId, actualReceiver)`.
                    var recvPair = _builder.UnpackTuple(receiverPort, 2);
                    var allArgs = new List<PortRef>(1 + argPorts.Count) { recvPair[1] };
                    allArgs.AddRange(argPorts);
                    var callOut = cand.IsExternal
                        ? _builder.EmitExternalRefCall(cand.TargetIdx, _builder.PackTuple(allArgs))
                        : _builder.EmitRefCall(cand.TargetIdx, _builder.PackTuple(allArgs));

                    if (returnThreadsSelf)
                    {
                        var unpacked = _builder.UnpackTuple(callOut, 1 + threadedCount);
                        var rewrappedSelf = _builder.PackTuple([recvPair[0], unpacked[1]]);
                        LowerAssignment(targetExpr, rewrappedSelf);
                        for (var i = 0; i < borrowMutTargets.Count; i++)
                        {
                            LowerAssignment(borrowMutTargets[i], unpacked[2 + i]);
                        }

                        result = unpacked[0];
                        return true;
                    }

                    _builder.Erase(recvPair[0]);
                    rawResult = callOut;
                }
                else
                {
                    var allArgs = new List<PortRef>(1 + argPorts.Count) { receiverPort };
                    allArgs.AddRange(argPorts);
                    rawResult = cand.IsExternal
                        ? _builder.EmitExternalRefCall(cand.TargetIdx, _builder.PackTuple(allArgs))
                        : _builder.EmitRefCall(cand.TargetIdx, _builder.PackTuple(allArgs));
                }
            }
            else
            {
                // Emit zero-vtable specialized TAG dispatch chain across all concrete implementers!
                var env = _builder.PackTuple([receiverPort, .. argPorts]);
                var dispatchIdx = EmitInterfaceDispatchChain(methodName, candidates, 1 + argPorts.Count, returnThreadsSelf, borrowMutTargets.Count);
                rawResult = _builder.EmitRefCall((uint)dispatchIdx, env);
            }

            if (threadedCount == 0)
            {
                result = rawResult;
                return true;
            }

            var unpackedRes = _builder.UnpackTuple(rawResult, 1 + threadedCount);
            var nextIdx = 1;
            if (returnThreadsSelf)
            {
                LowerAssignment(targetExpr, unpackedRes[nextIdx++]);
            }

            for (var i = 0; i < borrowMutTargets.Count; i++)
            {
                LowerAssignment(borrowMutTargets[i], unpackedRes[nextIdx++]);
            }

            result = unpackedRes[0];
            return true;
        }

        private List<(uint TypeTagId, uint TargetIdx, bool IsExternal)> CollectConcreteImplementers(VerdandiType targetType, string methodName)
        {
            var results = new List<(uint TypeTagId, uint TargetIdx, bool IsExternal)>();
            var seen = new HashSet<(bool IsExternal, uint TargetIdx)>();

            // Determine interface name filter if targetType is an Interface or bounded TypeVar.
            string? requiredIfaceQualifiedName = targetType switch
            {
                NominalType { Kind: NominalKind.Interface } iface => iface.QualifiedName,
                TypeVarType { UpperBound: NominalType { Kind: NominalKind.Interface } bIface } => bIface.QualifiedName,
                _ => null,
            };

            if (_owner._resolved is not null)
            {
                foreach (var sym in _owner._typesByQualifiedName.Values)
                {
                    if (sym.Kind is not SymbolKind.Struct and not SymbolKind.Singleton)
                    {
                        continue;
                    }

                    if (requiredIfaceQualifiedName is not null
                        && !sym.ImplementedInterfaces.Any(i => string.Equals(i.QualifiedName, requiredIfaceQualifiedName, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    if (!sym.Methods.ContainsKey(methodName))
                    {
                        continue;
                    }

                    var tplName = MakeMethodName(sym.Name, methodName);
                    var tagId = _owner.GetOrCreateTypeTag(sym.QualifiedName);
                    if (_owner._templateIndexByName.TryGetValue(tplName, out var idx) && seen.Add((false, (uint)idx)))
                    {
                        results.Add((tagId, (uint)idx, false));
                    }
                    else if (_owner._externalModules is not null
                        && _owner._externalModules.TryGet(sym.OwnerNamespace, tplName, out var extMethod))
                    {
                        var importIdx = _owner.RegisterExternalImport(extMethod);
                        if (seen.Add((true, importIdx)))
                        {
                            results.Add((tagId, importIdx, true));
                        }
                    }
                }
            }

            results.Sort(static (a, b) => a.TypeTagId.CompareTo(b.TypeTagId));
            return results;
        }

        private int EmitInterfaceDispatchChain(
            string methodName,
            List<(uint TypeTagId, uint TargetIdx, bool IsExternal)> candidates,
            int totalArgCount,
            bool returnThreadsSelf,
            int borrowMutCount)
        {
            // Fallback last candidate.
            var last = candidates[^1];
            var currentIdx = EmitInterfaceDispatchArm(methodName, last.TargetIdx, last.IsExternal, totalArgCount, returnThreadsSelf, borrowMutCount, isLast: true);

            for (var i = candidates.Count - 2; i >= 0; i--)
            {
                var cand = candidates[i];
                var matchArmIdx = EmitInterfaceDispatchArm(methodName, cand.TargetIdx, cand.IsExternal, totalArgCount, returnThreadsSelf, borrowMutCount, isLast: false);

                var swiName = _owner.AllocateChildTemplateName(_templateName, string.Create(CultureInfo.InvariantCulture, $"iface_{SanitizeName(methodName)}_{i}"));
                var swiIdx = _owner.ReserveTemplate(swiName);
                var b = new LinearTemplateBuilder(swiName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
                var parts = b.UnpackTuple(PortRef.Root(0), totalArgCount);

                // Extract tag from existential receiver `(tagId, actualReceiver)`.
                var recvPair = b.UnpackTuple(parts[0], 2);
                var dupTag = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                b.AddWire(recvPair[0], PortRef.Node(dupTag, PortSlot.Principal));

                var isMatch = b.EmitBinaryOp(
                    NodeDescriptor.OpCmp(CmpOp.Eq),
                    PortRef.Node(dupTag, PortSlot.Aux0),
                    b.EmitLeaf(NodeDescriptor.ImmU32(cand.TypeTagId)));

                var repackedRecv = b.PackTuple([PortRef.Node(dupTag, PortSlot.Aux1), recvPair[1]]);
                var forwarded = new PortRef[totalArgCount];
                forwarded[0] = repackedRecv;
                for (var a = 1; a < totalArgCount; a++)
                {
                    forwarded[a] = parts[a];
                }

                var outPort = b.EmitSwitchApply(
                    isMatch,
                    b.EmitRefClosure((uint)currentIdx),
                    b.EmitRefClosure((uint)matchArmIdx),
                    b.PackTuple(forwarded));
                b.AddWire(outPort, PortRef.Root(1));
                _owner._templates[swiIdx] = b.Build();
                currentIdx = swiIdx;
            }

            return currentIdx;
        }

        private int EmitInterfaceDispatchArm(
            string methodName,
            uint targetIdx,
            bool isExternal,
            int totalArgCount,
            bool returnThreadsSelf,
            int borrowMutCount,
            bool isLast)
        {
            var armName = _owner.AllocateChildTemplateName(_templateName, isLast ? $"iface_{SanitizeName(methodName)}_last" : $"iface_{SanitizeName(methodName)}_arm");
            var armIdx = _owner.ReserveTemplate(armName);
            var b = new LinearTemplateBuilder(armName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            var parts = b.UnpackTuple(PortRef.Root(0), totalArgCount);
            var recvPair = b.UnpackTuple(parts[0], 2);
            var callArgs = new PortRef[totalArgCount];
            callArgs[0] = recvPair[1];
            for (var i = 1; i < totalArgCount; i++)
            {
                callArgs[i] = parts[i];
            }

            var res = isExternal
                ? b.EmitExternalRefCall(targetIdx, b.PackTuple(callArgs))
                : b.EmitRefCall(targetIdx, b.PackTuple(callArgs));

            if (returnThreadsSelf)
            {
                var totalOut = 1 + 1 + borrowMutCount;
                var unpacked = b.UnpackTuple(res, totalOut);
                unpacked[1] = b.PackTuple([recvPair[0], unpacked[1]]);
                b.AddWire(b.PackTuple(unpacked), PortRef.Root(1));
            }
            else
            {
                b.Erase(recvPair[0]); // erase existential typeTagId
                b.AddWire(res, PortRef.Root(1));
            }

            _owner._templates[armIdx] = b.Build();
            return armIdx;
        }

        private PortRef LowerIntrinsicCall(
            IntrinsicSignature intrinsic,
            Expr receiverExpr,
            VerdandiType receiverType,
            IReadOnlyList<CallArg> args)
        {
            var receiverPort = LowerExpr(receiverExpr);
            var prim = receiverType as PrimitiveType;

            PortRef GetArgPort(int paramIndex)
            {
                if (paramIndex < intrinsic.Parameters.Count)
                {
                    var expectedName = intrinsic.Parameters[paramIndex].Name;
                    foreach (var a in args)
                    {
                        if (string.Equals(a.Name, expectedName, StringComparison.Ordinal))
                        {
                            return LowerExpr(a.Value);
                        }
                    }
                }

                return paramIndex < args.Count
                    ? LowerExpr(args[paramIndex].Value)
                    : _builder.EmitLeaf(NodeDescriptor.ImmU32(0));
            }

            PortRef EmitUnaryOp(NodeDescriptor opNode) =>
                _builder.EmitBinaryOp(opNode, receiverPort, _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0)));

            switch (intrinsic.Kind)
            {
                // Bitwise binary
                case VerdandiIntrinsicKind.BitAnd:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.BitOr:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Or), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.BitXor:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Xor), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.Shl:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.Shr:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shr), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.Sar:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Sar), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.Rotl:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Rotl), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.Rotr:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Rotr), receiverPort, GetArgPort(0));

                // Bitwise unary
                case VerdandiIntrinsicKind.BitNot:
                    return EmitUnaryOp(NodeDescriptor.OpBit(BitOp.Not));
                case VerdandiIntrinsicKind.Clz:
                    return EmitUnaryOp(NodeDescriptor.OpBit(BitOp.Clz));
                case VerdandiIntrinsicKind.Ctz:
                    return EmitUnaryOp(NodeDescriptor.OpBit(BitOp.Ctz));
                case VerdandiIntrinsicKind.Popcnt:
                    return EmitUnaryOp(NodeDescriptor.OpBit(BitOp.Popcnt));
                case VerdandiIntrinsicKind.Bswap:
                    return EmitUnaryOp(NodeDescriptor.OpBit(BitOp.Bswap));

                // Wrapping / saturating arithmetic
                case VerdandiIntrinsicKind.AddWrap:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.AddWrap), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.SubWrap:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.SubWrap), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.MulWrap:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.MulWrap), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.AddSat:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpInt(prim is { IsUnsignedInt: true } ? IntOp.UAddSat : IntOp.AddSat),
                        receiverPort,
                        GetArgPort(0));
                case VerdandiIntrinsicKind.SubSat:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpInt(prim is { IsUnsignedInt: true } ? IntOp.USubSat : IntOp.SubSat),
                        receiverPort,
                        GetArgPort(0));
                case VerdandiIntrinsicKind.MulSat:
                    return _builder.EmitBinaryOp(
                        NodeDescriptor.OpInt(prim is { IsUnsignedInt: true } ? IntOp.UMulSat : IntOp.MulSat),
                        receiverPort,
                        GetArgPort(0));

                // Float helpers
                case VerdandiIntrinsicKind.Sqrt:
                    return EmitUnaryOp(NodeDescriptor.OpFlt(FltOp.Sqrt));
                case VerdandiIntrinsicKind.Abs:
                    return EmitUnaryOp(NodeDescriptor.OpFlt(FltOp.Abs));
                case VerdandiIntrinsicKind.Floor:
                    return EmitUnaryOp(NodeDescriptor.OpFlt(FltOp.Floor));
                case VerdandiIntrinsicKind.Ceil:
                    return EmitUnaryOp(NodeDescriptor.OpFlt(FltOp.Ceil));
                case VerdandiIntrinsicKind.Min:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Min), receiverPort, GetArgPort(0));
                case VerdandiIntrinsicKind.Max:
                    return _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Max), receiverPort, GetArgPort(0));

                // Numeric conversions
                case VerdandiIntrinsicKind.ToI8:
                case VerdandiIntrinsicKind.ToI16:
                case VerdandiIntrinsicKind.ToI32:
                case VerdandiIntrinsicKind.ToI64:
                case VerdandiIntrinsicKind.ToU8:
                case VerdandiIntrinsicKind.ToU16:
                case VerdandiIntrinsicKind.ToU32:
                case VerdandiIntrinsicKind.ToU64:
                case VerdandiIntrinsicKind.ToF32:
                case VerdandiIntrinsicKind.ToF64:
                    return LowerNumericConversion(prim ?? PrimitiveType.I32, intrinsic.Kind, receiverPort);

                // String methods (string chunk format: 4-byte LE byte length followed by UTF-8 bytes)
                case VerdandiIntrinsicKind.StringByteLen:
                    return LowerStringByteLen(receiverPort);
                case VerdandiIntrinsicKind.StringByteAt:
                    {
                        var idxPort = GetArgPort(0);
                        var shiftedIdx = _builder.EmitBinaryOp(
                            NodeDescriptor.OpInt(IntOp.AddChecked),
                            idxPort,
                            _builder.EmitLeaf(NodeDescriptor.ImmI32(4)));
                        return _builder.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.LoadElem), receiverPort, shiftedIdx);
                    }

                case VerdandiIntrinsicKind.StringSlice:
                    {
                        var startPort = GetArgPort(0);
                        var lenPort = GetArgPort(1);
                        var sliceTpl = EmitStringSliceTemplate();
                        return _builder.EmitRefCall((uint)sliceTpl, _builder.PackTuple([receiverPort, startPort, lenPort]));
                    }

                case VerdandiIntrinsicKind.StringConcat:
                    {
                        var otherPort = GetArgPort(0);
                        var concatTpl = EmitStringConcatTemplate();
                        return _builder.EmitRefCall((uint)concatTpl, _builder.PackTuple([receiverPort, otherPort]));
                    }

                // Array methods
                case VerdandiIntrinsicKind.ArrayLen:
                    {
                        _builder.Erase(receiverPort);
                        var staticLen = receiverType is NominalType { Kind: NominalKind.Array, Args.Count: >= 1 } arrNom && arrNom.Args[0].IntValue.HasValue
                            ? (int)arrNom.Args[0].IntValue!.Value
                            : 0;
                        return _builder.EmitLeaf(NodeDescriptor.ImmI32(staticLen));
                    }

                case VerdandiIntrinsicKind.ArrayGet:
                    return LowerArrayLoad(receiverPort, receiverType, GetArgPort(0), constIndex: args.Count > 0 && args[0].Value is IntLiteralExpr cil ? (int?)cil.Value : null);

                case VerdandiIntrinsicKind.ArraySet:
                    {
                        var idxPort = GetArgPort(0);
                        var valPort = GetArgPort(1);
                        var updated = LowerArrayStore(receiverPort, receiverType, idxPort, valPort, constIndex: null);
                        LowerAssignment(receiverExpr, updated);
                        return _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
                    }

                case VerdandiIntrinsicKind.ArraySlice:
                    {
                        var startPort = GetArgPort(0);
                        var lenPort = GetArgPort(1);
                        var packedSlice = _builder.EmitBinaryOp(
                            NodeDescriptor.OpBit(BitOp.Or),
                            _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), startPort, _builder.EmitLeaf(NodeDescriptor.ImmU32(8))),
                            _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), lenPort, _builder.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
                        return _builder.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.Slice), receiverPort, packedSlice);
                    }

                default:
                    return receiverPort;
            }
        }

        private PortRef LowerNumericConversion(PrimitiveType src, VerdandiIntrinsicKind targetKind, PortRef valuePort)
        {
            var dst = targetKind switch
            {
                VerdandiIntrinsicKind.ToI8 => PrimitiveType.I8,
                VerdandiIntrinsicKind.ToI16 => PrimitiveType.I16,
                VerdandiIntrinsicKind.ToI32 => PrimitiveType.I32,
                VerdandiIntrinsicKind.ToI64 => PrimitiveType.I64,
                VerdandiIntrinsicKind.ToU8 => PrimitiveType.U8,
                VerdandiIntrinsicKind.ToU16 => PrimitiveType.U16,
                VerdandiIntrinsicKind.ToU32 => PrimitiveType.U32,
                VerdandiIntrinsicKind.ToU64 => PrimitiveType.U64,
                VerdandiIntrinsicKind.ToF32 => PrimitiveType.F32,
                _ => PrimitiveType.F64,
            };

            if (src.Equals(dst))
            {
                return valuePort;
            }

            PortRef EmitUnaryFlt(FltOp op, PortRef input) =>
                _builder.EmitBinaryOp(NodeDescriptor.OpFlt(op), input, _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0)));

            // Float -> Float
            if (src.IsFloat && dst.IsFloat)
            {
                return dst == PrimitiveType.F64
                    ? EmitUnaryFlt(FltOp.F32ToF64, valuePort)
                    : EmitUnaryFlt(FltOp.F64ToF32, valuePort);
            }

            // Int -> Float
            if (src.IsInteger && dst.IsFloat)
            {
                var asF64 = EmitUnaryFlt(src.IsUnsignedInt ? FltOp.FromUInt : FltOp.FromInt, valuePort);
                return dst == PrimitiveType.F32 ? EmitUnaryFlt(FltOp.F64ToF32, asF64) : asF64;
            }

            // Float -> Int
            if (src.IsFloat && dst.IsInteger)
            {
                var asF64 = src == PrimitiveType.F32 ? EmitUnaryFlt(FltOp.F32ToF64, valuePort) : valuePort;
                var dstBits = GetPrimitiveBitWidth(dst);
                if (dstBits < 64)
                {
                    var (minD, maxD) = dst.Name switch
                    {
                        "i8" => ((double)sbyte.MinValue, (double)sbyte.MaxValue),
                        "i16" => ((double)short.MinValue, (double)short.MaxValue),
                        "i32" => ((double)int.MinValue, (double)int.MaxValue),
                        "u8" => (0.0, (double)byte.MaxValue),
                        "u16" => (0.0, (double)ushort.MaxValue),
                        _ => (0.0, (double)uint.MaxValue),
                    };
                    var clampedLo = _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Max), asF64, _builder.EmitLeaf(NodeDescriptor.Num64F64(minD)));
                    asF64 = _builder.EmitBinaryOp(NodeDescriptor.OpFlt(FltOp.Min), clampedLo, _builder.EmitLeaf(NodeDescriptor.Num64F64(maxD)));
                }

                var asInt64 = EmitUnaryFlt(dst.IsUnsignedInt ? FltOp.ToUInt : FltOp.ToInt, asF64);
                if (dstBits == 64)
                {
                    return asInt64;
                }

                var targetEnc = EncodeIntConversionTarget(dst, dstBits);
                return _builder.EmitBinaryOp(
                    NodeDescriptor.OpInt(IntOp.Truncate),
                    asInt64,
                    _builder.EmitLeaf(NodeDescriptor.ImmU16(targetEnc)));
            }

            // Int -> Int: emit single OpInt(SignExtend / ZeroExtend / Truncate) with exact target-signedness encoding
            // `(0x80 | width)` for unsigned targets and `(0x100 | width)` for signed targets.
            var srcWidth = GetPrimitiveBitWidth(src);
            var dstWidth = GetPrimitiveBitWidth(dst);
            var encodedTarget = EncodeIntConversionTarget(dst, dstWidth);
            if (dstWidth > srcWidth)
            {
                var widenOp = src.IsSignedInt ? IntOp.SignExtend : IntOp.ZeroExtend;
                return _builder.EmitBinaryOp(
                    NodeDescriptor.OpInt(widenOp),
                    valuePort,
                    _builder.EmitLeaf(NodeDescriptor.ImmU16(encodedTarget)));
            }

            return _builder.EmitBinaryOp(
                NodeDescriptor.OpInt(IntOp.Truncate),
                valuePort,
                _builder.EmitLeaf(NodeDescriptor.ImmU16(encodedTarget)));
        }

        private static ushort EncodeIntConversionTarget(PrimitiveType dst, byte dstWidth) =>
            (ushort)((dst.IsUnsignedInt ? 0x80u : 0x100u) | dstWidth);

        private static byte GetPrimitiveBitWidth(PrimitiveType prim) => prim.Name switch
        {
            "i8" or "u8" => 8,
            "i16" or "u16" => 16,
            "i32" or "u32" => 32,
            _ => 64,
        };

        private PortRef LowerStringByteLen(PortRef chunkPort) =>
            EmitReadStringByteLen(_builder, chunkPort);

        private PortRef EmitReadStringByteLen(LinearTemplateBuilder b, PortRef chunkPort)
        {
            // Read 4-byte little-endian length prefix stored at bytes 0..3 of the string chunk.
            // Zero-extend each loaded u8 byte to u32 before shifting so exact-width OpBit never wraps at 8 bits!
            var d0 = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(chunkPort, PortRef.Node(d0, PortSlot.Principal));
            var d1 = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(PortRef.Node(d0, PortSlot.Aux1), PortRef.Node(d1, PortSlot.Principal));
            var d2 = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(PortRef.Node(d1, PortSlot.Aux1), PortRef.Node(d2, PortSlot.Principal));

            var u32Enc = (ushort)(0x80u | 32u);
            var b0 = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.LoadElem), PortRef.Node(d0, PortSlot.Aux0), b.EmitLeaf(NodeDescriptor.ImmU32(0))), b.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
            var b1 = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.LoadElem), PortRef.Node(d1, PortSlot.Aux0), b.EmitLeaf(NodeDescriptor.ImmU32(1))), b.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
            var b2 = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.LoadElem), PortRef.Node(d2, PortSlot.Aux0), b.EmitLeaf(NodeDescriptor.ImmU32(2))), b.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
            var b3 = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.LoadElem), PortRef.Node(d2, PortSlot.Aux1), b.EmitLeaf(NodeDescriptor.ImmU32(3))), b.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));

            var s1 = b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), b1, b.EmitLeaf(NodeDescriptor.ImmU32(8)));
            var s2 = b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), b2, b.EmitLeaf(NodeDescriptor.ImmU32(16)));
            var s3 = b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), b3, b.EmitLeaf(NodeDescriptor.ImmU32(24)));

            var lo = b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Or), b0, s1);
            var hi = b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Or), s2, s3);
            var u32Len = b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Or), lo, hi);
            return b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), u32Len, b.EmitLeaf(NodeDescriptor.ImmU16((ushort)(0x100u | 32u))));
        }

        private int EmitStringSliceTemplate()
        {
            const string tplName = "__str_slice";
            if (_owner._templateIndexByName.TryGetValue(tplName, out var existing))
            {
                return existing;
            }

            var zeroChunkIdx = _owner.GetOrCreateByteChunk(new byte[64]);
            var idx = _owner.ReserveTemplate(tplName);
            var b = new LinearTemplateBuilder(tplName, LinearTemplateRole.Function, 2, PlacementHint.None, _templateIndex);
            var inp = b.UnpackTuple(PortRef.Root(0), 3); // (chunk, start, len)

            var startU32 = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), inp[1], b.EmitLeaf(NodeDescriptor.ImmU16((ushort)(0x80u | 32u))));
            var lenU32 = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), inp[2], b.EmitLeaf(NodeDescriptor.ImmU16((ushort)(0x80u | 32u))));
            var dupLen = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(lenU32, PortRef.Node(dupLen, PortSlot.Principal));

            // Slice payload bytes starting at byte 4 + start.
            var shiftedStart = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.AddWrap), startU32, b.EmitLeaf(NodeDescriptor.ImmU32(4)));
            var packedSlice = b.EmitBinaryOp(
                NodeDescriptor.OpBit(BitOp.Or),
                b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), shiftedStart, b.EmitLeaf(NodeDescriptor.ImmU32(8))),
                b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), PortRef.Node(dupLen, PortSlot.Aux0), b.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
            var payload = b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.Slice), inp[0], packedSlice);

            // Construct 4-byte LE length header chunk (`[len, 0, 0, 0]`) and concat with payload.
            var hdr4 = b.EmitBinaryOp(
                NodeDescriptor.ChunkOperation(ChunkOp.Slice),
                b.EmitLeaf(NodeDescriptor.ChunkConst(zeroChunkIdx)),
                b.EmitLeaf(NodeDescriptor.ImmU32(4)));
            var hdrPacked = b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), PortRef.Node(dupLen, PortSlot.Aux1), b.EmitLeaf(NodeDescriptor.ImmU32(0xFF)));
            var hdrWithLen = b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.StoreElem), hdr4, hdrPacked);
            var result = b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.Concat), hdrWithLen, payload);

            b.AddWire(result, PortRef.Root(1));
            _owner._templates[idx] = b.Build();
            return idx;
        }

        private int EmitStringConcatTemplate()
        {
            const string tplName = "__str_concat";
            if (_owner._templateIndexByName.TryGetValue(tplName, out var existing))
            {
                return existing;
            }

            var zeroChunkIdx = _owner.GetOrCreateByteChunk(new byte[64]);

            // Clamp helper: (sum) -> min(sum, 60u32)
            var clampTrueName = _owner.AllocateChildTemplateName(tplName, "clamp_60");
            var clampTrueIdx = _owner.ReserveTemplate(clampTrueName);
            var ctb = new LinearTemplateBuilder(clampTrueName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            ctb.Erase(PortRef.Root(0));
            ctb.AddWire(ctb.EmitLeaf(NodeDescriptor.ImmU32(60)), PortRef.Root(1));
            _owner._templates[clampTrueIdx] = ctb.Build();

            var clampFalseName = _owner.AllocateChildTemplateName(tplName, "clamp_keep");
            var clampFalseIdx = _owner.ReserveTemplate(clampFalseName);
            var cfb = new LinearTemplateBuilder(clampFalseName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
            cfb.AddWire(PortRef.Root(0), PortRef.Root(1));
            _owner._templates[clampFalseIdx] = cfb.Build();

            var idx = _owner.ReserveTemplate(tplName);
            var b = new LinearTemplateBuilder(tplName, LinearTemplateRole.Function, 2, PlacementHint.None, _templateIndex);
            var inp = b.UnpackTuple(PortRef.Root(0), 2); // (chunkA, chunkB)

            var dupA = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(inp[0], PortRef.Node(dupA, PortSlot.Principal));
            var dupB = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(inp[1], PortRef.Node(dupB, PortSlot.Principal));

            var u32Enc = (ushort)(0x80u | 32u);
            var lenA = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), EmitReadStringByteLen(b, PortRef.Node(dupA, PortSlot.Aux0)), b.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
            var lenB = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), EmitReadStringByteLen(b, PortRef.Node(dupB, PortSlot.Aux0)), b.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));

            var dupLenA = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(lenA, PortRef.Node(dupLenA, PortSlot.Principal));
            var dupLenB = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(lenB, PortRef.Node(dupLenB, PortSlot.Principal));

            // Extract payloadA = chunkA[4 .. 4 + lenA], payloadB = chunkB[4 .. 4 + lenB].
            var sliceSpecA = b.EmitBinaryOp(
                NodeDescriptor.OpBit(BitOp.Or),
                b.EmitLeaf(NodeDescriptor.ImmU32(4u << 8)),
                b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), PortRef.Node(dupLenA, PortSlot.Aux0), b.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
            var payloadA = b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.Slice), PortRef.Node(dupA, PortSlot.Aux1), sliceSpecA);

            var sliceSpecB = b.EmitBinaryOp(
                NodeDescriptor.OpBit(BitOp.Or),
                b.EmitLeaf(NodeDescriptor.ImmU32(4u << 8)),
                b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), PortRef.Node(dupLenB, PortSlot.Aux0), b.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
            var payloadB = b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.Slice), PortRef.Node(dupB, PortSlot.Aux1), sliceSpecB);

            // totalLen = min(lenA + lenB, 60)
            var rawSum = b.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.AddWrap), PortRef.Node(dupLenA, PortSlot.Aux1), PortRef.Node(dupLenB, PortSlot.Aux1));
            var dupSum = b.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
            b.AddWire(rawSum, PortRef.Node(dupSum, PortSlot.Principal));
            var isOver = b.EmitBinaryOp(NodeDescriptor.OpCmp(CmpOp.GtUnsigned), PortRef.Node(dupSum, PortSlot.Aux0), b.EmitLeaf(NodeDescriptor.ImmU32(60)));
            var clampedTotal = b.EmitSwitchApply(isOver, b.EmitRefClosure((uint)clampFalseIdx), b.EmitRefClosure((uint)clampTrueIdx), PortRef.Node(dupSum, PortSlot.Aux1));

            // Build 4-byte LE header `[clampedTotal, 0, 0, 0]` and concat hdr + payloadA + payloadB.
            var hdr4 = b.EmitBinaryOp(
                NodeDescriptor.ChunkOperation(ChunkOp.Slice),
                b.EmitLeaf(NodeDescriptor.ChunkConst(zeroChunkIdx)),
                b.EmitLeaf(NodeDescriptor.ImmU32(4)));
            var hdrWithLen = b.EmitBinaryOp(
                NodeDescriptor.ChunkOperation(ChunkOp.StoreElem),
                hdr4,
                b.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), clampedTotal, b.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
            var withA = b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.Concat), hdrWithLen, payloadA);
            var combined = b.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.Concat), withA, payloadB);

            b.AddWire(combined, PortRef.Root(1));
            _owner._templates[idx] = b.Build();
            return idx;
        }

        private static bool IsInlineByteChunkArray(VerdandiType arrayType, out int length)
        {
            var unwrapped = UnwrapMutBorrow(arrayType);
            if (unwrapped is NominalType { Kind: NominalKind.Array, Args.Count: >= 2 } arr
                && arr.Args[0].IntValue is long byteCount and >= 0 and <= 64
                && arr.Args[1].TypeValue is PrimitiveType { Name: "u8" })
            {
                length = (int)byteCount;
                return true;
            }

            length = 0;
            return false;
        }

        private PortRef LowerArrayLiteral(ArrayLiteralExpr arr)
        {
            var arrType = GetEffectiveExprType(arr);
            if (IsInlineByteChunkArray(arrType, out var byteLen))
            {
                // Fast path: all constant u8 elements -> single 64-byte ConstantChunk!
                var allConst = true;
                var constBytes = new byte[Math.Max(byteLen, arr.Elements.Count)];
                for (var i = 0; i < arr.Elements.Count; i++)
                {
                    if (arr.Elements[i] is IntLiteralExpr il)
                    {
                        constBytes[i] = unchecked((byte)(il.UnsignedValue ?? unchecked((ulong)il.Value)));
                    }
                    else
                    {
                        allConst = false;
                        break;
                    }
                }

                if (allConst)
                {
                    var chunkIdx = _owner.GetOrCreateByteChunk(constBytes);
                    return _builder.EmitLeaf(NodeDescriptor.ChunkConst(chunkIdx));
                }

                // Dynamic u8 elements <= 64 B: start with zero chunk and chain ChunkOp.StoreElem.
                var zeroIdx = _owner.GetOrCreateByteChunk(new byte[byteLen]);
                var current = _builder.EmitLeaf(NodeDescriptor.ChunkConst(zeroIdx));
                var u32Enc = (ushort)(0x80u | 32u);
                for (var i = 0; i < arr.Elements.Count; i++)
                {
                    var elemPort = _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), LowerExpr(arr.Elements[i]), _builder.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
                    var packed = _builder.EmitBinaryOp(
                        NodeDescriptor.OpBit(BitOp.Or),
                        _builder.EmitLeaf(NodeDescriptor.ImmU32((uint)(i << 8))),
                        _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), elemPort, _builder.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
                    current = _builder.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.StoreElem), current, packed);
                }

                return current;
            }

            var elemPorts = new PortRef[arr.Elements.Count];
            for (var i = 0; i < arr.Elements.Count; i++)
            {
                elemPorts[i] = LowerExpr(arr.Elements[i]);
            }

            return _builder.PackTuple(elemPorts);
        }

        private PortRef LowerArrayRepeat(ArrayRepeatExpr rep)
        {
            var arrType = GetEffectiveExprType(rep);
            if (IsInlineByteChunkArray(arrType, out var byteLen))
            {
                if (rep.Value is IntLiteralExpr il)
                {
                    var fillByte = unchecked((byte)(il.UnsignedValue ?? unchecked((ulong)il.Value)));
                    var bytes = new byte[byteLen];
                    Array.Fill(bytes, fillByte);
                    var chunkIdx = _owner.GetOrCreateByteChunk(bytes);
                    return _builder.EmitLeaf(NodeDescriptor.ChunkConst(chunkIdx));
                }

                var zeroIdx = _owner.GetOrCreateByteChunk(new byte[byteLen]);
                var chunk = _builder.EmitLeaf(NodeDescriptor.ChunkConst(zeroIdx));
                var valPort = LowerExpr(rep.Value);
                if (byteLen == 0)
                {
                    _builder.Erase(valPort);
                    return chunk;
                }

                var copies = DuplicatePort(valPort, byteLen);
                var u32Enc = (ushort)(0x80u | 32u);
                for (var i = 0; i < byteLen; i++)
                {
                    var wideByte = _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), copies[i], _builder.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
                    var packed = _builder.EmitBinaryOp(
                        NodeDescriptor.OpBit(BitOp.Or),
                        _builder.EmitLeaf(NodeDescriptor.ImmU32((uint)(i << 8))),
                        _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), wideByte, _builder.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
                    chunk = _builder.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.StoreElem), chunk, packed);
                }

                return chunk;
            }

            if (rep.Count is IntLiteralExpr countLit && countLit.Value is >= 0 and <= 256)
            {
                var n = (int)countLit.Value;
                var valPort = LowerExpr(rep.Value);
                if (n == 0)
                {
                    _builder.Erase(valPort);
                    return _builder.EmitLeaf(NodeDescriptor.ImmSingleton(0));
                }

                var copies = DuplicatePort(valPort, n);
                return _builder.PackTuple(copies);
            }

            // Dynamic count fallback: emit value paired with count for ExtMem backing.
            return _builder.PackTuple([LowerExpr(rep.Value), LowerExpr(rep.Count)]);
        }

        private PortRef[] DuplicatePort(PortRef source, int count)
        {
            var result = new PortRef[count];
            if (count == 1)
            {
                result[0] = source;
                return result;
            }

            var current = source;
            for (var i = 0; i < count - 1; i++)
            {
                var dup = _builder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                _builder.AddWire(current, PortRef.Node(dup, PortSlot.Principal));
                result[i] = PortRef.Node(dup, PortSlot.Aux0);
                current = PortRef.Node(dup, PortSlot.Aux1);
            }

            result[count - 1] = current;
            return result;
        }

        private PortRef LowerIndexExpr(IndexExpr idx)
        {
            var targetType = UnwrapMutBorrow(GetEffectiveExprType(idx.Target));
            var targetPort = LowerExpr(idx.Target);
            var indexPort = LowerExpr(idx.Index);
            var constIndex = idx.Index is IntLiteralExpr il ? (int?)il.Value : null;
            return LowerArrayLoad(targetPort, targetType, indexPort, constIndex);
        }

        private PortRef LowerArrayLoad(PortRef targetPort, VerdandiType targetType, PortRef indexPort, int? constIndex)
        {
            if (IsInlineByteChunkArray(targetType, out _))
            {
                return _builder.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.LoadElem), targetPort, indexPort);
            }

            var unwrapped = UnwrapMutBorrow(targetType);
            if (unwrapped is NominalType { Kind: NominalKind.Array, Args.Count: >= 1 } arr
                && arr.Args[0].IntValue is long fixedLen and > 0 and <= 256)
            {
                var len = (int)fixedLen;
                if (constIndex.HasValue && constIndex.Value >= 0 && constIndex.Value < len)
                {
                    _builder.Erase(indexPort);
                    var parts = _builder.UnpackTuple(targetPort, len);
                    for (var i = 0; i < len; i++)
                    {
                        if (i != constIndex.Value)
                        {
                            _builder.Erase(parts[i]);
                        }
                    }

                    return parts[constIndex.Value];
                }

                // Dynamic index on general tuple-backed fixed array -> compact SWI projection chain.
                var loadTplIdx = EmitTupleArrayLoadTemplate(len);
                return _builder.EmitRefCall((uint)loadTplIdx, _builder.PackTuple([indexPort, targetPort]));
            }

            // Fallback to ExtMem Load for dynamically sized buffer arrays.
            var loaded = _builder.EmitBinaryOp(NodeDescriptor.ExtMem(ExtMemOp.Load), targetPort, indexPort);
            var pair = _builder.UnpackTuple(loaded, 2);
            _builder.Erase(pair[1]);
            return pair[0];
        }

        private PortRef LowerArrayStore(PortRef targetPort, VerdandiType targetType, PortRef indexPort, PortRef valuePort, int? constIndex)
        {
            if (IsInlineByteChunkArray(targetType, out _))
            {
                var u32Enc = (ushort)(0x80u | 32u);
                var idxU32 = _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.Truncate), indexPort, _builder.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
                var valU32 = _builder.EmitBinaryOp(NodeDescriptor.OpInt(IntOp.ZeroExtend), valuePort, _builder.EmitLeaf(NodeDescriptor.ImmU16(u32Enc)));
                var packed = _builder.EmitBinaryOp(
                    NodeDescriptor.OpBit(BitOp.Or),
                    _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.Shl), idxU32, _builder.EmitLeaf(NodeDescriptor.ImmU32(8))),
                    _builder.EmitBinaryOp(NodeDescriptor.OpBit(BitOp.And), valU32, _builder.EmitLeaf(NodeDescriptor.ImmU32(0xFF))));
                return _builder.EmitBinaryOp(NodeDescriptor.ChunkOperation(ChunkOp.StoreElem), targetPort, packed);
            }

            var unwrapped = UnwrapMutBorrow(targetType);
            if (unwrapped is NominalType { Kind: NominalKind.Array, Args.Count: >= 1 } arr
                && arr.Args[0].IntValue is long fixedLen and > 0 and <= 256)
            {
                var len = (int)fixedLen;
                if (constIndex.HasValue && constIndex.Value >= 0 && constIndex.Value < len)
                {
                    _builder.Erase(indexPort);
                    var parts = _builder.UnpackTuple(targetPort, len);
                    _builder.Erase(parts[constIndex.Value]);
                    parts[constIndex.Value] = valuePort;
                    return _builder.PackTuple(parts);
                }

                var storeTplIdx = EmitTupleArrayStoreTemplate(len);
                return _builder.EmitRefCall((uint)storeTplIdx, _builder.PackTuple([indexPort, valuePort, targetPort]));
            }

            // Fallback to ExtMem Store.
            var packedVal = _builder.PackTuple([indexPort, valuePort]);
            return _builder.EmitBinaryOp(NodeDescriptor.ExtMem(ExtMemOp.Store), targetPort, packedVal);
        }

        private int EmitTupleArrayLoadTemplate(int length)
        {
            var baseName = $"__arr_load_{length}";
            if (_owner._templateIndexByName.TryGetValue(baseName, out var existing))
            {
                return existing;
            }

            // Fallback OOB template returning ERR(ContractViolation).
            var oobIdx = _owner.CreateErrorTemplate(_templateIndex, baseName, "oob", ErrCodes.ContractViolation);
            var currentIdx = oobIdx;

            for (var i = length - 1; i >= 0; i--)
            {
                var armName = _owner.AllocateChildTemplateName(baseName, string.Create(CultureInfo.InvariantCulture, $"at_{i}"));
                var armIdx = _owner.ReserveTemplate(armName);
                var ab = new LinearTemplateBuilder(armName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
                var armIn = ab.UnpackTuple(PortRef.Root(0), 2);
                ab.Erase(armIn[0]);
                var elems = ab.UnpackTuple(armIn[1], length);
                for (var j = 0; j < length; j++)
                {
                    if (j != i)
                    {
                        ab.Erase(elems[j]);
                    }
                }

                ab.AddWire(elems[i], PortRef.Root(1));
                _owner._templates[armIdx] = ab.Build();

                var swiName = i == 0 ? baseName : _owner.AllocateChildTemplateName(baseName, string.Create(CultureInfo.InvariantCulture, $"swi_{i}"));
                var swiIdx = _owner.ReserveTemplate(swiName);
                var sb = new LinearTemplateBuilder(swiName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
                var inp = sb.UnpackTuple(PortRef.Root(0), 2);
                var dupI = sb.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                sb.AddWire(inp[0], PortRef.Node(dupI, PortSlot.Principal));
                var eq = sb.EmitBinaryOp(
                    NodeDescriptor.OpCmp(CmpOp.Eq),
                    PortRef.Node(dupI, PortSlot.Aux0),
                    sb.EmitLeaf(NodeDescriptor.ImmI32(i)));
                var res = sb.EmitSwitchApply(
                    eq,
                    sb.EmitRefClosure((uint)currentIdx),
                    sb.EmitRefClosure((uint)armIdx),
                    sb.PackTuple([PortRef.Node(dupI, PortSlot.Aux1), inp[1]]));
                sb.AddWire(res, PortRef.Root(1));
                _owner._templates[swiIdx] = sb.Build();
                currentIdx = swiIdx;
            }

            return currentIdx;
        }

        private int EmitTupleArrayStoreTemplate(int length)
        {
            var baseName = $"__arr_store_{length}";
            if (_owner._templateIndexByName.TryGetValue(baseName, out var existing))
            {
                return existing;
            }

            var oobIdx = _owner.CreateErrorTemplate(_templateIndex, baseName, "oob", ErrCodes.ContractViolation);
            var currentIdx = oobIdx;

            for (var i = length - 1; i >= 0; i--)
            {
                var armName = _owner.AllocateChildTemplateName(baseName, string.Create(CultureInfo.InvariantCulture, $"set_{i}"));
                var armIdx = _owner.ReserveTemplate(armName);
                var ab = new LinearTemplateBuilder(armName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
                var armIn = ab.UnpackTuple(PortRef.Root(0), 3);
                ab.Erase(armIn[0]); // idx
                var elems = ab.UnpackTuple(armIn[2], length);
                ab.Erase(elems[i]);
                elems[i] = armIn[1]; // new value
                ab.AddWire(ab.PackTuple(elems), PortRef.Root(1));
                _owner._templates[armIdx] = ab.Build();

                var swiName = i == 0 ? baseName : _owner.AllocateChildTemplateName(baseName, string.Create(CultureInfo.InvariantCulture, $"swi_{i}"));
                var swiIdx = _owner.ReserveTemplate(swiName);
                var sb = new LinearTemplateBuilder(swiName, LinearTemplateRole.Branch, 2, PlacementHint.None, _templateIndex);
                var inp = sb.UnpackTuple(PortRef.Root(0), 3);
                var dupI = sb.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                sb.AddWire(inp[0], PortRef.Node(dupI, PortSlot.Principal));
                var eq = sb.EmitBinaryOp(
                    NodeDescriptor.OpCmp(CmpOp.Eq),
                    PortRef.Node(dupI, PortSlot.Aux0),
                    sb.EmitLeaf(NodeDescriptor.ImmI32(i)));
                var res = sb.EmitSwitchApply(
                    eq,
                    sb.EmitRefClosure((uint)currentIdx),
                    sb.EmitRefClosure((uint)armIdx),
                    sb.PackTuple([PortRef.Node(dupI, PortSlot.Aux1), inp[1], inp[2]]));
                sb.AddWire(res, PortRef.Root(1));
                _owner._templates[swiIdx] = sb.Build();
                currentIdx = swiIdx;
            }

            return currentIdx;
        }

        /// <summary>
        /// Single-pass linear structural-lens update supporting arbitrary nesting depth
        /// (`a.b.c = v`, `self.a.b = v`, `a[i] = v`, `s.arr[i] = v`, `arr[i].field = v`)
        /// without duplicating `a` or intermediate structs.
        /// </summary>
        private bool TryLowerNestedAssignment(Expr target, PortRef newValue)
        {
            // Collect access path from leaf back to root identifier.
            var steps = new List<Expr>();
            var cursor = target;
            while (cursor is MemberAccessExpr or IndexExpr)
            {
                steps.Add(cursor);
                cursor = cursor is MemberAccessExpr ma ? ma.Target : ((IndexExpr)cursor).Target;
            }

            if (cursor is not IdentExpr rootIdent || steps.Count == 0)
            {
                return false;
            }

            steps.Reverse();

            // Resolve root binding (either local variable or implicit `self` field).
            var rootBinding = LookupBinding(rootIdent.Name);
            var frames = new List<LensFrame>(steps.Count + 1);
            PortRef currentPort;

            if (rootBinding is null)
            {
                if (_ownerTypeName is null
                    || _owner.LookupTypeSymbol(_ownerTypeName) is not { } ownerSym
                    || !ownerSym.Fields.ContainsKey(rootIdent.Name))
                {
                    return false;
                }

                rootBinding = LookupBinding("self");
                if (rootBinding is null || rootBinding.IsConsumed)
                {
                    return false;
                }

                rootBinding.IsConsumed = true;
                var selfFields = ownerSym.Fields.Keys.ToList();
                var selfFieldIdx = selfFields.IndexOf(rootIdent.Name);
                var tagNode = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(ownerSym.QualifiedName)));
                _builder.AddWire(rootBinding.Port, PortRef.Node(tagNode, PortSlot.Principal));
                var unpacked = _builder.UnpackTuple(PortRef.Node(tagNode, PortSlot.Aux0), selfFields.Count);
                frames.Add(LensFrame.ForStruct(ownerSym, selfFieldIdx, unpacked));
                currentPort = unpacked[selfFieldIdx];
            }
            else
            {
                if (rootBinding.IsConsumed)
                {
                    return false;
                }

                // Take root port ONCE without duplication.
                rootBinding.IsConsumed = true;
                currentPort = rootBinding.Port;
            }

            // Top-down linear unwind through every intermediate and leaf access step.
            for (var s = 0; s < steps.Count; s++)
            {
                var step = steps[s];
                var isLeaf = s == steps.Count - 1;
                if (step is MemberAccessExpr ma)
                {
                    var parentType = UnwrapMutBorrow(GetEffectiveExprType(ma.Target));
                    if (parentType is not NominalType nom
                        || _owner.LookupTypeSymbol(nom.QualifiedName) is not { } sym
                        || !sym.Fields.ContainsKey(ma.Member))
                    {
                        // Unknown struct fallback: preserve linear wiring by pairing.
                        var combined = _builder.PackTuple([currentPort, newValue]);
                        currentPort = RebuildLensFrames(frames, combined);
                        rootBinding.Port = currentPort;
                        rootBinding.IsConsumed = false;
                        return true;
                    }

                    var fieldNames = sym.Fields.Keys.ToList();
                    var fieldIdx = fieldNames.IndexOf(ma.Member);
                    var tagNode = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(sym.QualifiedName)));
                    _builder.AddWire(currentPort, PortRef.Node(tagNode, PortSlot.Principal));
                    var unpacked = _builder.UnpackTuple(PortRef.Node(tagNode, PortSlot.Aux0), fieldNames.Count);
                    frames.Add(LensFrame.ForStruct(sym, fieldIdx, unpacked));
                    currentPort = unpacked[fieldIdx];
                    if (isLeaf)
                    {
                        _builder.Erase(currentPort);
                        currentPort = newValue;
                    }
                }
                else if (step is IndexExpr idx)
                {
                    var arrType = UnwrapMutBorrow(GetEffectiveExprType(idx.Target));
                    var indexPort = LowerExpr(idx.Index);
                    var constIndex = idx.Index is IntLiteralExpr il ? (int?)il.Value : null;

                    if (isLeaf)
                    {
                        currentPort = LowerArrayStore(currentPort, arrType, indexPort, newValue, constIndex);
                    }
                    else if (!IsInlineByteChunkArray(arrType, out _)
                        && arrType is NominalType { Kind: NominalKind.Array, Args.Count: >= 1 } arrNom
                        && arrNom.Args[0].IntValue is long fixedLen and > 0 and <= 256
                        && constIndex.HasValue
                        && constIndex.Value >= 0
                        && constIndex.Value < (int)fixedLen)
                    {
                        // Constant-index fixed tuple array: deconstruct linearly with zero DUP!
                        _builder.Erase(indexPort);
                        var unpacked = _builder.UnpackTuple(currentPort, (int)fixedLen);
                        frames.Add(LensFrame.ForFixedTupleArray(constIndex.Value, unpacked));
                        currentPort = unpacked[constIndex.Value];
                    }
                    else
                    {
                        // Dynamic-index intermediate step (guaranteed Free by VRD4022): load element & keep array/index for store.
                        var dupArr = _builder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                        _builder.AddWire(currentPort, PortRef.Node(dupArr, PortSlot.Principal));
                        var dupIdx = _builder.AddNode(NodeDescriptor.Dup(_owner.AllocateDupLabel()));
                        _builder.AddWire(indexPort, PortRef.Node(dupIdx, PortSlot.Principal));

                        frames.Add(LensFrame.ForDynamicArray(arrType, PortRef.Node(dupArr, PortSlot.Aux1), PortRef.Node(dupIdx, PortSlot.Aux1), constIndex));
                        currentPort = LowerArrayLoad(PortRef.Node(dupArr, PortSlot.Aux0), arrType, PortRef.Node(dupIdx, PortSlot.Aux0), constIndex);
                    }
                }
            }

            rootBinding.Port = RebuildLensFrames(frames, currentPort);
            rootBinding.IsConsumed = false;
            return true;
        }

        private PortRef RebuildLensFrames(List<LensFrame> frames, PortRef leafPort)
        {
            var rebuilt = leafPort;
            for (var i = frames.Count - 1; i >= 0; i--)
            {
                var frame = frames[i];
                switch (frame.Kind)
                {
                    case LensFrameKind.Struct:
                        {
                            frame.Siblings![frame.SlotIndex] = rebuilt;
                            var packed = _builder.PackTuple(frame.Siblings);
                            var outTag = _builder.AddNode(NodeDescriptor.Tag(_owner.GetOrCreateTypeTag(frame.StructSym!.QualifiedName)));
                            _builder.AddWire(PortRef.Node(outTag, PortSlot.Aux0), packed);
                            rebuilt = PortRef.Node(outTag, PortSlot.Principal);
                            break;
                        }

                    case LensFrameKind.FixedTupleArray:
                        {
                            frame.Siblings![frame.SlotIndex] = rebuilt;
                            rebuilt = _builder.PackTuple(frame.Siblings);
                            break;
                        }

                    case LensFrameKind.DynamicArray:
                        {
                            rebuilt = LowerArrayStore(frame.ParentPort, frame.ArrayType!, frame.IndexPort, rebuilt, frame.ConstIndex);
                            break;
                        }
                }
            }

            return rebuilt;
        }

        private enum LensFrameKind
        {
            Struct,
            FixedTupleArray,
            DynamicArray,
        }

        private readonly record struct LensFrame(
            LensFrameKind Kind,
            TypeSymbol? StructSym,
            int SlotIndex,
            PortRef[]? Siblings,
            VerdandiType? ArrayType,
            PortRef ParentPort,
            PortRef IndexPort,
            int? ConstIndex)
        {
            public static LensFrame ForStruct(TypeSymbol sym, int fieldIndex, PortRef[] siblings) =>
                new(LensFrameKind.Struct, sym, fieldIndex, siblings, null, default, default, null);

            public static LensFrame ForFixedTupleArray(int elemIndex, PortRef[] siblings) =>
                new(LensFrameKind.FixedTupleArray, null, elemIndex, siblings, null, default, default, null);

            public static LensFrame ForDynamicArray(VerdandiType arrayType, PortRef parentPort, PortRef indexPort, int? constIndex) =>
                new(LensFrameKind.DynamicArray, null, -1, null, arrayType, parentPort, indexPort, constIndex);
        }
    }
}
