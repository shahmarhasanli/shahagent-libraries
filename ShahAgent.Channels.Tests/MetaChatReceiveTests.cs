using System.Security.Cryptography;
using System.Text;

using Xunit;

namespace ShahAgent.Channels.Tests;

/// <summary>Messenger and Instagram send nearly the same webhook calls, so most tests run for both.</summary>
public sealed class MetaChatReceiveTests
{
    private const string Secret = "made-up-secret";

    private static readonly MessengerChannel Messenger = new(new MessengerOptions
    {
        PageId = "555", AccessToken = _ => new("made-up-token"), AppSecret = Secret, VerifyToken = "made-up-verify",
    });

    private static readonly InstagramChannel Instagram = new(new InstagramOptions
    {
        UserId = "555", AccessToken = _ => new("made-up-token"), AppSecret = Secret, VerifyToken = "made-up-verify",
    });

    public static TheoryData<string> Both => ["messenger", "instagram"];

    private static IChannel Channel(string name) => name == "messenger" ? Messenger : Instagram;

    private static string Sign(string body, string secret = Secret)
        => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    private static IReadOnlyList<ChannelEvent> Entry(string channel, string content)
    {
        var body = $$$"""{"object": "{{{(channel == "messenger" ? "page" : "instagram")}}}", "entry": [{"id": "555", "time": 1, {{{content}}}}]}""";
        return Channel(channel).Receive(Encoding.UTF8.GetBytes(body), Sign(body));
    }

    private static string Item(string content, string sender = "77", string timestamp = "1780000000123")
        => $$$"""{"sender": {"id": "{{{sender}}}"}, "recipient": {"id": "555"}, "timestamp": {{{timestamp}}}, {{{content}}}}""";

    private static ChannelEvent Event(string channel, string content) => Assert.Single(Entry(channel, $"\"messaging\": [{Item(content)}]"));

    private static IncomingMessage Message(string channel, string content) => Assert.IsType<IncomingMessage>(Event(channel, content));

