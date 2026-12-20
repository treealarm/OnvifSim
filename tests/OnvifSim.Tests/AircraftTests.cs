using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OnvifLib;
using OnvifSim.Analytics;
using OnvifSim.Editor;
using OnvifSim.Geometry;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;
using OnvifSim.Ptz;
using OnvifSim.Rendering;
using OnvifSim.Streaming;
using OnvifSim.World;

namespace OnvifSim.Tests;

// Where an aircraft is along its 3D route and how its body is turned, deterministically.
public class AircraftMotionTests
{
    private const string AircraftId = "aircraft-1";
    private const float Speed = 10f;
    private const float BaseAltitude = 50f;
    // Times from the epoch keep the route arithmetic in these tests at whole metres.
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    private static void Near(Vec3 expected, Vec3 actual, float tolerance = 1e-2f) =>
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tolerance &&
            MathF.Abs(expected.Y - actual.Y) <= tolerance &&
            MathF.Abs(expected.Z - actual.Z) <= tolerance,
            $"expected {expected}, got {actual}");

    [Fact]
    public void FixedWing_FollowsIts3DRouteDeterministically()
    {
        var aircraft = new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.FixedWing,
            Speed = Speed,
            Route = [new Vec3(0, BaseAltitude, 0), new Vec3(0, BaseAltitude, -60), new Vec3(0, BaseAltitude, -120)],
        };
        var now = Start.AddSeconds(2);

        var first = AircraftMotion.PoseAt(aircraft, now);
        var second = AircraftMotion.PoseAt(aircraft, now);

        Assert.Equal(first, second);
        Near(new Vec3(0, BaseAltitude, -20), first.Position);
        Near(new Vec3(0, 0, -Speed), first.Velocity);
        Assert.Equal(0f, first.Yaw, 3);
        Assert.Equal(0f, first.Pitch, 3);
        Assert.Equal(0f, first.Roll, 3);
        Assert.True(first.Moving);
        Assert.Equal(Speed, first.Speed, 3);
    }

    [Fact]
    public void OnePointRoute_IsHoveringLevelWithoutDirection()
    {
        var aircraft = new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.Quadcopter,
            Speed = Speed,
            Heading = 90,
            Route = [new Vec3(4, 75, 8)],
        };
        var now = Start.AddSeconds(99);

        var pose = AircraftMotion.PoseAt(aircraft, now);
        var truth = Assert.Single(new GroundTruthProvider().Capture(new WorldModel { Aircraft = [aircraft] }, now).Objects);

        Assert.False(pose.Moving);
        Assert.Equal(new Vec3(4, 75, 8), pose.Position);
        Assert.Equal(new Vec3(0, 0, 0), pose.Velocity);
        Assert.Equal(90f, pose.Yaw, 3);
        Assert.Equal((0f, 0f), (pose.Pitch, pose.Roll));
        Assert.Null(truth.Direction);
        Assert.Equal(0f, truth.Speed);
    }

    [Fact]
    public void AircraftAltitude_IsAbsolute_NotTerrainHeight()
    {
        var world = new WorldModel
        {
            Geo = new GeoModel { Latitude = 39.2, Longitude = -77.35, Elevation = 10 },
            Terrain = new TerrainModel { Size = 100, Resolution = 1, Heights = [50, 50, 50, 50] },
            Aircraft = [new AircraftModel { Id = AircraftId, Route = [new Vec3(0, 80, 0)] }],
        };

        var obj = Assert.Single(new GroundTruthProvider().Capture(world, Start).Objects);

        Assert.Equal(80f, obj.Position.Y, 3);
        Assert.Equal(world.Geo.Elevation + 80, obj.Geo.Elevation, 3);
        Assert.Equal(GroundTruthClass.Aircraft, obj.Class);
    }

    [Fact]
    public void FixedWing_ClimbsAlongTheSegment_AndBanksIntoTheNextTurn()
    {
        // 30 m north and 40 m up is 50 m of flight: at 10 m/s, two seconds is 20 m along.
        var climbing = new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.FixedWing,
            Speed = Speed,
            Route = [new Vec3(0, BaseAltitude, 0), new Vec3(0, BaseAltitude + 40, -30)],
        };
        var climb = AircraftMotion.PoseAt(climbing, Start.AddSeconds(2));
        Near(new Vec3(0, BaseAltitude + 16, -12), climb.Position);
        Near(new Vec3(0, 8, -6), climb.Velocity);
        Assert.Equal(0f, climb.Yaw, 3);
        Assert.Equal(MathF.Atan2(40, 30) * 180 / MathF.PI, climb.Pitch, 2);

        // A right turn towards the next leg banks right, up to the cap.
        var turning = new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.FixedWing,
            Speed = 20,
            Route = [new Vec3(0, 100, 0), new Vec3(0, 100, -40), new Vec3(40, 100, -40)],
        };
        var bank = AircraftMotion.PoseAt(turning, Start.AddSeconds(1));
        Near(new Vec3(0, 100, -20), bank.Position);
        Assert.Equal(0f, bank.Yaw, 3);
        Assert.Equal(AircraftMotion.FixedWingMaxBank, bank.Roll, 3);
    }

    [Fact]
    public void Quadcopter_FlyingSideways_HasBodyAndTravelDirectionsApart()
    {
        const float bodyHeading = 0f;
        const float droneWidth = 1.5f;
        const float droneHeight = 0.5f;
        const float droneLength = 1.8f;
        // West and up: 30 m west and 40 m up is 50 m of flight; two seconds is 20 m along.
        var aircraft = new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.Quadcopter,
            Speed = Speed,
            Heading = bodyHeading,
            Width = droneWidth,
            Height = droneHeight,
            Length = droneLength,
            Route = [new Vec3(0, BaseAltitude, 0), new Vec3(-30, BaseAltitude + 40, 0)],
        };
        var now = Start.AddSeconds(2);
        var pose = AircraftMotion.PoseAt(aircraft, now);
        var truth = Assert.Single(new GroundTruthProvider().Capture(new WorldModel { Aircraft = [aircraft] }, now).Objects);

        Near(new Vec3(-12, BaseAltitude + 16, 0), pose.Position);
        Near(new Vec3(-6, 8, 0), pose.Velocity);
        Assert.Equal(bodyHeading, pose.Yaw, 3);
        var expectedClimb = MathF.Atan2(40, 30) * 180 / MathF.PI;
        Assert.Equal(expectedClimb, pose.Pitch, 2);
        Assert.True(pose.Roll < 0, $"moving left of the body banks left, got {pose.Roll}");

        Assert.Equal(pose.Yaw, truth.Orientation.Yaw, 3);
        Assert.Equal(pose.Pitch, truth.Orientation.Pitch, 3);
        Assert.Equal(pose.Roll, truth.Orientation.Roll, 3);
        Assert.Equal(GroundTruthClass.Drone, truth.Class);
        Assert.Equal(new Vec3(droneWidth, droneHeight, droneLength), truth.Dimensions);

        // Direction comes from velocity: west is yaw 180°, the climb is pitch 53.13°.
        var direction = truth.Direction!.Value;
        Assert.Equal(180f, direction.Yaw!.Value, 3);
        Assert.Equal(expectedClimb, direction.Pitch!.Value, 2);
        Assert.NotEqual(truth.Orientation.Yaw, direction.Yaw.Value);
    }

    [Fact]
    public void AircraftClimbingStraightUp_ReportsOnlyPitchInDirection()
    {
        var aircraft = new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.Quadcopter,
            Speed = Speed,
            Route = [new Vec3(0, BaseAltitude, 0), new Vec3(0, BaseAltitude + 40, 0)],
        };
        var now = Start.AddSeconds(1);

        var truth = Assert.Single(new GroundTruthProvider().Capture(new WorldModel { Aircraft = [aircraft] }, now).Objects);

        Assert.Equal(Speed, truth.Velocity.Y, 3);
        Assert.Equal(BaseAltitude + Speed, truth.Position.Y, 3);
        Assert.Null(truth.Direction!.Value.Yaw);
        Assert.Equal(90f, truth.Direction!.Value.Pitch!.Value, 3);
    }

    [Fact]
    public void Orientation3D_MatchesTheAircraftPosesBasis()
    {
        var aircraft = new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.FixedWing,
            Speed = Speed,
            Route = [new Vec3(0, BaseAltitude, 0), new Vec3(30, BaseAltitude + 40, -30)],
        };

        var pose = AircraftMotion.PoseAt(aircraft, Start.AddSeconds(1));
        var expected = Orientation.FromAngles(pose.Yaw, pose.Pitch, pose.Roll);

        Assert.Equal(expected.Forward, pose.Orientation.Forward);
        Assert.Equal(expected.Right, pose.Orientation.Right);
        Assert.Equal(expected.Up, pose.Orientation.Up);
        Assert.Equal(expected.Forward, new Orientation3D(pose.Yaw, pose.Pitch, pose.Roll).ToOrientation().Forward);
    }
}

