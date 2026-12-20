using OnvifSim.Onvif.Soap;
using OnvifSim.World;
using static OnvifSim.Onvif.Services.CameraMedia;

namespace OnvifSim.Onvif.Services;

// SetVideoEncoderConfiguration for cameras and radars: the same range checks and the same values,
// written into the stream's settings in the device model. A legacy radar materializes its computed
// stream list on the first change so the explicit record becomes the single source of truth.
public static class MediaSettings
{
    public static void ApplyJpegSettings(
        OnvifRequestContext context, StreamModel stream, string encoding, int width, int height, float frameRate, float quality)
    {
        var current = context.IsRadar ? RadarStreamsModel.VideoOf(stream) : CameraMedia.VideoOf(context.Camera, stream);
        CheckEncoding(encoding, "JPEG", CameraStreamsModel.EncoderTokenOf(stream));
        CheckResolution(width, height, Resolutions(current.Width, current.Height));
        int fps = CheckedFrameRate(frameRate);
        int jpegQuality = (int)MathF.Round(quality);
        if (jpegQuality is < MinQuality or > MaxQuality)
            throw OnvifFault.ConfigModify($"Quality {quality} is outside {MinQuality}..{MaxQuality}.");

        context.Store.Update(world =>
        {
            if (context.IsRadar)
            {
                var radar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
                var target = FindOrMaterializeRadarStream(radar, stream.Token);
                var video = target.Video ??= new VideoModel();
                (video.Width, video.Height, video.Fps, video.Quality) = (width, height, fps, jpegQuality);
                return;
            }
            var camera = world.Cameras.Single(c => string.Equals(c.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            var targetCameraStream = CameraStreamsModel.Find(camera, stream.Token)
                                     ?? throw OnvifFault.NoConfig(CameraStreamsModel.EncoderTokenOf(stream));
            // A legacy stream's Video is the camera's own, so this writes where it always did.
            var cameraVideo = targetCameraStream.Video ??= new VideoModel { Rotate = camera.Video.Rotate };
            (cameraVideo.Width, cameraVideo.Height, cameraVideo.Fps, cameraVideo.Quality) = (width, height, fps, jpegQuality);
        });
    }

    public static void ApplyH264Settings(
        OnvifRequestContext context, StreamModel stream, string encoding, int width, int height, float frameRate,
        int? bitrateKbps, int? govLength)
    {
        var current = context.IsRadar ? RadarStreamsModel.H264Of(stream) : CameraMedia.H264Of(context.Camera, stream);
        CheckEncoding(encoding, "H264", CameraStreamsModel.EncoderTokenOf(stream));
        CheckResolution(width, height, Resolutions(current.Width, current.Height));
        int fps = CheckedFrameRate(frameRate);
        int bitrate = bitrateKbps ?? current.BitrateKbps;
        if (bitrate is < MinBitrateKbps or > MaxBitrateKbps)
            throw OnvifFault.ConfigModify($"Bitrate {bitrate} kbit/s is outside {MinBitrateKbps}..{MaxBitrateKbps}.");
        int gov = govLength ?? current.GovLength;
        if (gov is < MinGovLength or > MaxGovLength)
            throw OnvifFault.ConfigModify($"GOV length {gov} is outside {MinGovLength}..{MaxGovLength}.");

        var updated = new H264Model { Width = width, Height = height, Fps = fps, BitrateKbps = bitrate, GovLength = gov };
        context.Store.Update(world =>
        {
            if (context.IsRadar)
            {
                var radar = world.Radars.Single(r => string.Equals(r.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
                FindOrMaterializeRadarStream(radar, stream.Token).H264 = updated;
                return;
            }
            var camera = world.Cameras.Single(c => string.Equals(c.Id, context.Device.Id, StringComparison.OrdinalIgnoreCase));
            if (camera.Streams == null) camera.H264 = updated;
            else
            {
                var target = CameraStreamsModel.Find(camera, stream.Token)
                             ?? throw OnvifFault.NoConfig(CameraStreamsModel.EncoderTokenOf(stream));
                target.H264 = updated;
            }
        });
    }

    private static StreamModel FindOrMaterializeRadarStream(RadarModel radar, string streamToken)
    {
        radar.Streams ??= RadarStreamsModel.Effective(radar);
        return RadarStreamsModel.Find(radar, streamToken)
               ?? throw OnvifFault.NoConfig(RadarStreamsModel.EncoderTokenOf(new StreamModel { Token = streamToken }));
    }

    private static void CheckEncoding(string encoding, string expected, string token)
    {
        if (!encoding.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw OnvifFault.ConfigModify($"{token} encodes {expected}, not {encoding}.");
    }

    private static void CheckResolution(int width, int height, IReadOnlyList<(int Width, int Height)> offered)
    {
        if (!offered.Contains((width, height))) throw OnvifFault.ConfigModify($"Resolution {width}x{height} is not offered.");
    }

    private static int CheckedFrameRate(float frameRate)
    {
        int fps = (int)MathF.Round(frameRate);
        return fps is >= MinFrameRate and <= MaxFrameRate
            ? fps
            : throw OnvifFault.ConfigModify($"Frame rate {frameRate} is outside {MinFrameRate}..{MaxFrameRate}.");
    }
}
