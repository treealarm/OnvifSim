using OnvifSim.Analytics;
using OnvifSim.Geometry;
using OnvifSim.GroundTruth;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.Tests;

// The synthetic radar view: an orthogonal top-down projection with north up, the whole world letterboxed,
// a marker of at least 12 px centred on each object, and a vehicle rectangle oriented by the body while
// the direction arrow follows the velocity.
public class RadarViewTests
{
    private const int Width = 1280;
    private const int Height = 720;
    private const float WorldSize = 400f;
    private const float BusyWorldSize = 100f;
    private const float PersonHeight = 1.75f;
    private const float CarWidth = 1.8f;
    private const float CarHeight = 1.45f;
    private const float CarLength = 4.4f;
    private const float Tolerance = 0.5f;
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorldModel WorldWith(float size) => new()
    {
        Terrain = new TerrainModel { Size = size, Resolution = 1, Heights = [0, 0, 0, 0] },
    };

    private static GroundTruthObject Person(float x, float z) => new(
        RadarTestSupport.PersonId,
        GroundTruthClass.Person,
        new Vec3(x, 0, z),
        new Vec3(0, 0, 0),
        new Orientation3D(0, 0, 0),
        PersonMesh.Dimensions(PersonHeight),
        new GeoPosition(39.2, -77.35, 0));

    private static GroundTruthObject Car(float x, float z, float yaw, Vec3 velocity) => new(
        RadarTestSupport.CarId,
        GroundTruthClass.Vehicle,
        new Vec3(x, 0, z),
        velocity,
        new Orientation3D(yaw, 0, 0),
        new Vec3(CarWidth, CarHeight, CarLength),
        new GeoPosition(39.2, -77.35, 0));

    private static GroundTruthFrame Frame(params GroundTruthObject[] objects) => new(Now, objects);

    [Fact]
    public void Projection_IsOrthogonalNorthUpWholeWorldAndLetterboxed()
    {
        var world = WorldWith(WorldSize);
        var projection = RadarProjection.For(world, Width, Height);

        Assert.Equal(1.75f, projection.Scale, 3);
        Assert.Equal(290f, projection.OffsetX, 3);
        Assert.Equal(10f, projection.OffsetY, 3);
        Assert.Equal(new RadarBounds(-200f, 200f, -200f, 200f), projection.Bounds);
        Assert.Equal((290f, 10f), projection.ToScreen(-200, -200));
        Assert.Equal((990f, 710f), projection.ToScreen(200, 200));

        // Same X gives the same screen column whatever Z is; same Z the same row.
        var north = projection.ToScreen(25, -150);
        var south = projection.ToScreen(25, 150);
        Assert.Equal(north.X, south.X, 3);
        Assert.True(north.Y < south.Y, "north must be at the top of the frame");
        var west = projection.ToScreen(-150, 25);
        var east = projection.ToScreen(150, 25);
        Assert.Equal(west.Y, east.Y, 3);
        Assert.True(west.X < east.X, "east must be to the right of the frame");
        // Orthogonal, uniform scale: equal metres give equal pixels on both axes.
        Assert.Equal(300 * projection.Scale, east.X - west.X, 3);
        Assert.Equal(300 * projection.Scale, south.Y - north.Y, 3);
    }

    [Fact]
    public void PersonMarker_IsAtLeast12Px_CentredOnPosition_AndBoxMatchesDrawnPixels()
    {
        var world = WorldWith(WorldSize);
        var person = Person(0, 0);
        var view = RadarViewRenderer.Render(world, Frame(person), Width, Height);

        var marker = Assert.Single(view.Markers);
        var (sx, sy) = RadarProjection.For(world, Width, Height).ToScreen(person.Position);
        var box = PixelBox(marker.Box, Width, Height);
        Assert.True(box.MaxX - box.MinX + 1 >= RadarViewRenderer.MinMarkerPx, "marker is at least 12 px wide");
        Assert.True(box.MaxY - box.MinY + 1 >= RadarViewRenderer.MinMarkerPx, "marker is at least 12 px tall");

        // The marker consists of its outline and its fill; its normalized box bounds exactly those pixels.
        var painted = PaintedPixels(view.Frame, RadarViewRenderer.PersonColor)
            .Concat(PaintedPixels(view.Frame, RadarViewRenderer.OutlineColor))
            .ToList();
        Assert.NotEmpty(painted);
        Assert.Equal(box.MinX, painted.Min(p => p.X));
        Assert.Equal(box.MaxX, painted.Max(p => p.X));
        Assert.Equal(box.MinY, painted.Min(p => p.Y));
        Assert.Equal(box.MaxY, painted.Max(p => p.Y));

        // Pixel edges: a pixel at x covers [x, x + 1), so its centre is x + 0.5.
        float boxCenterX = (box.MinX + box.MaxX + 1) / 2f;
        float boxCenterY = (box.MinY + box.MaxY + 1) / 2f;
        Assert.InRange(MathF.Abs(boxCenterX - sx), 0, Tolerance);
        Assert.InRange(MathF.Abs(boxCenterY - sy), 0, Tolerance);
    }

