using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Analytics;
using OnvifSim.Onvif;
using OnvifSim.Rtsp;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Tests;

// Switching the active world closes every radar RTSP session (even when the new world reuses the same
// radar id, path and port), discards old frames and UUIDs, and resets the ObjectId counter so the
// reconnected client sees the new scene from one.
public class RadarWorldSwitchTests(SimFactory factory) : IClassFixture<SimFactory>, IAsyncLifetime
{
    private const string RadarId = "radar-switch";
    private const string RadarName = "virtual radar";
    private const string NextWorldName = "next";
    private const string NewWalkerId = "walker-new";
    private const string OldWalkerId = "w1";
    private static readonly TimeSpan NoFrameWindow = TimeSpan.FromMilliseconds(500);

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();
    private RtspEndpoints Endpoints => factory.Services.GetRequiredService<RtspEndpoints>();
    private RtspServer Server => factory.Services.GetRequiredService<RtspServer>();
    private RadarSessionManager Sessions => factory.Services.GetRequiredService<RadarSessionManager>();

    public async Task InitializeAsync()
    {
        Store.Update(w =>
        {
            w.Radars.RemoveAll(r => r.Id == RadarId);
            w.Radars.Add(new RadarModel { Id = RadarId, Name = RadarName });
        });
        await WaitFor(() => Onvif.PortOf(RadarId) != null && Endpoints.PortOf(RadarId) != null);

        var next = JsonSerializer.Deserialize<WorldModel>(JsonSerializer.Serialize(Store.Current, WorldStore.Json), WorldStore.Json)!;
        next.Walkers = [new WalkerModel { Id = NewWalkerId, Route = [new GroundPoint(0, 0), new GroundPoint(10, 0)] }];
        next.Vehicles = [];
        next.Objects = [];
        foreach (var camera in next.Cameras) camera.MountedOnVehicleId = null;
        string path = Path.Combine(factory.Data.Path, "worlds", NextWorldName + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(next, WorldStore.Json));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task WaitFor(Func<bool> condition, int attempts = 100, int delayMs = 50)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (condition()) return;
            await Task.Delay(delayMs);
        }
        Assert.Fail("The condition did not become true in time.");
    }

    [Fact]
    public async Task SwitchingWorld_ClosesRadarSessions_ResetsIds_AndServesTheNewScene()
    {
        int port = Endpoints.PortOf(RadarId)!.Value;
        var oldClient = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId);
        try
        {
            var oldFrame = RadarTestSupport.FrameOf(RadarTestSupport.ParseMetadata(oldClient.Document));
            var oldIds = oldFrame.Elements(RadarTestSupport.Tt + "Object")
                .ToDictionary(o => o.Attribute("UUID")!.Value, o => o.Attribute("ObjectId")!.Value);
            Assert.True(oldIds.ContainsKey(OldWalkerId), "the old world's walker is in the stream");
            Assert.Equal(1, Sessions.ActiveSessionCount);
            string oldSession = oldClient.SessionId;
            Assert.NotNull(Server.FindSession(oldSession));

            var switchedAt = DateTimeOffset.UtcNow;
            Store.Activate(NextWorldName, clearRecordings: true);

            await WaitFor(() => Server.FindSession(oldSession) == null);
            Assert.Equal(0, Sessions.ActiveSessionCount);
            Assert.NotEmpty(Store.Current.Walkers.Where(w => w.Id == NewWalkerId));
            Assert.DoesNotContain(Store.Current.Walkers, w => w.Id == OldWalkerId);

            // The old client receives no more frames and sees no old UUID.
            await Assert.ThrowsAnyAsync<Exception>(() => oldClient.NextDocumentAsync().WaitAsync(NoFrameWindow));

            await WaitFor(() => Onvif.PortOf(RadarId) != null && Endpoints.PortOf(RadarId) != null);
            await using var fresh = await RadarTestSupport.MetadataClient.PlayAsync(port, RadarId);
            var newFrame = RadarTestSupport.FrameOf(RadarTestSupport.ParseMetadata(fresh.Document));
            var newObjects = newFrame.Elements(RadarTestSupport.Tt + "Object").ToList();
            var newIds = newObjects.ToDictionary(o => o.Attribute("UUID")!.Value, o => int.Parse(o.Attribute("ObjectId")!.Value));
            Assert.Equal([NewWalkerId], newIds.Keys);
            Assert.Equal(1, newIds[NewWalkerId]);
            Assert.DoesNotContain(OldWalkerId, newIds.Keys);
            Assert.True(RadarTestSupport.UtcTimeOf(newFrame) >= switchedAt.AddSeconds(-2),
                "the new document carries a new time");
            RadarTestSupport.ValidateAgainstSchema(RadarTestSupport.PacketXml(fresh.Document));
        }
        finally
        {
            await oldClient.DisposeAsync();
        }
    }
}
