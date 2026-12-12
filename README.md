# Godot/Redot 3D Radiance Cascades Global Illumination  
Fast & noise free global illuminaion  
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

## Tips

- **Materials:** use `StandardMaterial3D` or `ORMMaterial3D` on your meshes. RCGI swaps them for its own GI material when the game starts.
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

### Moving the addon

If you want to put the addon somewhere other than `addons/rcgi`, change `RCGIPaths.Root` and the `#include` lines in `core/rcgi_surface.gdshader` and `core/rcgi_surface.gdshaderinc`.