    [Fact]
    public void ObjectBehindAHouse_AndDetectableFalse_IsCapturedAndDrawn()
    {
        var world = WorldWith(WorldSize);
        world.Objects.Add(new WorldObject
        {
            Id = "house", Type = "house", Position = new Vec3(0, 0, 0), Scale = new Vec3(8, 6, 6),
        });
        world.Walkers.Add(new WalkerModel
        {
            Id = RadarTestSupport.PersonId, Route = [new GroundPoint(0, 0)], Detectable = false,
        });
        world.Vehicles.Add(new VehicleModel
        {
            Id = RadarTestSupport.CarId, Route = [new GroundPoint(20, 0)], Detectable = false,
        });

        var frame = new GroundTruthProvider().Capture(world, Now);
        var view = RadarViewRenderer.Render(world, frame, Width, Height);

        Assert.Equal([RadarTestSupport.PersonId, RadarTestSupport.CarId], view.Markers.Select(m => m.Object.Id));
        Assert.NotEmpty(PaintedPixels(view.Frame, RadarViewRenderer.PersonColor));
        Assert.NotEmpty(PaintedPixels(view.Frame, RadarViewRenderer.VehicleColor));
    }

    [Fact]
    public void VehicleRectangle_FollowsOrientationYaw_WhileDirectionArrowFollowsVelocity()
    {
        var world = WorldWith(BusyWorldSize);
        var projection = RadarProjection.For(world, Width, Height);
        var (sx, sy) = projection.ToScreen(0, 0);
        const float speed = 8f;

        // Facing north but moving east: the body is tall, the arrow points right.
        var facingNorthMovingEast = Render(world, Car(0, 0, yaw: 0, new Vec3(speed, 0, 0)));
        var eastBox = Bounds(facingNorthMovingEast, RadarViewRenderer.VehicleColor);
        Assert.True(eastBox.MaxY - eastBox.MinY > eastBox.MaxX - eastBox.MinX, "a north-facing car is longer up the screen");
        var eastArrow = ArrowOffset(facingNorthMovingEast, sx, sy);
        Assert.True(eastArrow.X > 0.5f, $"the arrow must point east, got dx={eastArrow.X}");
        Assert.InRange(MathF.Abs(eastArrow.Y), 0, 1.5f);

        // Facing east while moving north: the body is wide, the arrow points up.
        var facingEastMovingNorth = Render(world, Car(0, 0, yaw: 90, new Vec3(0, 0, -speed)));
        var northBox = Bounds(facingEastMovingNorth, RadarViewRenderer.VehicleColor);
        Assert.True(northBox.MaxX - northBox.MinX > northBox.MaxY - northBox.MinY, "an east-facing car is longer across the screen");
        var northArrow = ArrowOffset(facingEastMovingNorth, sx, sy);
        Assert.True(northArrow.Y < -0.5f, $"the arrow must point north (up the screen), got dy={northArrow.Y}");
        Assert.InRange(MathF.Abs(northArrow.X), 0, 1.5f);

        // Facing north but moving west: the body stays tall, the arrow flips left.
        var facingNorthMovingWest = Render(world, Car(0, 0, yaw: 0, new Vec3(-speed, 0, 0)));
        var westBox = Bounds(facingNorthMovingWest, RadarViewRenderer.VehicleColor);
        Assert.True(westBox.MaxY - westBox.MinY > westBox.MaxX - westBox.MinX);
        var westArrow = ArrowOffset(facingNorthMovingWest, sx, sy);
        Assert.True(westArrow.X < -0.5f, $"the arrow must point west, got dx={westArrow.X}");
    }

    [Fact]
    public void ResolutionAndScale_ChangeBoxes_ButNotMetricStateOrTargetSet()
    {
        var world = WorldWith(WorldSize);
        var person = Person(-5, 3);
        var car = Car(7, -4, yaw: 30, new Vec3(0, 0, -8));
        var frame = Frame(person, car);

        var small = RadarViewRenderer.Render(world, frame, 640, 360);
        var large = RadarViewRenderer.Render(world, frame, 1280, 720);

        Assert.Equal([person, car], small.Markers.Select(m => m.Object));
        Assert.Equal([person, car], large.Markers.Select(m => m.Object));
        Assert.NotEqual(small.Markers[0].Box, large.Markers[0].Box);
        Assert.Equal(person.Position, large.Markers[0].Object.Position);
        Assert.Equal(person.Geo, large.Markers[0].Object.Geo);
        Assert.Equal(person.TrueHeading, large.Markers[0].Object.TrueHeading);
        Assert.Equal(person.CourseOverGround, large.Markers[0].Object.CourseOverGround);
        Assert.Equal(person.HeightAboveGround, large.Markers[0].Object.HeightAboveGround);
        Assert.Equal(car.Dimensions, large.Markers[1].Object.Dimensions);
        Assert.Equal(car.Velocity, large.Markers[1].Object.Velocity);
    }

