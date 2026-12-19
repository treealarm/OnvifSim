using Microsoft.Extensions.DependencyInjection;
using OnvifSim.Geometry;
using OnvifSim.GroundTruth;
using OnvifSim.Rendering;
using OnvifSim.World;

namespace OnvifSim.Tests;

public class GroundTruthTests
{
    private const string WalkerId = "walker-1";
    private const string VehicleId = "car-1";
    private const float WalkSpeed = 1.4f;
    private const float DriveSpeed = 8f;
    private const float PersonHeight = 1.8f;
    private const float CarWidth = 1.9f;
    private const float CarHeight = 1.5f;
    private const float CarLength = 4.6f;
    private const float RouteLength = 10f;
    // From PersonMesh's body proportions: shoulder/arm width and depth as fractions of the height.
    private const float ShoulderWidthFraction = 0.38f;
    private const float BodyDepthFraction = 0.14f;

    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(20000);
    private readonly GroundTruthProvider _provider = new();

    private static WorldModel WorldWith(WalkerModel? walker = null, VehicleModel? vehicle = null)
    {
        var world = new WorldModel();
        if (walker is not null) world.Walkers.Add(walker);
        if (vehicle is not null) world.Vehicles.Add(vehicle);
        return world;
    }

    [Fact]
    public void Walker_MatchesWalkerMotionAtTheSameMoment()
    {
        var walker = new WalkerModel
        {
            Id = WalkerId,
            Route = [new GroundPoint(0, 0), new GroundPoint(RouteLength, 0)],
            Speed = WalkSpeed,
        };
        var world = WorldWith(walker: walker);
        var now = Start.AddSeconds(4);

        var frame = _provider.Capture(world, now);
        var obj = Assert.Single(frame.Objects);
        var pose = WalkerMotion.PoseAt(walker, now);

        Assert.Equal(now, frame.UtcTime);
        Assert.Equal((pose.X, pose.Z), (obj.Position.X, obj.Position.Z));
        Assert.Equal(pose.Heading, obj.Orientation.Yaw);
        Assert.Equal((0f, 0f), (obj.Orientation.Pitch, obj.Orientation.Roll));
        Assert.Equal(WalkerId, obj.Id);
        Assert.Equal(GroundTruthClass.Person, obj.Class);
    }

    [Fact]
    public void Vehicle_MatchesVehicleMotionAtTheSameMoment()
    {
        var vehicle = new VehicleModel
        {
            Id = VehicleId,
            Route = [new GroundPoint(0, 0), new GroundPoint(0, 40)],
            Speed = DriveSpeed,
            Width = CarWidth,
            Height = CarHeight,
            Length = CarLength,
        };
        var world = WorldWith(vehicle: vehicle);
        var now = Start.AddSeconds(2);

        var obj = Assert.Single(_provider.Capture(world, now).Objects);
        var pose = VehicleMotion.PoseAt(vehicle, now);

        Assert.Equal((pose.X, pose.Z), (obj.Position.X, obj.Position.Z));
        Assert.Equal(pose.Heading, obj.Orientation.Yaw);
        Assert.Equal((0f, 0f), (obj.Orientation.Pitch, obj.Orientation.Roll));
        Assert.Equal(new Vec3(CarWidth, CarHeight, CarLength), obj.Dimensions);
        Assert.Equal(VehicleId, obj.Id);
        Assert.Equal(GroundTruthClass.Vehicle, obj.Class);
    }

    [Theory]
    [InlineData(0f, 0f, 0f)]
    [InlineData(90f, 0f, 0f)]
    [InlineData(-135f, 20f, 0f)]
    [InlineData(37f, -12f, 45f)]
    public void Orientation3D_UsesTheSameBasisAsOrientationFromAngles(float yaw, float pitch, float roll)
    {
        var expected = Orientation.FromAngles(yaw, pitch, roll);
        var actual = new Orientation3D(yaw, pitch, roll).ToOrientation();

        Assert.Equal(expected.Forward, actual.Forward);
        Assert.Equal(expected.Right, actual.Right);
        Assert.Equal(expected.Up, actual.Up);

        var angles = Orientation3D.FromOrientation(expected);
        Assert.Equal(yaw, angles.Yaw, 3);
        Assert.Equal(pitch, angles.Pitch, 3);
        Assert.Equal(roll, angles.Roll, 3);
    }

