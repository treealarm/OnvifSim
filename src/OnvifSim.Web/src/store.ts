import { create } from 'zustand';
import { api, ApiError, type OsmArea, type OsmCandidate } from './api';
import {
  courtyardFits,
  footprintOf,
  insertOnEdge,
  normalizeRings,
  remapOpenings,
  ringOf,
  sameFootprint,
  toLocalPoint,
  withPoint,
  type Footprint,
  type RingIndex,
} from './footprint';
import {
  cameraIoOf,
  decodeWorld,
  nextId,
  normalizeHole,
  normalizeOutline,
  sameId,
  type Aircraft,
  type AircraftKind,
  type CameraIo,
  type CameraKind,
  type CameraModel,
  type Environment,
  type Geo,
  type Head,
  type GroundPoint,
  type Lamp,
  type ObjectType,
  type Radar,
  type Road,
  type ServerStatus,
  type Terrain,
  type Vec3,
  type Vehicle,
  type Walker,
  type World,
  type WorldObject,
  type WorldsInfo,
  type WorldSwitchSignal,
} from './model';

export type Selection = { kind: 'object' | 'camera' | 'radar' | 'road' | 'walker' | 'vehicle' | 'aircraft' | 'lamp'; id: string };
export type Placeable = ObjectType | 'camera.fixed' | 'camera.ptz' | 'lamp';
export type BrushKind = 'raise' | 'lower' | 'smooth' | 'flatten';
export type Drawable = 'road' | 'walker' | 'vehicle' | 'building' | 'aircraft' | 'drone';
// Which tool palette the toolbar shows. Choosing a palette does not change the active tool.
export type ToolGroup = 'select' | 'add' | 'draw' | 'map' | 'terrain';
// Drawing a road or a walker's route point by point; extending adds the points to the end of an
// existing one instead of making a new one.
export interface DrawTool {
  kind: 'draw';
  what: Drawable;
  points: GroundPoint[];
  extending?: string;
  // The absolute altitude an aircraft route is drawn at; undefined for ground routes.
  altitude?: number;
}
// Drawing a courtyard into a selected building: points clicked over its roof, in world metres; the
// object's own metres are what they become when the ring is finished.
export interface CourtyardTool {
  kind: 'courtyard';
  objectId: string;
  points: GroundPoint[];
}
// What the real world offers under a click: the objects found there and the one being looked at.
export interface OsmPick {
  candidates: OsmCandidate[];
  picked: number;
}
export type Tool =
  | { kind: 'select' }
  | { kind: 'place'; what: Placeable }
  | { kind: 'brush'; brush: BrushKind }
  | { kind: 'osm' }
  | DrawTool
  | CourtyardTool;
// A flight of the viewport to a point: at makes every press a new request, even for the same point.
export interface FocusRequest {
  point: [number, number, number];
  distance: number;
  at: number;
}

// A footprint vertex being dragged, or one just inserted on an edge. The rings are the object's own,
// plus the inserted point when there is one; the world is written only when the pointer is released.
export interface VertexDrag {
  objectId: string;
  ring: RingIndex;
  index: number;
  // Where the vertex is now, in the object's own metres.
  point: GroundPoint;
  before: Footprint;
  working: Footprint;
}

interface EditorState {
  connected: boolean;
  // The server's world with the edits it has not confirmed yet laid over it.
  world: World | null;
  status: ServerStatus | null;
  // The world library: one active world and the ones kept beside it.
  worlds: string[];
  trash: string[];
  activeWorld: string | null;
  recordings: { hasRecordings: boolean; cameraCount: number };
  // Missing for a camera without a PTZ head.
  heads: Partial<Record<string, Head>>;
  selection: Selection | null;
  tool: Tool;
  toolGroup: ToolGroup;
  gizmo: 'move' | 'rotate';
  // Hide everything above a horizontal plane, so a room's inside can be seen and edited.
  cutaway: boolean;
  // The wiring window: every input and lamp on the left, every relay on the right.
  linksOpen: boolean;
  brushRadius: number;
  brushStrength: number;
  // Where the viewport is asked to fly to, and how far back to stand from it.
  focus: FocusRequest | null;
  // What the last click asked OpenStreetMap, while the pick tool is active.
  osm: OsmPick | null;
  // The real world around this world, as this machine keeps it: read once for the whole extent, so a
  // click after that costs nothing. Empty until the first click or a fetch.
  osmArea: OsmArea | null;
  // Whether that one reading is on its way — the provider takes seconds, sometimes a minute.
  osmFetching: boolean;
  // Whether the picture under the ground is being read from the tile provider, and whether the last
  // reading failed — a picture that no longer fits is still shown while one is on its way, and hidden
  // only when none is coming.
  mapBaking: boolean;
  mapFailed: boolean;
  // The point of the selected road or route being dragged over the ground.
  draggedPoint: number | null;
  // The footprint vertex of the selected building being dragged over the ground.
  draggedVertex: VertexDrag | null;
  error: string | null;
  undoSteps: number;
  redoSteps: number;
}

export const useEditor = create<EditorState>()(() => ({
  connected: false,
  world: null,
  status: null,
  worlds: [],
  trash: [],
  activeWorld: null,
  recordings: { hasRecordings: false, cameraCount: 0 },
  heads: {},
  selection: null,
  tool: { kind: 'select' },
  toolGroup: 'select',
  gizmo: 'move',
  cutaway: false,
  linksOpen: false,
  brushRadius: 12,
  brushStrength: 0.5,
  focus: null,
  osm: null,
  osmArea: null,
  osmFetching: false,
  mapBaking: false,
  mapFailed: false,
  draggedPoint: null,
  draggedVertex: null,
  error: null,
  undoSteps: 0,
  redoSteps: 0,
}));

const set = useEditor.setState;

export function select(selection: Selection | null) {
  set({ selection, tool: { kind: 'select' }, toolGroup: 'select' });
}

// Drops what was selected without putting the select tool in hand: picking from the real world asks
// the world's own panel to show the answer, and the pick tool has to stay in hand for the next click.
export function clearSelection() {
  set({ selection: null });
}

// Which palette a tool belongs to; the toolbar marks that group so switching tabs never hides what the
// viewport will do.
export function toolGroupOf(tool: Tool): ToolGroup {
  switch (tool.kind) {
    case 'select':
      return 'select';
    case 'place':
      return 'add';
    case 'draw':
      return 'draw';
    case 'courtyard':
      return 'draw';
    case 'osm':
      return 'map';
    case 'brush':
      return 'terrain';
  }
}

