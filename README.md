# OnvifSim

<p align="center">
  <img src="docs/images/banner.jpg" alt="OnvifSim, an ONVIF IP camera simulator: four simulated cameras, one of them PTZ, showing a village with a person walking down the road" width="100%">
</p>

<p align="center">
  <a href="https://github.com/treealarm/OnvifSim/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/treealarm/OnvifSim/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="https://github.com/treealarm/OnvifSim/releases"><img src="https://img.shields.io/github/v/release/treealarm/OnvifSim?filter=v*&style=flat-square" alt="Release"></a>
  <a href="https://github.com/treealarm/OnvifSim/pkgs/container/onvifsim"><img src="https://img.shields.io/badge/docker-ghcr.io%2Ftreealarm%2Fonvifsim-2496ED?style=flat-square&logo=docker&logoColor=white" alt="Docker"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue.svg?style=flat-square" alt="MIT"></a>
  <a href="https://github.com/sponsors/treealarm"><img src="https://img.shields.io/badge/sponsor-%E2%99%A5-ea4aaa?style=flat-square&logo=githubsponsors&logoColor=white" alt="Sponsor"></a>
</p>

**An ONVIF IP camera simulator.** Run one program and get as many virtual network cameras as you
like: each one is found by WS-Discovery, answers ONVIF on its own port, streams RTSP and turns when
it gets PTZ commands, just like real hardware. Point ONVIF Device Manager, an NVR or VMS, or your own
ONVIF client at it; no cameras needed.

What the cameras show is not a test pattern or a looped video: they look at a 3D world you build in
the browser (terrain, trees, houses, roads, cars with readable licence plates, people walking and
cars driving their routes), so a PTZ camera really turns towards what you asked for, and a person
walks out of one camera's view into the next. Prepare as many worlds as the tests need, switch between them from the
editor, and put away the ones you no longer use without losing them.

<p align="center">
  <img src="docs/images/editor.gif" alt="The editor: a PTZ camera turned with the joystick and zoomed in, its picture beside the 3D view" width="90%">
</p>

## Features

**Cameras that behave like real ONVIF devices**
- Fixed and PTZ cameras, each an ONVIF device on its own port
  (`http://<host>:8001/onvif/device_service`, 8002, …).
- WS-Discovery: clients that search the network find them by themselves.
- ONVIF Device, Media, Media2, PTZ, Imaging and Events services; the request and response types are
  generated from the official ONVIF WSDL.
- Authentication as on real cameras: WS-Security UsernameToken, HTTP Digest and Basic, per-camera users.
- Settings changed over ONVIF (resolution, frame rate, bitrate, image settings, presets, home position)
  are kept in the world file and survive a restart.
- ONVIF DeviceIO (relay outputs and digital inputs) and geolocation (`GetGeoLocation`,
  `SetGeoLocation`), on a world anchored to a real place on the Earth.

**Video**
- RTSP for every camera: Motion JPEG always, H.264 through the bundled ffmpeg; RTP over UDP or
  interleaved in TCP.
- Snapshot URIs, and a live Motion JPEG page for the browser.
- One or more streams per camera, each an ONVIF profile with its own RTSP path, resolution, frame
  rate and quality. A camera starts with `Profile_1` (JPEG at `/<camera id>`) and `Profile_2` (H.264
  at `/<camera id>/h264`); add or remove streams in the camera panel.

**Analytics with exact answers**
- Every camera reports the people, cars and aircraft it sees, as a camera's own analytics would: boxes with
  object ids in the ONVIF metadata track of its RTSP streams (`vnd.onvif.metadata`), five times a
  second. A person is classed `Human`, a moving car `Vehicle`.
- The boxes are exact, to the pixel of the picture, and objects hidden behind a house or a hill are
  not reported, so a VMS's overlay, tracking or rules can be checked against the truth.
- Optionally the PTZ position too, in the same track.
- Motion events through ONVIF pull points (`tns1:VideoSource/MotionAlarm`,
  `tns1:RuleEngine/CellMotionDetector/Motion`) while someone or a car is in view.

**A virtual radar for ground truth**
- A radar is an ONVIF analytics device of its own, not a camera. It reports every person walking,
  every motorised or parked-then-moving car and every aircraft — fixed-wing or quadcopter — in the
  world, whatever `detectable` says, behind a house or outside every camera's view. The world's id
  is in `UUID` (e.g. `walker-1`); the integer `ObjectId` belongs to the world's target registry and
  stays while the object exists in the world, regardless of subscribers, resolution, markers or a
  radar reboot; it is never reused within the world period, and `tt:ObjectTree/tt:Delete` is sent
  when the object leaves the world. Static objects are map drawing only and never appear as targets.
- A radar's video streams are its ONVIF profiles. Without a stream list an old radar keeps its one
  computed legacy profile **Radar View** (`Profile_1`, JPEG 1280×720 at 10 fps with quality 70 on
  `/{radarId}`). Any stream may be JPEG or H.264 (when ffmpeg is available) with its own resolution,
  frame rate, quality, bitrate and key-frame interval, and every streaming path carries video on
  `track1` and metadata on `track2` (`vnd.onvif.metadata/90000`). The same pipeline serves RTSP,
  Motion JPEG preview, snapshots and `/onvif/snapshot.jpg`.
- The picture is an orthogonal top-down map of the whole world, north up, with no zoom, crop or
  field of view: terrain, roads, building footprints, trees and other static objects form the cached
  map layer, and **every** moving object of the world is drawn over it with a contrasting outline
  (people as circles, cars and aircraft as oriented rectangles with a direction arrow; markers never
  smaller than 12 px, centred on the exact position). The map bounds cover the terrain, all static
  footprints, every point of every route and the current positions, and expand before a frame is
  drawn rather than clipping an object; ordinary movement never rescales the map. `BoundingBox` is
  the rectangle of the marker painted for that stream's frame; the renderer cannot drop a target.
- Each object carries a canonical state computed from the world at the sample moment: world metres
  (X east, Y up, Z south) in `urn:onvifsim` `tt:Appearance/tt:Extension/ons:GroundTruth` (`Position`,
  `Velocity`, `Dimensions`, `Orientation` yaw/pitch/roll, `TrueHeading`, `CourseOverGround`,
  `HeightAboveGround`, `VerticalSpeed`; units and reference in attributes), WGS84 lat/lon/elevation
  in `tt:GeoLocation` (sea-level elevation is the anchor elevation plus world Y, height above
  terrain subtracts the terrain under the object), `tt:Behaviour/Speed` and
  `tt:Behaviour/Direction` in the device frame. `TrueHeading`/`CourseOverGround` are true azimuths
  from true north; the course is absent when there is no horizontal motion. Body orientation and
  direction of travel are independent (a sideways-flying aircraft differs). Aircraft are classed
  `Aircraft` (fixed wing) and `Drone` (quadcopter), matching the camera analytics.
- ONVIF Device, Media2 and Analytics services (`GetSupportedMetadata` with the `urn:onvifsim` type
  and a deterministic `SampleFrame`), WS-Discovery, and authentication with per-radar users as on
  cameras. Media2 reads and writes the radar's stream settings (`SetVideoEncoderConfiguration`),
  lists each stream as a profile with its encoder, metadata and analytics configurations, and does
  not advertise camera-only capabilities such as PTZ, Imaging or rotation.
