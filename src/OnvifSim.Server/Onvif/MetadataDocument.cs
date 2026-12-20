using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using OnvifSim.Analytics;
using OnvifSim.Geometry;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif.Events;
using OnvifSim.Onvif.Services;
using OnvifSim.Onvif.Soap;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.World;
using SchemaFrame = OnvifSim.Onvif.Wsdl.Frame;

namespace OnvifSim.Onvif;

// An object of a radar document: the ground-truth object, the integer ObjectId a radar session gave
// it, and the box of its drawn marker in normalized frame coordinates.
public sealed record RadarDocumentObject(int ObjectId, GroundTruthObject Object, FrameBox Box);

// One metadata document: a camera's (tt:MetadataStream, ONVIF Streaming spec 5.1.2.1) with the people
// and cars its analytics sees and where its PTZ head is, or a radar's publishing ground truth for
// the whole world. Boxes are in normalized frame coordinates, so no Transformation is needed; the
// class is given both ways the schema allows, ClassCandidate for older clients and Type, which ONVIF
// recommends now. Both writers share the box, class and number helpers so the structure cannot drift.
public static class MetadataDocument
{
    private static readonly DateTimeOffset SampleTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly XmlSerializer PtzStatusSerializer =
        new(typeof(PTZStatus), new XmlRootAttribute("PTZStatus") { Namespace = OnvifNamespaces.Schema });

    private static readonly XmlSerializer FrameSerializer =
        new(typeof(SchemaFrame), new XmlRootAttribute("Frame") { Namespace = OnvifNamespaces.Schema });

    // Only tt, which the document has declared already: the serializer would declare every prefix it is given.
    private static readonly XmlSerializerNamespaces SchemaPrefix = new([new XmlQualifiedName("tt", OnvifNamespaces.Schema)]);

    private static readonly XmlWriterSettings Settings = new() { Encoding = new UTF8Encoding(false), Indent = false };

