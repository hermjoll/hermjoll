using System.Globalization;
using System.Text;
using Verdandi.Frontend.Lexer;
using Verdandi.Interpreter.Ir;

namespace Verdandi.Interpreter.Eval;

public sealed record RuntimeEffect(
    string EffectName,
    string OpName,
    IReadOnlyList<KeyValuePair<string, VerdandiValue>> Arguments,
    TextSpan Span)
{
    public static RuntimeEffect Overflow(string message, TextSpan span) =>
        new("Overflow", "Throw", [new KeyValuePair<string, VerdandiValue>("err", new StringValue(message))], span);

    public static RuntimeEffect DivByZero(string message, TextSpan span) =>
        new("DivByZero", "Throw", [new KeyValuePair<string, VerdandiValue>("err", new StringValue(message))], span);

    public static RuntimeEffect ContractViolation(string targetName, string message, TextSpan span) =>
        new(
            "ContractViolation",
            "Throw",
            [new KeyValuePair<string, VerdandiValue>("err", new StringValue($"{targetName}: {message}"))],
            span);

    public static RuntimeEffect Error(VerdandiValue payload, TextSpan span) =>
        new("Error", "Throw", [new KeyValuePair<string, VerdandiValue>("err", payload)], span);

    public string ToCanonicalString()
    {
        var sb = new StringBuilder();
        sb.Append(EffectName);
        sb.Append('.');
        sb.Append(OpName);
        sb.Append('(');
        for (var i = 0; i < Arguments.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(Arguments[i].Key);
            sb.Append('=');
            sb.Append(Arguments[i].Value.ToCanonicalString());
        }

        sb.Append(')');
        return sb.ToString();
    }

    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "{0} at {1}", ToCanonicalString(), Span);
}