// The radar's view of aircraft and the metadata document it writes for them.
public class AircraftGroundTruthTests
{
    private const string FixedWingId = "wing-1";
    private const string DroneId = "drone-1";
    private const int FrameWidth = 1280;
    private const int FrameHeight = 720;
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddSeconds(2);
    private const float Altitude = 50f;
    private const float Speed = 10f;

    private static AircraftModel FixedWing() => new()
    {
        Id = FixedWingId,
        Kind = AircraftKind.FixedWing,
        Speed = Speed,
        Width = 11,
        Height = 3,
        Length = 8,
        Route = [new Vec3(0, Altitude, 0), new Vec3(0, Altitude + 40, -30)],
    };

    private static AircraftModel SidewaysDrone() => new()
    {
        Id = DroneId,
        Kind = AircraftKind.Quadcopter,
        Speed = Speed,
        Heading = 0,
        Width = 1.5f,
        Height = 0.5f,
        Length = 1.8f,
        Route = [new Vec3(0, Altitude, 0), new Vec3(-30, Altitude + 40, 0)],
    };

    private static WorldModel World() => new()
    {
        Geo = new GeoModel { Latitude = 39.2, Longitude = -77.35, Elevation = 10 },
        Terrain = new TerrainModel { Size = 400, Resolution = 1, Heights = [0, 0, 0, 0] },
        Aircraft = [FixedWing(), SidewaysDrone()],
    };

