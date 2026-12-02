# Radiance Cascades GI (rcgi)

Real-time global illumination for Redot / Godot 4 (C#, Forward+ renderer only).

## Layout

| Folder    | Contents |
|-----------|----------|
| `core/`   | `RCGI` (the one node: collects geometry, lights and materials, holds the settings, manages Godot's shadows - `RCGI.Shadows.cs`; its RCGIVolumes are its children), BVH and triangle tracing (`RCGIBoxBvh`, `RCGIMeshBlas`, `rcgi_geometry.comp`), the GI material shader (`rcgi_surface.*`), `RCGIMeshDebug`, `RCGIEditorDocs` (inspector tooltips), `RCGIPaths` |
| `rc/`     | Radiance Cascades: `RCGIManager`, `RCGIVolume`, compute shaders, `rc_sample.gdshaderinc` |
| `editor/` | Editor plugin: `RCGIVolume` outline gizmo with resize handles |

## Setup

1. Copy `addons/rcgi` into the project, build the C# solution, and enable **Radiance Cascades GI** in
   Project Settings > Plugins. Required: besides the volume gizmos, the plugin puts the GI's compute
   shader sources (`*.comp`) into exports - without it an exported game runs with no GI.
2. Add a **RCGI** node (Add Node > RCGI) next to your level. That's all that's required:
   - the level is RCGI's parent (everything next to and below it), the sun is the first
     DirectionalLight3D, the sky comes from the first WorldEnvironment (override them under *Scene*);
   - with no RCGIVolume in the scene, one volume covers the whole level automatically;
   - Radiance Cascades starts by itself (no manager node, no node order to keep).
3. Pick a **Quality** (Low / Medium / High / Ultra). The other settings are grouped by topic - *Look*,
   *Skeleton meshes*, *Dynamic* (moving lights and objects), *Shadows*, *Performance* (every budget),
   *Advanced* (probe layout, settling, leak prevention), *Debug* - and the inspector tooltips explain each.
   *Shadows* tunes Godot's own shadows (atlas, filtering, per-lamp overrides, how many lamps cast them);
   the GI doesn't use them.
4. Optional, for denser probes where it matters: press **Generate GI volumes** on RCGI. It creates one
   RCGIVolume per room (each child of the level with geometry) as children of the RCGI node, sized to the
   room and spaced for the Quality's probe budget, with smaller rooms (corridors) winning at doorways. Edit or
   add volumes freely; Ctrl+Z undoes the generation.

Editing volumes in the 3D view (plugin enabled):
- click a volume's box to select it; the **RCGI Volumes** toggle in the 3D toolbar hides all volumes
  (outlines, probe dots, clicks) except the selected one - select others in the scene tree;
- a selected volume shows tinted faces and six dots: drag a dot to move that face, the opposite face
  stays; hold **Ctrl** to snap the face to 0.25 m. Ctrl+Z undoes.
- **Show Probes** on a volume draws a dot at every level-0 probe position (its probe density); very
  large volumes show every n-th probe.

GI in the editor: the **RCGI preview** toggle in the 3D toolbar runs the GI in the editor viewport, live -
move lights, boxes or doors and the light follows; changing volumes or probe-layout settings rebuilds it
after you stop editing (~0.5 s). Nothing is written into the scene (the GI materials are set on the
renderer only). While it's on, the editor redraws continuously. It runs in a hidden copy of RCGI
that is stopped before every C# rebuild.

Building the level:
- Meshes need `StandardMaterial3D` / `ORMMaterial3D`; RCGI swaps them for the GI material at start.
  `BoxMesh` instances are traced as exact boxes (cheapest), any other mesh as triangles.
- Groups: `rcgi` traces a subtree outside the level, `rcgi_ignore` leaves one out (view models, HUD props),
  `rcgi_dynamic` on a light marks it as moving (flashlights).
- Omni / spot lights take part unless their bake mode is Disabled; glowing (emissive) materials light
  the level too.
- Ground meshes: put them in the `rcgi_terrain` group (or set bool metadata `rcgi_terrain`) and they are
  traced as a heightfield instead of triangles: a fraction of the memory, faster rays, and probe
  placement knows where the ground is. Static, height-map-shaped ground (overhangs are flattened); float
  metadata `rcgi_terrain_cell` sets the grid spacing (default: the mesh's own vertex spacing).
- Transparent materials (glass, foliage cards) let light through instead of blocking it. Alpha blend
  tints it by the material colour, more the more opaque it is (red glass at alpha 0.6 passes red and
  41% of green / blue); alpha scissor / hash lets untinted light through the cut-out part (from the
  texture's average alpha). Once per object crossed. They don't count as walls for leak prevention or
  probe placement. Transparent surfaces on skeleton meshes (hair cards) are lit but not traced.
- Skeleton meshes receive GI; `SkeletonMeshesAffectGi` decides whether they also block and
  bounce it (off = no flicker around them, capsule contact shadows instead).

Choosing the setup (RCGI's **Volumes** group; the inspector only shows what applies):
- **Volume Setup = Room Volumes** (default): placed RCGIVolume nodes (**Generate GI volumes** makes one
  per room). With none placed there is no GI unless **Level Volume** is on. Indoor levels.
- **Volume Setup = Camera Volume**: nested volumes follow the camera (**Camera Volume Levels**, each
  twice the size and spacing of the one inside), scrolling in place; placed RCGIVolumes still add detail
  where they exist. Open areas and big worlds.
- With either: **Load Distance** streams the placed volumes, **Level Volume** adds a coarse always-loaded
  volume under everything. **Terrain Meshes** (own group) works with any setup; **Use Disk Cache** is in
  Advanced > Performance.

**Load Distance** (metres): Only volumes that close to the camera are built
and use GPU memory. When the camera brings new volumes into range (or leaves old ones behind), the GI
for the new set is built in the background while the current one keeps lighting, then takes over (a
fraction of a second for a few rooms). Volumes unload a bit farther out than they load. Mark a coarse
volume over the whole map **Always Loaded** so that areas without a loaded fine volume still get GI.
0 (default) keeps every volume loaded.

Open areas: tick **Follow Camera** on a volume and it moves with the camera (a clipmap), so cost and
memory stay fixed however big the world is. When the camera is **Follow Step** from its centre (default a
quarter of its size) it re-centres, built in the background like the streaming above. Use a coarse
probe spacing and a low priority; placed room volumes still win where they exist.

Very large worlds (kilometres): float precision drops far from the origin. Move the whole world back
toward the origin now and then (every node, volumes and camera included) and call
`RCGI.ShiftOrigin(offset)` with the same offset: the GI keeps showing its lighting on the moved
world and rebuilds at the new coordinates in the background.

Load-time results (mesh BVHs, probe placement) are cached in `user://rcgi_cache` (**Use Disk Cache** on
RCGI): an unchanged level starts much faster, and streaming rebuilds reuse placements of volumes
seen before. Entries are keyed by everything they depend on, so edits simply miss; delete the folder to
clear it.

Scripts reach the Radiance Cascades manager (stats, debug toggles) through `RCGI.Rc`; with Load
Distance set it is replaced when the loaded volumes change, so read it each time rather than keeping it. Scenes made
before this version, with an `RCGIManager` node, keep working.

## Moving the addon

Shaders are loaded from `RCGIPaths.Root` (`res://addons/rcgi`) and the material shaders `#include` that path
literally. To put the addon elsewhere, change `RCGIPaths.Root` and the `#include` lines in
`core/rcgi_surface.gdshader` and `core/rcgi_surface.gdshaderinc`.
