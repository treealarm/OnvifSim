using System.Xml;
using OnvifSim.Onvif.Services;
using OnvifSim.Onvif.Wsdl;

namespace OnvifSim.Onvif.Events;

// The Media2 events a Profile M radar raises: a profile changed when configurations are added to
// or removed from it, and a configuration changed when one of its configurations is modified.
// Both are notifications (not property events): a subscriber gets them when they happen, with no
// initial state. The topic names and Source items are those of the Media2 Service Specification.
public static class MediaEvents
{
    public const string ProfileChangedTopic = "Media/ProfileChanged";
    public const string ConfigurationChangedTopic = "Media/ConfigurationChanged";

    public static NotificationMessageHolderType ProfileChanged(string profileToken, DateTimeOffset time)
    {
        var message = EventXml.Message(time, propertyOperation: null);
        EventXml.Items(message, "Source", [("Token", profileToken)]);
        return EventXml.Notification(ProfileChangedTopic, message);
    }

    public static NotificationMessageHolderType ConfigurationChanged(string token, string type, DateTimeOffset time)
    {
        var message = EventXml.Message(time, propertyOperation: null);
        EventXml.Items(message, "Source", [("Token", token), ("Type", type)]);
        return EventXml.Notification(ConfigurationChangedTopic, message);
    }

    // The tree of GetEventProperties for a radar: the Media topic with its two leaves.
    public static TopicSetType TopicSet()
    {
        var document = new XmlDocument();
        var media = EventXml.TopicRoot(document, "Media");
        EventXml.Leaf(document, media, "ProfileChanged",
            [("Token", "tt:ReferenceToken")], [], isProperty: false);
        EventXml.Leaf(document, media, "ConfigurationChanged",
            [("Token", "tt:ReferenceToken"), ("Type", "xs:string")], [], isProperty: false);
        return new TopicSetType { Any = [media] };
    }

    public static void PublishProfileChanged(OnvifRequestContext context, string profileToken)
    {
        if (!context.IsRadar) return;
        var time = context.PullPoints.Time.GetUtcNow();
        var notification = ProfileChanged(profileToken, time);
        context.PullPoints.Publish(context.Device.Id, ProfileChangedTopic, notification);
        context.RadarEvents.Publish(context.Device.Id, ProfileChangedTopic, notification, time);
    }

    public static void PublishConfigurationChanged(OnvifRequestContext context, string token, string type)
    {
        if (!context.IsRadar) return;
        var time = context.PullPoints.Time.GetUtcNow();
        var notification = ConfigurationChanged(token, type, time);
        context.PullPoints.Publish(context.Device.Id, ConfigurationChangedTopic, notification);
        context.RadarEvents.Publish(context.Device.Id, ConfigurationChangedTopic, notification, time);
    }
}
