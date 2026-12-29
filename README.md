# Godot/Redot 3D Radiance Cascades Global Illumination + raytraced audio  
Fast & noise free global illumination  
Raytraced audio: walls muffle sounds, you hear them through doorways and every room has its own echo  
Light detection: how much light reaches any place  
Built and optimized by Claude

(WIP)  
This addon evolves as I keep working with it  

  
<img width="1748" height="1178" alt="Snímek obrazovky_20261211_230003" src="https://github.com/user-attachments/assets/392f4fb5-a9a3-4eb6-b941-f2296f3edec9" />  
<img width="1748" height="1178" alt="Snímek obrazovky_20261211_225940" src="https://github.com/user-attachments/assets/f9272746-7d22-427d-b2b2-9d817b62974c" />  
  
## What this addon does

This addon has two parts:

1. **Global illumination (GI).** Light bounces off walls, floors and objects, and lights up other places. For example, sunlight hits a red wall, and the floor next to it becomes a little red. Rooms without a lamp still get some light through the door.
2. **Raytraced audio.** Sound travels through your level like in real life. Walls make sounds quieter and less clear (muffled). You hear a sound from another room through the door. Every room has its own echo.

Both parts work in C# projects only.

## Words in this guide

| Word | What it means |
|------|---------------|
| **GI** | Global illumination: light that bounces from surface to surface. |
| **RCGI** | The name of this addon, and the name of its main node. |
| **Volume** | A box in your level. RCGI makes GI only inside volumes. |
| **Probe** | A point in a volume. It measures how much light comes to it from every direction. |
| **Cascade** | A layer of probes. Near the camera, probes are close together (more detail). Far away, they are far apart (less detail, faster). |
| **RTA** | Raytraced audio. Class names that end with `RTA` belong to this part. |
| **Muffled** | A sound behind a wall: quieter, with less high sound (treble). |
| **dB (decibel)** | How loud a sound is. 0 dB is very loud. Smaller numbers are quieter: −20 dB is quieter, −60 dB is very quiet. |
| **Node group** | A name you give to a node in the **Node → Groups** tab of the editor. |
| **Metadata** | A value you add to a node, mesh or material at the bottom of the inspector (**Add Metadata**). |
| **Event** | A C# event. You connect a method with `+=`, and the addon calls your method when something happens. |

## How the GI works

1. RCGI places **probes** inside **volumes**. You can place the volumes yourself, or use a **Camera Volume**, which moves with the camera. You can also use both together.
2. Every probe looks in all directions and measures the light that comes to it.
3. The probes are in layers (**cascades**). Close to the camera, there are many probes. Far away, there are few. This keeps it fast.
4. Every surface takes its light from the probes near it.

## What you need

