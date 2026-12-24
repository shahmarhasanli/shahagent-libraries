using System.Net;
using System.Text;
using System.Text.Json;

using Xunit;

namespace ShahAgent.Channels.Tests;

public sealed class WhatsAppSendTests
{
    private const string Token = "made-up-token";
    private const string Sent = """{"messages": [{"id": "wamid.1"}]}""";
    private const string Start = """ "messaging_product": "whatsapp", "recipient_type": "individual", "to": "994000000001" """;

    private readonly FakePlatform _whatsApp = new();

    private WhatsAppChannel Channel => new(Options(), _whatsApp.Client);

    private static WhatsAppOptions Options(string id = "555", string version = "v27.0", string? menu = "Choose", string url = "https://graph.facebook.com")
        => new()
        {
            PhoneNumberId = id, AccessToken = _ => new(Token), AppSecret = "s", VerifyToken = "v", MenuTitle = menu, ApiVersion = version, ApiBaseUrl = new(url),
        };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static List<MessageButton> Buttons(int count) => Enumerable.Range(1, count).Select(n => new MessageButton($"id{n}", $"Title {n}")).ToList();

    private void AssertSent(int index, string expected)
        => Assert.True(JsonElement.DeepEquals(Json(expected), _whatsApp.Sent(index)), _whatsApp.Requests[index].Body);

    private Task<ChannelException> FailsAsync(OutgoingMessage? message = null, string to = "994000000001")
        => Assert.ThrowsAsync<ChannelException>(() => Channel.SendAsync(to, message ?? OutgoingMessage.FromText("hi")));

    [Fact]
    public async Task Text_IsSentAsAnAnswer()
    {
        _whatsApp.Answers(Sent);

        var sent = await Channel.SendAsync("+994 (00) 000-00-01", new WhatsAppMessage { Text = " Salam ", ReplyToMessageId = "wamid.0", CallbackData = "order-1" });

        Assert.Equal(["wamid.1"], sent.MessageIds);
        Assert.Equal("/v27.0/555/messages", _whatsApp.Requests[0].Path);
        Assert.Equal(("graph.facebook.com", Token), _whatsApp.Access[0]);
        AssertSent(0, $$$"""{{{{Start}}}, "type": "text", "text": {"body": "Salam"}, "context": {"message_id": "wamid.0"}, "biz_opaque_callback_data": "order-1"}""");
    }

    [Fact]
    public async Task PersonWhoHidesTheirNumber_IsReachedByUserId()
    {
        _whatsApp.Answers(Sent);

        await Channel.SendAsync("AZ.111", OutgoingMessage.FromText("Salam"));

        AssertSent(0, """{"messaging_product": "whatsapp", "recipient_type": "individual", "recipient": "AZ.111", "type": "text", "text": {"body": "Salam"}}""");
    }

    [Fact]
    public async Task LongText_BecomesSeveralMessages()
    {
        _whatsApp.Answers(Sent).Answers(Sent);

        await Channel.SendAsync("994000000001", new OutgoingMessage { Text = new string('a', 4000) + "\n\n" + new string('b', 4000), ReplyToMessageId = "wamid.0" });

        Assert.Equal(new string('b', 4000), _whatsApp.Sent(1).GetProperty("text").GetProperty("body").GetString());
        Assert.False(_whatsApp.Sent(1).TryGetProperty("context", out _));
    }

    [Fact]
    public async Task ThreeChoices_AreButtons()
    {
        _whatsApp.Answers(Sent);

        await Channel.SendAsync("994000000001", new OutgoingMessage { Text = "Ok?", Buttons = [new("y", "Yes"), new("n", "No")] });

        AssertSent(
            0,
            $$$"""
            {{{{Start}}}, "type": "interactive", "interactive": {"type": "button", "body": {"text": "Ok?"}, "action": {"buttons": [
              {"type": "reply", "reply": {"id": "y", "title": "Yes"}}, {"type": "reply", "reply": {"id": "n", "title": "No"}}]}} }
            """);
    }

