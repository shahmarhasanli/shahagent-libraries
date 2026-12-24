using System.Collections.Concurrent;
using System.Threading.Channels;

using ShahAgent.Channels;

/// <summary>
/// Takes the events of all platforms and answers them in the background, because a platform sends a call again when it waits too long.
/// It keeps everything in memory: a real app stores the events first, or it loses them when it stops.
/// </summary>
internal sealed class Inbox(CustomerService service, ILogger<Inbox> logger) : BackgroundService
{
    private readonly Channel<ChannelEvent> _queue = Channel.CreateUnbounded<ChannelEvent>();
    private readonly ConcurrentDictionary<(string, string, string), byte> _known = new();
    private int _waiting;

    public bool IsEmpty => Volatile.Read(ref _waiting) == 0;

    public void Add(IEnumerable<ChannelEvent> events)
    {
        foreach (var item in events)
        {
            // Platforms repeat calls. A real app uses a unique index in its database for this.
            if (_known.TryAdd((item.Channel, item.AccountId, item.Id), 0))
            {
                Interlocked.Increment(ref _waiting);
                _queue.Writer.TryWrite(item);
            }
        }
    }

    // One after the other, which keeps the order. A real app answers several customers at once, but each one's messages in order.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await service.HandleAsync(item, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Without the message's text or the person: logs are read by more people than chats.
                logger.LogError(ex, "Event {Id} from {Channel} could not be handled.", item.Id, item.Channel);
            }
            finally
            {
                Interlocked.Decrement(ref _waiting);
            }
        }
    }
}
