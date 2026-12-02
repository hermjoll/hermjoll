using System.Globalization;
using System.Text;
using Verdandi.Frontend.TypeCheck;

namespace Verdandi.Interpreter.Ir;

public abstract class VerdandiValue
{
    public abstract VerdandiType RuntimeType { get; }

    public abstract string ToCanonicalString();

    public abstract bool ValueEquals(VerdandiValue other);

    /// <summary>
    /// Returns a deep copy when copying a <c>Free</c> mutable container (<see cref="StructValue"/>,
    /// <see cref="ArrayValue"/>, or <see cref="TupleValue"/> containing one) by value so copied
    /// values never silently alias. Immutable primitives, linear values, and borrows return <c>this</c>.
    /// </summary>
    public virtual VerdandiValue CloneForValueCopy() => this;

    public sealed override string ToString() => ToCanonicalString();
}

public sealed class IntValue : VerdandiValue
{
    public IntValue(long value, PrimitiveType intType)
    {
        ArgumentNullException.ThrowIfNull(intType);
        if (!intType.IsSignedInt)
        {
            throw new ArgumentException($"Expected signed integer type, got '{intType.Name}'.", nameof(intType));
        }

        Value = value;
        IntType = intType;
    }

    public long Value { get; }

    public PrimitiveType IntType { get; }

    public override VerdandiType RuntimeType => IntType;

    public static bool IsInRange(long value, PrimitiveType intType)
    {
        ArgumentNullException.ThrowIfNull(intType);
        return intType.Name switch
        {
            "i8" => value is >= sbyte.MinValue and <= sbyte.MaxValue,
            "i16" => value is >= short.MinValue and <= short.MaxValue,
            "i32" => value is >= int.MinValue and <= int.MaxValue,
            "i64" => true,
            _ => false,
        };
    }

    public static long MinValueFor(PrimitiveType intType)
    {
        ArgumentNullException.ThrowIfNull(intType);
        return intType.Name switch
        {
            "i8" => sbyte.MinValue,
            "i16" => short.MinValue,
            "i32" => int.MinValue,
            "i64" => long.MinValue,
            _ => throw new ArgumentException($"Not a signed integer type: '{intType.Name}'.", nameof(intType)),
        };
    }

    public override string ToCanonicalString() =>
        string.Concat(Value.ToString(CultureInfo.InvariantCulture), ":", IntType.Name);

    public override bool ValueEquals(VerdandiValue other) =>
        other is IntValue iv && Value == iv.Value && IntType.Equals(iv.IntType);
}

public sealed class UIntValue : VerdandiValue
{
    public UIntValue(ulong value, PrimitiveType intType)
    {
        ArgumentNullException.ThrowIfNull(intType);
        if (!intType.IsUnsignedInt)
        {
            throw new ArgumentException($"Expected unsigned integer type, got '{intType.Name}'.", nameof(intType));
        }

        Value = value;
        IntType = intType;
    }

    public ulong Value { get; }

    public PrimitiveType IntType { get; }

    public override VerdandiType RuntimeType => IntType;

    public static bool IsInRange(ulong value, PrimitiveType intType)
    {
        ArgumentNullException.ThrowIfNull(intType);
        return intType.Name switch
        {
            "u8" => value <= byte.MaxValue,
            "u16" => value <= ushort.MaxValue,
            "u32" => value <= uint.MaxValue,
            "u64" => true,
            _ => false,
        };
    }

    public override string ToCanonicalString() =>
        string.Concat(Value.ToString(CultureInfo.InvariantCulture), ":", IntType.Name);

    public override bool ValueEquals(VerdandiValue other) =>
        other is UIntValue uv && Value == uv.Value && IntType.Equals(uv.IntType);
}

public sealed class FloatValue : VerdandiValue
{
    public FloatValue(double value, PrimitiveType floatType)
    {
        ArgumentNullException.ThrowIfNull(floatType);
        if (!floatType.IsFloat)
        {
            throw new ArgumentException($"Expected floating-point type, got '{floatType.Name}'.", nameof(floatType));
        }

        Value = floatType.Name == "f32" ? (float)value : value;
        FloatType = floatType;
    }

    public double Value { get; }

    public PrimitiveType FloatType { get; }

