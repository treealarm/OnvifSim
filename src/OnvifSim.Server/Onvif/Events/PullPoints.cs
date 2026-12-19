using System.Collections.Concurrent;
using OnvifSim.Analytics;
using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.World;

namespace OnvifSim.Onvif.Events;

// Every device's pull point subscriptions (cameras and, since M8, radars). A subscription lives until
// its termination time, which Renew and every PullMessages move on; one that runs out is dropped
// within SweepInterval, and its camera's analytics stop when nothing else needs them. A radar has no
// motion or device events, only the Media profile/configuration notifications published to it.
public sealed class PullPoints : IDisposable
{
    public const int MaxPerDevice = 10;
    // What a subscription lives without an InitialTerminationTime, and the most it may ask for.
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, PullPoint> _subscriptions = new();
    private readonly AnalyticsManager _analytics;
    private readonly WorldStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ITimer _sweep;

    public PullPoints(AnalyticsManager analytics, WorldStore store, TimeProvider time, ILogger<PullPoints> logger)
    {
        _analytics = analytics;
        _store = store;
        _time = time;
        _logger = logger;
        _sweep = time.CreateTimer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    public TimeProvider Time => _time;

    public PullPoint Create(string deviceId, FilterType? filter, TimeSpan lifetime)
    {
        var world = _store.Current;
        bool isCamera = world.Cameras.Any(c => string.Equals(c.Id, deviceId, StringComparison.OrdinalIgnoreCase));
        bool isRadar = !isCamera && world.Radars.Any(r => string.Equals(r.Id, deviceId, StringComparison.OrdinalIgnoreCase));
        if (!isCamera && !isRadar) throw OnvifFault.InvalidArgValue($"No device '{deviceId}'.");
        if (_subscriptions.Values.Count(s => s.DeviceId == deviceId) >= MaxPerDevice)
            throw new OnvifFault(false, ["Action", "SubscribeCreationFailed"], $"The device keeps at most {MaxPerDevice} pull points.");
        CameraAnalytics? analytics = null;
        if (isCamera)
            analytics = _analytics.Get(deviceId) ?? throw OnvifFault.InvalidArgValue($"No camera '{deviceId}'.");
        var subscription = new PullPoint(deviceId, TopicFilter.Of(filter), lifetime, analytics, _time, _store);
        _subscriptions[subscription.Id] = subscription;
        _logger.LogInformation("Device {Device}: pull point {Subscription} until {Termination:u}", deviceId, subscription.Id, subscription.TerminationTime);
        return subscription;
    }

    // The device's subscription with the id the request addressed; ResourceUnknown otherwise, which
    // tells a client to subscribe again.
    public PullPoint Find(string deviceId, string? id) =>
        id != null && _subscriptions.TryGetValue(id, out var subscription) && subscription.DeviceId == deviceId
            ? subscription
            : throw new OnvifFault(true, ["InvalidArgVal", "ResourceUnknown"], $"No subscription '{id}'.");

    public void Remove(PullPoint subscription)
    {
        if (!_subscriptions.TryRemove(subscription.Id, out _)) return;
        subscription.Dispose();
        _logger.LogInformation("Device {Device}: pull point {Subscription} ended", subscription.DeviceId, subscription.Id);
    }

    // Removes every subscription of one device (SystemReboot): a restarted device loses its pull points.
    public void RemoveAll(string deviceId)
    {
        foreach (var subscription in _subscriptions.Values
            .Where(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)).ToList())
            Remove(subscription);
    }

    // Publishes a notification to every subscription of the device whose filter accepts the topic.
    public void Publish(string deviceId, string topic, NotificationMessageHolderType notification)
    {
        foreach (var subscription in _subscriptions.Values
            .Where(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)).ToList())
            subscription.Notify(topic, notification);
    }

    // A requested lifetime (InitialTerminationTime, Renew's TerminationTime): an xs:duration or an
    // absolute xs:dateTime, kept within MaxLifetime.
    public TimeSpan LifetimeOf(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return DefaultLifetime;
        TimeSpan lifetime;
        try
        {
            lifetime = requested.TrimStart().StartsWith('P')
                ? System.Xml.XmlConvert.ToTimeSpan(requested.Trim())
                : System.Xml.XmlConvert.ToDateTimeOffset(requested.Trim()) - _time.GetUtcNow();
        }
        catch (FormatException)
        {
            throw new OnvifFault(true, ["InvalidArgVal", "UnacceptableInitialTerminationTime"], $"'{requested}' is neither a duration nor a time.");
        }
        if (lifetime <= TimeSpan.Zero)
            throw new OnvifFault(true, ["InvalidArgVal", "UnacceptableInitialTerminationTime"], $"'{requested}' is already past.");
        return lifetime < MaxLifetime ? lifetime : MaxLifetime;
    }

    public void Dispose()
    {
        _sweep.Dispose();
        foreach (var subscription in _subscriptions.Values) Remove(subscription);
    }

    private void Sweep()
    {
        var now = _time.GetUtcNow();
        foreach (var subscription in _subscriptions.Values)
            if (subscription.TerminationTime <= now) Remove(subscription);
    }
}
