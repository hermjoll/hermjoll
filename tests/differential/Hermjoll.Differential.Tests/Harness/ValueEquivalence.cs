using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Laeradr.Isa.Model;
using Laeradr.Simulator;
using Laeradr.Simulator.Tile;
using Verdandi.Interpreter.Eval;
using Verdandi.Interpreter.Ir;

namespace Hermjoll.Differential.Tests.Harness;

internal sealed record ValueEquivalenceResult(bool IsEquivalent, string? DifferenceReason = null)
{
    public static ValueEquivalenceResult Equivalent { get; } = new(true);

    public static ValueEquivalenceResult Mismatch(string reason) => new(false, reason);
}

/// <summary>
/// Compares <see cref="EvalResult"/> produced by the reference Verdandi interpreter
/// against the materialized <see cref="SimValue"/> normal form produced by the Laeradr chip simulator.
/// </summary>
internal static class ValueEquivalence
{
    public static ValueEquivalenceResult Compare(
        EvalResult interpreterResult,
        SimulationResult simulationResult,
        SimValue simReturnValue)
    {
        ArgumentNullException.ThrowIfNull(interpreterResult);
        ArgumentNullException.ThrowIfNull(simulationResult);
        ArgumentNullException.ThrowIfNull(simReturnValue);

        if (!simulationResult.ReachedNormalForm)
        {
            return ValueEquivalenceResult.Mismatch(
                $"Simulator did not reach normal form (StepBudgetExhausted={simulationResult.StepBudgetExhausted}, StoppedByBreakpoint={simulationResult.StoppedByBreakpoint}, TotalInteractions={simulationResult.TotalInteractions}).");
        }

        if (interpreterResult.RuntimeError is not null)
        {
            return ValueEquivalenceResult.Mismatch(
                $"Interpreter failed with runtime error '{interpreterResult.RuntimeError}', while simulator produced {FormatSimValue(simReturnValue)}.");
        }

        if (interpreterResult.UnhandledEffect is not null)
        {
            return CompareEffect(interpreterResult.UnhandledEffect, simReturnValue);
        }

        var expected = interpreterResult.Value ?? NoneValue.Instance;
        return CompareValue(expected, simReturnValue, "$");
    }

    private static ValueEquivalenceResult CompareEffect(RuntimeEffect effect, SimValue actual)
    {
        if (actual.Kind != SimValueKind.Err)
        {
            return ValueEquivalenceResult.Mismatch(
                $"Interpreter aborted with unhandled effect '{effect.ToCanonicalString()}', but simulator returned {FormatSimValue(actual)} instead of ERR.");
        }

        var actualCode = actual.AsErrorCode();
        var key = $"{effect.EffectName}.{effect.OpName}";

        return key switch
        {
            "Overflow.Throw" => actualCode == ErrCodes.Overflow
                ? ValueEquivalenceResult.Equivalent
                : ValueEquivalenceResult.Mismatch($"Expected ERR(Overflow={ErrCodes.Overflow}), got ERR({actualCode})."),

            "DivByZero.Throw" => actualCode == ErrCodes.DivByZero
                ? ValueEquivalenceResult.Equivalent
                : ValueEquivalenceResult.Mismatch($"Expected ERR(DivByZero={ErrCodes.DivByZero}), got ERR({actualCode})."),

            "ContractViolation.Throw" => actualCode == ErrCodes.ContractViolation
                ? ValueEquivalenceResult.Equivalent
                : ValueEquivalenceResult.Mismatch($"Expected ERR(ContractViolation={ErrCodes.ContractViolation}), got ERR({actualCode})."),

            "Revoked.Throw" => actualCode == ErrCodes.Revoked
                ? ValueEquivalenceResult.Equivalent
                : ValueEquivalenceResult.Mismatch($"Expected ERR(Revoked={ErrCodes.Revoked}), got ERR({actualCode})."),

            _ => actualCode >= ErrCodes.UserBase
                ? ValueEquivalenceResult.Equivalent
                : ValueEquivalenceResult.Mismatch($"Expected user effect ERR(>= {ErrCodes.UserBase}) for '{key}', got ERR({actualCode})."),
        };
    }