    [Fact]
    public void AllMobileClasses_IncludingOverlappingTargets_AreDrawnAndReturnedInStableOrder()
    {
        var world = new WorldModel
        {
            Terrain = new TerrainModel { Size = BusyWorldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
            Walkers = [new WalkerModel { Id = "walker-a", Route = [new GroundPoint(0, 0)] }],
            Vehicles = [new VehicleModel { Id = "car-a", Route = [new GroundPoint(0, 0)] }],
            Aircraft =
            [
                new AircraftModel { Id = "plane-a", Kind = AircraftKind.FixedWing, Route = [new Vec3(0, 20, 0)] },
                new AircraftModel { Id = "drone-a", Kind = AircraftKind.Quadcopter, Route = [new Vec3(0, 20, 0)] },
            ],
        };
        var capture = new GroundTruthProvider().Capture(world, Now);

        var view = RadarViewRenderer.Render(world, capture, Width, Height);
        var again = RadarViewRenderer.Render(world, capture, Width, Height);

        Assert.Equal(["walker-a", "car-a", "plane-a", "drone-a"], view.Markers.Select(m => m.Object.Id));
        Assert.Equal(view.Markers.Select(m => m.Box), again.Markers.Select(m => m.Box));
    }

    [Fact]
    public void Measure_ReturnsExactlyTheBoxesTheRenderPaints()
    {
        var world = new WorldModel
        {
            Terrain = new TerrainModel { Size = BusyWorldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
            Walkers = [new WalkerModel { Id = "walker-a", Route = [new GroundPoint(-10, 5), new GroundPoint(10, 5)], Speed = 2 }],
            Vehicles = [new VehicleModel { Id = "car-a", Route = [new GroundPoint(5, -5), new GroundPoint(5, 10)], Speed = 5 }],
            Aircraft =
            [
                new AircraftModel { Id = "plane-a", Kind = AircraftKind.FixedWing, Route = [new Vec3(0, 20, 0), new Vec3(10, 25, -10)] },
                new AircraftModel { Id = "drone-a", Kind = AircraftKind.Quadcopter, Heading = 90, Route = [new Vec3(-5, 20, 5), new Vec3(-5, 25, 5)] },
            ],
        };
        var capture = new GroundTruthProvider().Capture(world, Now);
        var layout = RadarViewRenderer.Measure(world, capture, Width, Height);
        var view = RadarViewRenderer.Render(world, capture, Width, Height);

        Assert.Equal(layout.Projection, RadarProjection.For(RadarMapBounds.For(world, capture.Objects), Width, Height));
        Assert.Equal(layout.Markers.Select(m => (m.Object, m.Box)), view.Markers.Select(m => (m.Object, m.Box)));
        var small = RadarViewRenderer.Measure(world, capture, 320, 180);
        var smallView = RadarViewRenderer.Render(world, capture, 320, 180);
        Assert.Equal(small.Markers.Select(m => (m.Object, m.Box)), smallView.Markers.Select(m => (m.Object, m.Box)));
        Assert.NotEqual(layout.Markers[0].Box, small.Markers[0].Box);
    }

    private static Frame Render(WorldModel world, params GroundTruthObject[] objects)
    {
        var view = RadarViewRenderer.Render(world, Frame(objects), Width, Height);
        Assert.Single(view.Markers);
        return view.Frame;
    }

    private static (int MinX, int MinY, int MaxX, int MaxY) Bounds(Frame frame, RadarColor color)
    {
        var pixels = PaintedPixels(frame, color);
        Assert.NotEmpty(pixels);
        return (pixels.Min(p => p.X), pixels.Min(p => p.Y), pixels.Max(p => p.X), pixels.Max(p => p.Y));
    }

    private static (float X, float Y) ArrowOffset(Frame frame, float sx, float sy)
    {
        var arrow = PaintedPixels(frame, RadarViewRenderer.DirectionColor);
        Assert.NotEmpty(arrow);
        return (
            arrow.Average(p => p.X + 0.5f) - sx,
            arrow.Average(p => p.Y + 0.5f) - sy);
    }

    private static List<(int X, int Y)> PaintedPixels(Frame frame, RadarColor color)
    {
        var pixels = new List<(int, int)>();
        for (int y = 0; y < frame.Height; y++)
            for (int x = 0; x < frame.Width; x++)
            {
                int i = (y * frame.Width + x) * 4;
                if (frame.Rgba[i] == color.R && frame.Rgba[i + 1] == color.G && frame.Rgba[i + 2] == color.B)
                    pixels.Add((x, y));
            }
        return pixels;
    }

    private static (int MinX, int MinY, int MaxX, int MaxY) PixelBox(FrameBox box, int width, int height) => (
        (int)MathF.Round((box.Left + 1) / 2 * width),
        (int)MathF.Round((1 - box.Top) / 2 * height),
        (int)MathF.Round((box.Right + 1) / 2 * width) - 1,
        (int)MathF.Round((1 - box.Bottom) / 2 * height) - 1);
}
