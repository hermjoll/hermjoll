namespace Verdandi.Frontend.TypeCheck;

/// <summary>
/// Provides nominal interface conformance facts to the subtyping and DNF algebra engine.
/// </summary>
public interface INominalHierarchy
{
    /// <summary>
    /// Returns true iff concrete type <paramref name="concreteQualifiedName"/> explicitly declares
    /// <c>implements</c> for interface <paramref name="interfaceQualifiedName"/>.
    /// </summary>
    bool IsImplementedBy(string concreteQualifiedName, string interfaceQualifiedName);

    /// <summary>
    /// Returns the instantiated interface types implemented by <paramref name="concreteType"/>.
    /// </summary>
    IReadOnlyList<NominalType> GetImplementedInterfaces(NominalType concreteType);
}

public sealed class EmptyNominalHierarchy : INominalHierarchy
{
    public static readonly EmptyNominalHierarchy Instance = new();

    private EmptyNominalHierarchy()
    {
    }

    public bool IsImplementedBy(string concreteQualifiedName, string interfaceQualifiedName) => false;

    public IReadOnlyList<NominalType> GetImplementedInterfaces(NominalType concreteType) => [];
}

/// <summary>
/// Implements Verdandi's canonical DNF type algebra, factored tuple representation,
/// coinductive F-bounded polymorphism, and exact semantic product-over-union subtyping.
/// </summary>
public sealed class TypeAlgebra
{
    private const int MaxProductSplitDepth = 32;
    private readonly INominalHierarchy _hierarchy;

    public TypeAlgebra(INominalHierarchy? hierarchy = null)
    {
        _hierarchy = hierarchy ?? EmptyNominalHierarchy.Instance;
    }

    public VerdandiType Canonicalize(VerdandiType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type switch
        {
            UnionType u => MakeUnion(u.Clauses.Select(Canonicalize)),
            IntersectionType i => MakeIntersection(i.Atoms.Select(Canonicalize)),
            TupleType t => MakeTuple(t.Elements.Select(Canonicalize)),
            MutType m => new MutType(Canonicalize(m.Inner)),
            BorrowType b => new BorrowType(Canonicalize(b.Inner), b.IsMutable),
            NominalType n when n.Args.Count > 0 => CanonicalizeNominal(n),
            _ => type,
        };
    }

    public VerdandiType MakeTuple(IEnumerable<VerdandiType> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        var list = new List<VerdandiType>();
        foreach (var e in elements)
        {
            var c = Canonicalize(e);
            if (c is NeverType)
            {
                return NeverType.Instance;
            }

            list.Add(c);
        }

        if (list.Count == 0)
        {
            return NoneType.Instance;
        }

        if (list.Count == 1)
        {
            return list[0];
        }

        // Factored canonical form: keep each element independently in ordered DNF.
        return new TupleType(list);
    }

    public VerdandiType MakeUnion(params VerdandiType[] types) => MakeUnion((IEnumerable<VerdandiType>)types);

    public VerdandiType MakeUnion(IEnumerable<VerdandiType> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        var flat = new List<VerdandiType>();

        foreach (var raw in types)
        {
            var t = Canonicalize(raw);
            if (t is AnyType)
            {
                return AnyType.Instance;
            }

            if (t is NeverType)
            {
                continue;
            }

            if (t is UnionType u)
            {
                flat.AddRange(u.Clauses);
            }
            else
            {
                flat.Add(t);
            }
        }

        if (flat.Count == 0)
        {
            return NeverType.Instance;
        }

        // Deduplicate & subtype-absorb: if A <: B, keep B (drop A).
        var reduced = new List<VerdandiType>(flat.Count);
        foreach (var candidate in flat)
        {
            var absorbed = false;
            for (var i = reduced.Count - 1; i >= 0; i--)
            {
                var existing = reduced[i];
                if (existing.Equals(candidate) || IsSubtype(candidate, existing))
                {
                    absorbed = true;
                    break;
                }

                if (IsSubtype(existing, candidate))
                {
                    reduced.RemoveAt(i);
                }
            }

            if (!absorbed)
            {
                reduced.Add(candidate);
            }
        }

        if (reduced.Count == 0)
        {
            return NeverType.Instance;
        }

        if (reduced.Count == 1)
        {
            return reduced[0];
        }

        reduced.Sort(static (a, b) => string.CompareOrdinal(a.CanonicalKey, b.CanonicalKey));
        return new UnionType(reduced);
    }

