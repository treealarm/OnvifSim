using HostInterface = System.Net.NetworkInformation.NetworkInterface;
using System.Net.Sockets;
using OnvifSim.Onvif.Wsdl;
using OnvifSim.Onvif.Wsdl.Device;
using OnvifSim.Onvif.Soap;

namespace OnvifSim.Onvif.Services;

// Device management (ONVIF Core) shared by cameras and radars: identity, clock, services and
// capabilities, and a read-only view of network settings. The simulated network is the address the
// request arrived on; nothing here can be reconfigured, so setters only accept the current values.
// Operations that only a camera has (geo location, relay outputs) live in CameraDeviceHandlers.
[OnvifService(typeof(Device), "device_service", 21, 12, Kinds = new[] { OnvifDeviceKind.Camera, OnvifDeviceKind.Radar })]
public sealed class DeviceHandlers(OnvifRequestContext context)
{
    private bool IsRadar => context.IsRadar;

    public GetDeviceInformationResponse GetDeviceInformation(GetDeviceInformationRequest request) => new()
    {
        Manufacturer = DeviceIdentity.Manufacturer,
        Model = IsRadar ? DeviceIdentity.Model(context.Radar) : DeviceIdentity.Model(context.Camera),
        FirmwareVersion = DeviceIdentity.FirmwareVersion,
        SerialNumber = context.Device.Id,
        HardwareId = IsRadar ? DeviceIdentity.HardwareId(context.Radar) : DeviceIdentity.HardwareId(context.Camera),
    };

    // The simulator's clock is the host's, kept by NTP and reported as UTC.
    [PreAuth]
    public GetSystemDateAndTimeResponse GetSystemDateAndTime(GetSystemDateAndTimeRequest request)
    {
        var now = System.DateTime.UtcNow;
        return new GetSystemDateAndTimeResponse
        {
            SystemDateAndTime = new SystemDateTime
            {
                DateTimeType = SetDateTimeType.NTP,
                DaylightSavings = false,
                TimeZone = new OnvifSim.Onvif.Wsdl.TimeZone { TZ = "UTC0" },
                UTCDateTime = ToOnvif(now),
                LocalDateTime = ToOnvif(now),
            },
        };
    }

    [PreAuth]
    public GetServicesResponse GetServices(GetServicesRequest request) => new()
    {
        Service = context.Services.Select(s => new Service
        {
            Namespace = s.Namespace,
            XAddr = context.XAddr(s.Path),
            Version = new OnvifVersion { Major = s.Major, Minor = s.Minor },
            Capabilities = request.IncludeCapability ? context.ServiceCapabilities(s.Namespace) : null,
        }).ToArray(),
    };

    public GetServiceCapabilitiesResponse GetServiceCapabilities(GetServiceCapabilitiesRequest request) => new()
    {
        Capabilities = new DeviceServiceCapabilities
        {
            // A radar is an analytics device, not a network video device: it advertises no network
            // configuration of its own.
            Network = IsRadar
                ? null
                : new NetworkCapabilities
                {
                    IPFilter = false, IPFilterSpecified = true,
                    ZeroConfiguration = false, ZeroConfigurationSpecified = true,
                    IPVersion6 = false, IPVersion6Specified = true,
                    DynDNS = false, DynDNSSpecified = true,
                },
            Security = new SecurityCapabilities
            {
                UsernameToken = true, UsernameTokenSpecified = true,
                HttpDigest = true, HttpDigestSpecified = true,
            },
            SystemMember = new SystemCapabilities
            {
                DiscoveryResolve = false, DiscoveryResolveSpecified = true,
                DiscoveryBye = true, DiscoveryByeSpecified = true,
                RemoteDiscovery = false, RemoteDiscoverySpecified = true,
                SystemBackup = false, SystemBackupSpecified = true,
                SystemLogging = false, SystemLoggingSpecified = true,
                HttpFirmwareUpgrade = false, HttpFirmwareUpgradeSpecified = true,
                StorageConfiguration = false, StorageConfigurationSpecified = true,
                GeoLocationEntries = IsRadar ? 0 : 1, GeoLocationEntriesSpecified = true,
            },
            Misc = new MiscCapabilities(),
        },
    };