    private static float Attr(XElement element, string name) =>
        float.Parse(element.Attribute(name)!.Value, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void RadarDocument_CarriesAircraftClassesPositionVelocityDimensionsAndDirection()
    {
        var world = World();
        var truthFrame = new GroundTruthProvider().Capture(world, Now);
        var view = RadarViewRenderer.Render(world, truthFrame, FrameWidth, FrameHeight);
        Assert.Equal(truthFrame.Objects.Count, view.Markers.Count);
        var objects = view.Markers.Select((marker, index) => new RadarDocumentObject(index + 1, marker.Object, marker.Box)).ToList();

        var bytes = MetadataDocument.WriteRadar(Now, objects);

        RadarTestSupport.ValidateAgainstSchema(bytes);
        var frame = RadarTestSupport.FrameOf(XDocument.Parse(Encoding.UTF8.GetString(bytes)));
        var documents = frame.Elements(RadarTestSupport.Tt + "Object").ToDictionary(o => o.Attribute("UUID")!.Value);
        Assert.Equal(2, documents.Count);
        var truths = truthFrame.Objects.ToDictionary(o => o.Id);

        AssertDocumentObject(documents[FixedWingId], truths[FixedWingId], "Aircraft");
        AssertDocumentObject(documents[DroneId], truths[DroneId], "Drone");
        var droneBehaviour = documents[DroneId].Element(RadarTestSupport.Tt + "Behaviour")!;
        var droneDirection = droneBehaviour.Element(RadarTestSupport.Tt + "Direction")!;
        Assert.Equal(180f, Attr(droneDirection, "yaw"), 2);
        Assert.Equal(MathF.Atan2(40, 30) * 180 / MathF.PI, Attr(droneDirection, "pitch"), 2);
    }

    private static void AssertDocumentObject(XElement documentObject, GroundTruthObject truth, string expectedClass)
    {
        var truthElement = RadarTestSupport.GroundTruthOf(documentObject);
        var position = truthElement.Element(RadarTestSupport.Ons + "Position")!;
        Assert.Equal(truth.Position.X, Attr(position, "x"), 2);
        Assert.Equal(truth.Position.Y, Attr(position, "y"), 2);
        Assert.Equal(truth.Position.Z, Attr(position, "z"), 2);
        var velocity = truthElement.Element(RadarTestSupport.Ons + "Velocity")!;
        Assert.Equal(truth.Velocity.X, Attr(velocity, "x"), 2);
        Assert.Equal(truth.Velocity.Y, Attr(velocity, "y"), 2);
        Assert.Equal(truth.Velocity.Z, Attr(velocity, "z"), 2);
        var dimensions = truthElement.Element(RadarTestSupport.Ons + "Dimensions")!;
        Assert.Equal(truth.Dimensions.X, Attr(dimensions, "width"), 2);
        Assert.Equal(truth.Dimensions.Y, Attr(dimensions, "height"), 2);
        Assert.Equal(truth.Dimensions.Z, Attr(dimensions, "depth"), 2);
        var orientation = truthElement.Element(RadarTestSupport.Ons + "Orientation")!;
        Assert.Equal(truth.Orientation.Yaw, Attr(orientation, "yaw"), 2);
        Assert.Equal(truth.Orientation.Pitch, Attr(orientation, "pitch"), 2);
        Assert.Equal(truth.Orientation.Roll, Attr(orientation, "roll"), 2);

        var appearance = documentObject.Element(RadarTestSupport.Tt + "Appearance")!;
        var objectClass = appearance.Element(RadarTestSupport.Tt + "Class")!;
        Assert.Equal("Other", objectClass.Element(RadarTestSupport.Tt + "ClassCandidate")!.Element(RadarTestSupport.Tt + "Type")!.Value);
        Assert.Equal(expectedClass, objectClass.Elements(RadarTestSupport.Tt + "Type").Single().Value);

        var behaviour = documentObject.Element(RadarTestSupport.Tt + "Behaviour")!;
        Assert.Equal(truth.Speed, float.Parse(behaviour.Element(RadarTestSupport.Tt + "Speed")!.Value,
            System.Globalization.CultureInfo.InvariantCulture), 2);
        var direction = behaviour.Element(RadarTestSupport.Tt + "Direction")!;
        Assert.Equal(truth.Direction!.Value.Yaw!.Value, Attr(direction, "yaw"), 2);
        Assert.Equal(truth.Direction!.Value.Pitch!.Value, Attr(direction, "pitch"), 2);
    }

    [Fact]
    public void CameraMetadata_ClassesAircraftLikeTheRadar()
    {
        var camera = new CameraModel { Id = "cam", Metadata = new MetadataModel { Analytics = true } };
        var frame = new AnalyticsFrame(Now, camera,
        [
            new TrackedObject(1, FixedWingId, DetectionKind.Aircraft, new FrameBox(-0.2f, 0.1f, -0.1f, -0.1f), default),
            new TrackedObject(2, DroneId, DetectionKind.Drone, new FrameBox(0.1f, 0.1f, 0.2f, -0.1f), default),
        ], null);

        var document = XDocument.Parse(Encoding.UTF8.GetString(MetadataDocument.Write(frame)));
        var objects = RadarTestSupport.FrameOf(document).Elements(RadarTestSupport.Tt + "Object")
            .ToDictionary(o => o.Attribute("UUID")!.Value);

        foreach (var (id, expected) in new[] { (FixedWingId, "Aircraft"), (DroneId, "Drone") })
        {
            var objectClass = objects[id].Element(RadarTestSupport.Tt + "Appearance")!.Element(RadarTestSupport.Tt + "Class")!;
            Assert.Equal("Other", objectClass.Element(RadarTestSupport.Tt + "ClassCandidate")!.Element(RadarTestSupport.Tt + "Type")!.Value);
            Assert.Equal(expected, objectClass.Elements(RadarTestSupport.Tt + "Type").Single().Value);
        }
    }

    [Fact]
    public void RadarView_DrawsAnAircraftMarker_AtLeastMinSize_AndBoxMatchesPaintedPixels()
    {
        var world = new WorldModel
        {
            Terrain = new TerrainModel { Size = 200, Resolution = 1, Heights = [0, 0, 0, 0] },
            Aircraft = [SidewaysDrone()],
        };
        var frame = new GroundTruthProvider().Capture(world, Now);
        var view = RadarViewRenderer.Render(world, frame, FrameWidth, FrameHeight);
        var marker = Assert.Single(view.Markers);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        for (int y = 0; y < FrameHeight; y++)
            for (int x = 0; x < FrameWidth; x++)
            {
                int i = (y * FrameWidth + x) * 4;
                bool fill = view.Frame.Rgba[i] == RadarViewRenderer.AircraftColor.R &&
                            view.Frame.Rgba[i + 1] == RadarViewRenderer.AircraftColor.G &&
                            view.Frame.Rgba[i + 2] == RadarViewRenderer.AircraftColor.B;
                bool outline = view.Frame.Rgba[i] == RadarViewRenderer.OutlineColor.R &&
                               view.Frame.Rgba[i + 1] == RadarViewRenderer.OutlineColor.G &&
                               view.Frame.Rgba[i + 2] == RadarViewRenderer.OutlineColor.B;
                if (!fill && !outline) continue;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        Assert.True(minX <= maxX, "the aircraft marker is painted");
        Assert.True(maxX - minX + 1 >= RadarViewRenderer.MinMarkerPx, "marker is at least 12 px wide");
        Assert.True(maxY - minY + 1 >= RadarViewRenderer.MinMarkerPx, "marker is at least 12 px tall");
        var (sx, sy) = RadarProjection.For(world, FrameWidth, FrameHeight).ToScreen(marker.Object.Position);
        Assert.InRange(MathF.Abs((minX + maxX + 1) / 2f - sx), 0, 0.5f);
        Assert.InRange(MathF.Abs((minY + maxY + 1) / 2f - sy), 0, 0.5f);
        var box = marker.Box;
        Assert.Equal(minX, (int)MathF.Round((box.Left + 1) / 2 * FrameWidth));
        Assert.Equal(maxX, (int)MathF.Round((box.Right + 1) / 2 * FrameWidth) - 1);
    }
}

// Aircraft through the camera's eyes: detection, occlusion, class consistency with the radar, cameras
// mounted on them and the host staying out of its own picture and analytics.
public class AircraftCameraTests
{
    private const string AircraftId = "aircraft-1";
    private const string WingId = "wing-1";
    private const string DroneId = "drone-1";
    private const string CameraId = "cam-air";
    private const string HouseId = "house";
    private const float Speed = 10f;
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddSeconds(2);

    private static TerrainModel FlatTerrain() => new() { Size = 200, Resolution = 16, Heights = new float[17 * 17] };

    private static AircraftModel AircraftOf(AircraftKind kind) => kind == AircraftKind.FixedWing
        ? new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.FixedWing,
            Speed = Speed,
            Width = 11,
            Height = 3,
            Length = 8,
            Route = [new Vec3(0, 50, 0), new Vec3(0, 90, -30)],
        }
        : new AircraftModel
        {
            Id = AircraftId,
            Kind = AircraftKind.Quadcopter,
            Speed = Speed,
            Heading = 0,
            Width = 1.5f,
            Height = 1.5f,
            Length = 1.5f,
            Route = [new Vec3(0, 50, 0), new Vec3(-30, 90, 0)],
        };

    private static WorldModel WorldWithCamera() => new()
    {
        Terrain = FlatTerrain(),
        Cameras = [new CameraModel { Id = "cam", Position = new Vec3(0, 2, 0), Heading = 0, HFov = 70 }],
    };

    [Fact]
    public void CameraDetectsAircraft_WithTheSameClassAsTheRadar()
    {
        var world = WorldWithCamera();
        world.Aircraft.Add(new AircraftModel
        {
            Id = WingId, Kind = AircraftKind.FixedWing, Speed = 0, Width = 11, Height = 3, Length = 8,
            Route = [new Vec3(0, 8, -30)],
        });
        world.Aircraft.Add(new AircraftModel
        {
            Id = DroneId, Kind = AircraftKind.Quadcopter, Speed = 0, Width = 1.5f, Height = 1.5f, Length = 1.5f,
            Route = [new Vec3(6, 8, -30)],
        });
        var snapshot = new SceneState.Snapshot(world, RenderScene.Build(world));

        var sightings = ObjectDetector.Detect(snapshot, world.Cameras[0], default, Now);
        var truth = new GroundTruthProvider().Capture(world, Now).Objects.ToDictionary(o => o.Id);

        Assert.Contains(sightings, s => s.ObjectId == WingId && s.Kind == DetectionKind.Aircraft);
        Assert.Contains(sightings, s => s.ObjectId == DroneId && s.Kind == DetectionKind.Drone);
        Assert.Equal(GroundTruthClass.Aircraft, truth[WingId].Class);
        Assert.Equal(GroundTruthClass.Drone, truth[DroneId].Class);
    }

    [Fact]
    public void AircraftBehindAHouse_IsHiddenFromTheCamera_ButSeenByTheRadar()
    {
        var world = WorldWithCamera();
        world.Objects.Add(new WorldObject
        {
            Id = HouseId, Type = "house", Position = new Vec3(0, 0, -15), Scale = new Vec3(12, 12, 8),
        });
        world.Aircraft.Add(new AircraftModel
        {
            Id = AircraftId, Kind = AircraftKind.FixedWing, Speed = 0, Width = 11, Height = 3, Length = 8,
            Route = [new Vec3(0, 5, -35)],
        });
        var snapshot = new SceneState.Snapshot(world, RenderScene.Build(world));

        Assert.Empty(ObjectDetector.Detect(snapshot, world.Cameras[0], default, Now));
        var frame = new GroundTruthProvider().Capture(world, Now);
        var view = RadarViewRenderer.Render(world, frame, 1280, 720);
        Assert.Equal([AircraftId], frame.Objects.Select(o => o.Id));
        Assert.Equal([AircraftId], view.Markers.Select(m => m.Object.Id));
    }

    [Theory]
    [InlineData(AircraftKind.FixedWing)]
    [InlineData(AircraftKind.Quadcopter)]
    public void CameraOnAircraft_FollowsHostPositionAndFullOrientation(AircraftKind kind)
    {
        var world = new WorldModel { Terrain = FlatTerrain() };
        var aircraft = AircraftOf(kind);
        world.Aircraft.Add(aircraft);
        var camera = new CameraModel
        {
            Id = CameraId, MountedOnAircraftId = AircraftId, Position = new Vec3(1.5f, 2, 3),
            Heading = 0, Pitch = 0, Roll = 0, HFov = 60,
        };
        world.Cameras.Add(camera);

        var flight = AircraftMotion.PoseAt(aircraft, Now);
        var host = flight.Orientation;
        var pose = CameraPose.From(camera, world, Now, default);

        var expectedPosition = new Vector3(flight.Position.X, flight.Position.Y, flight.Position.Z) +
            host.ToWorld(new Vector3(camera.Position.X, camera.Position.Y, camera.Position.Z));
        Assert.True(Vector3.Distance(expectedPosition, pose.Position) < 1e-4f);
        Assert.True(Vector3.Distance(host.Forward, pose.Forward) < 1e-4f);
        Assert.True(Vector3.Distance(host.Right, pose.Right) < 1e-4f);
        Assert.True(Vector3.Distance(host.Up, pose.Up) < 1e-4f);

        var truth = Assert.Single(new GroundTruthProvider().Capture(world, Now).Objects);
        var metadata = new Orientation3D(truth.Orientation.Yaw, truth.Orientation.Pitch, truth.Orientation.Roll).ToOrientation();
        Assert.True(Vector3.Distance(metadata.Forward, pose.Forward) < 1e-4f);
        Assert.True(Vector3.Distance(metadata.Right, pose.Right) < 1e-4f);
        Assert.True(Vector3.Distance(metadata.Up, pose.Up) < 1e-4f);
        Assert.NotEqual(0f, flight.Pitch, 2);
        Assert.NotEqual(0f, flight.Roll, 2);

        var later = CameraPose.From(camera, world, Now.AddSeconds(1), default);
        Assert.True(Vector3.Distance(pose.Position, later.Position) > 1f, "the camera moves with its host");
        Assert.True(Vector3.Distance(pose.Forward, later.Forward) > 1e-3f || Vector3.Distance(pose.Position, later.Position) > 1f);
    }

    [Fact]
    public void CameraOnAircraft_DoesNotSeeItsOwnHost()
    {
        var world = new WorldModel { Terrain = FlatTerrain() };
        world.Aircraft.Add(AircraftOf(AircraftKind.Quadcopter));
        world.Cameras.Add(new CameraModel
        {
            Id = CameraId, MountedOnAircraftId = AircraftId, Position = new Vec3(0, 1, 0), Heading = 0, HFov = 70,
        });
        var snapshot = new SceneState.Snapshot(world, RenderScene.Build(world));

        var sightings = ObjectDetector.Detect(snapshot, world.Cameras[0], default, Now);

        Assert.DoesNotContain(sightings, s => s.ObjectId == AircraftId);
    }

    [Fact]
    public void CameraOnAircraft_HostIsNotDrawnInItsOwnPicture()
    {
        const string MarkerId = "box";
        var terrain = FlatTerrain();
        var marker = new WorldObject
        {
            Id = MarkerId, Type = "box", Position = new Vec3(0, 20, -70), Scale = new Vec3(6, 6, 6), Color = "#ff0000",
        };
        var mounted = new WorldModel
        {
            Terrain = terrain,
            Objects = [marker],
            Aircraft =
            [
                new AircraftModel
                {
                    Id = AircraftId, Kind = AircraftKind.Quadcopter, Speed = Speed, Width = 1.5f, Height = 1.5f, Length = 1.5f,
                    Route = [new Vec3(0, 20, -40)],
                },
            ],
            Cameras =
            [
                new CameraModel
                {
                    Id = CameraId, MountedOnAircraftId = AircraftId, Position = new Vec3(0, 0.5f, 0), Heading = 0, HFov = 70,
                },
            ],
        };
        var free = new WorldModel
        {
            Terrain = terrain,
            Objects = [marker],
            Cameras =
            [
                new CameraModel
                {
                    Id = CameraId, Position = new Vec3(0, 20.5f, -40), Heading = 0, HFov = 70,
                },
            ],
        };
        using var dir = new TempDir();
        var store = new WorldStore(dir.Path);
        store.Replace(mounted);
        var scene = new SceneState(store);
        var time = new FakeTimeProvider(Now);
        var renderer = new CachingFrameRenderer(time);
        var mountedFrame = renderer.RenderFrame(scene.Current, scene.Current.World.Cameras[0], default, 320, 180).Rgba.ToArray();

        store.Replace(free);
        var freeFrame = renderer.RenderFrame(scene.Current, scene.Current.World.Cameras[0], default, 320, 180).Rgba.ToArray();

        Assert.Equal(freeFrame, mountedFrame);
    }

    [Fact]
    public void PtzCameraOnAircraft_ComposesItsHeadWithTheHostsFullOrientation()
    {
        var world = new WorldModel { Terrain = FlatTerrain() };
        var aircraft = AircraftOf(AircraftKind.Quadcopter);
        world.Aircraft.Add(aircraft);
        var camera = new CameraModel
        {
            Id = CameraId,
            Kind = CameraKind.Ptz,
            MountedOnAircraftId = AircraftId,
            Position = new Vec3(0, 0.4f, 0),
            Heading = 10,
            Pitch = -5,
            Roll = 2,
            Ptz = new PtzModel { TiltMin = -90, TiltMax = 90 },
        };
        var head = new PtzPosition(30, -20, 0);

        var pose = CameraPose.From(camera, world, Now, head);
        var expected = AircraftMotion.PoseAt(aircraft, Now).Orientation
            .Compose(Orientation.FromAngles(camera.Heading, camera.Pitch, camera.Roll))
            .Compose(Orientation.FromAngles(head.Pan, head.Tilt, 0));

        Assert.True(Vector3.Distance(expected.Forward, pose.Forward) < 1e-5f);
        Assert.True(Vector3.Distance(expected.Right, pose.Right) < 1e-5f);
        Assert.True(Vector3.Distance(expected.Up, pose.Up) < 1e-5f);
    }

    [Fact]
    public void CameraWithMissingHost_FallsBackToItsOwnPlace()
    {
        var world = new WorldModel { Terrain = FlatTerrain() };
        var camera = new CameraModel
        {
            Id = CameraId, MountedOnAircraftId = "missing-aircraft", Position = new Vec3(1, 2, 3), Heading = 45, HFov = 60,
        };
        world.Cameras.Add(camera);

        var pose = CameraPose.From(camera, world, Now, default);
        var standing = CameraPose.From(camera, new Terrain(world.Terrain), default);

        Assert.Equal(standing.Position, pose.Position);
        Assert.Equal(standing.Forward, pose.Forward);
        Assert.Equal(standing.Right, pose.Right);
        Assert.Equal(standing.Up, pose.Up);
    }

    [Fact]
    public void WorldWithAircraft_SerialisesTheListAndLoadsAnOldWorldWithoutIt()
    {
        var old = JsonSerializer.Deserialize<WorldModel>("""{"version":1}""", WorldStore.Json)!;
        Assert.Empty(old.Aircraft);

        var world = new WorldModel();
        world.Aircraft.Add(AircraftOf(AircraftKind.Quadcopter));
        var json = JsonSerializer.Serialize(world, WorldStore.Json);
        Assert.Contains("\"aircraft\":", json);
        var back = JsonSerializer.Deserialize<WorldModel>(json, WorldStore.Json)!;
        var aircraft = Assert.Single(back.Aircraft);
        Assert.Equal((AircraftId, AircraftKind.Quadcopter, 0f), (aircraft.Id, aircraft.Kind, aircraft.Heading!.Value));
    }

    [Fact]
    public void Validation_ChecksAircraftAndCameraHosts()
    {
        WorldModel ValidWorld() => new()
        {
            Terrain = FlatTerrain(),
            Aircraft =
            [
                new AircraftModel
                {
                    Id = AircraftId, Kind = AircraftKind.Quadcopter, Speed = 10, Width = 1, Height = 1, Length = 1,
                    Route = [new Vec3(0, 10, 0)],
                },
            ],
            Vehicles = [new VehicleModel { Id = "car", Route = [new GroundPoint(0, 0)] }],
            Walkers = [new WalkerModel { Id = "person", Route = [new GroundPoint(0, 0)] }],
            Cameras =
            [
                new CameraModel { Id = CameraId, MountedOnAircraftId = AircraftId, Position = new Vec3(0, 1, 0) },
            ],
        };
        WorldValidation.Check(ValidWorld(), onvifBasePort: 8001);

        var bothHosts = ValidWorld();
        bothHosts.Cameras[0].MountedOnVehicleId = "car";
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(bothHosts, onvifBasePort: 8001));

        var missingHost = ValidWorld();
        missingHost.Cameras[0].MountedOnAircraftId = "missing";
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(missingHost, onvifBasePort: 8001));