    public override VerdandiType RuntimeType => FloatType;

    public override string ToCanonicalString() =>
        string.Concat(Value.ToString("R", CultureInfo.InvariantCulture), ":", FloatType.Name);

    public override bool ValueEquals(VerdandiValue other) =>
        other is FloatValue fv && BitConverter.DoubleToInt64Bits(Value) == BitConverter.DoubleToInt64Bits(fv.Value) && FloatType.Equals(fv.FloatType);
}

public sealed class BoolValue : VerdandiValue
{
    public static readonly BoolValue True = new(true);
    public static readonly BoolValue False = new(false);

    private BoolValue(bool value)
    {
        Value = value;
    }

    public bool Value { get; }

    public override VerdandiType RuntimeType => PrimitiveType.Bool;

    public static BoolValue From(bool value) => value ? True : False;

    public override string ToCanonicalString() => Value ? "true" : "false";

    public override bool ValueEquals(VerdandiValue other) =>
        other is BoolValue bv && Value == bv.Value;
}

public sealed class StringValue : VerdandiValue
{
    public StringValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public string Value { get; }

    public override VerdandiType RuntimeType => PrimitiveType.Str;

    public override string ToCanonicalString() => string.Concat("\"", Value, "\"");

    public override bool ValueEquals(VerdandiValue other) =>
        other is StringValue sv && string.Equals(Value, sv.Value, StringComparison.Ordinal);
}

public sealed class NoneValue : VerdandiValue
{
    public static readonly NoneValue Instance = new();

    private NoneValue()
    {
    }

    public override VerdandiType RuntimeType => NoneType.Instance;

    public override string ToCanonicalString() => "None";

    public override bool ValueEquals(VerdandiValue other) => other is NoneValue;
}

public sealed class RangeValue : VerdandiValue
{
    public RangeValue(long start, long boundEnd, bool isInclusive, PrimitiveType? elementType = null)
    {
        ElementType = elementType ?? PrimitiveType.I32;
        if (!ElementType.IsSignedInt)
        {
            throw new ArgumentException($"Expected signed integer type, got '{ElementType.Name}'.", nameof(elementType));
        }

        Start = start;
        BoundEnd = boundEnd;
        IsInclusive = isInclusive;
    }

    private RangeValue(ulong unsignedStart, ulong unsignedEnd, bool isInclusive, PrimitiveType elementType)
    {
        ElementType = elementType;
        UnsignedStart = unsignedStart;
        UnsignedEnd = unsignedEnd;
        IsInclusive = isInclusive;
    }

    public static RangeValue FromUnsigned(ulong start, ulong boundEnd, bool isInclusive, PrimitiveType elementType)
    {
        ArgumentNullException.ThrowIfNull(elementType);
        if (!elementType.IsUnsignedInt)
        {
            throw new ArgumentException($"Expected unsigned integer type, got '{elementType.Name}'.", nameof(elementType));
        }

        return new RangeValue(start, boundEnd, isInclusive, elementType);
    }

    public long Start { get; }

    public long BoundEnd { get; }

    public ulong UnsignedStart { get; }

    public ulong UnsignedEnd { get; }

    public PrimitiveType ElementType { get; }

    public bool IsUnsigned => ElementType.IsUnsignedInt;

    public bool IsInclusive { get; }

    public override VerdandiType RuntimeType => PrimitiveType.Range;

    public override string ToCanonicalString() =>
        IsUnsigned
            ? string.Format(
                CultureInfo.InvariantCulture,
                "{0}{1}{2}",
                UnsignedStart,
                IsInclusive ? "..=" : "..",
                UnsignedEnd)
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0}{1}{2}",
                Start,
                IsInclusive ? "..=" : "..",
                BoundEnd);

    public override bool ValueEquals(VerdandiValue other) =>
        other is RangeValue rv
        && ElementType.Equals(rv.ElementType)
        && IsInclusive == rv.IsInclusive
        && (IsUnsigned
            ? UnsignedStart == rv.UnsignedStart && UnsignedEnd == rv.UnsignedEnd
            : Start == rv.Start && BoundEnd == rv.BoundEnd);
}

public sealed class TupleValue : VerdandiValue
{
    private readonly VerdandiType _runtimeType;

