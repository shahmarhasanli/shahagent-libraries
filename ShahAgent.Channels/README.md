# ShahAgent.Channels

Receives and sends customer messages for an AI assistant. Every platform uses the same types, so the code that answers doesn't care where
a message came from. It works with Telegram today. WhatsApp is next.

The library stores nothing. Conversations, contacts and keys stay in your app.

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
    await bot.SendTypingAsync(message.ReplyTo);
    await bot.SendAsync(message.ReplyTo, OutgoingMessage.FromText(await assistant.AnswerAsync(text)));
}
```

- **Answer the webhook call at once and do the work later.** Telegram sends a call again when it gets no answer in time.
- **Skip an `Id` you have already handled**, together with the `AccountId`. Otherwise a repeated call is answered twice.
- An edit is an `EditedMessage`, not an `IncomingMessage`, so a corrected typo doesn't start a second answer.
- An `UnknownEvent` is something the library doesn't read. `Raw` always holds what the platform sent.
- A bot can't write first. The person has to start it.
- No messages arrive? `GetWebhookInfoAsync` shows the last error Telegram got from your server.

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
- A pressed button arrives as an `IncomingMessage` with a `ButtonId`. Call `AnswerButtonAsync`, or the customer sees the button loading.
- `TelegramMessage` adds formatting and rows of buttons.

`ChannelException.Failure` says what to do:

| Failure | What to do |
|---|---|
| `NotReached` | Nothing was sent. Try again. |
| `RateLimited` | Try again after `RetryAfter`. |
| `OutcomeUnknown` | **The message may have arrived.** Sending it again can send it twice, so show it to a person or let it be. |
| `RecipientUnavailable` | The person blocked the bot or never started it. Stop writing to them. |
| `InvalidMessage`, `Refused` | The message is not possible. Sending it again doesn't help. |
| `InvalidCredentials` | Check the bot token. |

When a long message fails halfway, `SentMessageIds` holds the parts that were sent. The library never sends anything twice by itself.

## Files from customers

```csharp
foreach (var file in message.Files)
{
    var download = await bot.DownloadAsync(file, maxBytes: 5_000_000);
}
```

Telegram lets a bot download up to 20 MB. The type and the name are what the sender claims: check the content, and never use the name as
a path. `ShahAgent.Documents` can read the text of a PDF or an Office file.

## What your app must do

- **Treat everything in a message as text from a stranger**, also the name of the sender and the id of a button. It can try to give your
  model instructions. Decide in code what a person may see or change, for example with the rules of `ShahAgent.Agents`.
- **Limit the messages of each sender.** Every answer costs AI tokens.
- **Use `SharedContact.PhoneNumber` to find a customer only when `IsSender` is true.** Otherwise it can be anybody's number.
- **Be careful in groups** (`IsGroup`): everyone there reads the answer.
- **Keep the bot token out of your logs.** Telegram's addresses contain it. The library's own HTTP client logs nothing, but a client from
  `IHttpClientFactory` and HTTP tracing write down addresses.
