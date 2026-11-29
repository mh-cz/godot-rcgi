# GI addon: Radiance Cascades

Real-time global illumination for Redot / Godot 4 (C#, Forward+ or Mobile renderer).

## Layout

| Folder    | Contents |
|-----------|----------|
| `core/`   | `GiScene` (collects geometry, lights and materials; holds the runtime settings), BVH and triangle tracing (`BoxBvh`, `MeshBlas`, `gi_geometry.comp`), the GI material shader (`gi_surface.*`), `GiMeshDebug`, `EditorDocs` (inspector tooltips), `GiPaths` |
| `rc/`     | Radiance Cascades: `RcManager`, `RcVolume`, compute shaders, `rc_sample.gdshaderinc` |
| `editor/` | Editor plugin: `RcVolume` outline gizmo with resize handles |

## Setup

1. Copy `addons/gi` into the project and build the C# solution.
2. Enable **GI (Radiance Cascades)** in Project Settings > Plugins (only needed for the editor gizmo).
3. In the scene:
   - a `GiScene` node (script `core/GiScene.cs`), **before** the RcManager in the tree. Point `LevelPath` at the
     level root, `SunPath` at the DirectionalLight3D, `WorldEnvironmentPath` at the WorldEnvironment;
   - an `RcManager` node (`rc/RcManager.cs`) with `RcVolume` children covering the playable space.
4. Level meshes need `StandardMaterial3D` / `ORMMaterial3D`; GiScene swaps them for the GI material at start.
   Meshes outside `LevelPath` take part if they (or an ancestor) are in the `gi` group.

Runtime settings are on `GiScene` (inspector tooltips explain each); `RcManager` keeps only the probe layout,
which is fixed when the scene starts.

## Moving the addon

Shaders are loaded from `GiPaths.Root` (`res://addons/gi`) and the material shaders `#include` that path
literally. To put the addon elsewhere, change `GiPaths.Root` and the `#include` lines in
`core/gi_surface.gdshader` and `core/gi_surface.gdshaderinc`.