    public TupleValue(IReadOnlyList<VerdandiValue> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        Elements = elements;
        var elemTypes = new VerdandiType[elements.Count];
        for (var i = 0; i < elements.Count; i++)
        {
            elemTypes[i] = elements[i].RuntimeType;
        }

        _runtimeType = new TupleType(elemTypes);
    }

    public IReadOnlyList<VerdandiValue> Elements { get; }

    public override VerdandiType RuntimeType => _runtimeType;

    public override string ToCanonicalString()
    {
        var sb = new StringBuilder();
        sb.Append('(');
        for (var i = 0; i < Elements.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(Elements[i].ToCanonicalString());
        }

        sb.Append(')');
        return sb.ToString();
    }

    public override bool ValueEquals(VerdandiValue other)
    {
        if (other is not TupleValue tv || tv.Elements.Count != Elements.Count)
        {
            return false;
        }

        for (var i = 0; i < Elements.Count; i++)
        {
            if (!Elements[i].ValueEquals(tv.Elements[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override VerdandiValue CloneForValueCopy()
    {
        VerdandiValue[]? cloned = null;
        for (var i = 0; i < Elements.Count; i++)
        {
            var copy = Elements[i].CloneForValueCopy();
            if (!ReferenceEquals(copy, Elements[i]))
            {
                if (cloned is null)
                {
                    cloned = new VerdandiValue[Elements.Count];
                    for (var j = 0; j < i; j++)
                    {
                        cloned[j] = Elements[j];
                    }
                }

                cloned[i] = copy;
            }
            else if (cloned is not null)
            {
                cloned[i] = Elements[i];
            }
        }

        return cloned is null ? this : new TupleValue(cloned);
    }
}

public sealed class StructValue : VerdandiValue
{
    private readonly Dictionary<string, VerdandiValue> _fields;
    private readonly IReadOnlySet<string> _immutableFields;
    private readonly NominalType _nominalType;

    public StructValue(
        string qualifiedName,
        bool isMutable,
        bool isLinear,
        Dictionary<string, VerdandiValue> fields,
        IReadOnlySet<string> immutableFields)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(immutableFields);

        QualifiedName = qualifiedName;
        IsMutable = isMutable;
        IsLinear = isLinear;
        _fields = fields;
        _immutableFields = immutableFields;
        _nominalType = new NominalType(qualifiedName, NominalKind.Struct, isLinear);
    }

    public string QualifiedName { get; }

    public bool IsMutable { get; private set; }

    public bool IsLinear { get; }

    public IReadOnlyDictionary<string, VerdandiValue> Fields => _fields;

    public override VerdandiType RuntimeType => IsMutable ? new MutType(_nominalType) : _nominalType;

    public NominalType NominalType => _nominalType;

    public bool TryGetField(string name, out VerdandiValue? value) => _fields.TryGetValue(name, out value);

    public bool IsFieldImmutable(string name) => _immutableFields.Contains(name);

    public bool TrySetField(string name, VerdandiValue value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (!IsMutable || _immutableFields.Contains(name) || !_fields.ContainsKey(name))
        {
            return false;
        }

        _fields[name] = value;
        return true;
    }

    public void Freeze() => IsMutable = false;

    public override VerdandiValue CloneForValueCopy()
    {
        if (IsLinear)
        {
            return this;
        }

        var clonedFields = new Dictionary<string, VerdandiValue>(_fields.Count, StringComparer.Ordinal);
        foreach (var kv in _fields)
        {
            clonedFields[kv.Key] = kv.Value.CloneForValueCopy();
        }

        return new StructValue(QualifiedName, IsMutable, isLinear: false, clonedFields, _immutableFields);
    }

    public override string ToCanonicalString()
    {
        var sb = new StringBuilder();
        if (IsMutable)
        {
            sb.Append("mut ");
        }

        sb.Append(QualifiedName);
        sb.Append('{');
        var keys = _fields.Keys.OrderBy(static k => k, StringComparer.Ordinal);
        var first = true;
        foreach (var k in keys)
        {
            if (!first)
            {
                sb.Append(", ");
            }

            first = false;
            sb.Append(k);
            sb.Append('=');
            sb.Append(_fields[k].ToCanonicalString());
        }

        sb.Append('}');
        return sb.ToString();
    }

    public override bool ValueEquals(VerdandiValue other)
    {
        if (other is not StructValue sv
            || !string.Equals(QualifiedName, sv.QualifiedName, StringComparison.Ordinal)
            || _fields.Count != sv._fields.Count)
        {
            return false;
        }

        foreach (var kv in _fields)
        {
            if (!sv._fields.TryGetValue(kv.Key, out var otherVal) || !kv.Value.ValueEquals(otherVal))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class SingletonValue : VerdandiValue
{
    private readonly Dictionary<string, VerdandiValue> _fields;
    private readonly NominalType _nominalType;

    public SingletonValue(string qualifiedName, bool isLinear, Dictionary<string, VerdandiValue> fields)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        ArgumentNullException.ThrowIfNull(fields);
        QualifiedName = qualifiedName;
        IsLinear = isLinear;
        _fields = fields;
        _nominalType = new NominalType(qualifiedName, NominalKind.Singleton, isLinear);
    }

    public string QualifiedName { get; }

    public bool IsLinear { get; }

    public IReadOnlyDictionary<string, VerdandiValue> Fields => _fields;

    public override VerdandiType RuntimeType => _nominalType;

    public bool TryGetField(string name, out VerdandiValue? value) => _fields.TryGetValue(name, out value);

    public override string ToCanonicalString() => QualifiedName;

    public override bool ValueEquals(VerdandiValue other) =>
        other is SingletonValue sv && string.Equals(QualifiedName, sv.QualifiedName, StringComparison.Ordinal);
}

public sealed class ArrayValue : VerdandiValue
{
    private readonly VerdandiValue[] _elements;
    private readonly NominalType _nominalType;

    public ArrayValue(VerdandiType elementType, VerdandiValue[] elements, bool isMutable)
    {
        ArgumentNullException.ThrowIfNull(elementType);
        ArgumentNullException.ThrowIfNull(elements);
        ElementType = elementType;
        _elements = elements;
        IsMutable = isMutable;
        _nominalType = new NominalType(
            "Array",
            NominalKind.Array,
            isDeclaredLinear: false,
            [TypeArg.FromInt(elements.Length), TypeArg.FromType(elementType)]);
    }

    public VerdandiType ElementType { get; }

    public int Length => _elements.Length;

    public bool IsMutable { get; }

    public override VerdandiType RuntimeType => IsMutable ? new MutType(_nominalType) : _nominalType;

    public VerdandiValue GetAt(int index) => _elements[index];

    public void SetAt(int index, VerdandiValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _elements[index] = value;
    }

    public ArrayValue Slice(int start, int length)
    {
        var copy = new VerdandiValue[length];
        for (var i = 0; i < length; i++)
        {
            copy[i] = _elements[start + i].CloneForValueCopy();
        }

        return new ArrayValue(ElementType, copy, isMutable: false);
    }

    public override VerdandiValue CloneForValueCopy()
    {
        var copy = new VerdandiValue[_elements.Length];
        for (var i = 0; i < _elements.Length; i++)
        {
            copy[i] = _elements[i].CloneForValueCopy();
        }

        return new ArrayValue(ElementType, copy, IsMutable);
    }

    public override string ToCanonicalString()
    {
        var sb = new StringBuilder();
        sb.Append('[');
        for (var i = 0; i < _elements.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(_elements[i].ToCanonicalString());
        }

        sb.Append(']');
        return sb.ToString();
    }

    public override bool ValueEquals(VerdandiValue other)
    {
        if (other is not ArrayValue av || av._elements.Length != _elements.Length)
        {
            return false;
        }

        for (var i = 0; i < _elements.Length; i++)
        {
            if (!_elements[i].ValueEquals(av._elements[i]))
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class LaterValue : VerdandiValue
{
    private readonly NominalType _nominalType;

    public LaterValue(int id, VerdandiType innerType)
    {
        ArgumentNullException.ThrowIfNull(innerType);
        Id = id;
        InnerType = innerType;
        _nominalType = new NominalType("Later", NominalKind.Later, isDeclaredLinear: true, [TypeArg.FromType(innerType)]);
    }

    public int Id { get; }

    public VerdandiType InnerType { get; }

    public bool IsFulfilled { get; private set; }

    public bool IsConsumed { get; private set; }

    public VerdandiValue? FulfilledValue { get; private set; }

    public override VerdandiType RuntimeType => _nominalType;

    public bool TryFill(VerdandiValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (IsFulfilled)
        {
            return false;
        }

        FulfilledValue = value;
        IsFulfilled = true;
        return true;
    }

    public bool TryConsume(out VerdandiValue? value)
    {
        if (!IsFulfilled || IsConsumed)
        {
            value = null;
            return false;
        }

        IsConsumed = true;
        value = FulfilledValue;
        return true;
    }

    public override string ToCanonicalString() =>
        IsFulfilled
            ? string.Format(CultureInfo.InvariantCulture, "Later#{0}({1})", Id, FulfilledValue!.ToCanonicalString())
            : string.Format(CultureInfo.InvariantCulture, "Later#{0}(pending)", Id);

    public override bool ValueEquals(VerdandiValue other) =>
        other is LaterValue lv && Id == lv.Id;
}

public sealed record ActorMessage(
    string MethodName,
    IReadOnlyDictionary<string, VerdandiValue> Arguments,
    LaterValue? ReplyPromise);

public sealed class ActorInstance
{
    private readonly Dictionary<string, VerdandiValue> _fields;
    private readonly Queue<ActorMessage> _mailbox = new();

    public ActorInstance(int id, string qualifiedName, Dictionary<string, VerdandiValue> fields)
    {
        ArgumentNullException.ThrowIfNull(qualifiedName);
        ArgumentNullException.ThrowIfNull(fields);
        Id = id;
        QualifiedName = qualifiedName;
        _fields = fields;
    }

    public int Id { get; }

    public string QualifiedName { get; }

    public IReadOnlyDictionary<string, VerdandiValue> Fields => _fields;

    public int PendingMessageCount => _mailbox.Count;

    public bool TryGetField(string name, out VerdandiValue? value) => _fields.TryGetValue(name, out value);

    public bool TrySetField(string name, VerdandiValue value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (!_fields.ContainsKey(name))
        {
            return false;
        }

        _fields[name] = value;
        return true;
    }

    public void Enqueue(ActorMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _mailbox.Enqueue(message);
    }

    public bool TryDequeue(out ActorMessage? message) => _mailbox.TryDequeue(out message);
}

public sealed class ActorHandleValue : VerdandiValue
{
    private readonly NominalType _nominalType;

    public ActorHandleValue(ActorInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Instance = instance;
        _nominalType = new NominalType(instance.QualifiedName, NominalKind.Actor, isDeclaredLinear: true);
    }

    public ActorInstance Instance { get; }

    public override VerdandiType RuntimeType => _nominalType;

    public override string ToCanonicalString() =>
        string.Format(CultureInfo.InvariantCulture, "Actor<{0}>#{1}", Instance.QualifiedName, Instance.Id);

    public override bool ValueEquals(VerdandiValue other) =>
        other is ActorHandleValue ah && ah.Instance.Id == Instance.Id;
}

public sealed class BorrowRefValue : VerdandiValue
{
    private readonly Func<VerdandiValue> _read;
    private readonly Action<VerdandiValue>? _write;

    public BorrowRefValue(
        Func<VerdandiValue> read,
        Action<VerdandiValue>? write,
        bool isMutable,
        string targetPath)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(targetPath);
        _read = read;
        _write = write;
        IsMutable = isMutable;
        TargetPath = targetPath;
    }

    public bool IsMutable { get; }

    public string TargetPath { get; }

    public override VerdandiType RuntimeType => new BorrowType(ReadValue().RuntimeType, IsMutable);

    public VerdandiValue ReadValue() => _read();

    public bool TryWriteValue(VerdandiValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!IsMutable || _write is null)
        {
            return false;
        }

        _write(value);
        return true;
    }

    public override string ToCanonicalString() => ReadValue().ToCanonicalString();

    public override bool ValueEquals(VerdandiValue other) =>
        ReadValue().ValueEquals(other is BorrowRefValue br ? br.ReadValue() : other);
}
