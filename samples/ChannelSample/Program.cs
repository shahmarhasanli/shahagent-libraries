using System.ClientModel;
using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.AI;

using OpenAI;

using ShahAgent.Channels;

// dotnet run -- [--offline]
Console.OutputEncoding = Encoding.UTF8;
var offline = args.Contains("--offline");
var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 4 * 1024 * 1024); // Meta sends up to 3 MB.

// 1. The channels. Each one works on its own, so you can start with one.
var platforms = new RecordedPlatforms();
TelegramChannel? telegram;
WhatsAppChannel? whatsApp;
MessengerChannel? messenger;
InstagramChannel? instagram;
try
{
    telegram = offline ? platforms.Telegram : CreateTelegram();
    whatsApp = offline ? platforms.WhatsApp : CreateWhatsApp();
    messenger = offline ? platforms.Messenger : CreateMessenger();
    instagram = offline ? platforms.Instagram : CreateInstagram();
}
catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message); // A setting is missing or can't be right.
    return 1;
}

var channels = new IChannel?[] { telegram, whatsApp, messenger, instagram }.OfType<IChannel>().ToList();
if (channels.Count == 0)
{
    Console.Error.WriteLine("Set the keys of at least one platform (see README.md), or add --offline to play recorded messages.");
    return 1;
}

foreach (var channel in channels)
{
    builder.Services.AddSingleton(channel);
}

// 2. The assistant, and the worker that answers in the background.
builder.Services.AddSingleton(new Shop(offline ? null : Setting("MY_PHONE")));
builder.Services.AddSingleton(offline ? new ScriptedChatClient() : CreateModel());
builder.Services.AddSingleton<Assistant>();
builder.Services.AddSingleton<CustomerService>();
builder.Services.AddSingleton<Inbox>();
builder.Services.AddHostedService(services => services.GetRequiredService<Inbox>());

// 3. The addresses the platforms call.
var app = builder.Build();
if (telegram is not null)
{
    app.MapPost("/telegram", (HttpRequest request, Inbox inbox) => ReceiveAsync(telegram, TelegramChannel.ProofHeader, request, inbox));
}

if (whatsApp is not null)
{
    MapMeta("/whatsapp", whatsApp, WhatsAppChannel.ProofHeader, whatsApp.AnswerVerification);
}

if (messenger is not null)
{
    MapMeta("/messenger", messenger, MessengerChannel.ProofHeader, messenger.AnswerVerification);
}

if (instagram is not null)
{
    MapMeta("/instagram", instagram, InstagramChannel.ProofHeader, instagram.AnswerVerification);
}

if (offline)
{
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    await platforms.PlayAsync(new Uri(app.Urls.First()), app.Services.GetRequiredService<Inbox>());
    await app.StopAsync();
    return 0;
}

await app.StartAsync();
if (telegram is not null)
{
    // Tells Telegram where to send messages, together with the secret of this start.
    await telegram.SetWebhookAsync(new Uri(new Uri(Setting("PUBLIC_URL")!), "/telegram"));
    Console.WriteLine("Telegram is connected. Write to your bot.");
}

foreach (var channel in channels.Where(channel => channel is not TelegramChannel))
{
    Console.WriteLine($"{channel.Name} is ready. In the Meta app, set the callback URL to <your public address>/{channel.Name} and subscribe to \"messages\".");
}

Console.WriteLine($"Listening on {string.Join(", ", app.Urls)}. Press Ctrl+C to stop.");
await app.WaitForShutdownAsync();
return 0;

// Meta's platforms also check the address once with GET before they use it.
void MapMeta(string path, IChannel channel, string proofHeader, Func<string?, string?, string?, string?> answerVerification)
{
    app.MapPost(path, (HttpRequest request, Inbox inbox) => ReceiveAsync(channel, proofHeader, request, inbox));
    app.MapGet(path, (HttpRequest request) =>
        answerVerification(request.Query["hub.mode"], request.Query["hub.verify_token"], request.Query["hub.challenge"]) is { } answer
            ? Results.Text(answer)
            : Results.StatusCode(StatusCodes.Status403Forbidden));
}

// The same for every platform: check the proof, remember the events, answer at once.
static async Task<IResult> ReceiveAsync(IChannel channel, string proofHeader, HttpRequest request, Inbox inbox)
{
    using var body = new MemoryStream();
    await request.Body.CopyToAsync(body, request.HttpContext.RequestAborted);
    try
    {
        inbox.Add(channel.Receive(body.ToArray(), request.Headers[proofHeader]));
        return Results.Ok();
    }
    catch (ChannelException ex)
    {
        return Results.StatusCode(ex.Failure == ChannelFailure.NotFromPlatform
            ? StatusCodes.Status401Unauthorized
            : StatusCodes.Status400BadRequest);
    }
}

static TelegramChannel? CreateTelegram()
{
    if (Setting("TELEGRAM_BOT_TOKEN") is not { } token)
    {
        return null;
    }

    _ = Required("PUBLIC_URL");

    // A new secret on each start is fine here, because the start also registers it. With several servers, keep one in your settings.
    return new(new TelegramOptions { BotToken = token, WebhookSecret = RandomNumberGenerator.GetHexString(64) });
}

static WhatsAppChannel? CreateWhatsApp()
{
    if (Setting("WHATSAPP_PHONE_NUMBER_ID") is not { } id)
    {
        return null;
    }

    var token = Required("WHATSAPP_ACCESS_TOKEN");
    return new(new WhatsAppOptions
    {
        PhoneNumberId = id,
        AccessToken = _ => new(token),
        AppSecret = Required("META_APP_SECRET"),
        VerifyToken = Required("META_VERIFY_TOKEN"),
        MenuTitle = "Choose",
    });
}

static MessengerChannel? CreateMessenger()
{
    if (Setting("MESSENGER_PAGE_ID") is not { } id)
    {
        return null;
    }

    var token = Required("MESSENGER_ACCESS_TOKEN");
    return new(new MessengerOptions
    {
        PageId = id,
        AccessToken = _ => new(token),
        AppSecret = Required("META_APP_SECRET"),
        VerifyToken = Required("META_VERIFY_TOKEN"),
    });
}

static InstagramChannel? CreateInstagram()
{
    if (Setting("INSTAGRAM_USER_ID") is not { } id)
    {
        return null;
    }

    var token = Required("INSTAGRAM_ACCESS_TOKEN");
    return new(new InstagramOptions
    {
        UserId = id,
        AccessToken = _ => new(token),
        AppSecret = Required("INSTAGRAM_APP_SECRET"),
        VerifyToken = Required("META_VERIFY_TOKEN"),
    });
}

static IChatClient CreateModel()
{
    if (Setting("OPENAI_API_KEY") is not { } apiKey)
    {
        Console.WriteLine("There is no OPENAI_API_KEY, so a script answers by keywords.");
        return new ScriptedChatClient();
    }

    var options = new OpenAIClientOptions();
    if (Setting("OPENAI_BASE_URL") is { } baseUrl)
    {
        options.Endpoint = new Uri(baseUrl);
    }

    return new OpenAIClient(new ApiKeyCredential(apiKey), options).GetChatClient(Setting("CHAT_MODEL") ?? "gpt-4o-mini").AsIChatClient();
}

static string Required(string name) => Setting(name) ?? throw new InvalidOperationException($"{name} is not set.");

static string? Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
