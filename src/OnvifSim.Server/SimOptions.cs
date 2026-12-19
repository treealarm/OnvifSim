namespace OnvifSim;

// Command line: --data <dir>  --port <web port>  --rtsp-port <port>  --rtp-port <even port>
//               --onvif-base-port <port>  --advertise-host <host>  --discovery-port <port>
//               --ffmpeg <path|none>  --no-browser  --bench
// (also as --name=value, which is how WebApplicationFactory passes UseSetting values to the app).
// Environment fallbacks: ONVIFSIM_DATA, ONVIFSIM_PORT, ONVIFSIM_RTSP_PORT, ONVIFSIM_RTP_PORT,
// ONVIFSIM_ONVIF_BASE_PORT, ONVIFSIM_ADVERTISE_HOST, ONVIFSIM_DISCOVERY_PORT, ONVIFSIM_FFMPEG (the Docker
// image sets them). Port 0 lets the OS pick a free port, which the tests use.
public sealed class SimOptions
{
    public string DataDirectory { get; init; } = "";
    public int WebPort { get; init; } = 18180;
    public int RtspPort { get; init; } = 8554;
    // RTP over UDP leaves from this port and RTCP from the next one, for every session.
    public int RtpPort { get; init; } = 6970;
    // Cameras without an explicit ONVIF port get this one, the next one and so on, in camera order.
    public int OnvifBasePort { get; init; } = 8001;
    // The host WS-Discovery puts into XAddrs; by default the local address of the route to the client.
    public string? AdvertiseHost { get; init; }
    // A PFX certificate and its password for HTTPS (RTSP over HTTPS on the ONVIF port). Without one
    // an ephemeral self-signed certificate is generated for the address the client connected to.
    public string? HttpsCertificate { get; init; }
    public string? HttpsCertificatePassword { get; init; }
    // WS-Discovery's UDP port; 0 turns discovery off. Only tests move it: clients look on 3702.
    public int DiscoveryPort { get; init; } = 3702;
    // The ffmpeg that encodes H.264: a path, "none" to serve JPEG only, or null to look for it on PATH.
    public string? Ffmpeg { get; init; }
    // Open the editor in the browser once started. Only where a desktop can show one: see Browser.
    public bool OpenBrowser { get; init; } = true;
    public bool Bench { get; init; }
    // Write a world the code builds to the data directory and exit: how data/worlds/maryland.json is
    // brought up to date after the builder changes.
    public string? WriteWorld { get; init; }
    // The raster map provider under a world (any {z}/{x}/{y} tile service, not necessarily OSM), and
    // the Overpass endpoint the editor's OSM import asks. Empty turns that feature off.
    public string? MapTiles { get; init; } = OnvifSim.World.TerrainMaps.DefaultTileUrl;
    public string? OsmEndpoint { get; init; } = OnvifSim.World.OsmService.DefaultEndpoint;

    public static SimOptions Parse(string[] args)
    {
        string? data = Environment.GetEnvironmentVariable("ONVIFSIM_DATA");
        int port = PortFromEnvironment("ONVIFSIM_PORT", 18180);
        int rtspPort = PortFromEnvironment("ONVIFSIM_RTSP_PORT", 8554);
        int rtpPort = PortFromEnvironment("ONVIFSIM_RTP_PORT", 6970);
        int onvifBasePort = PortFromEnvironment("ONVIFSIM_ONVIF_BASE_PORT", 8001);
        string? advertiseHost = Environment.GetEnvironmentVariable("ONVIFSIM_ADVERTISE_HOST");
        string? httpsCertificate = Environment.GetEnvironmentVariable("ONVIFSIM_HTTPS_CERTIFICATE");
        string? httpsCertificatePassword = Environment.GetEnvironmentVariable("ONVIFSIM_HTTPS_CERTIFICATE_PASSWORD");
        int discoveryPort = PortFromEnvironment("ONVIFSIM_DISCOVERY_PORT", 3702);
        string? ffmpeg = Environment.GetEnvironmentVariable("ONVIFSIM_FFMPEG");
        string mapTiles = Environment.GetEnvironmentVariable("ONVIFSIM_MAP_TILE_URL") ?? OnvifSim.World.TerrainMaps.DefaultTileUrl;
        string osm = Environment.GetEnvironmentVariable("ONVIFSIM_OSM_URL") ?? OnvifSim.World.OsmService.DefaultEndpoint;
        bool bench = false, noBrowser = false;
        string? writeWorld = null;
        for (int i = 0; i < args.Length; i++)
        {
            var (name, value) = args[i].Split('=', 2) is [var n, var v] ? (n, v) : (args[i], null);
            // Switches take no value, but WebApplicationFactory passes them as --name=true.
            if (name is "--bench" or "--no-browser")
            {
                bool on = value == null || bool.Parse(value);
                if (name == "--bench") bench = on;
                else noBrowser = on;
                continue;
            }
            if (value == null)
            {
                if (i + 1 >= args.Length) continue;
                value = args[++i];
            }
            switch (name)
            {
                case "--data": data = value; break;
                case "--port": port = int.Parse(value); break;
                case "--rtsp-port": rtspPort = int.Parse(value); break;
                case "--rtp-port": rtpPort = int.Parse(value); break;
                case "--onvif-base-port": onvifBasePort = int.Parse(value); break;
                case "--advertise-host": advertiseHost = value; break;
                case "--https-certificate": httpsCertificate = value; break;
                case "--https-certificate-password": httpsCertificatePassword = value; break;
                case "--discovery-port": discoveryPort = int.Parse(value); break;
                case "--ffmpeg": ffmpeg = value; break;
                case "--write-world": writeWorld = value; break;
            }
        }
        data ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OnvifSim");
        if (rtpPort % 2 != 0) throw new ArgumentException($"The RTP port must be even (RTCP uses the next one), got {rtpPort}.");
        return new SimOptions
        {
            DataDirectory = Path.GetFullPath(data), WebPort = port, RtspPort = rtspPort, RtpPort = rtpPort,
            OnvifBasePort = onvifBasePort, AdvertiseHost = advertiseHost,
            HttpsCertificate = string.IsNullOrWhiteSpace(httpsCertificate) ? null : httpsCertificate,
            HttpsCertificatePassword = httpsCertificatePassword,
            DiscoveryPort = discoveryPort, Ffmpeg = string.IsNullOrEmpty(ffmpeg) ? null : ffmpeg,
            OpenBrowser = !noBrowser, Bench = bench, WriteWorld = writeWorld,
            MapTiles = string.IsNullOrWhiteSpace(mapTiles) ? null : mapTiles,
            OsmEndpoint = string.IsNullOrWhiteSpace(osm) ? null : osm,
        };
    }

    private static int PortFromEnvironment(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var port) ? port : fallback;
}
