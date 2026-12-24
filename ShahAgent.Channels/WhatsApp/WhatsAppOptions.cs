using System.Text.Json;

namespace ShahAgent.Channels;

public sealed class WhatsAppOptions
{
    /// <summary>Meta's id of your number, not the number itself.</summary>
    public required string PhoneNumberId { get; init; }

    /// <summary>Called for each request, so you can renew the token. Use one of a system user: those of the test page end after a day.</summary>
    public required Func<CancellationToken, ValueTask<string>> AccessToken { get; init; }

    /// <summary>From the settings of the Meta app. It proves that a webhook call comes from Meta.</summary>
    public required string AppSecret { get; init; }

    /// <summary>A random text you choose and also enter in the Meta app. See <see cref="WhatsAppChannel.AnswerVerification"/>.</summary>
    public required string VerifyToken { get; init; }

    /// <summary>
    /// The button that opens the menu, for example <c>Choose</c>, in the language of your customers and with at most 20 characters. Without
    /// it, a message can have at most 3 buttons.
    /// </summary>
    public string? MenuTitle { get; init; }

    public string ApiVersion { get; init; } = "v27.0";

    /// <summary>Change it only for tests: it receives the access token.</summary>
    public Uri ApiBaseUrl { get; init; } = new("https://graph.facebook.com");
}

/// <summary>What only WhatsApp can do.</summary>
public sealed record WhatsAppMessage : OutgoingMessage
{
    /// <summary>The only thing that can be sent when the <see cref="ReplyWindow"/> is closed. Meta charges for most templates.</summary>
    public WhatsAppTemplate? Template { get; init; }

    /// <summary>Any other interactive message, such as a form or a product, exactly as Meta describes it.</summary>
    public JsonElement? Interactive { get; init; }

    /// <summary>Whether a link shows a preview. By default it does.</summary>
    public bool LinkPreview { get; init; } = true;

    /// <summary>Comes back with each <see cref="MessageStatus"/>. Up to 512 characters.</summary>
    public string? CallbackData { get; init; }

    /// <summary>
    /// A message with a button that shares the person's own number, for people who hide it. The answer is a <see cref="SharedContact"/>
    /// with <see cref="SharedContact.WasRequested"/>.
    /// </summary>
    public static WhatsAppMessage AskForPhoneNumber(string text) => new()
    {
        Interactive = JsonSerializer.SerializeToElement(new
        {
            type = "request_contact_info",
            body = new { text },
            action = new { name = "request_contact_info" },
        }),
    };
}

/// <summary>A message Meta has approved, for example a reminder.</summary>
/// <param name="Language">As it was approved, for example <c>az</c> or <c>en_US</c>.</param>
public sealed record WhatsAppTemplate(string Name, string Language)
{
    /// <summary>The values for <c>{{1}}</c>, <c>{{2}}</c>... in the text. Line breaks become spaces, because Meta refuses them.</summary>
    public IReadOnlyList<string> TextValues { get; init; } = [];

    /// <summary>Everything else, such as a picture on top, as Meta's <c>components</c>. Used instead of <see cref="TextValues"/>.</summary>
    public JsonElement? Components { get; init; }
}