    public static byte[] Write(AnalyticsFrame frame)
    {
        var camera = frame.Camera;
        var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, Settings))
        {
            const string tt = OnvifNamespaces.Schema;
            writer.WriteStartDocument();
            writer.WriteStartElement("tt", "MetadataStream", tt);
            if (camera.Metadata.Analytics)
            {
                writer.WriteStartElement("VideoAnalytics", tt);
                writer.WriteStartElement("Frame", tt);
                writer.WriteAttributeString("UtcTime", UtcTime(frame.UtcTime));
                foreach (var obj in frame.Objects) WriteObject(writer, obj);
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
            if (camera.Metadata.PtzStatus && frame.Ptz is { } head && camera.Ptz is { } limits)
            {
                writer.WriteStartElement("PTZ", tt);
                PtzStatusSerializer.Serialize(writer, CameraPtz.Status(limits, head, frame.UtcTime.UtcDateTime), SchemaPrefix);
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }
        return buffer.ToArray();
    }

    // A radar's document: every object of the frame with its world UUID, and the objects that left.
    public static byte[] WriteRadar(
        DateTimeOffset utcTime, IReadOnlyList<RadarDocumentObject> objects, IReadOnlyList<GroundTruthDeletion>? deleted = null)
    {
        var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, Settings))
        {
            const string tt = OnvifNamespaces.Schema;
            writer.WriteStartDocument();
            writer.WriteStartElement("tt", "MetadataStream", tt);
            writer.WriteAttributeString("xmlns", "ons", null, OnvifNamespaces.Extension);
            writer.WriteStartElement("VideoAnalytics", tt);
            writer.WriteStartElement("Frame", tt);
            writer.WriteAttributeString("UtcTime", UtcTime(utcTime));
            foreach (var obj in objects) WriteRadarObject(writer, obj);
            if (deleted is { Count: > 0 })
            {
                writer.WriteStartElement("ObjectTree", tt);
                foreach (var gone in deleted)
                {
                    writer.WriteStartElement("Delete", tt);
                    writer.WriteAttributeString("ObjectId", gone.ObjectId.ToString(CultureInfo.InvariantCulture));
                    writer.WriteAttributeString("UUID", gone.Uuid);
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        return buffer.ToArray();
    }

    // A radar's metadata document carrying Media events (Profile M metadata stream): tt:MetadataStream
    // with one tt:Event per notification, each a wsnt:NotificationMessage as in the Event service.
    public static byte[] WriteRadarEvents(IReadOnlyList<NotificationMessageHolderType> notifications)
    {
        const string tt = OnvifNamespaces.Schema;
        const string wsnt = "http://docs.oasis-open.org/wsn/b-2";
        var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, Settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("tt", "MetadataStream", tt);
            writer.WriteAttributeString("xmlns", "wsnt", null, wsnt);
            writer.WriteAttributeString("xmlns", "tns1", null, MotionEvents.TopicsNamespace);
            foreach (var notification in notifications)
            {
                writer.WriteStartElement("Event", tt);
                WriteNotification(writer, notification);
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }
        return buffer.ToArray();
    }

    private static void WriteNotification(XmlWriter writer, NotificationMessageHolderType notification)
    {
        const string wsnt = "http://docs.oasis-open.org/wsn/b-2";
        writer.WriteStartElement("wsnt", "NotificationMessage", wsnt);
        if (notification.Topic is { } topic)
        {
            writer.WriteStartElement("wsnt", "Topic", wsnt);
            if (!string.IsNullOrEmpty(topic.Dialect)) writer.WriteAttributeString("Dialect", topic.Dialect);
            string text = topic.Any is { } nodes ? string.Concat(nodes.Select(n => n.InnerText)) : "";
            writer.WriteString(text);
            writer.WriteEndElement();
        }
        if (notification.Message is { } message)
        {
            writer.WriteStartElement("wsnt", "Message", wsnt);
            message.WriteTo(writer);
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
    }

    // The deterministic sample frame GetSupportedMetadata returns: one person and one vehicle, built
    // by the same writer as the stream.
    public static byte[] WriteSampleFrame() => WriteRadar(SampleTime,
    [
        new RadarDocumentObject(1,
            new GroundTruthObject("walker-1", GroundTruthClass.Person,
                new Vec3(-10, 0, 0), new Vec3(1.4f, 0, 0), new Orientation3D(90, 0, 0),
                PersonMesh.Dimensions(1.75f), new GeoPosition(39.2, -77.35, 0))
            {
                TrueHeading = 90, CourseOverGround = 90, HeightAboveGround = 0,
            },
            new FrameBox(-0.2f, -0.1f, -0.18f, -0.05f)),
        new RadarDocumentObject(2,
            new GroundTruthObject("vehicle-1", GroundTruthClass.Vehicle,
                new Vec3(10, 0, 0), new Vec3(8, 0, 0), new Orientation3D(90, 0, 0),
                new Vec3(1.8f, 1.45f, 4.4f), new GeoPosition(39.2, -77.35, 0))
            {
                TrueHeading = 90, CourseOverGround = 90, HeightAboveGround = 0,
            },
            new FrameBox(0.1f, 0.05f, 0.12f, 0.09f)),
    ]);

    // The tt:Frame of the sample frame, for the Analytics service's MetadataInfo.
    public static SchemaFrame SampleFrame()
    {
        var document = XDocument.Parse(Encoding.UTF8.GetString(WriteSampleFrame()));
        var frame = document.Descendants(XName.Get("Frame", OnvifNamespaces.Schema)).Single();
        return (SchemaFrame)FrameSerializer.Deserialize(frame.CreateReader())!;
    }

    private static void WriteObject(XmlWriter writer, TrackedObject obj)
    {
        const string tt = OnvifNamespaces.Schema;
        writer.WriteStartElement("Object", tt);
        writer.WriteAttributeString("ObjectId", obj.ObjectId.ToString(CultureInfo.InvariantCulture));
        // The world id is the authoritative identity; the integer ObjectId is the camera tracker's.
        writer.WriteAttributeString("UUID", obj.ObjectKey);
        writer.WriteStartElement("Appearance", tt);
        WriteShape(writer, obj.Box);
        var (candidate, type) = obj.Kind switch
        {
            DetectionKind.Vehicle => ("Vehicle", "Vehicle"),
            DetectionKind.Aircraft => ("Other", "Aircraft"),
            DetectionKind.Drone => ("Other", "Drone"),
            _ => ("Human", "Human"),
        };
        WriteClass(writer, candidate, type);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteRadarObject(XmlWriter writer, RadarDocumentObject obj)
    {
        const string tt = OnvifNamespaces.Schema;
        const string ons = OnvifNamespaces.Extension;
        var truth = obj.Object;
        writer.WriteStartElement("Object", tt);
        writer.WriteAttributeString("ObjectId", obj.ObjectId.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("UUID", truth.Id);

        writer.WriteStartElement("Appearance", tt);
        WriteShape(writer, obj.Box);
        // The metadata schema's ClassCandidate Type enumeration spells the vehicle value "Vehical" and
        // has no aircraft class, so aircraft use "Other"; tt:Type (a free string) carries the proper
        // class name, matching the camera's.
        var (candidate, type) = truth.Class switch
        {
            GroundTruthClass.Vehicle => ("Vehical", "Vehicle"),
            GroundTruthClass.Aircraft => ("Other", "Aircraft"),
            GroundTruthClass.Drone => ("Other", "Drone"),
            _ => ("Human", "Human"),
        };
        WriteClass(writer, candidate, type);

        writer.WriteStartElement("Extension", tt);
        writer.WriteStartElement("ons", "GroundTruth", ons);
        WriteVec(writer, ons, "Position", truth.Position);
        WriteVec(writer, ons, "Velocity", truth.Velocity);
        writer.WriteStartElement("ons", "Dimensions", ons);
        writer.WriteAttributeString("width", Number(truth.Dimensions.X));
        writer.WriteAttributeString("height", Number(truth.Dimensions.Y));
        writer.WriteAttributeString("depth", Number(truth.Dimensions.Z));
        writer.WriteEndElement();
        writer.WriteStartElement("ons", "Orientation", ons);
        writer.WriteAttributeString("yaw", Number(truth.Orientation.Yaw));
        writer.WriteAttributeString("pitch", Number(truth.Orientation.Pitch));
        writer.WriteAttributeString("roll", Number(truth.Orientation.Roll));
        writer.WriteEndElement();
        WriteMeasurement(writer, ons, "TrueHeading", truth.TrueHeading, "deg", "trueNorth");
        if (truth.CourseOverGround is { } course)
            WriteMeasurement(writer, ons, "CourseOverGround", course, "deg", "trueNorth");
        WriteMeasurement(writer, ons, "HeightAboveGround", truth.HeightAboveGround, "m", "terrain");
        WriteMeasurement(writer, ons, "VerticalSpeed", truth.VerticalSpeed, "m/s", "up");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("GeoLocation", tt);
        writer.WriteAttributeString("lat", Geo(truth.Geo.Latitude));
        writer.WriteAttributeString("lon", Geo(truth.Geo.Longitude));
        writer.WriteAttributeString("elevation", Number((float)truth.Geo.Elevation));
        writer.WriteEndElement();
        writer.WriteEndElement(); // Appearance

        writer.WriteStartElement("Behaviour", tt);
        writer.WriteElementString("Speed", tt, Number(truth.Speed));
        if (truth.Direction is { } direction)
        {
            writer.WriteStartElement("Direction", tt);
            if (direction.Yaw is { } yaw) writer.WriteAttributeString("yaw", Number(yaw));
            if (direction.Pitch is { } pitch) writer.WriteAttributeString("pitch", Number(pitch));
            writer.WriteEndElement();
        }
        writer.WriteEndElement();

        writer.WriteEndElement(); // Object
    }

    private static void WriteShape(XmlWriter writer, FrameBox box)
    {
        const string tt = OnvifNamespaces.Schema;
        writer.WriteStartElement("Shape", tt);
        writer.WriteStartElement("BoundingBox", tt);
        writer.WriteAttributeString("left", Number(box.Left));
        writer.WriteAttributeString("top", Number(box.Top));
        writer.WriteAttributeString("right", Number(box.Right));
        writer.WriteAttributeString("bottom", Number(box.Bottom));
        writer.WriteEndElement();
        writer.WriteStartElement("CenterOfGravity", tt);
        writer.WriteAttributeString("x", Number(box.CenterX));
        writer.WriteAttributeString("y", Number(box.CenterY));
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteClass(XmlWriter writer, string candidate, string type)
    {
        const string tt = OnvifNamespaces.Schema;
        writer.WriteStartElement("Class", tt);
        writer.WriteStartElement("ClassCandidate", tt);
        writer.WriteElementString("Type", tt, candidate);
        writer.WriteElementString("Likelihood", tt, "1");
        writer.WriteEndElement();
        writer.WriteStartElement("Type", tt);
        writer.WriteAttributeString("Likelihood", "1");
        writer.WriteString(type);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteVec(XmlWriter writer, string ns, string name, Vec3 v)
    {
        writer.WriteStartElement("ons", name, ns);
        writer.WriteAttributeString("x", Number(v.X));
        writer.WriteAttributeString("y", Number(v.Y));
        writer.WriteAttributeString("z", Number(v.Z));
        writer.WriteEndElement();
    }

    // A scalar measurement of the vendor ground-truth extension with its unit and reference in the
    // document itself, so a client cannot read metres as feet or a world angle as a true azimuth.
    private static void WriteMeasurement(XmlWriter writer, string ns, string name, float value, string unit, string reference)
    {
        writer.WriteStartElement("ons", name, ns);
        writer.WriteAttributeString("unit", unit);
        writer.WriteAttributeString("reference", reference);
        writer.WriteString(Number(value));
        writer.WriteEndElement();
    }

    private static string UtcTime(DateTimeOffset utcTime) =>
        utcTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    // Three decimals: the frame is 2 units wide, so a thousandth is about a pixel at the widest frame (2040).
    private static string Number(float value) => MathF.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private static string Geo(double value) => value.ToString("0.##########", CultureInfo.InvariantCulture);
}
