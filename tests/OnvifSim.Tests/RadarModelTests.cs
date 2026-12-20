using System.Text.Json;
using OnvifSim.Onvif;
using OnvifSim.World;

namespace OnvifSim.Tests;

// The radar's place in the world model and the endpoint rules it shares with cameras.
public class RadarModelTests
{
    private const string RadarId = "radar1";
    private const string SecondRadarId = "radar2";
    private const int BasePort = 8001;
    private const int DefaultRtspPort = 8554;

    [Fact]
    public void AWorldFileWithoutRadars_LoadsAsAWorldWithoutRadars()
    {
        var world = JsonSerializer.Deserialize<WorldModel>("""{"version":1}""", WorldStore.Json)!;

        Assert.Empty(world.Radars);
    }

    [Fact]
    public void ASavedWorld_AlwaysListsItsRadars()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new WorldModel(), WorldStore.Json));

        var radars = document.RootElement.GetProperty("radars");
        Assert.Equal(JsonValueKind.Array, radars.ValueKind);
        Assert.Empty(radars.EnumerateArray());
    }

    [Fact]
    public void AWorldWithARadar_RoundTripsItsRadar()
    {
        var world = DefaultWorld.Create();
        world.Radars.Add(new RadarModel { Id = RadarId, Name = "north gate" });

        var back = JsonSerializer.Deserialize<WorldModel>(JsonSerializer.Serialize(world, WorldStore.Json), WorldStore.Json)!;

        var radar = Assert.Single(back.Radars);
        Assert.Equal((RadarId, "north gate"), (radar.Id, radar.Name));
    }

    [Fact]
    public void ARadarKeepsItsDefaults_AndAnUnsetBindAddressIsNotWritten()
    {
        var radar = new RadarModel { Id = RadarId };
        Assert.Equal("Virtual radar", radar.Name);

        var json = JsonSerializer.Serialize(radar, WorldStore.Json);
        Assert.DoesNotContain("bindAddress", json);

        var back = JsonSerializer.Deserialize<RadarModel>(json, WorldStore.Json)!;
        Assert.Equal((RadarId, "Virtual radar", 0, 0), (back.Id, back.Name, back.OnvifPort, back.RtspPort));
        Assert.Empty(back.Users);
    }

    [Fact]
    public void SceneState_FindsARadarByIdIgnoringCase()
    {
        using var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        store.Update(world => world.Radars.Add(new RadarModel { Id = RadarId }));
        var scene = new SceneState(store);

        Assert.Equal(RadarId, scene.FindRadar(RadarId.ToUpperInvariant())?.Id);
        Assert.Null(scene.FindRadar("missing"));
    }

    [Fact]
    public void ARadarAutoPort_ComesAfterTheCameras()
    {
        var world = DefaultWorld.Create();
        var first = new RadarModel { Id = RadarId };
        var second = new RadarModel { Id = SecondRadarId };
        world.Radars.Add(first);
        world.Radars.Add(second);

        var firstRadarPort = BasePort + world.Cameras.Count;
        Assert.Equal(firstRadarPort, OnvifHost.RequestedPort(world, first, BasePort));
        Assert.Equal(firstRadarPort + 1, OnvifHost.RequestedPort(world, second, BasePort));
    }

    [Fact]
    public void ARadarAutoPort_IsOffWhenTheBasePortIsZero()
    {
        var world = DefaultWorld.Create();
        var radar = new RadarModel { Id = RadarId };
        world.Radars.Add(radar);

        Assert.Equal(0, OnvifHost.RequestedPort(world, radar, basePort: 0));
    }

    [Fact]
    public void AnExplicitRadarPort_StaysPut_WhileAutoPortsFollowTheOrder()
    {
        var world = DefaultWorld.Create();
        const int explicitPort = 9000;
        var autoFirst = new RadarModel { Id = RadarId };
        var explicitSecond = new RadarModel { Id = SecondRadarId, OnvifPort = explicitPort };
        var autoThird = new RadarModel { Id = "radar3" };
        world.Radars.AddRange([autoFirst, explicitSecond, autoThird]);
        var cameraCount = world.Cameras.Count;
        var autoBefore = OnvifHost.RequestedPort(world, autoThird, BasePort);
        Assert.Equal(BasePort + cameraCount, OnvifHost.RequestedPort(world, autoFirst, BasePort));
        Assert.Equal(BasePort + cameraCount + 2, autoBefore);

        world.Radars.Remove(autoFirst);

        Assert.Equal(explicitPort, OnvifHost.RequestedPort(world, explicitSecond, BasePort));
        Assert.Equal(autoBefore - 1, OnvifHost.RequestedPort(world, autoThird, BasePort));
    }

    [Fact]
    public void ARadarRtspPort_FallsBackToTheSimulatorPort()
    {
        var radar = new RadarModel { Id = RadarId };
        Assert.Equal(DefaultRtspPort, CameraStreamsModel.EffectiveRtspPort(radar, DefaultRtspPort));

        radar.RtspPort = 8601;
        Assert.Equal(8601, CameraStreamsModel.EffectiveRtspPort(radar, DefaultRtspPort));
    }

    [Fact]
    public void TwoRadarsOnDifferentPorts_AndADeviceSharingTheRtspPort_HaveDistinctAddresses()
    {
        var world = DefaultWorld.Create();
        var first = new RadarModel { Id = RadarId, OnvifPort = 8201, RtspPort = 8601 };
        var second = new RadarModel { Id = SecondRadarId, OnvifPort = 8202, RtspPort = 8602 };
        world.Radars.AddRange([first, second]);

        Assert.NotEqual(OnvifHost.RequestedPort(world, first, BasePort), OnvifHost.RequestedPort(world, second, BasePort));
        Assert.NotEqual(RadarUri(first), RadarUri(second));

        var shared = new RadarModel { Id = "radar3" };
        world.Radars.Add(shared);
        var camera = world.Cameras.First();
        Assert.Equal(CameraStreamsModel.EffectiveRtspPort(camera, DefaultRtspPort), CameraStreamsModel.EffectiveRtspPort(shared, DefaultRtspPort));
        Assert.NotEqual(CameraStreamsModel.Effective(camera).First().Path, RadarStreamsModel.Effective(shared).Single().Path);
    }

    private static string RadarUri(RadarModel radar) =>
        $"rtsp://host:{CameraStreamsModel.EffectiveRtspPort(radar, DefaultRtspPort)}/{RadarStreamsModel.Effective(radar).Single().Path}";
}
