# Radiance Cascades GI (rcgi)

Real-time global illumination for Redot / Godot 4 (C#, Forward+ or Mobile renderer).

## Layout

| Folder    | Contents |
|-----------|----------|
| `core/`   | `GiScene` (collects geometry, lights and materials; holds the runtime settings), BVH and triangle tracing (`BoxBvh`, `MeshBlas`, `rcgi_geometry.comp`), the GI material shader (`rcgi_surface.*`), `GiMeshDebug`, `EditorDocs` (inspector tooltips), `GiPaths` |
| `rc/`     | Radiance Cascades: `RcManager`, `RcVolume`, compute shaders, `rc_sample.gdshaderinc` |
| `editor/` | Editor plugin: `RcVolume` outline gizmo with resize handles |

## Setup

1. Copy `addons/gi` into the project, build the C# solution, and enable **Radiance Cascades GI** in
   Project Settings > Plugins (for the volume gizmos).
2. Add a **GiScene** node (Add Node > GiScene) next to your level. That's all that's required:
   - the level is GiScene's parent (everything next to and below it), the sun is the first
     DirectionalLight3D, the sky comes from the first WorldEnvironment (override them under *Scene*);
   - with no RcVolume in the scene, one volume covers the whole level automatically;
   - Radiance Cascades starts by itself (no manager node, no node order to keep).
3. Pick a **Quality** (Low / Medium / High / Ultra). Everything else is under *Advanced*; the inspector
   tooltips explain each setting.
4. Optional, for denser probes where it matters: press **Generate GI volumes** on GiScene. It creates one
   RcVolume per room (each child of the level with geometry) under a `GIVolumes` node, sized to the room
   and spaced for the Quality's probe budget, with smaller rooms (corridors) winning at doorways. Edit or
   add volumes freely; Ctrl+Z undoes the generation.

Building the level:
- Meshes need `StandardMaterial3D` / `ORMMaterial3D`; GiScene swaps them for the GI material at start.
  `BoxMesh` instances are traced as exact boxes (cheapest), any other mesh as triangles.
- Groups: `rcgi` traces a subtree outside the level, `rcgi_ignore` leaves one out (view models, HUD props),
  `rcgi_dynamic` on a light marks it as moving (flashlights).
- Omni / spot lights take part unless their bake mode is Disabled; glowing (emissive) materials light
  the level too.
- Characters (skinned meshes) receive GI; `CharactersAffectGi` decides whether they also block and
  bounce it (off = no flicker around them, capsule contact shadows instead).

Scripts reach the Radiance Cascades manager (stats, debug toggles) through `GiScene.Rc`. Scenes made
before this version, with an `RcManager` node, keep working.

## Moving the addon

Shaders are loaded from `GiPaths.Root` (`res://addons/gi`) and the material shaders `#include` that path
literally. To put the addon elsewhere, change `GiPaths.Root` and the `#include` lines in
`core/rcgi_surface.gdshader` and `core/rcgi_surface.gdshaderinc`.
