# Changelog

All changes to the RCGI addon, newest first.

## 2026-12-29

- **Fixed: big frame rate drops when many small physics objects move** (a heap of cans and boxes that you kick). RCGI calculated the light around each one anew while it moved, and again when it stopped.
- **New setting Loose Object Size** (1.3 m): physics objects (meshes under a `RigidBody3D`) up to this size do not block or bounce light in the GI any more, also when they lie still. They still get light, cast lamp shadows, and reflections and sound see them. Glowing objects and objects in the group `rcgi_moving_gi` stay in the GI. 0 = as before.

## 2026-12-28

- **Fixed: an error when a volume loads while the game runs** (`IndexOutOfRangeException` in `RCGIManager.EnqueueVisibility`). It came only with some volume sizes, and the GI of that frame was not updated.
- **New: two levels at the same time.** Put the next level into your main scene while the last one is still there. One RCGI lights both, and the light does not go out when the first level leaves. The settings are those of the level that came first. All loaded levels together can have 16 volumes.
- **New: `RCGIRooms.Leaves(level)`** for big levels. Call it once, then free the nodes of the level a few at a time. RCGI lets go of the whole level at once, so freeing the nodes costs it nothing more.
- **New: RCGIRooms works with a main scene that stays.** Put your levels directly under its top node. Before, RCGI only noticed levels directly under the root of the scene tree. The other things you keep in the main scene, like the player, are part of the GI too, and their lamps light it. Add every level you put there to **Rooms**, also the ones with RCGI off.
- **Changed: Volume Setup is now a checkbox, Camera Volume.** The old list looked as if you had to choose between the camera volume and your own volumes. They always worked together. Your scenes keep their setting.
- **New setting Camera Volume Priority**: which volume is used where the camera volume and your own volumes overlap. -100 = your volumes (default, as before). Higher than the priority of your volume = the camera volume.
- **Moved: the Generate GI volumes button is now in the toolbar of the 3D view**, and its new name is **Generate RCGI volumes**. It also works in a level without an RCGI node.
- **Renamed: the RCGI Volumes button in the same toolbar is now Show RCGI Volumes.**
- **New: RCGI looks for a node with the name `RCGIVolumes` in your level.** Keep your volumes there. An empty one gives a warning. With RCGIRooms, RCGI uses only the volumes of the level that is open.
- **New: levels can load without a long freeze.** RCGI did all its work for a new level in one go. Set **Load Budget** (Performance) to spread it over many frames: it is the time in milliseconds RCGI may use per frame. There is no GI until it is done (`RCGI.LoadingScene` is null again), so keep a loading screen up and pause your game yourself. 0 = everything at once, as before (default).
- **New setting Add Budget**: the same for meshes you add while the game runs. 0 = no limit (default).
- **Adding meshes while the game runs is faster.** Only the new triangles and textures go to the graphics card. Before, RCGI sent all of them again.
- **New: RCGIRooms, one RCGI for a game with many levels.** It is an autoload with a list of your levels. For each level you switch RCGI on or off and choose the settings that are different there. The editor preview uses the same settings. You do not have to use it: an RCGI node in your level works as before.
- **Only one RCGI runs at a time.** A second one stays off and prints a warning.
- **Fixed: objects that never quite come to rest kept the GI busy.** A physics body can tremble by a tiny amount for as long as the game runs. RCGI took that for level geometry that moves, and placed the probes around it anew several times per second. Now it follows an object only after some part of it has moved 1 mm. Slow movement is still followed, in steps of 1 mm.
- **Much less memory traffic when probes are placed again.** RCGI copied the triangles of the whole level each time (more than 100 MB in a big level), and the garbage collector stopped the game for it. Now it keeps one copy until a mesh is added or removed.
- **Smoother frames in levels with many materials.** RCGI looked for edited materials all at once every 15 frames, a hitch of a few milliseconds. Now it checks a few materials each frame. Edits show up as fast as before.

## 2026-12-27

- **Fixed: big frame rate drops while a door moves.** RCGI leaves very fast objects out of the GI. It measured the speed over too short a time, so a normal door could look too fast. It went out of the GI and back in again and again, and every time the light around it was calculated anew. Now the speed is measured over 0.1 seconds.
- **New settings Moving Object Ray Budget and Moving Object Merge Budget**: how much work the light around moving objects (doors, lifts) can take. The light near the camera follows first, the rest a little later. When the object stops, everything is updated at once. Higher = the light far away follows sooner, but the frame rate drops more.
- **Raytraced audio is cheaper while something moves**: sounds follow a moving door 10 times per second.
- **Fixed**: errors in the editor (`NullReferenceException` in `RCGIManager._Process`) when an `RCGIManager` node was saved in a scene.