export function setTool(tool: Tool) {
  set({ tool, toolGroup: toolGroupOf(tool) });
}

// The palette tab only chooses which tools are shown; the active tool stays whatever it was.
export function setToolGroup(toolGroup: ToolGroup) {
  set({ toolGroup });
}

// Flies the viewport to a point from the direction it is looked at now.
export function focusOn(point: [number, number, number], distance: number) {
  set({ focus: { point, distance, at: Date.now() } });
}

export function showError(error: unknown) {
  set({ error: error instanceof Error ? error.message : String(error) });
}

// ---- Keeping in sync with the server ----
//
// The server streams its world whenever it changes. Local edits show at once and go to the server a
// moment later (a slider dragged across its range sends one request, not fifty); until the server's
// world includes an edit, the edit stays laid over it, so the picture never jumps back.

const sendDelayMs = 250;

interface PendingEdit {
  apply: (world: World) => World;
  send: () => Promise<unknown>;
  state: 'waiting' | 'sending' | 'sent';
}

const pending = new Map<string, PendingEdit>();
const timers = new Map<string, ReturnType<typeof setTimeout>>();
const inFlight = new Map<string, Promise<boolean>>();
let serverWorld: World | null = null;

function withPending(world: World): World {
  let result = world;
  for (const edit of pending.values()) result = edit.apply(result);
  return result;
}

// Follows the server's events until the returned function is called.
export function connect(): () => void {
  const events = new EventSource('/api/events');
  events.onopen = () => set({ connected: true });
  // EventSource reconnects by itself, and the server starts every connection with the full state.
  events.onerror = () => set({ connected: false });
  events.addEventListener('world', (e) => receiveWorld(decodeWorld(e.data)));
  events.addEventListener('worlds', (e) => receiveWorlds(JSON.parse(e.data) as WorldsInfo));
  events.addEventListener('world-switched', (e) => receiveSwitch(JSON.parse(e.data) as WorldSwitchSignal));
  events.addEventListener('status', (e) => set({ status: JSON.parse(e.data) as ServerStatus }));
  events.addEventListener('ptz', (e) => set({ heads: JSON.parse(e.data) as Partial<Record<string, Head>> }));
  return () => events.close();
}

function receiveWorld(world: World) {
  serverWorld = world;
  set({ world: withPending(world) });
  // An edit the server confirmed is in this world, or in the next one if this one was on its way
  // before the edit landed; it was laid over this one, and the next one carries it.
  for (const [key, edit] of pending) if (edit.state === 'sent') pending.delete(key);
}

// The library changed: a switch, a create, a trash or a restore. A switch from another tab arrives
// here too when its world-switched event is missed on a reconnect, hence the active-name check.
function receiveWorlds(info: WorldsInfo) {
  const previous = useEditor.getState().activeWorld;
  if (previous !== null && previous !== info.active) resetForWorldSwitch();
  set({ worlds: info.worlds, trash: info.trash, activeWorld: info.active, recordings: info.recordings });
}

// The server has already switched. Everything that belonged to the world being left goes: its pending
// edits, its undo history and the selection. The next world event brings the new world.
function receiveSwitch(signal: WorldSwitchSignal) {
  resetForWorldSwitch();
  set({ activeWorld: signal.active });
}

function resetForWorldSwitch() {
  for (const timer of timers.values()) clearTimeout(timer);
  timers.clear();
  pending.clear();
  undoStack.length = 0;
  redoStack.length = 0;
  set({
    selection: null,
    tool: { kind: 'select' },
    toolGroup: 'select',
    linksOpen: false,
    focus: null,
    draggedPoint: null,
    draggedVertex: null,
    undoSteps: 0,
    redoSteps: 0,
    heads: {},
    error: null,
  });
}

function edit(key: string, apply: (world: World) => World, send: () => Promise<unknown>, delayMs = sendDelayMs) {
  pending.set(key, { apply, send, state: 'waiting' });
  set((s) => ({ world: s.world && apply(s.world) }));
  clearTimeout(timers.get(key));
  timers.set(key, setTimeout(() => void flush(key), delayMs));
}

// Sends one part's pending edit, then any edit that arrived while it was in flight. One request per key
// at a time, so the server applies edits in the order they were made.
async function flush(key: string): Promise<boolean> {
  const running = inFlight.get(key);
  if (running) {
    await running;
    return flush(key);
  }
  const entry = pending.get(key);
  if (!entry || entry.state !== 'waiting') return true;
  entry.state = 'sending';
  const task = (async () => {
    try {
      await entry.send();
      if (pending.get(key) === entry) entry.state = 'sent';
      return true;
    } catch (error) {
      if (pending.get(key) === entry) pending.delete(key);
      showError(error);
      if (serverWorld) set({ world: withPending(serverWorld) });
      return false;
    }
  })();
  inFlight.set(key, task);
  let saved: boolean;
  try {
    saved = await task;
  } finally {
    inFlight.delete(key);
  }
  return saved && flush(key);
}

// Sends everything waiting now and waits for the requests in flight, for an action that must not race
// with an edit (switching worlds, changing a camera's kind). False when any edit was refused.
export async function settleEdits(): Promise<boolean> {
  for (const timer of timers.values()) clearTimeout(timer);
  timers.clear();
  while (true) {
    const keys = [...new Set([...pending.keys(), ...inFlight.keys()])];
    if (keys.length === 0) return true;
    const saved = await Promise.all(keys.map((key) => flush(key)));
    if (saved.some((ok) => !ok)) return false;
    if (![...pending.values()].some((entry) => entry.state !== 'sent')) return true;
  }
}

// ---- Edits and their history ----
//
// Every edit replaces one part of the world: an object, a camera (either may be absent: not created
// yet, or deleted), the terrain or the environment. Undo puts back what the part was before; the
// server applies that like any other edit. Moving a PTZ head is driving the camera, not editing the
// world, and stays out of the history.