- **ONVIF Profile M.** With at least one user the radar advertises
  `onvif://www.onvif.org/Profile/M` and implements the mandatory Profile M interface set: Device,
  Media2 and Analytics services with their `GetServiceCapabilities`; WS-Discovery with `GetScopes`,
  `GetDiscoveryMode`/`SetDiscoveryMode` and `SetScopes`/`AddScopes`/`RemoveScopes`; `SystemReboot`
  (a controlled restart of the virtual radar, not a no-op); each radar profile with
  `AddConfiguration`/`RemoveConfiguration`, metadata configuration get/options/set including the
  `Events` presence and topic filter; analytics module management (`GetSupportedAnalyticsModules`,
  `GetAnalyticsModules`, `CreateAnalyticsModules`, `ModifyAnalyticsModules`,
  `DeleteAnalyticsModules`, `GetAnalyticsModuleOptions` for the vendor module `ons:GroundTruth`);
  `GetSupportedMetadata`; the Event service with pull points and the `tns1:Media/ProfileChanged` and
  `tns1:Media/ConfigurationChanged` events; and RTSP over RTP/UDP, RTP/RTSP/TCP, RTP/RTSP/HTTP/TCP
  and RTP/RTSP/HTTPS/TCP (an HTTP GET/POST tunnel on the radar's ONVIF port, plain or over TLS with
  a configurable certificate or an ephemeral self-signed one whose SAN matches the address the
  client connected to). The legacy fields (`profileName`, `profileConfigurations`, `metadata`,
  `analyticsModuleName`) remain the settings of `Profile_1`; other profiles keep their own settings
  in `profileSettings`, with tokens `Profile_N`, `VideoEncoder_N`, `Metadata_N` and
  `VideoAnalytics_N`. A profile's configuration set drives its stream: removing `VideoEncoder` or
  `Metadata` removes the corresponding track, removing `Analytics` stops the ground-truth
  documents, and events configured in `Metadata` are carried in the metadata stream. Profile M
  requires HTTP Digest and RTSP Digest, so with no users the radar is open, does not advertise
  `Profile/M`, and is a simulator relaxation, not a Profile M configuration. Camera-only steps
  `OnvifLib.Probe` tries (OSD, rules, DeviceIO) answer `ActionNotSupported`.

**Devices you can wire**
- A camera carries ONVIF relay outputs and digital inputs, and a wire joins a relay of one camera to
  an input or a lamp of any other: a closed contact closes the input's circuit, which reads active
  while it is not in the idle state the input names, and a closed relay lights the lamps it drives.
- A relay reports its coil (what `SetRelayOutputState` sets) and its contact apart, and a monostable
  relay de-energises after its delay. A contact, an input or a relay's idle state that changes raises
  the ONVIF `Device/Trigger/Relay` and `Device/Trigger/DigitalInput` property events.
- Lamps are objects of the world, glowing in a colour of their own; the editor's **Wiring** window
  pairs relays with the inputs and lamps they drive, and a camera's picture can caption their states.

**PTZ you can see**
- AbsoluteMove, RelativeMove, ContinuousMove, Stop, GetStatus, presets and home.
- The head turns at the camera's set speeds and the stream shows it turning; AbsoluteMove ends exactly
  where asked, so a test can check the result on the picture.
- An optional pan/tilt degree grid over the picture shows where the camera is pointing.

**A world you edit in the browser**
- Place trees, houses and flat-roofed offices, rocks, boxes, floors tiled by the server, cars with
  editable licence plates and fixed or PTZ cameras; sculpt the terrain; draw roads and routes for
  people who walk them and cars that drive them over and over. Every surface carries a texture of
  its own — drawn from its colours, never from a picture — so a wall, a road and a floor are told
  apart at a glance; a surface can also be made smooth.
- Draw a building as any closed outline — walls, roof and floor from both sides — cut doorways into
  its walls, and draw a courtyard into it: the selected building's card offers **Draw courtyard**,
  clicks over its roof put the ring down, and the roof and floor open over it. Drag a vertex in the
  viewport, or an edge's midpoint to add one; a doorway keeps its place on the wall it was cut into.
- Prepare any number of named worlds in the data directory and switch between them in the header,
  without restarting; move a world to the trash and restore it, or empty the trash for good. A
  Maryland hall with a fixed master and a PTZ camera facing each other, a doorway onto a ring road
  where a second pair — a master looking back along the way out, a slave between it and the door —
  follows the person who walks out and turns along the road, a camera riding the car, a fixed-wing aircraft and a quadcopter
  patrolling the campus with a radar reporting them, and relays wired to a lamp and a sensor ship as
  an example.
- See each camera's picture beside the 3D view, with the people, cars and aircraft its analytics
  reports boxed, and drive PTZ cameras with a joystick.
- See where every camera looks at a glance: each view is a prism in a colour of its own, with the
  grid of rays where its picture meets the ground or an object — the patch it really covers, even
  when part of that picture looks over the horizon. **Cutaway** opens a building from above.