    [Theory]
    [MemberData(nameof(Both))]
    public void Text_HasTheSenderAndWhereToAnswer(string channel)
    {
        var message = Message(channel, """ "message": {"mid": "m1", "text": "Salam", "reply_to": {"mid": "m0"}} """);

        Assert.Equal(("m1", channel, "555", "Salam"), (message.Id, message.Channel, message.AccountId, message.Text));
        Assert.Equal((new ChannelSender("77"), "77", "m0"), (message.Sender, message.ReplyTo, message.ReplyToMessageId));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_780_000_000_123), message.SentAt);
    }

    [Theory]
    [InlineData("1780000000")]
    [InlineData("\"1780000000\"")]
    [InlineData("1780000000000")]
    public void Time_IsReadInSecondsAndMilliseconds(string timestamp)
        => Assert.Equal(
            DateTimeOffset.FromUnixTimeSeconds(1_780_000_000),
            Assert.IsType<IncomingMessage>(Assert.Single(
                Entry("messenger", $"\"messaging\": [{Item(""" "message": {"mid": "m1", "text": "Salam"} """, timestamp: timestamp)}]"))).SentAt);

    [Theory]
    [MemberData(nameof(Both))]
    public void ChosenQuickReply_HasItsIdAndTitle(string channel)
    {
        var message = Message(channel, """ "message": {"mid": "m1", "text": "Yes", "quick_reply": {"payload": "yes"}} """);

        Assert.Equal(("yes", "Yes"), (message.ButtonId, message.Text));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void ButtonPressedTwice_IsTwoEvents(string channel)
    {
        const string Press = """ "postback": {"mid": "m0", "title": "Yes", "payload": "yes"} """;
        var events = Entry(channel, $"\"messaging\": [{Item(Press)}, {Item(Press)}, {Item(Press, timestamp: "1780000009999")}]").Cast<IncomingMessage>().ToList();

        Assert.All(events, press => Assert.Equal(("yes", "Yes", "m0"), (press.ButtonId, press.Text, press.MessageId)));
        Assert.Equal("postback:m0:1780000000123", events[0].Id);
        Assert.Equal(2, events.Select(press => press.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("image", "", ChannelFileKind.Image)]
    [InlineData("image", ", \"sticker_id\": 5", ChannelFileKind.Sticker)]
    [InlineData("video", "", ChannelFileKind.Video)]
    [InlineData("audio", "", ChannelFileKind.Audio)]
    [InlineData("file", "", ChannelFileKind.Document)]
    public void File_CanBeDownloadedLater(string type, string more, ChannelFileKind kind)
    {
        var attachment = $$$"""{"type": "{{{type}}}", "payload": {"url": "https://cdn.fbsbx.com/x"{{{more}}}}}""";

        var message = Message("messenger", $$$""" "message": {"mid": "m1", "attachments": [{{{attachment}}}, {{{attachment}}}]} """);

        Assert.Equal([new ChannelFile(kind, "https://cdn.fbsbx.com/x")], message.Files);
    }

    [Theory]
    [InlineData(""" "message": {"mid": "m1", "is_echo": true, "text": "x"} """, "echo")]
    [InlineData(""" "message": {"mid": "m1", "is_unsupported": true} """, "unsupported")]
    [InlineData(""" "message": {"mid": "m1", "attachments": [{"type": "share", "payload": {"url": "https://x.example"}}]} """, "share")]
    [InlineData(""" "message": "not an object" """, "message")]
    [InlineData(""" "referral": {"ref": "ad"} """, "referral")]
    [InlineData(""" "reaction": {"mid": "m0", "action": "react"} """, "reaction")]
    public void WhatTheLibraryDoesNotRead_IsNotLost(string content, string kind)
        => Assert.All(new[] { "messenger", "instagram" }, channel => Assert.Equal(kind, Assert.IsType<UnknownEvent>(Event(channel, content)).Kind));

    [Theory]
    [MemberData(nameof(Both))]
    public void ConversationThatSomebodyElseHas_IsNotAMessage(string channel)
        => Assert.Equal(
            "standby",
            Assert.IsType<UnknownEvent>(Assert.Single(Entry(channel, $"\"standby\": [{Item(""" "message": {"mid": "m1", "text": "x"} """)}]"))).Kind);

    [Fact]
    public void Comment_IsNotAMessage()
        => Assert.Equal(
            "comments",
            Assert.IsType<UnknownEvent>(Assert.Single(Entry("instagram", """ "changes": [{"field": "comments", "value": {"id": "c", "text": "x"}}] """))).Kind);

    [Fact]
    public void MessageFromMetasTestButton_IsRead()
        => Assert.Equal(
            "x",
            Assert.IsType<IncomingMessage>(Assert.Single(Entry(
                "instagram", $$$""" "changes": [{"field": "messages", "value": {{{Item(""" "message": {"mid": "m1", "text": "x"} """)}}}}] """))).Text);

    [Theory]
    [MemberData(nameof(Both))]
    public void Edit_HasTheNewTextAndTheOldId(string channel)
    {
        var edited = Assert.IsType<EditedMessage>(Event(channel, """ "message_edit": {"mid": "m0", "text": "Two", "num_edit": 1} """));

        Assert.Equal(("edit:m0:1", "m0", "Two"), (edited.Id, edited.Message.Id, edited.Message.Text));
    }

    [Fact]
    public void DeletedMessage_SaysWhichOne()
        => Assert.Equal("m0", Assert.IsType<DeletedMessage>(Event("instagram", """ "message": {"mid": "m0", "is_deleted": true} """)).MessageId);

    [Theory]
    [InlineData(""" "reaction": {"mid": "m0", "action": "react", "emoji": "❤", "reaction": "love"} """, "❤")]
    [InlineData(""" "reaction": {"mid": "m0", "action": "react", "reaction": "love"} """, "love")]
    [InlineData(""" "reaction": {"mid": "m0", "action": "unreact"} """, null)]
    public void Reaction_IsNotAMessage(string content, string? expected)
    {
        var reaction = Assert.IsType<MessageReaction>(Event("messenger", content));

        Assert.Equal(("m0", expected), (reaction.MessageId, reaction.Emoji));
    }

    [Fact]
    public void DeliveredMessages_HaveAStatusEach()
        => Assert.Equal(
            [("m1", MessageState.Delivered), ("m2", MessageState.Delivered)],
            Entry("messenger", $"\"messaging\": [{Item(""" "delivery": {"mids": ["m1", 5, "m2"], "watermark": 1} """)}]")
                .Cast<MessageStatus>().Select(status => (status.MessageId, status.State)));

    [Fact]
    public void Read_IsAMessageOnInstagramAndATimeOnMessenger()
    {
        var instagram = Assert.IsType<MessageStatus>(Event("instagram", """ "read": {"mid": "m1"} """));
        var messenger = Assert.IsType<ConversationRead>(Event("messenger", """ "read": {"watermark": 1780000000000} """));

        Assert.Equal(("m1", MessageState.Read), (instagram.MessageId, instagram.State));
        Assert.Equal(("77", DateTimeOffset.FromUnixTimeSeconds(1_780_000_000)), (messenger.Reader.Id, messenger.Until));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void OneUnreadableItem_DoesNotLoseTheOthers(string channel)
    {
        var events = Entry(channel, $"\"messaging\": [5, {{}}, {Item(""" "message": {"mid": "m1", "text": "Salam"} """)}]");

        Assert.Equal(3, events.Count);
        Assert.Equal("Salam", Assert.Single(events.OfType<IncomingMessage>()).Text);
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void CallWithoutTheRightSignature_IsRefused(string channel)
    {
        var body = $$"""{"object": "{{(channel == "messenger" ? "page" : "instagram")}}"}""";
        string?[] proofs = [null, "", Sign(body, "other"), Sign(body + " ")];

        Assert.All(proofs, proof => Assert.Equal(
            ChannelFailure.NotFromPlatform,
            Assert.Throws<ChannelException>(() => Channel(channel).Receive(Encoding.UTF8.GetBytes(body), proof)).Failure));
    }

    [Fact]
    public void SignedCallOfTheOtherPlatform_IsNotReadable()
    {
        const string Body = """{"object": "page"}""";

        Assert.Equal(
            ChannelFailure.InvalidPayload,
            Assert.Throws<ChannelException>(() => Instagram.Receive(Encoding.UTF8.GetBytes(Body), Sign(Body))).Failure);
    }

    [Theory]
    [InlineData("made-up-verify", "123")]
    [InlineData("wrong", null)]
    public void MetasFirstRequest_IsAnsweredOnlyWithTheVerifyToken(string token, string? answer)
    {
        Assert.Equal(answer, Messenger.AnswerVerification("subscribe", token, "123"));
        Assert.Equal(answer, Instagram.AnswerVerification("subscribe", token, "123"));
    }
}
