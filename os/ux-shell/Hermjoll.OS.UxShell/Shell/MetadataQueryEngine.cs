using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Hermjoll.OS.IdentityPayments.Identity;

namespace Hermjoll.OS.UxShell.Shell;

/// <summary>
/// Uniform searchable/sortable/filterable metadata item (SPEC-UX-PRINCIPLES Invariant U5).
/// </summary>
public sealed record MetadataItem(
    string Id,
    string Title,
    string Kind,
    PrincipalId OwningPersona,
    PrincipalId OwningDomain,
    ulong TimestampTicks,
    ImmutableArray<string> Tags,
    string BodyText = "",
    ImmutableDictionary<string, string>? Attributes = null)
{
    public ImmutableDictionary<string, string> EffectiveAttributes =>
        Attributes ?? ImmutableDictionary<string, string>.Empty;
}

/// <summary>
/// Sort specification for one column in a multi-column metadata sort.
/// </summary>
public readonly record struct MetadataSortColumn(string Field, bool Descending = false);

/// <summary>
/// BeOS-style metadata query supporting live full-text search, multi-column sorting,
/// and typed facet filters (domain, persona, kind prefix, tags, time range, custom attributes).
/// </summary>
public sealed record MetadataQuery(
    string? SearchText = null,
    PrincipalId? DomainFilter = null,
    PrincipalId? PersonaFilter = null,
    string? KindPrefixFilter = null,
    ImmutableArray<string> RequiredTags = default,
    ulong? TimeRangeStartTicks = null,
    ulong? TimeRangeEndTicks = null,
    ImmutableDictionary<string, string>? AttributeFilters = null,
    ImmutableArray<MetadataSortColumn> SortColumns = default)
{
    public static MetadataQuery All { get; } = new();
}

/// <summary>
/// Uniform metadata query view contract implemented by every list-bearing HermjollOS system object
/// (Journal, Directory, Multi-Item Clipboard, Contacts, System Status, System Log, Code Browser).
/// </summary>
public interface IMetadataQueryView
{
    IReadOnlyList<MetadataItem> QueryItems(MetadataQuery query);
}

/// <summary>
/// Deterministic, allocation-frugal BeOS-style metadata query engine.
/// Pre-resolves sort keys once and compares PrincipalIds directly on stack buffers (zero per-compare string allocations!).
/// </summary>
public static class MetadataQueryEngine
{
    private enum SortFieldKind : byte
    {
        CustomAttribute = 0,
        Title = 1,
        Kind = 2,
        Timestamp = 3,
        Persona = 4,
        Domain = 5,
    }

    private readonly record struct ResolvedSortColumn(SortFieldKind Kind, string RawField, bool Descending);

    public static IReadOnlyList<MetadataItem> Execute(IReadOnlyList<MetadataItem> source, MetadataQuery query)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(query);

        // Pre-size once to avoid asymmetric resize churn at larger scales.
        var result = new List<MetadataItem>(source.Count);
        var hasSearch = !string.IsNullOrWhiteSpace(query.SearchText);
        var search = hasSearch ? query.SearchText!.Trim() : string.Empty;
        var hasKind = !string.IsNullOrEmpty(query.KindPrefixFilter);
        var reqTags = query.RequiredTags.IsDefault ? [] : query.RequiredTags;

