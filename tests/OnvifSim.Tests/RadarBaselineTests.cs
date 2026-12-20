using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using OnvifSim.Analytics;
using OnvifSim.Geometry;
using OnvifSim.GroundTruth;
using OnvifSim.Onvif;
using OnvifSim.Onvif.Services;
using OnvifSim.World;

namespace OnvifSim.Tests;

// The radar behaviour the refactoring must keep: the legacy stream's tokens, size and path, the XML
// document's existing elements and the top-down marker projection. These checks describe the public
// contract rather than pixels or bytes, so later stages can change the implementation safely.
public class RadarBaselineTests
{
    private const int Width = 1280;
    private const int Height = 720;
    private const float WorldSize = 100f;
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DefaultRadar_ExposesTheLegacyProfileTokensAndStreamShape()
    {
        var radar = new RadarModel { Id = "radar1" };

        Assert.Equal("Profile_1", RadarMedia.ProfileToken);
        Assert.Equal("VideoEncoder_1", RadarMedia.VideoEncoderToken);
        Assert.Equal("Metadata_1", RadarMedia.MetadataConfigurationToken);
        Assert.Equal("VideoAnalytics_1", RadarMedia.AnalyticsConfigurationToken);
        Assert.Equal("VideoSourceConfig_1", RadarMedia.VideoSourceConfigurationToken);
        Assert.Equal("VideoSource_1", RadarMedia.VideoSourceToken);
        Assert.Equal("Radar View", RadarMedia.EffectiveProfileName(radar));
        Assert.Equal("radar1", Assert.Single(RadarStreamsModel.Effective(radar)).Path);
        Assert.Equal((1280, 720, 10, 70), (RadarStreamsModel.DefaultWidth, RadarStreamsModel.DefaultHeight, RadarStreamsModel.DefaultFps, RadarStreamsModel.DefaultQuality));
        Assert.Equal(["VideoSource", "VideoEncoder", "Analytics", "Metadata"], RadarMedia.EffectiveConfigurations(radar));
        Assert.True(RadarMedia.SendsVideo(radar));
        Assert.True(RadarMedia.SendsAnalytics(radar));
    }

    [Fact]
    public void OldRadarJson_KeepsItsDefaultsAfterRoundTrip()
    {
        var world = JsonSerializer.Deserialize<WorldModel>(
            """{"version":1,"radars":[{"id":"radar1","name":"Virtual radar"}]}""", WorldStore.Json)!;

        var radar = Assert.Single(world.Radars);
        Assert.Equal(("radar1", "Virtual radar"), (radar.Id, radar.Name));
        Assert.Null(radar.Scopes);
        Assert.Null(radar.ProfileName);
        Assert.Null(radar.ProfileConfigurations);
        Assert.Null(radar.Metadata);
        Assert.Null(radar.AnalyticsModuleName);
    }

