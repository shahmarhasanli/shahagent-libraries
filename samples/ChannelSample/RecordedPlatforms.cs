using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using ShahAgent.Channels;

/// <summary>
/// Plays the platforms with --offline: it sends recorded calls to this app over HTTP, signed as the platforms do, and prints
/// what the app sends back. Everything between is the real code. The people and numbers are made up.
/// </summary>
internal sealed class RecordedPlatforms : HttpMessageHandler
{
    private const string Secret = "only-for-the-offline-run";

    private int _sent;

    public RecordedPlatforms()
    {
        var http = new HttpClient(this);
        Telegram = new(new TelegramOptions { BotToken = "42:offline", WebhookSecret = Secret }, http);
        WhatsApp = new(new WhatsAppOptions { PhoneNumberId = "555", AccessToken = _ => new("offline"), AppSecret = Secret, VerifyToken = Secret }, http);
        Messenger = new(new MessengerOptions { PageId = "556", AccessToken = _ => new("offline"), AppSecret = Secret, VerifyToken = Secret }, http);
        Instagram = new(new InstagramOptions { UserId = "557", AccessToken = _ => new("offline"), AppSecret = Secret, VerifyToken = Secret }, http);
    }

    public TelegramChannel Telegram { get; }

    public WhatsAppChannel WhatsApp { get; }

    public MessengerChannel Messenger { get; }

    public InstagramChannel Instagram { get; }

    public async Task PlayAsync(Uri app, Inbox inbox)
    {
        using var http = new HttpClient { BaseAddress = app };

        await WhatsAppAsync("w1", "menu", Text("menu"));
        await WhatsAppAsync("w2", "[Where is my order?]", """ "type": "interactive", "interactive": {"button_reply": {"id": "order", "title": "Where is my order?"}} """);
        await WhatsAppAsync("w3", "It is 1042", Text("It is 1042"));
        await WhatsAppAsync("w3", "It is 1042 (the same call again)", Text("It is 1042"));
        await WhatsAppAsync("w4", "And where is 2001?", Text("And where is 2001?"));
        await WhatsAppAsync("w5", "Where is 1042? (not signed by Meta)", Text("Where is 1042?"), secret: "a-guess");

        await TelegramAsync(1, "/start", """ "text": "/start" """);
        await TelegramAsync(2, "Where is 1042?", """ "text": "Where is 1042?" """);
        await TelegramAsync(3, "[the contact of someone else]", """ "contact": {"phone_number": "+994000000001", "first_name": "Aysel", "user_id": 8} """);
        await TelegramAsync(4, "[own contact]", """ "contact": {"phone_number": "+994000000002", "first_name": "Omar", "user_id": 7} """);
        await TelegramAsync(5, "Where is 2001?", """ "text": "Where is 2001?" """);
        await TelegramAsync(6, "When are you open?", """ "text": "When are you open?" """);

        await ChatAsync("messenger", "page", "556", "Nigar", "menu", """ "message": {"mid": "c1", "text": "menu"} """);
        await ChatAsync("messenger", "page", "556", "Nigar", "[Opening hours]", """ "postback": {"mid": "c2", "title": "Opening hours", "payload": "hours"} """);
        await ChatAsync("instagram", "instagram", "557", "Tural", "menu", """ "message": {"mid": "i1", "text": "menu"} """);
        await ChatAsync("instagram", "instagram", "557", "Tural", "Where is 1042?", """ "message": {"mid": "i2", "text": "Where is 1042?"} """);

        static string Text(string text) => $$$""" "type": "text", "text": {"body": "{{{text}}}"} """;

        async Task WhatsAppAsync(string id, string shown, string content, string secret = Secret)
        {
            var body =
                $$$"""
                {"object": "whatsapp_business_account", "entry": [{"id": "777", "changes": [{"field": "messages", "value": {
                  "messaging_product": "whatsapp", "metadata": {"phone_number_id": "555"},
                  "contacts": [{"wa_id": "994000000001", "profile": {"name": "Aysel"}}],
                  "messages": [{"from": "994000000001", "id": "{{{id}}}", "timestamp": "1780000000", {{{content}}}}]}}]}]}
                """;
            await CallAsync("/whatsapp", WhatsAppChannel.ProofHeader, Sign(body, secret), body, $"Aysel on WhatsApp: {shown}");
        }

        async Task ChatAsync(string channel, string objectName, string account, string name, string shown, string content)
        {
            var body =
                $$$"""
                {"object": "{{{objectName}}}", "entry": [{"id": "{{{account}}}", "messaging": [
                  {"sender": {"id": "77"}, "recipient": {"id": "{{{account}}}"}, "timestamp": 1780000000000, {{{content}}}}]}]}
                """;
            await CallAsync($"/{channel}", MessengerChannel.ProofHeader, Sign(body, Secret), body, $"{name} on {char.ToUpperInvariant(channel[0])}{channel[1..]}: {shown}");
        }

        static string Sign(string body, string secret)
            => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

        Task TelegramAsync(int id, string shown, string content) => CallAsync(
            "/telegram",
            TelegramChannel.ProofHeader,
            Secret,
            $$$"""
            {"update_id": {{{id}}}, "message": {"message_id": {{{id}}}, "date": 1780000000, "chat": {"id": 7, "type": "private"},
              "from": {"id": 7, "is_bot": false, "first_name": "Omar"}, {{{content}}}}}
            """,
            $"Omar on Telegram: {shown}");

        async Task CallAsync(string path, string proofHeader, string proof, string body, string shown)
        {
            Console.WriteLine($"\n{shown}");
            var before = _sent;
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add(proofHeader, proof);
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"  [refused with {(int)response.StatusCode}]");
                return;
            }