## 2026-12-26

- **Sky pictures light the level with their own colours.** With a sky picture (`PanoramaSkyMaterial`), RCGI used a fixed blue sky for the light, whatever the picture showed. Now it reads the picture, and each side of the sky gives its own light. It follows the rotation and the brightness of the sky. If your level has a sun (`DirectionalLight3D`), the sun in the picture is left out, so it does not count twice. Levels with a sky picture will look a little different. Physical and shader skies still use the fixed sky.
- **New setting Color Bleed**: how much of their colour surfaces and the sky pass on with the light. Lower it if shadows look too coloured. 1 = all of it (the look before this setting), 0 = grey light, equally bright. The default is 0.5, so shadows are now less coloured than before. Lamps, the sun and glowing things keep their colours.
- **New setting Bounce Intensity**: how strong the light is that the sun and lamps bounce off surfaces. 1 = no change (default), 0 = none, 2 = twice as strong. Light straight from the sky and from glowing things stays the same. **Energy** still changes all of it together, and **Bounce Energy** only the bounces after the first.

## 2026-12-25

- **Faster in levels with lots of vegetation.** RCGI checked every MultiMesh and particle node each frame to see if it was still there. With tens of thousands of them that took milliseconds per frame. Now it checks every 600 frames.
- **Fixed**: the error "Unicode parsing error: Invalid unicode codepoint (b2)" at start and when the GI was switched on. It was only a character in a shader comment; the GI itself was fine.

## 2026-12-24

- README and the addon README: the `rcgi_two_sided` metadata, for open meshes like leaf-card trees: probe placement never takes the space inside them for solid.
- **MultiMesh and GPU particles get the GI.** MultiMeshInstance3D and GPUParticles3D nodes (vegetation, scattered props, particles) are now lit by the GI. They don't block or bounce its light and don't change where probes go. Before, they got no GI at all. Particles with more than one material stay unlit (a warning says which).
- **Fixed: light leaking into rooms cut out of a mesh.** When a mesh had more than one surface (say a block of earth with a tunnel cut through it, and the tunnel walls in a different material), the probe placement took the room inside for solid and turned off every probe in it. The room then got the light of the probes outside, as flat bright patches. Rooms like that now get their own probes. The probe layout is placed again once (the old cached one is not used).

## 2026-12-23

- **New setting Gamma** (next to Energy): a curve on how bright the GI is on surfaces. Above 1 lifts dark GI (dim rooms, corners) more than bright, below 1 makes it darker. The colour stays. 1 = no change (default). The GI is usually far below 1 indoors, so small steps (1.1 to 1.4) already make a big difference.
- **CSG gets the GI.** New setting **Bake Csg** (on by default): RCGI turns every CSG tree into a mesh with collision when the game starts. Before, CSG was not in the GI at all.
- New setting **Csg Albedo**: the colour of CSG without a material (grey).
- README: CSG.
- **Faster probe placement**: about 6 times faster on the first load, 8 times on later loads. Probes deep inside walls and floors are turned off at once, and the others stop at the first free spot.
- **Fixed**: the GI sometimes skipped a frame with an error (`IndexOutOfRangeException` in `MeshTransform`) while meshes were still being added after the level loaded.
- **Fixed: light leaking through thin roofs.** The coarse probes that bring in light from far away could sit above a roof and shine through it, so rooms under thin roofs came out too bright. A fine volume (0.5 m) lit a warehouse floor over twice as bright as a 1 m one. **Merge Parallax Cascades** now checks every level by default (-1 = all). Set it to 2 for the old behaviour.

## 2026-12-22

- **Skeleton meshes block light queries.** When **Skeleton Meshes Affect GI** is on, characters now block the light that `LightDetector` and `QueryLight` measure. A detector on a character must have the character in **Ignore Tree**.
- **Moving objects block light queries** too, like the engine's own shadows.
- **More meshes can be ignored**: about 32 instead of 16. A whole character usually fits.
- New **LightDetector** setting: **Skeleton Meshes Block** (on by default).
- **New `LightDetector` node.** Put it anywhere and it measures how much light reaches that place, again and again. For stealth games and NPCs that see the player only in the light.
- **New `RCGI.QueryLight`**: ask once how much light reaches a place (direct light from the sun and lamps, and the GI). The answer comes after a few frames. Many questions in one frame cost about the same as one.
- Light queries can ignore single meshes, or a node and all meshes below it (for example the player).
- **New group `rcgi_untraced`**: meshes that get the GI but are not traced. Use it for terrain chunks with one `rcgi_terrain` mesh per tile. This made terrain much faster.
- **Moving lights' bounce at half the cost**: traced every other frame and summed for half of the screen in each frame.
- **Dynamic Light Bounce 0** now really turns the moving lights' bounce off (it still cost time before).
- **View-weighted updates** (**Off View Slowdown**, **View Near**): probes in front of the camera are updated more often than probes behind it.
- New defaults: **Contact Shadows** 0 and **GI Resolution** 3.
- README: `rcgi_untraced`, light queries and `LightDetector`.

