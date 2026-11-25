using System.Threading.Channels;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Fans out committed library changes to a bounded number of browser streams on this process.</summary>
public sealed class LibraryEvents
{
    private const int MaxSubscribers = 16;
    private const int SubscriberCapacity = 32;
    private readonly Lock gate = new();
    private readonly HashSet<Subscription> subscriptions = [];

    /// <summary>Allocates a bounded buffer or rejects the stream when all slots are in use.</summary>
    public Subscription? TrySubscribe()
    {
        lock (gate)
        {
            if (subscriptions.Count >= MaxSubscribers)
            {
                return null;
            }
            var subscription = new Subscription(this);
            subscriptions.Add(subscription);
            return subscription;
        }
    }

    /// <summary>Notifies browsers that committed capture metadata is available.</summary>
    public void PublishCaptured(Guid itemId) => Publish(new LibraryEvent("item-captured", ItemId: itemId));

    /// <summary>Notifies browsers of a committed tier change.</summary>
    public void PublishPromoted(Guid itemId) => Publish(new LibraryEvent("item-promoted", ItemId: itemId));

    /// <summary>Notifies browsers only when a handler's output and completion have committed.</summary>
    public void PublishEnriched(EnrichmentPass pass, Guid targetId) => Publish(pass == EnrichmentPass.Local
        ? new LibraryEvent("local-enrichment-completed", AssetId: targetId)
        : new LibraryEvent("deep-enrichment-completed", ItemId: targetId));

    /// <summary>Writes without waiting for subscriber I/O or running subscriber code inline.</summary>
    private void Publish(LibraryEvent update)
    {
        lock (gate)
        {
            foreach (var subscription in subscriptions)
            {
                subscription.Push(update);
            }
        }
    }

    /// <summary>A disposable stream buffer that retains the newest updates when a reader falls behind.</summary>
    public sealed class Subscription(LibraryEvents owner) : IDisposable
    {
        private readonly Channel<LibraryEvent> channel = Channel.CreateBounded<LibraryEvent>(new BoundedChannelOptions(SubscriberCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });

        /// <summary>Reads events independently of capture and worker transactions.</summary>
        public ChannelReader<LibraryEvent> Reader => channel.Reader;

        /// <summary>Offers a committed event to the bounded buffer.</summary>
        internal void Push(LibraryEvent update) => channel.Writer.TryWrite(update);

        /// <inheritdoc />
        public void Dispose()
        {
            lock (owner.gate)
            {
                owner.subscriptions.Remove(this);
                channel.Writer.TryComplete();
            }
        }
    }
}

/// <summary>A live invalidation notice containing only the affected item or asset identity.</summary>
public sealed record LibraryEvent(string Name, Guid? ItemId = null, Guid? AssetId = null);
