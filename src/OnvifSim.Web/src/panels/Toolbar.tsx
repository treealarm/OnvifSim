import { LinksDialog } from './LinksDialog';
import {
  cancelDrawing,
  createRadar,
  disableRealWorld,
  enableRealWorld,
  finishCourtyard,
  finishDrawing,
  redo,
  setTool,
  setToolGroup,
  startDrawing,
  toolGroupOf,
  undo,
  useEditor,
  type BrushKind,
  type Drawable,
  type Placeable,
  type Tool,
  type ToolGroup,
} from '../store';

const groups: { group: ToolGroup; label: string }[] = [
  { group: 'select', label: 'Select' },
  { group: 'add', label: 'Add' },
  { group: 'draw', label: 'Draw' },
  { group: 'map', label: 'Map' },
  { group: 'terrain', label: 'Terrain' },
];

const placeables: { what: Placeable; label: string }[] = [
  { what: 'tree.pine', label: 'Pine' },
  { what: 'tree.oak', label: 'Oak' },
  { what: 'house', label: 'House' },
  { what: 'rock', label: 'Rock' },
  { what: 'box', label: 'Box' },
  { what: 'floor', label: 'Floor' },
  { what: 'car', label: 'Car' },
  { what: 'camera.fixed', label: 'Fixed camera' },
  { what: 'camera.ptz', label: 'PTZ camera' },
  // A lamp is put down like any other object, but it is a device: a relay drives it.
  { what: 'lamp', label: 'Lamp' },
];

const brushes: { brush: BrushKind; label: string }[] = [
  { brush: 'raise', label: 'Raise' },
  { brush: 'lower', label: 'Lower' },
  { brush: 'smooth', label: 'Smooth' },
  { brush: 'flatten', label: 'Flatten' },
];

const drawables: { what: Drawable; label: string }[] = [
  { what: 'road', label: 'Road' },
  { what: 'walker', label: 'Person' },
  { what: 'vehicle', label: 'Car route' },
  { what: 'aircraft', label: 'Aircraft' },
  { what: 'drone', label: 'Drone' },
  // A footprint clicked point by point, built as one prism: any building shape, a lot, a pond.
  { what: 'building', label: 'Building' },
];

function sameTool(a: Tool, b: Tool): boolean {
  if (a.kind === 'place' && b.kind === 'place') return a.what === b.what;
  if (a.kind === 'brush' && b.kind === 'brush') return a.brush === b.brush;
  if (a.kind === 'draw' && b.kind === 'draw') return a.what === b.what;
  return a.kind === b.kind;
}

// Pressing the active tool again goes back to selecting.
// The real world as one mode: the OpenStreetMap picture under the ground and the objects a click can
// build, both read once and kept on this machine. Off is plain ground, and what was read stays.
function RealWorldSwitch() {
  const terrain = useEditor((s) => s.world?.terrain);
  const osmFetching = useEditor((s) => s.osmFetching);
  const mapBaking = useEditor((s) => s.mapBaking);
  if (!terrain) return null;
  const on = Boolean(terrain.map) && terrain.showMap !== false;
  const busy = osmFetching || mapBaking;
  return (
    <label className="check" title="The real map under the ground and the objects a click can build; both are kept on this machine.">
      <input
        type="checkbox"
        checked={on}
        disabled={busy}
        onChange={(event) => void (event.target.checked ? enableRealWorld() : disableRealWorld())}
      />
      OpenStreetMap
      {busy && <span className="hint">reading…</span>}
    </label>
  );
}

function ToolButton({ current, value, label }: { current: Tool; value: Tool; label: string }) {
  const active = sameTool(current, value);
  return (
    <button type="button" aria-pressed={active} onClick={() => setTool(active ? { kind: 'select' } : value)}>
      {label}
    </button>
  );
}