    [Fact]
    public async Task MoreChoices_AreAMenu()
    {
        _whatsApp.Answers(Sent);

        await Channel.SendAsync("994000000001", new OutgoingMessage { Text = "Which?", Buttons = Buttons(4) });

        var interactive = _whatsApp.Sent(0).GetProperty("interactive");
        Assert.Equal(("list", "Choose"), (interactive.GetProperty("type").GetString(), interactive.GetProperty("action").GetProperty("button").GetString()));
        Assert.Equal(4, interactive.GetProperty("action").GetProperty("sections")[0].GetProperty("rows").GetArrayLength());
    }

    [Fact]
    public async Task ButtonsUnderALongText_AreInTheLastMessage()
    {
        _whatsApp.Answers(Sent).Answers(Sent);

        await Channel.SendAsync("994000000001", new OutgoingMessage { Text = new string('a', 1000) + "\n\n" + new string('b', 1000), Buttons = Buttons(1) });

        Assert.Equal(new string('a', 1000), _whatsApp.Sent(0).GetProperty("text").GetProperty("body").GetString());
        Assert.Equal(new string('b', 1000), _whatsApp.Sent(1).GetProperty("interactive").GetProperty("body").GetProperty("text").GetString());
    }

    [Fact]
    public async Task Template_HasItsValues()
    {
        _whatsApp.Answers(Sent);

        await Channel.SendAsync("994000000001", new WhatsAppMessage { Template = new("reminder", "az") { TextValues = ["Aysel", "10:00\nBakı"] } });

        AssertSent(
            0,
            $$$"""
            {{{{Start}}}, "type": "template", "template": {"name": "reminder", "language": {"code": "az"}, "components": [
              {"type": "body", "parameters": [{"type": "text", "text": "Aysel"}, {"type": "text", "text": "10:00 Bakı"}]}]}}
            """);
    }

    [Fact]
    public async Task PhoneNumber_CanBeAskedFor()
    {
        _whatsApp.Answers(Sent);

        await Channel.SendAsync("994000000001", WhatsAppMessage.AskForPhoneNumber("May we call you?"));

        AssertSent(
            0,
            $$$"""
            {{{{Start}}}, "type": "interactive", "interactive": {
              "type": "request_contact_info", "body": {"text": "May we call you?"}, "action": {"name": "request_contact_info"}} }
            """);
    }