type Part =
  | { kind: 'object'; id: string; value: WorldObject | null }
  | { kind: 'camera'; id: string; value: CameraModel | null }
  | { kind: 'radar'; id: string; value: Radar | null }
  | { kind: 'road'; id: string; value: Road | null }
  | { kind: 'walker'; id: string; value: Walker | null }
  | { kind: 'vehicle'; id: string; value: Vehicle | null }
  | { kind: 'aircraft'; id: string; value: Aircraft | null }
  // A lamp of the world: an actuator, not a part of a camera.
  | { kind: 'lamp'; id: string; value: Lamp | null }
  // A camera's relays, inputs and the wires from its relays, which are saved together.
  | { kind: 'camera-io'; id: string; value: CameraIo | null }
  // One relay's switch position, saved on its own: ONVIF clients change it too.
  | { kind: 'relay'; id: string; token: string; value: { active: boolean } | null }
  // One parked car becoming a moving one, or the way back. Both ends are kept so the step undoes as
  // a whole: a car conversion is one action, not a creation and a deletion.
  | { kind: 'driving-car'; object: WorldObject; vehicle: Vehicle; moving: boolean }
  | { kind: 'terrain'; value: Terrain }
  | { kind: 'environment'; value: Environment }
  | { kind: 'geo'; value: Geo };

interface HistoryEntry {
  // The part as it was before the edit, to be put back.
  part: Part;
  // When the step was last added to; 0 for a step nothing may be merged into.
  at: number;
}

// Edits of one part this close together are one step: a dragged slider, a typed number.
const mergeWithinMs = 1000;
const historyLimit = 100;
const undoStack: HistoryEntry[] = [];
const redoStack: HistoryEntry[] = [];

function keyOf(part: Part): string {
  if (part.kind === 'terrain' || part.kind === 'environment' || part.kind === 'geo') return part.kind;
  if (part.kind === 'driving-car') return `driving-car:${part.object.id}:${part.vehicle.id}`;
  if (part.kind === 'relay') return `relay:${part.id}:${part.token}`;
  return `${part.kind}:${part.id}`;
}

// The same part as it is in the world now.
function currentOf(world: World, part: Part): Part {
  switch (part.kind) {
    case 'object':
      return { ...part, value: world.objects.find((o) => o.id === part.id) ?? null };
    case 'camera':
      return { ...part, value: world.cameras.find((c) => c.id === part.id) ?? null };
    case 'radar':
      return { ...part, value: world.radars.find((r) => r.id === part.id) ?? null };
    case 'road':
      return { ...part, value: world.roads.find((r) => r.id === part.id) ?? null };
    case 'walker':
      return { ...part, value: world.walkers.find((w) => w.id === part.id) ?? null };
    case 'vehicle':
      return { ...part, value: world.vehicles.find((v) => v.id === part.id) ?? null };
    case 'aircraft':
      return { ...part, value: world.aircraft.find((a) => a.id === part.id) ?? null };
    case 'lamp':
      return { ...part, value: world.lamps.find((l) => l.id === part.id) ?? null };
    case 'camera-io': {
      const camera = world.cameras.find((c) => sameId(c.id, part.id));
      return { ...part, value: camera ? cameraIoOf(world, camera) : null };
    }
    case 'relay': {
      const relay = world.cameras
        .find((c) => sameId(c.id, part.id))
        ?.relayOutputs.find((output) => sameId(output.token, part.token));
      return { ...part, value: { active: relay?.active ?? false } };
    }
    case 'driving-car': {
      const object = world.objects.find((o) => o.id === part.object.id);
      if (object) return { ...part, object, moving: false };
      const vehicle = world.vehicles.find((v) => v.id === part.vehicle.id);
      return vehicle ? { ...part, vehicle, moving: true } : { ...part, moving: false };
    }
    case 'terrain':
      return { kind: 'terrain', value: world.terrain };
    case 'environment':
      return { kind: 'environment', value: world.environment };
    case 'geo':
      return { kind: 'geo', value: world.geo };
  }
}

function upsert<T extends { id: string }>(items: T[], id: string, item: T | null): T[] {
  if (item === null) return items.filter((i) => i.id !== id);
  return items.some((i) => i.id === id) ? items.map((i) => (i.id === id ? item : i)) : [...items, item];
}

function applyPart(world: World, part: Part): World {
  switch (part.kind) {
    case 'object':
      return { ...world, objects: upsert(world.objects, part.id, part.value) };
    case 'camera':
      return { ...world, cameras: upsert(world.cameras, part.id, part.value) };
    case 'radar':
      return { ...world, radars: upsert(world.radars, part.id, part.value) };
    case 'road':
      return { ...world, roads: upsert(world.roads, part.id, part.value) };
    case 'walker':
      return { ...world, walkers: upsert(world.walkers, part.id, part.value) };
    case 'vehicle':
      return { ...world, vehicles: upsert(world.vehicles, part.id, part.value) };
    case 'aircraft':
      return { ...world, aircraft: upsert(world.aircraft, part.id, part.value) };
    case 'lamp':
      return part.value
        ? { ...world, lamps: upsert(world.lamps, part.id, part.value) }
        : // A wire to a lamp that is gone goes too, as on the server.
          { ...world, lamps: upsert(world.lamps, part.id, null), wires: world.wires.filter((wire) => !sameId(wire.lampId ?? '', part.id)) };
    case 'camera-io': {
      const io = part.value;
      if (!io) return world;
      const inputs = new Set(io.digitalInputs.map((input) => input.token.toLowerCase()));
      return {
        ...world,
        cameras: world.cameras.map((camera) =>
          sameId(camera.id, part.id)
            ? { ...camera, relayOutputs: io.relayOutputs, digitalInputs: io.digitalInputs }
            : camera),
        // This camera's wires are the ones sent; a wire into a device that is gone goes too, as on the server.
        wires: [
          ...world.wires.filter(
            (wire) =>
              !sameId(wire.relayCameraId, part.id) &&
              !(sameId(wire.inputCameraId ?? '', part.id) && !inputs.has((wire.inputToken ?? '').toLowerCase())),
          ),
          ...io.wires,
        ],
      };
    }
    case 'relay': {
      const value = part.value;
      if (!value) return world;
      return {
        ...world,
        cameras: world.cameras.map((camera) =>
          sameId(camera.id, part.id)
            ? { ...camera, relayOutputs: camera.relayOutputs.map((relay) => (sameId(relay.token, part.token) ? { ...relay, active: value.active } : relay)) }
            : camera),
      };
    }
    case 'driving-car': {
      const objects = world.objects.filter((o) => o.id !== part.object.id);
      const vehicles = world.vehicles.filter((v) => v.id !== part.vehicle.id);
      return part.moving
        ? { ...world, objects, vehicles: [...vehicles, part.vehicle] }
        : { ...world, objects: [...objects, part.object], vehicles };
    }
    case 'terrain':
      return { ...world, terrain: part.value };
    case 'environment':
      return { ...world, environment: part.value };
    case 'geo':
      return { ...world, geo: part.value };
  }
}

