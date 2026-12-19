using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using StbImageSharp;

namespace OnvifSim.Tests;

// Shared pieces of the radar stream tests: the official ONVIF 26.06 schema set for validating
// metadata documents, RTP/RTSP reading helpers and metadata document parsing.
internal static class RadarTestSupport
{
    public const string SchemaDirectory = "Schema/26.06";
    public const string SchemaEntry = "ver10/schema/metadatastream.xsd";
    public const string VideoTrack = "track1";
    public const string MetadataTrack = "track2";
    public const string ProfileToken = "Profile_1";
    public const string PersonId = "walker-1";
    public const string CarId = "car-1";

    public static readonly XNamespace Tt = "http://www.onvif.org/ver10/schema";
    public static readonly XNamespace Ons = "urn:onvifsim";
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly Lazy<XmlSchemaSet> SchemaSet = new(LoadSchema);

    public static void ValidateAgainstSchema(byte[] document) => ValidateAgainstSchema(Encoding.UTF8.GetString(document));

    public static void ValidateAgainstSchema(string xml)
    {
        var errors = new List<string>();
        var settings = new XmlReaderSettings
        {
            ValidationType = ValidationType.Schema,
            Schemas = SchemaSet.Value,
            DtdProcessing = DtdProcessing.Prohibit,
        };
        settings.ValidationEventHandler += (_, e) => errors.Add(e.Message);
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        while (reader.Read()) { }
        if (errors.Count > 0) throw new InvalidDataException("Not valid against the ONVIF metadata schema: " + string.Join("; ", errors));
    }

    public static XElement FrameOf(XDocument document) =>
        document.Root!.Element(Tt + "VideoAnalytics")!.Element(Tt + "Frame")!;

    public static DateTimeOffset UtcTimeOf(XElement frame) =>
        DateTimeOffset.ParseExact(frame.Attribute("UtcTime")!.Value, "yyyy-MM-ddTHH:mm:ss.fffZ",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static XElement GroundTruthOf(XElement obj) =>
        obj.Element(Tt + "Appearance")!.Element(Tt + "Extension")!.Element(Ons + "GroundTruth")!;

    public static string PacketXml(IReadOnlyList<byte[]> packets) =>
        Encoding.UTF8.GetString(packets.SelectMany(p => p[12..]).ToArray());

    public static XDocument ParseMetadata(IReadOnlyList<byte[]> packets) => XDocument.Parse(PacketXml(packets));

    public static ImageResult DecodeJpeg(IReadOnlyList<byte[]> packets) =>
        ImageResult.FromMemory(Rfc2435Reference.Depacketize(packets), ColorComponents.RedGreenBlue);

    // Reads complete RTP frames from an interleaved RTSP connection while keeping the packets of other
    // channels, so a test can watch video and metadata of one session without losing either.
    public sealed class InterleavedFrames(RtspTestClient client)
    {
        private readonly Dictionary<int, List<byte[]>> _partial = [];
        private readonly Dictionary<int, Queue<List<byte[]>>> _ready = [];

        public async Task<List<byte[]>> ReadFrameAsync(int channel)
        {
            if (_ready.TryGetValue(channel, out var ready) && ready.Count > 0) return ready.Dequeue();
            var pending = ReadAsync(channel);
            return await pending.WaitAsync(WaitTimeout);
        }

        private async Task<List<byte[]>> ReadAsync(int channel)
        {
            while (true)
            {
                var (packetChannel, data) = await client.ReadPacketAsync().WaitAsync(WaitTimeout);
                if ((packetChannel & 1) == 1) continue; // RTCP
                if (!_partial.TryGetValue(packetChannel, out var packets))
                {
                    packets = [];
                    _partial[packetChannel] = packets;
                }
                packets.Add(data);
                if ((data[1] & 0x80) == 0) continue;
                _partial[packetChannel] = [];
                if (packetChannel == channel) return packets;
                if (!_ready.TryGetValue(packetChannel, out var buffered))
                {
                    buffered = new Queue<List<byte[]>>();
                    _ready[packetChannel] = buffered;
                }
                buffered.Enqueue(packets);
            }
        }
    }

    // One RTSP client playing a radar's metadata track over TCP, with the first document already read.
    public sealed class MetadataClient : IAsyncDisposable
    {
        private readonly RtspTestClient _client;
        private readonly InterleavedFrames _frames;
        private readonly string _url;
        private readonly int _channel;

        private MetadataClient(RtspTestClient client, string url, string sessionId, int channel)
        {
            _client = client;
            _url = url;
            SessionId = sessionId;
            _channel = channel;
            _frames = new InterleavedFrames(client);
        }

        public string SessionId { get; }
        public List<byte[]> Document { get; set; } = [];

        public static async Task<MetadataClient> PlayAsync(int port, string path, int channel = 0)
        {
            var client = await RtspTestClient.ConnectAsync(port);
            var setup = await client.RequestAsync("SETUP", RtspTestClient.Url(port, $"{path}/{MetadataTrack}"),
                ("Transport", $"RTP/AVP/TCP;unicast;interleaved={channel}-{channel + 1}"));
            Assert.Equal(200, setup.Status);
            string url = RtspTestClient.Url(port, path);
            Assert.Equal(200, (await client.RequestAsync("PLAY", url, ("Session", setup.SessionId!))).Status);
            var metadata = new MetadataClient(client, url, setup.SessionId!, channel);
            metadata.Document = await metadata.NextDocumentAsync().WaitAsync(WaitTimeout);
            return metadata;
        }

        public Task<List<byte[]>> NextDocumentAsync() => _frames.ReadFrameAsync(_channel);

        public async ValueTask DisposeAsync()
        {
            try { await _client.RequestAsync("TEARDOWN", _url, ("Session", SessionId)); }
            catch (Exception) { }
            await _client.DisposeAsync();
        }
    }

    private static XmlSchemaSet LoadSchema()
    {
        string path = Path.Combine(AppContext.BaseDirectory, SchemaDirectory, SchemaEntry);
        var set = new XmlSchemaSet { XmlResolver = new XmlUrlResolver() };
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        set.Add(null, reader);
        set.Compile();
        return set;
    }
}