// Two rows: the palette tabs choose what the second row offers; the second row holds the tools, with
// undo and redo always at its left. A tab is only a filter: the active tool keeps doing what it did.
export function Toolbar() {
  const tool = useEditor((s) => s.tool);
  const palette = useEditor((s) => s.toolGroup);
  const activeGroup = toolGroupOf(tool);
  const gizmo = useEditor((s) => s.gizmo);
  const radius = useEditor((s) => s.brushRadius);
  const strength = useEditor((s) => s.brushStrength);
  const undoSteps = useEditor((s) => s.undoSteps);
  const redoSteps = useEditor((s) => s.redoSteps);
  const cutaway = useEditor((s) => s.cutaway);
  const linksOpen = useEditor((s) => s.linksOpen);

  return (
    <div className="toolbar">
      <div className="mode-tabs" role="group" aria-label="Tool groups">
        {groups.map(({ group, label }) => (
          <button key={group} type="button" aria-pressed={palette === group} onClick={() => setToolGroup(group)}>
            {label}
            {activeGroup === group && <span className="active-group-dot" aria-hidden="true" />}
          </button>
        ))}
        {/* Not a tool and not a palette: wiring joins devices across cameras, so it stands just past
            the palettes, on the far side of a divider. */}
        <div className="palette-action" role="group" aria-label="Wiring">
          <button
            type="button"
            onClick={() => useEditor.setState({ linksOpen: true })}
            title="Connect relay outputs to digital inputs and lamps"
          >
            Wiring…
          </button>
        </div>
      </div>
      <div className="palette" role="group" aria-label="Tools">
        <div className="group" role="group" aria-label="History">
          <button type="button" disabled={undoSteps === 0} onClick={undo} title="Ctrl+Z">
            Undo
          </button>
          <button type="button" disabled={redoSteps === 0} onClick={redo} title="Ctrl+Shift+Z, Ctrl+Y">
            Redo
          </button>
        </div>
        <div className="group" role="group" aria-label="View">
          <button
            type="button"
            aria-pressed={cutaway}
            onClick={() => useEditor.setState({ cutaway: !cutaway })}
            title="Hide everything above 2.5 m, to see and edit inside a building"
          >
            Cutaway
          </button>
        </div>
        {palette === 'select' && (
          <div className="group" role="group" aria-label="Select and transform">
            <ToolButton current={tool} value={{ kind: 'select' }} label="Select" />
            <button type="button" aria-pressed={gizmo === 'move'} onClick={() => useEditor.setState({ gizmo: 'move' })} title="G">
              Move
            </button>
            <button type="button" aria-pressed={gizmo === 'rotate'} onClick={() => useEditor.setState({ gizmo: 'rotate' })} title="R">
              Rotate
            </button>
          </div>
        )}
        {palette === 'add' && (
          <div className="group" role="group" aria-label="Add object">
            {placeables.map((p) => (
              <ToolButton current={tool} key={p.what} value={{ kind: 'place', what: p.what }} label={p.label} />
            ))}
            {/* A virtual radar has no position or marker in the scene, so it is added at once rather
                than as a tool waiting for a click on the ground. */}
            <button type="button" onClick={() => void createRadar()} title="Add a virtual radar device">
              Virtual radar
            </button>
          </div>
        )}
        {palette === 'map' && (
          <div className="group" role="group" aria-label="Real objects">
            <ToolButton current={tool} value={{ kind: 'osm' }} label="Pick from OSM" />
            {/* The ground map belongs to this palette as much as the pick does: it is the real world
                under the world. Its own switch lives here, not only at the bottom of the panel. */}
            <RealWorldSwitch />
            {tool.kind === 'osm' && (
              <span className="hint">Click an object or the ground where the real one is; what lies under the click is offered in the panel.</span>
            )}
          </div>
        )}
        {palette === 'draw' && (
          <div className="group" role="group" aria-label="Draw">
            {drawables.map((d) => {
              const active = tool.kind === 'draw' && tool.what === d.what;
              return (
                <button key={d.what} type="button" aria-pressed={active} onClick={() => (active ? cancelDrawing() : startDrawing(d.what))}>
                  {d.label}
                </button>
              );
            })}
            {(tool.kind === 'draw' || tool.kind === 'courtyard') && (
              <>
                <span className="hint">
                  {tool.points.length === 0
                    ? tool.kind === 'courtyard'
                      ? 'Click inside the building to set the first point of its courtyard'
                      : 'Click the ground to set the first point'
                    : tool.kind === 'courtyard'
                      ? `Courtyard: ${tool.points.length} point${tool.points.length > 1 ? 's' : ''}; double-click or Enter to finish`
                      : `${tool.points.length} point${tool.points.length > 1 ? 's' : ''}; double-click or Enter to finish`}
                </span>
                <button type="button" onClick={() => (tool.kind === 'courtyard' ? finishCourtyard() : void finishDrawing())}>
                  Finish
                </button>
                <button type="button" onClick={cancelDrawing}>
                  Cancel
                </button>
              </>
            )}
          </div>
        )}
        {palette === 'terrain' && (
          <div className="group" role="group" aria-label="Terrain brushes">
            {brushes.map((b) => (
              <ToolButton current={tool} key={b.brush} value={{ kind: 'brush', brush: b.brush }} label={b.label} />
            ))}
            {tool.kind === 'brush' && (
              <>
                <label>
                  Radius
                  <input type="range" min={2} max={60} value={radius} onChange={(e) => useEditor.setState({ brushRadius: Number(e.target.value) })} />
                </label>
                <label>
                  Strength
                  <input type="range" min={0.05} max={2} step={0.05} value={strength} onChange={(e) => useEditor.setState({ brushStrength: Number(e.target.value) })} />
                </label>
              </>
            )}
          </div>
        )}
      </div>
      <LinksDialog open={linksOpen} onClose={() => useEditor.setState({ linksOpen: false })} />
    </div>
  );
}
