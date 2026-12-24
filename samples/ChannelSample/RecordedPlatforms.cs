using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using ShahAgent.Channels;

/// <summary>
/// Plays Telegram and WhatsApp with --offline: it sends recorded calls to this app over HTTP, signed as the platforms do, and prints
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
    }

    public TelegramChannel Telegram { get; }

    public WhatsAppChannel WhatsApp { get; }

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
            var signature = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
            await CallAsync("/whatsapp", WhatsAppChannel.ProofHeader, signature, body, $"Aysel on WhatsApp: {shown}");
        }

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
        var message = body.RootElement;
        var (text, buttons) = message.TryGetProperty("interactive", out var interactive)
            ? (interactive.GetProperty("body").GetProperty("text"),
                interactive.GetProperty("action").GetProperty("buttons").EnumerateArray().Select(button => button.GetProperty("reply").GetProperty("title")))
            : message.TryGetProperty("reply_markup", out var markup)
                ? (message.GetProperty("text"), markup.GetProperty("inline_keyboard").EnumerateArray().Select(row => row[0].GetProperty("text")))
                : (message.TryGetProperty("text", out var plain) ? plain : default, []);
        if (text.ValueKind != JsonValueKind.Undefined)
        {
            _sent++;
            Console.WriteLine($"  Shop: {(text.ValueKind == JsonValueKind.Object ? text.GetProperty("body") : text)}"
                + string.Concat(buttons.Select(button => $" [{button}]")));
        }

        return new(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent($$"""{"ok": true, "result": {"message_id": {{_sent}}}, "messages": [{"id": "sent-{{_sent}}"}]}"""),
        };
    }
}
