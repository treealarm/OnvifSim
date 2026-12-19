import { aircraftPoseAt, heightAt, routePoseAt, type World } from '../model';
import type { Selection } from '../store';
import { hostPoseOf, onHost } from './orientation';

// Where the editor camera should look for a selection: a point in the world, and how far back to
// stand from it — near enough to see a lamp, far enough to see a house whole.
export interface FocusTarget {
  point: [number, number, number];
  distance: number;
}

export function focusPoint(world: World, selection: Selection): FocusTarget | null {
  const ground = (x: number, z: number) => heightAt(world.terrain, x, z);
  if (selection.kind === 'camera') {
    const camera = world.cameras.find((c) => c.id === selection.id);
    if (!camera) return null;
    // A camera on a car or an aircraft stands where its host is now, as CameraGizmo places it.
    const host = hostPoseOf(camera, world, Date.now());
    if (host) {
      const eye = onHost(host, camera.position);
      return { point: [eye.x, eye.y, eye.z], distance: 25 };
    }
    return { point: [camera.position.x, ground(camera.position.x, camera.position.z) + camera.position.y, camera.position.z], distance: 25 };
  }
  if (selection.kind === 'object') {
    const obj = world.objects.find((o) => o.id === selection.id);
    if (!obj) return null;
    const size = Math.max(obj.scale.x, obj.scale.y, obj.scale.z);
    return {
      point: [obj.position.x, ground(obj.position.x, obj.position.z) + obj.position.y + obj.scale.y / 2, obj.position.z],
      distance: size * 2 + 12,
    };
  }
  if (selection.kind === 'lamp') {
    const lamp = world.lamps.find((l) => l.id === selection.id);
    if (!lamp) return null;
    return {
      point: [lamp.position.x, ground(lamp.position.x, lamp.position.z) + lamp.position.y + 1.3, lamp.position.z],
      distance: 14,
    };
  }
  if (selection.kind === 'walker') {
    const walker = world.walkers.find((w) => w.id === selection.id);
    if (!walker) return null;
    const pose = routePoseAt(walker.route, walker.speed, walker.return, Date.now());
    return { point: [pose.x, ground(pose.x, pose.z) + walker.height / 2, pose.z], distance: 14 };
  }
  if (selection.kind === 'vehicle') {
    const car = world.vehicles.find((v) => v.id === selection.id);
    if (!car) return null;
    const pose = routePoseAt(car.route, car.speed, car.return, Date.now());
    return { point: [pose.x, ground(pose.x, pose.z) + car.height / 2, pose.z], distance: 20 };
  }
  if (selection.kind === 'aircraft') {
    const aircraft = world.aircraft.find((a) => a.id === selection.id);
    if (!aircraft) return null;
    const pose = aircraftPoseAt(aircraft, Date.now());
    const size = Math.max(aircraft.width, aircraft.height, aircraft.length);
    return { point: [pose.x, pose.y + aircraft.height / 2, pose.z], distance: size * 2 + 20 };
  }
  // A radar has no place or marker in the world to fly to.
  if (selection.kind === 'radar') return null;
  const road = world.roads.find((r) => r.id === selection.id);
  if (!road || road.points.length === 0) return null;
  const x = road.points.reduce((sum, p) => sum + p.x, 0) / road.points.length;
  const z = road.points.reduce((sum, p) => sum + p.z, 0) / road.points.length;
  const spread = Math.max(...road.points.map((p) => Math.hypot(p.x - x, p.z - z)));
  return { point: [x, ground(x, z), z], distance: spread * 2 + 30 };
}