async function sendPart(part: Part): Promise<unknown> {
  switch (part.kind) {
    case 'object':
      return part.value ? api.putObject(part.value) : ignoreMissing(api.deleteObject(part.id));
    case 'camera':
      return part.value ? api.putCamera(part.value) : ignoreMissing(api.deleteCamera(part.id));
    case 'radar':
      return part.value ? api.putRadar(part.value) : ignoreMissing(api.deleteRadar(part.id));
    case 'road':
      return part.value ? api.putRoad(part.value) : ignoreMissing(api.deleteRoad(part.id));
    case 'walker':
      return part.value ? api.putWalker(part.value) : ignoreMissing(api.deleteWalker(part.id));
    case 'vehicle':
      return part.value ? api.putVehicle(part.value) : ignoreMissing(api.deleteVehicle(part.id));
    case 'aircraft':
      return part.value ? api.putAircraft(part.value) : ignoreMissing(api.deleteAircraft(part.id));
    case 'lamp':
      return part.value ? api.putLamp(part.value) : ignoreMissing(api.deleteLamp(part.id));
    case 'camera-io':
      return part.value ? api.putCameraIo(part.id, part.value) : undefined;
    case 'relay':
      return part.value ? api.putRelay(part.id, part.token, part.value.active) : undefined;
    case 'driving-car':
      if (part.moving) {
        await api.putVehicle(part.vehicle);
        return ignoreMissing(api.deleteObject(part.object.id));
      }
      await api.putObject(part.object);
      return ignoreMissing(api.deleteVehicle(part.vehicle.id));
    case 'terrain':
      return api.putTerrain(part.value);
    case 'environment':
      return api.putEnvironment(part.value);
    case 'geo':
      return api.putGeo(part.value);
  }
}

// Deleting what is already gone (undoing a creation twice over, say) has nothing left to do.
async function ignoreMissing(request: Promise<unknown>): Promise<unknown> {
  try {
    return await request;
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) return undefined;
    throw error;
  }
}

function commit(part: Part, delayMs = sendDelayMs) {
  edit(keyOf(part), (w) => applyPart(w, part), () => sendPart(part), delayMs);
}

function remember(before: Part, merge: boolean) {
  const now = Date.now();
  const last = undoStack.at(-1);
  if (merge && last && keyOf(last.part) === keyOf(before) && now - last.at < mergeWithinMs) last.at = now;
  else {
    // A step that must stay a step of its own (creating, deleting) takes no edits after it in.
    undoStack.push({ part: before, at: merge ? now : 0 });
    if (undoStack.length > historyLimit) undoStack.shift();
  }
  redoStack.length = 0;
  set({ undoSteps: undoStack.length, redoSteps: 0 });
}

function change(part: Part, { merge = true, delayMs = sendDelayMs } = {}) {
  const world = useEditor.getState().world;
  if (!world) return;
  remember(currentOf(world, part), merge);
  commit(part, delayMs);
}

// Puts the part of the newest step on one stack back, and keeps what it replaces on the other.
function step(from: HistoryEntry[], to: HistoryEntry[]) {
  const world = useEditor.getState().world;
  const entry = from.pop();
  if (!world || !entry) return;
  to.push({ part: currentOf(world, entry.part), at: 0 });
  commit(entry.part, 0);
  set({ undoSteps: undoStack.length, redoSteps: redoStack.length });
}

export function undo() {
  step(undoStack, redoStack);
}

export function redo() {
  step(redoStack, undoStack);
}

export function updateObject(obj: WorldObject) {
  change({ kind: 'object', id: obj.id, value: obj });
}

export function updateCamera(camera: CameraModel) {
  change({ kind: 'camera', id: camera.id, value: camera });
}

export function updateRadar(radar: Radar) {
  change({ kind: 'radar', id: radar.id, value: radar });
}

// Saves a camera's relay outputs, digital inputs and the wires from its relays in one edit, so a wire
// and the device it reaches always travel together.
export function updateCameraIo(camera: CameraModel, io: CameraIo) {
  change({ kind: 'camera-io', id: camera.id, value: io });
}

// Switches one relay. Its state is the camera's and ONVIF clients change it too, so it goes on its own
// rather than with the rest of the panel.
export function updateRelay(cameraId: string, token: string, active: boolean) {
  change({ kind: 'relay', id: cameraId, token, value: { active } });
}

export function updateRoad(road: Road) {
  change({ kind: 'road', id: road.id, value: road });
}

export function updateWalker(walker: Walker) {
  change({ kind: 'walker', id: walker.id, value: walker });
}

export function updateVehicle(vehicle: Vehicle) {
  change({ kind: 'vehicle', id: vehicle.id, value: vehicle });
}

export function updateAircraft(aircraft: Aircraft) {
  change({ kind: 'aircraft', id: aircraft.id, value: aircraft });
}

export function updateLamp(lamp: Lamp) {
  change({ kind: 'lamp', id: lamp.id, value: lamp });
}

export function removeLamp(id: string) {
  change({ kind: 'lamp', id, value: null }, { merge: false });
}

// Turns the selected parked car into a moving one on a straight route along the way it faces, keeping
// its paint, size and plate. One edit, so one Undo brings the parked car back.
export function driveCar(obj: WorldObject) {
  const world = useEditor.getState().world;
  if (!world || obj.type !== 'car') return;
  const heading = (obj.rotationY * Math.PI) / 180;
  const vehicle: Vehicle = {
    id: nextId('v', world.vehicles.map((v) => v.id)),
    route: [
      { x: obj.position.x, z: obj.position.z },
      { x: obj.position.x + Math.sin(heading) * 30, z: obj.position.z - Math.cos(heading) * 30 },
    ],
    speed: 8,
    return: 'reverse',
    width: obj.scale.x,
    height: obj.scale.y,
    length: obj.scale.z,
    color: obj.color,
    color2: obj.color2,
    plate: obj.plate ?? null,
    detectable: true,
  };
  change({ kind: 'driving-car', object: obj, vehicle, moving: true }, { merge: false, delayMs: 0 });
  select({ kind: 'vehicle', id: vehicle.id });
}

// Every stroke of a brush is a step of its own, however quickly the next one follows.
export function updateTerrain(terrain: Terrain) {
  change({ kind: 'terrain', value: terrain }, { merge: false });
}

export function updateEnvironment(environment: Environment) {
  change({ kind: 'environment', value: environment });
}

export function updateGeo(geo: Geo) {
  change({ kind: 'geo', value: geo });
}

