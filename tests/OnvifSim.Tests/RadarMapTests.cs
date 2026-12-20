using System.Diagnostics;
using OnvifSim.Analytics;
using OnvifSim.GroundTruth;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.Tests;

// The map bounds, the cached static map layer and the guarantee that every moving object is drawn,
// including objects whose routes reach outside the terrain and markers that overlap.
public class RadarMapTests
{
    private const int Width = 1280;
    private const int Height = 720;
    private const float WorldSize = 100f;
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorldModel World(float size = WorldSize) => new()
    {
        Terrain = new TerrainModel { Size = size, Resolution = 1, Heights = [0, 0, 0, 0] },
    };

    [Fact]
    public void RoadsAndBuildings_AreDrawnByTheStaticLayer_AndAreNotTargets()
    {
        var world = World();
        world.Roads.Add(new RoadModel
        {
            Id = "road-1",
            Points = [new GroundPoint(-30, -10), new GroundPoint(30, -10)],
            Width = 4,
            Color = "#345678",
        });
        world.Objects.Add(new WorldObject
        {
            Id = "building-1",
            Type = "prism",
            Position = new Vec3(10, 0, 15),
            Scale = new Vec3(1, 8, 1),
            Color = "#abcdef",
            Color2 = "#123456",
            Points = [new GroundPoint(-6, -4), new GroundPoint(6, -4), new GroundPoint(6, 4), new GroundPoint(-6, 4)],
        });
        world.Objects.Add(new WorldObject
        {
            Id = "tree-1",
            Type = "tree.oak",
            Position = new Vec3(-20, 0, 20),
            Scale = new Vec3(4, 6, 4),
            Color = "#228833",
        });

        var capture = new GroundTruthProvider().Capture(world, Now);
        Assert.Empty(capture.Objects);

        var view = RadarViewRenderer.Render(world, capture, Width, Height);
        Assert.Empty(view.Markers);
        Assert.NotEmpty(Pixels(view.Frame, new RadarColor(0x34, 0x56, 0x78)));
        Assert.NotEmpty(Pixels(view.Frame, new RadarColor(0xab, 0xcd, 0xef)));
        Assert.NotEmpty(Pixels(view.Frame, new RadarColor(0x22, 0x88, 0x33)));
    }

    [Fact]
    public void RouteOutsideTheTerrain_ExpandsBounds_AndItsMarkerStaysInTheFrame()
    {
        var world = World();
        world.Walkers.Add(new WalkerModel
        {
            Id = "walker-far",
            Route = [new GroundPoint(120, 0), new GroundPoint(120, 0)],
            Speed = 1.4f,
        });

        var bounds = RadarMapBounds.For(world);
        Assert.True(bounds.MaxX >= 120f, $"the route point at x=120 must be inside bounds, got {bounds.MaxX}");
        Assert.Equal(-50f, bounds.MinX, 3);

        var capture = new GroundTruthProvider().Capture(world, Now);
        var view = RadarViewRenderer.Render(world, capture, Width, Height);
        var marker = Assert.Single(view.Markers);
        Assert.InRange(marker.Box.Left, -1f, 1f);
        Assert.InRange(marker.Box.Right, -1f, 1f);
        Assert.InRange(marker.Box.Top, -1f, 1f);
        Assert.InRange(marker.Box.Bottom, -1f, 1f);
        Assert.NotEmpty(Pixels(view.Frame, RadarViewRenderer.PersonColor));
    }

