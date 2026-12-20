import { Fragment, useState } from 'react';
import { radarMjpegUrl } from '../api';
import { effectiveRadarStreams, type H264Settings, type Radar, type ServerStatus, type StreamModel, type VideoSettings } from '../model';
import { removeSelected, updateRadar, useEditor } from '../store';
import { InspectorTitle } from './FindButton';
import { BlurTextField, NumberField, Section, SelectField, TextField } from './fields';
import { StreamsEditor } from './StreamsEditor';
import { Users } from './UsersSection';
import { VideoPicture } from './VideoPicture';

// Defaults a newly added radar stream starts with: the legacy stream's full-world map settings.
const defaultRadarVideo: VideoSettings = { width: 1280, height: 720, fps: 10, quality: 70, rotate: 0 };
const defaultRadarH264: H264Settings = { width: 1280, height: 720, fps: 10, bitrateKbps: 1024, govLength: 10 };

export function RadarInspector({ radar }: { radar: Radar }) {
  const status = useEditor((s) => s.status);
  const [selectedToken, setSelectedToken] = useState<string | null>(null);
  const change = (patch: Partial<Radar>) => updateRadar({ ...radar, ...patch });
  // Removing a stream drops its Profile M settings with it, so adding a stream that reuses the token
  // later starts from the defaults. The server applies the same rule to older editors.
  const changeStreams = (next: StreamModel[]) => {
    if (radar.profileSettings == null) {
      change({ streams: next });
      return;
    }
    const tokens = new Set(next.map((stream) => stream.token.toLowerCase()));
    const kept = Object.fromEntries(
      Object.entries(radar.profileSettings).filter(([token]) => tokens.has(token.toLowerCase())),
    );
    change({ streams: next, profileSettings: Object.keys(kept).length > 0 ? kept : null });
  };
  const streams = effectiveRadarStreams(radar);
  const jpegStreams = streams.filter((stream) => stream.codec === 'jpeg');
  const selected = jpegStreams.find((stream) => stream.token === selectedToken) ?? jpegStreams[0];
  const selectedVideo = selected?.video ?? defaultRadarVideo;

  return (
    <>
      <div className="inspector-head">
        <InspectorTitle>
          <h2>
            {radar.name || radar.id} <span className="muted">{radar.id}</span>
          </h2>
        </InspectorTitle>
        {selected ? (
          <VideoPicture
            src={radarMjpegUrl(radar.id, selected.token)}
            width={selectedVideo.width}
            height={selectedVideo.height}
            alt={`Whole-world radar map of ${radar.name || radar.id}`}
          />
        ) : (
          <p className="muted">No JPEG stream is configured for preview. Add one below to show the whole-world map.</p>
        )}
      </div>
      {status && <Addresses radar={radar} status={status} />}

      <Section title="Radar">
        <TextField label="Name" value={radar.name} onChange={(name) => change({ name })} />
      </Section>

      <Section title="Preview">
        {selected ? (
          <>
            <SelectField
              label="Preview stream"
              value={selected.token}
              options={jpegStreams.map((stream) => ({
                value: stream.token,
                label: `${stream.name || stream.token} (${stream.token})`,
              }))}
              onChange={setSelectedToken}
            />
            <p className="muted">
              {selected.name || selected.token}: {selectedVideo.width} × {selectedVideo.height}, {selectedVideo.fps} fps.
              The picture covers the whole world; resolution changes detail, not which targets are shown.
            </p>
          </>
        ) : (
          <p className="muted">No JPEG stream is available for the preview.</p>
        )}
      </Section>

      <StreamsEditor
        deviceId={radar.id}
        streams={streams}
        defaultVideo={defaultRadarVideo}
        defaultH264={defaultRadarH264}
        h264Available={status?.h264 !== false}
        onChange={changeStreams}
      />

      <Section title="Access">
        <BlurTextField
          label="Bind address (empty: any)"
          value={radar.bindAddress ?? ''}
          onChange={(value) => change({ bindAddress: value.trim() === '' ? null : value.trim() })}
          placeholder="e.g. 192.168.1.20"
        />
        <NumberField label="ONVIF port (0: auto)" value={radar.onvifPort} min={0} max={65535} onChange={(onvifPort) => change({ onvifPort })} />
        <NumberField label="RTSP port (0: default)" value={radar.rtspPort} min={0} max={65535} onChange={(rtspPort) => change({ rtspPort })} />
        <Users subject="radar" users={radar.users} onChange={(users) => change({ users })} />
      </Section>

      <Section title="Profile">
        <p className="muted">
          The radar always shows the whole world. Each stream is an ONVIF profile; the radar has no zoom, crop or 3D
          marker in the scene.
        </p>
      </Section>

      <button type="button" className="danger" onClick={removeSelected}>
        Delete radar
      </button>
    </>
  );
}

function Addresses({ radar, status }: { radar: Radar; status: ServerStatus }) {
  const host = radar.bindAddress?.trim() || window.location.hostname;
  const shownHost = host.includes(':') ? `[${host}]` : host;
  const port = status.radarPorts?.[radar.id];
  const rtspPort = status.radarRtspPorts?.[radar.id] ?? status.rtspPort;
  const streams = effectiveRadarStreams(radar).filter((stream) => stream.codec !== 'h264' || status.h264);
  return (
    <>
      <dl className="addresses">
        <dt>ONVIF</dt>
        <dd>{port ? `http://${shownHost}:${port}/onvif/device_service` : 'not served (port taken?)'}</dd>
        {streams.map((stream) => (
          <Fragment key={stream.token}>
            <dt>RTSP {stream.name || (stream.codec === 'jpeg' ? 'JPEG' : 'H.264')}</dt>
            <dd>{rtspPort ? `rtsp://${shownHost}:${rtspPort}/${stream.path}` : 'not served (port taken?)'}</dd>
          </Fragment>
        ))}
      </dl>
      <p className="muted">The URI carries no credentials: clients sign in with Digest using the users below.</p>
    </>
  );
}
