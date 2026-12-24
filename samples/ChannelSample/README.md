# ChannelSample

A small web app: a shop's assistant that answers customers on Telegram, WhatsApp, Messenger and Instagram with the same code. It uses the packed
`ShahAgent.Channels` and `ShahAgent.Agents` packages, not the projects, so it works the way another app would. It isn't in the solution,
because it needs the packages built first.

## Run it without keys

From the root of the repository, build the packages:

```powershell
dotnet pack ShahAgent.Agents -c Release -o artifacts/packages
dotnet pack ShahAgent.Channels -c Release -o artifacts/packages
cd samples/ChannelSample
```

This plays recorded messages of made-up customers. They reach the app over HTTP and with a signature, as real ones do:

```powershell
dotnet run -- --offline
```

| What happens | What to look for |
|---|---|
| Aysel asks for her order 1042 on WhatsApp | She gets it: WhatsApp confirms her phone number |
| The same call arrives again | Nothing is sent twice |
| Aysel asks for order 2001 | Refused in code: it belongs to someone else |
| A call without Meta's signature | Refused with 401 |
| Omar asks on Telegram | Telegram doesn't show his number, so he has to share his own contact first |
| Tural asks on Instagram | He can't prove his number there, so he sees no orders |

## Run it with real messages

The platforms must be able to reach your computer, so you need a public https address for port 5000. A tunnel gives you one, for example
`cloudflared tunnel --url http://localhost:5000`. Set the keys as environment variables, never in a file of the repository. You can start with
one platform.

Set `OPENAI_API_KEY` for a real model: it gets the customer's messages. Without it, a script answers by keywords.

### Telegram

1. Write `/newbot` to [@BotFather](https://t.me/BotFather). It gives you the token.
2. Set `TELEGRAM_BOT_TOKEN`, and set `PUBLIC_URL` to your public address.
3. Start the app with `dotnet run`. It registers the address with Telegram.
4. Open your bot and press Start.

### WhatsApp

1. Create an app at [developers.facebook.com](https://developers.facebook.com/apps) and add WhatsApp to it. You get a free test number.
2. On the page for the API setup, add your own phone as a recipient. The test number can write only to numbers in that list.
3. Set `WHATSAPP_PHONE_NUMBER_ID` and `WHATSAPP_ACCESS_TOKEN` from the same page. That token ends after a day.
4. Set `META_APP_SECRET` from the basic settings of the app, and `META_VERIFY_TOKEN` to a long random text of your own.
5. Start the app with `dotnet run`.
6. In the WhatsApp configuration, enter `<your public address>/whatsapp` and your verify token, and subscribe to `messages`.
7. Write to the test number.

Set `MY_PHONE` to your own number with its country code, and order 1042 is yours. Then ask where it is.

### Messenger and Instagram

1. In the same Meta app, add Messenger or Instagram, connect your page or professional account, and create its access token.
2. Set the keys below, and `META_VERIFY_TOKEN` as for WhatsApp. Start the app.
3. Enter `<your public address>/messenger` or `/instagram` with your verify token, and subscribe to `messages` and `messaging_postbacks`.
   Also switch on the subscription of the page or account itself.
4. Write to the page or account from another one. Until Meta has approved your app, that person needs a role in it.

## Settings

| Environment variable | What it is |
|---|---|
| `TELEGRAM_BOT_TOKEN` | Turns Telegram on. Needs `PUBLIC_URL` |
| `PUBLIC_URL` | The https address of this app, for example `https://shop.example` |
| `WHATSAPP_PHONE_NUMBER_ID` | Turns WhatsApp on. It is Meta's id, not the number. Needs the next three |
| `WHATSAPP_ACCESS_TOKEN`, `META_APP_SECRET`, `META_VERIFY_TOKEN` | See above |
| `MESSENGER_PAGE_ID`, `MESSENGER_ACCESS_TOKEN` | Turns Messenger on. Also needs `META_APP_SECRET` and `META_VERIFY_TOKEN` |
| `INSTAGRAM_USER_ID`, `INSTAGRAM_ACCESS_TOKEN`, `INSTAGRAM_APP_SECRET` | Turns Instagram on. The Instagram app has its own secret. Also needs `META_VERIFY_TOKEN` |
| `OPENAI_API_KEY`, `OPENAI_BASE_URL`, `CHAT_MODEL` | The model, as in [RagSample](../RagSample/README.md#settings) |
| `MY_PHONE` | Whose order 1042 is |

## No answer?

- Is the public address still the same? Most free tunnels change it on each start. Restart the app for Telegram, and change it in the Meta app.
- The app writes failed messages to the console. `InvalidCredentials` on WhatsApp usually means that the token has ended.
- WhatsApp: did you subscribe to `messages`, and is your phone in the list of recipients?

## Where to look in the code

- `Program.cs`: the channels, and one endpoint method for all platforms
- `Inbox.cs`: skips repeated calls and answers in the background
- `CustomerService.cs`: who gets an answer, buttons, the limit per person, and when sending again is safe
- `Assistant.cs`: the model, its tools, and the rule that customers see only their own orders
- `RecordedPlatforms.cs`: only for `--offline`

## Before you build on it

This app forgets everything when it stops, also messages it has not answered yet. A real app stores each event before it answers the call,
finds repeated ones with a unique index, and keeps the conversations. It also needs a way to hand a customer over to a person, and on WhatsApp
a template for messages after 24 hours.

If you pack the same version again, NuGet keeps using its cached copy: see [RagSample](../RagSample/README.md#settings).