            while (!inbox.IsEmpty)
            {
                await Task.Delay(10);
            }

            if (_sent == before)
            {
                Console.WriteLine("  [nothing was sent]");
            }
        }
    }

    /// <summary>What the app sends to a platform arrives here instead.</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        if (ReadText(body.RootElement) is { } text)
        {
            _sent++;
            Console.WriteLine($"  Shop: {text}");
        }

        return new(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent($$"""{"ok": true, "result": {"message_id": {{_sent}}}, "messages": [{"id": "sent-{{_sent}}"}], "message_id": "sent-{{_sent}}"}"""),
        };
    }

    /// <summary>The text with its buttons, as each platform wants it. Null for "typing" and the like.</summary>
    private static string? ReadText(JsonElement sent)
    {
        var (text, buttons) = sent switch
        {
            _ when Find(sent, "interactive") is { } message // WhatsApp with buttons
                => (Find(message, "body", "text"), Titles(message, "action", "buttons", button => Find(button, "reply", "title"))),
            _ when Find(sent, "text", "body") is { } plain // WhatsApp
                => (plain, []),
            _ when Find(sent, "message", "attachment") is { } message // Messenger with buttons
                => (Find(message, "payload", "text"), Titles(message, "payload", "buttons", button => Find(button, "title"))),
            _ when Find(sent, "message") is { } message // Messenger and Instagram
                => (Find(message, "text"), Titles(message, null, "quick_replies", button => Find(button, "title"))),
            _ => (Find(sent, "text"), Titles(sent, "reply_markup", "inline_keyboard", row => Find(row[0], "text"))), // Telegram
        };
        return text is null ? null : text + string.Concat(buttons.Select(button => $" [{button}]"));

        static JsonElement? Find(JsonElement element, params string[] path)
        {
            foreach (var name in path)
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
                {
                    return null;
                }
            }

            return element;
        }

        static IEnumerable<JsonElement?> Titles(JsonElement element, string? parent, string name, Func<JsonElement, JsonElement?> title)
            => (parent is null ? Find(element, name) : Find(element, parent, name)) is { } buttons ? buttons.EnumerateArray().Select(title) : [];
    }
}
