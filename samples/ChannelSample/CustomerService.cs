using System.Collections.Concurrent;
using System.Threading.RateLimiting;

using ShahAgent.Channels;

/// <summary>Decides what happens with each event. The same code serves all platforms.</summary>
internal sealed class CustomerService(IEnumerable<IChannel> channels, Assistant assistant, ILogger<CustomerService> logger)
{
    private static readonly List<MessageButton> Choices = [new("order", "Where is my order?"), new("hours", "Opening hours")];

    // Every answer costs money, so one person can't ask without end.
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(sender =>
        RateLimitPartition.GetFixedWindowLimiter(sender, _ => new() { PermitLimit = 20, Window = TimeSpan.FromMinutes(10) }));

    private readonly ConcurrentDictionary<string, string> _phones = new();

    public async Task HandleAsync(ChannelEvent item, CancellationToken cancellationToken)
    {
        if (item is MessageStatus { State: MessageState.Failed } status)
        {
            logger.LogWarning("Message {Id} did not arrive: {Failure} ({Details})", status.MessageId, status.Failure, status.FailureDetails);
        }

        // Everyone in a group would read the answer, and two bots could talk to each other for ever.
        if (item is not IncomingMessage { IsGroup: false, Sender.IsBot: false } message)
        {
            return;
        }

        var channel = channels.FirstOrDefault(channel => channel.Name == item.Channel && channel.AccountId == item.AccountId);
        if (channel is null)
        {
            logger.LogWarning("There is no channel for account {Account} on {Channel}.", item.AccountId, item.Channel);
            return;
        }

        var sender = $"{message.Channel}:{message.AccountId}:{message.Sender.Id}";
        using var lease = _limiter.AttemptAcquire(sender);
        if (!lease.IsAcquired)
        {
            logger.LogWarning("A customer on {Channel} wrote too many messages.", item.Channel);
            return;
        }

        await ShowWorkingAsync(channel, message, cancellationToken);
        await SendAsync(channel, message.ReplyTo, await AnswerAsync(message, sender, cancellationToken), cancellationToken);
    }

    private async Task<OutgoingMessage> AnswerAsync(IncomingMessage message, string sender, CancellationToken cancellationToken)
    {
        if (message.Contacts.Count > 0)
        {
            // Without IsSender it can be anybody's number, and that person's orders.
            if (message.Contacts.FirstOrDefault(contact => contact.IsSender) is not { } own)
            {
                return OutgoingMessage.FromText("I can only use your own contact, not someone else's.");
            }

            _phones[sender] = Shop.Digits(own.PhoneNumber);
            return OutgoingMessage.FromText("Thank you. Which order is it about?");
        }

        return message switch
        {
            { ButtonId: "order" } => OutgoingMessage.FromText("Please write the number of your order."),
            { ButtonId: "hours" } => OutgoingMessage.FromText(Shop.OpeningHours),
            { Text: null } => OutgoingMessage.FromText("I can only read text. Please write to me."),
            // Telegram sends "/start" when a person opens the bot for the first time.
            { Text: "/start" or "Menu" or "menu" } => new OutgoingMessage { Text = "Hello! How can I help you?", Buttons = Choices },
            _ => OutgoingMessage.FromText(await AskAssistantAsync(
                sender,
                new Customer(message.Sender.PhoneNumber ?? _phones.GetValueOrDefault(sender), CanShareContact: message.Channel == "telegram"),
                message.Text,
                cancellationToken)),
        };
    }

    private async Task<string> AskAssistantAsync(string sender, Customer customer, string text, CancellationToken cancellationToken)
    {
        try
        {
            return await assistant.AnswerAsync(sender, customer, text, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "The model gave no answer.");
            return "Sorry, I can't answer right now. Please try again later.";
        }
    }

    private async Task SendAsync(IChannel channel, string to, OutgoingMessage answer, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await channel.SendAsync(to, answer, cancellationToken);
                return;
            }
            // Only when it is certain that nothing was sent. Everything else could reach the customer twice.
            catch (ChannelException ex) when (
                attempt < 3 && ex.SentMessageIds.Count == 0 && ex.Failure is ChannelFailure.NotReached or ChannelFailure.RateLimited)
            {
                await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(2 * attempt), cancellationToken);
            }
        }
    }

    private async Task ShowWorkingAsync(IChannel channel, IncomingMessage message, CancellationToken cancellationToken)
    {
        try
        {
            if (channel is TelegramChannel telegram && message.ButtonId is not null)
            {
                await telegram.AnswerButtonAsync(message, cancellationToken: cancellationToken);
            }

            await channel.ShowTypingAsync(message, cancellationToken);
        }
        catch (ChannelException ex)
        {
            logger.LogWarning("Typing could not be shown: {Failure}", ex.Failure); // Not a reason to leave the customer without an answer.
        }
    }
}
