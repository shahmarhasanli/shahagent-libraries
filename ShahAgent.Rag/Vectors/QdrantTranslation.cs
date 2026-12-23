using Qdrant.Client.Grpc;

namespace ShahAgent.Rag;

/// <summary>Turns the library's filters and payload values into Qdrant's. Separate from the index so the result can be tested without a server.</summary>
public static class QdrantTranslation
{
    /// <summary>Returns null when there is nothing to filter.</summary>
    public static Filter? ToQdrant(VectorFilter? filter)
        => filter is null || filter.IsEmpty
            ? null
            : new Filter
            {
                Must = { filter.Must.Select(ToQdrant) },
                MustNot = { filter.MustNot.Select(ToQdrant) },
                Should = { filter.Should.Select(ToQdrant) },
            };

    private static Condition ToQdrant(VectorCondition condition) => condition switch
    {
        VectorCondition.Keyword keyword => Field(keyword.Key, new Match { Keyword = keyword.Value }),
        VectorCondition.Flag flag => Field(flag.Key, new Match { Boolean = flag.Value }),
        VectorCondition.AnyKeyword any => Field(any.Key, new Match { Keywords = new RepeatedStrings { Strings = { any.Values } } }),
        VectorCondition.Nested nested => new Condition { Filter = ToQdrant(nested.Filter)! },
        _ => throw new NotSupportedException($"Unknown vector condition {condition.GetType().Name}."),
    };

    private static Condition Field(string key, Match match) => new() { Field = new FieldCondition { Key = key, Match = match } };

    internal static Dictionary<string, Value> ToQdrant(IReadOnlyDictionary<string, object?> payload)
        => payload.ToDictionary(pair => pair.Key, pair => ToValue(pair.Key, pair.Value), StringComparer.Ordinal);

    private static Value ToValue(string key, object? value) => value switch
    {
        null => new Value { NullValue = NullValue.NullValue },
        string text => new Value { StringValue = text },
        Guid id => new Value { StringValue = VectorPayloadKeys.Format(id) },
        bool flag => new Value { BoolValue = flag },
        int number => new Value { IntegerValue = number },
        long number => new Value { IntegerValue = number },
        double number => new Value { DoubleValue = number },
        IEnumerable<string> list => new Value { ListValue = new ListValue { Values = { list.Select(item => new Value { StringValue = item }) } } },
        _ => throw new ArgumentException($"Payload field '{key}' has the unsupported type {value.GetType().Name}."),
    };
}
