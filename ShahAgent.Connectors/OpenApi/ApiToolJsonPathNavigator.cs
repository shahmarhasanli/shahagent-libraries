using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace ShahAgent.Connectors;

/// <summary>Picks a part of a JSON answer, so the model gets only what it needs.</summary>
public static class ApiToolJsonPathNavigator
{
    public static bool TryParse(string jsonPath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(jsonPath))
        {
            return true;
        }

        try
        {
            _ = JsonPathParser.Parse(jsonPath);
            return true;
        }
        catch (JsonPathException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static JsonNode? SelectNode(JsonNode? root, string jsonPath)
    {
        if (root is null || string.IsNullOrWhiteSpace(jsonPath))
        {
            return root;
        }

        var segments = JsonPathParser.Parse(jsonPath);
        if (segments.Count == 0)
        {
            return root;
        }

        var matches = EvaluateSegments([root], segments, 0);
        return NormalizeMatches(matches);
    }

    private static List<JsonNode?> EvaluateSegments(
        IReadOnlyList<JsonNode?> nodes,
        IReadOnlyList<JsonPathSegment> segments,
        int segmentIndex)
    {
        if (segmentIndex >= segments.Count)
        {
            return nodes.Where(node => node is not null).ToList()!;
        }

        var segment = segments[segmentIndex];
        var nextMatches = new List<JsonNode?>();

        foreach (var node in nodes)
        {
            if (node is null)
            {
                continue;
            }

            switch (segment)
            {
                case PropertySegment property:
                    nextMatches.AddRange(SelectProperty(node, property.Name));
                    break;
                case IndexSegment index:
                    nextMatches.AddRange(SelectIndex(node, index.Index));
                    break;
                case WildcardSegment:
                    nextMatches.AddRange(SelectWildcard(node));
                    break;
                case FilterSegment filter:
                    nextMatches.AddRange(SelectFilter(node, filter.Expression));
                    break;
                default:
                    break;
            }
        }

        return EvaluateSegments(nextMatches, segments, segmentIndex + 1);
    }

    private static IEnumerable<JsonNode?> SelectProperty(JsonNode node, string name)
    {
        if (node is JsonObject obj && obj.TryGetPropertyValue(name, out var value))
        {
            yield return value;
        }
    }

    private static IEnumerable<JsonNode?> SelectIndex(JsonNode node, int index)
    {
        if (node is not JsonArray array || array.Count == 0)
        {
            yield break;
        }

        var resolvedIndex = index < 0 ? array.Count + index : index;
        if (resolvedIndex >= 0 && resolvedIndex < array.Count)
        {
            yield return array[resolvedIndex];
        }
    }

    private static IEnumerable<JsonNode?> SelectWildcard(JsonNode node)
    {
        if (node is JsonArray array)
        {
            foreach (var child in array)
            {
                yield return child;
            }
        }
        else if (node is JsonObject obj)
        {
            foreach (var property in obj)
            {
                yield return property.Value;
            }
        }
    }

    private static IEnumerable<JsonNode?> SelectFilter(JsonNode node, JsonPathFilterExpression expression)
    {
        if (node is not JsonArray array)
        {
            yield break;
        }

        foreach (var child in array)
        {
            if (child is not null && expression.Matches(child))
            {
                yield return child;
            }
        }
    }

    private static JsonNode? NormalizeMatches(IReadOnlyList<JsonNode?> matches)
    {
        var materialized = matches.Where(node => node is not null).ToList();
        return materialized.Count switch
        {
            0 => null,
            1 => materialized[0],
            _ => new JsonArray(materialized.Select(node => node?.DeepClone()).ToArray()),
        };
    }

    private abstract record JsonPathSegment;

    private sealed record PropertySegment(string Name) : JsonPathSegment;

    private sealed record IndexSegment(int Index) : JsonPathSegment;

    private sealed record WildcardSegment : JsonPathSegment;

    private sealed record FilterSegment(JsonPathFilterExpression Expression) : JsonPathSegment;

    private sealed class JsonPathFilterExpression
    {
        public required string PropertyName { get; init; }

        public required JsonPathFilterOperator Operator { get; init; }

        public JsonNode? ExpectedValue { get; init; }

        public bool Matches(JsonNode current)
        {
            if (!TryGetProperty(current, PropertyName, out var actual))
            {
                return Operator is JsonPathFilterOperator.NotEquals or JsonPathFilterOperator.NotExists;
            }

            return Operator switch
            {
                JsonPathFilterOperator.Exists => IsTruthy(actual),
                JsonPathFilterOperator.NotExists => false,
                JsonPathFilterOperator.Equals => CompareNodes(actual, ExpectedValue) == 0,
                JsonPathFilterOperator.NotEquals => CompareNodes(actual, ExpectedValue) != 0,
                JsonPathFilterOperator.LessThan => CompareNodes(actual, ExpectedValue) < 0,
                JsonPathFilterOperator.LessThanOrEqual => CompareNodes(actual, ExpectedValue) <= 0,
                JsonPathFilterOperator.GreaterThan => CompareNodes(actual, ExpectedValue) > 0,
                JsonPathFilterOperator.GreaterThanOrEqual => CompareNodes(actual, ExpectedValue) >= 0,
                _ => false,
            };
        }

        private static bool TryGetProperty(JsonNode current, string propertyName, out JsonNode? value)
        {
            value = null;
            return current is JsonObject obj && obj.TryGetPropertyValue(propertyName, out value);
        }

        private static bool IsTruthy(JsonNode? node)
        {
            if (node is null)
            {
                return false;
            }

            return node switch
            {
                JsonValue value => value.TryGetValue<bool>(out var boolValue)
                    ? boolValue
                    : !string.IsNullOrWhiteSpace(value.ToString()),
                JsonArray array => array.Count > 0,
                JsonObject obj => obj.Count > 0,
                _ => true,
            };
        }

        private static int CompareNodes(JsonNode? left, JsonNode? right)
        {
            if (left is null && right is null)
            {
                return 0;
            }

            if (left is null)
            {
                return -1;
            }

            if (right is null)
            {
                return 1;
            }

            if (TryGetDecimal(left, out var leftNumber) && TryGetDecimal(right, out var rightNumber))
            {
                return leftNumber.CompareTo(rightNumber);
            }

            return string.Compare(
                FormatNode(left),
                FormatNode(right),
                StringComparison.Ordinal);
        }

        private static bool TryGetDecimal(JsonNode node, out decimal value)
        {
            if (node is JsonValue jsonValue)
            {
                if (jsonValue.TryGetValue<decimal>(out value))
                {
                    return true;
                }

                if (jsonValue.TryGetValue<double>(out var doubleValue))
                {
                    value = Convert.ToDecimal(doubleValue);
                    return true;
                }

                if (jsonValue.TryGetValue<long>(out var longValue))
                {
                    value = longValue;
                    return true;
                }
            }

            value = default;
            return false;
        }

        private static string FormatNode(JsonNode node)
            => node is JsonValue value ? value.ToString() ?? string.Empty : node.ToJsonString();
    }

    private enum JsonPathFilterOperator
    {
        Exists,
        NotExists,
        Equals,
        NotEquals,
        LessThan,
        LessThanOrEqual,
        GreaterThan,
        GreaterThanOrEqual,
    }

    private sealed class JsonPathParser
    {
        private readonly string _path;
        private int _position;

        private JsonPathParser(string path)
        {
            _path = path.Trim();
            _position = 0;
        }

        public static List<JsonPathSegment> Parse(string jsonPath)
        {
            var parser = new JsonPathParser(jsonPath);
            parser.SkipRootPrefix();
            var segments = new List<JsonPathSegment>();

            while (!parser.IsEnd)
            {
                parser.SkipOptionalDot();
                if (parser.IsEnd)
                {
                    break;
                }

                if (parser.Peek() == '[')
                {
                    segments.Add(parser.ReadBracketSegment());
                    continue;
                }

                segments.Add(new PropertySegment(parser.ReadPropertyName()));
            }

            return segments;
        }

        private void SkipRootPrefix()
        {
            if (!_path.StartsWith("$", StringComparison.Ordinal))
            {
                return;
            }

            _position = 1;
            SkipOptionalDot();
        }

        private JsonPathSegment ReadBracketSegment()
        {
            Expect('[');
            if (TryConsume('*'))
            {
                Expect(']');
                return new WildcardSegment();
            }

            if (TryConsume('?'))
            {
                Expect('(');
                var expression = ReadFilterExpression();
                Expect(')');
                Expect(']');
                return new FilterSegment(expression);
            }

            if (Peek() is '\'' or '"')
            {
                var propertyName = ReadQuotedString();
                Expect(']');
                return new PropertySegment(propertyName);
            }

            var indexText = ReadUntil(']');
            Expect(']');
            if (!int.TryParse(indexText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                throw new JsonPathException($"Invalid array index '{indexText}'.");
            }

            return new IndexSegment(index);
        }

        private JsonPathFilterExpression ReadFilterExpression()
        {
            SkipWhitespace();
            Expect('@');
            SkipWhitespace();
            Expect('.');
            SkipWhitespace();
            var propertyName = ReadFilterPropertyName();
            SkipWhitespace();

            if (IsEnd || Peek() == ')')
            {
                return new JsonPathFilterExpression
                {
                    PropertyName = propertyName,
                    Operator = JsonPathFilterOperator.Exists,
                };
            }

            var operatorText = ReadFilterOperator();
            SkipWhitespace();
            var expectedValue = ReadFilterValue();
            SkipWhitespace();

            return new JsonPathFilterExpression
            {
                PropertyName = propertyName,
                Operator = ParseFilterOperator(operatorText),
                ExpectedValue = expectedValue,
            };
        }

        private string ReadFilterPropertyName()
        {
            if (Peek() is '\'' or '"')
            {
                return ReadQuotedString();
            }

            return ReadIdentifier();
        }

        private static JsonPathFilterOperator ParseFilterOperator(string operatorText)
            => operatorText switch
            {
                "==" => JsonPathFilterOperator.Equals,
                "!=" => JsonPathFilterOperator.NotEquals,
                "<=" => JsonPathFilterOperator.LessThanOrEqual,
                ">=" => JsonPathFilterOperator.GreaterThanOrEqual,
                "<" => JsonPathFilterOperator.LessThan,
                ">" => JsonPathFilterOperator.GreaterThan,
                _ => throw new JsonPathException($"Unsupported filter operator '{operatorText}'."),
            };

        private string ReadFilterOperator()
        {
            if (TryConsume("==") || TryConsume("!=") || TryConsume("<=") || TryConsume(">="))
            {
                return _path.Substring(_position - 2, 2);
            }

            if (TryConsume('<') || TryConsume('>'))
            {
                return _path[_position - 1].ToString();
            }

            throw new JsonPathException("Filter expression requires a comparison operator.");
        }

        private JsonNode? ReadFilterValue()
        {
            if (TryConsume("true"))
            {
                return true;
            }

            if (TryConsume("false"))
            {
                return false;
            }

            if (TryConsume("null"))
            {
                return null;
            }

            if (Peek() is '\'' or '"')
            {
                return JsonValue.Create(ReadQuotedString());
            }

            var numberText = ReadNumber();
            if (decimal.TryParse(numberText, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
            {
                return JsonValue.Create(number);
            }

            throw new JsonPathException($"Invalid filter value '{numberText}'.");
        }

        private string ReadPropertyName()
        {
            if (Peek() is '\'' or '"')
            {
                return ReadQuotedString();
            }

            return ReadIdentifier();
        }

        private string ReadIdentifier()
        {
            var start = _position;
            while (!IsEnd && (char.IsLetterOrDigit(_path[_position]) || _path[_position] is '_' or '-'))
            {
                _position++;
            }

            var identifier = _path[start.._position];
            if (string.IsNullOrWhiteSpace(identifier))
            {
                throw new JsonPathException("Expected a property name.");
            }

            return identifier;
        }

        private string ReadQuotedString()
        {
            var quote = Peek();
            if (quote is not '\'' and not '"')
            {
                throw new JsonPathException("Expected a quoted string.");
            }

            _position++;
            var builder = new StringBuilder();
            while (!IsEnd)
            {
                var current = _path[_position++];
                if (current == '\\' && !IsEnd)
                {
                    builder.Append(_path[_position++]);
                    continue;
                }

                if (current == quote)
                {
                    return builder.ToString();
                }

                builder.Append(current);
            }

            throw new JsonPathException("Unterminated quoted string in JSON path.");
        }

        private string ReadNumber()
        {
            var start = _position;
            if (Peek() is '-')
            {
                _position++;
            }

            while (!IsEnd && (char.IsDigit(_path[_position]) || _path[_position] == '.'))
            {
                _position++;
            }

            var number = _path[start.._position];
            if (string.IsNullOrWhiteSpace(number) || number is "-")
            {
                throw new JsonPathException("Expected a numeric filter value.");
            }

            return number;
        }

        private string ReadUntil(char terminator)
        {
            var start = _position;
            while (!IsEnd && _path[_position] != terminator)
            {
                _position++;
            }

            return _path[start.._position];
        }

        private void SkipOptionalDot()
        {
            if (Peek() == '.')
            {
                _position++;
            }
        }

        private void SkipWhitespace()
        {
            while (!IsEnd && char.IsWhiteSpace(_path[_position]))
            {
                _position++;
            }
        }

        private char Peek() => IsEnd ? '\0' : _path[_position];

        private bool IsEnd => _position >= _path.Length;

        private bool TryConsume(char value)
        {
            if (IsEnd || _path[_position] != value)
            {
                return false;
            }

            _position++;
            return true;
        }

        private bool TryConsume(string value)
        {
            if (!_path.AsSpan(_position).StartsWith(value, StringComparison.Ordinal))
            {
                return false;
            }

            _position += value.Length;
            return true;
        }

        private void Expect(char value)
        {
            if (!TryConsume(value))
            {
                throw new JsonPathException($"Expected '{value}' in JSON path.");
            }
        }
    }

    private sealed class JsonPathException(string message) : Exception(message);
}