        var duplicateId = ValidWorld();
        duplicateId.Walkers.Add(new WalkerModel { Id = AircraftId, Route = [new GroundPoint(0, 0)] });
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(duplicateId, onvifBasePort: 8001));

        var emptyRoute = ValidWorld();
        emptyRoute.Aircraft[0].Route = [];
        Assert.Throws<InvalidWorldException>(() => WorldValidation.Check(emptyRoute, onvifBasePort: 8001));
    }
}

// The editor API: aircraft are added, edited and deleted by id, have a pose and meshes, and follow
// the same validation rules as the rest of the world.
public class AircraftEditorTests(SimFactory factory) : IClassFixture<SimFactory>
{
    private const string AircraftId = "edit-drone";
    private const string FixedWingId = "edit-wing";
    private const string HostedCameraId = "cam-on-air";
    private const string FixedWingKind = "fixedWing";
    private const string QuadcopterKind = "quadcopter";

    private static System.Net.Http.Json.JsonContent Body(object value) =>
        System.Net.Http.Json.JsonContent.Create(value, options: WorldStore.Json);

    [Fact]
    public async Task Aircraft_AreAddedEditedAndDeleted_ByTheirId()
    {
        var client = factory.CreateClient();
        var route = new[]
        {
            new { x = 0f, y = 60f, z = 0f },
            new { x = 40f, y = 80f, z = 0f },
        };
        var created = await client.PutAsync($"/api/aircraft/{AircraftId}", Body(new
        {
            kind = QuadcopterKind, route, speed = 12f, width = 1.2f, height = 0.6f, length = 1.4f,
            detectable = false, heading = 30f,
        }));
        Assert.Equal(System.Net.HttpStatusCode.NoContent, created.StatusCode);
        try
        {
            var store = factory.Services.GetRequiredService<WorldStore>();
            var aircraft = store.Current.Aircraft.Single(a => a.Id == AircraftId);
            Assert.Equal(AircraftKind.Quadcopter, aircraft.Kind);
            Assert.Equal(2, aircraft.Route.Count);
            Assert.Equal((12f, false, 30f), (aircraft.Speed, aircraft.Detectable, aircraft.Heading!.Value));

            var poseResponse = await client.GetAsync($"/api/aircraft/{AircraftId}/pose");
            Assert.Equal(System.Net.HttpStatusCode.OK, poseResponse.StatusCode);
            using var pose = JsonDocument.Parse(await poseResponse.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.String, pose.RootElement.GetProperty("utcTime").ValueKind);
            Assert.True(pose.RootElement.GetProperty("moving").GetBoolean());
            Assert.InRange(pose.RootElement.GetProperty("y").GetSingle(), 60f, 80f);

            var updated = await client.PutAsync($"/api/aircraft/{AircraftId}", Body(new
            {
                kind = FixedWingKind, route, speed = 25f, width = 10f, height = 3f, length = 8f, detectable = true,
            }));
            Assert.Equal(System.Net.HttpStatusCode.NoContent, updated.StatusCode);
            Assert.Equal(AircraftKind.FixedWing, store.Current.Aircraft.Single(a => a.Id == AircraftId).Kind);

            var invalid = await client.PutAsync($"/api/aircraft/{AircraftId}", Body(new
            {
                kind = FixedWingKind, route = Array.Empty<object>(), speed = 10f,
            }));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalid.StatusCode);

            Assert.Equal(System.Net.HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/aircraft/{AircraftId}")).StatusCode);
            Assert.DoesNotContain(store.Current.Aircraft, a => a.Id == AircraftId);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/aircraft/{AircraftId}")).StatusCode);
        }
        finally
        {
            await client.DeleteAsync($"/api/aircraft/{AircraftId}");
        }
    }