        for (var i = 0; i < source.Count; i++)
        {
            var item = source[i];

            if (query.DomainFilter is PrincipalId dom && item.OwningDomain != dom)
            {
                continue;
            }

            if (query.PersonaFilter is PrincipalId per && item.OwningPersona != per)
            {
                continue;
            }

            if (hasKind && !item.Kind.StartsWith(query.KindPrefixFilter!, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (query.TimeRangeStartTicks is ulong tStart && item.TimestampTicks < tStart)
            {
                continue;
            }

            if (query.TimeRangeEndTicks is ulong tEnd && item.TimestampTicks > tEnd)
            {
                continue;
            }

            if (!reqTags.IsEmpty && !ContainsAllTags(item.Tags, reqTags))
            {
                continue;
            }

            if (query.AttributeFilters is { Count: > 0 } && !MatchesAttributes(item.EffectiveAttributes, query.AttributeFilters))
            {
                continue;
            }

            if (hasSearch && !MatchesFullText(item, search))
            {
                continue;
            }

            result.Add(item);
        }

        if (!query.SortColumns.IsDefaultOrEmpty && result.Count > 1)
        {
            var rawCols = query.SortColumns;
            var col0 = ResolveSortColumn(rawCols[0]);
            if (rawCols.Length == 1)
            {
                CollectionsMarshal.AsSpan(result).Sort(new SingleColumnComparer(col0));
            }
            else if (rawCols.Length == 2)
            {
                CollectionsMarshal.AsSpan(result).Sort(new TwoColumnComparer(col0, ResolveSortColumn(rawCols[1])));
            }
            else
            {
                var resolved = new ResolvedSortColumn[rawCols.Length];
                resolved[0] = col0;
                for (var i = 1; i < rawCols.Length; i++)
                {
                    resolved[i] = ResolveSortColumn(rawCols[i]);
                }

                CollectionsMarshal.AsSpan(result).Sort(new MultiColumnComparer(resolved));
            }
        }

        return result;
    }

    private static ResolvedSortColumn ResolveSortColumn(MetadataSortColumn col)
    {
        var field = col.Field;
        SortFieldKind kind;
        if (string.Equals(field, "TITLE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(field, "SUBJECT", StringComparison.OrdinalIgnoreCase))
        {
            kind = SortFieldKind.Title;
        }
        else if (string.Equals(field, "KIND", StringComparison.OrdinalIgnoreCase))
        {
            kind = SortFieldKind.Kind;
        }
        else if (string.Equals(field, "TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(field, "DATE", StringComparison.OrdinalIgnoreCase))
        {
            kind = SortFieldKind.Timestamp;
        }
        else if (string.Equals(field, "PERSONA", StringComparison.OrdinalIgnoreCase))
        {
            kind = SortFieldKind.Persona;
        }
        else if (string.Equals(field, "DOMAIN", StringComparison.OrdinalIgnoreCase))
        {
            kind = SortFieldKind.Domain;
        }
        else
        {
            kind = SortFieldKind.CustomAttribute;
        }

        return new ResolvedSortColumn(kind, field, col.Descending);
    }

    private readonly struct SingleColumnComparer(ResolvedSortColumn col0) : IComparer<MetadataItem>
    {
        public int Compare(MetadataItem? a, MetadataItem? b)
        {
            var cmp = CompareSingleColumn(a!, b!, col0);
            return cmp != 0 ? cmp : string.CompareOrdinal(a!.Id, b!.Id);
        }
    }

    private readonly struct TwoColumnComparer(ResolvedSortColumn col0, ResolvedSortColumn col1) : IComparer<MetadataItem>
    {
        public int Compare(MetadataItem? a, MetadataItem? b)
        {
            var cmp = CompareSingleColumn(a!, b!, col0);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = CompareSingleColumn(a!, b!, col1);
            return cmp != 0 ? cmp : string.CompareOrdinal(a!.Id, b!.Id);
        }
    }

    private readonly struct MultiColumnComparer(ResolvedSortColumn[] cols) : IComparer<MetadataItem>
    {
        public int Compare(MetadataItem? a, MetadataItem? b)
        {
            for (var i = 0; i < cols.Length; i++)
            {
                var cmp = CompareSingleColumn(a!, b!, cols[i]);
                if (cmp != 0)
                {
                    return cmp;
                }
            }

            return string.CompareOrdinal(a!.Id, b!.Id);
        }
    }

    private static int CompareSingleColumn(MetadataItem a, MetadataItem b, ResolvedSortColumn col)
    {
        var cmp = col.Kind switch
        {
            SortFieldKind.Title => CompareOrdinalIgnoreCaseFast(a.Title, b.Title),
            SortFieldKind.Kind => CompareOrdinalIgnoreCaseFast(a.Kind, b.Kind),
            SortFieldKind.Timestamp => a.TimestampTicks.CompareTo(b.TimestampTicks),
            SortFieldKind.Persona => ComparePrincipals(a.OwningPersona, b.OwningPersona),
            SortFieldKind.Domain => ComparePrincipals(a.OwningDomain, b.OwningDomain),
            _ => CompareAttribute(a, b, col.RawField),
        };

        return col.Descending ? -cmp : cmp;
    }

    private static int CompareOrdinalIgnoreCaseFast(string a, string b)
    {
        if (ReferenceEquals(a, b))
        {
            return 0;
        }

        var sa = a.AsSpan();
        var sb = b.AsSpan();
        var len = Math.Min(sa.Length, sb.Length);
        var i = sa.CommonPrefixLength(sb);
        for (; i < len; i++)
        {
            var ca = sa[i];
            var cb = sb[i];
            if (ca == cb)
            {
                continue;
            }

            if ((ca | cb) > 0x7F)
            {
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            }

            if ((uint)(ca - 'a') <= ('z' - 'a'))
            {
                ca = (char)(ca - 32);
            }

            if ((uint)(cb - 'a') <= ('z' - 'a'))
            {
                cb = (char)(cb - 32);
            }

            if (ca != cb)
            {
                return ca - cb;
            }
        }

        return sa.Length - sb.Length;
    }

    private static bool ContainsAllTags(ImmutableArray<string> itemTags, ImmutableArray<string> required)
    {
        if (itemTags.IsDefaultOrEmpty)
        {
            return false;
        }

        for (var i = 0; i < required.Length; i++)
        {
            var found = false;
            var req = required[i];
            for (var j = 0; j < itemTags.Length; j++)
            {
                if (string.Equals(itemTags[j], req, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesAttributes(
        ImmutableDictionary<string, string> attrs,
        ImmutableDictionary<string, string> filters)
    {
        foreach (var kv in filters)
        {
            if (!attrs.TryGetValue(kv.Key, out var actual) ||
                !string.Equals(actual, kv.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesFullText(MetadataItem item, string needle)
    {
        if (item.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            item.BodyText.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            item.Kind.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!item.Tags.IsDefaultOrEmpty)
        {
            for (var i = 0; i < item.Tags.Length; i++)
            {
                if (item.Tags[i].Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        foreach (var kv in item.EffectiveAttributes)
        {
            if (kv.Value.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int ComparePrincipals(PrincipalId a, PrincipalId b)
    {
        Span<byte> ba = stackalloc byte[PrincipalId.ByteLength];
        Span<byte> bb = stackalloc byte[PrincipalId.ByteLength];
        a.WriteTo(ba);
        b.WriteTo(bb);
        return ba.SequenceCompareTo(bb);
    }

    private static int CompareAttribute(MetadataItem a, MetadataItem b, string field)
    {
        a.EffectiveAttributes.TryGetValue(field, out var va);
        b.EffectiveAttributes.TryGetValue(field, out var vb);
        return StringComparer.OrdinalIgnoreCase.Compare(va ?? string.Empty, vb ?? string.Empty);
    }
}
