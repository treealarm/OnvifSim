import { Fragment, useState } from 'react';
import {
  aircraftKindNames,
  effectiveStreams,
  kindColor,
  type CameraModel,
  type PtzSettings,
  type ServerStatus,
  type Vec3,
} from '../model';
import { changeCameraKind, removeSelected, updateCamera, useEditor } from '../store';
import { CameraPicture } from './CameraPicture';
import { DeviceIoSection } from './DeviceIoSection';
import { InspectorTitle } from './FindButton';
import { BlurTextField, CheckboxField, ColorField, NumberField, Section, SelectField, TextField } from './fields';
import { PtzControl } from './PtzControl';
import { StreamsEditor } from './StreamsEditor';
import { Users } from './UsersSection';

const kindOptions = [
  { value: 'fixed', label: 'Fixed' },
  { value: 'ptz', label: 'PTZ' },
] as const;

const rotateOptions = [
  { value: '0', label: 'Upright' },
  { value: '90', label: '90° clockwise' },
  { value: '180', label: '180°' },
  { value: '270', label: '90° anticlockwise' },
] as const;

export function CameraInspector({ camera }: { camera: CameraModel }) {
  const head = useEditor((s) => s.heads[camera.id]);
  const status = useEditor((s) => s.status);
  const vehicles = useEditor((s) => s.world?.vehicles ?? []);
  const aircraftList = useEditor((s) => s.world?.aircraft ?? []);
  const mounted = Boolean(camera.mountedOnVehicleId || camera.mountedOnAircraftId);
  const hostValue = camera.mountedOnVehicleId
    ? `vehicle:${camera.mountedOnVehicleId}`
    : camera.mountedOnAircraftId
      ? `aircraft:${camera.mountedOnAircraftId}`
      : '';
  const change = (patch: Partial<CameraModel>) => updateCamera({ ...camera, ...patch });
  const changePosition = (patch: Partial<Vec3>) => change({ position: { ...camera.position, ...patch } });
  const changeMetadata = (patch: Partial<CameraModel['metadata']>) => change({ metadata: { ...camera.metadata, ...patch } });
  const [showBoxes, setShowBoxes] = useState(true);
  // The relay and input states as a caption on the picture, which is where a device of a camera is
  // shown: it has no shape in the world.
  const [showDevices, setShowDevices] = useState(true);

  return (
    <>
      {/* Pinned: while a property is being changed the picture stays in sight, showing the change
          at once instead of scrolling away with the form. */}
      <div className="inspector-head">
        <InspectorTitle>
          <h2>
            {camera.name || camera.id} <span className="muted">{camera.id}</span>
          </h2>
        </InspectorTitle>
        <CameraPicture camera={camera} showBoxes={showBoxes} showDevices={showDevices} />
      </div>
      {camera.kind === 'ptz' && camera.ptz && <PtzControl camera={camera} ptz={camera.ptz} head={head} />}
      {status && <Addresses camera={camera} status={status} />}

      <Section title="Camera">
        <TextField label="Name" value={camera.name} onChange={(name) => change({ name })} />
        <SelectField label="Kind" value={camera.kind} options={kindOptions} onChange={(kind) => void changeCameraKind(camera, kind)} />
        <CheckboxField label="Degree grid" checked={camera.angleGrid} onChange={(angleGrid) => change({ angleGrid })} />
        <ColorField
          label="Colour"
          value={camera.color ?? kindColor(camera.kind)}
          onChange={(color) => change({ color })}
        />
      </Section>

      <Section title={mounted ? 'Mount on the host' : camera.kind === 'ptz' ? 'Mount' : 'Placement'}>
        <SelectField
          label="Mounted on"
          value={hostValue}
          options={[
            { value: '', label: 'Standing on the ground' },
            ...vehicles.map((v) => ({ value: `vehicle:${v.id}`, label: `Car ${v.id}` })),
            ...aircraftList.map((a) => ({ value: `aircraft:${a.id}`, label: `${aircraftKindNames[a.kind]} ${a.id}` })),
          ]}
          onChange={(value) => {
            const separator = value.indexOf(':');
            const kind = separator < 0 ? '' : value.slice(0, separator);
            const id = separator < 0 ? '' : value.slice(separator + 1);
            change({
              mountedOnVehicleId: kind === 'vehicle' ? id : null,
              mountedOnAircraftId: kind === 'aircraft' ? id : null,
            });
          }}
        />
        <p className="muted">On a car or an aircraft, the camera rides it: its place and picture move along the route.</p>
        <NumberField label={mounted ? 'X (right)' : 'X (east)'} value={camera.position.x} step={0.5} onChange={(x) => changePosition({ x })} />
        <NumberField label={mounted ? 'Z (back)' : 'Z (south)'} value={camera.position.z} step={0.5} onChange={(z) => changePosition({ z })} />
        <NumberField label={mounted ? 'Above the host' : 'Above ground'} value={camera.position.y} min={0} step={0.5} onChange={(y) => changePosition({ y })} />
        <NumberField label="Heading" value={camera.heading} min={0} max={360} slider onChange={(heading) => change({ heading })} />
        <NumberField label="Pitch" value={camera.pitch} min={-90} max={90} slider onChange={(pitch) => change({ pitch })} />
        <NumberField label="Roll" value={camera.roll} min={-180} max={180} slider onChange={(roll) => change({ roll })} />
        <SelectField
          label="Picture turned"
          value={String(camera.video.rotate) as (typeof rotateOptions)[number]['value']}
          options={rotateOptions}
          onChange={(rotate) => change({ video: { ...camera.video, rotate: Number(rotate) } })}
        />
        {camera.kind === 'fixed' && (
          <NumberField label="Field of view" value={camera.hFov} min={1} max={170} slider onChange={(hFov) => change({ hFov })} />
        )}
      </Section>

      {camera.kind === 'ptz' && camera.ptz && <PtzLimits ptz={camera.ptz} onChange={(ptz) => change({ ptz })} />}

      {/* Before the streams: a relay and the input it drives are what an installer wires, and the
          section is of no use buried under two panels of encoder settings. */}
      <DeviceIoSection camera={camera} showDevices={showDevices} onShowDevices={setShowDevices} />

      <StreamsEditor
        deviceId={camera.id}
        streams={effectiveStreams(camera)}
        defaultVideo={camera.video}
        defaultH264={camera.h264}
        h264Available={status?.h264 !== false}
        onChange={(streams) => change({ streams })}
      />

      <Section title="Image">
        <NumberField label="Brightness" value={camera.imaging.brightness} min={0} max={100} slider onChange={(brightness) => change({ imaging: { ...camera.imaging, brightness } })} />
        <NumberField label="Contrast" value={camera.imaging.contrast} min={0} max={100} slider onChange={(contrast) => change({ imaging: { ...camera.imaging, contrast } })} />
        <NumberField label="Saturation" value={camera.imaging.colorSaturation} min={0} max={100} slider onChange={(colorSaturation) => change({ imaging: { ...camera.imaging, colorSaturation } })} />
      </Section>

      <Section title="Analytics">
        <CheckboxField label="Detect people" checked={camera.metadata.analytics} onChange={(analytics) => changeMetadata({ analytics })} />
        {camera.kind === 'ptz' && (
          <CheckboxField label="PTZ position in metadata" checked={camera.metadata.ptzStatus} onChange={(ptzStatus) => changeMetadata({ ptzStatus })} />
        )}
        <CheckboxField label="Boxes on the picture" checked={showBoxes} onChange={setShowBoxes} />
      </Section>

      <Section title="Recording">
        <NumberField label="Kept, hours" value={camera.recordingRetentionHours} min={1} max={8760}
          onChange={(recordingRetentionHours) => change({ recordingRetentionHours })} />
      </Section>

      <Section title="Access">
        <BlurTextField
          label="Bind address (empty: any)"
          value={camera.bindAddress ?? ''}
          onChange={(value) => change({ bindAddress: value.trim() === '' ? null : value.trim() })}
          placeholder="e.g. 192.168.1.20"
        />
        <NumberField label="ONVIF port (0: auto)" value={camera.onvifPort} min={0} max={65535} onChange={(onvifPort) => change({ onvifPort })} />
        <NumberField label="RTSP port (0: default)" value={camera.rtspPort} min={0} max={65535} onChange={(rtspPort) => change({ rtspPort })} />
        <Users subject="camera" users={camera.users} onChange={(users) => change({ users })} />
      </Section>

      <button type="button" className="danger" onClick={removeSelected}>
        Delete camera
      </button>
    </>
  );
}