    [Fact]
    public async Task AircraftMeshes_AreIndexedTrianglesKeyedByTheIdsSent()
    {
        var response = await factory.CreateClient().PostAsync("/api/aircraft/meshes", Body(new object[]
        {
            new { id = FixedWingId, kind = FixedWingKind, width = 11f, height = 3f, length = 8f },
            new { id = AircraftId, kind = QuadcopterKind, width = 1.5f, height = 0.6f, length = 1.8f },
        }));
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        using var meshes = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var id in new[] { FixedWingId, AircraftId })
        {
            var mesh = meshes.RootElement.GetProperty(id);
            Assert.True(Convert.FromBase64String(mesh.GetProperty("positions").GetString()!).Length > 0);
            Assert.True(Convert.FromBase64String(mesh.GetProperty("indices").GetString()!).Length > 0);
        }
    }

    [Fact]
    public async Task EditingACamera_KeepsItsAircraftHost()
    {
        var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<WorldStore>();
        try
        {
            Assert.Equal(System.Net.HttpStatusCode.NoContent, (await client.PutAsync($"/api/aircraft/{AircraftId}", Body(new
            {
                kind = QuadcopterKind, route = new[] { new { x = 0f, y = 30f, z = 0f } }, speed = 5f,
                width = 1.2f, height = 0.5f, length = 1.4f,
            }))).StatusCode);
            var camera = new
            {
                id = HostedCameraId, name = "on air", kind = "fixed", mountedOnAircraftId = AircraftId,
                position = new { x = 0f, y = 0.4f, z = 0f },
            };
            Assert.Equal(System.Net.HttpStatusCode.NoContent,
                (await client.PutAsync($"/api/cameras/{HostedCameraId}", Body(camera))).StatusCode);
            var saved = store.Current.Cameras.Single(c => c.Id == HostedCameraId);
            Assert.Equal((AircraftId, null), (saved.MountedOnAircraftId, saved.MountedOnVehicleId));
            var pose = JsonDocument.Parse(await client.GetStringAsync($"/api/cameras/{HostedCameraId}/pose")).RootElement;
            Assert.InRange(pose.GetProperty("position").GetProperty("y").GetSingle(), 30f, 31f);
        }
        finally
        {
            await client.DeleteAsync($"/api/cameras/{HostedCameraId}");
            await client.DeleteAsync($"/api/aircraft/{AircraftId}");
        }
    }
}