    [Fact]
    public async Task File_IsUploadedAndThenSentWithItsText()
    {
        _whatsApp.Answers("""{"id": "42"}""").Answers(Sent);

        await Channel.SendAsync("994000000001", new OutgoingMessage
        {
            Text = "Bax", File = OutgoingFile.FromBytes(ChannelFileKind.Document, "pdf"u8.ToArray(), "qiymət.pdf", "application/pdf"),
        });

        Assert.Equal(("/v27.0/555/media", "multipart/form-data"), (_whatsApp.Requests[0].Path, _whatsApp.Requests[0].ContentType));
        Assert.Contains("name=\"file\"; filename=\"qiymət.pdf\"", _whatsApp.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("application/pdf", _whatsApp.Requests[0].Body, StringComparison.Ordinal);
        AssertSent(1, $$$"""{{{{Start}}}, "type": "document", "document": {"id": "42", "caption": "Bax", "filename": "qiymət.pdf"}}""");
    }

    [Fact]
    public async Task TextThatDoesNotFitUnderAFile_FollowsIt()
    {
        _whatsApp.Answers(Sent).Answers(Sent);

        await Channel.SendAsync("994000000001", new OutgoingMessage { Text = "Listen", File = OutgoingFile.FromPlatformId(ChannelFileKind.Voice, "42") });

        AssertSent(0, $$$"""{{{{Start}}}, "type": "audio", "audio": {"id": "42"}}""");
        Assert.Equal("text", _whatsApp.Sent(1).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Reaction_CanBeTakenBack()
    {
        _whatsApp.Answers(Sent);

        var sent = await Channel.ReactAsync("994000000001", "wamid.0", null);

        AssertSent(0, $$$"""{{{{Start}}}, "type": "reaction", "reaction": {"message_id": "wamid.0", "emoji": ""}}""");
        Assert.Single(sent.MessageIds);
    }

    [Fact]
    public async Task Typing_AlsoMarksTheMessageAsRead()
    {
        _whatsApp.Answers("""{"success": true}""").Answers("""{"success": true}""").Answers("""{"success": true}""");
        var sender = new ChannelSender("AZ.111");
        var message = new IncomingMessage
        {
            Id = "wamid.0", Channel = "whatsapp", AccountId = "555", Raw = default, MessageId = "wamid.0", ReplyTo = "AZ.111", Sender = sender, SentAt = default,
        };

        await Channel.ShowTypingAsync(message);
        await Channel.MarkAsReadAsync("wamid.0");
        await Channel.ShowTypingAsync("wamid.0");

        AssertSent(0, """{"messaging_product": "whatsapp", "status": "read", "message_id": "wamid.0", "typing_indicator": {"type": "text"}}""");
        AssertSent(1, """{"messaging_product": "whatsapp", "status": "read", "message_id": "wamid.0"}""");
        AssertSent(2, """{"messaging_product": "whatsapp", "status": "read", "message_id": "wamid.0", "typing_indicator": {"type": "text"}}""");
    }

    public static TheoryData<OutgoingMessage> ImpossibleMessages => new()
    {
        new OutgoingMessage(),
        new OutgoingMessage { Buttons = Buttons(1) },
        new OutgoingMessage { Text = "x", Buttons = Buttons(11) },
        new OutgoingMessage { Text = "x", Buttons = [new("a", "Same"), new("b", "Same")] },
        new OutgoingMessage { Text = "x", Buttons = [new("a", new string('t', 25))] },
        new OutgoingMessage { File = OutgoingFile.FromBytes(ChannelFileKind.Image, new byte[(5 * 1024 * 1024) + 1], "a.png", "image/png") },
        new WhatsAppMessage { Text = "x", Template = new("a", "az") },
        new WhatsAppMessage { Template = new("a", "az") { TextValues = [" "] } },
        new WhatsAppMessage { Text = "x", CallbackData = new string('x', 513) },
    };

    [Theory]
    [MemberData(nameof(ImpossibleMessages))]
    public async Task ImpossibleMessage_IsRefusedBeforeAnythingIsSent(OutgoingMessage message)
    {
        Assert.Equal(ChannelFailure.InvalidMessage, (await FailsAsync(message)).Failure);
        Assert.Empty(_whatsApp.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("aysel")]
    [InlineData("123")]
    [InlineData("994000000001 or 994000000002")]
    public async Task RecipientWithoutANumber_IsRefused(string to)
        => Assert.Equal(ChannelFailure.InvalidMessage, (await FailsAsync(to: to)).Failure);

    [Fact]
    public async Task FourChoicesWithoutAMenuTitle_AreRefused()
        => Assert.Contains(
            nameof(WhatsAppOptions.MenuTitle),
            (await Assert.ThrowsAsync<ChannelException>(() => new WhatsAppChannel(Options(menu: null), _whatsApp.Client)
                .SendAsync("994000000001", new OutgoingMessage { Text = "x", Buttons = Buttons(4) }))).Message,
            StringComparison.Ordinal);

    [Theory]
    [InlineData(400, 131047, ChannelFailure.ReplyWindowClosed)]
    [InlineData(400, 131026, ChannelFailure.RecipientUnavailable)]
    [InlineData(400, 131056, ChannelFailure.RateLimited)]
    [InlineData(400, 100, ChannelFailure.Refused)]
    [InlineData(401, 190, ChannelFailure.InvalidCredentials)]
    [InlineData(503, 131016, ChannelFailure.NotReached)]
    [InlineData(500, 131000, ChannelFailure.OutcomeUnknown)]
    [InlineData(500, 1, ChannelFailure.OutcomeUnknown)]
    public async Task RefusedMessage_SaysWhyWithoutTheToken(int status, int code, ChannelFailure failure)
    {
        _whatsApp.Answers($$$"""{"error": {"code": {{{code}}}, "message": "No {{{Token}}}"}}""", (HttpStatusCode)status);

        var error = await FailsAsync();

        Assert.Equal((failure, $"WhatsApp send failed with {code}: No ***"), (error.Failure, error.Message));
    }

    [Theory]
    [InlineData("<html>", 502)]
    [InlineData("{}", 200)]
    public async Task UnclearAnswer_LeavesOpenWhetherItWasSent(string answer, int status)
    {
        _whatsApp.Answers(answer, (HttpStatusCode)status);

        Assert.Equal(ChannelFailure.OutcomeUnknown, (await FailsAsync()).Failure);
    }

    [Fact]
    public async Task FailedUpload_SendsNothing()
    {
        _whatsApp.Answers("<html>", HttpStatusCode.BadGateway);

        var error = await FailsAsync(new OutgoingMessage { File = OutgoingFile.FromBytes(ChannelFileKind.Image, new byte[1], "a.png", "image/png") });

        Assert.Equal(ChannelFailure.NotReached, error.Failure);
        Assert.Single(_whatsApp.Requests);
    }

    [Fact]
    public async Task LongTextThatFailsHalfway_SaysWhatWasSent()
    {
        _whatsApp.Answers(Sent).Answers("""{"error": {"code": 130429, "message": "slow"}}""", HttpStatusCode.BadRequest);

        Assert.Equal(["wamid.1"], (await FailsAsync(OutgoingMessage.FromText(new string('a', 5000)))).SentMessageIds);
    }

    private FakePlatform FileAt(string url) => _whatsApp.Answers($$$"""{"url": "{{{url}}}", "mime_type": "image/png", "file_size": 3}""");

    private Task<DownloadedFile> DownloadAsync(long? maxBytes = null, string id = "42")
        => Channel.DownloadAsync(new ChannelFile(ChannelFileKind.Image, id, Name: "a.png"), maxBytes);

    [Fact]
    public async Task CustomersFile_IsDownloadedWithTheToken()
    {
        FileAt("https://lookaside.fbsbx.com/x").Answers("png");

        var file = await DownloadAsync();

        Assert.Equal(("png", "image/png", "a.png"), (Encoding.UTF8.GetString(file.Content), file.MimeType, file.Name));
        Assert.Equal([("graph.facebook.com", Token), ("lookaside.fbsbx.com", Token)], _whatsApp.Access);
    }

    [Theory]
    [InlineData("https://evil.example/x")]
    [InlineData("https://fbsbx.com.evil.example/x")]
    [InlineData("https://evilfbsbx.com/x")]
    [InlineData("http://lookaside.fbsbx.com/x")]
    [InlineData("https://lookaside.fbsbx.com:8443/x")]
    [InlineData("http://169.254.169.254/x")]
    public async Task FileAtAnotherAddress_IsNotFetched(string url)
    {
        FileAt(url);

        Assert.Equal(ChannelFailure.FileUnavailable, (await Assert.ThrowsAsync<ChannelException>(() => DownloadAsync())).Failure);
        Assert.Single(_whatsApp.Requests);
    }

    [Theory]
    [InlineData("https://scontent.fbsbx.com/y", true)]
    [InlineData("https://evil.example/y", false)]
    public async Task MovedFile_IsFollowedOnlyWithinMeta(string location, bool followed)
    {
        FileAt("https://lookaside.fbsbx.com/x")
            .Answers(_ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } })
            .Answers("png");

        var error = await Record.ExceptionAsync(() => DownloadAsync());

        Assert.Equal(followed, error is null);
        Assert.Equal(followed ? 3 : 2, _whatsApp.Requests.Count);
    }

    [Fact]
    public async Task FileOverTheLimit_IsNotDownloaded()
    {
        FileAt("https://lookaside.fbsbx.com/x");

        await Assert.ThrowsAsync<ChannelException>(() => DownloadAsync(maxBytes: 2));

        Assert.Single(_whatsApp.Requests);
    }

    [Fact]
    public async Task FileIdThatIsAnAddress_IsRefused()
    {
        await Assert.ThrowsAsync<ChannelException>(() => DownloadAsync(id: "../me/accounts"));

        Assert.Empty(_whatsApp.Requests);
    }

    [Fact]
    public void WrongOptions_FailWhenTheAppStarts()
    {
        WhatsAppOptions[] wrong =
        [
            Options(id: "+994000000001"), Options(id: "../1"), Options(version: "27"), Options(menu: new string('m', 21)), Options(url: "http://graph.example"),
            new() { PhoneNumberId = "555", AccessToken = _ => new(Token), AppSecret = " ", VerifyToken = "v" },
            new() { PhoneNumberId = "555", AccessToken = _ => new(Token), AppSecret = "s", VerifyToken = "" },
        ];

        Assert.All(wrong, options => Assert.ThrowsAny<ArgumentException>(() => new WhatsAppChannel(options)));
    }
}
