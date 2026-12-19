import { useEffect, useState } from 'react';
import type { BufferGeometry } from 'three';
import { api } from '../api';
import type { Aircraft } from '../model';
import { showError, useEditor } from '../store';

// An aircraft mesh depends on its kind, size and paint only, so moving along the route or turning the
// body does not fetch it again.
const geometries = new Map<string, BufferGeometry>();
const requested = new Set<string>();

export function aircraftKey(aircraft: Aircraft): string {
  return JSON.stringify([aircraft.kind, aircraft.width, aircraft.height, aircraft.length, aircraft.color]);
}

function meshDraft(aircraft: Aircraft, key: string): Aircraft {
  return {
    id: key,
    kind: aircraft.kind,
    route: [],
    speed: 0,
    return: 'loop',
    width: aircraft.width,
    height: aircraft.height,
    length: aircraft.length,
    color: aircraft.color,
    detectable: true,
  };
}

export function useAircraftGeometries(aircraft: Aircraft[]): Map<string, BufferGeometry> {
  const [, setLoads] = useState(0);
  useEffect(() => {
    const missing = new Map<string, Aircraft>();
    for (const craft of aircraft) {
      const key = aircraftKey(craft);
      if (!geometries.has(key) && !requested.has(key)) missing.set(key, meshDraft(craft, key));
    }
    if (missing.size === 0) return;
    for (const key of missing.keys()) requested.add(key);
    api
      .aircraftMeshes([...missing.values()])
      .then((loaded) => {
        // Drop meshes no aircraft uses any more, once their replacements are here.
        const used = new Set(useEditor.getState().world?.aircraft.map(aircraftKey));
        for (const [key, geometry] of geometries)
          if (!used.has(key)) {
            geometry.dispose();
            geometries.delete(key);
          }
        for (const [key, geometry] of loaded) geometries.set(key, geometry);
        setLoads((n) => n + 1);
      })
      .catch(showError)
      .finally(() => {
        for (const key of missing.keys()) requested.delete(key);
      });
  }, [aircraft]);
  return geometries;
}