    [Fact]
    public void DetectableFalse_DoesNotExcludePersonOrVehicle()
    {
        var walker = new WalkerModel { Id = WalkerId, Route = [new GroundPoint(0, 0)], Detectable = false };
        var vehicle = new VehicleModel { Id = VehicleId, Route = [new GroundPoint(5, 5)], Detectable = false };

        var frame = _provider.Capture(WorldWith(walker, vehicle), Start);

        Assert.Equal([WalkerId, VehicleId], frame.Objects.Select(o => o.Id));
    }

    [Fact]
    public void AOnePointRoute_StandsStill_WithNoDirection()
    {
        var walker = new WalkerModel { Id = WalkerId, Route = [new GroundPoint(3, 4)], Speed = WalkSpeed };
        var vehicle = new VehicleModel { Id = VehicleId, Route = [new GroundPoint(5, 6)], Speed = DriveSpeed };

        var frame = _provider.Capture(WorldWith(walker, vehicle), Start.AddSeconds(7));

        Assert.All(frame.Objects, obj =>
        {
            Assert.Equal(new Vec3(0, 0, 0), obj.Velocity);
            Assert.Equal(0f, obj.Speed);
            Assert.Null(obj.Direction);
        });
    }

    [Fact]
    public void AZeroSpeedWalker_KeepsItsStandingHeading_ButHasNoVelocity()
    {
        var walker = new WalkerModel
        {
            Id = WalkerId,
            Route = [new GroundPoint(3, 4), new GroundPoint(3 + RouteLength, 4)],
            Speed = 0,
        };
        var now = Start.AddSeconds(5);

        var obj = Assert.Single(_provider.Capture(WorldWith(walker: walker), now).Objects);
        var pose = WalkerMotion.PoseAt(walker, now);

        Assert.Equal(pose.Heading, obj.Orientation.Yaw);
        Assert.Equal(new Vec3(0, 0, 0), obj.Velocity);
        Assert.Null(obj.Direction);
    }

    [Fact]
    public void PersonDimensions_AreTheStaticBody_NotTheStride()
    {
        var walker = new WalkerModel
        {
            Id = WalkerId,
            Route = [new GroundPoint(0, 0), new GroundPoint(RouteLength, 0)],
            Speed = WalkSpeed,
            Height = PersonHeight,
        };
        var world = WorldWith(walker: walker);
        // A quarter of a second later the walker has covered part of a stride, so arms and legs swing
        // at different angles; the static body dimensions do not change.
        var still = Assert.Single(_provider.Capture(world, Start).Objects);
        var striding = Assert.Single(_provider.Capture(world, Start.AddSeconds(0.25)).Objects);

        var expected = new Vec3(ShoulderWidthFraction * PersonHeight, PersonHeight, BodyDepthFraction * PersonHeight);
        Assert.Equal(expected, PersonMesh.Dimensions(PersonHeight));
        Assert.Equal(expected, still.Dimensions);
        Assert.Equal(still.Dimensions, striding.Dimensions);
    }

    [Fact]
    public void OnASlope_PositionAndGeoUseTheTerrainHeight()
    {
        var world = new WorldModel
        {
            Geo = new GeoModel { Latitude = 39.2, Longitude = -77.35, Elevation = 10 },
            Terrain = new TerrainModel { Size = 100, Resolution = 1, Heights = [0, 10, 0, 10] },
            Walkers = [new WalkerModel { Id = WalkerId, Route = [new GroundPoint(0, 0)], Height = PersonHeight }],
        };

        var obj = Assert.Single(_provider.Capture(world, Start).Objects);

        var terrainHeight = new Terrain(world.Terrain).HeightAt(0, 0);
        Assert.Equal(5f, terrainHeight, 3);
        Assert.Equal(terrainHeight, obj.Position.Y, 3);
        Assert.Equal(WorldGeo.ToGeo(world, obj.Position), obj.Geo);
        Assert.Equal(world.Geo.Elevation + terrainHeight, obj.Geo.Elevation, 3);
        Assert.Equal(world.Geo.Latitude, obj.Geo.Latitude, 9);
        Assert.Equal(world.Geo.Longitude, obj.Geo.Longitude, 9);
    }

