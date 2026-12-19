# Godot/Redot 3D Radiance Cascades Global Illumination + raytraced audio  
Fast & noise free global illumination  
Raytraced audio: walls muffle sounds, you hear them through doorways and every room has its own echo  
Built and optimized by Claude Opus 5.5 (ew AI, am I right?)  
  
This addon evolves as I keep working with it  
  
<img width="1748" height="1178" alt="Snímek obrazovky_20261211_230003" src="https://github.com/user-attachments/assets/392f4fb5-a9a3-4eb6-b941-f2296f3edec9" />  
<img width="1748" height="1178" alt="Snímek obrazovky_20261211_225940" src="https://github.com/user-attachments/assets/f9272746-7d22-427d-b2b2-9d817b62974c" />  
  
### How it works

RCGI uses **volumes** and light probes in your level. Either place the volumes by hand or switch to a **Camera Volume** that will create a shifting volume around your camera automatically. Each probe looks around and records how much light reaches it from every direction. The probes are arranged in layers called **cascades**: close detail is captured finely and far-away light more coarsely. That is what keeps it fast. Surfaces then read the light from the nearest probes.

## Requirements

- Godot 4 or Redot, the **.NET / C#** MONO version
- **.NET 8** or newer (the code uses C# 12)
- The **Forward+** renderer. Mobile and Compatibility are not supported.

## Installation

1. Download this repository (**Code → Download ZIP**) or clone it with git.
2. Copy the `addons/rcgi` folder into your own project, so that you end up with:
   ```
   res://addons/rcgi/
   ```
3. If your project has no C# solution yet, create one: **Project → Tools → C# → Create C# solution**.
4. Build the project (the hammer icon at the top right of the editor).
5. Turn the plugin on: **Project → Project Settings → Plugins → Radiance Cascades GI → Enable**.

> [!IMPORTANT]
> Do not skip step 5. Without the plugin, the GI shaders are left out when you export your game, and the exported game will have no GI.

## Quick start

1. Open your level scene.
2. Add an **RCGI** node next to your level (**Add Node** → search for `RCGI`). RCGI lights everything that sits next to it or below it in the scene tree.
3. Press **Play**. That is all you need to do. RCGI automatically:
   - uses the first `DirectionalLight3D` as the sun
   - takes the sky colours from the first `WorldEnvironment`
   - covers the whole level with GI
4. Select the RCGI node and choose a **Quality**: Low, Medium, High or Ultra. Every other setting has a tooltip; hover over it to see what it does.
5. To see the GI inside the editor, turn on the **RCGI preview** button in the 3D view toolbar.

## Demo

Open `addons/rcgi/demo/rcgi_demo.tscn` and press **Run Current Scene** (F6). It's a small sunlit hall with a back room behind a door, music playing in it, and a head that listens.

- **WASD** fly, **Q / E** down / up, **Shift** faster, hold **right mouse** to look around
- **G** GI on / off, **V** show only the GI
- **R** raytraced audio on / off: listen to the music through the closed door, then open it
- **F** open / close the door, **L** the lamp in the back room, **M** the music
- **Z / X** turn the sun, **Y / C** lower / raise it
- **Left mouse** clap: the head in the hall turns to you and shows how loud and how muffled it heard it

The head in the hall listens with an `AudioListener3DRTA` (`demo/RCGIDemoEar.cs`) with **Traced Data Update Interval** set to 0.25 s. It looks at the music while it hears it clearly: open the door and it turns to the radio, close the door or stop the music and it looks away.

You can delete the `demo` folder when you don't need it.

## Tips

- **Materials:** any material works, including your own shaders. See [Materials](#materials) below.
- **Indoor levels:** select the RCGI node and press **Generate GI volumes**. This creates one volume (a box) for each room, which gives better detail where it matters. You can drag the box faces in the 3D view to resize them. Hold <kbd>Ctrl</kbd> to snap.
- **Big open worlds:** set **Volume Setup** to **Camera Volume**. The GI then follows the camera, so it stays fast however big the world is.
- **Glass:** glass and other see-through materials let coloured light pass through. For example, red glass gives red light.
- **Cache:** RCGI caches its loading work in `user://rcgi_cache`, so a level starts faster the second time. You can delete that folder at any time to clear the cache.

### Node groups

| Group | What it does |
|-------|--------------|
| `rcgi_ignore`  | Leaves this object out of the GI (first-person arms, HUD items) |
| `rcgi_dynamic` | Put this on lights that move (flashlights) |
| `rcgi_terrain` | Put this on ground meshes (faster and uses less memory) |
| `rcgi`         | Includes an object that is outside the level |

## Materials

Your materials keep their look. When the game starts, RCGI gives every mesh a copy of its material that also receives the GI.

- **`StandardMaterial3D` / `ORMMaterial3D`:** RCGI takes the shader Godot itself makes for the material and adds the GI to it, so every feature works as usual (triplanar, detail, ORM, rim...). Changes you make to a material while the game runs carry over.
- **Your own shaders** (`ShaderMaterial`, spatial): RCGI adds the GI to a copy of your shader. A few kinds of shader are left as they are, without GI: ones that `return` early in `fragment()`, ones that write `IRRADIANCE` or `RADIANCE` themselves, and ones that `#include` a file by a relative path.
- **Unshaded shaders** and materials with the metadata `rcgi_ignore` set to `true` are left alone.

You can also add the GI to your shader yourself. RCGI then uses it as it is:

```glsl
shader_type spatial;
#define RCGI_LIGHT        // optional: contact shadows (leave it out if your shader has its own light())
#define RCGI_ALPHA_BLEND  // only if your shader is alpha-blended
#include "res://addons/rcgi/core/rcgi_gi.gdshaderinc"

void fragment() {
	ALBEDO = vec3(0.8);
	RCGI_APPLY;           // the last line of fragment()
}
```

Light bounces off your own shaders in their colour. RCGI finds it in a uniform called `albedo`, `albedo_color`, `color` or `texture_albedo`, for example. If yours is named differently, set the metadata `rcgi_albedo` (a Color) on the material. To make a shader light up the room, set `rcgi_emission` (a Color) and `rcgi_emission_energy`.

Both features can be switched off on the RCGI node: **Engine Material Code** and **Custom Shaders**.

## Raytraced audio

RCGI can also trace sound through your level, using the same scene as the GI. Use an **`AudioStreamPlayer3DRTA`** node (RTA: raytraced audio) instead of `AudioStreamPlayer3D`. It works the same way, and the RCGI node does the rest:

- Walls and closed doors muffle the sound, depending on what they are made of and how thick they are. Bass gets through best.
- Around a corner, you hear the sound coming from the doorway, not through the wall.
- Every room has its own echo, and a sound in another room keeps the echo of its room.

What a surface does to sound comes from its material: see-through is glass, metallic is metal, otherwise it goes by the name of the material or its texture (wood, metal, rock, dirt, cloth...), and everything else is concrete. To choose it yourself, set the metadata `sound_material` (`concrete`, `rock`, `wood`, `metal`, `glass`, `dirt` or `cloth`) on the material, the mesh, or any node above it.

The settings are in the **Audio** group of the RCGI node:
- **Audio Ray Quality** (Low to Ultra): how many rays trace each sound. High sounds almost the same as Ultra. Low is for weak GPUs.
- **Audio Ray Spread Frames**: with many sounds playing, they take turns being traced. Higher is cheaper, but changes (a door shutting) are heard a little later.
- **Audio Echo Strength**: makes every room's echo louder or quieter (1 = as the room makes it, 0 = no echo). Short echoes in small or open places come out quiet, so raise it if you want to hear more of them.

Switch it on or off with **Raytraced Audio**. It works even with **Gi Enabled** off. Without an RCGI node, an `AudioStreamPlayer3DRTA` plays like a normal 3D sound. The sound is heard from the current `AudioListener3D`, or from the camera if there is none.

### NPCs that hear

The easiest way is an **`AudioListener3DRTA`** node on the NPC's head. It tells you when a sound it listens for is heard there: when the sound starts playing nearby, or when it's already playing and the NPC (or the sound) comes close enough.

A guard that hears the player:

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
        // Nothing in between: look at the sound. Otherwise look the way it came (the doorway)
        look_at = h.Clear ? h.Player.GlobalPosition : ear.GlobalPosition + h.From * 3f;

        if (h.LevelDb > -25f && h.Muffled < 0.4f)
            alert = true;  // loud and clear. Go check it out
    }
}
```

You can also add the `AudioListener3DRTA` in the editor, set it up in the inspector and only subscribe in `_Ready`. If the listener can outlive the script that subscribed, unsubscribe with `-=` in `_ExitTree`.

In the inspector:
- **Filter**: listen to every sound, or only to a node group (in **Group Name**), a metadata (in **Meta Name**), a stream file name (in **Match**), or only the sounds you list in **Specific Stream Players**. The inspector only shows the setting for the filter you picked.
- **Min Level Db**: how loud the sound has to be at the NPC.
- **Recheck Interval**: a sound behind a closed door that's too quiet is checked again this often while it plays, so the NPC hears it when the door opens.
- **Traced Data Update Interval** (0 = off, 0.1 to 1 s): keeps checking a sound it heard while it plays, see below. It's off (0) by default. Any other value is kept between 0.1 and 1 s (0.05 becomes 0.1, 3 becomes 1).
- **Output**: makes this the place you hear the game from instead of the camera, for example to listen through an NPC or a security camera. Only one at a time.

Nothing is traced while no sound is near a listener, so it's cheap to have many. Each sound is reported once, and again only when it starts again or comes back after going out of hearing. The `RTAHeardData` you get is not refreshed after that: if a door closes while the sound plays, the listener doesn't tell you, unless you set **Traced Data Update Interval**.

When a sound it told you about stops, goes out of range, or is removed from the scene or freed, you get `AudioLost` once. If it was removed or freed, `AudioLost` comes right away, so you can still read `h.Player`.

To know whether the NPC still hears a sound, set **Traced Data Update Interval**. While the sound plays, the listener checks it again that often and tells you how it hears it now with `AudioTracedDataUpdated` (a door opened or closed, the sound or the NPC moved). When it gets too quiet to hear, you also get `AudioLost`. When it's heard again, you get `AudioDetected` again.

```csharp
listener.TracedDataUpdateInterval = 0.25f;
listener.AudioTracedDataUpdated += h => TurnTo(h.From);      // every 0.25 s while it's heard
listener.AudioLost += h => StopLooking(h.Player);      // heard no more (only Player is set, the rest is zero)
```

When it's 0 (off), you get `AudioDetected` once per sound, and that sound isn't checked again until it starts again or comes back into range. `AudioTracedDataUpdated` never comes. `AudioLost` still comes when the sound stops, goes out of range or is removed or freed, but not when it just gets too quiet.

Each check costs a trace, so use it only on listeners that need it.

You can also ask yourself, when something makes a noise:

```csharp
RCGIRTA.HearByName(npc.GlobalPosition, "glass_break", group =>
{
    if (group.LouderThan(-40f).GetLoudest() is RTAHeardData h)
        npc.Alert(h.From);
});
```

`RCGIRTA.Hear` asks for every playing sound, `HearByGroup`, `HearByMeta`, `HearByName` and `HearByPlayer` only for some. You get an `RTAGroup` a couple of frames later, which you can go through with `foreach`, pick from (`GetLoudest`, `GetNearest`...), sort (`SortByLoudness`, `SortByDistance`...) or filter (`LouderThan`, `SameRoom`, `ClearOnly`...).

For each sound you get the node (`Player`), how loud it is at that place (`LevelDb`), how much bass and treble get through (`Low`, `High`, 0 to 1, not counting distance), how muffled it sounds (`Muffled`, 0 to 1), whether nothing is in the way (`Clear`), whether it's in another room (`Apart`), and which way it comes from (`From`: the doorway, when it's in another room).

## Moving the addon

If you want to put the addon somewhere other than `addons/rcgi`, change `RCGIPaths.Root` and the `#include` lines in `core/rcgi_surface.gdshader`, `core/rcgi_surface.gdshaderinc` and `core/rcgi_gi.gdshaderinc`.


## License

MIT, see [LICENSE](LICENSE).