    // The legacy (ONVIF 1.x) way to find services; Media here is Media1. A radar has only the Device
    // service in this vocabulary: Media2 and Analytics are not among the legacy categories.
    [PreAuth]
    public GetCapabilitiesResponse GetCapabilities(GetCapabilitiesRequest request)
    {
        var categories = request.Category is { Length: > 0 } c ? c : [CapabilityCategory.All];
        CapabilityCategory[] offered = IsRadar
            ? [CapabilityCategory.All, CapabilityCategory.Device, CapabilityCategory.Events]
            : context.HasPtz
                ? [CapabilityCategory.All, CapabilityCategory.Device, CapabilityCategory.Events, CapabilityCategory.Media, CapabilityCategory.Imaging, CapabilityCategory.PTZ]
                : [CapabilityCategory.All, CapabilityCategory.Device, CapabilityCategory.Events, CapabilityCategory.Media, CapabilityCategory.Imaging];
        var unsupported = categories.Except(offered).ToList();
        if (unsupported.Count > 0)
            throw OnvifFault.NoSuchService($"The device has no {string.Join(", ", unsupported)} service.");

        bool Wants(CapabilityCategory category) => categories.Contains(CapabilityCategory.All) || categories.Contains(category);
        return new GetCapabilitiesResponse
        {
            Capabilities = new Capabilities
            {
                Device = Wants(CapabilityCategory.Device) ? DeviceCapabilities() : null,
                Events = Wants(CapabilityCategory.Events)
                    ? new EventCapabilities
                    {
                        XAddr = context.XAddr("event_service"),
                        WSPullPointSupport = true,
                        WSSubscriptionPolicySupport = false,
                        WSPausableSubscriptionManagerInterfaceSupport = false,
                    }
                    : null,
                Media = !IsRadar && Wants(CapabilityCategory.Media) ? MediaCapabilities() : null,
                Imaging = !IsRadar && Wants(CapabilityCategory.Imaging) ? new ImagingCapabilities { XAddr = context.XAddr("imaging_service") } : null,
                PTZ = !IsRadar && context.HasPtz && Wants(CapabilityCategory.PTZ) ? new PTZCapabilities { XAddr = context.XAddr("ptz_service") } : null,
                // Profile G's services have no category of their own; All brings them along.
                Extension = !IsRadar && Wants(CapabilityCategory.All)
                    ? new CapabilitiesExtension
                    {
                        Recording = new RecordingCapabilities { XAddr = context.XAddr("recording_service"), MediaProfileSource = true },
                        Search = new SearchCapabilities { XAddr = context.XAddr("search_service"), MetadataSearch = false },
                        Replay = new ReplayCapabilities { XAddr = context.XAddr("replay_service") },
                        DeviceIO = new DeviceIOCapabilities
                        {
                            XAddr = context.XAddr(DeviceIoHandlers.ServicePath),
                            RelayOutputs = context.Camera.RelayOutputs.Count,
                        },
                    }
                    : null,
            },
        };
    }

    public GetScopesResponse GetScopes(GetScopesRequest request)
    {
        if (IsRadar)
            return new GetScopesResponse
            {
                Scopes =
                [
                    .. DeviceIdentity.FixedScopes(context.Radar).Select(s => new Scope { ScopeDef = ScopeDefinition.Fixed, ScopeItem = s }),
                    .. DeviceIdentity.ConfigurableScopes(context.Radar).Select(s => new Scope { ScopeDef = ScopeDefinition.Configurable, ScopeItem = s }),
                ],
            };
        return new GetScopesResponse
        {
            Scopes = DeviceIdentity.Scopes(context.Camera)
                .Select(s => new Scope { ScopeDef = ScopeDefinition.Fixed, ScopeItem = s }).ToArray(),
        };
    }

    public GetEndpointReferenceResponse GetEndpointReference(GetEndpointReferenceRequest request) => new()
    {
        GUID = DeviceIdentity.EndpointReference(context.Device.Id),
    };

    [PreAuth]
    public GetHostnameResponse GetHostname(GetHostnameRequest request) =>
        new() { HostnameInformation = new HostnameInformation { FromDHCP = false, Name = DeviceIdentity.Hostname(context.Device) } };

    public SetHostnameResponse SetHostname(SetHostnameRequest request) =>
        request.Name == DeviceIdentity.Hostname(context.Device)
            ? new SetHostnameResponse()
            : throw OnvifFault.ConfigModify(IsRadar
                ? "The hostname of a simulated radar is fixed."
                : "The hostname of a simulated camera is fixed.");

    public GetUsersResponse GetUsers(GetUsersRequest request) => new()
    {
        User = context.Device.Users.Select(u => new User { Username = u.Username, UserLevel = UserLevel.Administrator }).ToArray(),
    };