## 2026-12-20

- **Moving lights' bounce from traced points.** Lights in `rcgi_dynamic` no longer relight the probes. Each frame a few rays from the light find where it hits, and the screen GI lights pixels from those hits. Instant, one bounce. **Dynamic Lights In Probes** brings back the old way.
- **New Single Bounce option**: light bounces only once (a little faster, rooms lit only by bounced light get darker).
- **Fast moving objects go dynamic.** Objects that move, turn or scale fast (a thrown box, a fan) stop blocking light in the GI until they slow down for **Moving Object Settle Time**. A soft shadow near them stays. Slow ones (doors, lifts) stay in the GI. Group `rcgi_moving_gi` opts out.
- **Moving Object Settle Time** default 0.2 s.
- Sound always hears moving objects.
- One shared probe lookup for materials and the screen GI.
- Better blend for dynamic objects.
- README: moving objects.

## 2026-12-19

- **New names for the raytraced audio (RTA):** `AudioStreamPlayer3DRTA` (was TracedSound), `RCGIRTA` (was RCGISound), folder `rta/`.
- **New `AudioListener3DRTA` node**: an NPC's ear. Tells you when it hears a sound: `AudioDetected`, `AudioTracedDataUpdated`, `AudioLost`.
- Listener **Filter**: all sounds, a node group, a metadata, a stream file name, or a list of sound nodes.
- Listener **Traced Data Update Interval**: checks a heard sound again while it plays (0 = off).
- Listener **Output**: hear the game from this listener instead of the camera.
- **Hearing queries**: `RCGIRTA.Hear`, `HearByGroup`, `HearByMeta`, `HearByName`, `HearByPlayer` give an `RTAGroup` of the sounds heard at a place. `RTAHeardData` has the level, how muffled it is, where it comes from and more.
- The direction of a heard sound follows the way around (the door), not the line through the wall.
- Listeners nobody listens to trace nothing.
- Quiet sounds are traced with less detail; fewer sounds are checked.
- **Demo scene** `demo/rcgi_demo.tscn`: a hall with sunlight, a back room with music, and a head that listens.
- Reflections are off by default (experimental).
- Traced textures are per triangle by default.
- Inspector tooltips for the listener settings.
- MIT license.
- The addon got its own README. The main README was rewritten in simple English.

## 2026-12-18

- **Raytraced audio.** Sounds are traced on the GPU through the same scene as the GI. Walls and closed doors muffle them by material and thickness, you hear a sound around a corner from the door, and every room has its own echo.
- Sound materials from the surface's material, or from `sound_material` metadata.
- **Audio settings**: **Raytraced Audio** (on / off), **Audio Ray Quality**, **Audio Ray Budget**, **Audio Ray Spread Frames**. The sounds play on the "Raytraced Audio" bus.
- **Audio Echo Strength**: makes every room's echo louder or quieter.
- Cheaper raytraced audio: answers are kept while nothing moves, audio work runs at most 30 times a second, passes overlap, sounds nobody can hear are skipped, traced paths stay on the GPU.
- **Every material keeps its look with GI on.** `StandardMaterial3D` and `ORMMaterial3D` use the engine's own shader with the GI added, so triplanar, detail, ORM, rim and the rest keep working. Custom shaders get the GI added too.
- README: materials and raytraced audio.

## 2026-12-11 - 2026-12-12

- C# 12 collection expressions, script UIDs synced.
- README: install steps, usage and notes.

## 2026-12-05

- GI and reflection shadow rays respect each light's **shadow caster mask** (a head lamp inside the player's head no longer flickers).
- No more waves of bounce updates over the whole level while walking.

## 2026-12-04

- **Reflections see skeleton meshes deformed** (exact pose, no gaps at the joints). Bone poses include skeleton modifiers.
- **Mirror-in-mirror reflections** (**Reflection Bounces** 1-4), metals tinted by their colour.
- **Glass and alpha cut-outs** in reflections and in the GI.
- **Traced textures**: meshes in the GI and reflections use their texture (average, per triangle, or full).
- Smooth traced normals and traced texture blur.
- Skinned meshes: joint pieces overlap and follow both bones, so bent knees have no holes and shoulders no spikes.
- **Reflection Temporal Spread**; fewer hair cards traced in reflections.
- **Moving Update Rate** (30 Hz): skeleton meshes, moving objects and moving lights update on paced turns.
- Cheaper camera volume scrolling.
- **Camera Volume Spacing Scale**; **Camera Volume Spacing** default 0.5 m.
- **GI Resolution** up to 8.
- **Show Fps** debug option.
- Inspector: GI Resolution first, subgroups for blur, contact shadows, reflections and shading.

