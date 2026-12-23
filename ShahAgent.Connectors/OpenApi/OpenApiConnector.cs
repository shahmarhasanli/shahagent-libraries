using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.AI;

using ShahAgent.Agents;

namespace ShahAgent.Connectors;

/// <summary>
/// Turns an API with an OpenAPI 3 file into tools for an agent. Create it once per API and keep it; the tools can be used for
/// many runs at the same time.
/// </summary>
public sealed class OpenApiConnector
{
    private static readonly HttpClient PublicClient = NewClient(OutboundUrlPolicy.PublicOnly);

    private readonly ApiConnection _connection;
    private readonly HttpClient _client;

    private OpenApiConnector(OpenApiSpec spec, ApiConnection connection, HttpClient client)
    {
        Spec = spec;
        _connection = connection;
        _client = client;
    }

    /// <summary>All operations, and warnings about parts of the file that could not be used.</summary>
    public OpenApiSpec Spec { get; }

    /// <param name="specText">The OpenAPI file, as JSON or YAML.</param>
    /// <param name="client">
    /// Leave it out. The default connects only to where <paramref name="connection"/> allows; your own client is used as it is,
    /// for example in tests.
    /// </param>
    /// <exception cref="ConnectorException">The file, or the address of the API, is not usable.</exception>
    public static OpenApiConnector Load(string specText, ApiConnection connection, HttpClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var spec = OpenApiSpec.Parse(specText, connection.BaseUrl);
        if (!Uri.TryCreate(spec.BaseUrl, UriKind.Absolute, out var baseUrl))
        {
            throw new ConnectorException("baseUrl", "The specification has no complete server address. Set ApiConnection.BaseUrl.");
        }

        var policy = new OutboundUrlPolicy(connection.InternalHosts);
        policy.CheckUrl(baseUrl);

        return new OpenApiConnector(
            spec,
            connection with { BaseUrl = spec.BaseUrl },
            client ?? (connection.InternalHosts.Count == 0 ? PublicClient : NewClient(policy)));
    }

    /// <summary>
    /// The named operations as tools. Nothing is offered unless you name it: an API often has operations an agent must never
    /// call. Add <c>WithGuards</c> before you give them to a model.
    /// </summary>
    /// <exception cref="ConnectorException">The specification has no operation with this id.</exception>
    public IReadOnlyList<AIFunction> Tools(params IEnumerable<string> operationIds)
        => operationIds.Select(operationId => Tool(operationId)).ToList();

    /// <inheritdoc cref="Tools"/>
    /// <param name="answerPath">Only this part of the answer goes to the model, for example <c>$.items[*].name</c>.</param>
    /// <param name="description">Better words for the model than the ones in the file.</param>
    public AIFunction Tool(string operationId, string? answerPath = null, string? description = null)
    {
        var operation = Spec.Operations.FirstOrDefault(item => string.Equals(item.OperationId, operationId, StringComparison.Ordinal))
            ?? throw new ConnectorException("operationId", $"The specification has no operation '{operationId}'.");
        if (!ApiToolJsonPathNavigator.TryParse(answerPath ?? string.Empty, out var error))
        {
            throw new ConnectorException("answerPath", error ?? "The path is not valid.");
        }

        return new ApiToolFunction(_client, _connection, operation, answerPath, description);
    }

    // The timeout is set per call, because connections with different ones share a client.
    private static HttpClient NewClient(OutboundUrlPolicy policy)
    {
        var client = SafeHttpClient.Create(policy);
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    private sealed class ApiToolFunction(
        HttpClient client,
        ApiConnection connection,
        ApiToolOperation operation,
        string? answerPath,
        string? description) : AIFunction
    {
        private readonly bool _isWrite = IsWrite(operation);

        public override string Name => operation.ToolName;

        public override string Description { get; } = string.IsNullOrWhiteSpace(description) ? operation.Description : description.Trim();

        public override JsonElement JsonSchema { get; } = BuildSchema(operation);

        // The id says what the call really does, so an approval never fits the same name on another API or path.
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } = ToolMetadata.Create(
            $"{operation.HttpMethod} {connection.BaseUrl}{operation.PathTemplate}",
            IsWrite(operation),
            connection.Group);

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            // Without this, a refund with a misspelled "amount" would be sent without an amount.
            if (arguments.Keys.FirstOrDefault(name => operation.Parameters.All(parameter => parameter.Name != name)) is { } unknown)
            {
                return AiToolError.Serialize(AiToolErrorCategory.Validation, $"There is no parameter '{unknown}'. Nothing was sent.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(connection.Timeout);
            try
            {
                var response = await ApiToolCaller.SendAsync(
                    client,
                    connection,
                    operation,
                    arguments.ToDictionary(argument => argument.Key, argument => ToText(argument.Value)),
                    cancellationToken: timeout.Token);
                return response.IsSuccess
                    ? JsonSerializer.Serialize(
                        new { status = response.StatusCode, truncated = response.Truncated, body = response.ReadBody(answerPath) },
                        AiToolError.JsonOptions)
                    : DescribeFailure(response);
            }
            catch (ConnectorException ex) when (operation.Parameters.Any(parameter => parameter.Name == ex.Field) || ex.Field == "path")
            {
                return AiToolError.Serialize(AiToolErrorCategory.Validation, $"{ex.Message} Nothing was sent.");
            }
            catch (ConnectorException)
            {
                return AiToolError.Serialize(AiToolErrorCategory.Permission, "The address of this API can't be used. Nothing was sent.");
            }
            catch (OAuthTokenException ex)
            {
                return ToolFailure.NotSignedIn(ex);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ToolFailure.NoAnswer("The API did not answer in time.", _isWrite);
            }
            catch (HttpRequestException)
            {
                return ToolFailure.NoAnswer("The API could not be reached or its answer broke off.", _isWrite);
            }
        }

        private static bool IsWrite(ApiToolOperation operation) => operation.HttpMethod is not ("GET" or "HEAD");

        private string DescribeFailure(ApiToolResponse response)
            => ToolFailure.FromStatus(
                "The API",
                response.StatusCode,
                _isWrite,
                new Dictionary<string, object?> { ["status"] = response.StatusCode, ["body"] = response.ReadBody() });

        private static string? ToText(object? value) => value switch
        {
            null => null,
            string or JsonElement or JsonNode => value.ToString(),
            IFormattable number and not (DateTime or DateTimeOffset) => number.ToString(null, CultureInfo.InvariantCulture),
            bool flag => flag ? "true" : "false",
            _ => JsonSerializer.SerializeToElement(value, AiToolError.JsonOptions).ToString(),
        };

        private static JsonElement BuildSchema(ApiToolOperation operation)
        {
            var properties = new JsonObject();
            foreach (var parameter in operation.Parameters)
            {
                var text = parameter.DescribeForModel();
                properties[parameter.Name] = AiToolArgumentSchema.Parse(parameter.Schema, text) is { } schema
                    ? JsonObject.Create(schema)
                    : new JsonObject { ["type"] = "string", ["description"] = text };
            }

            var required = operation.Parameters
                .Where(parameter => parameter.IsRequired && string.IsNullOrWhiteSpace(parameter.DefaultValue))
                .Select(parameter => (JsonNode?)parameter.Name)
                .ToArray();
            return JsonSerializer.SerializeToElement(new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required),
            });
        }
    }
}