export function removeSelected() {
  const { selection } = useEditor.getState();
  if (!selection) return;
  change({ kind: selection.kind, id: selection.id, value: null }, { merge: false, delayMs: 0 });
  set({ selection: null });
}

// Switching kind is sent as it is, without showing it first: a new PTZ head gets the server's default
// limits, which only the server's next world brings.
export async function changeCameraKind(camera: CameraModel, kind: CameraKind) {
  try {
    await api.putCamera({ ...camera, kind, ptz: kind === 'ptz' ? (camera.ptz ?? {}) : null });
    remember({ kind: 'camera', id: camera.id, value: camera }, false);
  } catch (error) {
    showError(error);
  }
}

// ---- The world library ----
//
// Every action settles the pending edits first, so an edit of the world being left cannot land after
// the server has switched. The server asks for a recordings choice with a 409; the ApiError carries it.

function assertSettled(saved: boolean) {
  if (!saved) throw new Error('Pending edits could not be saved; nothing was switched.');
}

export async function createAndOpenWorld(name: string, clearRecordings?: boolean) {
  assertSettled(await settleEdits());
  receiveWorlds(await api.createWorld(name, clearRecordings));
}

export async function switchWorld(name: string, clearRecordings?: boolean) {
  assertSettled(await settleEdits());
  receiveWorlds(await api.activateWorld(name, clearRecordings));
}

export async function trashWorld(name: string, clearRecordings?: boolean) {
  if (name === useEditor.getState().activeWorld) assertSettled(await settleEdits());
  receiveWorlds(await api.trashWorld(name, clearRecordings));
}

export async function restoreWorld(name: string, destinationName?: string) {
  receiveWorlds(await api.restoreWorld(name, destinationName));
}

export async function emptyTrash() {
  receiveWorlds(await api.emptyTrash());
}

// What a new aircraft of each kind starts with: sensible sizes, pace, paint and altitude.
export const aircraftPresets: Record<
  AircraftKind,
  { speed: number; width: number; height: number; length: number; color: string; altitude: number }
> = {
  fixedWing: { speed: 25, width: 11, height: 3, length: 8, color: '#e8ebf0', altitude: 60 },
  quadcopter: { speed: 8, width: 1.5, height: 0.6, length: 1.8, color: '#464a52', altitude: 30 },
};

const aircraftKindOf = (what: Drawable): AircraftKind | null =>
  what === 'aircraft' ? 'fixedWing' : what === 'drone' ? 'quadcopter' : null;

// Sizes a new object starts with: about what the default world has.
export const defaultScale: Record<ObjectType, Vec3> = {
  'tree.pine': { x: 4.5, y: 13, z: 4.5 },
  'tree.oak': { x: 6, y: 8.5, z: 6 },
  house: { x: 10, y: 5, z: 10 },
  office: { x: 24, y: 9, z: 16 },
  rock: { x: 2.6, y: 2, z: 2 },
  box: { x: 3, y: 3, z: 3 },
  floor: { x: 30, y: 0.3, z: 30 },
  car: { x: 1.8, y: 1.45, z: 4.4 },
  // A prism's size across is its footprint; the scale only carries the height, and the server refuses
  // a stretched one.
  prism: { x: 1, y: 8, z: 1 },
};

// Adds an object, a camera or a lamp on the ground at (x, z) and selects it. Only what differs from
// the server's defaults is sent; the full model arrives with the next world, as it does for any edit.
export async function place(what: Placeable, x: number, z: number) {
  const world = useEditor.getState().world;
  if (!world) return;
  try {
    if (what === 'lamp') {
      const id = nextId('lamp', world.lamps.map((l) => l.id));
      await api.putLamp({ id, name: `Lamp ${id}`, normallyClosed: false, position: { x, y: 0, z } });
      remember({ kind: 'lamp', id, value: null }, false);
      select({ kind: 'lamp', id });
    } else if (what === 'camera.fixed' || what === 'camera.ptz') {
      const id = nextId('cam', world.cameras.map((c) => c.id));
      const ptz = what === 'camera.ptz';
      await api.putCamera({
        id,
        name: `${ptz ? 'PTZ' : 'Fixed'} ${id}`,
        kind: ptz ? 'ptz' : 'fixed',
        position: { x, y: ptz ? 12 : 6, z },
        pitch: ptz ? 0 : -10,
        ptz: ptz ? {} : null,
        users: [{ username: 'admin', password: 'admin' }],
      });
      remember({ kind: 'camera', id, value: null }, false);
      select({ kind: 'camera', id });
    } else {
      const id = nextId('o', world.objects.map((o) => o.id));
      await api.putObject({
        id,
        type: what,
        position: { x, y: 0, z },
        scale: defaultScale[what],
        seed: randomSeed(),
        ...(what === 'car' ? { plate: 'A123BC' } : {}),
      });
      remember({ kind: 'object', id, value: null }, false);
      select({ kind: 'object', id });
    }
  } catch (error) {
    showError(error);
  }
}

// A virtual radar is added at once, without a click on the ground: it has no position or marker in
// the scene. Like a camera, it starts with the admin/admin account; more users are edited in its panel.
export async function createRadar() {
  const world = useEditor.getState().world;
  if (!world) return;
  const taken = [...world.cameras.map((c) => c.id), ...world.radars.map((r) => r.id)];
  const id = nextId('radar', taken);
  const name = `Virtual radar ${id.slice('radar'.length)}`;
  try {
    await api.putRadar({ id, name, onvifPort: 0, rtspPort: 0, users: [{ username: 'admin', password: 'admin' }] });
    remember({ kind: 'radar', id, value: null }, false);
    select({ kind: 'radar', id });
  } catch (error) {
    showError(error);
  }
}

// ---- Drawing roads and routes ----

export function startDrawing(what: Drawable, extending?: string) {
  const kind = aircraftKindOf(what);
  let altitude: number | undefined;
  if (kind) {
    const existing = extending ? useEditor.getState().world?.aircraft.find((a) => a.id === extending) : undefined;
    altitude = existing?.route.at(-1)?.y ?? aircraftPresets[kind].altitude;
  }
  set({ tool: { kind: 'draw', what, points: [], extending, altitude }, toolGroup: 'draw' });
}

export function addDrawingPoint(point: GroundPoint) {
  const { tool } = useEditor.getState();
  if (tool.kind !== 'draw') return;
  const last = tool.points.at(-1);
  // The two clicks of a double click land on one spot; one point is enough.
  if (last && Math.hypot(last.x - point.x, last.z - point.z) < 0.5) return;
  set({ tool: { ...tool, points: [...tool.points, point] } });
}