    public VerdandiType MakeIntersection(params VerdandiType[] types) => MakeIntersection((IEnumerable<VerdandiType>)types);

    public VerdandiType MakeIntersection(IEnumerable<VerdandiType> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        var flat = new List<VerdandiType>();
        foreach (var raw in types)
        {
            var t = Canonicalize(raw);
            if (t is NeverType)
            {
                return NeverType.Instance;
            }

            if (t is AnyType)
            {
                continue;
            }

            if (t is IntersectionType inter)
            {
                flat.AddRange(inter.Atoms);
            }
            else
            {
                flat.Add(t);
            }
        }

        if (flat.Count == 0)
        {
            return AnyType.Instance;
        }

        // Distribute & over |: (A | B) & C => (A & C) | (B & C).
        for (var i = 0; i < flat.Count; i++)
        {
            if (flat[i] is UnionType union)
            {
                var others = new List<VerdandiType>(flat.Count - 1);
                for (var j = 0; j < flat.Count; j++)
                {
                    if (j != i)
                    {
                        others.Add(flat[j]);
                    }
                }

                var distributed = new List<VerdandiType>(union.Clauses.Count);
                foreach (var clause in union.Clauses)
                {
                    var branch = new List<VerdandiType>(others.Count + 1) { clause };
                    branch.AddRange(others);
                    distributed.Add(MakeIntersection(branch));
                }

                return MakeUnion(distributed);
            }
        }

        // Pointwise merge for tuples and disjointness checks.
        var reduced = new List<VerdandiType>(flat.Count);
        foreach (var candidate in flat)
        {
            var current = candidate;
            var dropCurrent = false;

            for (var i = reduced.Count - 1; i >= 0; i--)
            {
                var existing = reduced[i];

                // Pointwise tuple intersection: (A1, B1) & (A2, B2) == (A1 & A2, B1 & B2)
                if (existing is TupleType t1 && current is TupleType t2)
                {
                    if (t1.Elements.Count != t2.Elements.Count)
                    {
                        return NeverType.Instance;
                    }

                    var mergedElems = new VerdandiType[t1.Elements.Count];
                    for (var k = 0; k < mergedElems.Length; k++)
                    {
                        mergedElems[k] = MakeIntersection(t1.Elements[k], t2.Elements[k]);
                        if (mergedElems[k] is NeverType)
                        {
                            return NeverType.Instance;
                        }
                    }

                    current = new TupleType(mergedElems);
                    reduced.RemoveAt(i);
                    continue;
                }

                if (AreDisjoint(existing, current))
                {
                    return NeverType.Instance;
                }

                // Subtype absorption: if A <: B, then A & B -> A.
                if (existing.Equals(current) || IsSubtype(existing, current))
                {
                    dropCurrent = true;
                    break;
                }

                if (IsSubtype(current, existing))
                {
                    reduced.RemoveAt(i);
                }
            }

            if (!dropCurrent)
            {
                reduced.Add(current);
            }
        }

        if (reduced.Count == 0)
        {
            return AnyType.Instance;
        }

        if (reduced.Count == 1)
        {
            return reduced[0];
        }

        reduced.Sort(static (a, b) => string.CompareOrdinal(a.CanonicalKey, b.CanonicalKey));
        return new IntersectionType(reduced);
    }

    public bool IsSubtype(VerdandiType sub, VerdandiType super)
    {
        ArgumentNullException.ThrowIfNull(sub);
        ArgumentNullException.ThrowIfNull(super);
        var assumptions = new HashSet<(string, string)>();
        return IsSubtypeCore(sub, super, assumptions, splitDepth: 0);
    }

