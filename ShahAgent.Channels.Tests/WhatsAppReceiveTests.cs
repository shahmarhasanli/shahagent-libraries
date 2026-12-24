using System.Security.Cryptography;
using System.Text;

using Xunit;

namespace ShahAgent.Channels.Tests;

public sealed class WhatsAppReceiveTests
{
    private const string Secret = "made-up-secret";
    private const string Aysel = """{"wa_id": "994000000001", "user_id": "AZ.111", "profile": {"name": "Aysel", "username": "aysel.a"}}""";

    private static readonly WhatsAppChannel Channel = new(new WhatsAppOptions
    {
        PhoneNumberId = "555", AccessToken = _ => new("made-up-token"), AppSecret = Secret, VerifyToken = "made-up-verify",
    });

    private static string Sign(string body, string secret = Secret)
        => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    private static IReadOnlyList<ChannelEvent> Receive(string body) => Channel.Receive(Encoding.UTF8.GetBytes(body), Sign(body));

    private static IReadOnlyList<ChannelEvent> Change(string value, string field = "messages") => Receive(
        $$$"""{"object": "whatsapp_business_account", "entry": [{"id": "777", "changes": [{"field": "{{{field}}}", "value": {{{value}}}}]}]}""");

    private static ChannelEvent Event(string content, string from = "\"from\": \"994000000001\", \"from_user_id\": \"AZ.111\"") => Assert.Single(Change(
        $$$"""
        {"messaging_product": "whatsapp", "metadata": {"phone_number_id": "555"}, "contacts": [{{{Aysel}}}],
         "messages": [{{{{from}}}, "id": "wamid.1", "timestamp": "1780000000", {{{content}}}}]}
        """));

    private static IncomingMessage Message(string content) => Assert.IsType<IncomingMessage>(Event(content));

    private static MessageStatus Status(string status) => Assert.IsType<MessageStatus>(Assert.Single(Change(
        $$$"""{"metadata": {"phone_number_id": "555"}, "statuses": [{"id": "wamid.9", "timestamp": "1780000000", {{{status}}}}]}""")));