// Drops a road, a route or a courtyard being drawn; nothing has been written yet.
export function cancelDrawing() {
  set({ tool: { kind: 'select' }, toolGroup: 'select' });
}

// A road needs two points; a walker or a car needs one (standing there). Fewer just ends the drawing.
export async function finishDrawing() {
  const { tool, world } = useEditor.getState();
  if (tool.kind !== 'draw' || !world) return;
  set({ tool: { kind: 'select' }, toolGroup: 'select' });
  const { what, points, extending, altitude } = tool;
  if (points.length === 0) return;
  const aircraftKind = aircraftKindOf(what);
  const altitudeOf = altitude ?? (aircraftKind ? aircraftPresets[aircraftKind].altitude : 0);
  const airRoute = points.map((p) => ({ x: p.x, y: altitudeOf, z: p.z }));
  if (extending) {
    if (what === 'road') {
      const road = world.roads.find((r) => r.id === extending);
      if (road) updateRoad({ ...road, points: [...road.points, ...points] });
    } else if (what === 'walker') {
      const walker = world.walkers.find((w) => w.id === extending);
      if (walker) updateWalker({ ...walker, route: [...walker.route, ...points] });
    } else if (aircraftKind) {
      const aircraft = world.aircraft.find((a) => a.id === extending);
      if (aircraft) updateAircraft({ ...aircraft, route: [...aircraft.route, ...airRoute] });
    } else {
      const vehicle = world.vehicles.find((v) => v.id === extending);
      if (vehicle) updateVehicle({ ...vehicle, route: [...vehicle.route, ...points] });
    }
    return;
  }
  if (what === 'road' && points.length < 2) return;
  try {
    if (what === 'road') {
      const id = nextId('r', world.roads.map((r) => r.id));
      await api.putRoad({ id, points });
      remember({ kind: 'road', id, value: null }, false);
      select({ kind: 'road', id });
    } else if (what === 'walker') {
      const id = nextId('w', world.walkers.map((w) => w.id));
      await api.putWalker({ id, route: points });
      remember({ kind: 'walker', id, value: null }, false);
      select({ kind: 'walker', id });
    } else if (aircraftKind) {
      const id = nextId('a', world.aircraft.map((a) => a.id));
      const preset = aircraftPresets[aircraftKind];
      await api.putAircraft({
        id,
        kind: aircraftKind,
        route: airRoute,
        speed: preset.speed,
        return: 'loop',
        width: preset.width,
        height: preset.height,
        length: preset.length,
        color: preset.color,
        detectable: true,
      });
      remember({ kind: 'aircraft', id, value: null }, false);
      select({ kind: 'aircraft', id });
    } else if (what === 'building') {
      // A footprint becomes one prism: the outline is moved to its own centre, and the object stands
      // there — so moving and turning the building later moves the whole shape with it.
      const ring = normalizeOutline(points);
      if (ring.length < 3) return;
      const cx = ring.reduce((sum, p) => sum + p.x, 0) / ring.length;
      const cz = ring.reduce((sum, p) => sum + p.z, 0) / ring.length;
      const id = nextId('o', world.objects.map((o) => o.id));
      await api.putObject({
        id,
        type: 'prism',
        position: { x: cx, y: 0, z: cz },
        scale: defaultScale.prism,
        points: ring.map((p) => ({ x: p.x - cx, z: p.z - cz })),
        seed: randomSeed(),
      });
      remember({ kind: 'object', id, value: null }, false);
      select({ kind: 'object', id });
    } else {
      const id = nextId('v', world.vehicles.map((v) => v.id));
      await api.putVehicle({ id, route: points });
      remember({ kind: 'vehicle', id, value: null }, false);
      select({ kind: 'vehicle', id });
    }
  } catch (error) {
    showError(error);
  }
}

// ---- Drawing a courtyard into a building ----

// The courtyard tool belongs to one drawn building: it is the outline that says where a courtyard can
// lie, and the card that offers the button is the building's own.
export function startCourtyard(objectId: string) {
  const obj = useEditor.getState().world?.objects.find((o) => o.id === objectId);
  if (!obj || obj.type !== 'prism' || (obj.points?.length ?? 0) < 3) {
    showError('A courtyard belongs to a building whose outline has been drawn.');
    return;
  }
  set({ tool: { kind: 'courtyard', objectId, points: [] }, toolGroup: 'draw' });
}

export function addCourtyardPoint(point: GroundPoint) {
  const { tool } = useEditor.getState();
  if (tool.kind !== 'courtyard') return;
  const last = tool.points.at(-1);
  // The two clicks of a double click land on one spot; one point is enough.
  if (last && Math.hypot(last.x - point.x, last.z - point.z) < 0.5) return;
  set({ tool: { ...tool, points: [...tool.points, point] } });
}

// The clicked ring becomes one of the building's courtyards, or its points stay in hand with the
// reason written: a ring that does not fit is never a silent repair. The ring is checked before the
// object is touched, against the outline and the courtyards it already has.
export function finishCourtyard() {
  const { tool, world } = useEditor.getState();
  if (tool.kind !== 'courtyard') return;
  const obj = world?.objects.find((o) => o.id === tool.objectId);
  if (!obj || obj.type !== 'prism') {
    set({ tool: { kind: 'select' }, toolGroup: 'select' });
    showError('That building is gone, so its courtyard was not kept.');
    return;
  }
  const ring = tool.points.map((point) => toLocalPoint(obj, point));
  const checked = courtyardFits(obj.points ?? [], obj.holes ?? [], ring);
  if ('error' in checked) {
    showError(checked.error);
    return;
  }
  set({ tool: { kind: 'select' }, toolGroup: 'select' });
  updateObject({ ...obj, holes: [...(obj.holes ?? []), checked.hole] });
}

