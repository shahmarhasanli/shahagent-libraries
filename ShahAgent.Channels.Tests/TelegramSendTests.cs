using System.Net;
using System.Net.Sockets;
using System.Text.Json;

using Xunit;

namespace ShahAgent.Channels.Tests;

public sealed class TelegramSendTests
{
    private const string Token = "42:made-up-token";
    private const string Sent = """{"ok": true, "result": {"message_id": 11}}""";

    private readonly FakePlatform _telegram = new();

    private TelegramChannel Bot => new(new TelegramOptions { BotToken = Token, WebhookSecret = "made-up_secret" }, _telegram.Client);

    private static void AssertJson(string expected, JsonElement actual)
        => Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(expected).RootElement, actual), actual.GetRawText());

    private Task<ChannelException> FailsAsync(OutgoingMessage? message = null, string to = "100")
        => Assert.ThrowsAsync<ChannelException>(() => Bot.SendAsync(to, message ?? OutgoingMessage.FromText("hi")));

    [Fact]
    public async Task Text_IsSentAsAnAnswer()
    {
        _telegram.Answers(Sent);

        var sent = await Bot.SendAsync("100", new OutgoingMessage { Text = " Salam ", ReplyToMessageId = "5" });

        Assert.Equal(["11"], sent.MessageIds);
        Assert.Equal($"/bot{Token}/sendMessage", _telegram.Requests[0].Path);
        AssertJson(
            """{"chat_id": "100", "text": "Salam", "reply_parameters": {"message_id": 5, "allow_sending_without_reply": true}}""",
            _telegram.Sent(0));
    }

    [Fact]
    public async Task Buttons_AreOneBelowTheOther()
    {
        _telegram.Answers(Sent);

        await Bot.SendAsync("100", new OutgoingMessage { Text = "Ok?", Buttons = [new("y", "Yes"), new("n", "No")] });

        AssertJson(
            """
            {"chat_id": "100", "text": "Ok?", "reply_markup": {"inline_keyboard":
              [[{"text": "Yes", "callback_data": "y"}], [{"text": "No", "callback_data": "n"}]]}}
            """,
            _telegram.Sent(0));
    }

    [Fact]
    public async Task TelegramMessage_CanHaveRowsAndFormatting()
    {
        _telegram.Answers(Sent);

        await Bot.SendAsync("100", new TelegramMessage { Text = "<b>Ok?</b>", ParseMode = "HTML", ButtonRows = [[new("y", "Yes"), new("n", "No")]] });

        AssertJson(
            """
            {"chat_id": "100", "text": "<b>Ok?</b>", "parse_mode": "HTML", "reply_markup": {"inline_keyboard":
              [[{"text": "Yes", "callback_data": "y"}, {"text": "No", "callback_data": "n"}]]}}
            """,
            _telegram.Sent(0));
    }

    [Theory]
    [InlineData(ChannelFileKind.Image, "sendPhoto", "photo")]
    [InlineData(ChannelFileKind.Document, "sendDocument", "document")]
    [InlineData(ChannelFileKind.Audio, "sendAudio", "audio")]
    [InlineData(ChannelFileKind.Voice, "sendVoice", "voice")]
    [InlineData(ChannelFileKind.Video, "sendVideo", "video")]
    public async Task File_IsSentWithItsCaption(ChannelFileKind kind, string method, string field)
    {
        _telegram.Answers(Sent);

        await Bot.SendAsync("100", new OutgoingMessage { Text = "here", File = OutgoingFile.FromUrl(kind, new Uri("https://shop.example/a")) });

        Assert.EndsWith("/" + method, _telegram.Requests[0].Path, StringComparison.Ordinal);
        AssertJson($$"""{"chat_id": "100", "{{field}}": "https://shop.example/a", "caption": "here"}""", _telegram.Sent(0));
    }

    [Fact]
    public async Task UploadedFile_KeepsItsNameCaptionFormattingAndButtons()
    {
        _telegram.Answers(Sent);

        await Bot.SendAsync("100", new TelegramMessage
        {
            Text = "<b>Qiymətlər</b>",
            ParseMode = "HTML",
            File = OutgoingFile.FromBytes(ChannelFileKind.Document, "content"u8.ToArray(), "qiymət\"\r\n.pdf", "application/pdf"),
            Buttons = [new("y", "Yes")],
        });

        var (_, body, contentType) = _telegram.Requests[0];
        Assert.Equal("multipart/form-data", contentType);
        Assert.Contains("filename=\"qiymət___.pdf\"", body, StringComparison.Ordinal);
        Assert.Contains("Content-Type: application/pdf", body, StringComparison.Ordinal);
        Assert.Contains("<b>Qiymətlər</b>", body, StringComparison.Ordinal);
        Assert.Contains("\r\n\r\nHTML\r\n", body, StringComparison.Ordinal);
        Assert.Contains("""{"inline_keyboard":[[{"text":"Yes","callback_data":"y"}]]}""", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Location_IsSentWithItsName()
    {
        _telegram.Answers(Sent).Answers(Sent);

        await Bot.SendAsync("100", new OutgoingMessage { Location = new(40.4, 49.9) });
        await Bot.SendAsync("100", new OutgoingMessage { Location = new(40.4, 49.9, "Shop", "Main street 1") });

        AssertJson("""{"chat_id": "100", "latitude": 40.4, "longitude": 49.9}""", _telegram.Sent(0));
        Assert.EndsWith("/sendVenue", _telegram.Requests[1].Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LongText_IsSplitAndNothingIsLost()
    {
        var sentences = Enumerable.Range(1, 400).Select(number => $"This is sentence number {number}.").ToList();
        for (var part = 0; part < 4; part++)
        {
            _telegram.Answers(Sent);
        }

        var sent = await Bot.SendAsync("100", new OutgoingMessage
        {
            Text = string.Join(' ', sentences), ReplyToMessageId = "5", Buttons = [new("y", "Yes")],
        });

        var texts = _telegram.Requests.Select((_, index) => _telegram.Sent(index).GetProperty("text").GetString()!).ToList();
        Assert.Equal(sent.MessageIds.Count, texts.Count);
        Assert.All(texts, text => Assert.True(text.Length <= 4096 && text.EndsWith('.')));
        Assert.Equal(string.Join(' ', sentences), string.Join(' ', texts));
        Assert.True(_telegram.Sent(0).TryGetProperty("reply_parameters", out _));
        Assert.False(_telegram.Sent(0).TryGetProperty("reply_markup", out _));
        Assert.True(_telegram.Sent(texts.Count - 1).TryGetProperty("reply_markup", out _));
    }

    [Fact]
    public async Task LongTextWithoutBreaks_DoesNotCutAnEmoji()
    {
        _telegram.Answers(Sent).Answers(Sent);
        var text = "a" + string.Concat(Enumerable.Repeat("🙂", 3000));

        await Bot.SendAsync("100", OutgoingMessage.FromText(text));

        Assert.Equal(text, _telegram.Sent(0).GetProperty("text").GetString() + _telegram.Sent(1).GetProperty("text").GetString());
    }

    [Fact]
    public async Task CaptionThatIsTooLong_FollowsTheFile()
    {
        _telegram.Answers(Sent).Answers(Sent);

        await Bot.SendAsync("100", new OutgoingMessage { Text = new string('a', 1025), File = OutgoingFile.FromPlatformId(ChannelFileKind.Image, "f") });

        AssertJson("""{"chat_id": "100", "photo": "f"}""", _telegram.Sent(0));
        Assert.EndsWith("/sendMessage", _telegram.Requests[1].Path, StringComparison.Ordinal);
    }

    public static TheoryData<string, OutgoingMessage> ImpossibleMessages => new()
    {
        { "100", new OutgoingMessage() },
        { "100", new OutgoingMessage { Text = "  " } },
        { "100", new OutgoingMessage { Text = "a", Buttons = [new(new string('ə', 33), "Yes")] } },
        { "100", new OutgoingMessage { Text = "a", Buttons = [new("y", "")] } },
        { "100", new OutgoingMessage { Text = "a", ReplyToMessageId = "x" } },
        { "100", new OutgoingMessage { File = OutgoingFile.FromBytes(ChannelFileKind.Image, new byte[(10 * 1024 * 1024) + 1], "a.png") } },
        { "", OutgoingMessage.FromText("a") },
        { "+994000000000", OutgoingMessage.FromText("a") },
    };

    [Theory]
    [MemberData(nameof(ImpossibleMessages), DisableDiscoveryEnumeration = true)]
    public async Task ImpossibleMessage_IsRefusedBeforeAnythingIsSent(string to, OutgoingMessage message)
    {
        Assert.Equal(ChannelFailure.InvalidMessage, (await FailsAsync(message, to)).Failure);
        Assert.Empty(_telegram.Requests);
    }

    [Theory]
    [InlineData(403, "Forbidden: bot was blocked by the user", ChannelFailure.RecipientUnavailable)]
    [InlineData(400, "Bad Request: chat not found", ChannelFailure.RecipientUnavailable)]
    [InlineData(400, "Bad Request: can't parse entities", ChannelFailure.Refused)]
    [InlineData(401, "Unauthorized", ChannelFailure.InvalidCredentials)]
    [InlineData(404, "Not Found", ChannelFailure.InvalidCredentials)]
    [InlineData(502, "Bad Gateway", ChannelFailure.OutcomeUnknown)]
    public async Task Refusal_SaysWhy(int code, string description, ChannelFailure failure)
    {
        _telegram.Answers($$"""{"ok": false, "error_code": {{code}}, "description": "{{description}}"}""", (HttpStatusCode)code);

        var error = await FailsAsync();

        Assert.Equal(failure, error.Failure);
        Assert.Contains(description, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TooManyMessages_SaysHowLongToWaitAndWhatWasSent()
    {
        _telegram.Answers(Sent)
            .Answers("""{"ok": false, "error_code": 429, "description": "Too Many Requests", "parameters": {"retry_after": 17}}""", HttpStatusCode.TooManyRequests);

        var error = await FailsAsync(OutgoingMessage.FromText(new string('a', 5000)));

        Assert.Equal((ChannelFailure.RateLimited, TimeSpan.FromSeconds(17)), (error.Failure, error.RetryAfter));
        Assert.Equal(["11"], error.SentMessageIds);
    }

    /// <summary>The difference decides whether an app may send again without the customer getting the message twice.</summary>
    [Theory]
    [InlineData(HttpRequestError.ConnectionError, ChannelFailure.NotReached)]
    [InlineData(HttpRequestError.NameResolutionError, ChannelFailure.NotReached)]
    [InlineData(HttpRequestError.ResponseEnded, ChannelFailure.OutcomeUnknown)]
    public async Task LostConnection_SaysWhetherTheMessageMayHaveArrived(HttpRequestError problem, ChannelFailure failure)
    {
        _telegram.Answers(request => throw new HttpRequestException(problem, $"Failed: {request.RequestUri}"));

        Assert.Equal(failure, (await FailsAsync()).Failure);
    }

    [Fact]
    public async Task Timeout_LeavesTheOutcomeOpen()
    {
        _telegram.Answers(_ => throw new TaskCanceledException("timeout", new TimeoutException()));

        Assert.Equal(ChannelFailure.OutcomeUnknown, (await FailsAsync()).Failure);
    }

    [Fact]
    public async Task Cancelling_IsNotAFailure()
        => await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Bot.SendAsync("100", OutgoingMessage.FromText("hi"), new CancellationToken(canceled: true)));

    [Fact]
    public async Task Token_IsNeverInAnError()
    {
        _telegram
            .Answers(request => throw new HttpRequestException(HttpRequestError.ResponseEnded, $"Failed: {request.RequestUri}"))
            .Answers($$"""{"ok": false, "error_code": 400, "description": "bad address /bot{{Token}}/x"}""", HttpStatusCode.BadRequest)
            .Answers("<html>", HttpStatusCode.BadGateway);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.DoesNotContain("made-up", (await FailsAsync()).ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task File_IsDownloaded()
    {
        _telegram.Answers("""{"ok": true, "result": {"file_size": 3, "file_path": "documents/file_1.pdf"}}""")
            .Answers(_ => new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) });

        var file = await Bot.DownloadAsync(new ChannelFile(ChannelFileKind.Document, "f", "application/pdf", "a.pdf"));

        Assert.Equal([1, 2, 3], file.Content);
        Assert.Equal(("application/pdf", "a.pdf"), (file.MimeType, file.Name));
        Assert.Equal($"/file/bot{Token}/documents/file_1.pdf", _telegram.Requests[1].Path);
    }

    /// <summary>The size Telegram names is only a claim, so what really arrives is counted.</summary>
    [Fact]
    public async Task FileLargerThanTheLimit_IsNotDownloaded()
    {
        _telegram.Answers("""{"ok": true, "result": {"file_path": "a"}}""")
            .Answers(_ => new HttpResponseMessage { Content = new StreamContent(new UnknownLengthStream(new byte[2000])) });

        var small = await Assert.ThrowsAsync<ChannelException>(() => Bot.DownloadAsync(new(ChannelFileKind.Image, "f", Size: 1001), maxBytes: 1000));
        var claimed = await Assert.ThrowsAsync<ChannelException>(() => Bot.DownloadAsync(new(ChannelFileKind.Image, "f"), maxBytes: 1000));

        Assert.Equal((ChannelFailure.FileUnavailable, ChannelFailure.FileUnavailable), (small.Failure, claimed.Failure));
        Assert.Equal(2, _telegram.Requests.Count);
    }

    [Theory]
    [InlineData("../../bot1/getMe")]
    [InlineData("https://other.example/a")]
    [InlineData("/etc/passwd")]
    public async Task FileOutsideTheBotsFolder_IsNotDownloaded(string path)
    {
        _telegram.Answers($$$"""{"ok": true, "result": {"file_path": "{{{path}}}"}}""");

        var error = await Assert.ThrowsAsync<ChannelException>(() => Bot.DownloadAsync(new(ChannelFileKind.Image, "f")));

        Assert.Equal(ChannelFailure.FileUnavailable, error.Failure);
        Assert.Single(_telegram.Requests);
    }

    [Fact]
    public async Task Webhook_IsSetWithTheSecret()
    {
        _telegram.Answers("""{"ok": true, "result": true}""");

        await Bot.SetWebhookAsync(new Uri("https://shop.example/telegram"));

        AssertJson(
            """
            {"url": "https://shop.example/telegram", "secret_token": "made-up_secret",
             "allowed_updates": ["message", "edited_message", "callback_query"]}
            """,
            _telegram.Sent(0));
        await Assert.ThrowsAsync<ArgumentException>(() => Bot.SetWebhookAsync(new Uri("http://shop.example/telegram")));
    }

    [Fact]
    public async Task WebhookInfo_ShowsWhyMessagesDoNotArrive()
    {
        _telegram.Answers("""
            {"ok": true, "result": {"url": "https://shop.example/t", "pending_update_count": 3, "last_error_message": "502", "last_error_date": 1767225600}}
            """);

        Assert.Equal(
            new TelegramWebhookInfo("https://shop.example/t", 3, "502", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            await Bot.GetWebhookInfoAsync());
    }

    [Fact]
    public async Task PressedButton_IsAnswered()
    {
        _telegram.Answers("""{"ok": true, "result": true}""");
        var press = Bot.Receive(
            """
            {"update_id": 8, "callback_query": {"id": "900", "data": "y", "from": {"id": 100},
              "message": {"message_id": 6, "chat": {"id": 100, "type": "private"}}}}
            """u8.ToArray(),
            "made-up_secret");

        await Bot.AnswerButtonAsync(Assert.IsType<IncomingMessage>(press[0]), "Saved");

        AssertJson("""{"callback_query_id": "900", "text": "Saved"}""", _telegram.Sent(0));
    }

    /// <summary>Uses the client the library makes itself, against a real local server that redirects.</summary>
    [Fact]
    public async Task Redirect_IsNotFollowed()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var bot = new TelegramChannel(new TelegramOptions
        {
            BotToken = Token, WebhookSecret = "made-up_secret", ApiBaseUrl = new Uri($"http://127.0.0.1:{port}"),
        });

        var sending = bot.SendAsync("100", OutgoingMessage.FromText("hi"));
        using (var connection = await server.AcceptTcpClientAsync())
        {
            var stream = connection.GetStream();
            await stream.ReadAtLeastAsync(new byte[4096], 1);
            await stream.WriteAsync("HTTP/1.1 307 Moved\r\nLocation: /elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());

            Assert.Equal(ChannelFailure.Refused, (await Assert.ThrowsAsync<ChannelException>(() => sending)).Failure);
        }

        Assert.False(server.Pending());
    }

    private sealed class UnknownLengthStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }
}