// Geolocation of a camera mounted on an aircraft, as an ONVIF client sees it.
public class AircraftOnvifTests(SimFactory factory) : IClassFixture<SimFactory>
{
    private const string AircraftId = "onvif-drone";
    private const string CameraId = "onvif-air-cam";
    private const string UserName = "admin";
    private const string UserPassword = "admin";
    private const float Speed = 10f;
    private const float Altitude = 50f;

    private WorldStore Store => factory.Services.GetRequiredService<WorldStore>();
    private OnvifHost Onvif => factory.Services.GetRequiredService<OnvifHost>();

    [Fact]
    public async Task CameraOnAircraft_ReportsHostPose_AndRefusesSetGeoLocation()
    {
        var original = Store.Current;
        try
        {
            Store.Update(world =>
            {
                world.Aircraft.Add(new AircraftModel
                {
                    Id = AircraftId, Kind = AircraftKind.Quadcopter, Speed = Speed, Heading = 0,
                    Width = 1.5f, Height = 0.5f, Length = 1.8f,
                    Route = [new Vec3(0, Altitude, 0), new Vec3(-30, Altitude + 40, 0)],
                });
                world.Cameras.Add(new CameraModel
                {
                    Id = CameraId, Name = "air camera", Kind = CameraKind.Fixed, MountedOnAircraftId = AircraftId,
                    Position = new Vec3(0, 0.5f, 0), Heading = 0, HFov = 60,
                    Users = [new UserModel { Username = UserName, Password = UserPassword }],
                });
            });
            await RadarOnvifTest.WaitForPortAsync(factory, CameraId);
            var client = Camera.Create("127.0.0.1", Onvif.PortOf(CameraId)!.Value, UserName, UserPassword, timeout: 10);

            var entity = Assert.Single(await client.GetGeoLocationAsync());

            Assert.False(entity.Fixed);
            Assert.NotNull(entity.Location);
            Assert.NotNull(entity.Orientation);
            var expectedClimb = MathF.Atan2(40, 30) * 180 / MathF.PI;
            Assert.Equal(expectedClimb, MathF.Abs(entity.Orientation!.Pitch!.Value), 1);
            Assert.True(MathF.Abs(entity.Orientation.Roll!.Value) > 10f, $"the sideways drone banks: {entity.Orientation.Roll}");
            Assert.True(entity.Location!.ElevationMeters!.Value > Altitude, "the camera flies at the aircraft's altitude");

            var target = new OnvifGeoLocation(39.2, -77.35, Altitude);
            var error = await Assert.ThrowsAnyAsync<Exception>(() =>
                client.SetGeoLocationAsync(new OnvifLocationEntity("Device", CameraId, target)));
            Assert.Contains("aircraft", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Store.Replace(original);
        }
    }
}