    [Fact]
    public void Projection_KeepsNorthUpAndFitsTheTerrainIntoTheFrame()
    {
        var world = new WorldModel
        {
            Terrain = new TerrainModel { Size = WorldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
        };
        var projection = RadarProjection.For(world, Width, Height);

        // The map fills the frame inside the marker margin (EdgePaddingPx), letterboxed left and right.
        Assert.Equal((7f, 290f, 10f), (projection.Scale, projection.OffsetX, projection.OffsetY));
        Assert.Equal((290f, 10f), projection.ToScreen(-50, -50));
        Assert.Equal((990f, 710f), projection.ToScreen(50, 50));
        Assert.Equal(projection.ToScreen(10, -20).X, projection.ToScreen(10, 20).X);
        Assert.True(projection.ToScreen(0, -25).Y < projection.ToScreen(0, 25).Y);
    }

    [Fact]
    public void RenderedMarkers_KeepTheKnownBoxesForAFixedWorld()
    {
        var world = new WorldModel
        {
            Terrain = new TerrainModel { Size = WorldSize, Resolution = 1, Heights = [0, 0, 0, 0] },
        };
        var person = new GroundTruthObject(
            RadarTestSupport.PersonId, GroundTruthClass.Person,
            new Vec3(-10, 0, 0), default, new Orientation3D(0, 0, 0),
            PersonMesh.Dimensions(1.75f), new GeoPosition(39.2, -77.35, 0));
        var car = new GroundTruthObject(
            RadarTestSupport.CarId, GroundTruthClass.Vehicle,
            new Vec3(10, 0, 0), new Vec3(8, 0, 0), new Orientation3D(90, 0, 0),
            new Vec3(1.8f, 1.45f, 4.4f), new GeoPosition(39.2, -77.35, 0));

        var view = RadarViewRenderer.Render(world, new GroundTruthFrame(Start, [person, car]), Width, Height);

        Assert.Equal([RadarTestSupport.PersonId, RadarTestSupport.CarId], view.Markers.Select(m => m.Object.Id));
        var projection = RadarProjection.For(world, Width, Height);
        var (personX, personY) = projection.ToScreen(-10, 0);
        var personBox = view.Markers[0].Box;
        float centerX = (personBox.Left + personBox.Right) / 2f * Width / 2f + Width / 2f;
        float centerY = (1 - (personBox.Top + personBox.Bottom) / 2f) * Height / 2f;
        Assert.InRange(centerX, personX - 0.5f, personX + 0.5f);
        Assert.InRange(centerY, personY - 0.5f, personY + 0.5f);
        // The outline makes the drawn box larger than the minimum marker fill.
        Assert.True((personBox.Right - personBox.Left) * Width / 2f >= RadarViewRenderer.MinMarkerPx);
        var carMarker = view.Markers[1];
        Assert.True(carMarker.Box.Top > carMarker.Box.Bottom);
        Assert.True(carMarker.Box.Right > carMarker.Box.Left);
    }

    [Fact]
    public void MetadataDocument_KeepsItsExistingGroundTruthElementsAndValues()
    {
        var truth = new GroundTruthObject(
            RadarTestSupport.PersonId, GroundTruthClass.Person,
            new Vec3(-10, 2, 4), new Vec3(1.4f, 0, 0), new Orientation3D(90, 0, 0),
            PersonMesh.Dimensions(1.75f), new GeoPosition(39.2, -77.35, 12));
        var document = MetadataDocument.WriteRadar(Start,
            [new RadarDocumentObject(1, truth, new FrameBox(-0.2f, -0.1f, -0.18f, -0.05f))]);
        RadarTestSupport.ValidateAgainstSchema(document);

        var frame = RadarTestSupport.FrameOf(XDocument.Parse(System.Text.Encoding.UTF8.GetString(document)));
        Assert.Equal("2026-01-01T12:00:00.000Z", frame.Attribute("UtcTime")!.Value);
        var obj = Assert.Single(frame.Elements(RadarTestSupport.Tt + "Object"));
        Assert.Equal("1", obj.Attribute("ObjectId")!.Value);
        Assert.Equal(RadarTestSupport.PersonId, obj.Attribute("UUID")!.Value);

        var appearance = obj.Element(RadarTestSupport.Tt + "Appearance")!;
        var bbox = appearance.Element(RadarTestSupport.Tt + "Shape")!.Element(RadarTestSupport.Tt + "BoundingBox")!;
        foreach (var name in new[] { "left", "top", "right", "bottom" })
            Assert.NotNull(bbox.Attribute(name));
        var groundTruth = RadarTestSupport.GroundTruthOf(obj);
        var position = groundTruth.Element(RadarTestSupport.Ons + "Position")!;
        Assert.Equal(-10f, float.Parse(position.Attribute("x")!.Value, CultureInfo.InvariantCulture));
        Assert.Equal(2f, float.Parse(position.Attribute("y")!.Value, CultureInfo.InvariantCulture));
        Assert.Equal(4f, float.Parse(position.Attribute("z")!.Value, CultureInfo.InvariantCulture));
        Assert.NotNull(groundTruth.Element(RadarTestSupport.Ons + "Velocity"));
        var dimensions = groundTruth.Element(RadarTestSupport.Ons + "Dimensions")!;
        Assert.NotNull(dimensions.Attribute("width"));
        Assert.NotNull(dimensions.Attribute("height"));
        Assert.NotNull(dimensions.Attribute("depth"));
        var orientation = groundTruth.Element(RadarTestSupport.Ons + "Orientation")!;
        Assert.Equal(90f, float.Parse(orientation.Attribute("yaw")!.Value, CultureInfo.InvariantCulture));
        Assert.NotNull(orientation.Attribute("pitch"));
        Assert.NotNull(orientation.Attribute("roll"));

        var geo = appearance.Element(RadarTestSupport.Tt + "GeoLocation")!;
        Assert.Equal(39.2, double.Parse(geo.Attribute("lat")!.Value, CultureInfo.InvariantCulture), 6);
        Assert.Equal(-77.35, double.Parse(geo.Attribute("lon")!.Value, CultureInfo.InvariantCulture), 6);
        Assert.Equal(12f, float.Parse(geo.Attribute("elevation")!.Value, CultureInfo.InvariantCulture));

        var behaviour = obj.Element(RadarTestSupport.Tt + "Behaviour")!;
        Assert.Equal(1.4f, float.Parse(behaviour.Element(RadarTestSupport.Tt + "Speed")!.Value, CultureInfo.InvariantCulture));
        var direction = behaviour.Element(RadarTestSupport.Tt + "Direction")!;
        Assert.Equal(0f, float.Parse(direction.Attribute("yaw")!.Value, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void SampleFrame_KeepsTwoObjectsAndTheGroundTruthExtension()
    {
        var sample = MetadataDocument.WriteSampleFrame();
        RadarTestSupport.ValidateAgainstSchema(sample);
        var frame = RadarTestSupport.FrameOf(XDocument.Parse(System.Text.Encoding.UTF8.GetString(sample)));
        var objects = frame.Elements(RadarTestSupport.Tt + "Object").ToList();
        Assert.Equal(2, objects.Count);
        Assert.Equal(["walker-1", "vehicle-1"], objects.Select(o => o.Attribute("UUID")!.Value));
        Assert.All(objects, o => Assert.NotNull(o.Descendants().FirstOrDefault(e => e.Name == RadarTestSupport.Ons + "GroundTruth")));
    }
}