    [Fact]
    public void Bounds_AreStableWhileObjectsMove_AndGrowForANewObjectOutside()
    {
        var world = World();
        world.Walkers.Add(new WalkerModel
        {
            Id = "walker-a",
            Route = [new GroundPoint(-20, 0), new GroundPoint(20, 0)],
            Speed = 2f,
        });
        var provider = new GroundTruthProvider();
        var boundsAtStart = RadarMapBounds.For(world, provider.Capture(world, Now).Objects);
        var boundsLater = RadarMapBounds.For(world, provider.Capture(world, Now.AddSeconds(3)).Objects);
        Assert.Equal(boundsAtStart, boundsLater);

        world.Walkers.Add(new WalkerModel
        {
            Id = "walker-far",
            Route = [new GroundPoint(400, 300), new GroundPoint(400, 300)],
            Speed = 0,
        });
        var expanded = RadarMapBounds.For(world, provider.Capture(world, Now).Objects);
        Assert.True(expanded.MaxX >= 400f);
        Assert.True(expanded.MaxZ >= 300f);
        Assert.True(expanded.MinX <= boundsAtStart.MinX);
        Assert.False(expanded.MinX > boundsAtStart.MinX || expanded.MaxX < boundsAtStart.MaxX);

        // An inconsistent current position outside the routes still expands before drawing.
        var current = new GroundTruthObject(
            "stray", GroundTruthClass.Person, new Vec3(900, 0, 900), default, new Orientation3D(0, 0, 0),
            new Vec3(0.7f, 1.8f, 0.3f), new GeoPosition(0, 0, 0));
        var withCurrent = RadarMapBounds.IncludeCurrent(boundsAtStart, [current]);
        Assert.True(withCurrent.MaxX >= 900f && withCurrent.MaxZ >= 900f);
        Assert.Equal(withCurrent, RadarMapBounds.IncludeCurrent(withCurrent, [current]));
    }

    [Fact]
    public void MapLayer_IsCachedForTheSameWorldBoundsAndSize_AndRebuiltOnWorldChange()
    {
        var world = World();
        var frame = new GroundTruthFrame(Now, []);
        var layer = new RadarMapLayer();
        var bounds = RadarMapBounds.For(world);

        var first = RadarViewRenderer.Render(world, frame, Width, Height, bounds, layer);
        var second = RadarViewRenderer.Render(world, frame, Width, Height, bounds, layer);
        Assert.Equal(1, layer.BuildCount);
        Assert.Equal(first.Frame.Rgba, second.Frame.Rgba);

        RadarViewRenderer.Render(world, frame, 640, 360, bounds, layer);
        Assert.Equal(2, layer.BuildCount);

        var changed = World();
        changed.Roads.Add(new RoadModel { Id = "road", Points = [new GroundPoint(-10, 0), new GroundPoint(10, 0)] });
        RadarViewRenderer.Render(changed, frame, Width, Height, bounds, layer);
        Assert.Equal(3, layer.BuildCount);

        RadarViewRenderer.Render(changed, frame, Width, Height, bounds.Expand(10), layer);
        Assert.Equal(4, layer.BuildCount);
    }

    [Fact]
    public void HundredMovingTargets_AreAllRenderedInReasonableTime()
    {
        var world = World(400);
        for (int i = 0; i < 50; i++)
        {
            world.Walkers.Add(new WalkerModel
            {
                Id = $"walker-{i}",
                Route = [new GroundPoint(-180 + i * 7, -150 + i * 3), new GroundPoint(-170 + i * 7, -140 + i * 3)],
                Speed = 1.4f,
            });
            world.Vehicles.Add(new VehicleModel
            {
                Id = $"vehicle-{i}",
                Route = [new GroundPoint(-180 + i * 7, 150 - i * 3), new GroundPoint(-170 + i * 7, 140 - i * 3)],
                Speed = 8,
            });
        }
        var capture = new GroundTruthProvider().Capture(world, Now);
        var layer = new RadarMapLayer();
        var bounds = RadarMapBounds.For(world, capture.Objects);

        var stopwatch = Stopwatch.StartNew();
        var view = RadarViewRenderer.Render(world, capture, Width, Height, bounds, layer);
        stopwatch.Stop();

        Assert.Equal(100, view.Markers.Count);
        Assert.Equal(capture.Objects.Select(o => o.Id), view.Markers.Select(m => m.Object.Id));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"rendering 100 targets took {stopwatch.Elapsed.TotalMilliseconds} ms");
    }

    private static List<(int X, int Y)> Pixels(Frame frame, RadarColor color)
    {
        var pixels = new List<(int X, int Y)>();
        for (int y = 0; y < frame.Height; y++)
            for (int x = 0; x < frame.Width; x++)
            {
                int i = (y * frame.Width + x) * 4;
                if (frame.Rgba[i] == color.R && frame.Rgba[i + 1] == color.G && frame.Rgba[i + 2] == color.B)
                    pixels.Add((x, y));
            }
        return pixels;
    }
}
