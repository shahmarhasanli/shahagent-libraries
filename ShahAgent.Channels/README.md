# ShahAgent.Channels

Receives and sends customer messages for an AI assistant. Every platform uses the same types, so the code that answers doesn't care where
a message came from. It works with Telegram, WhatsApp, Messenger and Instagram, always through their official APIs.

The library stores nothing. Conversations, contacts and keys stay in your app.

A complete app is in [`samples/ChannelSample`](https://github.com/shahmarhasanli/shahagent-libraries/tree/main/samples/ChannelSample).
Its guide also explains how to get the keys.

## A Telegram bot

Create a bot with [@BotFather](https://t.me/BotFather) and choose a long random secret.

```csharp
var bot = new TelegramChannel(new TelegramOptions   // one for the whole app
{
    BotToken = secrets.TelegramToken,
    WebhookSecret = secrets.TelegramSecret,
});

await bot.SetWebhookAsync(new Uri("https://shop.example/telegram"));   // once, for example from a setup command
```

In the endpoint, pass on the body exactly as it arrived:

```csharp
app.MapPost("/telegram", async (HttpRequest request) =>
{
    using var body = new MemoryStream();
    await request.Body.CopyToAsync(body);

    IReadOnlyList<ChannelEvent> events;
    try
    {
        events = bot.Receive(body.ToArray(), request.Headers[TelegramChannel.ProofHeader]);
    }
    catch (ChannelException ex)
    {
        return Results.StatusCode(ex.Failure == ChannelFailure.NotFromPlatform ? 401 : 400);
    }

    await queue.AddNewAsync(events);   // yours: store them, and skip an Id you already have
    return Results.Ok();
});
```

Then answer in the background:

```csharp
if (channelEvent is IncomingMessage { Text: { } text, Sender.IsBot: false } message)
{
    await bot.ShowTypingAsync(message);
    await bot.SendAsync(message.ReplyTo, OutgoingMessage.FromText(await assistant.AnswerAsync(text)));
}
```

- **Answer the webhook call at once and do the work later.** Telegram sends a call again when it gets no answer in time.
- **Skip an `Id` you have already handled**, together with the `AccountId`. Otherwise a repeated call is answered twice.
- An edit is an `EditedMessage`, not an `IncomingMessage`, so a corrected typo doesn't start a second answer.
- An `UnknownEvent` is something the library doesn't read. `Raw` always holds what the platform sent for that event.
- A bot can't write first. The person has to start it.
- No messages arrive? `GetWebhookInfoAsync` shows the last error Telegram got from your server.

## A WhatsApp number

You need a Meta app with WhatsApp, and from it the phone number id, the app secret and the access token of a system user.

```csharp
var whatsApp = new WhatsAppChannel(new WhatsAppOptions   // one for the whole app
{
    PhoneNumberId = "123456789",
    AccessToken = _ => new(secrets.WhatsAppToken),
    AppSecret = secrets.MetaAppSecret,
    VerifyToken = secrets.MetaVerifyToken,   // a long random text you choose
    MenuTitle = "Choose",                    // in your customers' language, for more than 3 buttons
});
```

Meta checks your address once before it uses it. The messages come with `POST`, as on Telegram, with `WhatsAppChannel.ProofHeader`:

```csharp
app.MapGet("/whatsapp", (HttpRequest request) =>
    whatsApp.AnswerVerification(request.Query["hub.mode"], request.Query["hub.verify_token"], request.Query["hub.challenge"]) is { } answer
        ? Results.Text(answer)
        : Results.StatusCode(403));
```

Then enter the address and the verify token in the Meta app, and subscribe to `messages`.

**After 24 hours without a message from the customer, only a template that Meta approved can be sent:**

```csharp
OutgoingMessage message = ReplyWindow.IsOpen(customer.LastMessageAt, DateTimeOffset.UtcNow)
    ? OutgoingMessage.FromText("Your order is ready.")
    : new WhatsAppMessage { Template = new("order_ready", "en_US") { TextValues = ["Aysel"] } };
```

- **"Sent" only means that WhatsApp took the message.** A `MessageStatus` follows: sent, delivered, read, or failed with the reason. The events
  can arrive in any order, so never go back from "read" to "delivered".
- Some people hide their number. `Sender.PhoneNumber` is then null and `ReplyTo` is their user id, which works the same way.
  `WhatsAppMessage.AskForPhoneNumber` asks them for it.
- `Sender.Id` changes when a person changes their number. WhatsApp tells you with an `UnknownEvent` of the kind `system`.
- Up to 3 choices with short titles are buttons, more (up to 10) are a menu. A pressed button needs no answer here.
- `ReactAsync` puts an emoji on a message. `ShowTypingAsync` also takes only the message id, for an app that answers later.
- A cart arrives as `Order`, and a filled-in form (a "Flow") as `FormAnswers`. Neither may have a `Text`.
- Messages in WhatsApp groups are an `UnknownEvent` of the kind `group`. The library doesn't answer there.
- If your Meta app has several numbers, one call can hold messages for all of them. Answer from the channel with the event's `AccountId`.

## Messenger and Instagram

They work like WhatsApp, with their own class. It reads private messages, not comments or posts.

```csharp
var messenger = new MessengerChannel(new MessengerOptions
{
    PageId = "123456789", AccessToken = _ => new(secrets.PageToken), AppSecret = secrets.MetaAppSecret, VerifyToken = secrets.MetaVerifyToken,
});

var instagram = new InstagramChannel(new InstagramOptions
{
    UserId = "123456789", AccessToken = _ => new(secrets.InstagramToken), AppSecret = secrets.InstagramAppSecret, VerifyToken = secrets.MetaVerifyToken,
});
```

- **`UserId` is the `user_id` of `/me?fields=user_id`.** Instagram also has an `id` for the same account, which webhook calls don't use.
- Besides the address in the Meta app, the page or account itself must be subscribed: `POST /me/subscribed_apps?subscribed_fields=messages,messaging_postbacks`.
- **After 24 hours without a message from the customer, nothing can be sent.** There are no templates.
- The platforms don't send the person's name or phone number, so you only get an id. It is different for each page or account.
- A file and its text are two messages. `ShowTypingAsync` also takes only the person's id. Instagram only takes files from a public address (`OutgoingFile.FromUrl`), and only PDF as a document.
- Buttons with up to 20 characters: up to 3 stay under a Messenger message. More, and all on Instagram, are quick replies (up to 13), which
  disappear after the answer. A `MessengerMessage` with `AsQuickReplies` shows them for fewer buttons too.
- Instagram allows 1,000 bytes in a message. Letters such as "ə" count twice, so long texts are split earlier.
- A shared post or a story arrives as an `UnknownEvent` of the kind `share`, `ig_post`, `story_mention` and so on, unless there is a text with it.
- A message of your own page or account is an `UnknownEvent` of the kind `echo`. When another app or a person has the conversation, the kind is
  `standby`: don't answer those.
- "Read" is a `MessageStatus` on Instagram and a `ConversationRead` on Messenger, which only says until when.

## Sending

```csharp
await bot.SendAsync(chat, new OutgoingMessage
{
    Text = "Here is your invoice. Is it correct?",
    File = OutgoingFile.FromBytes(ChannelFileKind.Document, pdf, "invoice.pdf", "application/pdf"),
    Buttons = [new("invoice:ok", "Yes"), new("invoice:wrong", "No")],
    ReplyToMessageId = message.MessageId,
});
```

- A long text is split at a paragraph, a line or a sentence. A caption that is too long becomes a message of its own.
- A location is possible on Telegram and WhatsApp.
- A pressed button arrives as an `IncomingMessage` with a `ButtonId`. On Telegram, call `AnswerButtonAsync`, or the customer sees it loading.
- `TelegramMessage` adds formatting and rows of buttons, `WhatsAppMessage` adds templates and other interactive messages.

`ChannelException.Failure` says what to do:

| Failure | What to do |
|---|---|
| `NotReached` | Nothing was sent. Try again. |
| `RateLimited` | Wait before you try again: `RetryAfter` when the platform says how long, otherwise longer each time. |
| `ReplyWindowClosed` | On WhatsApp, send a template. Otherwise wait until the customer writes. |
| `OutcomeUnknown` | **The message may have arrived.** Sending it again can send it twice, so show it to a person or let it be. |
| `RecipientUnavailable` | The person blocked you, never started the bot, or isn't on WhatsApp. Stop writing to them. |
| `InvalidMessage`, `Refused` | The message is not possible. Sending it again doesn't help. |
| `InvalidCredentials` | Check the token and its permissions. |

When a long message fails halfway, `SentMessageIds` holds the parts that were sent. The library never sends anything twice by itself.

## Files from customers

```csharp
foreach (var file in message.Files)
{
    var download = await bot.DownloadAsync(file, maxBytes: 5_000_000);
}
```

Telegram lets a bot download up to 20 MB. WhatsApp allows 100 MB and keeps a file for 7 days. On
Messenger and Instagram the limit here is 25 MB, and the address of a file soon stops working. The type and the name are what the sender claims: check the content, and never use the name as
a path. `ShahAgent.Documents` can read the text of a PDF or an Office file.

## What your app must do

- **Treat everything in a message as text from a stranger**, also the name of the sender and the id of a button. It can try to give your
  model instructions. Decide in code what a person may see or change, for example with the rules of `ShahAgent.Agents`.
- **Limit the messages of each sender.** Every answer costs AI tokens.
- **Use `SharedContact.PhoneNumber` to find a customer only when `IsSender` is true.** Otherwise it can be anybody's number.
  `WasRequested` is no proof either.
- **Be careful in groups** (`IsGroup`): everyone there reads the answer.
- **Keep the bot token out of your logs.** Telegram's addresses contain it. The library's own HTTP client logs nothing, but a client from
  `IHttpClientFactory` and HTTP tracing write down addresses.