- Draw 3D routes for fixed-wing aircraft and quadcopters, put a camera on one or a car (its mount is
  then in the host's own frame, following the full host orientation), and mount camera analytics on
  aircraft too: an aircraft is classed `Aircraft` or `Drone` in the camera's metadata, is hidden by
  terrain and buildings from a camera's view while the radar still reports it, and a camera on an
  aircraft does not see its own host.
- Find every object, camera, road, person, moving car and aircraft in the contents tree and select
  it there — the reliable way to reach a person only a few pixels tall in the 3D view.
- Add a virtual radar from the palette; it has no place in the 3D scene, so it is created at once
  and listed under **Radars** in the contents tree. Its card shows a pinned whole-world Motion JPEG
  preview through the selected JPEG stream's pipeline, lets the user pick the preview stream, edit
  or add JPEG and H.264 streams, and edits the name, ONVIF and RTSP ports, bind address and users.
  The radar has no video zoom, crop or 3D marker.
- Every edit is live, on all streams within a moment; undo and redo; no Save button.
- Worlds are JSON files you can keep in git; an HTTP API changes them from scripts and tests.

**Runs anywhere**
- Windows installer (MSI), portable zips for Windows and Linux (x64, arm64), a Docker image (amd64,
  arm64), a snap.
- One self-contained program, no GPU: a built-in software renderer draws the pictures.

**Use it for**
- Developing and testing an ONVIF client, NVR or VMS without a shelf of cameras.
- Automated tests in CI: the picture depends only on the world and the clock, so runs are repeatable.
- Trying out PTZ control, presets and following a person from one camera to the next.
- Demos and training: a whole site of cameras on a laptop.

## Why a simulator

There are good ONVIF servers already; they turn a real camera, a video file or an RTSP stream into
an ONVIF device, which is what they are for. OnvifSim has no video source: it renders a world, so
what the cameras show depends on where they are and where they point.

| | OnvifSim |
|---|---|
| Video | Rendered from the world, per camera; no camera, file or stream needed |
| PTZ | Moves the picture: the head turns at its set speed and the stream shows it turning; AbsoluteMove ends exactly where asked, which a test can check on the picture |
| Several cameras | One world seen from different places: overlapping views, a person walking from one camera's view into the next |
| Repeatable | The picture is a function of the world and the clock: the same world file gives the same frames, in CI too |
| Setup | One program, one Docker image or one installer; worlds are JSON files you can keep in git, and the editor switches between them while the cameras keep running |

> Tested against real clients: OnvifLib and its Probe and GUI, onvif-zeep, ffmpeg, VLC, GStreamer
> and go2rtc. What changes from release to release is in the
> [changelog](CHANGELOG.md).

## Run

- **Windows**: the MSI from [Releases](https://github.com/treealarm/OnvifSim/releases) puts OnvifSim in
  the Start menu; starting it opens the editor in the browser.
- **Windows, Linux (x64, arm64)**: the portable zips from Releases; unzip and run `OnvifSim`.
- **Docker**: see [below](#docker).
- **Snap** (or Ubuntu's App Center): `sudo snap install onvifsim` runs it as a service, with the
  worlds in `/var/snap/onvifsim/common`; OnvifSim in the applications menu opens the editor.

Every package carries ffmpeg for the H.264 streams. Worlds are kept in `%LOCALAPPDATA%\OnvifSim`
or `~/.local/share/OnvifSim`; on first start the default village and the Maryland campus demo world
are written there. The village has a car and walkers on its road in view of the fixed camera; the
Maryland world has its cameras, a campus radar, a fixed-wing aircraft and a quadcopter. The editor is at
http://localhost:18180/.

| Option | |
|---|---|
| `--data <dir>` | where the worlds, their trash and the recordings are kept |
| `--port <port>` | the editor and API (18180) |
| `--no-browser` | do not open the editor on start (it opens only where there is a desktop anyway) |
| `--ffmpeg <path\|none>` | the ffmpeg for H.264; by default the bundled one, then the one on PATH |

Ports are under [Ports](#ports). From source, with the .NET 10 SDK and Node.js 20.19 or later
(`dotnet build` runs `npm` for the editor when its sources change; without Node.js the server still
builds and serves everything except the editor):

```bash
dotnet run -c Release --project src/OnvifSim.Server -- --data ./data
```

## Worlds

One world is active; any number of others are kept beside it and opened from the editor without a
restart. A fresh data directory starts with two: the village (`default`, opened first) and the
Maryland campus demo (`maryland`).

```text
<data>/
  active-world.json       the world a restart opens
  worlds/<name>.json      every world
  trash/<name>.json       worlds moved out of the list
  maps/<name>.png         ground maps fetched for a world, with <name>.json beside them
  recordings.json         the cameras' own recordings (see Profile G below)
```

### A map under the ground

A world can carry a raster map drawn under its terrain, which makes it easy to lay a building out
over a real place. The picture is **not part of the world file**: it is a local cache in
`maps/<name>.png`, fetched once for the world's own extent from a tile provider and kept on the
machine. Every output pixel is turned into a world coordinate and then into a tile, so the world's
anchor, its true north and any terrain size come out right.

- **Terrain settings:** `map` names the cache, `mapBounds` records where the picture's edges lie, so a
  moved anchor or a resized terrain shows up as a map that no longer fits rather than one drawn in the
  wrong place, `showMap` switches drawing off without deleting it, and `mapAttribution` is the credit
  the provider requires.
- **Bake it** from the editor's world panel (or `POST /api/terrain/map/bake {"name": "..."}`); it
  needs the internet once. A map that cannot be fetched, does not fit or is broken is simply not
  drawn — the terrain keeps its own colour, and a world without a map is a valid world.
- **Provider:** `ONVIFSIM_MAP_TILE_URL` (default `https://tile.openstreetmap.org/{z}/{x}/{y}.png`),
  any `{z}`/`{x}`/`{y}` service. The OpenStreetMap tile service's policy forbids bulk downloading and
  offline maps, so OnvifSim never ships pixels: each installation fetches a handful of tiles for its
  own world once. Point this at your own or a commercial provider for a product deployment, and keep
  the credit line.

### Building from the real world

The editor's **Map → Pick from OSM** tool reads the real world around a world **once per world**:
one Overpass query (`ONVIFSIM_OSM_URL`, default `https://overpass-api.de/api/interpreter`) for the
world's own extent, kept on this machine beside the ground map (`osm/<world>.json`, a cache like the
map's — never part of a world file). After that every click answers at once out of that reading. A
public Overpass answers in anything from a second to most of a minute, so the panel says the reading
is under way; a query that has not answered in 60 s is refused with a message naming
`ONVIFSIM_OSM_URL`, and a world whose anchor or size has moved since is read again.

The Map palette's **OpenStreetMap** switch is the mode: on, the picture under the ground is drawn and
whatever of the two caches is missing is read; off, the ground is plain — in the editor and in every
camera's picture — and what was read stays on the machine. `terrain.showMap` is that switch in the
world file.

A click offers what of the real world this simulator can build: a building or a parking lot as a
prism of its footprint, a road as a road, a tree as a tree. A click on an object asks about the
object's own place, a click on the ground about the point under it, and the footprint that holds the
point comes before anything that merely passes near it. The picked object is outlined before it is
built, its courtyards too, and the OSM element it came from is kept on the object (`sourceOsm`).
Picking the same element again updates that object — its footprint, courtyards, height and place are
read from OSM again, while its colours, texture and seed stay — rather than adding a second one. A
building drawn with a courtyard is one prism with the court open: roof and floor stop at its inner
ring, and its walls face into it. A footprint whose courtyard cannot be built is not offered at all,
rather than built as a lid over the court. A courtyard can also be drawn into a building by hand
after it is built; picking the same element again reads its courtyards from OSM and replaces the
hand-drawn ones. Roads carry no `sourceOsm`, so importing a road twice
adds it twice. Data © OpenStreetMap contributors.

- **Switch** by choosing a world in the header's list. Edits in the outgoing world are saved first,
  and the new world starts with an empty undo history.
- **Manage worlds** in the header creates an empty world — flat ground, no cameras — and opens it,
  and offers **Trash**, **Restore** and **Empty trash**: a trashed world keeps its file and can be brought back;
  emptying the trash deletes those files permanently. The active world may be trashed too — the next
  world opens, or a fresh empty `default` if none is left.
- Names may contain spaces and any letters, Cyrillic included. Path separators, control characters
  and Windows device names are refused; names are compared without regard to case.
- If the world being left has camera recordings, the editor asks whether to **clear the cameras' SD
  cards** or keep them. Keeping carries footage for the same camera ids into the new world; clearing
  starts every card again.
- An installation from before worlds had names keeps its `world.json`; it becomes
  `worlds/default.json` on the first start.

The library over HTTP, for scripts and tests:

| Method and path | |
|---|---|
| `GET /api/worlds` | the active world, all worlds, the trash, and whether the active world has recordings |
| `POST /api/worlds` `{ "name", "clearRecordings" }` | create an empty world and open it |
| `POST /api/worlds/{name}/activate` `{ "clearRecordings" }` | open a world |
| `POST /api/worlds/{name}/trash` `{ "clearRecordings" }` | move a world to the trash |
| `POST /api/trash/{name}/restore` `{ "name" }` | bring a trashed world back, optionally renamed |
| `DELETE /api/trash` | delete every trashed world permanently |

When a recordings choice is needed and the body leaves `clearRecordings` out, the server answers 409
with `"code": "recordings"`, so a client has to choose before a switch happens.

<p align="center">
  <img src="docs/images/worlds.png" alt="The world manager: the list of worlds, a field for a new world and the trash" width="90%">
</p>

## Docker

```bash
docker compose up -d                                # Linux: host networking, WS-Discovery works
docker compose -f docker-compose.ports.yml up -d    # Docker Desktop (Windows, macOS): mapped ports
```

The image `ghcr.io/treealarm/onvifsim` (amd64 and arm64) has ffmpeg, so H.264 is on, and keeps the
worlds in the `/data` volume. With host networking the cameras are on the LAN as they would be on real
hardware: discovery, ONVIF ports 8001…, RTSP 8554. Docker Desktop cannot put a container on the LAN,
so `docker-compose.ports.yml` maps the ports one by one (cameras 8001–8016) and turns discovery off;
connect to `http://<host>:8001/onvif/device_service` and so on. Behind NAT or in a VM, set
`ONVIFSIM_ADVERTISE_HOST` to the address clients should use.

## Editor

The browser editor shows the world in 3D and changes it live; there is no Save button, every edit
reaches the cameras and the active world's file within a moment. Undo and Redo (Ctrl+Z,
Ctrl+Shift+Z or Ctrl+Y) step back and forth through the last 100 edits; turning a PTZ camera is not
an edit. Switching worlds clears the history, and undo starts again in the new world.

The toolbar has two rows: **Select**, **Add**, **Draw** and **Terrain** choose which tools the second
row offers; Undo and Redo stay at its left. Choosing a tab only changes the palette — the active tool
is marked with a dot, so the viewport keeps doing exactly what it did until another tool is picked.
**Wiring…**, past Terrain, opens the window that pairs relays with the inputs and lamps they drive.

- **Select, Move, Rotate**: click anything in the viewport or in the contents tree to select it; drag
  the gizmo to move it (G) or turn it (R), or type exact values in the panel. Delete removes the
  selection, Escape drops it.
- **Add** trees, houses and offices, rocks, boxes, cars, lamps, fixed or PTZ cameras and a virtual
  radar: pick a scene object or camera and click the ground; a radar is added at once without a
  click. **Cutaway**, at the left of the tools row, clips the objects and devices above
  2.5 m so a room can be seen and edited from above; a click above the cut plane goes through to what
  stands behind it.
- **Draw** roads, people, car routes, aircraft routes and building outlines: click the ground point
  by point and finish with a double-click or Enter. A person walks their route, a car drives theirs
  over and over; a car turns to follow the route. An **Aircraft** or **Drone** route is drawn the same
  way at a default altitude, then its points' absolute altitude, kind, speed, sizes and paint are
  edited in its card; a quadcopter may also keep its own body heading and fly sideways. **Closed loop** makes the last point join the first, so they go
  round; left open, they turn round at the last point and come back. A road can be closed into a ring
  the same way. Every camera sees them move: where they are follows from the clock, so all streams and
  snapshots agree. Drag the points of a selected road or route to reshape it. A selected building's
  card offers **Draw courtyard**: click over its roof (an invisible plane at the roof's height, so a
  click lands where the eye does) and finish the same way; the ring is checked against the outline
  and the courtyards already there and refused, never silently repaired, when it does not fit. A
  refused ring keeps its points, so it can be added to or cancelled with Escape; nothing is written
  until it is finished. Openings are cut into the outer walls only, not into courtyard walls.
- **Terrain** brushes: Raise, Lower, Smooth and Flatten, with radius and strength.
- **Contents** lists every camera, object, road, person, moving car and aircraft in the world on the
  left. Objects are grouped by type, and opening a type shows its ids. Clicking a row selects it exactly as
  clicking it in 3D does — the reliable way to reach a person only a few pixels tall. The **World
  environment** row shows the sun, sky, fog and terrain settings.

<p align="center">
  <img src="docs/images/editor-tree.png" alt="The editor: the 3D view, the contents tree with cameras, objects, roads and people, and the inspector" width="90%">
</p>

- **Cameras** show what they see (the server's own picture, the same as RTSP), their ONVIF and RTSP
  addresses and every setting: mount, field of view, PTZ limits and speeds, their streams, image
  adjustments, users, the address and ports they listen on, and a colour of their own, which their
  body and the prism of where they look take in the editor and in the other cameras' pictures. A
  PTZ camera gets a joystick (drag it, or focus it and hold the arrow keys), zoom buttons and
  pan/tilt/zoom boxes that drive the same PTZ head as ONVIF clients. **Mounted on** picks a car or
  an aircraft as the host; the camera's offset and orientation are then in the host's own frame and
  follow its full motion (an aircraft's yaw, pitch and roll).
  Every stream has a name, a path and its own encoder settings; **Add** makes a new profile, **Remove**
  takes it and its RTSP path away, and at least one stream stays. **Bind address** makes the camera's
  ONVIF listener and RTSP port listen on one interface; **RTSP port** 0 keeps the global one.
  A camera's view is drawn as the prism its eye and the four corners of its picture make, ending on
  the first thing in its way, in a palette colour of its own unless the camera has one of its own,
  so overlapping views stay apart.
- **Devices**, before a camera's streams, are its relay outputs and digital inputs: a relay's mode,
  delay and idle state, and the switch that energises it with the contact it makes shown below; an
  input's polarity and what it reads. **States on the picture** captions them over the camera's own
  picture, and **Wiring…** opens the window that connects every relay to the inputs and lamps it
  drives — relays on the left, inputs and lamps on the right.
- **Find**, in any inspector, flies the editor camera to what is being edited, keeping the direction
  it is looked at now.
- **Lamps** carry a name tag with their state over the scene, and the selected one a ring drawn over
  everything, roof included — a metre of post at the world's scale is otherwise invisible inside a
  building.

<p align="center">
  <img src="docs/images/camera-streams.png" alt="A camera panel: its ONVIF and RTSP addresses, and the list of its streams with each path and encoder settings" width="90%">
</p>

- **Cars** have a plate text field: Latin letters, digits, spaces and hyphens, up to 8 characters. The
  plate is part of the mesh, so it appears in every camera picture as well as in the editor. As with
  real cameras, the characters are readable at close range or through a narrow lens; a wide camera at
  village distance shows the car, not the text. **Make it drive** in a parked car's panel turns it
  into a moving car on a straight route along the way it faces, keeping its paint, size and plate;
  one Undo parks it again. **Car route** under Draw makes a moving car from a route you draw: set its
  speed, whether the route is a closed loop, its body size, paint, plate background and plate, and
  whether cameras' analytics report it. A selected car shows its route, and the points drag like a
  person's.

<p align="center">
  <img src="docs/images/car-plate.png" alt="The editor with the car selected: its body and plate settings, including the plate text" width="90%">
  <br>
  <img src="docs/images/camera-car.jpg" alt="The village camera's picture: a red car in the foreground with its licence plate" width="70%">
  <br>
  <img src="docs/images/car-route.png" alt="A moving car selected: its route on the ground, speed, body and plate settings" width="90%">
</p>

- **Analytics**: the camera's picture boxes the people, cars and aircraft its analytics reports,
  with their object ids, exactly as the metadata stream sends them; the panel turns analytics and
  the PTZ position in the metadata on and off, and a person's, car's or aircraft's own panel can
  leave it out of every camera's analytics ("Seen by analytics"), so it only appears in the picture.
- **World**: sun, sky colours, fog, terrain size and ground colour, and what the camera pictures show
  of the other cameras: their bodies, and optionally the wire frame of where they look.
- **Worlds**: the header's world list switches worlds; **Manage worlds** creates, trashes and
  restores them. See [Worlds](#worlds).

ONVIF clients' changes (a new resolution, a preset, where a PTZ camera stopped) show up in the editor
too. `npm run dev` in `src/OnvifSim.Web` serves the editor with hot reload against a simulator on
port 18180; `npm run e2e` runs the browser test.

| Endpoint | |
|---|---|
| `GET /api/world`, `PUT /api/world` | the active world as JSON |
| `GET /api/worlds`, `POST /api/worlds`, `POST /api/worlds/{name}/activate`, `POST /api/worlds/{name}/trash`, `POST /api/trash/{name}/restore`, `DELETE /api/trash` | the world library; see [Worlds](#worlds) |
| `PUT`, `DELETE /api/objects/{id}`, `/api/roads/{id}`, `/api/walkers/{id}`, `/api/vehicles/{id}`, `/api/aircraft/{id}`, `/api/cameras/{id}`, `/api/radars/{id}` | add, replace or remove one object, road, walker, moving car, aircraft, camera or radar |
| `PUT /api/terrain`, `PUT /api/environment`, `PUT /api/geo` | the terrain, the sun, sky and fog, or the world's place on the Earth |
| `PUT /api/cameras/{id}/io` | a camera's relay outputs, digital inputs and the wires leaving its relays |
| `PUT /api/cameras/{id}/relays/{token}` `{ "active": true }` | energise or release a relay |
| `PUT`, `DELETE /api/lamps/{id}` | add, replace or remove a lamp of the world |
| `POST /api/cameras/{id}/ptz/move`, `goto`, `stop`, `home` | drive a PTZ head |
| `GET /api/events` | server-sent events: `world` (the active world), `worlds` (the library), `world-switched`, `status` (ONVIF and RTSP ports of cameras and radars, H.264) and `ptz` (head positions) |
| `GET /api/cameras` | camera list |
| `GET /api/cameras/{id}/snapshot.jpg` | one rendered frame |
| `GET /api/cameras/{id}/mjpeg` | live Motion JPEG (open it in a browser) |
| `GET /api/cameras/{id}/analytics` | server-sent events: the people, cars and aircraft the camera's analytics sees, five times a second, each with its `kind`, `objectId` and where it is in the world (`x`, `z`, `heading`) |
| `GET /api/cameras/{id}/pose` | ground truth: where the camera stands (absolute, terrain included) and looks (heading and pitch with the PTZ head, the picture's own axes `forward`, `right`, `up`, field of view from the zoom) |
| `POST /api/cameras/{id}/ptz/aim` | turn a PTZ head until a point of the world (`x`, `y`, `z`, absolute) is in the middle of its picture; answers the pan and tilt, or 409 beyond the head's limits |
| `GET /api/walkers/{id}/pose`, `/api/vehicles/{id}/pose`, `/api/aircraft/{id}/pose` | ground truth: where a walker, a car or an aircraft (3D position, orientation, velocity) is at this moment |
| `POST /api/aircraft/meshes` | meshes of aircraft keyed by the ids sent, for the editor |
| `GET /api/cameras/{id}/recording` | the camera's own recording: whether it records, whether it is online, its retention and the spans it holds |
| `PUT /api/cameras/{id}/recording` | `{"recording": false}` stops the camera's own recording, `true` starts it again |
| `PUT /api/cameras/{id}/network` | `{"online": false}` cuts the camera off the network (it goes on recording), `true` brings it back |

A change the simulator cannot run with (an unknown object type, a frame size that is not a
multiple of 8, two cameras on one port…) is refused with 400 and the reason.

## RTSP

Each stream is an ONVIF profile and an RTSP path. A new camera starts with `Profile_1` (JPEG) at
`/<camera id>` and `Profile_2` (H.264) at `/<camera id>/h264`; the camera panel adds and removes
streams and edits their paths. Paths are unique across the world, so `rtsp://<host>:<port>/<path>`
names exactly one stream, and a stream is served only on its camera's RTSP port (`0` keeps the global
`--rtsp-port`). A camera may bind its ONVIF listener and RTSP port to one address; a specific address
cannot share a port with a wildcard listener. RTP and RTCP stay on the one shared UDP pair.

Every camera streams Motion JPEG (RTP/JPEG, RFC 2435) at `rtsp://<host>:8554/<camera id>`:

```bash
ffplay rtsp://admin:admin@localhost:8554/cam1                       # RTP over UDP
ffplay -rtsp_transport tcp rtsp://admin:admin@localhost:8554/cam2   # RTP interleaved in RTSP/TCP
```

RTP goes over UDP or interleaved in the RTSP connection, whichever the client asks for. Credentials
are the camera's `users` in the active world file (Digest or Basic; the default world has `admin`/`admin`); a
camera with no users accepts anyone. Resolution, frame rate and JPEG quality are per camera
(`video` in the active world file, 640×360 at 10 fps by default).

A virtual radar serves each of its streams on its RTSP port (`rtspPort`; `0` keeps the global
`--rtsp-port`) at its own path; the legacy default stream is `rtsp://<host>:<port>/<radar id>`, and
every stream path is unique across the world together with camera and replay paths. `track1` is the
stream's synthetic top-down video (Motion JPEG or H.264 as the stream says) and `track2` its
metadata (`m=application`, `vnd.onvif.metadata/90000`), in the same stream; credentials are the
radar's `users` (Digest or Basic, open when empty). Streams without an ffmpeg available stay in the
world but are hidden from ONVIF and RTSP, as on cameras, and a radar may configure only H.264
streams (its editor preview then reports that no JPEG stream is available). Players and
ffmpeg-based tools see an ordinary video stream with a data track:

```bash
ffprobe rtsp://localhost:8554/radar1
ffplay rtsp://localhost:8554/radar1
```

For Profile M's `RtspOverHttp` transport the radar also serves its stream through an HTTP tunnel on
its ONVIF port: `GetStreamUri` with `Protocol=RtspOverHttp` returns `http://<host>:<onvif port>/<radar id>`
(or `https://...` when asked over TLS). The tunnel follows ONVIF Streaming / Apple's RTSP over HTTP:
a GET with `Accept: application/x-rtsp-tunnelled` streams the RTSP responses and interleaved RTP as
raw bytes, and POST requests with `Content-Type: application/x-rtsp-tunnelled` carry base64-encoded
RTSP requests (`X-SessionCookie` pairs the two, or the path and client address when it is absent).
The same port accepts TLS (detected from the first byte), so `https://` works without a separate
HTTPS listener; RTSP Digest authentication happens inside the tunnel. By default the TLS certificate
is an ephemeral self-signed one per local address with SANs for `localhost`, the machine name and the
address the client connected to; to use a certificate with your own SANs, pass a PFX with
`--https-certificate <path>` (`ONVIFSIM_HTTPS_CERTIFICATE`) and optionally
`--https-certificate-password <password>` (`ONVIFSIM_HTTPS_CERTIFICATE_PASSWORD`). A POST whose body
arrives only after the client sees the HTTP response is answered `200` once the headers arrive, so
clients that wait for the response before sending RTSP do not deadlock. `RTP/RTSP/HTTP/TCP` and
`RTP/RTSP/HTTPS/TCP` carry the RTP stream interleaved in the RTSP connection
(`Transport: RTP/AVP/TCP`).

ffmpeg-based players need about 20 frames to start (they measure the frame rate first): ~2 s at the
default 10 fps, ~7 s at 3 fps. VLC and GStreamer show the first frame at once.

### Metadata

Every stream of a camera carries a second track, the ONVIF metadata stream (`m=application`,
`vnd.onvif.metadata/90000`, `{stream}/track2`), as cameras with analytics do. Each document is a
`tt:MetadataStream` with a scene frame: every person, moving car and aircraft the camera sees is a
`tt:Object` with an `ObjectId` that stays the same while it stays in view, a `BoundingBox` and
`CenterOfGravity` in ONVIF's normalized frame coordinates (-1..1, y up) and the class `Human`,
`Vehicle`, or `tt:Type` `Aircraft` / `Drone` (with the schema's `ClassCandidate` `Other`) for
aircraft. A document goes out with every look of the analytics (five a second) while something is
in view, one more when the last object leaves, and once a second otherwise. With `ptzStatus` on, a
PTZ camera adds its `tt:PTZStatus`.

The boxes are where the picture draws the objects, and one hidden behind a house, a tree or a hill is
not reported; a figure shorter than 2.5% of the frame is too small to detect. Clients that do not
want the track simply do not set it up; ffmpeg shows it as a data stream (`-map 0:d`).

A radar's metadata stream runs independently of any video subscriber at its own 10 Hz cadence and
never renders video: boxes are measured in the coordinates of the profile stream's frame at the
document's moment, and a document is produced for every world state at its sample moment. Each
`tt:Object` has `ObjectId` (an integer from the world's target registry, unique for the world period
and never reused), `UUID` (the world id, e.g. `walker-1`), `Appearance/Shape/BoundingBox` and
`CenterOfGravity` in normalized frame coordinates of that profile's stream,
`Appearance/Class` (`Human`, `Vehicle`, or `tt:Type` `Aircraft` / `Drone` with the schema's
`ClassCandidate` value `Other` for aircraft), `GeoLocation`, `Behaviour/Speed` and
`Behaviour/Direction`, and the extension `Appearance/Extension/ons:GroundTruth` in `urn:onvifsim`
with `Position`, `Velocity`, `Dimensions` (width, height, depth), `Orientation` (yaw, pitch, roll),
`TrueHeading`, `CourseOverGround` (present only with horizontal motion), `HeightAboveGround` and
`VerticalSpeed`, with their units and reference attributes. Coordinates are world metres — X east, Y
up, Z south — with `Position` at the centre of the object's base; an aircraft's Y is its absolute
altitude and its `Velocity` is a full 3D vector. `Direction/@yaw` is the direction of the velocity
vector in the device frame: 0° is to the right (east), 90° forward (north), normalized to [−180°,
180°]; aircraft also carry `Direction/@pitch`, positive while climbing, and omit `yaw` when the
horizontal component is near zero. `Direction` is absent while the object stands still.
`TrueHeading` and `CourseOverGround` are true azimuths from true north; body orientation and
direction of travel can differ (a quadcopter flying sideways). An object removed from the world is
reported once in `tt:ObjectTree/tt:Delete` with its `ObjectId` and `UUID`; an `ObjectId` is never
reused within the world period, while a new world period (world switch, whole-file replacement or
process restart) resets the registry. A subscriber that has not read a document when the next tick
replaces it still receives the earlier document's deletions in the newer one, so a deletion is
never lost. A document goes out on every tick while there is something to report or to delete, and
once a second as a heartbeat when the frame is empty.
`SetSynchronizationPoint` makes the next tick send the full document to the metadata subscribers of
that profile. Targets come from the world model, not from any camera's view or from the picture:
all people, cars, aircraft and drones are always included; static objects and parked cars are not.
The vendor type `ons:GroundTruth` and its sample frame are served by `GetSupportedMetadata`.

When the metadata configuration has `Events` enabled, a radar's metadata track also carries
`tt:Event` documents, each a `wsnt:NotificationMessage` for `tns1:Media/ProfileChanged` or
`tns1:Media/ConfigurationChanged`; `Events` absent sends none, `Events` without a filter sends all
topics, and `Events` with a `TopicExpression` filter sends only matching topics. Every
`TopicExpression` in the filter is kept, its namespace prefixes are resolved where the client
declared them (ONVIF topics are stored as `tns1`), and an unsupported dialect is refused. They are
sent even while the analytics flag is off.

### H.264

When an ffmpeg with libx264 is on `PATH` (or named with `--ffmpeg <path>`, `ONVIFSIM_FFMPEG`), every
H.264 stream is served (RTP, RFC 6184) at its path, by default
`rtsp://<host>:8554/<camera id>/h264`, with settings of its own (`h264` in the stream, 640×360, 10 fps,
1024 kbit/s, a key frame every 10 frames by default). One ffmpeg process per stream runs while someone
watches; a new viewer starts at the next key frame. Without ffmpeg (or with `--ffmpeg none`) H.264
streams stay in the world but are hidden from ONVIF profiles and RTSP: cameras and radars stream
their JPEG streams only. Radars configure H.264 streams the same way as cameras, through their
stream list in the editor or Media2 `SetVideoEncoderConfiguration`.

```bash
ffplay -rtsp_transport tcp rtsp://admin:admin@localhost:8554/cam1/h264
```

### Replay

`rtsp://<host>:8554/<camera id>/replay` is the camera's own recording (Profile G, see below), as
`GetReplayUri` hands it out: ONVIF replay (ONVIF Streaming Specification, 6), `Require: onvif-replay`,
`Range: clock=<start>-<end>` and `Rate-Control: no` for as fast as the client takes it. The first frame
is the key frame at or before the start asked for, as on a real card: the recording keys every GOV
length frames from where it began, so a start between two key frames gets up to a GOP of footage from
before it, and only the replay header says how much. RTP time runs with recording time and jumps across a
hole in the recording, with a new key frame after it; every packet carries the replay header extension
(0xABAC: the frame's NTP time and the C, E, D and T flags). When the range or the recording ends, the
server closes the connection. H.264 when ffmpeg is there, JPEG otherwise.

## ONVIF

Every camera is a device of its own, on its own port: `http://<host>:8001/onvif/device_service` for
the first camera, 8002 for the second and so on (`onvifPort` in the active world file pins one). Each answers
WS-Discovery, so ONVIF Device Manager, an NVR or `OnvifLib.Probe --discovery` lists them all.

- **Device**: device information, clock, `GetServices`/`GetCapabilities`, scopes, users, a read-only
  view of the network settings.
- **Media** (ver10) and **Media2** (ver20): every stream is a profile (`Profile_1`, `Profile_2`, …),
  with its own encoder token (`VideoEncoder_N`), RTSP path and encoder settings, and the camera's
  snapshot URI. `SetVideoEncoderConfiguration` changes resolution, frame rate, JPEG quality, H.264
  bitrate and GOV length within the offered options and is saved to that stream in the active world
  file. Streams are managed in the editor: ONVIF `CreateProfile` and `DeleteProfile` remain
  unsupported, and a deleted stream's token answers `NoProfile`. Without ffmpeg, H.264 streams are
  left out of the profiles. All profiles share the metadata configuration `Metadata_1`
  (`SetMetadataConfiguration` turns analytics and the PTZ status on and off, saved as `metadata` in the
  active world file) and the analytics configuration `VideoAnalytics_1`.
- A camera's `bindAddress`, `rtspPort` and `streams` in the active world file hold its listener address,
  its own RTSP port and its streams; `streams` absent means the legacy `Profile_1`/`Profile_2` pair.
  Each stream has a token, a name, a codec, an RTSP path and its codec's settings.
- **PTZ** (ver20, PTZ cameras only): AbsoluteMove, RelativeMove, ContinuousMove, Stop and
  GetStatus in the generic spaces, presets and a home position. The head moves at the camera's top
  speeds (`ptz` in the active world file), the stream shows it turning, and where it stops, its presets and
  its home are saved to the active world file.
- **Imaging** (ver20): brightness, contrast and colour saturation, applied to the picture and saved.
- **DeviceIO**: `GetRelayOutputs`, `SetRelayOutputState` and `SetRelayOutputSettings` on the Device
  service, with their counts in `DeviceCapabilities.IO`, and `GetDigitalInputs`,
  `GetDigitalInputConfigurationOptions`, `SetDigitalInputConfigurations` and `GetRelayOutputOptions`
  on the DeviceIO service. ONVIF's `RelayOutput` carries settings only, so `GetRelayOutputs` adds the
  live states in the type's extension point: `ons:LogicalState` (the coil, `active`/`inactive`) and
  `ons:PhysicalState` (the contact, `closed`/`open`), in the namespace `urn:onvifsim`.
  `GetRelayOutputOptions` answers its delays as the schema's `tt:FloatList` — seconds, not durations.
  A digital input's `LogicalState` follows the idle state it is configured with: `true` means the
  circuit is not in that idle condition, so the value flips when `IdleState` is changed.
- **Geolocation**: `GetGeoLocation` answers a camera's position and orientation from the world's
  geographic anchor; `SetGeoLocation` moves a fixed camera in the world (the orientation in the
  request is ignored — the mount sets where it looks), and a camera mounted on a moving car or
  aircraft answers with its host's position and orientation (full yaw/pitch/roll on an aircraft) at
  that moment, but cannot be moved.
- **Events** (ver10): pull point subscriptions (`CreatePullPointSubscription`, `PullMessages`,
  `SetSynchronizationPoint`, `Renew`, `Unsubscribe`, topic filters in the ConcreteSet dialect). A
  camera raises motion on `tns1:VideoSource/MotionAlarm` and `tns1:RuleEngine/CellMotionDetector/Motion`
  as soon as its analytics sees someone or a car, and clears it a second after the last object is
  gone; a new subscription first gets the current state. Its relays and wired inputs arrive as
  `Initialized` on `tns1:Device/Trigger/Relay` and `tns1:Device/Trigger/DigitalInput`, and a contact,
  an input or a relay's idle state that moves arrives as `Changed`, with `LogicalState` and
  `PhysicalState` on the relay topic. `GetEventProperties` describes all of them. A subscription
  lives for the time it asked for (a minute by default), renewed by `Renew` and by every pull; a
  camera keeps at most 10.

- **Recording, Search, Replay** (Profile G): the camera's own recording, as on a camera with an SD
  card. Every camera records from the moment it is in the world, with one recording (`Recording_1`,
  one video track) and one job (`RecordingJob_1`); `SetRecordingJobMode` Idle and Active stop and
  start it, and its `MaximumRetentionTime` (`recordingRetentionHours` in the active world file, 1 hour
  by default) is how far back the card reaches before it records over the oldest footage.
  `FindRecordings` (with the usual `TrackType`/`DataFrom`/`DataTo` filter) returns everything at
  once, `GetRecordingInformation`, `GetRecordingSummary` and `GetReplayUri` the rest; recordings and
  tracks cannot be created or deleted. No frame is stored: the world is a function of time, so replay
  draws the past again, PTZ heads where they pointed then. When the camera recorded is kept in
  `recordings.json` beside the worlds directory; while the simulator is not running the cameras do not
  record. Edits to the world are not historised: a replay shows the past in today's world.
  `PUT /api/cameras/{id}/network` cuts a camera off (its ONVIF port drops requests, its streams stop,
  discovery leaves it out) while it goes on recording: the case a VMS recovers footage for.

- **Authentication** as on real cameras: WS-Security UsernameToken or HTTP Digest/Basic with the
  camera's `users`; `GetSystemDateAndTime`, `GetCapabilities`, `GetServices` and `GetHostname` answer
  without credentials.

**Virtual radar.** A radar is a device kind of its own on its own ONVIF port, allocated after the
cameras: `--onvif-base-port` + camera count + radar index (`onvifPort` in the active world file
pins one); `bindAddress` and `rtspPort` work as on a camera. WS-Discovery answers Probes asking for
`tds:Device` or `dn:NetworkVideoTransmitter` and advertises `Types` `dn:NetworkVideoTransmitter
tds:Device`, so clients that probe only for NetworkVideoTransmitter find it; its scopes are
`type/analytics`, hardware, name and location, plus `Profile/M` when it has at least one user
(location and any added scopes are configurable over ONVIF) — it is an analytics/Profile M device,
not a camera, so it advertises neither `Network_Video_Transmitter` nor camera scopes. It serves:

- **Device**: `GetDeviceInformation` (model "Simulated virtual radar", hardware `OnvifSim-Radar`),
  `GetSystemDateAndTime`, `GetServices` (Device, Media2 and Analytics only), `GetServiceCapabilities`,
  `GetCapabilities` (Device only), scopes, hostname, users, read-only network/DNS/NTP and storage
  answers. It has no PTZ, Imaging, DeviceIO or Profile G services.
- **Media2**: one fixed profile `Profile_1` **Radar View** with `VideoSource_1`,
  `VideoSourceConfig_1`, `VideoEncoder_1` (JPEG 1280×720, 10 fps), `Metadata_1` (analytics on, no
  PTZ status) and `VideoAnalytics_1`. `GetProfiles`/`GetProfile`, `GetVideoSources`,
  `GetVideoSourceConfigurations`, `GetVideoEncoderConfigurations`/`Options`,
  `GetMetadataConfigurations`/`Options`/`Set`, `GetAnalyticsConfigurations`, `GetStreamUri`,
  `GetSnapshotUri` and `SetSynchronizationPoint` are served. The profile's configuration set may be
  changed with `AddConfiguration`/`RemoveConfiguration` and gates the stream: no `VideoEncoder`
  removes the video track, no `Metadata` removes the metadata track, and no `Analytics` stops
  ground-truth documents. `SetMetadataConfiguration` stores the name, the analytics flag and the
  `Events` presence/topic filter (PTZ status is refused); the options/get operations filter by the
  profile's configuration set.
- **Analytics** (ver20): `GetServiceCapabilities` (`SupportedMetadata`) and `GetSupportedMetadata`
  for the vendor type `ons:GroundTruth` in `urn:onvifsim` — one `MetadataInfo` with a deterministic
  `SampleFrame` (one `Human`, one `Vehicle`) built by the same writer as the stream; an unknown type
  gets an empty list.
- **Authentication** as on a camera: the radar's `users`, WS-Security UsernameToken and HTTP
  Digest/Basic on ONVIF, Digest/Basic on RTSP. With no users the radar is open and does not
  advertise `Profile/M` — a simulator relaxation, not a Profile M configuration (Profile M requires
  HTTP Digest and RTSP Digest).
- **Profile M**: with at least one user the radar advertises the
  `onvif://www.onvif.org/Profile/M` scope (an open radar with no users does not; `Profile/M` is
  reserved and cannot be added as a configurable scope). Its Device service adds
  `GetDiscoveryMode`/`SetDiscoveryMode`, `SetScopes`/`AddScopes`/`RemoveScopes` (fixed scopes stay,
  configurable ones are saved in the world file) and `SystemReboot` (a controlled restart: RTSP
  sessions and active HTTP tunnels close, the radar session's `ObjectId`s reset, pull points are
  dropped, the ONVIF listener is recreated and WS-Discovery sees Bye and Hello; the settings come
  back from the world model). Media2 accepts `AddConfiguration`/`RemoveConfiguration` for
  VideoSource, VideoEncoder, Analytics and Metadata configurations of the Radar View profile
  (tokens are checked per type) and `SetMetadataConfiguration` saves the name, analytics flag and
  `Events` presence/topic filter; the profile's configuration set gates the RTSP tracks and
  ground-truth documents. The Analytics service manages the single non-fixed `ons:GroundTruth`
  module (`GetSupportedAnalyticsModules`, `GetAnalyticsModules`, `CreateAnalyticsModules`,
  `ModifyAnalyticsModules`, `DeleteAnalyticsModules`, `GetAnalyticsModuleOptions`). The Event
  service offers pull points and raises `tns1:Media/ProfileChanged` and
  `tns1:Media/ConfigurationChanged`; when `Events` is present in `Metadata_1` the same events are
  sent in the metadata stream (all events without a filter, only matching topics with a
  `TopicExpression`). Streaming supports RTP/UDP, RTP/RTSP/TCP and, through the HTTP tunnel on the
  ONVIF port, RTP/RTSP/HTTP/TCP and RTP/RTSP/HTTPS/TCP (`GetNetworkProtocols` reports HTTPS
  there).

XAddrs and stream URIs use the address the client connected to. WS-Discovery advertises the address
of the route towards the client, or `--advertise-host` (`ONVIFSIM_ADVERTISE_HOST`) when that is not
reachable from outside, e.g. in a container.

**Mounts.** `heading`, `pitch` and `roll` place a camera any way up; a PTZ head turns with its mount
(pan about the mount's up axis, tilt about its right axis), so a camera hung upside down or on its
side behaves as one does. `video.rotate` turns the picture (reported as the video source's
`Rotate`), and `ptz.panReverse` / `ptz.tiltReverse` make ONVIF count an axis the other way round
(`PTControlDirection` `Reverse`), as installers set cameras that hang upside down. ONVIF cannot
change either; they are the installer's, in the active world file.

The **degree grid** (`angleGrid` in the active world file, a checkbox in the editor) draws pan/tilt lines over
a camera's picture, relative to the mount (pan 0, tilt 0 is where the camera points at rest), with
labels every 15° that get finer as the camera zooms in. The default world turns it on for the PTZ
camera.

## Ports

| Port | |
|---|---|
| 18180/tcp | editor and API (`--port`, `ONVIFSIM_PORT`) |
| 8001…/tcp | ONVIF, one port per camera, then one per radar after the cameras (`--onvif-base-port`, `ONVIFSIM_ONVIF_BASE_PORT`) |
| 8554/tcp | RTSP for cameras and radars that keep the global port (`--rtsp-port`, `ONVIFSIM_RTSP_PORT`) |
| camera/radar `rtspPort` | a device's own RTSP port, when the inspector sets one |
| 6970-6971/udp | RTP and RTCP of every UDP session (`--rtp-port`, `ONVIFSIM_RTP_PORT`) |
| 3702/udp | WS-Discovery (`--discovery-port`, `ONVIFSIM_DISCOVERY_PORT`; 0 turns it off) |

`--bench` prints render and JPEG timings per camera and resolution, and what drawing the other
cameras and their fields of view adds.

A camera's or radar's `bindAddress` moves its ONVIF listener and RTSP port to that interface;
WS-Discovery then advertises the same address, IPv6 in brackets. A specific address needs an explicit
`rtspPort`, and it cannot share a port with a wildcard listener (ONVIF and RTSP endpoints of cameras
and radars together may not overlap).

Auto-assigned ONVIF ports are positional: a radar takes the port after the last camera, the next
radar the port after that, and deleting or reordering a device shifts the auto ports that follow.
An explicit `onvifPort` stays put. The editor always shows the port actually occupied, not just the
requested one.

## How it works

One .NET 10 process, no native dependencies: the world is rendered by a built-in CPU rasterizer
(a 640×360 frame takes about 5 ms), encoded to JPEG in-process, and a camera only renders while
someone is watching it, and then only when its picture changes: a still camera with nobody walking
in view sends the same frame again. H.264 is the one optional extra: raw frames piped through an ffmpeg process.
Licence plates are geometry too: the characters come from a 5×7 bitmap font and become small flat
quads on the plate, which is why the CPU renderer and the browser editor show the same text without
textures.

The world library lives in `WorldStore`. It keeps `worlds/`, the active marker and the trash, and
switches all go through it. A switch fires `Switched` before `Changed`: the services that must not
carry state from one scene into another (PTZ head motion, the cameras' offline flags, the recording
log when the user chose to clear it) reset first, then the scene is rebuilt and the ONVIF listeners
follow the new cameras. The editor receives `world-switched` before the new `world`, so its undo
history and pending edits cannot leak into the scene that has just opened.

The RTSP server and the RTP payload formats (JPEG, H.264, ONVIF metadata) are a library of their
own, [src/OnvifSim.Rtsp](src/OnvifSim.Rtsp), which knows nothing of the simulator: the cameras reach
it through one interface. `RtspHost` keeps one listener per (address, port) a camera asks for, all
sharing the one RTP/RTCP pair; `RtspEndpoints` tells the streams and the editor which port each camera
is on.

ONVIF requests and responses are (de)serialized with types generated from the official ONVIF WSDL
([onvif/specs](https://github.com/onvif/specs)); `src/OnvifSim.Server/Onvif/Wsdl/generate.sh`
regenerates them.

## License

MIT
