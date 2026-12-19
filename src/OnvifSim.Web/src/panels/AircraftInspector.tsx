import {
  aircraftKindNames,
  type Aircraft,
  type AircraftKind,
  type Vec3,
} from '../model';
import { aircraftPresets, removeSelected, startDrawing, updateAircraft } from '../store';
import { CheckboxField, ColorField, NumberField, Section, SelectField } from './fields';
import { InspectorTitle } from './FindButton';

const kinds: { value: AircraftKind; label: string }[] = [
  { value: 'fixedWing', label: 'Fixed-wing aircraft' },
  { value: 'quadcopter', label: 'Quadcopter' },
];

export function AircraftInspector({ aircraft }: { aircraft: Aircraft }) {
  const change = (patch: Partial<Aircraft>) => updateAircraft({ ...aircraft, ...patch });
  const changePoint = (index: number, patch: Partial<Vec3>) =>
    change({ route: aircraft.route.map((p, i) => (i === index ? { ...p, ...patch } : p)) });

  // Another kind takes that kind's size, pace, paint and altitude; the route stays.
  function changeKind(kind: AircraftKind) {
    const preset = aircraftPresets[kind];
    change({
      kind,
      speed: preset.speed,
      width: preset.width,
      height: preset.height,
      length: preset.length,
      color: preset.color,
      heading: null,
    });
  }

  return (
    <>
      <InspectorTitle>
        <h2>
          {aircraftKindNames[aircraft.kind]} <span className="muted">{aircraft.id}</span>
        </h2>
      </InspectorTitle>
      <Section title="Flight">
        <SelectField label="Kind" value={aircraft.kind} options={kinds} onChange={changeKind} />
        <NumberField label="Speed, m/s" value={aircraft.speed} min={0} max={400} step={1} onChange={(speed) => change({ speed })} />
        <CheckboxField
          label="Closed loop"
          checked={aircraft.return === 'loop'}
          onChange={(closed) => change({ return: closed ? 'loop' : 'reverse' })}
        />
        <p className="muted">Closed, it flies round the route; open, it turns round at the last point and flies back.</p>
        <CheckboxField label="Seen by analytics" checked={aircraft.detectable} onChange={(detectable) => change({ detectable })} />
        {aircraft.kind === 'quadcopter' && (
          <>
            <CheckboxField
              label="Face the way it flies"
              checked={aircraft.heading == null}
              onChange={(follow) => change({ heading: follow ? null : 0 })}
            />
            {aircraft.heading != null && (
              <NumberField
                label="Body heading"
                value={aircraft.heading}
                min={0}
                max={360}
                slider
                onChange={(heading) => change({ heading })}
              />
            )}
            <p className="muted">Off, the body keeps its own heading and can fly sideways or backwards.</p>
          </>
        )}
      </Section>
      <Section title="Body">
        <NumberField label="Width, m" value={aircraft.width} min={0.1} max={100} step={0.1} onChange={(width) => change({ width })} />
        <NumberField label="Height, m" value={aircraft.height} min={0.1} max={50} step={0.1} onChange={(height) => change({ height })} />
        <NumberField label="Length, m" value={aircraft.length} min={0.1} max={100} step={0.1} onChange={(length) => change({ length })} />
        <ColorField label="Paint" value={aircraft.color ?? '#e8ebf0'} onChange={(color) => change({ color })} />
      </Section>
      <Section title="Points">
        <p className="muted">Altitude is absolute, in world metres; the route keeps it explicitly over hills and valleys.</p>
        <ol className="points">
          {aircraft.route.map((point, index) => (
            <li key={index}>
              <NumberField label={`${index + 1}: X`} value={point.x} step={1} onChange={(x) => changePoint(index, { x })} />
              <NumberField label="Z" value={point.z} step={1} onChange={(z) => changePoint(index, { z })} />
              <NumberField label="Altitude" value={point.y} step={1} onChange={(y) => changePoint(index, { y })} />
              <button
                type="button"
                disabled={aircraft.route.length <= 1}
                onClick={() => change({ route: aircraft.route.filter((_, i) => i !== index) })}
              >
                Remove point {index + 1}
              </button>
            </li>
          ))}
        </ol>
        <button type="button" onClick={() => startDrawing(aircraft.kind === 'quadcopter' ? 'drone' : 'aircraft', aircraft.id)}>
          Add points at the end
        </button>
      </Section>
      <button type="button" className="danger" onClick={removeSelected}>
        Delete aircraft
      </button>
    </>
  );
}