function Addresses({ camera, status }: { camera: CameraModel; status: ServerStatus }) {
  const host = camera.bindAddress?.trim() || window.location.hostname;
  const shownHost = host.includes(':') ? `[${host}]` : host;
  const port = status.onvifPorts[camera.id];
  const rtspPort = status.rtspPorts?.[camera.id] ?? status.rtspPort;
  const user = camera.users[0];
  const credentials = user ? `${encodeURIComponent(user.username)}:${encodeURIComponent(user.password)}@` : '';
  const streams = effectiveStreams(camera).filter((stream) => stream.codec !== 'h264' || status.h264);
  return (
    <dl className="addresses">
      <dt>ONVIF</dt>
      <dd>{port ? `http://${shownHost}:${port}/onvif/device_service` : 'not served (port taken?)'}</dd>
      {streams.map((stream) => (
        <Fragment key={stream.token}>
          <dt>RTSP {stream.name || (stream.codec === 'jpeg' ? 'JPEG' : 'H.264')}</dt>
          <dd>{rtspPort ? `rtsp://${credentials}${shownHost}:${rtspPort}/${stream.path}` : 'not served (port taken?)'}</dd>
        </Fragment>
      ))}
      <dt>RTSP replay</dt>
      <dd>{rtspPort ? `rtsp://${credentials}${shownHost}:${rtspPort}/${camera.id}/replay` : 'not served (port taken?)'}</dd>
    </dl>
  );
}

