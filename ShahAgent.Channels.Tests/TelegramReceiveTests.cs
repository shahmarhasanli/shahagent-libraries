using System.Globalization;
using System.Text;

using Xunit;

namespace ShahAgent.Channels.Tests;

public sealed class TelegramReceiveTests
{
    private const string Secret = "made-up_secret";

    private static readonly TelegramChannel Bot = new(new TelegramOptions { BotToken = "42:made-up", WebhookSecret = Secret });

    private static ChannelEvent Receive(string update) => Assert.Single(Bot.Receive(Encoding.UTF8.GetBytes(update), Secret));

    /// <summary>A message from Aysel in a private chat, with the given content.</summary>
    private static string Update(string content, string kind = "message") => $$$"""
        {"update_id": 7, "{{{kind}}}": {"message_id": 5, "date": 1767225600,
          "from": {"id": 100, "is_bot": false, "first_name": "Aysel", "last_name": "Test", "username": "aysel"},
          "chat": {"id": 100, "type": "private"}, {{{content}}}}}
        """;

    private static IncomingMessage Message(string content) => Assert.IsType<IncomingMessage>(Receive(Update(content)));

    [Fact]
    public void Text_IsReadWithItsSenderAndReplyAddress()
    {
        var message = Message(""" "text": "Salam, sifarişim haradadır?", "reply_to_message": {"message_id": 3} """);

        Assert.Equal("Salam, sifarişim haradadır?", message.Text);
        Assert.Equal(new ChannelSender("100", "Aysel Test", "aysel"), message.Sender);
        Assert.Equal(("telegram", "42", "5", "100", "3"), (message.Channel, message.AccountId, message.MessageId, message.ReplyTo, message.ReplyToMessageId));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), message.SentAt);
        Assert.False(message.IsGroup);
    }

    [Theory]
    [InlineData("""{"file_id": "f", "file_name": "a.pdf", "mime_type": "application/pdf", "file_size": 9}""", "document", ChannelFileKind.Document)]
    [InlineData("""{"file_id": "f"}""", "audio", ChannelFileKind.Audio)]
    [InlineData("""{"file_id": "f"}""", "voice", ChannelFileKind.Voice)]
    [InlineData("""{"file_id": "f"}""", "video", ChannelFileKind.Video)]
    [InlineData("""{"file_id": "f"}""", "video_note", ChannelFileKind.Video)]
    [InlineData("""{"file_id": "f"}""", "sticker", ChannelFileKind.Sticker)]
    [InlineData("""[{"file_id": "small", "width": 90, "height": 90}, {"file_id": "f", "width": 900, "height": 900}]""", "photo", ChannelFileKind.Image)]
    public void File_IsReadWithItsCaption(string file, string field, ChannelFileKind kind)
    {
        var message = Message($""" "{field}": {file}, "caption": "here it is" """);

        var received = Assert.Single(message.Files);
        Assert.Equal((kind, "f"), (received.Kind, received.Id));
        Assert.Equal("here it is", message.Text);
    }

    [Fact]
    public void Animation_IsOneFile()
    {
        var message = Message(""" "animation": {"file_id": "f"}, "document": {"file_id": "f"} """);

        Assert.Equal(ChannelFileKind.Video, Assert.Single(message.Files).Kind);
    }

    [Fact]
    public void Location_IsRead()
        => Assert.Equal(
            new ChannelLocation(40.4, 49.9, "Shop", "Main street 1"),
            Message("""
                "location": {"latitude": 40.4, "longitude": 49.9},
                "venue": {"location": {"latitude": 40.4, "longitude": 49.9}, "title": "Shop", "address": "Main street 1"}
                """).Location);

    /// <summary>Otherwise anyone could share another customer's number and be taken for them.</summary>
    [Theory]
    [InlineData(""", "user_id": 100""", true)]
    [InlineData(""", "user_id": 200""", false)]
    [InlineData("", false)]
    public void SharedContact_SaysWhetherTheNumberIsTheSenders(string userId, bool isSender)
        => Assert.Equal(
            [new SharedContact("Aysel", "+994000000000", isSender)],
            Message($$$""" "contact": {"phone_number": "+994000000000", "first_name": "Aysel"{{{userId}}}} """).Contacts);

    [Fact]
    public void PressedButton_HasItsIdAndTitle()
    {
        var press = Assert.IsType<IncomingMessage>(Receive("""
            {"update_id": 8, "callback_query": {"id": "900", "data": "order:12", "from": {"id": 100, "first_name": "Aysel"},
              "message": {"message_id": 6, "date": 1, "chat": {"id": -500, "type": "supergroup"},
                "reply_markup": {"inline_keyboard": [[{"text": "Bəli", "callback_data": "order:12"}]]}}}}
            """));

        Assert.Equal(("order:12", "Bəli", "-500", "6"), (press.ButtonId, press.Text, press.ReplyTo, press.MessageId));
        Assert.True(press.IsGroup);
    }

    [Fact]
    public void Edit_IsNotANewMessage()
    {
        var edit = Assert.IsType<EditedMessage>(Receive(Update(""" "edit_date": 1767225700, "text": "new text" """, "edited_message")));

        Assert.Equal("new text", edit.Message.Text);
        Assert.Equal(Message(""" "text": "old text" """).Id, edit.Message.Id);
        Assert.NotEqual(edit.Message.Id, edit.Id);
    }

    [Fact]
    public void RepeatedDelivery_HasTheSameId()
        => Assert.Equal(Message(""" "text": "hi" """).Id, Message(""" "text": "hi" """).Id);

    [Theory]
    [InlineData("""{"update_id": 9, "my_chat_member": {}}""", "my_chat_member")]
    [InlineData("""{"update_id": 9, "message": {"message_id": 1}}""", "message")]
    [InlineData("""{"update_id": 9, "message": "text"}""", "message")]
    [InlineData("""{"update_id": 9, "message": {"message_id": 1, "chat": {"id": 1}, "from": {"id": 1}, "text": "\ud800"}}""", "message")]
    [InlineData("""{"update_id": 9}""", "empty")]
    public void WhatCannotBeRead_IsReported(string update, string kind)
        => Assert.Equal(("update:9", kind), Receive(update) is UnknownEvent unknown ? (unknown.Id, unknown.Kind) : default);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("made-up_secreT")]
    [InlineData("made-up_secret2")]
    public void CallWithoutTheSecret_IsRefused(string? proof)
    {
        var error = Assert.Throws<ChannelException>(() => Bot.Receive(Encoding.UTF8.GetBytes(Update(""" "text": "hi" """)), proof));

        Assert.Equal(ChannelFailure.NotFromPlatform, error.Failure);
        Assert.DoesNotContain(Secret, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void CallThatIsNoUpdate_IsRefused(string body)
        => Assert.Equal(
            ChannelFailure.InvalidPayload,
            Assert.Throws<ChannelException>(() => Bot.Receive(Encoding.UTF8.GetBytes(body), Secret)).Failure);

    [Theory]
    [InlineData("42:made-up", "")]
    [InlineData("42:made-up", "with space")]
    [InlineData("no token", "secret")]
    [InlineData("42:made-up/../x", "secret")]
    public void BotWithoutTokenOrSecret_CannotBeCreated(string token, string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new TelegramChannel(new TelegramOptions { BotToken = token, WebhookSecret = secret }));

        Assert.DoesNotContain(token, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupId_KeepsItsMinusInEveryCulture()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("sv-SE") { NumberFormat = { NegativeSign = "\u2212" } };
        try
        {
            var message = Receive("""{"update_id": 1, "message": {"message_id": 2, "from": {"id": 3}, "chat": {"id": -4, "type": "group"}, "text": "hi"}}""");

            Assert.Equal("-4", Assert.IsType<IncomingMessage>(message).ReplyTo);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
