import { Matrix4, Quaternion, Vector3 } from 'three';
import {
  aircraftPoseAt,
  heightAt,
  sameId,
  vehiclePoseAt,
  type CameraModel,
  type Vec3,
  type World,
} from '../model';

const degrees = 180 / Math.PI;

// The turn around the vertical axis a gizmo left an object at, degrees clockwise seen from above
// (0..360): how the active world file counts an object's rotation and a camera's heading. Read from a direction
// rather than from Euler angles, which flip to x = z = 180 past 90 degrees.
export function yawDegrees(rotation: Quaternion): number {
  const east = new Vector3(1, 0, 0).applyQuaternion(rotation);
  return (Math.atan2(east.z, east.x) * degrees + 360) % 360;
}

// A frame in world space: where it looks and the two axes across it (up = right x forward).
export interface Basis {
  forward: Vector3;
  right: Vector3;
  up: Vector3;
}

// Forward, right and up of a camera, as Orientation.FromAngles computes them: heading clockwise from
// north (-Z), pitch up from the horizon, roll clockwise seen from behind.
export function cameraBasis(heading: number, pitch: number, roll: number): Basis {
  const h = heading / degrees;
  const p = pitch / degrees;
  const forward = new Vector3(Math.sin(h) * Math.cos(p), Math.sin(p), -Math.cos(h) * Math.cos(p));
  // From the heading rather than from forward x world up, so looking straight down still works.
  const right = new Vector3(Math.cos(h), 0, Math.sin(h));
  const up = new Vector3().crossVectors(right, forward);
  return rolled({ forward, right, up }, roll);
}

// Turned about its own forward axis, degrees clockwise as seen from behind.
export function rolled(basis: Basis, roll: number): Basis {
  if (roll === 0) return basis;
  const turn = new Quaternion().setFromAxisAngle(basis.forward, roll / degrees);
  return { forward: basis.forward, right: basis.right.clone().applyQuaternion(turn), up: basis.up.clone().applyQuaternion(turn) };
}

// A frame given relative to another (in its terms: x right, y up, z backwards), in world space.
export function composeBasis(outer: Basis, inner: Basis): Basis {
  const toWorld = (v: Vector3) =>
    outer.right.clone().multiplyScalar(v.x).addScaledVector(outer.up, v.y).addScaledVector(outer.forward, -v.z);
  return { forward: toWorld(inner.forward), right: toWorld(inner.right), up: toWorld(inner.up) };
}

// Where a camera looks, as CameraPose.From computes it: the mount is a rigid body and a PTZ head pans
// about its up axis and tilts about its right axis, then the picture turns by the video's rotate.
// heading overrides the camera's, for drawing inside a group that is already turned by it.
export function lookOf(camera: CameraModel, pan: number, tilt: number, heading = camera.heading): { head: Basis; picture: Basis } {
  const mount = cameraBasis(heading, camera.pitch, camera.roll);
  const head = camera.kind === 'ptz' ? composeBasis(mount, cameraBasis(pan, tilt, 0)) : mount;
  return { head, picture: rolled(head, -camera.video.rotate) };
}

// A vehicle or an aircraft a camera rides at a moment: its base centre and its frame (forward, right,
// up). Null for a camera standing on the ground or one whose host is missing.
export interface HostPose {
  position: Vector3;
  basis: Basis;
}

export function hostPoseOf(camera: CameraModel, world: World, timeMs: number): HostPose | null {
  if (camera.mountedOnVehicleId) {
    const vehicle = world.vehicles.find((v) => sameId(v.id, camera.mountedOnVehicleId!));
    if (!vehicle) return null;
    const drive = vehiclePoseAt(vehicle, timeMs);
    return {
      position: new Vector3(drive.x, heightAt(world.terrain, drive.x, drive.z), drive.z),
      basis: cameraBasis(drive.heading, 0, 0),
    };
  }
  if (camera.mountedOnAircraftId) {
    const aircraft = world.aircraft.find((a) => sameId(a.id, camera.mountedOnAircraftId!));
    if (!aircraft) return null;
    const pose = aircraftPoseAt(aircraft, timeMs);
    return {
      position: new Vector3(pose.x, pose.y, pose.z),
      basis: cameraBasis(pose.yaw, pose.pitch, pose.roll),
    };
  }
  return null;
}

// A point in a host's own frame (X right, Y up, Z backwards) in world coordinates.
export function onHost(host: HostPose, local: Vec3): Vector3 {
  return host.position.clone()
    .addScaledVector(host.basis.right, local.x)
    .addScaledVector(host.basis.up, local.y)
    .addScaledVector(host.basis.forward, -local.z);
}

// The quaternion that turns a mesh built facing -Z (local X right, Y up, Z backwards) to this frame.
export function basisQuaternion(basis: Basis): Quaternion {
  const matrix = new Matrix4().makeBasis(basis.right, basis.up, basis.forward.clone().negate());
  return new Quaternion().setFromRotationMatrix(matrix);
}