- Godot 4 or Redot, the **.NET** version (also called C# or Mono).
- **.NET 8** or newer.
- The **Forward+** renderer. The Mobile and Compatibility renderers do not work.

## Install

1. Download this repository: click **Code → Download ZIP**. Or clone it with git.
2. Copy the `addons/rcgi` folder into your project. The path must be:
   ```
   res://addons/rcgi/
   ```
3. Does your project have a C# solution? If not, create one: **Project → Tools → C# → Create C# solution**.
4. Build the project. Click the hammer icon in the top right corner of the editor.
5. Turn on the plugin: **Project → Project Settings → Plugins → Radiance Cascades GI → Enable**.

> [!IMPORTANT]
> Do not skip step 5. Without the plugin, the exported game has no GI.

## Start

1. Open your level scene.
2. Add an **RCGI** node. Click **Add Node** and search for `RCGI`. Put it next to your level in the scene tree. RCGI lights all nodes that are next to it or below it.
3. Select the RCGI node and turn on **Camera Volume** (in **Volumes**). Now there is GI everywhere around the camera. Without it, there is GI only in volumes you place.
4. Click **Play**. RCGI does these things by itself:
   - It uses the first `DirectionalLight3D` as the sun.
   - It takes the sky colours from the first `WorldEnvironment`. This works with a `ProceduralSkyMaterial`, a sky picture (`PanoramaSkyMaterial`) or one background colour. Other skies give a normal daylight colour.
5. Choose a **Quality**: Low, Medium, High or Ultra.
6. Every setting has a help text. Move the mouse over a setting to read it.
7. To see the GI in the editor, click the **RCGI preview** button in the toolbar of the 3D view.

## Settings for your level

> [!TIP]
> Do you want the GI to just work, without any setup? Select the RCGI node and turn on **Camera Volume**. It works in every level: indoor, outdoor, small or big.

| Your level | What to do |
|------------|------------|
| **Rooms and corridors** (indoor) | Click **Generate RCGI volumes** in the toolbar of the 3D view, left of **Show RCGI Volumes**. RCGI makes one volume (box) for every room. This gives more detail. To change the size of a box, drag its sides in the 3D view. Hold <kbd>Ctrl</kbd> to snap. |
| **Big open world**, or you do not want to set anything up | Turn on **Camera Volume**. The GI moves with the camera. It stays fast in a world of any size. |
| **Both**: a big level with some important rooms | Turn on **Camera Volume** and place volumes in those rooms too. |

### Which volume is used?

You can use all kinds of volumes together. In a place with more than one volume, RCGI uses the one with the highest priority:

| Volume | Priority |
|--------|----------|
| Volumes you place | **Priority** of the volume: 0 if you do not change it, 1 or more for generated volumes |
| **Camera Volume** | **Camera Volume Priority** (-100) |
| **Level Volume**: one big volume with few probes for the whole level | -200 |

If the priority is the same, RCGI uses the volume with more detail (smaller **Probe Spacing**).

> [!TIP]
> Do you have one very big volume with few probes, and the light near the camera has too little detail? Set **Camera Volume Priority** higher than the priority of that volume, for example 1. The big volume then lights only the places far from the camera.

### Where to put your volumes

Keep the volumes of a level under a `Node3D` with the name `RCGIVolumes`. **Generate RCGI volumes** makes this node for you if your level has no RCGI node. If you press the button again, it replaces the volumes that are there. <kbd>Ctrl</kbd>+<kbd>Z</kbd> brings the old ones back.

RCGI also uses volumes in other places of the level. If the `RCGIVolumes` node is empty, you get a warning.

### More things to know

- **Glass:** light goes through glass and other see-through materials, and takes their colour. Red glass makes red light.
- **Moving objects:** slow objects (doors, lifts) block light and sound while they move. Fast objects (a fan, a spinning block, a thrown box) do not block light while they move fast. This stops dark spots on them. They only get light, and make a soft shadow near them. When they are slow again for some time (**Moving Object Settle Time**, 0.2 seconds), they block light again. Sound always hears them. You set what "fast" means in **Moving Object Dynamic Speed** (3 m/s), **Turn Speed** (120° per second) and **Scale Speed**.
- **Small physics objects:** cans, bricks, boxes (meshes under a `RigidBody3D`) up to **Loose Object Size** (1.3 m) never block or bounce light in the GI. This keeps the frame rate up when you kick a heap of them. They still get light, cast lamp shadows, and reflections and sound see them. Set it to 0 to turn this off.
- **Too much colour in shadows:** lower **Color Bleed** (default 0.5; 1 = full colour). Surfaces and the sky then give less of their colour to the light. The brightness stays the same.
- **Stronger or weaker bounced light:** change **Bounce Intensity**. It changes only the light that the sun and lamps bounce off surfaces.
- **Single bounce:** turn on **Single Bounce** if light should bounce only once. Rooms lit only by bounced light get darker, and the GI is a little faster.
- **Cache:** RCGI saves some work in the folder `user://rcgi_cache`. The level loads faster the next time. You can delete this folder at any time.

### One RCGI for many levels

Does your game have many levels? You do not need an RCGI node in each of them.

1. Make a new scene with an **RCGIRooms** node at the top. Add an **RCGI** node below it. Its settings are for all levels.
2. Select the RCGIRooms node and add your levels to **Rooms**. **Room** is the file name of the level scene without `.tscn`. **On** switches RCGI on or off there. **Settings** is for the settings that are different in this level, for example `LevelVolume` = `true`.
3. Add the scene to **Project Settings > Globals > Autoload**. The name must be `RCGIRooms`.
4. Remove the RCGI nodes from your levels. Did a node have volumes under it? Move them under a `Node3D` with the name `RCGIVolumes` in the same level first.

RCGI starts when a level from the list opens, and stops when it closes. This works for levels you open with `ChangeSceneToFile` or `ChangeSceneToPacked`. It also works for levels you add to a main scene that stays: put them directly under its top node. The other things you keep there, like the player, are then part of the GI too, and their lamps light it. Add every level you put there to **Rooms**, also the ones with RCGI off. With two levels open, one RCGI lights both, with the settings of the level that came first. To remove a big level without a freeze, call `Leaves(level)` on the RCGIRooms node, then free its nodes a few at a time.

### Load a level without a freeze

Set **Load Budget** (in **Performance**) to spread the work over many frames, for example 25 (milliseconds per frame). There is no GI until RCGI is done, so your game has to show a loading screen and pause itself:

```csharp
GetTree().Paused = RCGI.LoadingScene != null; // each frame while the level loads, in a node that also runs while the game is paused
```

**Add Budget** does the same for meshes that you add while the game runs.

### Node groups

Put a node in one of these groups to change how RCGI uses it:

| Group | Use it for |
|-------|------------|
| `rcgi_ignore`  | Objects that must not be in the GI. For example, first-person arms or HUD objects. |
| `rcgi_dynamic` | Lights that move. For example, a flashlight. Their bounce light follows them at once. |
| `rcgi_terrain` | Ground meshes. This is faster and uses less memory. |
| `rcgi_untraced` | Meshes that get the GI but are not in it. Something else stands in for them. For example, terrain chunks with one `rcgi_terrain` mesh per tile that is never drawn. Fewer terrains make the GI faster. |
| `rcgi_moving_gi` | Objects that must block light also when they move fast. For example, a fast door. |
| `rcgi`         | Objects that are not below the RCGI node, but must be in the GI. |

### Open meshes

Some meshes are open: trees made of leaf cards, single walls, anything with holes. Give them the bool metadata `rcgi_two_sided` = `true`. Then RCGI never thinks the space inside them is solid, and the probes there stay on. Skinned meshes do this by themselves.

## Materials

Your materials look the same as before. When the game starts, RCGI makes a copy of the material of every mesh. The copy also gets the GI.

| Material | What RCGI does |
|----------|----------------|
| `StandardMaterial3D`, `ORMMaterial3D` | Adds the GI. All features work as usual (triplanar, detail, ORM, rim and others). If you change the material while the game runs, the copy changes too. |
| Your own shader (`ShaderMaterial`, spatial) | Adds the GI to a copy of your shader. |
| Unshaded shaders | Nothing. No GI. |
| A material with the metadata `rcgi_ignore` = `true` | Nothing. No GI. |

RCGI cannot add the GI to these shaders. They stay the same, without GI:

- Shaders with a `return` in `fragment()` before the end.
- Shaders that write `IRRADIANCE` or `RADIANCE`.
- Shaders that `#include` a file with a relative path.

### Add the GI to your shader yourself

You can also add the GI to your shader yourself. Then RCGI uses your shader as it is:

```glsl
shader_type spatial;
#define RCGI_LIGHT        // optional: contact shadows. Remove this line if your shader has its own light().
#define RCGI_ALPHA_BLEND  // only if your shader is alpha-blended
#include "res://addons/rcgi/core/rcgi_gi.gdshaderinc"

void fragment() {
	ALBEDO = vec3(0.8);
	RCGI_APPLY;           // this must be the last line of fragment()
}
```

### Colour and light from your shader

Light that bounces off a surface takes the colour of the surface. RCGI looks for the colour in a shader uniform with one of these names: `albedo`, `albedo_color`, `color`, `texture_albedo` and similar names.

| Metadata on the material | Type | What it does |
|--------------------------|------|--------------|
| `rcgi_albedo` | Color | The colour of the surface. Use it when your uniform has a different name. |
| `rcgi_emission` | Color | The surface gives light in this colour. It lights up the room. |
| `rcgi_emission_energy` | float | How strong this light is. |

You can turn off both features on the RCGI node: **Engine Material Code** (for `StandardMaterial3D`) and **Custom Shaders** (for your own shaders).

## CSG

The GI works only with meshes. RCGI turns your CSG into meshes when the game starts. Each CSG tree becomes a `StaticBody3D` with its mesh and, with **Use Collision**, its collision. CSG without a material gets a grey material.

| Setting on the RCGI node | What it does |
|--------------------------|--------------|
| **Bake Csg** | Turns CSG into meshes. On by default. |
| **Csg Albedo** | The colour of CSG without a material. Grey by default: white makes rooms too bright. |

CSG that you add while the game runs stays CSG and has no GI. In the editor you see the CSG without GI. To keep a CSG tree as CSG, put it in the group `rcgi_ignore`.

## Raytraced audio

RCGI can also trace sound through your level.

### How to use it

Use an **`AudioStreamPlayer3DRTA`** node instead of an `AudioStreamPlayer3D`. It works the same way. You need an RCGI node in the scene. Then:

- Walls and closed doors make the sound quieter and muffled. Thick walls do this more. Bass (low sound) goes through walls best.
- If a sound is around a corner, you hear it from the door, not through the wall.
- Every room has its own echo. A sound in another room keeps the echo of that room.

More details:

- Turn it on or off with the **Raytraced Audio** setting on the RCGI node.
- It works when **Gi Enabled** is off, too.
- Without an RCGI node, an `AudioStreamPlayer3DRTA` plays like a normal 3D sound.
- You hear the sound at the current `AudioListener3D`. If there is none, you hear it at the camera.

### Sound materials

The material of a surface changes what happens to sound. RCGI chooses the sound material like this:

1. See-through material → **glass**
2. Metallic material → **metal**
3. The name of the material or its texture contains a word like wood, metal, rock, dirt or cloth → that material
4. Everything else → **concrete**

To choose the sound material yourself, add the metadata `sound_material` with one of these values: `concrete`, `rock`, `wood`, `metal`, `glass`, `dirt`, `cloth`. You can add it to the material, to the mesh, or to any node above the mesh.

### Audio settings

These settings are in the **Audio** group of the RCGI node:

| Setting | What it does |
|---------|--------------|
| **Audio Ray Quality** | How many rays trace each sound (Low to Ultra). High sounds almost the same as Ultra. Use Low for weak graphics cards. |
| **Audio Ray Spread Frames** | When many sounds play, RCGI traces only some of them in each frame. A higher number is faster. But changes (for example, a door closes) come a little later. |
| **Audio Echo Strength** | Makes the echo of every room louder or quieter. 1 = normal echo. 0 = no echo. Small rooms and open places have a short, quiet echo. Make this number higher if you want to hear more echo. |

## NPCs that hear

An NPC can react to sounds. For example, a guard can hear the player.

### The easy way: AudioListener3DRTA

Add an **`AudioListener3DRTA`** node to the head of the NPC. It tells you when the NPC hears a sound. This happens when:

- a sound starts to play near the NPC, or
- a sound already plays, and the NPC comes near it (or the sound comes near the NPC).

Example: a guard that hears the player.

```csharp
public partial class Guard : CharacterBody3D
{
    AudioListener3DRTA ear;
    Vector3 look_at;
    bool alert;

    public override void _Ready()
    {
        // The ear is at head height (1.6 m).
        // It hears only sounds in the node group "player_noise".
        // A sound must be -45 dB or louder at the ear.
        ear = new AudioListener3DRTA
        {
            Position = new Vector3(0f, 1.6f, 0f),
            Filter = AudioListener3DRTA.FilterMode.Group,
            GroupName = "player_noise",
            MinLevelDb = -45f,
        };
        AddChild(ear);

        // Call OnAudioDetected when the guard hears a sound.
        ear.AudioDetected += OnAudioDetected;
    }

    void OnAudioDetected(RTAHeardData h)
    {
        // Nothing between the guard and the sound: look at the sound.
        // Something is between them: look where the sound comes from (for example, the door).
        if (h.Clear)
            look_at = h.Player.GlobalPosition;
        else
            look_at = ear.GlobalPosition + h.From * 3f;

        // Loud and clear: go and check.
        if (h.LevelDb > -25f && h.Muffled < 0.4f)
            alert = true;
    }
}
```

You can also add the `AudioListener3DRTA` in the editor and change its settings in the inspector. Then in your script, only connect the events in `_Ready`.

> [!NOTE]
> Is it possible that the listener stays in the scene after your script is removed? Then disconnect the events with `-=` in `_ExitTree`.

### Listener settings

| Setting | What it does |
|---------|--------------|
| **Filter** | Which sounds the NPC listens to. See the table below. |
| **Min Level Db** | How loud a sound must be at the NPC. Quieter sounds are not heard. |
| **Recheck Interval** | A sound that is too quiet (for example, behind a closed door) is checked again after this many seconds. So the NPC hears it when the door opens. |
| **Traced Data Update Interval** | 0 = off (this is the default). Otherwise, the NPC checks a sound again every 0.1 to 1 seconds while it hears it. See [Know if the NPC still hears a sound](#know-if-the-npc-still-hears-a-sound). |
| **Output** | You hear the game from this listener, not from the camera. For example, to listen through an NPC or a security camera. Only one listener can do this at a time. |

The **Filter** setting:

| Filter | The NPC hears | Also set |
|--------|---------------|----------|
| **All** | every sound | — |
| **Group** | sounds in a node group | **Group Name** |
| **Meta** | sounds with a metadata | **Meta Name** |
| **Stream Name** | sounds that play a file with this name (for example `glass_break`) | **Match** |
| **Specific Stream Players** | only the sound nodes in a list | **Specific Stream Players** |

The inspector shows only the setting for the filter you choose.

### Events

| Event | When it comes |
|-------|---------------|
| `AudioDetected` | The NPC starts to hear a sound. |
| `AudioTracedDataUpdated` | The NPC still hears the sound. It comes every **Traced Data Update Interval** seconds. Only when the interval is not 0. |
| `AudioLost` | The NPC does not hear the sound any more. |

All events give you an `RTAHeardData` (see [What you know about a sound](#what-you-know-about-a-sound)).

`AudioLost` comes once, when a sound that the NPC heard:

- stops playing, or
- is too far away, or
- is removed from the scene or freed. Then `AudioLost` comes at once, so you can still use `h.Player`.

In `AudioLost`, only `h.Player` has a value. All other values are zero.

Many listeners are not a problem. When no sound is near a listener, RCGI traces nothing for it.

### Know if the NPC still hears a sound

When **Traced Data Update Interval** is **0** (off):

- You get `AudioDetected` once for every sound.
- The `RTAHeardData` does not change after that. For example, if a door closes, you do not get new data.
- The sound is checked again only when it starts again, or when it comes near again.
- `AudioTracedDataUpdated` never comes.
- `AudioLost` comes when the sound stops, is too far away, or is removed. It does not come when the sound only becomes too quiet.

When **Traced Data Update Interval** is **0.1 to 1** seconds:

- While the sound plays, the listener checks it again at this interval.
- You get the new data with `AudioTracedDataUpdated`. For example, when a door opens or closes, or when the sound or the NPC moves.
- When the sound becomes too quiet, you get `AudioLost`.
- When the NPC hears it again, you get `AudioDetected` again.

```csharp
listener.TracedDataUpdateInterval = 0.25f;
listener.AudioDetected += h => TurnTo(h.From);            // the NPC starts to hear the sound
listener.AudioTracedDataUpdated += h => TurnTo(h.From);   // every 0.25 s while the NPC hears the sound
listener.AudioLost += h => StopLooking(h.Player);         // the NPC does not hear it any more
```

Every check costs some work for the graphics card. Use it only on listeners that need it.

### Ask yourself: RCGIRTA.Hear

You can also ask at any time: "What sounds can you hear at this place?"

```csharp
RCGIRTA.HearByName(npc.GlobalPosition, "glass_break", group =>
{
    if (group.LouderThan(-40f).GetLoudest() is RTAHeardData h)
        npc.Alert(h.From);
});
```

| Method | It asks about |
|--------|---------------|
| `RCGIRTA.Hear` | every sound that plays |
| `RCGIRTA.HearByGroup` | sounds in a node group |
| `RCGIRTA.HearByMeta` | sounds with a metadata |
| `RCGIRTA.HearByName` | sounds that play a file with this name |
| `RCGIRTA.HearByPlayer` | one sound node |

The answer is not instant. After a few frames, RCGI calls your method with an `RTAGroup`. With an `RTAGroup` you can:

- go through all sounds with `foreach`
- pick one: `GetLoudest`, `GetNearest`
- sort: `SortByLoudness`, `SortByDistance`, `SortByMuffled`
- keep only some: `LouderThan`, `SameRoom`, `ClearOnly`

### What you know about a sound

`RTAHeardData` has these values:

| Value | What it means |
|-------|---------------|
| `Player` | The sound node (`AudioStreamPlayer3DRTA`). |
| `LevelDb` | How loud the sound is at this place, in dB. |
| `Muffled` | How muffled the sound is. 0 = clear, 1 = very muffled. |
| `Low`, `High` | How much bass and treble come through, from 0 to 1. Distance is not part of this number. |
| `Clear` | `true` when nothing is between the sound and this place. |
| `Apart` | 0 = the sound is in the same room. 1 = in another room. |
| `From` | The direction the sound comes from. If the sound is in another room, this points to the door. |
| `Distance` | The distance to the sound, in metres. |

## How lit is a place

An NPC can see the player only when the player is in the light. Or you can make a stealth meter. RCGI can tell you how much light comes to a place.

### LightDetector

Add a **`LightDetector`** node. Click **Add Node** and search for `LightDetector`. Put it where you want to measure the light, for example at the chest of the player. It measures the light again and again.

Do you want to know how lit the whole player is? Add a few detectors (shoulders, hips, legs) and use the average of their `Energy`.

| Setting | What it does |
|---------|--------------|
| **Enabled** | Measure or not. |
| **Interval** | Seconds between two measurements. 0.1 is the default. 0 = as often as possible (every few frames). |
| **All Round** | On: the light from all directions (how much light a small ball gets). Off: the light on a surface that looks forward (-Z), for example a face. |
| **Ignore Tree** | This node and all meshes below it do not block the light. For example, the player. |
| **Ignore Meshes** | These meshes do not block the light. Only these meshes, not the meshes below them. |
| **Skeleton Meshes Block** | On (the default): meshes with a skeleton (characters) block the light, when **Skeleton Meshes Affect GI** on the RCGI node is on. Off: they never block it. |

> [!IMPORTANT]
> Is the detector on a character? Put the character in **Ignore Tree**. If you do not, the character blocks its own light.

You can ignore about 32 meshes. The whole player usually fits. Moving objects (a thrown box, a door) also block the light.

What you can read:

| Value | What it means |
|-------|---------------|
| `Energy` | How bright the light is. 0 = dark. A white light with energy 1 close to the place gives about 1. |
| `LightColor` | The colour of the light. |
| `Sample` | All values: `Direct` (light from the sun and lamps), `Indirect` (bounced light and sky), `Total`. |
| `HasSample` | `true` when the first measurement is there. |

You also get the `Measured` signal after every measurement:

```csharp
detector.Measured += (energy, color) => seen = energy > 0.2f;
```

The answer comes 2 or 3 frames after the detector asks. To measure at once, call `MeasureNow()`. Many detectors are not a problem: RCGI measures for all of them together.

### Ask yourself: QueryLight

You can also ask the RCGI node at any time. The answer comes after a few frames:

```csharp
rcgi.QueryLight(position, s => GD.Print(s.Energy));               // light from all directions
rcgi.QueryLight(position, normal, s => GD.Print(s.Energy));       // light on a surface that looks to normal
rcgi.QueryLight(position, player, s => GD.Print(s.Energy));       // the player does not block the light
rcgi.QueryLight(position, s => GD.Print(s.Energy), boxMesh);      // this mesh does not block the light
```

Many questions in the same frame cost about the same as one.

## Try the demo

The addon has a small demo scene.

1. Open `addons/rcgi/demo/rcgi_demo.tscn`.
2. Press **F6** (Run Current Scene).

In the demo there is a hall with sunlight, and a back room behind a door. Music plays in the back room. A head in the hall listens to sounds.

| Key | What it does |
|-----|--------------|
| **W A S D** | Fly |
| **Q / E** | Fly down / up |
| **Shift** | Fly faster |
| **Right mouse** (hold) | Look around |
| **G** | GI on / off |
| **V** | Show only the GI |
| **R** | Raytraced audio on / off |
| **F** | Open / close the door |
| **L** | Lamp in the back room on / off |
| **M** | Music on / off |
| **Z / X** | Turn the sun |
| **Y / C** | Move the sun down / up |
| **Left mouse** | Clap |

Things to try:

- Close the door and listen to the music. Then open the door. The music is louder and clearer.
- Open the door. The head turns to the radio. Close the door or stop the music. The head looks away.
- Clap. The head turns to you. It shows how loud and how muffled the clap was.

The head uses an `AudioListener3DRTA` (see [NPCs that hear](#npcs-that-hear)). Its code is in `demo/RCGIDemoEar.cs`.

You can delete the `demo` folder when you do not need it.

## Move the addon to a different folder

Do you want the addon in a folder other than `addons/rcgi`? Then change these:

- `RCGIPaths.Root` in the code
- the `#include` lines in `core/rcgi_surface.gdshader`, `core/rcgi_surface.gdshaderinc` and `core/rcgi_gi.gdshaderinc`