    private bool IsSubtypeCore(
        VerdandiType sub,
        VerdandiType super,
        HashSet<(string, string)> assumptions,
        int splitDepth)
    {
        if (sub.Equals(super))
        {
            return true;
        }

        if (sub is NeverType || super is AnyType)
        {
            return true;
        }

        if (super is NeverType || sub is AnyType)
        {
            return false;
        }

        // Coinductive guard for F-bounded polymorphism and recursive bounds.
        var pair = (sub.CanonicalKey, super.CanonicalKey);
        if (!assumptions.Add(pair))
        {
            return true;
        }

        try
        {
            // Union on LHS: (A | B) <: C iff A <: C and B <: C.
            if (sub is UnionType subUnion)
            {
                foreach (var clause in subUnion.Clauses)
                {
                    if (!IsSubtypeCore(clause, super, assumptions, splitDepth))
                    {
                        return false;
                    }
                }

                return true;
            }

            // Intersection on RHS: A <: (B & C) iff A <: B and A <: C.
            if (super is IntersectionType superInter)
            {
                foreach (var atom in superInter.Atoms)
                {
                    if (!IsSubtypeCore(sub, atom, assumptions, splitDepth))
                    {
                        return false;
                    }
                }

                return true;
            }

            // Lazily distribute product over union when LHS is a tuple containing union elements.
            if (sub is TupleType subTuple && splitDepth < MaxProductSplitDepth)
            {
                for (var i = 0; i < subTuple.Elements.Count; i++)
                {
                    if (subTuple.Elements[i] is UnionType elemUnion)
                    {
                        foreach (var clause in elemUnion.Clauses)
                        {
                            var branchElems = new VerdandiType[subTuple.Elements.Count];
                            for (var j = 0; j < branchElems.Length; j++)
                            {
                                branchElems[j] = j == i ? clause : subTuple.Elements[j];
                            }

                            var branchTuple = new TupleType(branchElems);
                            if (!IsSubtypeCore(branchTuple, super, assumptions, splitDepth + 1))
                            {
                                return false;
                            }
                        }

                        return true;
                    }
                }
            }

            // Union on RHS: A <: (B | C)
            if (super is UnionType superUnion)
            {
                foreach (var clause in superUnion.Clauses)
                {
                    if (IsSubtypeCore(sub, clause, assumptions, splitDepth))
                    {
                        return true;
                    }
                }

                return false;
            }

            // Intersection on LHS: (A & B) <: C if some atom is <: C.
            if (sub is IntersectionType subInter)
            {
                foreach (var atom in subInter.Atoms)
                {
                    if (IsSubtypeCore(atom, super, assumptions, splitDepth))
                    {
                        return true;
                    }
                }

                return false;
            }

            // Mutability and borrowing subtyping:
            // Owned `mut T` can freeze to `T` in O(1) when passed where `T` is expected?
            // Note: `mut T` is compatible with `T` for freezing, and `borrow! T` <: `borrow T`.
            if (sub is MutType subMut && super is MutType superMut)
            {
                return IsSubtypeCore(subMut.Inner, superMut.Inner, assumptions, splitDepth);
            }

            if (sub is MutType subMutFreeze)
            {
                return IsSubtypeCore(subMutFreeze.Inner, super, assumptions, splitDepth);
            }

            if (sub is BorrowType subBorrow && super is BorrowType superBorrow)
            {
                if (superBorrow.IsMutable)
                {
                    if (!subBorrow.IsMutable)
                    {
                        return false;
                    }

                    // Mutable borrows (`borrow! T`) are invariant in `T`.
                    return IsSubtypeCore(subBorrow.Inner, superBorrow.Inner, assumptions, splitDepth)
                        && IsSubtypeCore(superBorrow.Inner, subBorrow.Inner, assumptions, splitDepth);
                }

                // Read-only borrows (`borrow T`) are covariant in `T` (and `borrow! T <: borrow T`).
                return IsSubtypeCore(subBorrow.Inner, superBorrow.Inner, assumptions, splitDepth);
            }

            // Tuple pointwise subtyping
            if (sub is TupleType st && super is TupleType pt)
            {
                if (st.Elements.Count != pt.Elements.Count)
                {
                    return false;
                }

                for (var i = 0; i < st.Elements.Count; i++)
                {
                    if (!IsSubtypeCore(st.Elements[i], pt.Elements[i], assumptions, splitDepth))
                    {
                        return false;
                    }
                }

                return true;
            }

            // Type variable with upper bound (including F-bounded `t <: IComparable[t]`)
            if (sub is TypeVarType tv)
            {
                if (tv.UpperBound is not null)
                {
                    return IsSubtypeCore(tv.UpperBound, super, assumptions, splitDepth);
                }

                return false;
            }

            // Nominal subtyping
            if (sub is NominalType subNom && super is NominalType superNom)
            {
                if (string.Equals(subNom.QualifiedName, superNom.QualifiedName, StringComparison.Ordinal))
                {
                    return AreTypeArgsCompatible(subNom.Args, superNom.Args, assumptions, splitDepth);
                }

                if (superNom.Kind == NominalKind.Interface
                    && subNom.Kind is NominalKind.Struct or NominalKind.Singleton or NominalKind.Actor)
                {
                    var impls = _hierarchy.GetImplementedInterfaces(subNom);
                    foreach (var impl in impls)
                    {
                        if (string.Equals(impl.QualifiedName, superNom.QualifiedName, StringComparison.Ordinal)
                            && AreTypeArgsCompatible(impl.Args, superNom.Args, assumptions, splitDepth))
                        {
                            return true;
                        }
                    }

                    if (superNom.Args.Count == 0 && _hierarchy.IsImplementedBy(subNom.QualifiedName, superNom.QualifiedName))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        finally
        {
            assumptions.Remove(pair);
        }
    }

    private bool AreTypeArgsCompatible(
        IReadOnlyList<TypeArg> subArgs,
        IReadOnlyList<TypeArg> superArgs,
        HashSet<(string, string)> assumptions,
        int splitDepth)
    {
        if (subArgs.Count != superArgs.Count)
        {
            return false;
        }

        for (var i = 0; i < subArgs.Count; i++)
        {
            var a = subArgs[i];
            var b = superArgs[i];
            if (a.IntValue.HasValue || b.IntValue.HasValue)
            {
                if (a.IntValue != b.IntValue)
                {
                    return false;
                }
            }
            else if (a.ParamName is not null || b.ParamName is not null)
            {
                if (!string.Equals(a.ParamName, b.ParamName, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            else if (a.TypeValue is not null && b.TypeValue is not null)
            {
                if (!IsSubtypeCore(a.TypeValue, b.TypeValue, assumptions, splitDepth))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private NominalType CanonicalizeNominal(NominalType nominal)
    {
        var args = new TypeArg[nominal.Args.Count];
        for (var i = 0; i < nominal.Args.Count; i++)
        {
            var a = nominal.Args[i];
            args[i] = a.TypeValue is not null ? TypeArg.FromType(Canonicalize(a.TypeValue)) : a;
        }

        return new NominalType(nominal.QualifiedName, nominal.Kind, nominal.IsDeclaredLinear, args);
    }

    private static bool AreDisjoint(VerdandiType a, VerdandiType b)
    {
        if (a.Equals(b))
        {
            return false;
        }

        // Interfaces and type variables can intersect with concrete types or other interfaces.
        if (a is TypeVarType || b is TypeVarType)
        {
            return false;
        }

        if (a is NominalType { Kind: NominalKind.Interface } || b is NominalType { Kind: NominalKind.Interface })
        {
            return false;
        }

        // Two distinct primitives, singletons, None, structs, or actors are disjoint.
        if (IsConcreteLeaf(a) && IsConcreteLeaf(b))
        {
            if (a is NominalType na && b is NominalType nb
                && string.Equals(na.QualifiedName, nb.QualifiedName, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        // Tuple vs non-tuple concrete leaf is disjoint.
        if ((a is TupleType && IsConcreteLeaf(b)) || (b is TupleType && IsConcreteLeaf(a)))
        {
            return true;
        }

        return false;
    }

    private static bool IsConcreteLeaf(VerdandiType t) =>
        t is PrimitiveType or NoneType
            or NominalType { Kind: NominalKind.Struct or NominalKind.Singleton or NominalKind.Actor or NominalKind.Array or NominalKind.Later };
}