// Moves one point of the selected road or route, as its handle is dragged over the ground.
export function movePoint(selection: Selection, index: number, point: GroundPoint) {
  const world = useEditor.getState().world;
  if (!world) return;
  const replace = (points: GroundPoint[]) => points.map((p, i) => (i === index ? point : p));
  if (selection.kind === 'road') {
    const road = world.roads.find((r) => r.id === selection.id);
    if (road) updateRoad({ ...road, points: replace(road.points) });
  } else if (selection.kind === 'walker') {
    const walker = world.walkers.find((w) => w.id === selection.id);
    if (walker) updateWalker({ ...walker, route: replace(walker.route) });
  } else if (selection.kind === 'vehicle') {
    const vehicle = world.vehicles.find((v) => v.id === selection.id);
    if (vehicle) updateVehicle({ ...vehicle, route: replace(vehicle.route) });
  } else if (selection.kind === 'aircraft') {
    const aircraft = world.aircraft.find((a) => a.id === selection.id);
    if (aircraft)
      updateAircraft({
        ...aircraft,
        route: aircraft.route.map((p, i) => (i === index ? { ...p, x: point.x, z: point.z } : p)),
      });
  }
}

// ---- Editing a building's footprint in the viewport ----
//
// A vertex is dragged on a copy of the object's rings and shown as a line; nothing is written to the
// world until the pointer is released, so an intermediate shape is never sent or validated, and a
// drag costs no mesh request. On release the rings are normalized and the openings are put back on
// the walls they belong to.

export function beginVertexDrag(objectId: string, ring: RingIndex, index: number) {
  const obj = useEditor.getState().world?.objects.find((o) => o.id === objectId);
  if (!obj || obj.type !== 'prism') return;
  const before = footprintOf(obj);
  const point = ringOf(before, ring)[index];
  if (!point) return;
  set({ draggedVertex: { objectId, ring, index, point, before, working: before } });
}

// A cube on the middle of an edge adds a vertex there and starts dragging it; a click without a drag
// puts it back on the straight line, where normalization drops it again.
export function beginEdgeInsert(objectId: string, ring: RingIndex, edge: number) {
  const obj = useEditor.getState().world?.objects.find((o) => o.id === objectId);
  if (!obj || obj.type !== 'prism') return;
  const before = footprintOf(obj);
  const { frame, index } = insertOnEdge(before, ring, edge);
  if (index < 0) return;
  const point = ringOf(frame, ring)[index];
  set({ draggedVertex: { objectId, ring, index, point, before, working: frame } });
}

export function moveVertexDrag(point: GroundPoint) {
  const drag = useEditor.getState().draggedVertex;
  if (drag) set({ draggedVertex: { ...drag, point } });
}

export function cancelVertexDrag() {
  if (useEditor.getState().draggedVertex) set({ draggedVertex: null });
}

export function finishVertexDrag() {
  const { draggedVertex, world } = useEditor.getState();
  if (!draggedVertex || !world) return;
  set({ draggedVertex: null });
  const obj = world.objects.find((o) => o.id === draggedVertex.objectId);
  if (!obj || obj.type !== 'prism') return;

  const rings = normalizeRings(withPoint(draggedVertex.working, draggedVertex.ring, draggedVertex.index, draggedVertex.point));
  if (rings.points.length < 3 || rings.holes.some((hole) => hole.length < 3)) {
    showError('That outline has no inside to build.');
    return;
  }
  // A vertex put back on a straight edge leaves no trace: the ring came back as it was, and an
  // inserted point that never left the line is simply gone.
  if (sameFootprint(rings, draggedVertex.before)) return;

  let openings = obj.openings ?? [];
  if (draggedVertex.ring < 0 && openings.length > 0) {
    const remapped = remapOpenings(draggedVertex.before.points, rings.points, openings);
    if ('error' in remapped) {
      showError(remapped.error);
      return;
    }
    openings = remapped.openings;
  }
  updateObject({
    ...obj,
    points: rings.points,
    holes: rings.holes.length > 0 ? rings.holes : null,
    openings: openings.length > 0 ? openings : null,
  });
}

// ---- The real world under a click ----

export function startOsmPick() {
  set({ tool: { kind: 'osm' }, toolGroup: 'map', osm: null });
}

// Asks what of the real world lies under a point of this one, and offers it. The world's own objects
// are read once — one request for its whole extent — and every click after that answers at once out
// of this machine; the panel says so while the reading is under way.
export async function pickFromOsm(x: number, z: number) {
  set({ osm: null });
  try {
    let area = useEditor.getState().osmArea ?? (await api.osmArea()).area;
    if (!area) {
      set({ osmFetching: true });
      area = (await api.fetchOsmArea()).area;
      set({ osmArea: area, osmFetching: false });
    } else {
      set({ osmArea: area });
    }
    const { candidates } = await pickWithFreshArea(x, z);
    // A click that answered clears the last one's complaint: the banner is about the click that
    // failed, not about the tool.
    set({ osm: candidates.length > 0 ? { candidates, picked: 0 } : null, error: null });
    if (candidates.length === 0) showError('Nothing from OpenStreetMap lies under that point.');
  } catch (error) {
    set({ osmFetching: false });
    showError(error);
  }
}

// A pick answers out of the kept reading; if the world moved under us since it was read (the anchor
// or the size changed), the server refuses and the reading is taken again before the click is asked.
async function pickWithFreshArea(x: number, z: number) {
  try {
    return await api.osmPick(x, z);
  } catch (error) {
    if (!(error instanceof ApiError) || error.status !== 409) throw error;
    set({ osmFetching: true });
    const area = (await api.fetchOsmArea()).area;
    set({ osmArea: area, osmFetching: false });
    return api.osmPick(x, z);
  }
}

// The picture under the ground: fetched for this world's extent and kept on this machine, then named
// by the world. The world is written afterwards: what is on disk is a cache, what the world holds is
// where it belongs.
export async function bakeGroundMap(): Promise<string | null> {
  const { world, activeWorld } = useEditor.getState();
  if (!world) return null;
  set({ mapBaking: true });
  try {
    // The server bakes for the world as it stands, so an edit still on its way — a new north, a new
    // size — has to land first. The bounds the world holds are the record of the last picture baked
    // for it, and are written afterwards, from what was actually read: a bake that fails leaves the
    // world saying which extent its picture belongs to, and the editor hiding it.
    await settleEdits();
    const current = useEditor.getState().world ?? world;
    const name = current.terrain.map ?? `${mapSlug(activeWorld)}-ground`;
    const meta = await api.bakeMap(name);
    updateTerrain({
      ...current.terrain,
      map: name,
      mapBounds: { south: meta.south, west: meta.west, north: meta.north, east: meta.east },
      mapAttribution: meta.attribution,
      showMap: true,
    });
    set({ mapFailed: false });
    return name;
  } catch (error) {
    set({ mapFailed: true });
    showError(error);
    return null;
  } finally {
    set({ mapBaking: false });
  }
}