function PtzLimits({ ptz, onChange }: { ptz: PtzSettings; onChange: (ptz: PtzSettings) => void }) {
  const change = (patch: Partial<PtzSettings>) => onChange({ ...ptz, ...patch });
  return (
    <Section title="PTZ head">
      <NumberField label="Pan from" value={ptz.panMin} min={-360} max={360} onChange={(panMin) => change({ panMin })} />
      <NumberField label="Pan to" value={ptz.panMax} min={-360} max={360} onChange={(panMax) => change({ panMax })} />
      <NumberField label="Tilt from" value={ptz.tiltMin} min={-90} max={90} onChange={(tiltMin) => change({ tiltMin })} />
      <NumberField label="Tilt to" value={ptz.tiltMax} min={-90} max={90} onChange={(tiltMax) => change({ tiltMax })} />
      <NumberField label="Wide view" value={ptz.fovWide} min={1} max={170} onChange={(fovWide) => change({ fovWide })} />
      <NumberField label="Tele view" value={ptz.fovTele} min={1} max={170} onChange={(fovTele) => change({ fovTele })} />
      <NumberField label="Pan speed, °/s" value={ptz.panSpeed} min={1} max={720} onChange={(panSpeed) => change({ panSpeed })} />
      <NumberField label="Tilt speed, °/s" value={ptz.tiltSpeed} min={1} max={720} onChange={(tiltSpeed) => change({ tiltSpeed })} />
      <NumberField label="Zoom speed, range/s" value={ptz.zoomSpeed} min={0.01} max={10} step={0.05} onChange={(zoomSpeed) => change({ zoomSpeed })} />
      <CheckboxField label="ONVIF pan reversed" checked={ptz.panReverse} onChange={(panReverse) => change({ panReverse })} />
      <CheckboxField label="ONVIF tilt reversed" checked={ptz.tiltReverse} onChange={(tiltReverse) => change({ tiltReverse })} />
    </Section>
  );
}