    [Fact]
    public void Text_HasTheSenderAndWhereToAnswer()
    {
        var message = Message(""" "type": "text", "text": {"body": "Salam"}, "context": {"id": "wamid.0"} """);

        Assert.Equal(("wamid.1", "whatsapp", "555", "Salam"), (message.Id, message.Channel, message.AccountId, message.Text));
        Assert.Equal(new ChannelSender("AZ.111", "Aysel", "aysel.a", PhoneNumber: "994000000001"), message.Sender);
        Assert.Equal(("994000000001", "wamid.0"), (message.ReplyTo, message.ReplyToMessageId));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_780_000_000), message.SentAt);
    }

    [Theory]
    [InlineData("\"from_user_id\": \"AZ.111\"")]
    [InlineData("\"from\": \"AZ.111\"")]
    public void PersonWhoHidesTheirNumber_IsAnsweredThroughTheirUserId(string from)
    {
        var message = Assert.IsType<IncomingMessage>(Event(""" "type": "text", "text": {"body": "Salam"} """, from));

        Assert.Equal("AZ.111", message.ReplyTo);
        Assert.Equal(new ChannelSender("AZ.111", "Aysel", "aysel.a"), message.Sender);
    }

    [Fact]
    public void SeveralPeopleInOneCall_KeepTheirOwnNames()
    {
        var events = Change(
            $$$"""
            {"contacts": [{{{Aysel}}}],
             "messages": [
               {"from": "994000000002", "id": "a", "timestamp": "1780000000", "type": "text", "text": {"body": "1"}},
               {"from": "994000000001", "id": "b", "timestamp": "1780000000", "type": "text", "text": {"body": "2"}}]}
            """).Cast<IncomingMessage>().ToList();

        Assert.Equal([null, "Aysel"], events.Select(message => message.Sender.Name));
    }

    [Theory]
    [InlineData(""" "type": "interactive", "interactive": {"type": "button_reply", "button_reply": {"id": "yes", "title": "Yes"}} """)]
    [InlineData(""" "type": "interactive", "interactive": {"type": "list_reply", "list_reply": {"id": "yes", "title": "Yes", "description": "x"}} """)]
    [InlineData(""" "type": "button", "button": {"payload": "yes", "text": "Yes"} """)]
    public void ChosenButton_HasItsIdAndTitle(string content)
    {
        var message = Message(content);

        Assert.Equal(("yes", "Yes"), (message.ButtonId, message.Text));
    }

    [Theory]
    [InlineData("image", "", ChannelFileKind.Image)]
    [InlineData("video", "", ChannelFileKind.Video)]
    [InlineData("document", "", ChannelFileKind.Document)]
    [InlineData("sticker", "", ChannelFileKind.Sticker)]
    [InlineData("audio", "", ChannelFileKind.Audio)]
    [InlineData("audio", ", \"voice\": true", ChannelFileKind.Voice)]
    public void File_CanBeDownloadedLater(string type, string more, ChannelFileKind kind)
    {
        var message = Message(
            $$$""" "type": "{{{type}}}", "{{{type}}}": {"id": "42", "mime_type": "a/b", "filename": "f.x", "caption": "Bax"{{{more}}}} """);

        Assert.Equal(new ChannelFile(kind, "42", "a/b", "f.x"), Assert.Single(message.Files));
        Assert.Equal("Bax", message.Text);
    }

    [Fact]
    public void Location_HasItsPlace()
        => Assert.Equal(
            new ChannelLocation(40.4, 49.8, "Shop", "Street 1"),
            Message(""" "type": "location", "location": {"latitude": 40.4, "longitude": 49.8, "name": "Shop", "address": "Street 1"} """).Location);

    [Theory]
    [InlineData("994000000001", "contact_request", true, true)]
    [InlineData("994000000002", "other", false, false)]
    public void SharedContact_SaysWhoseNumberItIs(string number, string origin, bool isSender, bool wasRequested)
        => Assert.Equal(
            [new SharedContact("A B", "+" + number, isSender, wasRequested)],
            Message(
                $$$"""
                "type": "contacts", "contacts": [{"name": {"formatted_name": "A B"}, "origin": "{{{origin}}}",
                  "phones": [{"phone": "+{{{number}}}", "wa_id": "{{{number}}}"}]}]
                """).Contacts);

    [Fact]
    public void Order_ListsWhatIsInTheCart()
    {
        var message = Message(
            """
            "type": "order", "order": {"catalog_id": "c", "text": "Fast please", "product_items": [
              {"product_retailer_id": "tea", "quantity": 2, "item_price": 4.5, "currency": "AZN"}]}
            """);

        Assert.Equal(("Fast please", "c"), (message.Text, message.Order!.CatalogId));
        Assert.Equal([new ChannelOrderItem("tea", 2, 4.5m, "AZN")], message.Order.Items);
    }

    [Fact]
    public void FilledInForm_HasItsAnswers()
        => Assert.Equal(
            "Aysel",
            Message(
                """
                "type": "interactive", "interactive": {"type": "nfm_reply",
                  "nfm_reply": {"name": "flow", "body": "Sent", "response_json": "{\"name\": \"Aysel\"}"}}
                """).FormAnswers!.Value.GetProperty("name").GetString());

    [Theory]
    [InlineData(", \"emoji\": \"👍\"", "👍")]
    [InlineData("", null)]
    public void Reaction_IsNotAMessage(string emoji, string? expected)
    {
        var reaction = Assert.IsType<MessageReaction>(
            Event($$$""" "type": "reaction", "reaction": {"message_id": "wamid.0"{{{emoji}}}} """));

        Assert.Equal(("wamid.0", expected), (reaction.MessageId, reaction.Emoji));
    }

    [Fact]
    public void Edit_HasTheNewTextAndTheOldId()
    {
        var edited = Assert.IsType<EditedMessage>(Event(
            """ "type": "edit", "edit": {"original_message_id": "wamid.0", "message": {"type": "text", "text": {"body": "Two"}}} """));

        Assert.Equal(("wamid.1", "wamid.0", "Two"), (edited.Id, edited.Message.MessageId, edited.Message.Text));
    }

    [Fact]
    public void DeletedMessage_SaysWhichOne()
        => Assert.Equal(
            "wamid.0",
            Assert.IsType<DeletedMessage>(Event(""" "type": "revoke", "revoke": {"original_message_id": "wamid.0"} """)).MessageId);

    [Theory]
    [InlineData("sent", MessageState.Sent)]
    [InlineData("delivered", MessageState.Delivered)]
    [InlineData("read", MessageState.Read)]
    [InlineData("played", MessageState.Played)]
    public void Status_SaysWhatBecameOfAMessage(string text, MessageState state)
    {
        var status = Status($$$""" "status": "{{{text}}}", "biz_opaque_callback_data": "order-1" """);

        Assert.Equal(($"wamid.9:status:{text}", "wamid.9", state, "order-1"), (status.Id, status.MessageId, status.State, status.CallbackData));
        Assert.Null(status.Failure);
    }

    [Theory]
    [InlineData(131047, ChannelFailure.ReplyWindowClosed)]
    [InlineData(131026, ChannelFailure.RecipientUnavailable)]
    [InlineData(131053, ChannelFailure.Refused)]
    public void FailedMessage_SaysWhy(int code, ChannelFailure failure)
    {
        var status = Status(
            $$$""" "status": "failed", "errors": [{"code": {{{code}}}, "title": "No", "error_data": {"details": "because"}}] """);

        Assert.Equal((MessageState.Failed, failure, $"{code}: No (because)"), (status.State, status.Failure, status.FailureDetails));
    }

    [Theory]
    [InlineData(""" "type": "system", "system": {"type": "user_changed_number", "body": "x"} """, "system")]
    [InlineData(""" "type": "unsupported", "errors": [{"code": 131051}] """, "unsupported")]
    [InlineData(""" "type": "text", "text": "not an object" """, "text")]
    [InlineData(""" "type": "text", "text": {"body": "hi"}, "group_id": "g" """, "group")]
    [InlineData(""" "type": "something_new" """, "something_new")]
    public void WhatTheLibraryDoesNotRead_IsNotLost(string content, string kind)
        => Assert.Equal(kind, Assert.IsType<UnknownEvent>(Event(content)).Kind);

    [Fact]
    public void OneUnreadableMessage_DoesNotLoseTheOthers()
    {
        var events = Change(
            """
            {"messages": [5, {"type": "text"}, {"from": "994000000001", "id": "b", "type": "text", "text": {"body": "Salam"}}],
             "statuses": [{"id": "x", "status": "new"}], "errors": [{"code": 1}]}
            """);

        Assert.Equal("Salam", Assert.Single(events.OfType<IncomingMessage>()).Text);
        Assert.Equal(["message", "text", "status", "errors"], events.OfType<UnknownEvent>().Select(unknown => unknown.Kind));
    }

    [Fact]
    public void OtherNews_KeepsItsIdWhenItIsRepeated()
    {
        var first = Assert.IsType<UnknownEvent>(Assert.Single(Change("""{"event": "APPROVED"}""", "message_template_status_update")));
        var again = Assert.Single(Change("""{"event": "APPROVED"}""", "message_template_status_update"));
        var other = Assert.Single(Change("""{"event": "REJECTED"}""", "message_template_status_update"));

        Assert.Equal(("message_template_status_update", "777", first.Id), (first.Kind, first.AccountId, again.Id));
        Assert.NotEqual(first.Id, other.Id);
    }

    [Fact]
    public void MessageForAnotherNumberOfTheApp_HasThatAccount()
        => Assert.Equal("556", Assert.Single(Change(
            """{"metadata": {"phone_number_id": "556"}, "messages": [{"from": "994000000001", "id": "b", "type": "text", "text": {"body": "x"}}]}""")).AccountId);

    [Fact]
    public void CallWithoutTheRightSignature_IsRefused()
    {
        const string Body = """{"object": "whatsapp_business_account"}""";
        string?[] proofs = [null, "", "sha256=", Sign(Body)[7..], Sign(Body, "other"), Sign(Body + " "), "sha256=" + new string('z', 64), "sha1=" + Sign(Body)[7..]];

        Assert.All(proofs, proof => Assert.Equal(
            ChannelFailure.NotFromPlatform,
            Assert.Throws<ChannelException>(() => Channel.Receive(Encoding.UTF8.GetBytes(Body), proof)).Failure));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"object": "instagram"}""")]
    [InlineData("[]")]
    public void SignedCallForSomethingElse_IsNotReadable(string body)
        => Assert.Equal(ChannelFailure.InvalidPayload, Assert.Throws<ChannelException>(() => Receive(body)).Failure);

    [Theory]
    [InlineData("subscribe", "made-up-verify", "123")]
    [InlineData("subscribe", "wrong", null)]
    [InlineData("subscribe", null, null)]
    [InlineData(null, "made-up-verify", null)]
    public void MetasFirstRequest_IsAnsweredOnlyWithTheVerifyToken(string? mode, string? token, string? answer)
        => Assert.Equal(answer, Channel.AnswerVerification(mode, token, "123"));

    [Theory]
    [InlineData(23.9, true)]
    [InlineData(24, false)]
    public void ReplyWindow_IsOpenForADay(double hours, bool open)
        => Assert.Equal(open, ReplyWindow.IsOpen(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(hours)));

    [Fact]
    public void ReplyWindow_IsClosedWhenTheCustomerHasNeverWritten()
        => Assert.False(ReplyWindow.IsOpen(null, DateTimeOffset.UnixEpoch));
}
