namespace ShahAgent.Rag;

/// <summary>
/// Which points a search or a write may touch. A point matches when every <see cref="Must"/> condition holds, no
/// <see cref="MustNot"/> condition holds, and at least one <see cref="Should"/> condition holds (when there are any).
/// </summary>
/// <remarks>
/// A point without a payload field never matches a condition on it. Write rules about newer fields as
/// <see cref="MustNot"/> so points stored before the field existed keep matching.
/// </remarks>
public sealed record VectorFilter
{
    public IReadOnlyList<VectorCondition> Must { get; init; } = [];

    public IReadOnlyList<VectorCondition> MustNot { get; init; } = [];

    public IReadOnlyList<VectorCondition> Should { get; init; } = [];

    public bool IsEmpty => Must.Count == 0 && MustNot.Count == 0 && Should.Count == 0;

    public static VectorFilter Where(params VectorCondition[] must) => new() { Must = must };
}

/// <summary>One condition on a payload field. For a list field it holds when any item of the list matches. The nested types are for <see cref="IVectorIndex"/> implementations; create conditions with the methods.</summary>
public abstract record VectorCondition
{
    private VectorCondition()
    {
    }

    public static VectorCondition IsEqual(string key, string value) => new Keyword(key, value);

    public static VectorCondition IsEqual(string key, bool value) => new Flag(key, value);

    public static VectorCondition IsDocument(Guid documentId) => new Keyword(VectorPayloadKeys.DocumentId, VectorPayloadKeys.Format(documentId));

    /// <summary>The field holds one of <paramref name="values"/>, which must not be empty.</summary>
    public static VectorCondition IsAnyOf(string key, IEnumerable<string> values)
    {
        var list = values.ToList();
        return list.Count == 0
            ? throw new ArgumentException($"The condition on '{key}' needs at least one value.", nameof(values))
            : new AnyKeyword(key, list);
    }

    /// <summary>A nested filter, for example "public OR owned by this user" inside a list of conditions that must all hold.</summary>
    public static VectorCondition Group(VectorFilter filter)
        => filter.IsEmpty ? throw new ArgumentException("A nested filter needs at least one condition.", nameof(filter)) : new Nested(filter);

    public sealed record Keyword(string Key, string Value) : VectorCondition;

    public sealed record Flag(string Key, bool Value) : VectorCondition;

    public sealed record AnyKeyword(string Key, IReadOnlyList<string> Values) : VectorCondition;

    public sealed record Nested(VectorFilter Filter) : VectorCondition;
}
