import type { Radar, ServerStatus } from '../model';
import { removeSelected, updateRadar, useEditor } from '../store';
import { InspectorTitle } from './FindButton';
import { BlurTextField, NumberField, Section, TextField } from './fields';
import { Users } from './UsersSection';

// The radar's one fixed Media2 profile (RadarMedia), shown read-only: the video settings are not
// configurable in M5.
const profile = {
  name: 'Radar View',
  resolution: '1280 × 720',
  frameRate: '10 fps',
  codec: 'Motion JPEG (JPEG)',
};

export function RadarInspector({ radar }: { radar: Radar }) {
  const status = useEditor((s) => s.status);
  const change = (patch: Partial<Radar>) => updateRadar({ ...radar, ...patch });

  return (
    <>
      <div className="inspector-head">
        <InspectorTitle>
          <h2>
            {radar.name || radar.id} <span className="muted">{radar.id}</span>
          </h2>
        </InspectorTitle>
      </div>
      {status && <Addresses radar={radar} status={status} />}

      <Section title="Radar">
        <TextField label="Name" value={radar.name} onChange={(name) => change({ name })} />
      </Section>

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
          Fixed profile “{profile.name}”: {profile.resolution}, {profile.frameRate}, {profile.codec}, a synthetic top-down
          view of the whole world with an ONVIF metadata track. Its settings are read-only, and the radar has no zoom or
          3D marker.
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
  return (
    <>
      <dl className="addresses">
        <dt>ONVIF</dt>
        <dd>{port ? `http://${shownHost}:${port}/onvif/device_service` : 'not served (port taken?)'}</dd>
        <dt>RTSP {profile.name}</dt>
        <dd>{rtspPort ? `rtsp://${shownHost}:${rtspPort}/${radar.id}` : 'not served (port taken?)'}</dd>
      </dl>
      <p className="muted">The URI carries no credentials: clients sign in with Digest using the users below.</p>
    </>
  );
}
