# ShahAgent.Connectors

Turns what a company already has into tools for an AI agent: an API with an OpenAPI file, or an MCP server. The tools are
`AIFunction`s of Microsoft.Extensions.AI that work with the rules, approvals and tracing of `ShahAgent.Agents`.

A complete app is in [`samples/ConnectorSample`](https://github.com/shahmarhasanli/shahagent-libraries/tree/main/samples/ConnectorSample).

## An API

```csharp
var shop = OpenApiConnector.Load(await File.ReadAllTextAsync("shop-openapi.yaml"), new ApiConnection   // one for the whole app
{
    BaseUrl = "https://api.shop.example/v1",
    Credential = _ => new(ApiCredential.Bearer(secrets.ShopKey)),
});

var tools = shop.Tools("getOrder", "refundOrder").WithGuards(pipeline, context: customer);   // for each run
```

- **Nothing is offered unless you name it**, by its `operationId`. `shop.Spec.Operations` lists all of them, and `shop.Spec.Warnings`
  says which parts of the file could not be used.
- `GET` and `HEAD` count as reading. Everything else counts as a change, so rules and approvals see it as one.
- Set `BaseUrl` when the file comes from someone else: the credential is sent to that address.
- `shop.Tool("listOrders", answerPath: "$.items[*].id", description: "...")` shortens a long answer and gives the model better words.

## An MCP server

```csharp
await using var post = await McpConnector.ConnectAsync("https://mcp.post.example/mcp", new McpConnection   // one for the whole app
{
    Credential = _ => new(ApiCredential.Bearer(secrets.PostKey)),
});

var offer = post.AcceptedTools(acceptedTools);            // for each run
var tools = offer.Tools.WithGuards(pipeline, context: customer);
```

The server can change its tools at any time, and a tool's description talks to your model. So check each tool once and store what
you checked, for example in a settings file:

```csharp
foreach (var tool in post.Available)
{
    Console.WriteLine($"{tool.Name} {tool.Fingerprint}\n{tool.Description}\n{tool.InputSchema}");
}

McpAcceptedTool[] acceptedTools = [new("delivery.eta", "sha256:...", IsReadOnly: true)];
```

- A tool whose description or arguments changed since then is in `offer.HeldBack` and not offered. Check it again, then store its new
  fingerprint.
- **Every tool counts as a change unless you set `IsReadOnly`.** The server's own `ReadOnlyHint` is only a claim.
- Call `RefreshAsync` now and then, for example once an hour, and when `ToolsChanged` is true.
- Calls take turns with a few sessions (`MaxSessions`), and a server may remember things per session. When people sign in to the
  server themselves, give each of them a connector of their own.
- For a server you run yourself, `post.Tools("delivery.eta")` skips the fingerprint.

## Signing in with OAuth

`OAuthTokenProvider` gives out access tokens and gets a new one before the old one ends. You write the storage:

```csharp
sealed class TokenStore(...) : IOAuthTokenStore
{
    public Task<OAuthConnection?> LoadAsync(string connectionId, CancellationToken cancellationToken) ...
    public Task SaveAsync(string connectionId, OAuthTokens tokens, CancellationToken cancellationToken) ...
}

var tokens = new OAuthTokenProvider(new TokenStore(...));   // one for the whole app
var connection = new ApiConnection { Credential = ct => tokens.GetCredentialAsync("shop", ct) };
```

- **Encrypt the tokens and the client secret.** Whoever has them can act as the person who signed in.
- It handles refresh tokens (`authorizationCode`) and apps that sign in as themselves (`clientCredentials`). The client id and secret are
  sent as form fields.
- **Only one refresh runs at a time for each connection**, and everyone who waits gets its result. Many sign-in servers replace the
  refresh token each time and end the sign-in when an old one is used again. If you create a provider for each request, give all of
  them the same `OAuthRefreshLocks`. Two servers of your app can still refresh at the same moment.
- A refresh that was sent is finished and saved even when the caller cancels, because its answer may hold the only token that works.
- When nobody is signed in or the refresh is refused, the model is told that nothing was sent. Your own code gets an
  `OAuthTokenException`; ask the person to sign in again.

The first sign-in is a page of your app: send the browser to the authorization address with PKCE, exchange the code, and store
the tokens. An MCP server can tell you where:

```csharp
var discovery = new McpOAuthDiscovery(identity: new McpClientIdentity("My shop"));
var signIn = await discovery.DiscoverAsync(new Uri("https://mcp.post.example/mcp"));       // null: it does not say
var client = await discovery.RegisterAsync(signIn!, "https://app.example/oauth/callback");  // null: create a client by hand
```

Store `signIn.Resource` in `OAuthConnection.Resource` and send it as `resource` when signing in. Check `state` on the way back.

## Answers are text from outside

Anyone who can write into the other system can write to your model: a customer's note in an order, or a server's `Instructions`. Mark
such text with `UntrustedPromptContent`, and rely on rules and approvals, not on the marking:

```csharp
sealed class TextFromOutside(AIFunction tool, string source) : DelegatingAIFunction(tool)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        => UntrustedPromptContent.Wrap(source, (await base.InvokeCoreAsync(arguments, cancellationToken))?.ToString());
}
```

Wrap the tools first and guard them after: `offer.Tools.Select(tool => new TextFromOutside(tool, "delivery server")).WithGuards(...)`.
Add `UntrustedPromptContent.Rule` to the system prompt. Don't wrap a tool that runs an approved call: the approval must be able to read
from the result whether the tool failed.

## What the library takes care of

- **Credentials** are read for each call and never reach the model, a tool id or a trace. A key in the query (`ApiCredential.Query`)
  can end up in the logs of the other side, so prefer a header.
- **Addresses:** only https to public addresses, checked again on the connection itself. Another host never gets the credential
  through a redirect. A path value such as `..` is refused, so the model can't reach another endpoint.
- **Errors** tell the model what it may do. When it isn't known whether a change was made, for example after a timeout, the model is
  told not to repeat it. Only a read is ever sent again automatically.
- **Limits:** 30 seconds per call (`Timeout`). The answer of an API is cut at 256 KB (`MaxResponseBytes`). From an MCP server at most
  10 MB are read, and the model gets at most 256 K characters. `UseLegacySse`, for older MCP servers, has no limit on what is read.

## Systems inside your own network

Name them in code. Then they may have a private address and use http:

```csharp
new ApiConnection { InternalHosts = ["erp.company.local"] }
```

**Never fill `InternalHosts` from user input.** Someone could then reach your internal systems through the agent.

## Your app is responsible for

- **Whose data it is.** The connection usually has one key for all customers, so the other system does not know who is asking. Add a
  rule (`IToolGuard`) that checks each call against the signed-in customer.
- **Storing credentials encrypted.** The library never stores them.
- **The sign-in page for OAuth** and its callback.

## Also included

- `SafeHttpClient`: an `HttpClient` with the same address checks, for any URL you don't fully control. `CreateHandler` and
  `OutboundHttpHandler` do the same for `IHttpClientFactory`.
- `McpConnectionPool`: keeps MCP sessions apart by a key you choose, for apps that connect to servers their customers add.
- `OpenApiSpec.Parse` and `ApiToolCaller`: the parts below `OpenApiConnector`, for apps that store imported tools themselves.