    // The control table: X east, Z south; north is (0, -1), east (+1, 0), south (0, +1), west (-1, 0).
    // yaw 0° is right of the device (east) and 90° is ahead (north).
    [Theory]
    [InlineData(0f, -1f, 90f)]
    [InlineData(1f, 0f, 0f)]
    [InlineData(0f, 1f, -90f)]
    [InlineData(-1f, 0f, 180f)]
    public void Direction_Yaw_FollowsTheControlTable(float east, float south, float yaw)
    {
        var walker = new WalkerModel
        {
            Id = WalkerId,
            Route = [new GroundPoint(0, 0), new GroundPoint(east * RouteLength, south * RouteLength)],
            Speed = WalkSpeed,
        };

        var obj = Assert.Single(_provider.Capture(WorldWith(walker: walker), Start.AddSeconds(3)).Objects);

        Assert.Equal(east * WalkSpeed, obj.Velocity.X, 3);
        Assert.Equal(0f, obj.Velocity.Y);
        Assert.Equal(south * WalkSpeed, obj.Velocity.Z, 3);
        Assert.Equal(WalkSpeed, obj.Speed, 3);
        Assert.Equal(yaw, obj.Direction!.Value.Yaw!.Value, 3);
        Assert.Null(obj.Direction!.Value.Pitch);
    }

    [Fact]
    public void Direction_ComesFromVelocity_NotOrientation()
    {
        // Facing north but moving east: the direction of travel is east, yaw 0°.
        var obj = new GroundTruthObject(
            WalkerId,
            GroundTruthClass.Person,
            new Vec3(0, 0, 0),
            new Vec3(WalkSpeed, 0, 0),
            new Orientation3D(0, 0, 0),
            PersonMesh.Dimensions(PersonHeight),
            new GeoPosition(0, 0, 0));

        Assert.Equal(0f, obj.Direction!.Value.Yaw!.Value, 3);
        Assert.Null(obj.Direction!.Value.Pitch);
    }

    [Fact]
    public void SameWorldAndTime_ProduceTheSameFrame()
    {
        var walker = new WalkerModel
        {
            Id = WalkerId,
            Route = [new GroundPoint(0, 0), new GroundPoint(RouteLength, RouteLength)],
            Speed = WalkSpeed,
        };
        var vehicle = new VehicleModel
        {
            Id = VehicleId,
            Route = [new GroundPoint(4, 0), new GroundPoint(4, 30)],
            Speed = DriveSpeed,
        };
        var world = WorldWith(walker, vehicle);
        var now = Start.AddSeconds(6.5);

        var first = _provider.Capture(world, now);
        var second = _provider.Capture(world, now);

        Assert.Equal(now, first.UtcTime);
        Assert.Empty(first.Deleted);
        Assert.Equal(first.Objects, second.Objects);
    }
}

// The provider is one singleton the app hands to every radar.
public class GroundTruthServiceTests(SimFactory factory) : IClassFixture<SimFactory>
{
    [Fact]
    public void Provider_IsASingleton_AndTwoRadarsGetTheSameObjects()
    {
        var provider = factory.Services.GetRequiredService<GroundTruthProvider>();
        Assert.Same(provider, factory.Services.GetRequiredService<GroundTruthProvider>());

        var world = factory.Services.GetRequiredService<WorldStore>().Current;
        var now = DateTimeOffset.UnixEpoch.AddDays(20000);
        var first = provider.Capture(world, now);
        var second = provider.Capture(world, now);

        Assert.NotEmpty(first.Objects);
        Assert.Equal(first.Objects, second.Objects);
    }
}
