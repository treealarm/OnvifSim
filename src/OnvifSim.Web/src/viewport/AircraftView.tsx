import { Line } from '@react-three/drei';
import { useFrame, useThree, type ThreeEvent } from '@react-three/fiber';
import { useRef } from 'react';
import type { BufferGeometry, Group } from 'three';
import { aircraftPoseAt, type Aircraft, type Vec3 } from '../model';
import { select, useEditor, type Selection } from '../store';
import { useAircraftGeometries, aircraftKey } from './aircraftGeometry';
import { basisQuaternion, cameraBasis } from './orientation';

// Aircraft flying their 3D routes in the viewport, on the browser's clock by the same rule as the
// server's AircraftMotion (aircraftPoseAt). Each one is turned by its full orientation and its route
// is drawn where the waypoints are, at their absolute altitude.
export function AircraftView({ aircraft }: { aircraft: Aircraft[] }) {
  const selection = useEditor((s) => s.selection);
  const isSelected = (id: string) => selection?.kind === 'aircraft' && selection.id === id;
  const geometries = useAircraftGeometries(aircraft);
  return (
    <>
      {aircraft.map((craft) => (
        <AircraftInstance
          key={craft.id}
          aircraft={craft}
          geometry={geometries.get(aircraftKey(craft))}
          selected={isSelected(craft.id)}
        />
      ))}
      <AircraftDrawingPreview />
    </>
  );
}

function selectOnClick(selection: Selection) {
  return (e: ThreeEvent<MouseEvent>) => {
    if (e.delta > 4 || useEditor.getState().tool.kind !== 'select') return;
    e.stopPropagation();
    select(selection);
  };
}

function routePoints(craft: Aircraft): Vec3[] {
  if (craft.return === 'loop' && craft.route.length > 2) return [...craft.route, craft.route[0]];
  return craft.route;
}

function AircraftInstance({
  aircraft,
  geometry,
  selected,
}: {
  aircraft: Aircraft;
  geometry: BufferGeometry | undefined;
  selected: boolean;
}) {
  const body = useRef<Group>(null);
  useFrame(() => {
    const group = body.current;
    if (!group) return;
    const pose = aircraftPoseAt(aircraft, Date.now());
    group.position.set(pose.x, pose.y, pose.z);
    group.quaternion.copy(basisQuaternion(cameraBasis(pose.yaw, pose.pitch, pose.roll)));
  });
  const route = routePoints(aircraft);
  return (
    <>
      <group ref={body} onClick={selectOnClick({ kind: 'aircraft', id: aircraft.id })}>
        {geometry && (
          <mesh geometry={geometry}>
            <meshLambertMaterial vertexColors emissive={selected ? '#333322' : '#000000'} />
          </mesh>
        )}
      </group>
      {selected && route.length > 1 && (
        <Line points={route.map((p) => [p.x, p.y, p.z] as const)} color="#7dff6a" lineWidth={2} />
      )}
      {selected && <AirPointHandles points={aircraft.route} />}
    </>
  );
}

// The route's waypoints at their altitude; dragging one moves it over the ground, keeping its height.
function AirPointHandles({ points }: { points: Vec3[] }) {
  const controls = useThree((s) => s.controls);
  function grab(e: ThreeEvent<PointerEvent>, index: number) {
    if (e.button !== 0 || useEditor.getState().tool.kind !== 'select') return;
    e.stopPropagation();
    if (controls && 'enabled' in controls) controls.enabled = false;
    useEditor.setState({ draggedPoint: index });
    const release = () => {
      window.removeEventListener('pointerup', release);
      if (controls && 'enabled' in controls) controls.enabled = true;
      useEditor.setState({ draggedPoint: null });
    };
    window.addEventListener('pointerup', release);
  }
  return points.map((p, index) => (
    <mesh key={index} position={[p.x, p.y, p.z]} onPointerDown={(e) => grab(e, index)}>
      <sphereGeometry args={[0.9, 12, 8]} />
      <meshBasicMaterial color={index === 0 ? '#44dd66' : '#ffcc33'} />
    </mesh>
  ));
}

// The points clicked so far while drawing an aircraft route, at the tool's altitude.
function AircraftDrawingPreview() {
  const tool = useEditor((s) => s.tool);
  if (tool.kind !== 'draw' || (tool.what !== 'aircraft' && tool.what !== 'drone') || tool.points.length === 0) return null;
  const altitude = tool.altitude ?? 0;
  const points = tool.points.map((p) => ({ x: p.x, y: altitude, z: p.z }));
  return (
    <>
      {points.length > 1 && <Line points={points.map((p) => [p.x, p.y, p.z] as const)} color="#ffffff" lineWidth={2} />}
      {points.map((p, i) => (
        <mesh key={i} position={[p.x, p.y, p.z]} raycast={() => null}>
          <sphereGeometry args={[0.7, 10, 8]} />
          <meshBasicMaterial color="#ffffff" />
        </mesh>
      ))}
    </>
  );
}
