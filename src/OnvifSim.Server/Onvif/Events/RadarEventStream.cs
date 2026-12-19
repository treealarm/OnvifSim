using System.Threading.Channels;
using OnvifSim.Onvif.Wsdl;

namespace OnvifSim.Onvif.Events;

// Broadcasts a radar's Media events to its metadata-track subscribers. A pull point and an RTSP
// metadata track are independent consumers of the same events: the metadata track applies the
// metadata configuration's Events filter and sends the notification in a tt:Event document (Profile M
// metadata stream), while a pull point filters by its own subscription filter.
public sealed class RadarEventStream
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Channel<RadarEvent>>> _subscribers = new(StringComparer.OrdinalIgnoreCase);

    public Subscription Subscribe(string radarId)
    {
        var channel = Channel.CreateBounded<RadarEvent>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(radarId, out var list)) _subscribers[radarId] = list = [];
            list.Add(channel);
        }
        return new Subscription(this, radarId, channel);
    }

    public void Publish(string radarId, string topic, NotificationMessageHolderType notification, DateTimeOffset time)
    {
        List<Channel<RadarEvent>> targets;
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(radarId, out var list) || list.Count == 0) return;
            targets = [.. list];
        }
        var entry = new RadarEvent(topic, notification, time);
        foreach (var channel in targets) channel.Writer.TryWrite(entry);
    }

    private void Remove(string radarId, Channel<RadarEvent> channel)
    {
        lock (_gate)
        {
            if (_subscribers.TryGetValue(radarId, out var list))
            {
                list.Remove(channel);
                if (list.Count == 0) _subscribers.Remove(radarId);
            }
        }
        channel.Writer.TryComplete();
    }

    public sealed class Subscription(RadarEventStream owner, string radarId, Channel<RadarEvent> channel) : IDisposable
    {
        public ChannelReader<RadarEvent> Reader => channel.Reader;
        public void Dispose() => owner.Remove(radarId, channel);
    }
}

// One published Media event: its filterable topic name and the notification sent to consumers.
public sealed record RadarEvent(string Topic, NotificationMessageHolderType Notification, DateTimeOffset Time);
