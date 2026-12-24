using System.Net;
using System.Text;
using System.Text.Json;

using Xunit;

namespace ShahAgent.Channels.Tests;

public sealed class MetaChatSendTests
{
    private const string Token = "made-up-token";
    private const string Sent = """{"recipient_id": "77", "message_id": "m1"}""";

    private readonly FakePlatform _meta = new();

    public static TheoryData<string> Both => ["messenger", "instagram"];

    private IChannel Channel(string name) => name == "messenger"
        ? new MessengerChannel(new MessengerOptions { PageId = "555", AccessToken = _ => new(Token), AppSecret = "s", VerifyToken = "v" }, _meta.Client)
        : new InstagramChannel(new InstagramOptions { UserId = "555", AccessToken = _ => new(Token), AppSecret = "s", VerifyToken = "v" }, _meta.Client);

    private static List<MessageButton> Buttons(int count) => Enumerable.Range(1, count).Select(n => new MessageButton($"id{n}", $"Title {n}")).ToList();

    private void AssertSent(int index, string expected)
        => Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(expected).RootElement, _meta.Sent(index)), _meta.Requests[index].Body);

    private Task<ChannelException> FailsAsync(string channel, OutgoingMessage? message = null, string to = "77")
        => Assert.ThrowsAsync<ChannelException>(() => Channel(channel).SendAsync(to, message ?? OutgoingMessage.FromText("hi")));

    [Theory]
    [InlineData("messenger", "graph.facebook.com")]
    [InlineData("instagram", "graph.instagram.com")]
    public async Task Text_IsSentAsAnAnswer(string channel, string host)
    {
        _meta.Answers(Sent);

        var sent = await Channel(channel).SendAsync("77", new OutgoingMessage { Text = " Salam ", ReplyToMessageId = "m0" });

        Assert.Equal(["m1"], sent.MessageIds);
        Assert.Equal(("/v27.0/me/messages", (host, Token)), (_meta.Requests[0].Path, _meta.Access[0]));
        AssertSent(0, """{"recipient": {"id": "77"}, "messaging_type": "RESPONSE", "message": {"text": "Salam"}, "reply_to": {"mid": "m0"}}""");
    }

    [Fact]
    public async Task LongText_OnInstagramIsSplitByBytes()
    {
        _meta.Answers(Sent).Answers(Sent);
        var text = string.Join(' ', Enumerable.Repeat("salamə", 200)); // 1399 characters, 1599 bytes

        await Channel("instagram").SendAsync("77", OutgoingMessage.FromText(text));

        var parts = new[] { 0, 1 }.Select(index => _meta.Sent(index).GetProperty("message").GetProperty("text").GetString()!).ToList();
        Assert.All(parts, part => Assert.InRange(Encoding.UTF8.GetByteCount(part), 1, 1000));
        Assert.Equal(text, string.Join(' ', parts));
    }

    [Fact]
    public async Task ThreeButtonsOnMessenger_StayUnderTheMessage()
    {
        _meta.Answers(Sent);

        await Channel("messenger").SendAsync("77", new OutgoingMessage { Text = "Ok?", Buttons = [new("y", "Yes")] });

        AssertSent(
            0,
            """
            {"recipient": {"id": "77"}, "messaging_type": "RESPONSE", "message": {"attachment": {"type": "template", "payload": {
              "template_type": "button", "text": "Ok?", "buttons": [{"type": "postback", "title": "Yes", "payload": "y"}]}}}}
            """);
    }

    [Theory]
    [InlineData("messenger", 4)]
    [InlineData("instagram", 1)]
    [InlineData("instagram", 13)]
    public async Task OtherButtons_AreQuickReplies(string channel, int count)
    {
        _meta.Answers(Sent);

        await Channel(channel).SendAsync("77", new OutgoingMessage { Text = "Which?", Buttons = Buttons(count) });

        var message = _meta.Sent(0).GetProperty("message");
        Assert.Equal("Which?", message.GetProperty("text").GetString());
        Assert.Equal(count, message.GetProperty("quick_replies").GetArrayLength());
        Assert.Equal("""{"content_type":"text","title":"Title 1","payload":"id1"}""", message.GetProperty("quick_replies")[0].GetRawText());
    }

    [Fact]
    public async Task FewButtons_CanBeQuickRepliesOnMessenger()
    {
        _meta.Answers(Sent);

        await Channel("messenger").SendAsync("77", new MessengerMessage { Text = "Ok?", Buttons = [new("y", "Yes")], AsQuickReplies = true });

        AssertSent(
            0,
            """
            {"recipient": {"id": "77"}, "messaging_type": "RESPONSE", "message": {"text": "Ok?", "quick_replies": [
              {"content_type": "text", "title": "Yes", "payload": "y"}]}}
            """);
    }

    [Fact]
    public async Task ButtonsUnderALongText_AreInTheLastMessage()
    {
        _meta.Answers(Sent).Answers(Sent);

        await Channel("messenger").SendAsync("77", new OutgoingMessage { Text = new string('a', 600) + "\n\n" + new string('b', 600), Buttons = Buttons(1) });

        Assert.Equal(new string('a', 600), _meta.Sent(0).GetProperty("message").GetProperty("text").GetString());
        Assert.Equal(
            new string('b', 600),
            _meta.Sent(1).GetProperty("message").GetProperty("attachment").GetProperty("payload").GetProperty("text").GetString());
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task FileWithAText_IsTwoMessages(string channel)
    {
        _meta.Answers(Sent).Answers(Sent.Replace("m1", "m2", StringComparison.Ordinal));

        var sent = await Channel(channel).SendAsync("77", new OutgoingMessage
        {
            Text = "Bax", File = OutgoingFile.FromUrl(ChannelFileKind.Document, new("https://files.example/a.pdf")), ReplyToMessageId = "m0",
        });

        Assert.Equal(["m1", "m2"], sent.MessageIds);
        AssertSent(
            0,
            """
            {"recipient": {"id": "77"}, "messaging_type": "RESPONSE", "reply_to": {"mid": "m0"},
             "message": {"attachment": {"type": "file", "payload": {"url": "https://files.example/a.pdf"}}}}
            """);
        AssertSent(1, """{"recipient": {"id": "77"}, "messaging_type": "RESPONSE", "message": {"text": "Bax"}}""");
    }

    [Fact]
    public async Task FileOnMessenger_IsUploadedAndThenSent()
    {
        _meta.Answers("""{"attachment_id": "42"}""").Answers(Sent);

        await Channel("messenger").SendAsync(
            "77", new OutgoingMessage { File = OutgoingFile.FromBytes(ChannelFileKind.Image, "png"u8.ToArray(), "ş.png", "image/png") });

        Assert.Equal(("/v27.0/me/message_attachments", "multipart/form-data"), (_meta.Requests[0].Path, _meta.Requests[0].ContentType));
        Assert.Contains("""{"attachment":{"type":"image","payload":{"is_reusable":true}}}""", _meta.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("name=\"filedata\"; filename=\"ş.png\"", _meta.Requests[0].Body, StringComparison.Ordinal);
        AssertSent(1, """{"recipient": {"id": "77"}, "messaging_type": "RESPONSE", "message": {"attachment": {"type": "image", "payload": {"attachment_id": "42"}}}}""");
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task Typing_IsShown(string channel)
    {
        _meta.Answers("""{"recipient_id": "77"}""");

        await Channel(channel).ShowTypingAsync(new IncomingMessage
        {
            Id = "m0", Channel = channel, AccountId = "555", Raw = default, MessageId = "m0", ReplyTo = "77", Sender = new("77"), SentAt = default,
        });

        AssertSent(0, """{"recipient": {"id": "77"}, "sender_action": "typing_on"}""");
    }

    [Fact]
    public async Task Typing_NeedsOnlyTheIdOfThePerson()
    {
        _meta.Answers("""{"recipient_id": "77"}""").Answers("""{"recipient_id": "77"}""");

        await ((InstagramChannel)Channel("instagram")).ShowTypingAsync("77");
        await ((MessengerChannel)Channel("messenger")).ShowTypingAsync("77");

        AssertSent(0, """{"recipient": {"id": "77"}, "sender_action": "typing_on"}""");
        AssertSent(1, """{"recipient": {"id": "77"}, "sender_action": "typing_on"}""");
    }

    [Fact]
    public async Task Conversation_CanBeMarkedAsRead()
    {
        _meta.Answers("""{"recipient_id": "77"}""");

        await ((InstagramChannel)Channel("instagram")).MarkAsReadAsync("77");

        AssertSent(0, """{"recipient": {"id": "77"}, "sender_action": "mark_seen"}""");
    }

    public static TheoryData<OutgoingMessage> ImpossibleMessages => new()
    {
        new OutgoingMessage(),
        new OutgoingMessage { Location = new(40, 49) },
        new OutgoingMessage { Buttons = Buttons(1) },
        new OutgoingMessage { Text = "x", Buttons = Buttons(14) },
        new OutgoingMessage { Text = "x", Buttons = [new("a", new string('t', 21))] },
        new OutgoingMessage { Text = "x", Buttons = [new(new string('i', 1001), "a")] },
        new OutgoingMessage { Text = "x", ReplyToMessageId = " " },
        new OutgoingMessage { File = OutgoingFile.FromPlatformId(ChannelFileKind.Image, "https://cdn.fbsbx.com/x") },
        new OutgoingMessage { File = OutgoingFile.FromUrl(ChannelFileKind.Sticker, new("https://files.example/a.webp")) },
        new OutgoingMessage { File = OutgoingFile.FromBytes(ChannelFileKind.Image, new byte[1], "a.png") },
        new WhatsAppMessage { Template = new("reminder", "az") },
    };

    [Theory]
    [MemberData(nameof(ImpossibleMessages))]
    public async Task ImpossibleMessage_IsRefusedBeforeAnythingIsSent(OutgoingMessage message)
    {
        Assert.Equal(ChannelFailure.InvalidMessage, (await FailsAsync("messenger", message)).Failure);
        Assert.Equal(ChannelFailure.InvalidMessage, (await FailsAsync("instagram", message)).Failure);
        Assert.Empty(_meta.Requests);
    }

    [Fact]
    public async Task FileWithoutAnAddress_IsRefusedOnInstagram()
        => Assert.Contains(
            "public address",
            (await FailsAsync("instagram", new OutgoingMessage { File = OutgoingFile.FromBytes(ChannelFileKind.Image, new byte[1], "a.png", "image/png") })).Message,
            StringComparison.Ordinal);

    [Theory]
    [InlineData("")]
    [InlineData("aysel.a")]
    [InlineData("77/../me")]
    public async Task RecipientThatIsNotAnId_IsRefused(string to)
        => Assert.Equal(ChannelFailure.InvalidMessage, (await FailsAsync("instagram", to: to)).Failure);

    [Theory]
    [InlineData(10, 2018278, ChannelFailure.ReplyWindowClosed)]
    [InlineData(10, 2534022, ChannelFailure.ReplyWindowClosed)]
    [InlineData(551, 1545041, ChannelFailure.RecipientUnavailable)]
    [InlineData(200, 1545041, ChannelFailure.RecipientUnavailable)]
    [InlineData(100, 2018001, ChannelFailure.RecipientUnavailable)]
    [InlineData(100, 2534014, ChannelFailure.RecipientUnavailable)]
    [InlineData(613, 2534040, ChannelFailure.RateLimited)]
    [InlineData(10, 2534037, ChannelFailure.Refused)]
    [InlineData(100, 2534015, ChannelFailure.Refused)]
    [InlineData(190, 463, ChannelFailure.InvalidCredentials)]
    [InlineData(2, 99, ChannelFailure.OutcomeUnknown)]
    public async Task RefusedMessage_SaysWhyWithoutTheToken(int code, int subcode, ChannelFailure failure)
    {
        _meta.Answers($$$"""{"error": {"code": {{{code}}}, "error_subcode": {{{subcode}}}, "message": "No {{{Token}}}"}}""", HttpStatusCode.BadRequest);

        var error = await FailsAsync("messenger");

        Assert.Equal((failure, $"Messenger send failed with {code}/{subcode}: No ***"), (error.Failure, error.Message));
    }

    private Task<DownloadedFile> DownloadAsync(string url, long? maxBytes = null)
        => Channel("instagram").DownloadAsync(new ChannelFile(ChannelFileKind.Image, url), maxBytes);

    [Theory]
    [InlineData("https://lookaside.fbsbx.com/ig_messaging_cdn/?asset_id=1")]
    [InlineData("https://scontent.xx.fbcdn.net/x")]
    [InlineData("https://scontent.cdninstagram.com/x")]
    public async Task CustomersFile_IsDownloadedWithoutTheToken(string url)
    {
        _meta.Answers(_ => new HttpResponseMessage { Content = new StringContent("png", Encoding.UTF8, "image/png") });

        var file = await DownloadAsync(url);

        Assert.Equal(("png", "image/png"), (Encoding.UTF8.GetString(file.Content), file.MimeType));
        Assert.Null(Assert.Single(_meta.Access).Token);
    }

    [Theory]
    [InlineData("https://evil.example/x")]
    [InlineData("https://evilfbcdn.net/x")]
    [InlineData("http://scontent.xx.fbcdn.net/x")]
    [InlineData("http://169.254.169.254/x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("42")]
    public async Task FileAtAnotherAddress_IsNotFetched(string url)
    {
        Assert.Equal(ChannelFailure.FileUnavailable, (await Assert.ThrowsAsync<ChannelException>(() => DownloadAsync(url))).Failure);
        Assert.Empty(_meta.Requests);
    }

    [Fact]
    public async Task FileOverTheLimit_IsNotKept()
    {
        _meta.Answers("12345");

        Assert.Equal(
            ChannelFailure.FileUnavailable,
            (await Assert.ThrowsAsync<ChannelException>(() => DownloadAsync("https://cdn.fbsbx.com/x", maxBytes: 4))).Failure);
    }

    [Fact]
    public void WrongOptions_FailWhenTheAppStarts()
    {
        Assert.Throws<ArgumentException>(() => new InstagramChannel(new() { UserId = "shop.az", AccessToken = _ => new(Token), AppSecret = "s", VerifyToken = "v" }));
        Assert.Throws<ArgumentException>(() => new MessengerChannel(new() { PageId = "555", AccessToken = _ => new(Token), AppSecret = "", VerifyToken = "v" }));
    }
}
