import type { H264Settings, StreamModel, VideoSettings } from '../model';
import { BlurTextField, NumberField, Section, SelectField } from './fields';

// The sizes the Media service offers ONVIF clients (CameraMedia.StandardResolutions).
const standardResolutions = ['320x240', '640x360', '640x480', '1280x720', '1920x1080'];

// A device's video streams, each an ONVIF profile. Shared by cameras and radars: editing a legacy
// stream materializes the list; adding one picks the next free Profile_N token and a path under the
// device id. The default settings seed a newly added stream of each codec.
export function StreamsEditor({
  deviceId,
  streams,
  defaultVideo,
  defaultH264,
  h264Available,
  onChange,
}: {
  deviceId: string;
  streams: StreamModel[];
  defaultVideo: VideoSettings;
  defaultH264: H264Settings;
  h264Available: boolean;
  onChange: (streams: StreamModel[]) => void;
}) {
  const update = (index: number, patch: Partial<StreamModel>) =>
    onChange(streams.map((stream, i) => (i === index ? { ...stream, ...patch } : stream)));
  const remove = (index: number) => onChange(streams.filter((_, i) => i !== index));
  function add(codec: 'jpeg' | 'h264') {
    const token = nextStreamToken(streams);
    const number = token.slice('Profile_'.length);
    const path = `${deviceId}/stream${number}`;
    const stream: StreamModel = codec === 'jpeg'
      ? { token, name: `JPEG ${number}`, codec, path, video: { ...defaultVideo, rotate: 0 } }
      : { token, name: `H.264 ${number}`, codec, path, h264: { ...defaultH264 } };
    onChange([...streams, stream]);
  }
  return (
    <Section title="Streams">
      {streams.map((stream, index) => (
        <StreamCard
          key={stream.token}
          stream={stream}
          defaultVideo={defaultVideo}
          defaultH264={defaultH264}
          h264Available={h264Available}
          onChange={(patch) => update(index, patch)}
          onRemove={streams.length > 1 ? () => remove(index) : undefined}
        />
      ))}
      {streams.length < 8 && (
        <div className="stream-add">
          <button type="button" onClick={() => add('jpeg')}>
            Add JPEG stream
          </button>
          <button type="button" onClick={() => add('h264')}>
            Add H.264 stream
          </button>
        </div>
      )}
    </Section>
  );
}

function StreamCard({
  stream,
  defaultVideo,
  defaultH264,
  h264Available,
  onChange,
  onRemove,
}: {
  stream: StreamModel;
  defaultVideo: VideoSettings;
  defaultH264: H264Settings;
  h264Available: boolean;
  onChange: (patch: Partial<StreamModel>) => void;
  onRemove?: () => void;
}) {
  const video = stream.video ?? defaultVideo;
  const h264 = stream.h264 ?? defaultH264;
  return (
    <div className="stream-card">
      <div className="stream-head">
        <strong>{stream.name || stream.token}</strong>
        <span className="muted">
          {stream.token} · {stream.codec === 'jpeg' ? 'JPEG' : 'H.264'}
        </span>
        {onRemove && (
          <button type="button" onClick={onRemove}>
            Remove
          </button>
        )}
      </div>
      <BlurTextField label="Stream name" value={stream.name} onChange={(name) => onChange({ name })} />
      <BlurTextField label="RTSP path" value={stream.path} onChange={(path) => onChange({ path })} />
      {stream.codec === 'jpeg' ? (
        <>
          <ResolutionField
            width={video.width}
            height={video.height}
            onChange={(width, height) => onChange({ video: { ...video, width, height } })}
          />
          <NumberField label="Frame rate" value={video.fps} min={1} max={30} onChange={(fps) => onChange({ video: { ...video, fps } })} />
          <NumberField label="Quality" value={video.quality} min={1} max={100} slider onChange={(quality) => onChange({ video: { ...video, quality } })} />
        </>
      ) : (
        <>
          {!h264Available && <p className="muted">ffmpeg is unavailable; ONVIF and RTSP hide this stream until it is.</p>}
          <ResolutionField
            width={h264.width}
            height={h264.height}
            onChange={(width, height) => onChange({ h264: { ...h264, width, height } })}
          />
          <NumberField label="Frame rate" value={h264.fps} min={1} max={30} onChange={(fps) => onChange({ h264: { ...h264, fps } })} />
          <NumberField label="Bitrate, kbit/s" value={h264.bitrateKbps} min={64} max={16384} step={64} onChange={(bitrateKbps) => onChange({ h264: { ...h264, bitrateKbps } })} />
          <NumberField label="Key frame every" value={h264.govLength} min={1} max={300} onChange={(govLength) => onChange({ h264: { ...h264, govLength } })} />
        </>
      )}
    </div>
  );
}

function nextStreamToken(streams: StreamModel[]): string {
  let highest = 0;
  for (const stream of streams) {
    const number = /^Profile_(\d+)$/.exec(stream.token);
    if (number) highest = Math.max(highest, Number(number[1]));
  }
  return `Profile_${highest + 1}`;
}

function ResolutionField({ width, height, onChange }: { width: number; height: number; onChange: (width: number, height: number) => void }) {
  const current = `${width}x${height}`;
  const sizes = standardResolutions.includes(current) ? standardResolutions : [...standardResolutions, current];
  return (
    <SelectField
      label="Resolution"
      value={current}
      options={sizes.map((size) => ({ value: size, label: size.replace('x', ' × ') }))}
      onChange={(size) => {
        const [w, h] = size.split('x').map(Number);
        onChange(w, h);
      }}
    />
  );
}