    public GetNetworkInterfacesResponse GetNetworkInterfaces(GetNetworkInterfacesRequest request)
    {
        var address = context.LocalAddress;
        bool ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
        return new GetNetworkInterfacesResponse
        {
            NetworkInterfaces =
            [
                new NetworkInterface
                {
                    token = "eth0",
                    Enabled = true,
                    Info = new NetworkInterfaceInfo { Name = "eth0", HwAddress = DeviceIdentity.HardwareAddress(context.Device), MTU = 1500, MTUSpecified = true },
                    IPv4 = new IPv4NetworkInterface
                    {
                        Enabled = ipv4,
                        Config = new IPv4Configuration
                        {
                            DHCP = false,
                            Manual = ipv4 ? [new PrefixedIPv4Address { Address = address.ToString(), PrefixLength = PrefixLengthOf(address) }] : [],
                        },
                    },
                },
            ],
        };
    }

    public GetNetworkProtocolsResponse GetNetworkProtocols(GetNetworkProtocolsRequest request) => new()
    {
        NetworkProtocols = IsRadar
            ? [
                new NetworkProtocol { Name = NetworkProtocolType.HTTP, Enabled = true, Port = [context.LocalPort] },
                // The radar's ONVIF listener accepts TLS on the same port (RTSP over HTTPS streaming).
                new NetworkProtocol { Name = NetworkProtocolType.HTTPS, Enabled = true, Port = [context.LocalPort] },
                new NetworkProtocol { Name = NetworkProtocolType.RTSP, Enabled = true, Port = [context.RtspPort] },
            ]
            : [
                new NetworkProtocol { Name = NetworkProtocolType.HTTP, Enabled = true, Port = [context.LocalPort] },
                new NetworkProtocol { Name = NetworkProtocolType.RTSP, Enabled = true, Port = [context.RtspPort] },
            ],
    };

    public GetDNSResponse GetDNS(GetDNSRequest request) => new() { DNSInformation = new DNSInformation { FromDHCP = false } };

    public GetNTPResponse GetNTP(GetNTPRequest request) => new() { NTPInformation = new NTPInformation { FromDHCP = false } };

    public GetNetworkDefaultGatewayResponse GetNetworkDefaultGateway(GetNetworkDefaultGatewayRequest request) =>
        new() { NetworkGateway = new NetworkGateway() };

    public GetStorageConfigurationsResponse GetStorageConfigurations(GetStorageConfigurationsRequest request) =>
        new() { StorageConfigurations = [] };

    private DeviceCapabilities DeviceCapabilities() => new()
    {
        XAddr = context.XAddr("device_service"),
        Network = IsRadar
            ? null
            : new NetworkCapabilities1 { IPFilter = false, IPFilterSpecified = true, ZeroConfiguration = false, ZeroConfigurationSpecified = true },
        SystemMember = new SystemCapabilities1
        {
            DiscoveryBye = true,
            SupportedVersions = [new OnvifVersion { Major = 21, Minor = 12 }],
        },
        Security = new SecurityCapabilities1(),
        // Its relay outputs and digital inputs, for a client that asks before listing them.
        IO = new IOCapabilities
        {
            InputConnectors = IsRadar ? 0 : context.Camera.DigitalInputs.Count, InputConnectorsSpecified = true,
            RelayOutputs = IsRadar ? 0 : context.Camera.RelayOutputs.Count, RelayOutputsSpecified = true,
        },
    };

    private MediaCapabilities MediaCapabilities() => new()
    {
        XAddr = context.XAddr("media_service"),
        StreamingCapabilities = new RealTimeStreamingCapabilities
        {
            RTPMulticast = false, RTPMulticastSpecified = true,
            RTP_TCP = true, RTP_TCPSpecified = true,
            RTP_RTSP_TCP = true, RTP_RTSP_TCPSpecified = true,
        },
    };

    // The prefix of the host interface that owns the address; /24 if none does (e.g. behind NAT).
    private static int PrefixLengthOf(System.Net.IPAddress address) =>
        HostInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .FirstOrDefault(a => a.Address.Equals(address))?.PrefixLength ?? 24;

    private static OnvifSim.Onvif.Wsdl.DateTime ToOnvif(System.DateTime utc) => new()
    {
        Date = new Date { Year = utc.Year, Month = utc.Month, Day = utc.Day },
        Time = new Time { Hour = utc.Hour, Minute = utc.Minute, Second = utc.Second },
    };
}