    public static ValueEquivalenceResult CompareValue(VerdandiValue expected, SimValue actual, string path)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        switch (expected)
        {
            case IntValue iv:
                return CompareSignedInt(iv, actual, path);

            case UIntValue uv:
                return CompareUnsignedInt(uv, actual, path);

            case FloatValue fv:
                return CompareFloat(fv, actual, path);

            case BoolValue bv:
                if (actual.Kind != SimValueKind.Bool || actual.AsBool() != bv.Value)
                {
                    return ValueEquivalenceResult.Mismatch(
                        $"{path}: expected bool {bv.Value}, got {FormatSimValue(actual)}.");
                }

                return ValueEquivalenceResult.Equivalent;

            case NoneValue:
                if (actual.Kind != SimValueKind.Singleton || actual.AsSingletonTag() != 0)
                {
                    return ValueEquivalenceResult.Mismatch(
                        $"{path}: expected None (Singleton#0), got {FormatSimValue(actual)}.");
                }

                return ValueEquivalenceResult.Equivalent;

            case SingletonValue sv:
                if (actual.Kind != SimValueKind.Singleton || actual.AsSingletonTag() == 0)
                {
                    return ValueEquivalenceResult.Mismatch(
                        $"{path}: expected singleton '{sv.QualifiedName}' (Singleton#>0), got {FormatSimValue(actual)}.");
                }

                return ValueEquivalenceResult.Equivalent;

            case StringValue strVal:
                return CompareString(strVal, actual, path);

            case TupleValue tv:
                return CompareTuple(tv, actual, path);

            case StructValue structVal:
                return CompareStruct(structVal, actual, path);

            default:
                return ValueEquivalenceResult.Mismatch(
                    $"{path}: unsupported interpreter value kind '{expected.GetType().Name}' ({expected.ToCanonicalString()}) vs {FormatSimValue(actual)}.");
        }
    }

    private static ValueEquivalenceResult CompareSignedInt(IntValue iv, SimValue actual, string path)
    {
        var (expectedKind, actualVal) = iv.IntType.Name switch
        {
            "i8" => (SimValueKind.I8, (long)actual.AsI8()),
            "i16" => (SimValueKind.I16, (long)actual.AsI16()),
            "i32" => (SimValueKind.I32, (long)actual.AsI32()),
            "i64" => (SimValueKind.I64, actual.AsI64()),
            _ => (SimValueKind.Other, 0L),
        };

        if (actual.Kind != expectedKind || actualVal != iv.Value)
        {
            return ValueEquivalenceResult.Mismatch(
                $"{path}: expected {iv.ToCanonicalString()}, got {FormatSimValue(actual)}.");
        }

        return ValueEquivalenceResult.Equivalent;
    }

    private static ValueEquivalenceResult CompareUnsignedInt(UIntValue uv, SimValue actual, string path)
    {
        var (expectedKind, actualVal) = uv.IntType.Name switch
        {
            "u8" => (SimValueKind.U8, (ulong)actual.AsU8()),
            "u16" => (SimValueKind.U16, (ulong)actual.AsU16()),
            "u32" => (SimValueKind.U32, (ulong)actual.AsU32()),
            "u64" => (SimValueKind.U64, actual.AsU64()),
            _ => (SimValueKind.Other, 0UL),
        };

        if (actual.Kind != expectedKind || actualVal != uv.Value)
        {
            return ValueEquivalenceResult.Mismatch(
                $"{path}: expected {uv.ToCanonicalString()}, got {FormatSimValue(actual)}.");
        }

        return ValueEquivalenceResult.Equivalent;
    }

    private static ValueEquivalenceResult CompareFloat(FloatValue fv, SimValue actual, string path)
    {
        if (fv.FloatType.Name == "f32")
        {
            var expectedBits = BitConverter.SingleToUInt32Bits((float)fv.Value);
            if (actual.Kind != SimValueKind.F32 || unchecked((uint)actual.RawScalar) != expectedBits)
            {
                return ValueEquivalenceResult.Mismatch(
                    $"{path}: expected {fv.ToCanonicalString()}, got {FormatSimValue(actual)}.");
            }

            return ValueEquivalenceResult.Equivalent;
        }

        var expected64 = BitConverter.DoubleToUInt64Bits(fv.Value);
        if (actual.Kind != SimValueKind.F64 || actual.RawScalar != expected64)
        {
            return ValueEquivalenceResult.Mismatch(
                $"{path}: expected {fv.ToCanonicalString()}, got {FormatSimValue(actual)}.");
        }

        return ValueEquivalenceResult.Equivalent;
    }

    private static ValueEquivalenceResult CompareString(StringValue expected, SimValue actual, string path)
    {
        if (actual.Kind != SimValueKind.Chunk || actual.ChunkBytes.IsDefault || actual.ChunkBytes.Length < 4)
        {
            return ValueEquivalenceResult.Mismatch(
                $"{path}: expected string chunk \"{expected.Value}\", got {FormatSimValue(actual)}.");
        }

        var span = actual.ChunkBytes.AsSpan();
        var len = BinaryPrimitives.ReadInt32LittleEndian(span[..4]);
        if (len < 0 || 4 + len > span.Length)
        {
            return ValueEquivalenceResult.Mismatch(
                $"{path}: malformed string chunk header (len={len}, chunkBytes={span.Length}).");
        }

        var decoded = Encoding.UTF8.GetString(span.Slice(4, len));
        if (!string.Equals(expected.Value, decoded, StringComparison.Ordinal))
        {
            return ValueEquivalenceResult.Mismatch(
                $"{path}: expected string \"{expected.Value}\", got \"{decoded}\".");
        }

        return ValueEquivalenceResult.Equivalent;
    }

    private static ValueEquivalenceResult CompareTuple(TupleValue expected, SimValue actual, string path)
    {
        var count = expected.Elements.Count;
        if (count == 0)
        {
            return actual.Kind == SimValueKind.Singleton && actual.AsSingletonTag() == 0
                ? ValueEquivalenceResult.Equivalent
                : ValueEquivalenceResult.Mismatch($"{path}: expected empty tuple (Singleton#0), got {FormatSimValue(actual)}.");
        }

        if (count == 1)
        {
            return CompareValue(expected.Elements[0], actual, $"{path}[0]");
        }

        // Right-nested CON (Comb label 0) chain: CON(e0, CON(e1, ... e_{n-1})).
        var current = actual;
        for (var i = 0; i < count - 1; i++)
        {
            if (current.Kind != SimValueKind.Comb || current.LabelOrCode != 0 || current.Left is null || current.Right is null)
            {
                return ValueEquivalenceResult.Mismatch(
                    $"{path}[{i}]: expected CON tuple node for {count}-tuple, got {FormatSimValue(current)}.");
            }

            var elemCmp = CompareValue(expected.Elements[i], current.Left, $"{path}[{i}]");
            if (!elemCmp.IsEquivalent)
            {
                return elemCmp;
            }

            current = current.Right;
        }

        return CompareValue(expected.Elements[count - 1], current, $"{path}[{count - 1}]");
    }

    private static ValueEquivalenceResult CompareStruct(StructValue expected, SimValue actual, string path)
    {
        if (actual.Kind != SimValueKind.Tag || actual.Left is null)
        {
            return ValueEquivalenceResult.Mismatch(
                $"{path}: expected TAG for struct '{expected.QualifiedName}', got {FormatSimValue(actual)}.");
        }

        var fieldValues = expected.Fields.Values.ToList();
        var fieldTuple = new TupleValue(fieldValues);
        return CompareTuple(fieldTuple, actual.Left, $"{path}.{expected.QualifiedName}");
    }

    public static string FormatSimValue(SimValue value) => FormatSimValue(value, maxDepth: 12);

    private static string FormatSimValue(SimValue value, int maxDepth)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (maxDepth <= 0)
        {
            return "...";
        }

        return value.Kind switch
        {
            SimValueKind.Unwired => "<unwired>",
            SimValueKind.Era => "ERA",
            SimValueKind.I8 => string.Create(CultureInfo.InvariantCulture, $"{value.AsI8()}:i8"),
            SimValueKind.I16 => string.Create(CultureInfo.InvariantCulture, $"{value.AsI16()}:i16"),
            SimValueKind.I32 => string.Create(CultureInfo.InvariantCulture, $"{value.AsI32()}:i32"),
            SimValueKind.I64 => string.Create(CultureInfo.InvariantCulture, $"{value.AsI64()}:i64"),
            SimValueKind.U8 => string.Create(CultureInfo.InvariantCulture, $"{value.AsU8()}:u8"),
            SimValueKind.U16 => string.Create(CultureInfo.InvariantCulture, $"{value.AsU16()}:u16"),
            SimValueKind.U32 => string.Create(CultureInfo.InvariantCulture, $"{value.AsU32()}:u32"),
            SimValueKind.U64 => string.Create(CultureInfo.InvariantCulture, $"{value.AsU64()}:u64"),
            SimValueKind.F32 => string.Create(CultureInfo.InvariantCulture, $"{value.AsF32():R}:f32"),
            SimValueKind.F64 => string.Create(CultureInfo.InvariantCulture, $"{value.AsF64():R}:f64"),
            SimValueKind.Bool => value.AsBool() ? "true" : "false",
            SimValueKind.Singleton => value.AsSingletonTag() == 0
                ? "None"
                : string.Create(CultureInfo.InvariantCulture, $"Singleton#{value.AsSingletonTag()}"),
            SimValueKind.Err => string.Create(CultureInfo.InvariantCulture, $"ERR({value.AsErrorCode()})"),
            SimValueKind.Comb => $"CON/{value.LabelOrCode}({(value.Left is null ? "_" : FormatSimValue(value.Left, maxDepth - 1))}, {(value.Right is null ? "_" : FormatSimValue(value.Right, maxDepth - 1))})",
            SimValueKind.Tag => string.Create(CultureInfo.InvariantCulture, $"TAG#{value.RawScalar}({(value.Left is null ? "_" : FormatSimValue(value.Left, maxDepth - 1))})"),
            SimValueKind.Chunk => string.Create(CultureInfo.InvariantCulture, $"CHUNK(len={value.ChunkBytes.Length})"),
            SimValueKind.Ref => string.Create(CultureInfo.InvariantCulture, $"REF({value.RawScalar})"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{value.Kind}(raw={value.RawScalar}, code={value.LabelOrCode})"),
        };
    }
}