## 2026-12-03

- **Traced reflections** and metallic surfaces.
- Reflections at half resolution, with cheaper lighting, glossy blur and temporal accumulation.
- Screen GI and contact shadows work for **every camera** (mirrors, monitors), not only the main one.
- The editor preview pauses while the game runs.
- Fix: ceiling light flipping as the camera turns.
- **Print Info** debug option (off: the GI prints nothing).
- Fix: index errors on meshes with an empty surface override list.

## 2026-12-02

- **Nested camera volumes** (**Camera Volume Levels**): bigger, coarser volumes around the camera. They scroll in place.
- The GI frame runs on a **worker thread**; the main thread never waits for it.
- Mesh BVHs are built in the background; probe data uploads only what changed.
- Streaming adds and removes volumes in the running GI, no rebuild.
- **Fade In Time**: light that appears while moving fades in.
- Probes nearest the camera are placed first.
- **GI Resolution**: the GI is looked up once per N x N pixels in a compute pass, not in every material (faster).
- **Upscaling** group: 3D render scale and upscaler (Bilinear, FSR, FSR 2).
- Contact shadows at lower resolution, with fewer steps, and only for lamps in range.
- Lamp shadow atlas default 4096.
- Lights are found anywhere in the tree, also when added or removed while the game runs.
- The sky light follows the environment's background (no built-in blue sky).
- **Exports include the shader sources** (before, an exported game had no GI).
- Screen GI and contact shadows work with MSAA.
- **Room Volumes** with no volumes placed: GI off with a warning, instead of one automatic volume.
- **Show Camera Volumes** debug view.
- Fixes: broken textures after changing GI Resolution in the editor, freed textures for a frame or two.

## 2026-12-01

- **One RCGI node**: RCGIScene renamed to RCGI, the shadow settings merged in, volumes are its children.
- "Characters" renamed to "skeleton meshes" everywhere.
- **Blur** with **Blur Radius** and **Blur Max Difference**: smooth GI that keeps shadow edges sharp, without lag.
- **Contact shadows**: screen-space shadows for the strongest lights.
- Camera volumes scroll in place instead of rebuilding.
- Probes stay on around skeleton meshes anywhere.
- The brick pool grows when needed (no GI rebuild when probes come on).
- Probe placement options: push probes out of geometry or turn them off; re-place probes while things move.
- Skeleton mesh ray and merge budgets; characters no longer keep the whole level updating.
- All hysteresis and smoothing removed: changes show at once.
- Settings regrouped: Look, Skeleton meshes, Dynamic, Shadows, Performance, Advanced, Debug.
- **Show Bricks** debug view.
- `RCGISN`: StringName constants for all names.
- Fix: contact shadows freed their GPU resources too late at quit.
- Removed: Light Blur, Color Transfer.

## 2026-11-30

- **Coloured glass**: light goes through transparent surfaces and takes their colour.
- Glass in mid-air keeps probes around it.
- Probe placement sees meshes, and follows moving geometry.
- Glowing meshes light like their real shape.
- Moving a glowing object no longer leaves its old light behind.
- Material edits update the GI live.

## 2026-11-29

- **First version**: Radiance Cascades GI addon.
- **Easy setup**: one node, automatic volumes, **Quality** preset (Low / Medium / High / Ultra).
- Renamed to **RCGI**: folder `addons/rcgi`, plugin "Radiance Cascades GI".
- **Editor preview**: the GI runs live in the editor viewport, also after C# reloads.
- Volume editing: click a volume to select it, drag its faces, <kbd>Ctrl</kbd> snaps. **Show Probes**.
- **Generate GI volumes**: one volume per room.
- **Camera-following volume** for big worlds.
- **Load volumes by distance.**
- **Terrain** traced as height fields (group `rcgi_terrain`).
- **Floating origin**: `ShiftOrigin`.
- **Disk cache** for load-time work (`user://rcgi_cache`).
- No limits on boxes, mesh pieces, lights or triangles.
- Glowing boxes and meshes light as exact area lights.
- Probes keep clear of glowing surfaces.
- Skeleton meshes can stay out of the GI, with soft capsule shadows instead.
- Optimisations: moving objects, shading, idle CPU, start-up, sparse ray storage.
- Fixes: hard light cut-offs next to thin objects, dark blobs near pillars, black smears with big volumes, Ultra darker than High, light flooding after a Quality switch.
