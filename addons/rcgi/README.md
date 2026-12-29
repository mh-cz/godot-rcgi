# Radiance Cascades GI (rcgi)

Real-time global illumination for Redot / Godot 4 (C#, Forward+ renderer only).

## Layout

| Folder    | Contents |
|-----------|----------|
| `core/`   | `RCGI` (the one node: collects geometry, lights and materials, holds the settings, manages Godot's shadows - `RCGI.Shadows.cs`, answers light queries - `RCGI.LightQuery.cs`, `rcgi_light_query.comp`, `LightDetector`; its RCGIVolumes are its children), BVH and triangle tracing (`RCGIBoxBvh`, `RCGIMeshBlas`, `rcgi_geometry.comp`), the GI shader code every material gets (`rcgi_gi.gdshaderinc`, added by `RCGI.Materials.cs`), the fallback material (`rcgi_surface.*`), `RCGIMeshDebug`, `RCGIEditorDocs` (inspector tooltips), `RCGIPaths` |
| `rc/`     | Radiance Cascades: `RCGIManager`, `RCGIVolume`, compute shaders, `rc_sample.gdshaderinc` |
| `rta/` | Raytraced audio (RTA) through the same scene: `AudioStreamPlayer3DRTA`, `AudioListener3DRTA`, `RCGIRTA`, `RCGIManager.RTA.cs`, `rcgi_rta.comp` |
| `editor/` | Editor plugin: `RCGIVolume` outline gizmo with resize handles |
| `demo/`   | `rcgi_demo.tscn`: a small level to try the GI and the raytraced audio; nothing outside the addon. Delete it when not needed |

## Demo

Run `demo/rcgi_demo.tscn` (after setup step 1): a sunlit hall with red and green walls and a glass window, and a back
room behind a sliding door with a glowing panel, a lamp and music. WASD / Q / E fly, right mouse looks; the keys on
screen switch the GI (G), the GI-only view (V), the raytraced audio (R), the door (F), the lamp (L), the music (M) and
turn the sun (Z / X, Y / C). The head in the hall (`RCGIDemoEar`) listens with an `AudioListener3DRTA` and
**Traced Data Update Interval**: it looks at the radio while it hears it clearly (door open), away when the door shuts or the
music stops, and at the camera for a moment on a clap (left mouse).

## Setup

1. Copy `addons/rcgi` into the project, build the C# solution, and enable **Radiance Cascades GI** in
   Project Settings > Plugins. Required: besides the volume gizmos, the plugin puts the GI's compute
   shader sources (`*.comp`) into exports - without it an exported game runs with no GI.
2. Add a **RCGI** node (Add Node > RCGI) next to your level. Then:
   - the level is RCGI's parent (everything next to and below it), the sun is the first
     DirectionalLight3D, the sky comes from the first WorldEnvironment (override them under *Scene*);
   - tick **Camera Volume** for GI everywhere, or place volumes (step 4): with neither there is no GI;
   - Radiance Cascades starts by itself (no manager node, no node order to keep).
3. Pick a **Quality** (Low / Medium / High / Ultra). The other settings are grouped by topic - *Look*,
   *Skeleton meshes*, *Dynamic* (moving lights and objects), *Shadows*, *Performance* (every budget),
   *Advanced* (probe layout, settling, leak prevention), *Debug* - and the inspector tooltips explain each.
   *Shadows* tunes Godot's own shadows (atlas, filtering, per-lamp overrides, how many lamps cast them);
   the GI doesn't use them.
4. Optional, for denser probes where it matters: press **Generate RCGI volumes** in the 3D toolbar, left of
   **Show RCGI Volumes**. It creates one RCGIVolume per room (each child of the level with geometry) under the level's
   `RCGIVolumes` node (without one: under the RCGI in the level, or a new `RCGIVolumes` node), sized to the room
   and spaced for the Quality's probe budget, with smaller rooms (corridors) winning at doorways. Edit or add volumes freely;
   Ctrl+Z undoes the generation.

One RCGI for a game with several levels: instead of a node in each, make a scene with an **RCGIRooms** node on top and an
**RCGI** under it, and add it as an autoload named `RCGIRooms`. The RCGI there holds the settings, *Rooms* lists the levels it
runs in by the file name of their scenes, with *On* and the *Settings* that are different there (name of the setting -> value).
The GI starts when such a level is ready and is gone when it leaves; levels that aren't listed have none. In the editor an open
level gets those settings too (also for the **RCGI preview**), read again when the autoload's scene is saved. The level's
own volumes go under a Node3D called `RCGIVolumes` in the level: RCGI finds it by that name, and **Generate RCGI volumes** in the
3D toolbar makes it. Volumes elsewhere in the level are used as well. An `RCGIVolumes` node with no volume in it gives a
warning. A second RCGI stays off, with a warning.
- The autoload has to be named `RCGIRooms`, or the editor doesn't find it.
- Levels are noticed directly under the tree's root, as with `ChangeSceneToFile`, and directly under a main scene there (not
  deeper). With two of them loaded next to each other in the main scene, one
  RCGI lights both, with the settings of the one that came first; when that one leaves, the other stays lit.
  A big level is best freed a few nodes at a time, after one call of `RCGIRooms.Leaves(level)`. What else is directly
  under the main scene (the player, a WorldEnvironment) belongs to the level that is on: traced, and its lamps light the GI.
  Every level that goes in there has to be in *Rooms* (*On* or not), or it is taken for such a thing.

Editing volumes in the 3D view (plugin enabled):
- click a volume's box to select it; the **Show RCGI Volumes** toggle in the 3D toolbar hides all volumes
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
- Any material works; RCGI gives each surface a copy that adds its light, at start (see Materials below).
  `BoxMesh` instances are traced as exact boxes (cheapest), any other mesh as triangles.
- Groups: `rcgi` traces a subtree outside the level, `rcgi_ignore` leaves one out (view models, HUD props),
  `rcgi_dynamic` on a light marks it as moving (flashlights). Its bounce light is then drawn straight
  from points its light lands on (`DynamicLightBounceRays` rays traced every frame, up to 4 lights): it
  follows the light, at once (`DynamicLightBounceBlend` eases it in and out instead), one bounce, unshadowed. `DynamicLightsInProbes` relights the probes for it
  instead (every bounce, shadowed, but it lags).
- `BounceIntensity`: how strong the light is that the sun and lamps bounce off surfaces (0 = none). Light
  straight from the sky and glowing things stays the same; `Energy` scales all of it together, `BounceEnergy`
  only the bounces after the first.
- `ColorBleed`: how much of their colour surfaces and the sky pass on with the light (default 0.5). 1 = all of it; lower it if
  shadows look too tinted (0 = grey light, equally bright). Lamps and the sun keep their colours.
- Sky: a `ProceduralSkyMaterial`, a plain background colour or a sky picture (`PanoramaSkyMaterial`) lights the level
  with its own colours, a picture from each direction as it is turned (`sky_rotation`). While the level has a sun
  (DirectionalLight3D) the picture's own sun is left out, or it would count twice; without one it lights the level.
  Physical and shader skies can't be read: a neutral daylight sky stands in.
- `SingleBounce`: light bounces once only (darker where light arrives only indirectly, cheaper, changes
  settle in one update).
- Omni / spot lights take part unless their bake mode is Disabled; glowing (emissive) materials light
  the level too.
- Ground meshes: put them in the `rcgi_terrain` group (or set bool metadata `rcgi_terrain`) and they are
  traced as a heightfield instead of triangles: a fraction of the memory, faster rays, and probe
  placement knows where the ground is. Static, height-map-shaped ground (overhangs are flattened); float
  metadata `rcgi_terrain_cell` sets the grid spacing (default: the mesh's own vertex spacing).
  Every traced terrain costs every GI ray a little, so keep them few: a terrain drawn in many chunks
  traces better as one stand-in per tile. Put the chunks in the `rcgi_untraced` group (or set bool
  metadata `rcgi_untraced`): they get the GI's lighting but aren't traced. Then add the stand-in, a
  `rcgi_terrain` mesh of the whole tile that is never drawn (`Layers` = 0, no shadow casting).
- Open meshes (leaf-card trees, single-sided shells, anything with holes): set bool metadata
  `rcgi_two_sided`. A ray hitting such a mesh from behind is an ordinary hit, not "inside", and probe
  placement never treats the space within it as solid, so probes there aren't moved or switched off.
  Skinned meshes get this automatically.
- Transparent materials (glass, foliage cards) let light through instead of blocking it. Alpha blend
  tints it by the material colour, more the more opaque it is (red glass at alpha 0.6 passes red and
  41% of green / blue); alpha scissor / hash lets untinted light through the cut-out part (from the
  texture's average alpha). Once per object crossed. They don't count as walls for leak prevention or
  probe placement. Transparent surfaces on skeleton meshes (hair cards) are lit but not traced.
- `MultiMeshInstance3D` and `GPUParticles3D` nodes (vegetation, scattered props, particles) receive GI
  but are never traced: they don't block or bounce light and play no part in probe placement.
- Skeleton meshes receive GI; `SkeletonMeshesAffectGi` decides whether they also block and
  bounce it (off = no flicker around them, capsule contact shadows instead).
- Moving objects block and bounce GI while they move. One that moves faster than
  `MovingObjectDynamicSpeed` (3 m/s), turns faster than `MovingObjectDynamicTurnSpeed` (120°/s) or
  scales faster than `MovingObjectDynamicScaleSpeed` (a fan, a spinning block, a thrown crate) only
  receives GI until it has been slower for `MovingObjectSettleTime` (0.2 s): the probes don't see it (no dark
  spots on or around it, no GI cost) and a box darkens what is near it (`MovingObjectOcclusion`). Then it
  is traced where it is. Slower moves (a door, a lift) stay in the GI, and sound always hears moving
  objects where they are. `MovingObjectsAffectGi` (or the group `rcgi_moving_gi` on a node) keeps
  everything in the GI while it moves. Glowing objects always stay in it. `MovingProbeMargin` keeps
  probes on around anything moving.
  Loose physics objects (meshes under a `RigidBody3D`) up to `LooseObjectSize` (1.3 m, the whole body) are
  never in the GI, moving or lying still: cans, bricks and boxes hardly change the light, but pushing a
  heap of them re-traced the probes around every one. They still receive GI, cast lamp shadows and show up
  in reflections and to sound. 0 puts them back.
  What a moving object may cost is set by `MovingObjectRayBudget` and `MovingObjectMergeBudget`, per
  `MovingUpdateRate` update: the light nearest the camera follows first, and where it stops everything is
  caught up with at once.

Where there is GI (RCGI's **Volumes** group). All of these work together; where they overlap, a placed volume wins, then Camera Volume, then Level Volume
(change that with **Camera Volume Priority**):
- **RCGIVolume** nodes you place (**Generate RCGI volumes** makes one per room): always used, whatever else is on. On their
  own: indoor levels.
- **Camera Volume**: nested volumes that follow the camera (**Camera Volume Levels**, each twice the size and spacing of
  the one inside), scrolling in place. GI everywhere, also in open areas and big worlds; placed volumes add finer probes
  where you want them. A coarse placed volume wins over it as well: set **Camera Volume Priority** (-100) above
  that volume's **Priority** (0 unless changed), and it only lights what lies outside the camera volumes.
- **Level Volume**: one coarse, always loaded volume over the whole level, under everything else.
- With none of them there is no GI.
- **Load Distance** streams the placed volumes. **Terrain Meshes** (own group) works with all of them; **Use Disk Cache** is in
  Advanced > Performance.
- **No freeze at the start:** *Performance > Load Budget* spreads the start over many frames (ms of work a frame) and
  places the probes on background threads. There is no GI until `RCGI.LoadingScene` is null again: the game has to keep
  a loading screen up and pause itself (`GetTree().Paused = true`) meanwhile, the addon does neither. RCGI goes on loading
  while the game is paused. *Add Budget* does the same for meshes added while the game runs. Both are off (0) by default.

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

## Light queries

For an NPC that reacts to light, or a stealth meter: how lit a place is.

### LightDetector

A Node3D that measures the light at its position again and again (Add Node > LightDetector). Put it where
the light matters, e.g. at a character's chest; for a whole body use a few (shoulders, hips, legs) and
average them. It uses the RCGI of its level (the one next to one of its ancestors, else the game's one) and
measures in the game only.

| Setting | |
|---|---|
| **Enabled** | Measures while on. |
| **Interval** | Seconds between measurements (0.1). 0 = as often as they are answered, every few frames. |
| **All Round** | On: the light from every side (how lit a small ball there is). Off: the light on a surface facing the node's forward (-Z), e.g. a face or a solar panel. |
| **Ignore Tree** | That node and every mesh below it (itself too, if it is one) don't block the light: the character it measures for. |
| **Ignore Meshes** | These meshes don't block it either, just them, not their children (a held box). About 32 meshes in all; a character's whole tree usually fits. |
| **Skeleton Meshes Block** | Skeleton meshes (characters) block the light while RCGI's **Skeleton Meshes Affect GI** is on, as the GI traces them (rigid bone pieces), so put the character it measures for in Ignore Tree. Off: they never do. |

| Read | |
|---|---|
| `Energy` | Brightness of the last measurement: 0 = dark, a white light of energy 1 at close range gives about 1. |
| `LightColor` | The light's colour at full brightness (black when there is none). |
| `Sample` | The whole `RCGI.LightSample` (below). |
| `HasSample` | A measurement has come in (before it all values are 0). |
| `SampleTime` | When the last one was asked for (`Time.GetTicksMsec`). |
| `Measured(energy, color)` | Signal after each measurement; the C# event `SampleMeasured` gives the whole sample. |
| `MeasureNow()` | Asks for a measurement now, whatever Interval says. |

```csharp
detector.Measured += (energy, color) => seen = energy > 0.2f;
if (detector.HasSample && detector.Energy < 0.05f) Hide();
```

An answer comes 2-3 frames after it is asked for. Every detector's measurements of a frame are traced on the
GPU together, so many detectors cost about as much as one.

### RCGI.QueryLight

LightDetector asks the RCGI node, which can be asked directly too, for one-off questions. `done` gets an
`RCGI.LightSample` a few frames later (main thread, never inside the call); every query of a frame (every
detector's too) is traced on the GPU together, so many cost about as much as one:

```csharp
rcgi.QueryLight(at, done)            // all round: how lit a small ball there is
rcgi.QueryLight(at, normal, done)    // a surface there facing `normal`
rcgi.QueryLight(at, done, a, b)      // MeshInstance3Ds a and b don't block the light (not their children)
rcgi.QueryLight(at, player, done)    // nor do player and every mesh below it (more meshes may follow done)

rcgi.QueryLight(player.GlobalPosition + Vector3.Up, player, s => seen = s.Energy > 0.2f, heldBoxMesh);
```

The sample is how bright a white matte surface there would look, linear, in Godot's light units (a white
light of energy 1 shining straight at it from close by gives about 1): `Direct` (the sun and every omni /
spot light - whatever their bake mode, moving ones too - with shadow rays, as Godot shadows them),
`Indirect` (the GI there: bounced light, sky, glowing materials), `Total`, `Energy` (its brightness) and
`Color` (its colour at full brightness). Moving objects shadow it too, and skeleton meshes while **Skeleton
Meshes Affect GI** is on, so a character asking about its own position passes itself as the ignored tree.
Queries wait while the GI isn't running; `LightQueriesPending` counts them.

## Sound

`AudioStreamPlayer3DRTA` (RTA: raytraced audio) is an `AudioStreamPlayer3D` whose sound is traced through the scene the GI traces, on the GPU.
Use it like the engine's node; the RCGI node in the scene does the rest (**Audio** group):
- walls and shut doors muffle it, by what they are made of and how thick they are (bass gets through best);
- heard around a corner it comes from the doorway, not through the wall;
- every room has its echo, and a sound in another room keeps the echo of its own.

What a surface does to sound follows from its material: see-through = glass, metallic = metal, else by the
material's or its texture's name (wood, metal, rock, dirt, cloth, ...), else concrete; terrains are dirt. To
say it yourself, set the string metadata `sound_material` (concrete, rock, wood, metal, glass, dirt, cloth) on
the material, the mesh node, its body, or any node above. Skeleton meshes and what a character carries don't
block sound, see-through things without a body (water, leaves) neither; loose rigid bodies only take a little
treble off, and only big ones.

**Audio Ray Quality** (Low / Medium / High / Ultra) = how many paths trace each sound; each level shoots half the
rays of the one above. The cheaper ones are rougher, but the sounds are steady anyway: they average more answers, so
a change (a door shutting) takes a little longer to be heard in full. High is close to Ultra; Medium too indoors,
open spaces come out up to ~3 dB quieter; Low, for the weakest GPUs, is the least that still sounds right: behind
doors and in the open sounds are more muffled than they should be. The GI **Quality** of the same name sets it and
the budget too, and it can be changed while the game runs.

**Audio Ray Budget** = rays per frame, on average. The listener takes 510 (Low) to 4,100 (Ultra) when it is
traced, each sound 2,060 to 16,400. More sounds than fit take turns; ones that aren't playing are looked at
now and then, so that they start right.

**Audio Ray Spread Frames** = one sound is traced a frame, in turn (3 sounds playing: each every 3rd frame), as long
as every playing sound gets its turn within this many frames; more when there are more sounds than frames (25
sounds over 10 frames: 3 a frame). Never more a frame than the budget allows; a sound that starts is traced at once.
The cheaper way to run many sounds on a weak GPU, at a price: with as many sounds as frames, a change (a door
shutting, a corner passed) is heard about 0.4 s later at 10. Standing still sounds the same. Results come back a few frames later: a sound behind a wall that
nothing is known about yet starts up to 0.15 s late, rather than too loud.

What isn't traced: an answer traced from where the sound and the listener still are (within 5 cm), through the same
scene, is what tracing again would find, so it is kept. Standing still costs nothing, and neither does a sound
while nothing about it changes. What changes the scene: a box or mesh that blocks sound moving, showing up or
going away (characters and colours don't count), a terrain, or what a surface does to sound. Then everything is
traced again, in turns. And the GPU work runs at most 30 times a second, with that long's worth of sounds: it
takes about as long for one sound as for many (a path's bounces are traced one after the other, each waiting for
what it reads), so at 60 fps it runs every 2nd frame, at 144 every 5th. What is heard eases towards the answers
over 0.1 s anyway. A run traces one batch of sounds' paths while it connects the batch before (the paths leave the
GPU waiting, the rest has plenty to do meanwhile), so answers come one run later; a hearing query runs alongside.
A sound too quiet to be heard where it is, with nothing in the way (below -66 dB, or past its Max Distance), isn't
traced. A sound's own paths stay on the GPU while it stays put (16 MB for them: 64 sounds' worth at Ultra, 128 at
Low; past that the ones asked for the longest ago are traced again when needed), so walking past still sounds
only costs connecting them. The listener's paths are kept too: from where it is only the first way out is traced,
the rest is from a few centimetres back, traced anew two bounces a run as it goes; once it stops, its answers are
asked for again from there.

**Audio Echo Strength** = every echo's loudness times this (1 = as the room makes it, 0 = none). The engine's
reverb can't ring shorter than ~0.6 s, so short echoes (small or open places) come out quiet: raise it to hear
more of them.

It needs what the GI needs (a RenderingDevice renderer, volumes) but not the GI itself: with **Gi Enabled** off
it goes on. With no RCGI node, or **Raytraced Audio** off, an `AudioStreamPlayer3DRTA` plays like a plain 3D sound.
It is heard from where the engine plays the sound from: the viewport's current `AudioListener3D`, else its camera.

### Hearing queries

For an NPC that reacts to what it hears: ask which of the `AudioStreamPlayer3DRTA` nodes playing now are heard at a
place. Each is traced the same way as to the listener, but with an ear of its own (the listener's is left alone), and
`done` gets them all at once as an `RTAGroup`, 2 frames or so later (main thread, never inside the call):

```csharp
RCGIRTA.Hear(at, done)                                // all of them
RCGIRTA.HearByGroup(at, "alarms", done)               // in a node group
RCGIRTA.HearByMeta(at, "npc_noise", done)             // with this metadata
RCGIRTA.HearByName(at, "glass_break", done)           // stream file: "glass_break", "glass_break.ogg" or its res:// path
RCGIRTA.HearByPlayer(at, player, done)                // this one

RCGIRTA.HearByName(npc.GlobalPosition, "glass_break", group =>
{
    if (group.LouderThan(-40f).GetLoudest() is RTAHeardData h)
        npc.Alert(h.From);                            // turn to where it came from
});
```

Only the players playing now that could be heard from `at` in the open are traced (none: an empty group). By name, a
randomizer or playlist counts when it or a stream in it is that file; a stream made in code has no file name (use
`HearByPlayer`). Optional `atBody`: what the one hearing sits on, which isn't in the way (characters never are).
`RCGIRTA` keeps every `AudioStreamPlayer3DRTA` in a static list of its own: each puts itself in when it is made and
takes itself out when it leaves the tree (back in when it returns) or is freed.

Each player heard is an `RTAHeardData`:
- `Player`: the node. `LevelDb`: how loud it is at `at`, dB, with the player's own volume and fall-off with distance
  and what is in the way.
- `Low`, `High`: how much of it gets there, amplitude 0..1, bass and treble apart, against the same distance in the
  open. The distance itself isn't in it (`Distance` is there for that).
- `LossDb` (0 or less) how much quieter than in the open, `MuffleDb` / `Muffled` (0..1) how much more treble than bass
  is lost: what sounds muffled.
- `Clear`: nothing in between. `Apart`: 0 the same room, 1 another. `From`: which way it comes from, seen from `at`
  (the doorway, when it is in another room).
- `Traced`: false when it is only a guess by a straight line (no RCGI node, **Raytraced Audio** off, no GPU, no
  answer within a second): clear, or a wall.

`RTAGroup` goes through with `foreach`, `Count`, `[i]`, `Players`, or:
- one of them (null when empty): `GetLoudest()`, `GetQuietest()`, `GetNearest()`, `GetFarthest()`, `GetClearest()`
  (least muffled);
- sorted: `SortByLoudness()` (loudest first), `SortByDistance()` (nearest first), `SortByMuffled()`, `Sort(by)`;
- filtered: `LouderThan(db)`, `Within(metres)`, `ClearOnly()`, `SameRoom()`, `OtherRooms()`, `MuffledAtMost(m)`,
  `InGroup(group)`, `WithMeta(meta)`, `Take(count)`, `Where(h => ...)`.

Each gives a new group; they chain: `group.SameRoom().SortByDistance().Take(3)`.

The audio is traced up to 30 times a second; each time, the queries heard at the same place (as many as **Audio Ray
Budget** has room for, at least one) are traced together, so five heard at once answer within a few of those. Each
costs a sound's rays times the sets of directions the quality has (about 0.2 ms of GPU at Low). Ask when something
makes a noise, not every frame for every NPC: or let an `AudioListener3DRTA` do it.

### Listeners

`AudioListener3DRTA` (a `Node3D`) is an ear for an NPC: put it on its head and it tells when a player it listens for is heard
there, without being asked:

```csharp
public partial class Guard : CharacterBody3D
{
    AudioListener3DRTA ear;
    Vector3 look_at;
    bool alert;

    public override void _Ready()
    {
        // At head height; only what's in the "player_noise" group, at -45 dB or louder there.
        ear = new AudioListener3DRTA
        {
            Position = new Vector3(0f, 1.6f, 0f),
            Filter = AudioListener3DRTA.FilterMode.Group,
            GroupName = "player_noise",
            MinLevelDb = -45f,
        };
        AddChild(ear);
        ear.AudioDetected += OnAudioDetected;
    }

    void OnAudioDetected(RTAHeardData h)
    {
        // Nothing in between: look at the sound. Otherwise look the way it came (the doorway).
        look_at = h.Clear ? h.Player.GlobalPosition : ear.GlobalPosition + h.From * 3f;

        if (h.LevelDb > -25f && h.Muffled < 0.4f)
            alert = true;  // loud and clear: close, go and look
        else
            GD.Print($"{Name}: heard {h.Player.Name} ({h.LevelDb:0} dB, muffled {h.Muffled:0.0})");
    }
}
```

`h` is an `RTAHeardData`, as from a hearing query. It comes on the main thread, from `RCGIRTA`'s `_Process`. The same
in the editor: add an `AudioListener3DRTA` child, set it in the inspector, subscribe in `_Ready`. As a child it goes
with the NPC; one that outlives the subscriber needs `-=` in its `_ExitTree`.

- **Filter**: `All`, `Group` (the node group in **Group Name**), `Meta` (the metadata in **Meta Name**), `StreamName`
  (the stream file in **Match**) or `SpecificStreamPlayers` (the players listed in **Specific Stream Players**). The inspector shows only the
  setting the chosen filter uses.
- **Min Level Db**: how loud a player must be there (`LevelDb`) to be heard.
- **Recheck Interval**: how often a player near but too quiet (behind a closed door) is traced again while it plays,
  so the door opening is heard.
- **Listening**: off hears nothing.
- **Traced Data Update Interval**: 0 = off; 0.1 to 1 s: a player told is traced again this often while it plays (below).
- **Output**: the game's sound is heard from here instead of the camera: the engine's (through an `AudioListener3D` of
  its own, made current) and the raytraced audio's (what is in the way, the room's echo). One at a time: turning it
  on takes it from the others, turning it off gives it back to the camera. Moving it far at once (to listen through
  an NPC or a security camera) traces its paths anew: right a moment later.

`AudioDetected` comes when a player starts playing within hearing, or comes within hearing while it plays (either of them
moving), and is traced to be loud enough. Nothing is traced while nothing is near: the playing players are checked
against the listeners by distance alone every frame (could it be heard that far in the open, as loud as **Min Level
Db**?), and a pair is traced only when it starts, comes near, or is rechecked. Each is told once; again only when the
player starts again, or one of them goes out of hearing and comes back. Fresh ones are traced before rechecks. With
nothing subscribed (a listener there only for **Output**), it traces nothing.

With **Traced Data Update Interval**, a player told is traced again that often while it plays: `AudioTracedDataUpdated` (an
`RTAHeardData`, how it is heard now: a door opened or shut, either of them moving) while it is loud enough,
`AudioLost` once it isn't; then it is rechecked as before and `AudioDetected` comes again when it is loud enough.
`AudioLost` also comes, with or without it, when a player told stops, goes out of hearing, leaves the tree or
**Listening** goes off: an `RTAHeardData` with only `Player` set, the rest zero. Leaving the tree is told from its
`_ExitTree`, so `Player` can still be read, also when it is being freed. Each update is a trace, as a hearing query.

```csharp
listener.TracedDataUpdateInterval = 0.25f;
listener.AudioTracedDataUpdated += h => TurnTo(h.From);
listener.AudioLost += h => StopLooking(h.Player);
```

## Materials

Every surface RCGI traces shows a material that adds RCGI's indirect light: `core/rcgi_gi.gdshaderinc`,
and the line `RCGI_APPLY;` at the end of `fragment()`.

- `StandardMaterial3D` / `ORMMaterial3D` (**Engine Material Code**): the shader the engine itself generates
  for the material, with RCGI's light added and every parameter copied across. Every feature (triplanar,
  detail, ORM, parallax, rim...) looks as it does without RCGI. The engine hands that code out a frame
  after it's asked (through `Material.inspect_native_shader_code`, `RCGINativeShader`); until then, and
  if it doesn't, the minimal `rcgi_surface` stands in. Edits while running carry over: values within
  15 frames, a switched feature (its new code) within a second.
- Other spatial `ShaderMaterial`s (**Custom Shaders**): RCGI adds the include and `RCGI_APPLY;` to a copy
  of the shader. Shaders that write `IRRADIANCE` / `RADIANCE` themselves, `return` inside `fragment()`
  or `#include` by a relative path keep their look, without RCGI's light. Unshaded shaders, and
  materials with the metadata `rcgi_ignore = true`, are left alone and not traced.
- Opt in: a shader that includes it itself is used as it is, with nothing copied:

  ```glsl
  shader_type spatial;
  #define RCGI_LIGHT        // RCGI's light() with contact shadows; leave out if the shader has its own
  #define RCGI_ALPHA_BLEND  // only for alpha-blended shaders
  #include "res://addons/rcgi/core/rcgi_gi.gdshaderinc"
  void fragment() {
  	ALBEDO = ...;
  	RCGI_APPLY;           // last
  }
  // an own light(): multiply ATTENUATION by RCGI_CONTACT_SHADOW to keep contact shadows
  ```
  Everything in the include is named `rcgi_` / `rc_` (locals `rcl_`), so it can sit beside any uniforms.

RCGI's `light()` (Lambert + Schlick-GGX: needed for contact shadows) is only added where it matches the
material's own lighting: not with a `light()` of its own, toon / lambert-wrap / no specular, vertex
lighting, rim, clearcoat, anisotropy, subsurface or backlight. Those keep the engine's lighting, without
contact shadows.

The GI traces a custom shader through a stand-in StandardMaterial3D: metadata `rcgi_albedo` (Color) on
the material, else a uniform named `albedo` / `albedo_color` / `base_color` / `color` / `tint` and
`texture_albedo` / `albedo_texture` / `albedo_tex` / `main_texture` / `texture`, else mid-grey. It glows
with metadata `rcgi_emission` (Color) and `rcgi_emission_energy`; transparency and culling come from
what the shader writes (`ALPHA`, `ALPHA_SCISSOR_THRESHOLD`) and its `render_mode`.

Materials are converted when a mesh is registered: a material set on an already traced mesh afterwards
is shown as it is.

## CSG

The GI traces only `MeshInstance3D`s. With **Bake Csg** on (the default), every CSG tree in the level
becomes a mesh when the game starts: a `StaticBody3D` in its place with the baked `MeshInstance3D` and,
with *Use Collision*, its trimesh shape. The CSG is freed. Surfaces without a material get a plain grey
`StandardMaterial3D` (**Csg Albedo**: the engine's default white bounces nearly all the light back).
CSG added later stays CSG, and the editor preview shows CSG without GI.

## Moving the addon

Shaders are loaded from `RCGIPaths.Root` (`res://addons/rcgi`) and the material shaders `#include` that path
literally. To put the addon elsewhere, change `RCGIPaths.Root` and the `#include` lines in
`core/rcgi_surface.gdshader`, `core/rcgi_surface.gdshaderinc` and `core/rcgi_gi.gdshaderinc`.