// The real world as one mode: the picture under the ground and the objects a click can build, both
// kept on this machine. Switching it on reads whatever is missing; switching it off leaves plain
// ground, and keeps what was read for the next time.
export async function enableRealWorld() {
  const { world } = useEditor.getState();
  if (!world) return;
  if (!world.terrain.map) {
    if ((await bakeGroundMap()) === null) return;
  } else if (world.terrain.showMap === false) {
    updateTerrain({ ...world.terrain, showMap: true });
  }
  // What this machine already keeps for the world is enough: only a world it has never seen is read.
  if (!useEditor.getState().osmArea) {
    try {
      const kept = (await api.osmArea()).area;
      set({ osmArea: kept });
      if (!kept) await fetchOsmArea();
    } catch (error) {
      showError(error);
    }
  }
}

export function disableRealWorld() {
  const { world } = useEditor.getState();
  if (world) updateTerrain({ ...world.terrain, showMap: false });
}

// A world's name as a file name, for the caches kept beside it: the ground map's picture and the
// objects of the real world are named after the world they belong to.
export function mapSlug(world: string | null): string {
  return (
    (world ?? 'world')
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, '-')
      .replace(/^-|-$/g, '')
      .slice(0, 24) || 'world'
  );
}

// Reads the world's extent from the provider again, for a world whose surroundings have changed on
// the real map since it was fetched.
export async function fetchOsmArea() {
  set({ osmFetching: true });
  try {
    const { area } = await api.fetchOsmArea();
    set({ osmArea: area, osmFetching: false });
  } catch (error) {
    set({ osmFetching: false });
    showError(error);
  }
}

export function pickOsmCandidate(index: number) {
  const osm = useEditor.getState().osm;
  if (osm) set({ osm: { ...osm, picked: index } });
}

export function cancelOsmPick() {
  set({ tool: { kind: 'select' }, toolGroup: 'select', osm: null });
}

// The picked object becomes one of this world: a prism of its footprint, a road along its line, a
// tree where it stands. Its source OSM element is kept with it, so importing the same object again
// updates the one it was built into rather than adding a second copy. Colours, texture, seed and the
// object's own height above the ground stay; the footprint, its courtyards, its height and its place
// are read from OSM again.
export async function buildOsmCandidate() {
  const { world, osm } = useEditor.getState();
  const candidate = osm?.candidates[osm.picked];
  if (!world || !candidate) return;
  const source = `${candidate.osmType}/${candidate.osmId}`;
  const existing = world.objects.find((o) => o.sourceOsm === source);
  try {
    if (candidate.kind === 'highway') {
      const id = nextId('r', world.roads.map((r) => r.id));
      await api.putRoad({ id, points: candidate.points, width: Math.round((candidate.width || 7) * 100) / 100 });
      remember({ kind: 'road', id, value: null }, false);
      select({ kind: 'road', id });
    } else if (candidate.kind === 'tree') {
      if (existing) {
        updateObject({ ...existing, position: { x: candidate.points[0].x, y: existing.position.y, z: candidate.points[0].z } });
        select({ kind: 'object', id: existing.id });
      } else {
        const id = uniqueId(slug(candidate.name) || `osm-${candidate.osmId}`, world.objects.map((o) => o.id));
        await api.putObject({
          id,
          type: 'tree.oak',
          position: { x: candidate.points[0].x, y: 0, z: candidate.points[0].z },
          scale: defaultScale['tree.oak'],
          seed: randomSeed(),
          sourceOsm: source,
        });
        remember({ kind: 'object', id, value: null }, false);
        select({ kind: 'object', id });
      }
    } else {
      const footprint = footprintOfCandidate(candidate);
      if (!footprint) return;
      if (existing) {
        updateObject({
          ...existing,
          type: 'prism',
          position: { x: footprint.cx, y: existing.position.y, z: footprint.cz },
          rotationY: 0,
          scale: { x: 1, y: candidate.height, z: 1 },
          points: footprint.points,
          holes: footprint.holes.length > 0 ? footprint.holes : null,
        });
        select({ kind: 'object', id: existing.id });
      } else {
        const id = uniqueId(slug(candidate.name) || `osm-${candidate.osmId}`, world.objects.map((o) => o.id));
        await api.putObject({
          id,
          type: 'prism',
          position: { x: footprint.cx, y: 0, z: footprint.cz },
          scale: { x: 1, y: candidate.height, z: 1 },
          points: footprint.points,
          ...(footprint.holes.length > 0 ? { holes: footprint.holes } : {}),
          // An apron of the real world is asphalt with its bays painted on, not a pale slab;
          // anything else keeps the light wall and dark roof a building has by default.
          ...(candidate.kind === 'parking'
            ? { color: '#4f5358', color2: '#4f5358', texture: 'parking' }
            : {}),
          seed: randomSeed(),
          sourceOsm: source,
        });
        remember({ kind: 'object', id, value: null }, false);
        select({ kind: 'object', id });
      }
    }
    set({ osm: null, error: null });
  } catch (error) {
    showError(error);
  }
}

// The candidate's rings in the object's own metres: the outline's middle is the object's place, and
// every courtyard is written relative to it, stored the other way round. Null when a ring has no
// inside to build — a message has been shown.
function footprintOfCandidate(candidate: OsmCandidate): {
  points: GroundPoint[];
  holes: GroundPoint[][];
  cx: number;
  cz: number;
} | null {
  const ring = normalizeOutline(candidate.points);
  if (ring.length < 3) {
    showError('That outline has no inside to build.');
    return null;
  }
  const holes = candidate.holes.map(normalizeHole);
  if (holes.some((hole) => hole.length < 3)) {
    showError('A courtyard of that outline has no inside to build.');
    return null;
  }
  const cx = ring.reduce((sum, p) => sum + p.x, 0) / ring.length;
  const cz = ring.reduce((sum, p) => sum + p.z, 0) / ring.length;
  return {
    cx,
    cz,
    points: ring.map((p) => ({ x: p.x - cx, z: p.z - cz })),
    holes: holes.map((hole) => hole.map((p) => ({ x: p.x - cx, z: p.z - cz }))),
  };
}

// A name fit for an id: what the object is called where it came from, or its OSM number.
function slug(text: string): string {
  return text.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 32);
}

function uniqueId(base: string, taken: string[]): string {
  if (!taken.includes(base)) return base;
  for (let n = 2; ; n++) if (!taken.includes(`${base}-${n}`)) return `${base}-${n}`;
}

function randomSeed(): number {
  return Math.floor(Math.random() * 2 ** 31);
}
