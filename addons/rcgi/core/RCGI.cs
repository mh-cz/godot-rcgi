using Godot;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

/// The GI node: add one next to the level (Add Node > RCGI). It collects the traced scene and starts
/// Radiance Cascades (RCGIManager) itself; its settings drive both.
///
/// Tracks every MeshInstance3D under LevelPath, or under a node in the "rcgi" group - at start and whenever
/// one enters or leaves the tree (spawned skeleton meshes, props) - and gives its materials RCGI's light
/// (RCGI.Materials.cs: the engine's own code for StandardMaterial3D / ORMMaterial3D, custom shaders injected):
/// BoxMesh instances are traced as oriented boxes, any other triangle mesh as mesh instances (one per
/// surface, with a BVH per mesh surface built the first time that surface is seen). Skinned surfaces
/// are split into rigid per-bone pieces that follow the skeleton's pose. Boxes and mesh pieces live in
/// stable slots (RC caches hit ids per ray), freed slots are reused. Transforms are re-read every frame,
/// so moving boxes and meshes work. MultiMeshInstance3D / GPUParticles3D nodes get the GI materials but are
/// never traced (RegisterLitOnly). It also collects every OmniLight3D/SpotLight3D in the scene.
/// RCGIManager switches the materials to its GI (Mode) once its probe layout is ready.
[Tool]
[GlobalClass] // Add Node > RCGI
public partial class RCGI : Node
{
#if TOOLS
	/// Inspector tooltips from the /// comments above each setting (see RCGIEditorDocs).
	public string _get_property_warning(StringName property) => RCGIEditorDocs.Describe(this, property);
#endif

	// Boxes, mesh pieces and lights have no fixed limit: the GI's GPU buffers grow as they're added.
	public const int BoxStride = 64; // bytes: 3 vec4 rows of world_to_local + albedo/emission as halves
	public const int InstanceStride = 96; // bytes: 3 vec4 rows + albedo/emission halves + ivec4 BVH offsets / hit base + texture (PackTexture)
	public const int LightFloats = 16; // 4 vec4 per light
	/// Mesh hit ids (rcgi_geometry.comp) come in pages of this many; each mesh piece owns whole pages.
	public const int HitPageSize = 4096;

	public const int ModeOff = 0; // engine ambient
	public const int ModeRc = 1; // Radiance Cascades

	private bool _giEnabled = true;
	private bool _skeletonMeshesAffectGi = true;
	private float _emissionScale = 1f;
	private QualityLevel _quality = QualityLevel.High;

	public enum VolumeSetupMode { RoomVolumes, CameraVolume }
	public enum ProbesInGeometryMode { Push, TurnOff }
	public enum ShowBricksMode { Off, Level0, AllLevels }
	// Shadows: own copies of the engine enums without their "Max" entry, which the inspector would offer
	// as a choice and the engine then rejects. Same values, so they cast straight across.
	public enum ShadowFilterQuality { Hard, SoftVeryLow, SoftLow, SoftMedium, SoftHigh, SoftUltra }
	public enum ShadowAtlasSlots { Disabled, One, Four, Sixteen, SixtyFour, Slots256, Slots1024 }
	public enum OmniShadowProjection { Keep, DualParaboloid, Cube }

	private bool _cameraVolume;
	private bool _levelVolume;

	/// Master switch for the global illumination (Radiance Cascades). Off = materials use the
	/// engine's ambient light and the GI stops all its per-frame work (tracing, change detection). Changes
	/// made while it is off (doors, lights, spawned objects) are caught up when it is switched back on.
	[Export]
	public bool GiEnabled
	{
		get => _giEnabled;
		set
		{
			_giEnabled = value;
			SetMaterialParam(RCGISN.rcgi_mode, EffectiveMode);
		}
	}
	/// One setting for cost vs quality: sets the values it controls (Performance: ray / merge budgets,
	/// update intervals, automatic probe density; Advanced: smooth visibility, probe directions,
	/// visibility-map size; Sound: quality and ray budget). Low ~4x cheaper than High; Ultra doubles the probe
	/// density and directions.
	/// Custom = keep those values as they are. Probe layout values take effect when the scene starts.
	[Export]
	public QualityLevel Quality
	{
		get => _quality;
		set
		{
			_quality = value;
			if (IsInsideTree()) // not while the scene loads: the saved Advanced values stand
				ApplyQuality(value);
		}
	}
	/// Multiplier on RC's indirect light at the surface.
	[Export(PropertyHint.Range, "0,4,0.05,or_greater")] public float Energy = 1f;
	/// Gamma curve on the indirect light at the surface, by its brightness (the colour is kept): above 1
	/// lifts dark GI (dim interiors, corners) more than bright, below 1 deepens it. Brightness 1 stays
	/// as it is. Applied with Energy, after the lookup: the light the probes trace and bounce is unchanged.
	[Export(PropertyHint.Range, "0.25,4,0.05")] public float Gamma = 1f;
	/// How strong the light is that the sun and lamps bounce off surfaces: 2 = twice as bright, 0 = none. The
	/// light straight from the sky and from glowing things stays the same (Energy scales everything
	/// together). Can be changed while the game runs.
	[Export(PropertyHint.Range, "0,4,0.05,or_greater")] public float BounceIntensity = 1f;
	/// How much light is left at each further bounce, the first one not included (BounceIntensity);
	/// reflectance (albedo x this) is capped at 0.95.
	[Export(PropertyHint.Range, "0,4,0.05,or_greater")] public float BounceEnergy = 1f;
	/// How much of their colour surfaces and the sky pass on with the light: 1 = all of it (red walls tint
	/// what is near them red, a blue sky tints shadows blue), lower = weaker tints, 0 = none, the light
	/// they give is grey. Brightness stays the same, and so do the colours of lamps, the sun and glowing
	/// things. Can be changed while the game runs.
	[Export(PropertyHint.Range, "0,1,0.01")] public float ColorBleed = 0.5f;
	/// Light bounces only once: a ray's hit counts only the light shining on it directly (sun, lamps,
	/// glowing things), not the light it got from other surfaces. Darker, mostly in places lit only
	/// indirectly, and cheaper: changes settle in one update, with no bounce waves spreading from them.
	/// Off = light keeps bouncing (each further bounce scaled by BounceEnergy again).
	[Export] public bool SingleBounce;
	/// Multiplier on every traced material's emission, both on screen and as a GI light source.
	[Export(PropertyHint.Range, "0,4,0.05,or_greater")]
	public float EmissionScale
	{
		get => _emissionScale;
		set
		{
			_emissionScale = value;
			foreach (var (src, sm) in _converted)
				ApplyEmissionScale(sm, src);
		}
	}
	[ExportGroup("Volumes")]
	/// Volumes around the camera, for GI everywhere with nothing to set up, at a fixed cost however big the world is.
	/// Several nested ones: fine probes close by, each next one twice the size and CameraVolumeSpacingScale x the spacing
	/// (CameraVolumeLevels). They scroll with the camera in place (only the strip of new ground is traced).
	/// RCGIVolumes you place work with it on or off. With it on they win where they are: use them for finer probes in some
	/// rooms. A coarse one wins as well, unless CameraVolumePriority is above its Priority.
	/// With it off there is GI only in the placed volumes (and in the Level Volume).
	[Export]
	public bool CameraVolume
	{
		get => _cameraVolume;
		set
		{
			_cameraVolume = value;
			NotifyPropertyListChanged();
		}
	}
	/// CameraVolume as scenes and code from before it was a checkbox set it. Not saved any more.
	public VolumeSetupMode VolumeSetup
	{
		get => CameraVolume ? VolumeSetupMode.CameraVolume : VolumeSetupMode.RoomVolumes;
		set => CameraVolume = value == VolumeSetupMode.CameraVolume;
	}
	/// Extent (m) of the innermost camera volume, centred on the camera.
	[Export] public Vector3 CameraVolumeSize = new(48, 16, 48);
	/// Level-0 probe spacing (m) of the innermost camera volume.
	[Export(PropertyHint.Range, "0.25,8,0.05,or_greater,suffix:m")] public float CameraVolumeSpacing = 0.5f;
	/// Nested camera volumes: each next one twice the size and CameraVolumeSpacingScale x the probe spacing
	/// of the one inside it, lower in priority; their faces blend into each other.
	/// 3 with the defaults: 0.5 m probes out to 24 m, 1 m out to 48 m, 2 m out to 96 m.
	[Export(PropertyHint.Range, "1,6")] public int CameraVolumeLevels = 3;
	/// How much coarser each next camera volume's probes are than the one inside it (its size always doubles).
	/// 2 = about the same probe count per level; lower = finer probes farther out (more probes, more cost:
	/// 1.5 about 2.4x as many in the second level, 1 = 8x); higher = fewer, coarser ones.
	[Export(PropertyHint.Range, "1,4,0.05")] public float CameraVolumeSpacingScale = 2f;
	/// The camera volumes against the RCGIVolumes you place, like the Priority of those: where they overlap the higher one is
	/// used, with the same number the one with finer probes. -100 = placed volumes win; higher than a placed volume's
	/// Priority (0 unless you changed it) = the camera volumes win and that one lights what lies outside them.
	/// Among themselves the finest camera volume always comes first. The Level Volume has -200. Takes effect at the start.
	[Export(PropertyHint.Range, "-100,10,1,or_greater,or_less")] public int CameraVolumePriority = -100;
	/// Placed RCGIVolumes only: just those within this distance (m) of the camera are built and kept in
	/// GPU memory; the others cost nothing. Where a placed volume isn't loaded, whatever lies under it
	/// lights the area (Camera Volume, Level Volume, or an AlwaysLoaded volume). When the nearby set
	/// changes, volumes are added to and removed from the running GI (no rebuild: the rest keeps its
	/// light); a volume coming in fades in as its probes get light. Volumes unload a little farther out
	/// than they load; at most 16 are loaded at once. 0 = all always loaded.
	[Export(PropertyHint.Range, "0,500,1,or_greater,suffix:m")] public float LoadDistance;
	/// A coarse volume over the whole level, always loaded, below every other volume: GI everywhere,
	/// also where no finer volume is loaded (beyond Load Distance, outside the camera volume).
	[Export]
	public bool LevelVolume
	{
		get => _levelVolume;
		set
		{
			_levelVolume = value;
			NotifyPropertyListChanged();
		}
	}
	/// Level-0 probe spacing (m) of the level volume.
	[Export(PropertyHint.Range, "0.5,16,0.25,or_greater,suffix:m")] public float LevelVolumeSpacing = 3f;
	[ExportGroup("Scene (found automatically)")]
	/// Root of the level: every MeshInstance3D below it (boxes and meshes with a StandardMaterial3D /
	/// ORMMaterial3D) gets a GI material and is traced; nodes added or removed at runtime are picked up.
	/// Empty = this node's parent (everything next to and below the GI node). Subtrees in the "rcgi_ignore"
	/// group are left out.
	[Export] public NodePath LevelPath = "";
	/// StandardMaterial3D / ORMMaterial3D surfaces are shown with the engine's own code for the material, RCGI's
	/// light added, so every material feature looks as it does without RCGI. Off: RCGI's minimal stand-in
	/// (albedo, normal map, emission, transparency, triplanar). Read as materials are converted.
	[Export] public bool EngineMaterialCode = true;
	/// Other spatial ShaderMaterials get RCGI's light and are traced too: shaders that include
	/// rcgi_gi.gdshaderinc themselves as they are, others as a copy with it added (see RCGI.Materials.cs).
	/// Unshaded ones, and materials with the metadata rcgi_ignore = true, are left alone. Traced colour: the
	/// metadata rcgi_albedo, else an albedo / albedo texture uniform, else grey; light: rcgi_emission (+
	/// rcgi_emission_energy). Read as materials are converted.
	[Export] public bool CustomShaders = true;
	/// The DirectionalLight3D used as the sun (its energy, indirect energy and colour count). Empty = the
	/// first DirectionalLight3D in the level.
	[Export] public NodePath SunPath = "";
	/// WorldEnvironment whose sky colours light rays that escape the level. Empty = the first one in the
	/// scene. A sky picture (PanoramaSkyMaterial) lights the level with its own colours from each direction;
	/// while there is a DirectionalLight3D, the picture's sun is left out (it would count twice).
	[Export] public NodePath WorldEnvironmentPath = "";
	/// Omni/spot lights feed GI unless their light_bake_mode is Disabled.
	[Export] public bool IncludeLocalLights = true;
	/// Ground meshes traced as heightfields (same as putting them in the "rcgi_terrain" group): far
	/// cheaper than their triangles, and below them counts as solid ground. Works with any volume setup.
	/// Static, height-map-shaped ground only.
	[Export] public Godot.Collections.Array<NodePath> TerrainMeshes = [];
	/// CSG in the level becomes meshes when the game starts (the GI traces only MeshInstance3Ds): each CSG
	/// tree a StaticBody3D in its place, with the baked MeshInstance3D and (Use Collision) its trimesh
	/// shape; the CSG is freed. Surfaces without a material get CsgAlbedo. CSG added later stays CSG, and
	/// the editor preview shows CSG without GI.
	[Export] public bool BakeCsg = true;
	/// Colour of the plain StandardMaterial3D that baked CSG surfaces without a material get. The engine's
	/// default white bounces nearly all the light back, which washes the GI out indoors.
	[Export] public Color CsgAlbedo = new(0.5f, 0.5f, 0.5f);
	[ExportGroup("Look")]
	/// How finely the GI is looked up on screen: once per N x N pixels - 1 = every pixel, 2 = half
	/// resolution, 3 = a third, 4 = a quarter, up to 8... Each pixel upsamples it from samples on its own surface
	/// (same depth and facing); where none matches - edges, thin things - the pixel's own lookup is done
	/// (all in a compute pass, RCGIScreenGi; glass looks it up in its material). Indirect light changes slowly across a surface, so even 4 is hard to tell from 1, while the
	/// lookup was the biggest per-frame cost of the GI. Higher values soften GI detail on small objects.
	[Export(PropertyHint.Range, "1,8,1")] public int GiResolution = 3;
	[ExportSubgroup("Blur")]
	/// Smooths the GI everywhere: the materials see each probe blended with the probes around it, out to
	/// Blur Radius, through open space only (no light through walls). Hides the probe grid where light or
	/// shadows change faster than the probe spacing (e.g. the shadows around a big glowing object).
	/// Computed into a separate copy whenever a probe updates, so changes show in full at once (no delay).
	/// Strength: 1 = fully blurred, 0 = off. Softens real detail too (contact shadows, corners).
	[Export(PropertyHint.Range, "0,1,0.05")] public float Blur = 1f;
	/// How far Blur reaches, in probes (each probe spacing of the region): 1 = the next probes only;
	/// larger is smoother and costs a little more each time probes update.
	[Export(PropertyHint.Range, "1,4,1")] public int BlurRadius = 2;
	/// Blur only mixes in neighbours whose light (per direction) is at most this much brighter or darker,
	/// relative to the brighter of the two: 0.5 = up to 2x, 0.75 = up to 4x. Keeps shadow edges and
	/// light boundaries sharp while still smoothing the probe grid's steps. 1 = no limit.
	[Export(PropertyHint.Range, "0.05,1,0.05")] public float BlurMaxDifference = 0.8f;
	[ExportSubgroup("Contact shadows")]
	/// Contact shadows: short shadows where objects meet (a box on the floor, feet, a shelf on a wall) that
	/// the lights' shadow maps are too coarse or too biased to show. Screen-space, from the depth buffer,
	/// for the 4 strongest shadow-casting lights at the camera (in the game and the RCGI preview).
	/// Only direct light; 0 = off (the default), 1 = full shadow.
	[Export(PropertyHint.Range, "0,1,0.05")] public float ContactShadows = 0f;
	/// How far (m) contact shadows reach from the shadowed surface towards the light. Longer catches
	/// bigger gaps but costs more and shows more screen-space errors (things just off screen cast none).
	[Export(PropertyHint.Range, "0.05,2,0.05,or_greater,suffix:m")] public float ContactShadowLength = 0.3f;
	/// Contact shadows computed once per N x N pixels (1 = every pixel, 2 = half resolution...), upsampled
	/// by the materials from samples on their own surface. Higher = cheaper, slightly softer.
	[Export(PropertyHint.Range, "1,4,1")] public int ContactShadowResolution = 2;
	/// Steps marched towards each light per pixel. Fewer = cheaper; too few can step over thin occluders.
	[Export(PropertyHint.Range, "2,32,1")] public int ContactShadowSteps = 8;
	[ExportSubgroup("Reflections (experimental)")]
	/// Experimental, off by default. Traced reflections on smooth surfaces (roughness up to ReflectionMaxRoughness): per pixel one ray
	/// along the mirror direction through the GI's traced scene, its hit lit by the same lights and GI.
	/// Sharp and stable, but a simplified scene: one colour per object (no textures), flat-shaded
	/// faces, no highlights, nothing the GI doesn't trace. Rougher surfaces reflect the GI's diffuse
	/// light, as with this off. Costs only where surfaces are smooth enough.
	[Export] public bool Reflections;
	/// The roughest surface that gets traced reflections; towards it they fade into the diffuse stand-in.
	[Export(PropertyHint.Range, "0,1,0.05")] public float ReflectionMaxRoughness = 0.4f;
	/// How far (m) reflection rays look; past it they see the sky.
	[Export(PropertyHint.Range, "1,500,1,or_greater,suffix:m")] public float ReflectionDistance = 100f;
	/// Reflection rays traced once per N x N pixels (1 = every pixel, 2 = half resolution...), upsampled by
	/// the materials from samples on their own surface. Their cost is per ray: 2 is about a quarter of 1,
	/// a bit softer. (With ReflectionTemporal each frame traces only some of them anyway.)
	[Export(PropertyHint.Range, "1,8,1")] public int ReflectionResolution = 1;
	/// Lamps whose shadows show in reflections, per reflected point: the strongest there. Weaker lamps light
	/// reflected surfaces unshadowed. Each is one more ray per reflection ray - most of the reflections' cost.
	[Export(PropertyHint.Range, "0,4,1")] public int ReflectionShadowedLights = 4;
	/// Hair cards and other see-through skinned surfaces show in reflections as solid surfaces of their
	/// average colour; only one card of every N is traced (1 = all). Thousands of layered cards are most of
	/// the cost of a character in a mirror, and at reflection resolution a quarter of them looks the same.
	/// Changing it rebuilds the skeleton meshes' BVHs.
	[Export(PropertyHint.Range, "1,8,1")] public int ReflectionHairReduction = 4;
	/// How much a surface's roughness blurs its reflection (0 = always sharp). The blur grows with the
	/// reflected thing's distance from the surface, like a glossy reflection's.
	[Export(PropertyHint.Range, "0,4,0.05")] public float ReflectionBlur = 1f;
	/// Reflections built up over frames: each frame traces one of every N x N reflection texels
	/// (ReflectionTemporalSpread, in turn), the rest come from earlier frames, matched to the same surface
	/// point as the camera moves. 1 / N² of the cost; reflections of moving things lag up to N² frames, and
	/// quick camera moves can smear them briefly.
	[Export] public bool ReflectionTemporal = true;
	/// ReflectionTemporal's N: 2 = a quarter of the rays per frame (4 frames for all), 3 = a ninth (9 frames),
	/// 4 = a sixteenth (16 frames). Higher: cheaper, but moving reflections lag and smear longer, and
	/// reflections just come into view start blockier.
	[Export(PropertyHint.Range, "2,4,1")] public int ReflectionTemporalSpread = 2;
	/// Surfaces a reflection ray hits along its path. 1: a mirror seen in a mirror shows the GI's light from
	/// its mirror direction instead of its own reflection. 2+: it shows its own reflection (any surface up to
	/// ReflectionMaxRoughness, weighted by its metallic / Fresnel), and so on. Each extra bounce costs only
	/// where a reflection lands on another smooth surface; a level of all-mirror walls pays it everywhere.
	[Export(PropertyHint.Range, "1,4,1")] public int ReflectionBounces = 2;
	[ExportSubgroup("Traced surfaces")]
	/// The colour traced rays (bounce light and reflections) see on a textured mesh. Average: one colour per
	/// mesh surface, its albedo colour x the texture's average. Per Triangle: the texture averaged over each
	/// triangle - clothing, skin and hair get their own colours on detailed meshes, big flat surfaces don't
	/// change. Texture: the texture itself at the hit point, at a mip level matching the ray's width (sharp
	/// in mirror-like reflections, soft in the GI). Per Triangle and Texture keep the albedo textures in video
	/// memory (TracedTextureSize). Boxes and terrains always use their average colour.
	[Export] public TracedTextureMode TracedTextures = TracedTextureMode.PerTriangle;
	/// Per Triangle / Texture: each albedo texture is kept at this size (pixels per side, power of two) with its
	/// mipmaps: 256 = 0.35 MB per texture. Bigger: sharper textures in close reflections.
	[Export(PropertyHint.Range, "32,2048,1")] public int TracedTextureSize = 256;
	/// Texture: softens the traced textures by this many mip levels (each one halves their detail). 0 = as sharp
	/// as the ray's width allows; 2-4 = smooth colour regions without Per Triangle's steps between triangles.
	[Export(PropertyHint.Range, "0,8,0.25")] public float TracedTextureBlur = 0f;
	/// Traced meshes are shaded with their vertex normals blended across each triangle, like the rendered
	/// meshes, instead of each triangle's flat normal: curved surfaces (characters) stop looking faceted
	/// in reflections and bounce light. Boxes and terrains are unaffected.
	[Export] public bool SmoothTracedNormals = true;
	[ExportSubgroup("Shading")]
	/// Shading offsets along the normal / towards the viewer, in units of the region's level-0 spacing.
	/// Keep them below half the thinnest wall's thickness.
	[Export(PropertyHint.Range, "0,0.5,0.01")] public float NormalBias = 0.13f;
	[Export(PropertyHint.Range, "0,0.5,0.01")] public float ViewBias = 0.25f;
	/// Bounce light at ray hits comes from the base (lowest-priority) region containing the hit, so the
	/// multi-bounce loop is the same everywhere and overlapping fine regions don't come out brighter.
	/// Off = from the highest-priority region (more detail in bounces, but regions can disagree).
	[Export] public bool BounceFromBaseRegion = true;
	[ExportGroup("Skeleton meshes")]
	/// Skeleton meshes block and bounce light into the probes. Off = they only receive GI:
	/// the probes never see them, so nothing flickers around them as they move (a probe's few rays
	/// switch between wall and limb in single steps) and animating them costs no GI updates; their
	/// direct shadows still come from the engine's shadow maps. Reflections show them either way.
	/// Can be switched at runtime.
	[Export]
	public bool SkeletonMeshesAffectGi
	{
		get => _skeletonMeshesAffectGi;
		set
		{
			if (_skeletonMeshesAffectGi == value)
				return;
			_skeletonMeshesAffectGi = value;
			_structureChanged = true; // the traced set changes
			_snapFrame = ulong.MaxValue;
		}
	}
	/// With SkeletonMeshesAffectGi off: how strongly skeleton meshes darken the GI on nearby surfaces (feet on the
	/// floor, a shoulder against a wall). Each traced bone piece acts as a capsule whose analytic
	/// occlusion is applied in the material shader, so it moves smoothly with the pose. 0 = none.
	[Export(PropertyHint.Range, "0,1.5,0.05")] public float SkeletonMeshOcclusion = 1f;
	/// Capsule radius as a fraction of a bone piece's box (the boxes bound the limb loosely).
	[Export(PropertyHint.Range, "0.3,1.2,0.05")] public float SkeletonMeshOcclusionRadius = 0.75f;
	/// Probe rays ignore skeleton mesh hits closer than this, in probe spacings. A probe a few
	/// cm from a sunlit hand sees mostly skin and would paint that colour over its whole cell of wall,
	/// blinking as the hand passes from probe to probe. Farther hits still block and bounce light.
	/// 0 = skeleton meshes count at any distance; 1 = they only affect probes a full spacing away.
	[Export(PropertyHint.Range, "0,1.5,0.05")] public float SkeletonMeshClearance = 0.5f;
	/// Skeleton meshes only update bricks within this distance (m) of where they moved, for
	/// their own change and their shadows. A person changes the light of nearby walls and floor, not of a
	/// room 20 m away; a larger reach keeps far more of the level awake while they animate.
	[Export(PropertyHint.Range, "0.5,30,0.5,or_greater")] public float SkeletonMeshReach = 4f;
	/// Probes stay on within this distance (m) of skeleton meshes wherever they are - also in
	/// open air past KeepAboveFloor (jumping, climbing, flying) - so they keep their own volume's light
	/// instead of falling back to a coarser one. The kept area follows them in steps of about this size.
	/// 0 = off.
	[Export(PropertyHint.Range, "0,3,0.1,or_greater,suffix:m")] public float SkeletonMeshProbeMargin = 1f;
	/// Skinned meshes are traced as one rigid piece per bone. Bones whose piece is smaller than this (m,
	/// longest side, at load) are merged into their parent when the parent has geometry of its own in the
	/// same mesh - fingers into the hand, face bones into the head - so a skeleton mesh needs far fewer
	/// pieces. 0 = one piece per weighted bone.
	[Export(PropertyHint.Range, "0,1,0.01,or_greater,suffix:m")] public float MinBonePieceSize = 0.3f;
	/// Also merge every leaf bone (no child bones: finger tips, toes, eyes, lips, twist bones like
	/// ROT_Forearm) into its parent, whatever its size. Off = leaves only merge when below MinBonePieceSize.
	/// Careful with rigs whose head or a held prop hangs off a leaf bone: it would then follow the parent.
	[Export] public bool MergeLeafBones = false;
	/// Scale of every skinned piece's traced shape, about the piece's own centre, applied to its triangles
	/// before its BVH is built: below 1 the traced character is slimmer than the drawn one (less
	/// self-shadowing and darkening of nearby walls, gaps at the joints), above 1 bulkier. 1 = as drawn.
	/// Changing it rebuilds the skeleton meshes' BVHs (a moment of work per mesh).
	[Export(PropertyHint.Range, "0.5,1.5,0.01")] public float SkinnedTraceScale = 1f;
	/// Joints (knees, elbows, shoulders): a triangle goes to the bone with the most weight on it, and a
	/// triangle with at least this share of its weight on another bone also goes to a joint piece that
	/// follows a blend of the two bones (as skinning does), so bending the joint doesn't open a hole.
	/// Lower = wider joint regions, more triangles. 0 = off (one bone per triangle). Changing it rebuilds
	/// the BVHs, as SkinnedTraceScale.
	[Export(PropertyHint.Range, "0,0.5,0.01")] public float SkinnedJointOverlap = 0.2f;
	/// Extra scale of the skinned pieces' traced shape along the bone (the bone's own Y axis, which points
	/// to its child in glTF / Blender rigs), on top of SkinnedTraceScale, about the piece's centre. Below 1
	/// shortens limbs (gaps at the joints) without thinning them; above 1 lengthens them so pieces
	/// overlap at the joints. 1 = as drawn. Changing it rebuilds the BVHs, as SkinnedTraceScale.
	[Export(PropertyHint.Range, "0.5,1.5,0.01")] public float SkinnedTraceLength = 1f;
	/// Skinned pieces take their bone poses every this many frames (1 = every frame). Everything traced -
	/// GPU geometry, RC change detection, the debug view - uses the same paced transforms (the GI's own
	/// updates for them are paced by MovingUpdateRate); higher = less CPU work per frame, the indirect
	/// shadow lags slightly in fast motion.
	[Export(PropertyHint.Range, "1,15")] public int SkinnedUpdateInterval = 3;
	[ExportGroup("Dynamic")]
	/// Lights flagged as moving (group "rcgi_dynamic", or metadata rcgi_dynamic = true; a flashlight, a
	/// headlamp). Off (default): the probes never see them; their bounce light is drawn straight from a few
	/// points where their light lands (DynamicLightBounceRays per light, traced every frame), so it follows
	/// the light at once and smoothly, at no probe cost. One bounce, unshadowed, opaque surfaces only, at
	/// most 4 lights (the nearest to the camera). On: the probes are relit for them as they move
	/// (DynamicLightReach, DynamicLightStep, DynamicLightTurn, DynamicLightMaxWait): every bounce and
	/// shadowed, but it lags and updates in patches.
	[Export]
	public bool DynamicLightsInProbes
	{
		get => _dynamicLightsInProbes;
		set
		{
			if (_dynamicLightsInProbes == value)
				return;
			_dynamicLightsInProbes = value;
			_snapFrame = ulong.MaxValue;
		}
	}
	private bool _dynamicLightsInProbes;
	/// With DynamicLightsInProbes off: rays traced from each moving light every frame (a power of 2: other
	/// numbers set from code are rounded down to one). More = smoother bounce and less flicker near small
	/// things, a little more GPU time.
	[Export(PropertyHint.Enum, "16:16,32:32,64:64,128:128,256:256")] public int DynamicLightBounceRays = 256;
	/// With DynamicLightsInProbes off: how bright the moving lights' bounce is (1 = physically matched).
	[Export(PropertyHint.Range, "0,4,0.05,or_greater")] public float DynamicLightBounce = 1f;
	/// With DynamicLightsInProbes off: how long (s) the moving lights' bounce takes to catch up (the time
	/// to go ~63% of the way). Eased in place, per point on screen: where the light leaves it fades out,
	/// where it arrives it fades in (nothing slides along). Needs GiResolution 2 or more. 0 = at once.
	[Export(PropertyHint.Range, "0,1,0.01,or_greater,suffix:s")] public float DynamicLightBounceBlend = 0.1f;
	private ulong _dynBlendUsec;
	/// Lights flagged as moving (group "rcgi_dynamic", or metadata rcgi_dynamic = true; e.g. a flashlight) only
	/// update bricks within this distance (m) of the space they light when they move or turn, instead of
	/// every brick whose rays could reach it: their bounce light keeps up near the player rather than
	/// the whole region relighting every frame. Switching one on / off or changing its colour or energy
	/// still updates everything it reaches. Spot lights (flagged or not) only update around their cone.
	[Export(PropertyHint.Range, "0.5,30,0.5,or_greater")] public float DynamicLightReach = 6f;
	/// Moving lights as the GI sees them are held still and moved in steps: once a light has moved this far
	/// (m) or turned DynamicLightTurn from where the GI last had it, and the relight for the last step is
	/// done. Every probe then shows the same light position - a light moving every frame (a headlamp on a
	/// walking body) otherwise leaves a patchwork of bricks relit for different positions. Larger = fewer,
	/// bigger steps in the bounce light. 0 = follow every frame.
	[Export(PropertyHint.Range, "0,2,0.05,or_greater,suffix:m")] public float DynamicLightStep = 0.25f;
	[Export(PropertyHint.Range, "0,45,0.5,or_greater,suffix:°")] public float DynamicLightTurn = 5f;
	/// Longest a step waits (s) for the previous relight to finish (it never does while something else
	/// keeps moving: a door, another moving light).
	[Export(PropertyHint.Range, "0,2,0.05,or_greater,suffix:s")] public float DynamicLightMaxWait = 0.5f;
	/// Moving objects smaller than this (m, longest side of the area they moved through) only wake bricks
	/// within SmallObjectReach x their size, for their own change and their shadows. A person barely
	/// changes what a probe 30 m away sees, and the coarse levels' unlimited reach would otherwise wake
	/// the whole scene every frame they move. Bigger objects (doors, platforms) keep full reach.
	[Export(PropertyHint.Range, "0,10,0.1,or_greater")] public float SmallObjectSize = 2.5f;
	[Export(PropertyHint.Range, "1,40,0.5,or_greater")] public float SmallObjectReach = 12f;
	/// Probes stay on within this distance (m) of objects while they move (doors, platforms, a spinning
	/// block), also in open air where none would be, and for a few seconds after the object left, so
	/// something that keeps coming back keeps them. Without it, a moving object's surfaces away from the
	/// floor and walls get darker, blotchy light. 0 = off.
	[Export(PropertyHint.Range, "0,3,0.1,or_greater,suffix:m")] public float MovingProbeMargin = 1f;
	/// Moving objects (boxes and meshes, not skeleton meshes or glowing objects) block and bounce light into
	/// the probes while they move. Off = while an object moves faster than MovingObjectDynamicSpeed,
	/// MovingObjectDynamicTurnSpeed or MovingObjectDynamicScaleSpeed, and until it has been slower than
	/// that for MovingObjectSettleTime, it only receives GI: the probes, their visibility
	/// and probe placement don't see it (nothing goes stale behind it, so no dark spots on or around it, and
	/// moving costs no GI updates) and it darkens what is near it as a box (MovingObjectOcclusion). Slower
	/// moves (a door) stay in the GI. Sound always hears it where it is. Once it settles it is
	/// traced where it stopped. Reflections see it either way. Nodes in
	/// the group "rcgi_moving_gi" (or under one) always affect the GI while they move.
	[Export]
	public bool MovingObjectsAffectGi
	{
		get => _movingObjectsAffectGi;
		set
		{
			if (_movingObjectsAffectGi == value)
				return;
			_movingObjectsAffectGi = value;
			_snapFrame = ulong.MaxValue;
		}
	}
	private volatile bool _movingObjectsAffectGi;
	/// With MovingObjectsAffectGi off: how long (s) a fast object has to be slower than the
	/// MovingObjectDynamic* speeds (or stand still) before the GI traces it again. Shorter = it blocks light
	/// again sooner after it slows down; longer = fewer re-traces when it slows down only for a moment.
	[Export(PropertyHint.Range, "0.1,5,0.1,or_greater,suffix:s")] public float MovingObjectSettleTime = 0.2f;
	/// With MovingObjectsAffectGi off: an object moving faster than this (m/s) stops blocking light in the GI
	/// (see MovingObjectsAffectGi). Slower ones (doors, lifts) stay in it: the GI keeps up with them.
	[Export(PropertyHint.Range, "0,20,0.1,or_greater,suffix:m/s")] public float MovingObjectDynamicSpeed = 3f;
	/// With MovingObjectsAffectGi off: the same for turning, degrees per second (a fan, a spinning block).
	[Export(PropertyHint.Range, "0,720,1,or_greater,suffix:°/s")] public float MovingObjectDynamicTurnSpeed = 120f;
	/// With MovingObjectsAffectGi off: the same for growing or shrinking, times its size per second (1 = it
	/// doubles or halves in a second).
	[Export(PropertyHint.Range, "0,10,0.05,or_greater")] public float MovingObjectDynamicScaleSpeed = 1f;
	/// With MovingObjectsAffectGi off: loose physics objects (meshes under a RigidBody3D) up to this size (m,
	/// longest side of the whole body) never block or bounce light in the GI, moving or lying still. Cans,
	/// bottles, bricks, boxes: they hardly change the light, but each one pushed around re-traced the probes near
	/// it, and again where it stopped - a kicked heap of rubbish cost more than the rest of the frame. They
	/// receive GI, cast the lamps' shadows, and reflections and sound see them. Glowing objects and
	/// "rcgi_moving_gi" ones stay in the GI. 0 = off.
	[Export(PropertyHint.Range, "0,5,0.05,or_greater,suffix:m")] public float LooseObjectSize = 1.3f;
	/// With MovingObjectsAffectGi off: how strongly a moving object darkens the GI on surfaces near it (the
	/// floor under it, a wall it passes), as an analytic box occluder applied in the material shader.
	/// 0 = none.
	[Export(PropertyHint.Range, "0,1.5,0.05")] public float MovingObjectOcclusion = 1f;
	/// While static geometry moves (doors, objects, glass, glowing things - not skeleton meshes), the probes
	/// around it are placed again at most this often (s), so they follow it as it moves; the first change
	/// after a quiet spell is picked up right away. Longer = less work while things move; 0 = every frame
	/// (as fast as the placement worker keeps up).
	[Export(PropertyHint.Range, "0,5,0.05,or_greater,suffix:s")] public float ProbeUpdateInterval = 0.25f;
	/// SettleUpdates for changes that only come from things that move (skeleton meshes, moving objects while
	/// they move, moving lights). 1 = only the bricks they
	/// marked update; each step more also re-lights the bricks within BounceWakeDistance of the last ones,
	/// so with 4 an animating skeleton mesh kept the whole level re-tracing for a small indirect effect.
	[Export(PropertyHint.Range, "1,16")] public int MovingSettleUpdates = 1;
	/// How many times per second the GI catches up with things that move (skeleton meshes, moving objects
	/// while they move, moving lights), each time within RayBudget / MergeBudget (skeleton meshes: within
	/// SkeletonMeshRayBudget / SkeletonMeshMergeBudget); the frames between pay nothing for them. Their cost
	/// per second is then the same at 60 or 600 fps instead of a fixed share of every frame. Higher = their
	/// indirect light and shadows follow more closely, at more cost; when the game runs below this rate,
	/// every frame updates. Where a moving object stops is caught up with at once. 0 = every frame.
	[Export(PropertyHint.Range, "0,120,1,or_greater,suffix:Hz")] public float MovingUpdateRate = 30f;
	/// Lighting that appears while moving - ground a camera volume scrolls onto, a volume loading in,
	/// probes coming on around something that moved - fades in over this time (s) instead of popping:
	/// it blends from what lit the spot before (a coarser volume, the neighbouring probes). 0 = at once.
	[Export(PropertyHint.Range, "0,3,0.05,or_greater,suffix:s")] public float FadeInTime = 0.5f;
	[ExportGroup("Shadows")]
	/// Godot's own (direct-light) shadows, which the GI doesn't use (it traces its own): shadow atlas size
	/// and layout, filter quality, per-lamp blur / bias / opacity overrides, and a limit on how many lamps
	/// cast shadows at once (the nearest keep them). Live: edit while the game runs (Remote scene tree) to
	/// compare. Also in the editor (its 3D viewports). Lamps whose shadows are off in the scene never get
	/// any; lamp overrides are undone before the scene is saved, so it keeps its own values (a lamp
	/// property edited while overridden becomes that lamp's own value).
	/// Off = everything goes back to the scene's / project's settings.
	[Export] public bool OverrideShadows = true;
	[ExportSubgroup("Omni / spot shadow atlas")]
	/// Size (px) of the texture all omni and spot shadows share (project default 4096). Bigger = sharper
	/// lamp shadows, more VRAM (8192 = 256 MB at 32 bits, half that at 16) and slower shadow lookups: in the
	/// lab 8192 cost 3-8% more frame time than 4096 for shadows that looked the same.
	[Export(PropertyHint.Enum, "1024:1024,2048:2048,4096:4096,8192:8192,16384:16384")] public int ShadowAtlasSize = 4096;
	/// 16-bit depth for the atlas: half the memory and bandwidth, slightly more shadow acne.
	[Export] public bool ShadowAtlas16Bits = true;
	/// The atlas is split into 4 quadrants, each into this many equal slots. Lamps covering the most
	/// screen take the biggest free slot, so few slots in quadrant 0 means big, sharp shadows for the
	/// nearest lamps; the many-slot quadrants hold the far ones. Godot's default is 2 / 4 / 16 / 64.
	[Export] public ShadowAtlasSlots ShadowAtlasQuadrant0 = ShadowAtlasSlots.One;
	[Export] public ShadowAtlasSlots ShadowAtlasQuadrant1 = ShadowAtlasSlots.Four;
	[Export] public ShadowAtlasSlots ShadowAtlasQuadrant2 = ShadowAtlasSlots.Sixteen;
	[Export] public ShadowAtlasSlots ShadowAtlasQuadrant3 = ShadowAtlasSlots.SixtyFour;
	/// Edge filtering of omni / spot shadows. Hard = pixelated edges; higher soft levels hide the atlas
	/// resolution and take more samples (GPU cost).
	[Export] public ShadowFilterQuality LampShadowFilter = ShadowFilterQuality.SoftMedium;
	[ExportSubgroup("Sun shadows")]
	/// Size (px) of the sun's shadow map (project default 4096).
	[Export(PropertyHint.Enum, "1024:1024,2048:2048,4096:4096,8192:8192,16384:16384")] public int SunShadowSize = 4096;
	/// Edge filtering of the sun's shadows.
	[Export] public ShadowFilterQuality SunShadowFilter = ShadowFilterQuality.SoftMedium;
	[ExportSubgroup("Lamps")]
	/// The omni / spot lights to manage: everything below this node. Empty = every light in the scene
	/// (found wherever it is in the tree; lights added or removed at runtime are picked up).
	[Export] public NodePath ShadowLampsPath = "";
	/// Master switch for lamp shadows (quick A/B). The sun is not affected.
	[Export] public bool LampShadows = true;
	/// At most this many lamps cast shadows at once: the ones nearest the camera (distance to the edge of
	/// their range, so lamps whose light reaches the camera come first). Fewer shadowed lamps = bigger
	/// atlas slots each. 0 = no limit.
	[Export(PropertyHint.Range, "0,64")] public int MaxShadowedLamps = 0;
	/// Seconds between re-picking the nearest lamps (and picking up lamps added at runtime).
	[Export(PropertyHint.Range, "0.05,2,0.05")] public float ShadowUpdateInterval = 0.25f;
	/// Softens lamp shadow edges (Godot's shadow_blur; 1 = default). -1 = keep each lamp's own value.
	[Export(PropertyHint.Range, "-1,8,0.1")] public float ShadowBlur = -1f;
	/// Depth bias: higher removes shadow acne (striped self-shadowing) but detaches shadows from contact
	/// points (peter-panning). -1 = keep each lamp's own value.
	[Export(PropertyHint.Range, "-1,2,0.005")] public float ShadowBias = -1f;
	/// Bias along the surface normal: higher removes acne on slopes, too high leaves gaps near edges.
	/// -1 = keep each lamp's own value.
	[Export(PropertyHint.Range, "-1,10,0.05")] public float ShadowNormalBias = -1f;
	/// How dark lamp shadows are (1 = fully dark). -1 = keep each lamp's own value.
	[Export(PropertyHint.Range, "-1,1,0.01")] public float ShadowOpacity = -1f;
	/// Omni shadow projection. Cube is sharper and handles all directions evenly; dual paraboloid is
	/// cheaper but distorts and can show a seam. Keep = each lamp's own setting.
	[Export] public OmniShadowProjection OmniShadowMode = OmniShadowProjection.Keep;
	[ExportGroup("Audio")]
	/// AudioStreamPlayer3DRTA nodes (use them like AudioStreamPlayer3D) are traced through the scene the GI traces: walls
	/// and doors muffle them, they come from the doorway when they are in the next room, and every room has its
	/// echo. Works with the GI switched off too (GiEnabled). Off = they play like plain 3D sounds.
	/// What a surface does to sound follows from its material; the metadata sound_material (concrete, rock,
	/// wood, metal, glass, dirt, cloth) on a node or a material says otherwise.
	[Export] public bool RaytracedAudio = true;
	/// How many paths trace each sound; each level takes half the rays of the one above. Ultra is the reference;
	/// High and Medium come close (Medium a few dB off in the open); Low, for the weakest GPUs, muffles sounds behind
	/// doors and in the open more than it should. Can be changed while the game runs.
	[Export] public AudioRayQualityLevel AudioRayQuality = AudioRayQualityLevel.Ultra;
	/// Rays per frame for sound. The listener takes some every frame (Ultra 4,100, High 2,050, Medium 1,020, Low
	/// 510), every sound traced (Ultra 16,400, High 8,200, Medium 4,100, Low 2,060); when more play than fit, they take turns (at least one
	/// a frame, at most 16).
	[Export(PropertyHint.Range, "2000,256000,1000,or_greater")] public int AudioRayBudget = 80000;
	/// Sounds traced a frame: one, in turn (3 sounds playing: each every 3rd frame), as long as every playing sound
	/// gets its turn within this many frames; more when there are more sounds than frames (25 sounds over 10
	/// frames: 3 a frame). Never more than Audio Ray
	/// Budget allows. A sound that starts is traced at once. Higher = cheaper with many sounds, but a change (a door,
	/// walking past a corner) is heard later and eased over longer. 1 = as many every frame as the budget allows.
	[Export(PropertyHint.Range, "1,30")] public int AudioRaySpreadFrames = 1;
	/// How loud every room's echo is, times this: 1 = as the room's size and walls make it, 0 = no echo. The
	/// engine's reverb can't ring shorter than about 0.6 s, so short echoes (small or open places) are made
	/// quieter instead; raise this to hear more of them. Can be changed while the game runs (heard as the next
	/// answers come in).
	[Export(PropertyHint.Range, "0,10,0.05,or_greater")] public float AudioEchoStrength = 1f;
	[ExportGroup("Upscaling")]
	/// Renders the 3D below the window's resolution and scales it up (the UI stays sharp). Almost all of a
	/// frame's cost is per pixel, so this is the biggest single fps lever. Game only (not the editor's
	/// viewports). Measured at 2560x1440 (lab): native 2.7 ms; Fsr 0.77 2.1 ms, 0.67 1.7 ms - no visible
	/// loss in the lab; Fsr2 0.77 3.4 ms, 0.67 3.0 ms - its own pass (~1.5 ms at 1440p, temporal
	/// anti-aliasing included) costs more than the pixels it saves while frames are this cheap.
	/// Off = the project's Scaling 3D settings.
	[Export] public UpscaleMode Upscale = UpscaleMode.Bilinear;
	/// Share of the window's resolution (per axis) the 3D is rendered at: 0.77 = 59% of the pixels,
	/// 0.67 = 45%, 0.5 = 25%. Lower is faster and softer (more so on textured surfaces).
	[Export(PropertyHint.Range, "0.25,1,0.01")] public float RenderScale = 1f;
	/// FSR / FSR 2 sharpening: 0 = sharpest, 2 = none (Godot's default 0.2).
	[Export(PropertyHint.Range, "0,2,0.01")] public float FsrSharpness = 0.2f;
	[ExportGroup("Performance")]
	/// Rays traced per frame. Probes are updated in 4x4x4 bricks picked by priority until this is used up:
	/// bricks near a change (box, lamp, sun) first, then the most overdue ones.
	[Export(PropertyHint.Range, "50000,4000000,50000,or_greater")] public int RayBudget = 1_000_000;
	/// Probe directions re-merged per frame without re-tracing (levels below updated bricks). A top-level update re-merges its whole region; this
	/// spreads that over a few frames.
	[Export(PropertyHint.Range, "50000,4000000,50000,or_greater")] public int MergeBudget = 500_000;
	/// Most rays re-traced for skeleton meshes per MovingUpdateRate update, within RayBudget. An animating
	/// skeleton mesh changes the GI around it all the time; its updates beyond this wait for the next one
	/// (farther ones move up the longer they wait), so it costs at most this, MovingUpdateRate times per
	/// second. Moving objects have MovingObjectRayBudget, moving lights use RayBudget on those updates; doors
	/// stopping, lamps switching and other changes aren't paced.
	[Export(PropertyHint.Range, "10000,2000000,10000,or_greater")] public int SkeletonMeshRayBudget = 300_000;
	/// Most probe directions re-merged for skeleton meshes per MovingUpdateRate update, within MergeBudget
	/// (their changes re-merging into the levels below); beyond this they take more updates instead.
	[Export(PropertyHint.Range, "10000,2000000,10000,or_greater")] public int SkeletonMeshMergeBudget = 300_000;
	/// The same for moving objects (a door, a lift) while they move: the light nearest the camera follows
	/// first, the rest takes a few updates more. Where they stop is caught up with at once, within RayBudget.
	/// Higher = the light far from a door follows it sooner, and the frame rate drops more while it moves.
	[Export(PropertyHint.Range, "10000,2000000,10000,or_greater")] public int MovingObjectRayBudget = 300_000;
	[Export(PropertyHint.Range, "10000,2000000,10000,or_greater")] public int MovingObjectMergeBudget = 300_000;
	/// Level-0 probes "Generate RCGI volumes" aims for (over all the rooms it makes);
	/// probe spacing follows from the volume (never below 0.25 m). Set by Quality.
	[Export(PropertyHint.Range, "5000,500000,5000,or_greater")] public int AutoProbeBudget = 60000;
	/// Most mesh triangles traced at once (all mesh surfaces in use, ~112 bytes of GPU memory each with
	/// their BVH nodes). The GPU buffers grow with what is actually traced, up to this; a mesh that would
	/// go beyond it is lit but not traced.
	[Export(PropertyHint.Range, "262144,16777216,262144,or_greater")] public int TriangleCapacity = 4_194_304;
	/// Level-0 probes whose visibility map is (re)traced per frame.
	[Export(PropertyHint.Range, "256,65536,256,or_greater")] public int VisibilityProbesPerFrame = 8192;
	/// Merge-mask work per frame, in probe directions (links + parallax are cached and recomputed only at
	/// start and near boxes that moved).
	[Export(PropertyHint.Range, "16384,2097152,16384,or_greater")] public int MaskRaysPerFrame = 262144;
	/// RayBudget cost of a cached-hit update relative to a full trace (BVH traversal + shading):
	/// relight = one box test + direct light + bounce, bounce = one box test + bounce lookup.
	/// Tune from the trace timings: lower values let more cheap updates through per frame.
	[Export(PropertyHint.Range, "0.05,1")] public float RelightCost = 0.6f;
	[Export(PropertyHint.Range, "0.05,1")] public float BounceCost = 0.3f;
	/// Refresh period in frames per level near the camera (index = level; missing entries double the last).
	/// With SleepWhenSettled it only applies to awake bricks: a brick woken after sleeping is usually
	/// overdue already, so bounce generations run as fast as RayBudget allows.
	[Export(PropertyHint.TypeString, "2/1:1,64,1,or_greater")] public int[] UpdateIntervals = [1, 2, 4, 8]; // each entry a slider (int / range)
	/// A brick's target refresh period grows by its level's interval for every DistanceFalloff metres from
	/// the camera (with SleepWhenSettled: awake bricks only).
	[Export(PropertyHint.Range, "2,64,1,or_greater")] public float DistanceFalloff = 16f;
	/// Bricks outside the camera's view (and further than ViewNear) refresh this many times less often,
	/// and their changes queue behind the ones on screen: most of the budget goes to what is seen.
	/// Turning around shows GI up to that much staler for a moment. 1 = off (distance alone decides).
	[Export(PropertyHint.Range, "1,8,0.25,or_greater")] public float OffViewSlowdown = 2f;
	/// Bricks this close to the camera (m) count as in view whatever the direction: their probes light
	/// what is on screen right next to the camera.
	[Export(PropertyHint.Range, "0,32,0.5,or_greater,suffix:m")] public float ViewNear = 4f;
	/// Keep load-time results (mesh BVHs, probe placement) in user://rcgi_cache between runs: a level
	/// that didn't change starts faster (and so does a rebuild after an origin shift).
	/// Entries are keyed by everything they depend on, so edits just miss the cache.
	[Export] public bool UseDiskCache = true;
	/// Spreads the start over many frames: this many milliseconds of work a frame while the level loads, and the probes
	/// are placed on background threads. 0: everything at once, before the first frame. Until RCGI.LoadingScene is null
	/// again there is no GI, so keep something over the picture (and the game paused) meanwhile.
	[Export(PropertyHint.Range, "0,50,1,or_greater,suffix:ms")] public float LoadBudget;
	/// The same for meshes added while the game runs (a room streamed in): at most about this many milliseconds a frame
	/// for reading them and as much for their textures; once everything is there it joins the GI in one go. 0: all in
	/// the frame after they came.
	[Export(PropertyHint.Range, "0,20,0.5,or_greater,suffix:ms")] public float AddBudget;
	[ExportGroup("Advanced")]
	// Everything here can change while the game runs, except "Probe layout" (read when the scene starts).
	[ExportSubgroup("Probe layout (startup)")]
	/// Cascade levels per region.
	[Export(PropertyHint.Range, "2,6")] public int Cascades = 4;
	/// Level-0 octahedral direction resolution per side (4 = 16 directions). Each level doubles it. Set by Quality.
	[Export(PropertyHint.Range, "2,8")] public int DirectionResolution = 4;
	/// Level-0 ray length, in level-0 spacings of the region (keep >= 1).
	[Export(PropertyHint.Range, "0.5,4,0.05,or_greater")] public float IntervalFactor = 1f;
	/// Interval growth per level (4 reaches far with few levels; 2 is closer to the penumbra condition).
	[Export(PropertyHint.Range, "1.5,8,0.25,or_greater")] public float IntervalScale = 4f;
	/// Directions per side of each level-0 probe's visibility map (12 = 144 short rays per probe). Set by Quality.
	[Export(PropertyHint.Range, "4,32")] public int VisibilityResolution = 12;
	/// Desired free space around a level-0 probe, in spacings (capped at 0.5 m).
	[Export(PropertyHint.Range, "0,0.5")] public float Clearance = 0.2f;
	/// How far a level-0 probe may be moved out of geometry, in spacings per axis.
	[Export(PropertyHint.Range, "0,0.49")] public float MaxRelocation = 0.45f;
	/// Level-0 probes farther than this x (spacing diagonal) from every surface are disabled.
	[Export(PropertyHint.Range, "0,4,0.05,or_greater")] public float FarFromSurface = 1.25f;
	/// Free space level-0 probes keep around glowing surfaces (light strips, screens), in spacings (and at
	/// most 1 m). A probe right next to one sees it as enormously bright and spreads that over its whole
	/// cell: a blocky halo around the light, which comes and goes with where the probe grid happens to fall.
	[Export(PropertyHint.Range, "0,0.49")] public float EmissiveClearance = 0.35f;
	/// Exception to FarFromSurface: open-air probes up to this height (m) above the surface straight below them
	/// stay enabled, so moving objects (skeleton meshes) have probes around them anywhere they can walk.
	/// 0 = disable all open-air probes.
	[Export(PropertyHint.Range, "0,10,0.1,or_greater,suffix:m")] public float KeepAboveFloor = 2.5f;
	/// Probes inside geometry or closer to it than Clearance: Push = moved to the nearest clear spot within
	/// MaxRelocation (more usable probes near walls and objects), Turn Off = just disabled (probes stay on
	/// their grid; the neighbours cover the gap). Applies when the scene starts and when probes are placed
	/// again around something that moved.
	[Export] public ProbesInGeometryMode ProbesInGeometry = ProbesInGeometryMode.Push;
	[ExportSubgroup("Settling")]
	/// Settled RC bricks sleep: they are re-traced only when something near them changes, and then for
	/// SettleUpdates bounce generations that spread the change outward, one hop per update - and after
	/// that for as long as their light still changes by more than SettleThreshold per update. Levels below
	/// an updated brick are re-merged (no re-trace) within MergeBudget.
	/// Off = every brick is refreshed on its UpdateIntervals period forever.
	[Export] public bool SleepWhenSettled = true;
	/// Bounce generations after a change: a changed brick wakes the bricks that see its probes with one
	/// generation less, and so on. Higher = multi-bounce light travels further after a change.
	[Export(PropertyHint.Range, "1,16")] public int SettleUpdates = 4;
	/// With SleepWhenSettled: a brick whose stored light is still further than this fraction from what
	/// its latest update computed stays awake, with the bricks that see it (they bounce its light), so
	/// multi-bounce light converges fully before it sleeps (else a big change - hiding a
	/// coloured glass block in front of a lamp - left part of the old light behind). Lower = more exact,
	/// more updates after a change (below ~0.003 the 16-bit irradiance never quite settles); 0 = off (only
	/// the fixed SettleUpdates generations: fast, but large changes stop part-way).
	[Export(PropertyHint.Range, "0,0.05,0.0005")] public float SettleThreshold = 0.005f;
	/// Bounce wake-ups only reach bricks this close (m) to an updated level-0 brick (and within their
	/// level's ray reach): bounce light from a small change fades quickly with distance.
	[Export(PropertyHint.Range, "0,32,0.5,or_greater")] public float BounceWakeDistance = 8f;
	[ExportSubgroup("Leak prevention")]
	/// Per-probe visibility test at shading (rejects probes behind walls).
	[Export] public bool UseVisibility = true;
	/// Shading tests the 2x2 visibility-map texels around each probe direction and blends them, so a
	/// probe fades in and out softly around thin occluders. Off = only the nearest texel: ~25% cheaper GI
	/// shading, but light can end in a hard line next to thin objects (a screen on a desk).
	[Export] public bool SmoothVisibility = true;
	/// Visibility map ray length, in level-0 spacings (must cover probe-to-point distances, ~1.75).
	/// Changing it re-traces the visibility maps.
	[Export(PropertyHint.Range, "1,4,0.05")] public float VisibilityRange = 2f;
	/// Ignore upper probes behind walls when merging.
	[Export] public bool UseMergeLinks = true;
	/// Per-direction parallax check when merging (blocks light from behind walls that the probe-to-probe
	/// check misses). Masks are cached, so this costs nothing per frame.
	[Export] public bool UseMergeParallax = true;
	/// Levels (from 0) that get the parallax check; 2 = merges into levels 0 and 1.
	/// Merging happens into levels 0..Cascades-2, so Cascades - 1 checks every merge; -1 (default) = that,
	/// whatever Cascades is. Leaving the upper merges unchecked leaks light through thin roofs and walls:
	/// their coarse probes can sit outside, and a fine volume (0.5 m) came out over twice as bright
	/// indoors as a 1 m one.
	[Export(PropertyHint.Range, "-1,6")] public int MergeParallaxCascades = -1;
	/// Probe counts as inside geometry when more than this fraction of its level-0 rays start inside a box.
	[Export(PropertyHint.Range, "0,1,0.01")] public float BackfaceThreshold = 0.25f;
	[ExportGroup("Debug")]
	/// Debug view of the level materials: GI only = just the GI (indirect) light, without direct light;
	/// Region map = which volume shades each point (blend bands show as gradients); Contact shadow mask =
	/// what contact shadows take from the 4 lights they cover (red, green, blue; the 4th dims all).
	[Export(PropertyHint.Enum, "Off,GI only,Region map,Contact shadow mask")]
	public int DebugView
	{
		get => _debugView;
		set
		{
			_debugView = value;
			SetMaterialParam(RCGISN.rcgi_debug, value);
		}
	}
	/// Draws every probe of the bricks that have storage (4x4x4 probes each) as a small solid cube in its
	/// brick's state colour, in the game and in the editor preview: level 0 only, or every cascade level.
	/// Level 0: green = asleep, orange = awake (waiting for updates), white = updated just now,
	/// magenta = added while running (probes came on where none were at load). Coarser levels: smaller
	/// blue cubes, darker the coarser.
	[Export] public ShowBricksMode ShowBricks = ShowBricksMode.Off;
	/// Draws every traced mesh piece as a wireframe of its box, where the GI tracer has it: one box per
	/// bone for skeleton meshes (colour per bone), per surface for other meshes. On top of everything, in
	/// the game and the editor preview.
	[Export] public bool ShowBoneBoxes;
	/// Draws each camera volume (Camera Volume) where it is now - they scroll with the
	/// camera - as a translucent box with solid edges, one colour per level: finest cyan, then yellow,
	/// magenta, green... In the game and the editor preview.
	[Export] public bool ShowCameraVolumes;
	/// Shows the frame rate in the top right corner of the game window (not in the editor), refreshed
	/// every 100 ms.
	[Export] public bool ShowFps;
	/// Prints info to the console: scene and probe counts, memory use, streaming, editor preview on/off.
	/// Off: the GI prints nothing (warnings and errors still show).
	[Export]
	public bool PrintInfo
	{
		get => _printInfo;
		set => RCGILog.Enabled = _printInfo = value;
	}
	private bool _printInfo;

	public enum QualityLevel { Low, Medium, High, Ultra, Custom }
	public enum AudioRayQualityLevel { Low, Medium, High, Ultra }

	/// The Radiance Cascades manager this node drives (created at start unless the scene has one).
	[ExportGroup("")] // ends the groups above
	public RCGIManager Rc { get; private set; }

	public struct BoxSource
	{
		public bool Alive; // false: free slot (removed node), parked where nothing can hit it
		public MeshInstance3D Node;
		public Vector3 Size;
		public Color Albedo; // linear
		public Color Emission; // linear, without energy
		public float EmissionEnergy;
		public ShaderMaterial Material;
		/// Transparent material: traced in the transparent BVH, tints light by Transmit instead of
		/// blocking it (rcgi_geometry transmittance).
		public bool Transparent;
		public Color Transmit;
		public float Coverage; // transparent: its alpha (how much of its own colour reflections see)
		public uint Spec; // SurfaceSpec: roughness / metallic for reflection bounces
		/// In the group rcgi_moving_gi (or under one): affects the GI while it moves (MovingObjectsAffectGi).
		public bool MovesGi;
		public float LooseSize; // the size (m) of the RigidBody3D it is part of, 0 = none (LooseObjectSize)
	}

	/// One traced surface of a non-box MeshInstance3D, or (skinned meshes) the part of a surface that
	/// follows one bone.
	public struct MeshSource
	{
		public bool Alive; // false: free slot (removed node), parked where nothing can hit it
		public MeshInstance3D Node;
		public int Surface;
		public RCGIMeshBlas Blas;
		public Skeleton3D Skeleton; // skinned: the BVH is in bone space and follows Bone's pose
		public int Bone;
		/// Open geometry: hitting a triangle from behind is a normal hit, not "inside the mesh". Set for
		/// skinned meshes (clothing has openings, the per-bone split cuts every mesh open) and for nodes
		/// with the metadata rcgi_two_sided = true.
		public bool TwoSided;
		/// Seen only by reflection rays (rcgi_geometry MESH_REFLECT_ONLY): hair cards and eyelashes on skeleton
		/// meshes, which the GI's rays skip, and deformed skeleton meshes (Deform).
		public bool ReflectOnly;
		/// Not seen by reflection rays (rcgi_geometry MESH_NO_REFLECT): rigid bone pieces of a skinned surface
		/// that reflections see deformed instead.
		public bool NoReflect;
		/// A skinned surface as a whole, deformed every frame on the GPU (rcgi_deform.comp) for reflections:
		/// its BVH (its own copy) is in mesh space, placed at the node's transform. Null for everything else.
		public DeformInfo Deform;
		public Color Albedo; // linear
		public Color Emission; // linear, without energy
		public float EmissionEnergy;
		public ShaderMaterial Material;
		/// First of its hit ids (AllocHitRange): fixed while it lives, so RC's cached hits stay valid.
		public int HitBase;
		public bool Transparent; // see BoxSource
		public Color Transmit;
		public float Coverage;
		/// Alpha scissor / hash (and hair cards) with an albedo texture: traced as opaque with the texture's
		/// holes cut out (rcgi_geometry MESH_ALPHA_TEST) once its texture layer exists (TracedAlphaTest);
		/// until then (or if it can't be read) as glass of its average alpha.
		public bool AlphaTest;
		public float AlphaCut; // alpha below which a texel is a hole
		public bool MovesGi; // see BoxSource
		public float LooseSize; // see BoxSource
		public TracedTexture Tex; // TracedTextures
		public uint Spec; // SurfaceSpec
	}

	private static bool TracedAlphaTest(in MeshSource m) => m.AlphaTest && m.Tex.Layer > 0;

	private static bool IsAlphaTested(BaseMaterial3D src) =>
		src.Transparency is BaseMaterial3D.TransparencyEnum.AlphaScissor or BaseMaterial3D.TransparencyEnum.AlphaHash;

	private static float AlphaCutOf(BaseMaterial3D src) =>
		src.Transparency == BaseMaterial3D.TransparencyEnum.AlphaScissor ? Mathf.Clamp(src.AlphaScissorThreshold, 0f, 1f) : 0.5f;

	// Mesh hit id pages (HitPageSize ids each) -> mesh slot. Allocated from the end and never moved (a
	// cached hit stays valid while its piece lives); when the id space runs out they're handed out again
	// to the live pieces only, and HitIdEpoch tells the GI that ids moved (it re-traces everything).
	private readonly List<int> _hitPages = [];
	private byte[] _hitPageData = new byte[4];
	private bool _hitPagesDirty = true;
	public int HitIdEpoch { get; private set; }
	public byte[] HitPageData { get { RefreshGeometry(); return _hitPageData; } }

	private bool AllocHitRange(int slot, int tris, out int hitBase)
	{
		const int maxPages = (int)(0x7FFFFFFFL / HitPageSize);
		int pages = Math.Max(1, (tris + HitPageSize - 1) / HitPageSize);
		if (_hitPages.Count + pages > maxPages)
		{
			_hitPages.Clear();
			for (int m = 0; m < _meshes.Count; m++)
				if (_meshes[m].Alive && m != slot)
				{
					MeshSource live = _meshes[m];
					live.HitBase = _hitPages.Count * HitPageSize;
					for (int p = Math.Max(1, (live.Blas.TriCount + HitPageSize - 1) / HitPageSize); p > 0; p--)
						_hitPages.Add(m);
					_meshes[m] = live;
				}
			HitIdEpoch++;
			_structureChanged = true;
			if (_hitPages.Count + pages > maxPages)
			{
				_hitPagesDirty = true;
				hitBase = 0;
				return false;
			}
		}
		hitBase = _hitPages.Count * HitPageSize;
		for (int p = 0; p < pages; p++)
			_hitPages.Add(slot);
		_hitPagesDirty = true;
		return true;
	}

	private struct Obb
	{
		public Vector3 Center;
		public Basis InvRotation;
		public Vector3 Half;
	}

	// Slot arrays: index = slot, dead slots kept (Alive = false) and reused from the free lists.
	private readonly List<BoxSource> _boxes = [];
	private readonly List<MeshSource> _meshes = [];
	private readonly Stack<int> _freeBoxes = new(), _freeMeshes = new();
	private readonly HashSet<MeshInstance3D> _tracked = [];
	private readonly HashSet<MeshInstance3D> _pendingAdd = [];
	/// MultiMeshInstance3D / GPUParticles3D nodes given GI materials (lit, never traced: RegisterLitOnly).
	private readonly HashSet<GeometryInstance3D> _litOnly = [];
	private readonly HashSet<GeometryInstance3D> _pendingLitOnly = [];
	private readonly HashSet<Light3D> _pendingLights = []; // omni / spot lights that entered the tree
	private bool _structureChangedValue;
	private bool _structureChanged
	{
		get => _structureChangedValue;
		set
		{
			_structureChangedValue = value;
			_soundPrimsDirty |= value; // what the primitives do to sound: the same slots (RCGI.RTA)
		}
	}
	private bool _initialCollect;
	private Node _level;
	private readonly List<byte> _blasNodeList = [], _triangleList = [];
	private readonly Dictionary<(Mesh, int), RCGIMeshBlas> _blasCache = [];
	private readonly Dictionary<(Mesh, int, Skin), Dictionary<int, RCGIMeshBlas>> _skinnedCache = [];
	// Skinned BVHs built with an older SkinnedTraceScale / Length / ReflectionHairReduction: freed by
	// ReclaimUnused once no piece uses them.
	private readonly List<Dictionary<int, RCGIMeshBlas>> _staleSkinned = [];
	private Vector4 _skinnedBuildSig = new(float.NaN, 0, 0, 0);
	/// Cache keys whose BVH didn't fit TriangleCapacity: not retried until some BVH loses its last user.
	private readonly HashSet<object> _noRoom = [];
	private readonly Dictionary<BaseMaterial3D, ShaderMaterial> _converted = [];
	private readonly Dictionary<ShaderMaterial, BaseMaterial3D> _sourceOf = [];
	private readonly Dictionary<StringName, Variant> _materialParams = [];
	private List<Obb> _sdfBoxes = [];
	private List<Obb> _sdfEmissive = [];
	// Transparent boxes / mesh bounds present at load (TransparentDistance).
	private List<Obb> _sdfTransparent = [];

	/// Distance to the nearest transparent surface present at load (box, or a mesh's bounding box), up
	/// to maxDistance. Probe placement keeps probes within reach of a surface switched on - glass counts
	/// for that (a glass object in mid-air had no probes around it: dark, sharp-edged patches), though not
	/// as solid. Thread-safe.
	public float TransparentDistance(Vector3 p, float maxDistance)
	{
		float best = maxDistance;
		foreach (Obb b in _sdfTransparent)
			best = MathF.Min(best, MathF.Abs(ObbDistance(b, p)));
		return best;
	}

	// Mesh pieces present at load, for probe placement (RCGIMeshSdf; like _sdfBoxes for boxes).
	private List<(MeshInstance3D Node, RCGIMeshBlas Blas, bool TwoSided, Transform3D Xf)> _sdfMeshSources = [];
	private RCGIMeshSdf _meshSdf = new([], [], []);

	/// After the initial collection (and origin shifts): the distance-query snapshot of the static mesh
	/// pieces. Glowing ones also join the emissive clearance boxes (their emitter parts).
	private void BuildMeshSdf() => RefreshPlacementGeometry();

	/// Probe placement's view of the static level (boxes, meshes, glowing parts, glass) from where things
	/// are now: at load, after an origin shift, and when the GI re-places probes around something that
	/// moved (RCGIManager.RePlace). New lists replace the old ones (a background layout may be reading
	/// those). Skeleton meshes are left out (they don't move probes).
	public void RefreshPlacementGeometry(bool buildSdf = true)
	{
		var boxes = new List<Obb>();
		var emissive = new List<Obb>();
		var emissiveBounds = new List<Aabb>();
		var transparent = new List<Obb>();
		var meshSources = new List<(MeshInstance3D, RCGIMeshBlas, bool, Transform3D)>();
		for (int bi = 0; bi < _boxes.Count; bi++)
		{
			BoxSource b = _boxes[bi];
			// Moving objects the GI leaves out (PrimDynamic) aren't solid for placement either: it would
			// keep them where they were when this ran.
			if (!b.Alive || !IsInstanceValid(b.Node) || PrimDynamic(bi) || PrimLoose(bi))
				continue;
			Transform3D t = b.Node.GlobalTransform;
			var obb = new Obb
			{
				Center = t.Origin,
				InvRotation = t.Basis.Orthonormalized().Transposed(),
				Half = t.Basis.Scale.Abs() * b.Size * 0.5f,
			};
			if (b.Transparent)
			{
				transparent.Add(obb);
				continue;
			}
			boxes.Add(obb);
			if (b.EmissionEnergy > 0f && b.Emission.R + b.Emission.G + b.Emission.B > 0f)
			{
				emissive.Add(obb);
				RCGIBoxBvh.BoxBounds(t * new Transform3D(Basis.FromScale(b.Size), Vector3.Zero), out Vector3 elo, out Vector3 ehi);
				emissiveBounds.Add(new Aabb(elo, ehi - elo));
			}
		}
		SyncSdfMeshData();
		ReadOnlySpan<byte> tris = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_sdfTris.AsSpan());
		for (int mi = 0; mi < _meshes.Count; mi++)
		{
			MeshSource m = _meshes[mi];
			if (!m.Alive || m.Skeleton != null || !IsInstanceValid(m.Node) || PrimDynamic(_boxes.Count + mi)
				|| PrimLoose(_boxes.Count + mi))
				continue;
			Transform3D t = m.Node.GlobalTransform;
			if (m.Transparent)
			{
				transparent.Add(new Obb
				{
					Center = t * ((m.Blas.Lo + m.Blas.Hi) * 0.5f),
					InvRotation = t.Basis.Orthonormalized().Transposed(),
					Half = t.Basis.Scale.Abs() * (m.Blas.Hi - m.Blas.Lo) * 0.5f,
				});
				continue;
			}
			meshSources.Add((m.Node, m.Blas, m.TwoSided, t));
			if (m.EmissionEnergy <= 0f || m.Emission.R + m.Emission.G + m.Emission.B <= 0f)
				continue;
			foreach (var (lo, hi, _) in m.Blas.EmitterParts(tris))
			{
				emissive.Add(new Obb
				{
					Center = t * ((lo + hi) * 0.5f),
					InvRotation = t.Basis.Orthonormalized().Transposed(),
					Half = t.Basis.Scale.Abs() * (hi - lo) * 0.5f,
				});
				emissiveBounds.Add(t * new Aabb(lo, hi - lo));
			}
		}
		lock (_sdfGridLock)
		{
			_sdfBoxes = boxes;
			_sdfEmissive = emissive;
			_sdfEmissiveBounds = emissiveBounds;
			_sdfTransparent = transparent;
			_sdfMeshSources = meshSources;
			_sdfGrid = null;
			_emissiveGrid = null;
		}
		if (buildSdf)
			RebuildMeshSdf(Vector3.Zero);
		_staticSignature = null;
	}

	// The meshes' BVH nodes and triangles as the distance field reads them, shared by every one built until
	// the meshes change (_blasEdits): a level's are 100 MB and more, too much to copy for each re-place.
	private float[] _sdfNodes = [], _sdfTris = [];
	private int _sdfEdits = -1;
	private readonly object _sdfMeshLock = new();

	/// New arrays when the meshes changed (a background layout may be reading the old ones).
	private void SyncSdfMeshData()
	{
		lock (_sdfMeshLock)
		{
			int edits = _blasEdits;
			if (_sdfEdits == edits)
				return;
			_sdfNodes = Floats(_blasNodeList);
			_sdfTris = Floats(_triangleList);
			_sdfEdits = edits;
		}
		static float[] Floats(List<byte> bytes) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
			System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes)).ToArray();
	}

	/// The mesh distance field from the lists RefreshPlacementGeometry(buildSdf: false) read: the costly
	/// part, which needs no scene tree access (a GI re-place builds it on its background task).
	public void BuildPlacementSdf() => RebuildMeshSdf(Vector3.Zero);

	private bool _meshSdfReported;

	private void RebuildMeshSdf(Vector3 shift)
	{
		var instances = new List<RCGIMeshSdf.Instance>();
		var groups = new Dictionary<MeshInstance3D, int>(); // one per mesh node: its surfaces are one mesh
		for (int i = 0; i < _sdfMeshSources.Count; i++)
		{
			var src = _sdfMeshSources[i];
			if (!groups.TryGetValue(src.Node, out int group))
				groups[src.Node] = group = groups.Count;
			Transform3D xf = src.Xf with { Origin = src.Xf.Origin + shift };
			_sdfMeshSources[i] = src with { Xf = xf };
			Vector3 scale = xf.Basis.Scale.Abs();
			instances.Add(new RCGIMeshSdf.Instance
			{
				WorldToLocal = xf.AffineInverse(),
				MinScale = Mathf.Max(Mathf.Min(scale.X, Mathf.Min(scale.Y, scale.Z)), 1e-4f),
				World = xf * new Aabb(src.Blas.Lo, src.Blas.Hi - src.Blas.Lo),
				NodeBase = src.Blas.NodeBase,
				TriBase = src.Blas.TriBase,
				TwoSided = src.TwoSided,
				Group = group,
			});
		}
		SyncSdfMeshData();
		_meshSdf = new RCGIMeshSdf(instances, _sdfNodes, _sdfTris);
		if (_meshSdf.Count > 0 && !_meshSdfReported)
		{
			_meshSdfReported = true;
			RCGILog.Info($"GI: probe placement sees {_meshSdf.Count} mesh pieces");
		}
	}
	private List<Aabb> _sdfEmissiveBounds = [];
	/// Glowing-box lookup: cell -> indices into Boxes (the list it was built from, kept with it so a
	/// background placement never pairs a grid with a newer list).
	private sealed class EmissiveGrid
	{
		public Dictionary<Vector3I, List<int>> Cells;
		public List<Obb> Boxes;
	}
	private volatile EmissiveGrid _emissiveGrid;
	private const float EmissiveGridCell = 1f, EmissiveGridReach = 1f; // m

	/// Distance from p to the nearest glowing box (as placed at load), capped at maxDistance (at most
	/// EmissiveGridReach). Thread-safe (the main thread may replace the geometry meanwhile).
	public float EmissiveDistance(Vector3 p, float maxDistance)
	{
		EmissiveGrid grid = _emissiveGrid ?? BuildEmissiveGrid();
		float best = MathF.Min(maxDistance, EmissiveGridReach);
		var cell = new Vector3I(Mathf.FloorToInt(p.X / EmissiveGridCell), Mathf.FloorToInt(p.Y / EmissiveGridCell),
			Mathf.FloorToInt(p.Z / EmissiveGridCell));
		if (grid.Cells.TryGetValue(cell, out List<int> list))
			foreach (int i in list)
				best = MathF.Min(best, ObbDistance(grid.Boxes[i], p));
		return best;
	}

	/// Cell -> glowing boxes within EmissiveGridReach of it.
	private EmissiveGrid BuildEmissiveGrid()
	{
		List<Obb> boxes;
		List<Aabb> bounds;
		lock (_sdfGridLock)
		{
			if (_emissiveGrid is EmissiveGrid built)
				return built;
			boxes = _sdfEmissive;
			bounds = _sdfEmissiveBounds;
		}
		var grid = new Dictionary<Vector3I, List<int>>();
		for (int i = 0; i < bounds.Count; i++)
		{
			Aabb b = bounds[i].Grow(EmissiveGridReach);
			Vector3I lo = (Vector3I)(b.Position / EmissiveGridCell).Floor(), hi = (Vector3I)(b.End / EmissiveGridCell).Floor();
			for (int z = lo.Z; z <= hi.Z; z++)
			for (int y = lo.Y; y <= hi.Y; y++)
			for (int x = lo.X; x <= hi.X; x++)
			{
				var c = new Vector3I(x, y, z);
				if (!grid.TryGetValue(c, out List<int> l))
					grid[c] = l = [];
				l.Add(i);
			}
		}
		var result = new EmissiveGrid { Cells = grid, Boxes = boxes };
		lock (_sdfGridLock)
		{
			// Keep it only if the geometry wasn't replaced while it was being built.
			if (_emissiveGrid == null && ReferenceEquals(boxes, _sdfEmissive))
				_emissiveGrid = result;
		}
		return result;
	}
	private readonly List<Light3D> _localLights = [];
	private readonly List<ShaderMaterial> _levelMaterials = [];

	/// Box slots (check Alive). Index = box slot = its hit id.
	public IReadOnlyList<BoxSource> Boxes => _boxes;
	/// Mesh piece slots (check Alive). Index = instance slot.
	public IReadOnlyList<MeshSource> Meshes => _meshes;
	/// Box slots + mesh slots: the top-level BVH's primitive index space (p < Boxes.Count = box p).
	public int PrimitiveCount => _boxes.Count + _meshes.Count;
	/// Mesh BVH nodes and triangles of every mesh surface traced so far (binding 20 / 21); only grows.
	/// GI managers re-upload when BlasVersion changes, into buffers sized from TriangleCapacity.
	/// Published from RefreshGeometry together with InstanceData, so a compaction that moves BVHs never
	/// reaches the GPU with instances still pointing at the old offsets.
	public byte[] BlasNodeData { get { RefreshGeometry(); return _blasNodeData; } }
	public byte[] TriangleData { get { RefreshGeometry(); return _triangleData; } }
	public int BlasVersion { get { RefreshGeometry(); return _blasVersion; } }
	private byte[] _blasNodeData = [], _triangleData = [];
	private int _blasVersion;
	/// The first bytes of BlasNodeData / TriangleData that this BlasVersion left as they were in the one before
	/// (meshes are added at the end): only what follows has to go to the GPU again.
	public int BlasNodesKept { get; private set; }
	public int TrianglesKept { get; private set; }
	private bool _blasCompacted; // ReclaimUnused moved things: nothing is where it was
	private bool _blasDirty;
	public IReadOnlyList<Light3D> LocalLights => _localLights;
	public IReadOnlyList<ShaderMaterial> LevelMaterials => _levelMaterials;
	public DirectionalLight3D Sun { get; private set; }
	public Godot.Environment Environment { get; private set; }

	public const int DebugOff = 0;
	public const int DebugGiOnly = 1;
	public const int DebugRegions = 2;
	public const int DebugContactShadows = 3; // contact shadow mask (RCGIContactShadows), lights 1-3 as r, g, b

	private int _debugView;

	private int _mode = ModeOff;
	/// What the level materials sample: ModeOff (engine ambient) or ModeRc.
	/// What the materials use: Mode, or engine ambient while GiEnabled is off.
	private int EffectiveMode => _giEnabled ? _mode : ModeOff;

	public int Mode
	{
		get => _mode;
		set
		{
			_mode = value;
			SetMaterialParam(RCGISN.rcgi_mode, EffectiveMode);
		}
	}

	/// Inspector: the options of Camera Volume / Level Volume only while those are on.
	public override void _ValidateProperty(Godot.Collections.Dictionary property)
	{
		string name = property["name"].AsString();
		bool hide = name switch
		{
			nameof(CameraVolumeSize) or nameof(CameraVolumeSpacing) or nameof(CameraVolumeLevels) or nameof(CameraVolumeSpacingScale)
				or nameof(CameraVolumePriority) => !CameraVolume,
			nameof(LevelVolumeSpacing) => !LevelVolume,
			_ => false,
		};
		if (hide)
			property["usage"] = (int)PropertyUsageFlags.NoEditor; // still saved
	}

	public override void _Ready()
	{
		RCGILog.Enabled = _printInfo; // the setter doesn't run when the scene keeps the default
		if (Engine.IsEditorHint() && !_isPreview)
			return; // in the editor the GI runs in a hidden preview copy (see ManagePreview)
		if (_off)
			return;
		// Empty paths: the level is this node's parent, the sun and environment the first ones found.
		_level = LevelPath.IsEmpty ? Room ?? GetParent() : PathBase.GetNodeOrNull(LevelPath);
		Sun = !SunPath.IsEmpty ? PathBase.GetNodeOrNull<DirectionalLight3D>(SunPath)
			: FindFirst<DirectionalLight3D>(_level) ?? FindFirst<DirectionalLight3D>();
		WorldEnvironment env = !WorldEnvironmentPath.IsEmpty ? PathBase.GetNodeOrNull<WorldEnvironment>(WorldEnvironmentPath)
			: FindFirst<WorldEnvironment>();
		Environment = env?.Environment ?? GetViewport()?.World3D?.Environment;
		if (_level == null)
			GD.PushWarning($"GI: level node '{LevelPath}' not found; only nodes in the \"{RCGISN.rcgi}\" group are traced.");
		RCGIDiskCache.Init(UseDiskCache);
		if (!_isPreview)
			MarkGameRunning();
		// The editor preview copy resolves paths from the node it copies (its parent).
		Node pathBase = _isPreview && GetParent() != null ? ((RCGI)GetParent()).PathBase : PathBase;
		foreach (NodePath path in TerrainMeshes)
			if (!path.IsEmpty && pathBase.GetNodeOrNull(path) is MeshInstance3D terrain)
				_terrainNodes.Add(terrain); // not metadata: in the editor preview that would be saved
			else if (!path.IsEmpty)
				GD.PushWarning($"GI: terrain mesh '{path}' not found.");
		if (BakeCsg && _level != null && !Engine.IsEditorHint())
			BakeCsgShapes(_level);
		if (LoadBudget > 0f && !_isPreview && !Engine.IsEditorHint())
		{
			ConnectTree(); // what comes from now on is registered once this is done
			BeginLoading();
			return;
		}
		long collectStart = System.Diagnostics.Stopwatch.GetTimestamp();
		_initialCollect = true;
		foreach ((MeshInstance3D mi, bool grouped) in MeshesToTrace())
			if (grouped || ShouldTrack(mi))
				Register(mi);
		foreach (GeometryInstance3D g in LitOnlyToTrack())
			RegisterLitOnly(g);
		_initialCollect = false;
		FinishBlasJobs(wait: true); // the BVHs were built in parallel; added in registration order
		BuildMeshSdf();
		ConnectTree();
		double collectMs = (System.Diagnostics.Stopwatch.GetTimestamp() - collectStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
		RCGILog.Info($"GI: scene collected in {collectMs:0} ms (mesh BVHs {_blasMs:0} ms, texture averages {_textureMs:0} ms)");
		StartGi();
	}

	private void ConnectTree()
	{
		// By method name, not C# events: in the editor a C# rebuild reloads the assembly, and a delegate
		// connection into the old one crashes the editor.
		GetTree().Connect(SceneTree.SignalName.NodeAdded, new Callable(this, MethodName.OnNodeAdded));
		GetTree().Connect(SceneTree.SignalName.NodeRemoved, new Callable(this, MethodName.OnNodeRemoved));
	}

	/// The scene has been collected: its lights, volumes and the GI itself.
	private void StartGi()
	{
		foreach (Node root in SearchRoots())
			foreach (Node n in root.FindChildren("*", "", true, false).Prepend(root))
				if (n is OmniLight3D or SpotLight3D && !_localLights.Contains((Light3D)n))
					_localLights.Add((Light3D)n);
		foreach (Node n in GetTree().Root.FindChildren("*", "Viewport", true, false))
			_subViewports.Add((Viewport)n);
		SetMaterialParam(RCGISN.rcgi_mode, EffectiveMode);
		RCGILog.Info($"GI scene: {_boxes.Count} boxes, {_meshes.Count} mesh pieces ({_triangleList.Count / RCGIMeshBlas.TriangleStride} of {TriangleCapacity} triangles), " +
			$"{_untracedTransparent} transparent skinned surfaces traced for reflections only, " +
			$"{_localLights.Count} omni/spot lights, {_levelMaterials.Count} materials, {_litOnly.Count} lit-only multimesh / particle nodes");
		if (_skinnedBones > 0)
			RCGILog.Info($"GI: skinned meshes: {_skinnedBones} bone pieces before merging -> {_skinnedPieces} traced " +
				$"(MinBonePieceSize {MinBonePieceSize} m, MergeLeafBones {MergeLeafBones})");
		CheckVolumes();
		AddLargeWorldVolumes();
		AttachRc();
		StartSound();
	}

	/// Camera Volume / Level Volume: generated RCGIVolumes, children of this node without an owner
	/// (never saved).
	private void AddLargeWorldVolumes()
	{
		if (CameraVolume)
			for (int k = 0; k < Mathf.Clamp(CameraVolumeLevels, 1, 6); k++)
			{
				float scale = 1 << k;
				float spacing = CameraVolumeSpacing * Mathf.Pow(Mathf.Clamp(CameraVolumeSpacingScale, 1f, 4f), k);
				AddChild(new RCGIVolume
				{
					Name = $"CameraVolume{k}",
					Generated = true,
					Size = CameraVolumeSize * scale,
					ProbeSpacing = spacing,
					// Blend into the next one over its own probe spacing x 2 (inside its faces).
					BlendDistance = spacing * 2f,
					FollowCamera = true,
					Priority = CameraVolumePriority, // (the same for all: the finer one wins)
				});
			}
		if (LevelVolume)
			AddLevelVolume(MainScene != null ? Room : null);
	}

	/// The Level Volume of a room (null: around everything there is).
	private void AddLevelVolume(Node room)
	{
		Aabb bounds = StaticBounds(room).Grow(LevelVolumeSpacing);
		var level = new RCGIVolume
		{
			Name = "LevelVolume",
			Generated = true,
			Size = bounds.Size,
			ProbeSpacing = LevelVolumeSpacing,
			AlwaysLoaded = true,
			Priority = -200,
		};
		AddChild(level, true);
		level.GlobalPosition = bounds.GetCenter();
		if (room != null)
			_levelVolumes[room] = level;
	}

	/// Starts Radiance Cascades: an RCGIManager already in the scene (older scenes) or a new one under this
	/// node. Started from here, so the order of nodes in the tree doesn't matter.
	private void AttachRc()
	{
		if (!_isPreview) // the editor preview always runs its own (a saved one belongs to the scene)
			foreach (Node n in GetTree().Root.FindChildren("*", "", true, false))
				if (n is RCGIManager existing)
				{
					Rc = existing;
					existing.Layout = WantedLayout(null);
					existing.Background = _loadSteps != null;
					existing.Attach(this);
					return;
				}
		Rc = new RCGIManager { Name = "RCGIManager", Layout = WantedLayout(null), Background = _loadSteps != null };
		Rc.Attach(this); // before AddChild: its _Ready starts it
		AddChild(Rc);
	}

	// ---------------------------------------------------------------- streaming (LoadDistance)

	private RCGIManager _pendingRc;
	private double _streamTimer;
	private bool _forceRebuild;
	private Dictionary<RCGIVolume, Aabb> _shiftedLayout;

	/// Floating origin for very large worlds: call right after moving the whole world by `offset` (every
	/// level node, volumes, lights and the camera; typically offset = -the player's position once it is
	/// far from the origin, so coordinates stay small and precise). The GI moves its own static data
	/// (probe placement's distance field, terrains) the same way, keeps showing the current lighting on
	/// the moved world (frozen), and rebuilds at the new coordinates in the background; the rebuilt GI
	/// takes over when ready (as with LoadDistance streaming).
	/// Rebuild the GI in the background with the same volumes (RCGIManager.RePlace: probes must come on
	/// where the current layout has no room); the current one keeps lighting until the new one is ready.
	public void RequestRebuild()
	{
		if (Rc == null || !IsInstanceValid(Rc) || _pendingRc != null)
			return;
		_shiftedLayout = Rc.Layout == null ? null : new Dictionary<RCGIVolume, Aabb>(Rc.Layout);
		_forceRebuild = true;
		_streamTimer = 1.0;
	}

	public void ShiftOrigin(Vector3 offset)
	{
		JoinGi();
		if (offset == Vector3.Zero || Rc == null || !IsInstanceValid(Rc))
			return;
		// A background build laid out probes in the old coordinates: drop it (after its worker is done
		// reading the data moved below).
		if (_pendingRc != null && IsInstanceValid(_pendingRc))
		{
			_pendingRc.WaitForSetup();
			_pendingRc.QueueFree();
		}
		_pendingRc = null;
		Rc.WaitForSetup();
		RefreshPlacementGeometry(); // from the moved nodes
		foreach (TerrainSource t in _terrains)
			t.Terrain.Shift(offset);
		_terrainHeightsDirty = true;
		_terrainPackFrame = ulong.MaxValue;
		Rc.FreezeShifted(offset);
		if (Rc.Layout != null)
		{
			_shiftedLayout = new Dictionary<RCGIVolume, Aabb>();
			foreach (var (v, box) in Rc.Layout)
				_shiftedLayout[v] = new Aabb(box.Position + offset, box.Size);
		}
		_forceRebuild = true;
		_streamTimer = 1.0; // now
	}

	/// The camera volumes are loaded around: the game's, or in the editor preview the main 3D viewport's.
	private Camera3D StreamCamera()
	{
#if TOOLS
		if (Engine.IsEditorHint())
			return EditorInterface.Singleton.GetEditorViewport3D(0)?.GetCamera3D();
#endif
		return GetViewport()?.GetCamera3D();
	}

	/// The volumes to have built now and the box each covers (null = every volume at its own box:
	/// nothing streams). `built` is the current layout: loaded volumes are kept out to the unload
	/// distance; a camera-following volume is placed around the camera once and then scrolls itself.
	private Dictionary<RCGIVolume, Aabb> WantedLayout(Dictionary<RCGIVolume, Aabb> built)
	{
		var volumes = new List<RCGIVolume>();
		bool follow = false;
		foreach (Node n in GetTree().GetNodesInGroup(RCGISN.rcgi_volumes))
			if (n is RCGIVolume v && v.IsVisibleInTree() && Uses(v))
			{
				volumes.Add(v);
				follow |= v.FollowCamera;
			}
		if (LoadDistance <= 0f && !follow)
			return null;
		Camera3D cam = StreamCamera();
		var wanted = new Dictionary<RCGIVolume, Aabb>();
		float unload = LoadDistance + Mathf.Max(4f, LoadDistance * 0.25f);
		foreach (RCGIVolume v in volumes)
		{
			if (v.FollowCamera)
			{
				// Placed around the camera once; from then on the GI scrolls it in place (RCGIManager.Scroll),
				// so the camera moving never needs a rebuild.
				wanted[v] = built != null && built.TryGetValue(v, out Aabb prev) ? prev : FollowBox(v, cam, null);
				continue;
			}
			var own = new Aabb(v.Min, v.Max - v.Min);
			if (LoadDistance <= 0f || v.AlwaysLoaded)
			{
				wanted[v] = own;
				continue;
			}
			// No camera (yet): only the AlwaysLoaded ones; the rest follow once there is one.
			float d = float.PositiveInfinity;
			if (cam != null)
			{
				Vector3 p = cam.GlobalPosition;
				d = p.DistanceTo(p.Clamp(v.Min, v.Max));
			}
			if (d <= LoadDistance || (built != null && built.ContainsKey(v) && d <= unload))
				wanted[v] = own;
		}
		return wanted;
	}

	/// The node a level keeps its RCGIVolumes under, by its name (any type; a Node3D is best).
	public const string VolumesNodeName = "RCGIVolumes";

	private static Node FindVolumesNode(Node level)
	{
		Node found = level?.GetNodeOrNull(VolumesNodeName);
		if (found == null && level?.FindChildren(VolumesNodeName, "", true, false) is { Count: > 0 } deeper)
			found = deeper[0];
		return found;
	}

	/// An RCGI made for a room (RCGIRooms) uses that room's volumes, the ones it made itself and any next to the room in the
	/// main scene; one in a level all there are.
	public bool Uses(RCGIVolume v) => Room == null || Room.IsAncestorOf(v) || IsAncestorOf(v) || InShared(v);

	/// Says which of the level's volumes were found, and points out a volumes node with none in it.
	private void CheckVolumes()
	{
		Node home = FindVolumesNode(_level);
		int inside = 0, elsewhere = 0;
		foreach (Node n in GetTree().GetNodesInGroup(RCGISN.rcgi_volumes))
			if (n is RCGIVolume { Generated: false } v && Uses(v))
				if (home != null && home.IsAncestorOf(v))
					inside++;
				else
					elsewhere++;
		if (home != null && inside == 0)
			GD.PushWarning($"GI: {home.GetPath()} has no RCGIVolume under it.");
		RCGILog.Info(home != null ? $"GI: {inside} placed volumes under {home.GetPath()}, {elsewhere} elsewhere in the level"
			: $"GI: {elsewhere} placed volumes; no \"{VolumesNodeName}\" node in the level");
	}

	/// A camera-following volume's starting box: centred on the camera (RCGIManager then scrolls it).
	private static Aabb FollowBox(RCGIVolume v, Camera3D cam, Aabb? prev)
	{
		Vector3 p = cam?.GlobalPosition ?? v.GlobalPosition;
		return new Aabb(p - v.Size * 0.5f, v.Size);
	}

	private static bool SameLayout(Dictionary<RCGIVolume, Aabb> a, Dictionary<RCGIVolume, Aabb> b)
	{
		if (a == null || b == null)
			return a == b;
		if (a.Count != b.Count)
			return false;
		foreach (var (v, box) in a)
			if (!b.TryGetValue(v, out Aabb other) || !other.Position.IsEqualApprox(box.Position) || !other.Size.IsEqualApprox(box.Size))
				return false;
		return true;
	}

	/// Every 0.25 s: when the wanted volumes differ from the active manager's, build a manager for them
	/// (inactive, in the background); once it is warmed up it takes over and the old one is freed.
	private void UpdateStreaming(double delta)
	{
		if (Rc == null || !IsInstanceValid(Rc))
			return;
		if (_pendingRc != null)
		{
			if (!IsInstanceValid(_pendingRc))
				_pendingRc = null;
			else if (_pendingRc.Warm || _pendingRc.Failed)
				SwapToPending();
			return;
		}
		_streamTimer += delta;
		if (_streamTimer < 0.25)
			return;
		_streamTimer = 0;
		Dictionary<RCGIVolume, Aabb> wanted = WantedLayout(_forceRebuild ? _shiftedLayout : Rc.Layout);
		if (!_forceRebuild && SameLayout(wanted, Rc.Layout))
			return;
		// Volumes come and go in the running GI (RCGIManager.Regions): no rebuild, the rest keeps its light.
		// A rebuild only for an origin shift / RequestRebuild, or when the GI has nothing built to change.
		if (!_forceRebuild && wanted != null && Rc.CanChangeLayout)
		{
			Rc.ChangeLayout(wanted);
			return;
		}
		_forceRebuild = false;
		_shiftedLayout = null;
		_pendingRc = new RCGIManager { Name = "RCGIManagerNext", Active = false, Layout = wanted };
		_pendingRc.Attach(this);
		AddChild(_pendingRc, false, InternalMode.Back);
	}

	private void SwapToPending()
	{
		JoinGi();
		RCGIManager old = Rc;
		Rc = _pendingRc;
		_pendingRc = null;
		Rc.Enabled = old.Enabled;
		Rc.Activate();
		old.QueueFree();
		RCGILog.Info($"RC: streaming: {Rc.BuiltVolumes.Count} volumes loaded " +
			$"({string.Join(", ", Rc.BuiltVolumes.Select(v => v.FollowCamera && Rc.Layout != null && Rc.Layout.TryGetValue(v, out Aabb b) ? $"{v.Name} at {b.GetCenter()}" : v.Name.ToString()))})");
	}

#if TOOLS
	/// "Generate RCGI volumes" (RCGIPlugin's button in the 3D toolbar): one RCGIVolume per room of the open level - each child of
	/// it that has geometry (descending through single-child wrappers) gets a volume fitted to its meshes, probe spacing
	/// for this RCGI's AutoProbeBudget, smaller rooms (corridors, ducts) taking priority where they overlap. They go under
	/// the level's "RCGIVolumes" node, or under an RCGI in the level, or a new "RCGIVolumes" node, replacing the ones
	/// there. This RCGI needn't be in the level. Returns what was done, null if the level has no geometry.
	public string GenerateVolumes(Node sceneRoot)
	{
		RCGI inLevel = null;
		foreach (Node n in sceneRoot.FindChildren("*", "Node", true, false))
			if (n is RCGI r && r.Owner == sceneRoot)
			{
				inLevel = r;
				break;
			}
		Node level = inLevel == null ? sceneRoot
			: inLevel.LevelPath.IsEmpty ? inLevel.GetParent() : inLevel.GetNodeOrNull(inLevel.LevelPath) ?? sceneRoot;
		List<(string Name, Aabb Box)> bySize = PlanVolumes(level, out float spacing, out float total);
		if (bySize == null)
			return null;

		Node into = FindVolumesNode(sceneRoot) ?? inLevel;
		bool isNew = into == null;
		into ??= new Node3D { Name = VolumesNodeName };
		var at = (isNew ? sceneRoot : into) as Node3D;
		Transform3D toLocal = at?.GlobalTransform.AffineInverse() ?? Transform3D.Identity;

		// The volumes are the children of `into`: the previous ones (saved with the scene - not the ones
		// Camera / Level Volume generate at runtime, which have no owner) are replaced.
		EditorUndoRedoManager ur = EditorInterface.Singleton.GetEditorUndoRedo();
		ur.CreateAction("Generate RCGI volumes", UndoRedo.MergeMode.Disable, sceneRoot);
		if (isNew)
		{
			ur.AddDoMethod(sceneRoot, Node.MethodName.AddChild, into, true);
			ur.AddDoProperty(into, Node.PropertyName.Owner, sceneRoot);
			ur.AddDoReference(into);
		}
		foreach (Node old in into.GetChildren())
		{
			if (old is not RCGIVolume || old.Owner != sceneRoot)
				continue;
			ur.AddDoMethod(into, Node.MethodName.RemoveChild, old);
			ur.AddUndoMethod(into, Node.MethodName.AddChild, old, true);
			ur.AddUndoProperty(old, Node.PropertyName.Owner, sceneRoot);
			ur.AddUndoReference(old);
		}
		for (int i = 0; i < bySize.Count; i++)
		{
			var (name, box) = bySize[i];
			var v = new RCGIVolume
			{
				Name = name,
				Position = toLocal * box.GetCenter(),
				Size = box.Size,
				ProbeSpacing = spacing,
				Priority = i + 1,
				BlendDistance = VolumeMargin,
			};
			ur.AddDoMethod(into, Node.MethodName.AddChild, v, true);
			ur.AddDoProperty(v, Node.PropertyName.Owner, sceneRoot);
			ur.AddDoReference(v);
			ur.AddUndoMethod(into, Node.MethodName.RemoveChild, v);
		}
		if (isNew)
			ur.AddUndoMethod(sceneRoot, Node.MethodName.RemoveChild, into);
		ur.CommitAction();
		return $"GI: {bySize.Count} volumes under {into.Name}, probe spacing {spacing:0.##} m " +
			$"(~{total / (spacing * spacing * spacing):0} level-0 probes for AutoProbeBudget {AutoProbeBudget}).";
	}
#endif

	/// The volumes "Generate RCGI volumes" creates: one per room (child of the level with static geometry,
	/// looking through a lone wrapper node), largest first (priority = index + 1), and their probe spacing.
	public List<(string Name, Aabb Box)> PlanVolumes(Node level, out float spacing, out float total)
	{
		// Rooms = the children of the level that have geometry; a lone wrapper node ("Level") is looked through.
		Node rooms = level;
		while (true)
		{
			var withGeometry = new List<Node>();
			foreach (Node c in rooms.GetChildren())
				if (VolumeBounds(c) != null)
					withGeometry.Add(c);
			if (withGeometry.Count == 1 && withGeometry[0] is not MeshInstance3D)
				rooms = withGeometry[0];
			else
				break;
		}
		var found = new List<(string Name, Aabb Box)>();
		foreach (Node c in rooms.GetChildren())
			if (VolumeBounds(c) is Aabb box)
				found.Add((c.Name, Snap(box, 0.25f)));
		// Ground-slab check and room count on the fitted boxes; the margin is added at the end.
		// A ground plane or roof slab under / over several rooms isn't a room: leave it to the rooms' volumes.
		if (found.Count > 2)
			found = found.FindAll(f => f.Box.Size.Y >= 1.5f
				|| found.FindAll(o => o.Box != f.Box && o.Box.Intersects(f.Box)).Count < 2);
		if (found.Count == 0)
		{
			GD.PushError("GI: no static geometry found under the level node.");
			spacing = total = 0f;
			return null;
		}
		if (found.Count > RCGIManager.MaxRegions || found.Exists(f => f.Box.Size.X * f.Box.Size.Y * f.Box.Size.Z < 0.01f))
		{
			// Too many pieces to be rooms (or flat ones): one volume around everything instead.
			Aabb all = found[0].Box;
			foreach (var f in found)
				all = all.Merge(f.Box);
			found = [("Level", all)];
		}
		// Each volume reaches VolumeMargin past its geometry, fading out over that margin: walls seen from
		// outside then lie fully inside the volume. Fitted tight, a wall's outer face sat in the volume's
		// fade band and took part of its light from probes that barely see it - dark smears beside doors.
		for (int i = 0; i < found.Count; i++)
			found[i] = (found[i].Name, found[i].Box.Grow(VolumeMargin));
		total = 0f;
		foreach (var f in found)
			total += f.Box.Size.X * f.Box.Size.Y * f.Box.Size.Z;
		spacing = SpacingForBudget(total, AutoProbeBudget);
		// Smaller rooms (corridors, ducts) win where volumes overlap at doorways.
		var bySize = new List<(string Name, Aabb Box)>(found);
		bySize.Sort((a, b) => (b.Box.Size.X * b.Box.Size.Y * b.Box.Size.Z).CompareTo(a.Box.Size.X * a.Box.Size.Y * a.Box.Size.Z));
		return bySize;
	}

	/// How far generated volumes reach past their room's geometry, and their BlendDistance (m).
	private const float VolumeMargin = 1.5f;

	/// `box` grown outward to multiples of `step`: small edits to a room then don't shift its whole probe grid.
	private static Aabb Snap(Aabb box, float step)
	{
		Vector3 lo = (box.Position / step).Floor() * step, hi = (box.End / step).Ceil() * step;
		return new Aabb(lo, hi - lo);
	}

	/// World bounds of the static meshes in and under `node` (skeleton meshes - meshes under a Skeleton3D - and
	/// "rcgi_ignore" subtrees left out); null if there are none.
	private Aabb? VolumeBounds(Node node)
	{
		if (node == this || node.IsInGroup(RCGISN.rcgi_ignore) || node is Skeleton3D)
			return null;
		Aabb? b = null;
		if (node is MeshInstance3D mi && mi.Mesh != null)
			b = mi.GlobalTransform * mi.GetAabb();
		foreach (Node c in node.GetChildren())
			if (VolumeBounds(c) is Aabb cb)
				b = b?.Merge(cb) ?? cb;
		return b;
	}

	/// The first one in the level, else next to it in the main scene.
	private T FindFirst<T>() where T : Node
	{
		foreach (Node root in SearchRoots())
			if (FindFirst<T>(root) is T found)
				return found;
		return null;
	}

	private static T FindFirst<T>(Node root) where T : Node
	{
		if (root == null)
			return null;
		if (root is T self)
			return self;
		foreach (Node n in root.FindChildren("*", "", true, false))
			if (n is T t)
				return t;
		return null;
	}

	/// World bounds of the static traced geometry (boxes and rigid meshes; skeleton meshes left out), as at load.
	/// `within`: only of what is under that node.
	public Aabb StaticBounds(Node within = null)
	{
		Snapshot();
		Aabb? b = null;
		for (int i = 0; i < _boxes.Count; i++)
		{
			if (!_boxes[i].Alive || !IsInstanceValid(_boxes[i].Node) || (within != null && !within.IsAncestorOf(_boxes[i].Node)))
				continue;
			RCGIBoxBvh.BoxBounds(_boxXf[i] * new Transform3D(Basis.FromScale(_boxes[i].Size), Vector3.Zero), out Vector3 lo, out Vector3 hi);
			var box = new Aabb(lo, hi - lo);
			b = b?.Merge(box) ?? box;
		}
		for (int i = 0; i < _meshes.Count; i++)
		{
			if (!_meshes[i].Alive || _meshes[i].Skeleton != null || !IsInstanceValid(_meshes[i].Node) || (within != null && !within.IsAncestorOf(_meshes[i].Node)))
				continue;
			Aabb box = MeshBounds(i, MeshTransform(i));
			b = b?.Merge(box) ?? box;
		}
		foreach (TerrainSource t in _terrains)
			if (within == null || (IsInstanceValid(t.Node) && within.IsAncestorOf(t.Node)))
				b = b?.Merge(t.Terrain.Bounds) ?? t.Terrain.Bounds;
		return b ?? new Aabb(-Vector3.One * 5f, Vector3.One * 10f);
	}

	// ---------------------------------------------------------------- terrain

	public sealed class TerrainSource
	{
		public MeshInstance3D Node;
		public RCGITerrain Terrain;
		public Color Albedo, Emission;
		public float EmissionEnergy;
		public uint Spec; // SurfaceSpec
	}

	/// A material's roughness and metallic as rcgi_geometry reads them (colors.w bits 16-23 / 24-31): whether
	/// a reflection continues off it (ReflectionBounces) and how much it reflects.
	private static uint SurfaceSpec(BaseMaterial3D m) => m == null ? 255u << 16 : // unknown: rough, not metal
		((uint)Mathf.RoundToInt(Mathf.Clamp(m.Roughness, 0f, 1f) * 255f) << 16)
		| ((uint)Mathf.RoundToInt(Mathf.Clamp(m.Metallic, 0f, 1f) * 255f) << 24);

	private readonly List<TerrainSource> _terrains = [];
	private readonly HashSet<Node> _terrainNodes = []; // TerrainMeshes
	// Read by probe placement, possibly on a worker thread: replaced, never changed in place.
	private TerrainSource[] _terrainSnapshot = [];
	private byte[] _terrainInfo = new byte[RCGITerrain.InfoStride], _terrainHeights = new byte[16];
	private int _terrainVersion, _terrainHeightsVersion;
	private bool _terrainHeightsDirty = true;

	public int TerrainCount => _terrains.Count;
	/// Changes when a terrain is added or removed (GI: everything near it changes) or recoloured.
	public int TerrainVersion { get { PackTerrains(); return _terrainVersion; } }
	public int TerrainHeightsVersion { get { PackTerrains(); return _terrainHeightsVersion; } }
	public byte[] TerrainInfo { get { PackTerrains(); return _terrainInfo; } }
	public byte[] TerrainHeights { get { PackTerrains(); return _terrainHeights; } }

	private string _staticSignature;

	/// Hash of the static geometry probe placement measures against (boxes present at load, glowing
	/// ones, terrains): part of the placement cache key. Main thread.
	public string StaticSignature
	{
		get
		{
			if (_staticSignature != null)
				return _staticSignature;
			using var kb = new RCGIDiskCache.KeyBuilder("static");
			foreach (List<Obb> list in new[] { _sdfBoxes, _sdfEmissive, _sdfTransparent })
			{
				kb.Add(list.Count);
				foreach (Obb b in list)
					kb.Add(b.Center).Add(b.Half).Add(b.InvRotation.X).Add(b.InvRotation.Y).Add(b.InvRotation.Z);
			}
			foreach (TerrainSource t in _terrains)
				kb.Add(t.Terrain.ContentHash);
			// Which pieces are one mesh (the inside test takes them together, RCGIMeshSdf): "mesh2" marks
			// layouts placed since then (older ones took every piece alone: hollow meshes came out solid).
			kb.Add("mesh2");
			var groups = new Dictionary<MeshInstance3D, int>();
			foreach (var m in _sdfMeshSources)
			{
				if (!groups.TryGetValue(m.Node, out int group))
					groups[m.Node] = group = groups.Count;
				kb.Add(m.Blas.Key ?? m.Blas.TriCount.ToString()).Add(m.Xf.Origin).Add(m.Xf.Basis.X).Add(m.Xf.Basis.Y).Add(m.Xf.Basis.Z)
					.Add(m.TwoSided ? 1 : 0).Add(group);
			}
			return _staticSignature = kb.Finish();
		}
	}

	private void TerrainsChanged()
	{
		_staticSignature = null;
		_soundPrimsDirty = true;
		_terrainSnapshot = _terrains.ToArray();
		_terrainHeightsDirty = true;
		_sdfGrid = null; // probe placement's lookup (terrains are added to every query anyway)
	}

	private void RegisterTerrain(MeshInstance3D mi, BaseMaterial3D whole)
	{
		BaseMaterial3D first = null;
		for (int surface = 0; surface < mi.Mesh.GetSurfaceCount(); surface++)
		{
			BaseMaterial3D src = whole ?? SourceMaterial(OwnSurfaceMaterial(mi, surface))
				?? SourceMaterial(mi.Mesh.SurfaceGetMaterial(surface));
			if (src == null)
				continue;
			UseGiMaterial(mi, surface, Convert(src));
			first ??= src;
		}
		if (whole != null)
			DropWholeOverride(mi);
		if (first == null)
			return;
		float cell = mi.HasMeta(RCGISN.rcgi_terrain_cell) ? mi.GetMeta(RCGISN.rcgi_terrain_cell).AsSingle() : 0f;
		long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		RCGITerrain terrain = RCGITerrain.Build(mi, cell, out string error);
		double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
		if (terrain == null)
		{
			GD.PushWarning($"GI: terrain {mi.Name} is lit but not traced ({error}).");
			return;
		}
		if (_terrains.Count >= 256)
		{
			GD.PushWarning($"GI: more than 256 terrains; {mi.Name} is lit but not traced.");
			return;
		}
		RCGILog.Info($"GI: terrain {mi.Name}: {terrain.Nx} x {terrain.Nz} heights at {terrain.Cell:0.###} m ({ms:0} ms)");
		_terrains.Add(new TerrainSource
		{
			Node = mi,
			Terrain = terrain,
			Albedo = TracedAlbedo(first),
			Emission = first.EmissionEnabled ? first.Emission.SrgbToLinear() : new Color(0, 0, 0),
			EmissionEnergy = first.EmissionEnabled ? first.EmissionEnergyMultiplier : 0f,
			Spec = SurfaceSpec(first),
		});
		TerrainsChanged();
	}

	/// GPU table (RCGITerrain.InfoStride bytes each, rcgi_geometry.comp Terrain) and heights + tile
	/// maxima. The table is re-packed every frame (a few terrains; their colours can change).
	private ulong _terrainPackFrame = ulong.MaxValue;
	private void PackTerrains()
	{
		ulong frame = Engine.GetProcessFrames();
		if (frame == _terrainPackFrame)
			return;
		_terrainPackFrame = frame;
		if (_terrainHeightsDirty)
		{
			_terrainHeightsDirty = false;
			long floats = 4;
			foreach (TerrainSource t in _terrains)
				floats += t.Terrain.Heights.Length + t.Terrain.TileMax.Length;
			var heights = new byte[floats * 4];
			int at = 0;
			foreach (TerrainSource t in _terrains)
			{
				Buffer.BlockCopy(t.Terrain.Heights, 0, heights, at * 4, t.Terrain.Heights.Length * 4);
				at += t.Terrain.Heights.Length;
				Buffer.BlockCopy(t.Terrain.TileMax, 0, heights, at * 4, t.Terrain.TileMax.Length * 4);
				at += t.Terrain.TileMax.Length;
			}
			_terrainHeights = heights;
			_terrainHeightsVersion++;
		}
		var info = new byte[Math.Max(_terrains.Count, 1) * RCGITerrain.InfoStride];
		int offset = 0;
		Span<float> halves = stackalloc float[8];
		for (int k = 0; k < _terrains.Count; k++)
		{
			TerrainSource ts = _terrains[k];
			RCGITerrain t = ts.Terrain;
			Span<byte> d = info.AsSpan(k * RCGITerrain.InfoStride, RCGITerrain.InfoStride);
			BinaryPrimitives.WriteSingleLittleEndian(d, t.Origin.X);
			BinaryPrimitives.WriteSingleLittleEndian(d.Slice(4), t.Origin.Y);
			BinaryPrimitives.WriteSingleLittleEndian(d.Slice(8), t.Cell);
			BinaryPrimitives.WriteSingleLittleEndian(d.Slice(12), t.MinY);
			BinaryPrimitives.WriteSingleLittleEndian(d.Slice(16), t.MaxY);
			TracedColors(true, ts.Albedo, ts.Emission, ts.EmissionEnergy, out Color albedo, out Color emission);
			halves[0] = albedo.R; halves[1] = albedo.G; halves[2] = albedo.B;
			halves[3] = emission.R; halves[4] = emission.G; halves[5] = emission.B;
			for (int h = 0; h < 8; h++)
				BinaryPrimitives.WriteHalfLittleEndian(d.Slice(32 + h * 2), (Half)Mathf.Min(halves[h], 65000f));
			BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(44), ts.Spec); // colors.w
			BinaryPrimitives.WriteInt32LittleEndian(d.Slice(48), t.Nx);
			BinaryPrimitives.WriteInt32LittleEndian(d.Slice(52), t.Nz);
			BinaryPrimitives.WriteInt32LittleEndian(d.Slice(56), offset);
			BinaryPrimitives.WriteInt32LittleEndian(d.Slice(60), offset + t.Heights.Length);
			offset += t.Heights.Length + t.TileMax.Length;
		}
		if (!info.AsSpan().SequenceEqual(_terrainInfo))
		{
			_terrainInfo = info;
			_terrainVersion++;
		}
	}

	/// Probe spacing (m) that puts about `budget` level-0 probes into `volume` m^3 (>= 0.25, 5 cm steps).
	public static float SpacingForBudget(float volume, int budget)
	{
		float s = Mathf.Pow(Mathf.Max(volume, 1f) / Mathf.Max(budget, 1000), 1f / 3f);
		return Mathf.Max(0.25f, Mathf.Ceil(s / 0.05f - 1e-3f) * 0.05f);
	}

	private void ApplyQuality(QualityLevel q)
	{
		switch (q)
		{
			case QualityLevel.Low:
				SetQuality(250_000, 150_000, [2, 4, 8, 16], false, 4, 8, 20_000);
				break;
			case QualityLevel.Medium:
				SetQuality(500_000, 300_000, [1, 2, 4, 8], true, 4, 10, 35_000);
				break;
			case QualityLevel.High:
				SetQuality(1_000_000, 500_000, [1, 2, 4, 8], true, 4, 12, 60_000);
				break;
			case QualityLevel.Ultra:
				// 6 directions per side make every ray and merge 2.25x the work of 4: budgets scaled to match.
				SetQuality(2_500_000, 2_500_000, [1, 1, 2, 4], true, 6, 16, 120_000);
				break;
		}
		NotifyPropertyListChanged(); // the inspector shows the new Advanced values
	}

	private void SetQuality(int rays, int merges, int[] intervals, bool smoothVisibility, int directions, int visibilityRes, int probes)
	{
		// Sound follows: about 4 sounds a frame at each quality.
		AudioRayQuality = probes < 30_000 ? AudioRayQualityLevel.Low : probes < 50_000 ? AudioRayQualityLevel.Medium
			: probes < 90_000 ? AudioRayQualityLevel.High : AudioRayQualityLevel.Ultra;
		AudioRayBudget = RCGIManager.EarRays(AudioRayQuality) + 4 * RCGIManager.RaysPerSound(AudioRayQuality);
		RayBudget = rays;
		MergeBudget = merges;
		UpdateIntervals = intervals;
		SmoothVisibility = smoothVisibility;
		DirectionResolution = directions;
		VisibilityResolution = visibilityRes;
		AutoProbeBudget = probes;
	}

	private bool _off; // another one runs already

	public override void _EnterTree()
	{
		if (Engine.IsEditorHint())
			return;
		if (Running != null && IsInstanceValid(Running) && Running != this)
		{
			_off = true;
			SetProcess(false);
			GD.PushWarning($"GI: {GetPath()} stays off: {Running.GetPath()} runs already, and there can be only one.");
			return;
		}
		Running = this;
	}

	public override void _ExitTree()
	{
		if (_off)
			return;
		if (Running == this)
			Running = null;
		UnhookSkeletons();
		EndLoading();
		if (!_isPreview)
		{
			ReleaseShadows();
			ReleaseUpscale();
		}
		if (Engine.IsEditorHint() && !_isPreview)
		{
			StopPreview(); // the scene closes, or this node is deleted
			return;
		}
		if (!_isPreview)
			UnmarkGameRunning();
		StopSound();
		Callable added = new(this, MethodName.OnNodeAdded), removed = new(this, MethodName.OnNodeRemoved);
		if (GetTree().IsConnected(SceneTree.SignalName.NodeAdded, added))
			GetTree().Disconnect(SceneTree.SignalName.NodeAdded, added);
		if (GetTree().IsConnected(SceneTree.SignalName.NodeRemoved, removed))
			GetTree().Disconnect(SceneTree.SignalName.NodeRemoved, removed);
		DetachContactShadows();
		DetachScreenGi();
		if (_isPreview)
			RestoreEditorMaterials();
	}

	// Nodes entering the tree are registered next frame (once their subtree, skeleton and materials are
	// in place); leaving nodes are dropped right away.
	// ---------------------------------------------------------------- editor preview

	/// Where scene-wide searches (lights, sun, environment) look: the edited scene for the editor preview.
	private Node SearchRoot => _isPreview ? _previewRoot : Room ?? GetTree().CurrentScene;

	/// The room this RCGI was made for (RCGIRooms): its level, searched for lights and environment, and where paths start.
	/// Null for an RCGI that is in the level itself.
	public Node Room { get; set; }
	private Node PathBase => Room ?? this;

	/// The scene the room is in, when it isn't directly under the tree's root (a main scene that levels are loaded into).
	private Node MainScene => Room != null && !Engine.IsEditorHint() && Room.IsInsideTree() && Room.GetParent() is Node p && p != GetTree().Root ? p : null;

	/// What is in that scene next to the room and isn't a room too, like the player: it belongs to the room that is on.
	private IEnumerable<Node> SharedNodes()
	{
		if (MainScene is Node main)
			foreach (Node child in main.GetChildren())
				if (IsShared(child, main))
					yield return child;
	}

	private bool IsShared(Node child, Node main) => child != Room && child.GetParent() == main &&
		(_joined.Contains(child) || (GetParent() as RCGIRooms)?.IsRoom(child) != true);

	/// Rooms that came into the main scene while this one was on: their meshes, lamps and volumes are in the GI too.
	private readonly List<Node> _joined = [];
	private readonly List<Node> _levelVolumeWaits = []; // rooms whose meshes are still on their way
	private readonly Dictionary<Node, RCGIVolume> _levelVolumes = [];

	/// Takes in another room of the main scene, without starting again: its meshes come in as any that are added while the
	/// game runs (AddBudget), its volumes stream in. The settings stay as they are.
	public void Join(Node room)
	{
		if (room == Room || _joined.Contains(room))
			return;
		_joined.Add(room);
		if (BakeCsg)
			BakeCsgShapes(room);
		foreach (Node n in room.FindChildren("*", "GeometryInstance3D", true, false))
			OnNodeAdded(n);
		foreach (Node n in room.FindChildren("*", "Light3D", true, false))
			OnNodeAdded(n);
		if (LevelVolume)
			_levelVolumeWaits.Add(room);
		RCGILog.Info($"GI: {room.Name} joined {Room?.Name}");
	}

	public bool Covers(Node room) => room == Room || _joined.Contains(room);

	/// A room is about to leave the tree: its meshes and lamps are out of the GI, all at once. False when it was the only one:
	/// nothing is left to light.
	public bool Leave(Node room)
	{
		if (room == Room)
		{
			if (_joined.Count == 0)
				return false;
			Room = _joined[0];
			if (LevelPath.IsEmpty)
				_level = Room;
		}
		_joined.Remove(room);
		_joined.Remove(Room);
		_levelVolumeWaits.Remove(room);
		if (_levelVolumes.Remove(room, out RCGIVolume volume) && IsInstanceValid(volume))
			volume.QueueFree();
		JoinGi();
		_pendingAdd.RemoveWhere(mi => !IsInstanceValid(mi) || room.IsAncestorOf(mi));
		_pendingLights.RemoveWhere(l => !IsInstanceValid(l) || room.IsAncestorOf(l));
		_localLights.RemoveAll(l => !IsInstanceValid(l) || room.IsAncestorOf(l));
		Unregister(_tracked.Where(mi => IsInstanceValid(mi) && room.IsAncestorOf(mi)).ToHashSet());
		return true;
	}

	/// The Level Volumes of rooms that joined, each once its meshes are in.
	private void AddWaitingLevelVolumes()
	{
		if (_levelVolumeWaits.Count == 0 || _pendingAdd.Count > 0 || _blasJobs.Count > 0)
			return;
		foreach (Node room in _levelVolumeWaits)
			AddLevelVolume(room);
		_levelVolumeWaits.Clear();
	}

	/// Whether a node is one of them or under one.
	private bool InShared(Node node)
	{
		if (MainScene is not Node main)
			return false;
		while (node != null && node.GetParent() != main)
			node = node.GetParent();
		return node != null && IsShared(node, main);
	}

	/// Where lights, sun and environment are looked for: SearchRoot, then what the main scene shares with the room.
	private IEnumerable<Node> SearchRoots()
	{
		yield return SearchRoot ?? GetTree().Root;
		foreach (Node shared in SharedNodes())
			yield return shared;
	}

	/// The RCGI the game runs with: one at a time (a second one stays off). Null in the editor.
	public static RCGI Running { get; private set; }

	private bool _isPreview; // this node is the hidden editor preview copy
	private Node _previewRoot; // preview: the edited scene's root
	private RCGI _preview; // editor: the running preview copy of this node
	private string _previewLayout = "";
	private ulong _restartAt;
	private int _reapplyFrame, _syncFrame, _litOnlyPruneFrame;
	/// GI materials set on renderer instances: the editor preview's meshes, and (game and preview) lit-only
	/// geometry (RegisterLitOnly). Surface -1: the whole instance's material override.
	private readonly List<(GeometryInstance3D Mi, int Surface, ShaderMaterial Sm)> _rsOverrides = [];
	private static readonly HashSet<RCGI> PreviewOwners = [];
	/// False in a freshly loaded assembly: set by the first editor frame after a C# reload (see ManagePreview).
	private static bool _assemblyFresh;

	/// Whether the editor preview is on (RCGIPlugin's "RCGI preview" toggle). Kept on the main loop object, not in a C#
	/// static, so it survives the assembly reload after a C# build.
	public static bool EditorPreviewEnabled
	{
		get => Engine.GetMainLoop().HasMeta(RCGISN.rcgi_editor_preview) && Engine.GetMainLoop().GetMeta(RCGISN.rcgi_editor_preview).AsBool();
		set => Engine.GetMainLoop().SetMeta(RCGISN.rcgi_editor_preview, value);
	}

	/// The node's surface override material, or null. A MeshInstance3D whose override list was never sized to its
	/// mesh (size 0 while the mesh has surfaces) makes GetSurfaceOverrideMaterial print an index error per call.
	private static Material OwnSurfaceMaterial(MeshInstance3D mi, int surface)
		=> surface < mi.GetSurfaceOverrideMaterialCount() ? mi.GetSurfaceOverrideMaterial(surface) : null;

	/// A GI material on a surface: on the node at runtime; in the editor preview only on the renderer's
	/// instance, so nothing reaches the saved scene.
	private void UseGiMaterial(MeshInstance3D mi, int surface, ShaderMaterial sm)
	{
		if (!_isPreview && surface < mi.GetSurfaceOverrideMaterialCount())
		{
			mi.SetSurfaceOverrideMaterial(surface, sm);
			return;
		}
		RenderingServer.InstanceSetSurfaceOverrideMaterial(mi.GetInstance(), surface, sm.GetRid());
		_rsOverrides.Add((mi, surface, sm));
	}

	/// One of _rsOverrides (again) on the renderer.
	private static void ApplyRsOverride(GeometryInstance3D g, int surface, ShaderMaterial sm)
	{
		if (surface < 0)
		{
			RenderingServer.InstanceGeometrySetMaterialOverride(g.GetInstance(), sm.GetRid());
			return;
		}
		RenderingServer.InstanceSetSurfaceOverrideMaterial(g.GetInstance(), surface, sm.GetRid());
		if (g.MaterialOverride != null)
			RenderingServer.InstanceGeometrySetMaterialOverride(g.GetInstance(), new Rid());
	}

	private void DropWholeOverride(MeshInstance3D mi)
	{
		if (!_isPreview)
			mi.MaterialOverride = null;
		else
			RenderingServer.InstanceGeometrySetMaterialOverride(mi.GetInstance(), new Rid());
	}

	private void ReapplyEditorMaterials()
	{
		foreach (var (mi, surface, sm) in _rsOverrides)
			if (IsInstanceValid(mi) && mi.IsInsideTree())
				ApplyRsOverride(mi, surface, sm);
		foreach (var (g, pass, copy, _) in _litOnlySwaps)
			if (IsInstanceValid(g) && g.IsInsideTree())
				SwapLitOnlyMesh(g, pass, copy);
	}

	/// Editor preview stopping: every mesh gets its own materials back on the renderer.
	private void RestoreEditorMaterials()
	{
		foreach (var (mi, surface, _) in _rsOverrides)
		{
			if (!IsInstanceValid(mi) || !mi.IsInsideTree())
				continue;
			Material own = surface >= 0 && mi is MeshInstance3D m ? OwnSurfaceMaterial(m, surface) : null;
			if (surface >= 0)
				RenderingServer.InstanceSetSurfaceOverrideMaterial(mi.GetInstance(), surface, own?.GetRid() ?? new Rid());
			RenderingServer.InstanceGeometrySetMaterialOverride(mi.GetInstance(), mi.MaterialOverride?.GetRid() ?? new Rid());
		}
		_rsOverrides.Clear();
		foreach (var (g, pass, _, source) in _litOnlySwaps)
			if (IsInstanceValid(g))
				SwapLitOnlyMesh(g, pass, source);
		_litOnlySwaps.Clear();
	}

	// The game running from this project (from the editor's Play, or the editor binary started on its own)
	// pauses the editor preview: both would draw the GI on the same GPU, the game at a fraction of its frame
	// rate. A game run with RCGI leaves a file named after its process id in this folder; the editor checks
	// those ids (a game that crashed leaves a stale file, removed here once its process is gone).
	private const string RunningDir = "res://.godot/rcgi_running";
	private static bool _markedRunning;
	private static ulong _runningCheckedAt;
	private static bool _runningCached;

	/// Game, run by the editor binary (not an export): marks this process as running, once.
	private static void MarkGameRunning()
	{
		if (_markedRunning || Engine.IsEditorHint() || !OS.HasFeature("editor"))
			return;
		_markedRunning = true;
		try
		{
			string dir = ProjectSettings.GlobalizePath(RunningDir);
			System.IO.Directory.CreateDirectory(dir);
			System.IO.File.WriteAllText(System.IO.Path.Combine(dir, OS.GetProcessId().ToString()), "");
		}
		catch (Exception) { } // read-only project folder: the editor just won't know
	}

	// (Not OS.IsProcessRunning: on Linux it only knows the editor's own child processes.)
	private static bool ProcessAlive(int pid)
	{
		try
		{
			using var p = System.Diagnostics.Process.GetProcessById(pid);
			return !p.HasExited;
		}
		catch (Exception)
		{
			return false;
		}
	}

	/// Game: this RCGI leaves (the game quits, or changes scene: the next RCGI marks it again).
	private static void UnmarkGameRunning()
	{
		if (!_markedRunning)
			return;
		_markedRunning = false;
		try
		{
			System.IO.File.Delete(System.IO.Path.Combine(ProjectSettings.GlobalizePath(RunningDir), OS.GetProcessId().ToString()));
		}
		catch (Exception) { }
	}

	/// Editor: whether the game of this project is running (checked about once a second).
	public static bool GameRunning
	{
		get
		{
#if TOOLS
			if (EditorInterface.Singleton.IsPlayingScene())
				return true;
#endif
			ulong now = Time.GetTicksMsec();
			if (_runningCheckedAt != 0 && now - _runningCheckedAt < 1000)
				return _runningCached;
			_runningCheckedAt = now;
			_runningCached = false;
			try
			{
				string dir = ProjectSettings.GlobalizePath(RunningDir);
				if (!System.IO.Directory.Exists(dir))
					return false;
				foreach (string f in System.IO.Directory.GetFiles(dir))
				{
					if (int.TryParse(System.IO.Path.GetFileName(f), out int pid) && pid != OS.GetProcessId() && ProcessAlive(pid))
						_runningCached = true;
					else
						System.IO.File.Delete(f); // that game ended (or crashed)
				}
			}
			catch (Exception) { }
			return _runningCached;
		}
	}

	/// Editor, on the RCGI in the edited scene: runs, restarts and stops the hidden preview copy.
	private void ManagePreview()
	{
#if TOOLS
		if (!_assemblyFresh || (_preview != null && !IsInstanceValid(_preview)))
		{
			// First frame after a C# reload. Godot restores this node's fields, but a preview copy can't
			// survive it (its probe bricks, tracked meshes and overrides aren't restorable): drop every
			// copy left in the scene and start a new one.
			_assemblyFresh = true;
			_preview = null;
			foreach (Node n in GetTree().Root.FindChildren("*", "", true, false))
				if (n is RCGI old && old.HasMeta(RCGISN.rcgi_preview_copy) && IsInstanceValid(old))
				{
					old.GetParent()?.RemoveChild(old);
					old.QueueFree();
				}
		}
		Node root = EditorInterface.Singleton.GetEditedSceneRoot();
		bool want = EditorPreviewEnabled && !GameRunning && root != null && (root == this || root.IsAncestorOf(this)) && GetParent() is not RCGIRooms;
		if (!want)
		{
			StopPreview();
			return;
		}
		string layout = LayoutSignature(root);
		if (_preview == null)
		{
			_previewLayout = layout;
			StartPreview(root);
			return;
		}
		if (layout != _previewLayout)
		{
			// Volumes or the probe layout changed: rebuild once the editing settles (dragging a dot changes
			// it every frame).
			_previewLayout = layout;
			_restartAt = Time.GetTicksMsec() + 400;
		}
		if (_restartAt != 0 && Time.GetTicksMsec() >= _restartAt)
		{
			_restartAt = 0;
			StopPreview();
			StartPreview(root);
			return;
		}
		if (++_syncFrame % 10 == 0)
			CopySettings(this, _preview);
#endif
	}

	private void StartPreview(Node root)
	{
		var p = new RCGI { Name = "RCGIEditorPreview", _isPreview = true, _previewRoot = root };
		p.SetMeta(RCGISN.rcgi_preview_copy, true);
		CopySettings(this, p);
		// Paths resolved against this node, made absolute for the copy (it sits one level lower).
		Node level = LevelPath.IsEmpty ? GetParent() : PathBase.GetNodeOrNull(LevelPath);
		p.LevelPath = (level ?? root).GetPath();
		p.SunPath = SunPath.IsEmpty ? new NodePath() : PathBase.GetNodeOrNull(SunPath)?.GetPath() ?? new NodePath();
		p.WorldEnvironmentPath = WorldEnvironmentPath.IsEmpty ? new NodePath()
			: PathBase.GetNodeOrNull(WorldEnvironmentPath)?.GetPath() ?? new NodePath();
		_preview = p;
		PreviewOwners.Add(this);
		AddChild(p, false, InternalMode.Back); // no owner: never saved; internal: not in the scene dock
	}

	/// Stops this node's preview. `now`: also free its GPU resources right here (before an assembly reload,
	/// when nothing may be left for later).
	private void StopPreview(bool now = false)
	{
		PreviewOwners.Remove(this);
		_restartAt = 0;
		RCGI p = _preview;
		_preview = null;
		if (p == null || !IsInstanceValid(p))
			return;
		if (now)
		{
			p.Rc?.ShutdownNow();
			if (p._pendingRc != null && IsInstanceValid(p._pendingRc))
				p._pendingRc.ShutdownNow();
		}
		if (p.GetParent() == this)
			RemoveChild(p); // exits the tree now: materials restored before a new copy applies its own
		p.Free(); // and gone now: nothing of it left outside the tree
	}

	/// Before a C# assembly reload (RCGIPlugin): stop every preview and free everything immediately.
	public static void StopAllPreviews()
	{
		foreach (RCGI owner in new List<RCGI>(PreviewOwners))
			if (IsInstanceValid(owner))
				owner.StopPreview(now: true);
		PreviewOwners.Clear();
	}

	/// Copies this node's settings (every saved script property but Quality and the scene paths) to the
	/// preview, only where they differ (several setters do work).
	private static void CopySettings(RCGI from, RCGI to)
	{
		foreach (Godot.Collections.Dictionary prop in from.GetPropertyList())
		{
			var usage = (PropertyUsageFlags)prop["usage"].AsInt32();
			if ((usage & PropertyUsageFlags.ScriptVariable) == 0 || (usage & PropertyUsageFlags.Storage) == 0)
				continue;
			string name = prop["name"].AsString();
			if (name is "Quality" or "LevelPath" or "SunPath" or "WorldEnvironmentPath")
				continue;
			Variant value = from.Get(name);
			if (to.Get(name).ToString() != value.ToString())
				to.Set(name, value);
		}
	}

	/// What a preview restart depends on: the volumes and the startup-only settings.
	private string LayoutSignature(Node root)
	{
		var sb = new System.Text.StringBuilder();
		sb.Append(Cascades).Append(DirectionResolution).Append(IntervalFactor).Append(IntervalScale)
			.Append(VisibilityResolution).Append(Clearance).Append(MaxRelocation).Append(ProbesInGeometry).Append(FarFromSurface)
			.Append(KeepAboveFloor).Append(EmissiveClearance).Append(AutoProbeBudget).Append(TriangleCapacity)
			.Append(MinBonePieceSize).Append(MergeLeafBones).Append(LevelPath).Append(SunPath).Append(WorldEnvironmentPath)
			.Append(CameraVolume).Append(CameraVolumeSize).Append(CameraVolumeSpacing).Append(CameraVolumeLevels).Append(CameraVolumeSpacingScale).Append(CameraVolumePriority)
			.Append(LevelVolume).Append(LevelVolumeSpacing).Append(string.Join(",", TerrainMeshes));
		foreach (Node n in root.FindChildren("*", "", true, false))
			if (n is RCGIVolume v && v.IsVisibleInTree())
				sb.Append('|').Append(v.GlobalPosition).Append(v.Size).Append(v.ProbeSpacing).Append(v.Priority).Append(v.BlendDistance);
		return sb.ToString();
	}

	private void OnNodeAdded(Node node)
	{
		if (node is MeshInstance3D mi && !_tracked.Contains(mi))
			_pendingAdd.Add(mi);
		else if (IsLitOnlyKind(node) && !_litOnly.Contains((GeometryInstance3D)node))
			_pendingLitOnly.Add((GeometryInstance3D)node);
		else if (node is OmniLight3D or SpotLight3D)
			_pendingLights.Add((Light3D)node);
		else if (node is Viewport vp && vp != GetTree().Root)
			_subViewports.Add(vp);
	}

	private void OnNodeRemoved(Node node)
	{
		if (node is MeshInstance3D mi)
		{
			_pendingAdd.Remove(mi);
			if (!_tracked.Contains(mi))
				return;
			JoinGi();
			Unregister(mi);
		}
		else if (node is Viewport vp)
			_subViewports.Remove(vp);
		else if (node is GeometryInstance3D lit && IsLitOnlyKind(lit))
		{
			// Its GI materials stay on its renderer instance: back in the tree it is still lit.
			_pendingLitOnly.Remove(lit);
		}
		else if (node is Light3D light)
		{
			_pendingLights.Remove(light);
			if (_localLights.Contains(light))
			{
				JoinGi(); // the GI worker reads the list
				_localLights.Remove(light);
			}
		}
	}

	/// Omni / spot lights that entered the tree since last frame (spawned lamps, streamed-in rooms): lit
	/// into the GI from now on if they are under the scanned scene. Main thread, GI worker joined.
	private void RegisterPendingLights()
	{
		if (_pendingLights.Count == 0)
			return;
		Node root = SearchRoot ?? GetTree().Root;
		foreach (Light3D l in _pendingLights)
			if (IsInstanceValid(l) && l.IsInsideTree() && (root == l || root.IsAncestorOf(l) || InShared(l)) && !_localLights.Contains(l))
				_localLights.Add(l);
		_pendingLights.Clear();
	}

	/// Runs before the GI managers (RCGI comes first in the tree): registers last frame's arrivals and
	/// drops nodes that were freed without leaving the tree first.
	public override void _Process(double delta)
	{
		// A GI frame still running (a long one: scrolling, re-placing) isn't waited for: the GI skips a
		// frame instead, and what changes the data it reads (registering meshes, material edits) waits too.
		DeliverLightAnswers(); // (QueryLight)
		bool giBusy = GiBusy;
		if (!giBusy)
			JoinGi(); // before anything changes the scene data the GI's worker reads
		if (Engine.IsEditorHint() && HasMeta(RCGISN.rcgi_preview_copy) && !_assemblyFresh)
			return; // a preview copy from before a C# reload: its owner removes it (ManagePreview)
		if (!_isPreview)
			UpdateShadows(delta); // Godot's own shadows (Shadows group), in the game and the editor
		if (Engine.IsEditorHint() && !_isPreview)
		{
			ManagePreview();
			return;
		}
		UpdateUpscale(); // the game viewport's 3D render scale (Upscaling group)
		if (_loadSteps != null)
		{
			LoadSome();
			return;
		}
		// The editor re-sends a node's own materials to the renderer whenever it touches the node (e.g.
		// editing a material): put the GI ones back now and then.
		if (_isPreview && ++_reapplyFrame % 30 == 0)
			ReapplyEditorMaterials();
		if (!giBusy)
		{
			if (_pendingAdd.Count > 0)
			{
				long until = Until(AddBudget);
				foreach (MeshInstance3D mi in new List<MeshInstance3D>(_pendingAdd))
				{
					_pendingAdd.Remove(mi);
					if (IsInstanceValid(mi) && mi.IsInsideTree() && ShouldTrack(mi))
						Register(mi);
					if (System.Diagnostics.Stopwatch.GetTimestamp() >= until)
						break; // the rest in the next frames
				}
			}
			foreach (MeshInstance3D mi in new List<MeshInstance3D>(_tracked))
				if (!IsInstanceValid(mi))
					Unregister(mi);
			if (_pendingLitOnly.Count > 0)
			{
				var pending = new List<GeometryInstance3D>(_pendingLitOnly);
				_pendingLitOnly.Clear();
				foreach (GeometryInstance3D g in pending)
					if (IsInstanceValid(g) && g.IsInsideTree() && ShouldTrack(g))
						RegisterLitOnly(g);
			}
			// Freed lit-only nodes only take up room in the set (a new node never matches a stale entry):
			// pruned now and then, not every frame - vegetation can be tens of thousands of nodes, and each
			// IsInstanceValid is an engine call (milliseconds per frame in all).
			if (++_litOnlyPruneFrame % 600 == 0)
				_litOnly.RemoveWhere(g => !IsInstanceValid(g));
			RegisterPendingLights();
			_localLights.RemoveAll(l => !IsInstanceValid(l));
			RebuildSkinnedIfChanged();
			bool gathering = Gathering(delta);
			if (_blasJobs.Count > 0 && !gathering)
				FinishBlasJobs(wait: false); // meshes added at runtime: their BVHs were built in the background
			PollMaterialEdits();
			PumpNativeShaders();
			if (!gathering)
				UpdateTracedTextures(long.MaxValue);
		}
		UpdateCapsules();
		UpdateContactShadows();
		UpdateScreenGi();
		UpdateBoneBoxes();
		UpdateVolumeDebug();
		UpdateFps();
		AddWaitingLevelVolumes();
		UpdateStreaming(delta);
	}

	// ---------------------------------------------------------------- bone boxes (ShowBoneBoxes)

	private RCGIMeshDebug _boneBoxes;

	private void UpdateBoneBoxes()
	{
		if (ShowBoneBoxes && _boneBoxes == null)
		{
			_boneBoxes = new RCGIMeshDebug { Name = "BoneBoxes", Scene = this };
			AddChild(_boneBoxes, false, InternalMode.Back); // never saved, not in the scene dock
		}
		if (_boneBoxes != null && _boneBoxes.IsNodeReady())
			_boneBoxes.Visible = ShowBoneBoxes; // (its _Ready hides it)
	}

	private RCGIVolumeDebug _volumeDebug;

	private void UpdateVolumeDebug()
	{
		if (ShowCameraVolumes && _volumeDebug == null)
		{
			_volumeDebug = new RCGIVolumeDebug { Name = "CameraVolumeBoxes", Scene = this };
			AddChild(_volumeDebug, false, InternalMode.Back); // never saved, not in the scene dock
		}
		if (_volumeDebug != null && _volumeDebug.IsNodeReady())
			_volumeDebug.Visible = ShowCameraVolumes;
	}

	private CanvasLayer _fpsLayer;
	private Label _fpsLabel;
	private int _fpsFrames;
	private long _fpsTicks;

	private void UpdateFps()
	{
		if (Engine.IsEditorHint())
			return;
		if (ShowFps && _fpsLayer == null)
		{
			_fpsLayer = new CanvasLayer { Name = "Fps", Layer = 128 };
			_fpsLabel = new Label
			{
				HorizontalAlignment = HorizontalAlignment.Right,
				AnchorLeft = 1f,
				AnchorRight = 1f,
				OffsetLeft = -200f,
				OffsetRight = -8f,
				OffsetTop = 4f,
				GrowHorizontal = Control.GrowDirection.Begin,
				MouseFilter = Control.MouseFilterEnum.Ignore,
			};
			_fpsLabel.AddThemeFontSizeOverride("font_size", 20);
			_fpsLabel.AddThemeColorOverride("font_outline_color", Colors.Black);
			_fpsLabel.AddThemeConstantOverride("outline_size", 6);
			_fpsLayer.AddChild(_fpsLabel);
			AddChild(_fpsLayer, false, InternalMode.Back); // never saved, not in the scene dock
		}
		if (_fpsLayer == null)
			return;
		_fpsLayer.Visible = ShowFps;
		// Refreshed every 100 ms: the average rate of the frames since the last refresh.
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		if (!ShowFps || _fpsTicks == 0)
		{
			_fpsTicks = ShowFps ? now : 0;
			_fpsFrames = 0;
			return;
		}
		_fpsFrames++;
		long elapsed = now - _fpsTicks;
		if (elapsed < System.Diagnostics.Stopwatch.Frequency / 10)
			return;
		double fps = _fpsFrames * (double)System.Diagnostics.Stopwatch.Frequency / elapsed;
		_fpsLabel.Text = $"{fps:0} fps";
		_fpsTicks = now;
		_fpsFrames = 0;
	}

	// ---------------------------------------------------------------- contact shadows

	private RCGIContactShadows _contact;
	// Where the effect is attached: a camera's or the WorldEnvironment's compositor (Created: ours).
	private readonly List<(Node Owner, Compositor Comp, bool Created)> _contactHosts = [];
	private readonly float[] _contactLights = new float[16];
	private readonly List<(float Score, Light3D Light)> _contactCandidates = [];
	private bool _contactOn;
	private int _contactScale;

	// Viewports in the tree besides the root (SubViewports, windows): those showing this world through a
	// camera of their own (mirrors, security monitors, split screen) get the screen effects too.
	private readonly HashSet<Viewport> _subViewports = [];

	/// The cameras the screen effects (contact shadows, screen GI) are attached to: the editor's 3D views
	/// for the editor preview; in the game the main viewport's camera first (the contact shadows pick
	/// lights around it), then every other viewport's camera that renders this world.
	private void ViewCameras(List<Camera3D> cameras)
	{
		cameras.Clear();
#if TOOLS
		if (_isPreview)
		{
			for (int i = 0; i < 4; i++)
				if (EditorInterface.Singleton.GetEditorViewport3D(i)?.GetCamera3D() is Camera3D ec)
					cameras.Add(ec);
			return;
		}
#endif
		Viewport main = GetViewport();
		if (main?.GetCamera3D() is Camera3D cam)
			cameras.Add(cam);
		World3D world = main?.FindWorld3D();
		if (world == null)
			return;
		_subViewports.RemoveWhere(v => !IsInstanceValid(v));
		foreach (Viewport vp in _subViewports)
		{
			if (vp == main || vp.Disable3D || !vp.IsInsideTree() || (vp is SubViewport sv && sv.RenderTargetUpdateMode == SubViewport.UpdateMode.Disabled))
				continue;
			if (vp.GetCamera3D() is Camera3D c && !cameras.Contains(c) && vp.FindWorld3D() == world)
				cameras.Add(c);
		}
	}

	private readonly List<Camera3D> _effectCameras = [];

	/// Contact shadows (RCGIContactShadows): attached to the camera(s) while ContactShadows > 0, fed the
	/// 4 strongest shadow-casting lights at the camera every frame.
	private void UpdateContactShadows()
	{
		if (ContactShadows <= 0f)
		{
			DetachContactShadows();
			return;
		}
		_contact ??= new RCGIContactShadows();
		List<Camera3D> cameras = _effectCameras;
		ViewCameras(cameras);
		_contactHosts.RemoveAll(h => !IsInstanceValid(h.Owner));
		foreach (Camera3D c in cameras)
			AttachContactShadows(c);
		if (cameras.Count == 0)
			return;

		// The strongest shadow-casting lights where the camera is.
		Vector3 at = cameras[0].GlobalPosition;
		_contactCandidates.Clear();
		if (Sun != null && IsInstanceValid(Sun) && Sun.ShadowEnabled && Sun.IsVisibleInTree())
			_contactCandidates.Add((Sun.LightEnergy * 4f, Sun));
		foreach (Light3D l in _localLights)
		{
			if (!IsInstanceValid(l) || !l.ShadowEnabled || !l.IsVisibleInTree() || l.LightEnergy <= 0f)
				continue;
			float range = l is OmniLight3D o ? o.OmniRange : l is SpotLight3D sp ? sp.SpotRange : 10f;
			float d = l.GlobalPosition.DistanceTo(at);
			if (d > range + 2f)
				continue;
			Color c = l.LightColor;
			float falloff = Mathf.Clamp(1f - d / (range + 2f), 0f, 1f);
			_contactCandidates.Add((l.LightEnergy * (0.3f * c.R + 0.6f * c.G + 0.1f * c.B) * falloff * falloff, l));
		}
		_contactCandidates.Sort((a, b) => b.Score.CompareTo(a.Score));
		var lights = new float[16];
		var ranges = new float[4];
		var reach = new float[4];
		for (int k = 0; k < 4 && k < _contactCandidates.Count; k++)
		{
			Light3D l = _contactCandidates[k].Light;
			bool directional = l is DirectionalLight3D;
			Vector3 v = directional ? l.GlobalBasis.Z.Normalized() : l.GlobalPosition; // to the light / its position
			lights[k * 4] = v.X; lights[k * 4 + 1] = v.Y; lights[k * 4 + 2] = v.Z;
			lights[k * 4 + 3] = directional ? 2f : 1f;
			ranges[k] = Mathf.Max(ContactShadowLength, 0.01f);
			reach[k] = l is OmniLight3D om ? om.OmniRange : l is SpotLight3D sl ? sl.SpotRange : 1e9f;
		}
		_contact.SetLights(lights, ranges, reach, Mathf.Clamp(ContactShadows, 0f, 1f), Mathf.Max(0.2f, ContactShadowLength));
		_contact.SetQuality(ContactShadowResolution, ContactShadowSteps);
		_contact.UpdateTextures();
		if (_contactOn && _contactScale != Math.Clamp(ContactShadowResolution, 1, 4))
		{
			_contactScale = Math.Clamp(ContactShadowResolution, 1, 4);
			SetMaterialParam(RCGISN.rcgi_contact_scale, _contactScale);
		}
		if (!_contactOn && _contact.Ready)
		{
			_contactOn = true;
			SetMaterialParam(RCGISN.rcgi_contact_mask, _contact.Mask);
			SetMaterialParam(RCGISN.rcgi_contact_mask_depth, _contact.MaskDepth);
			_contactScale = Math.Clamp(ContactShadowResolution, 1, 4);
			SetMaterialParam(RCGISN.rcgi_contact_scale, _contactScale);
			SetMaterialParam(RCGISN.rcgi_contact_on, true);
		}
		if (_contactOn && !_contactLights.AsSpan().SequenceEqual(lights))
		{
			Array.Copy(lights, _contactLights, 16);
			SetMaterialParam(RCGISN.rcgi_contact_lights, lights);
		}
	}

	private void AttachContactShadows(Camera3D cam) => AttachEffect(_contact, cam, _contactHosts);

	/// Adds `effect` to the camera's compositor, else (in the game) to the WorldEnvironment's, else gives
	/// the camera a compositor of its own. (A camera's compositor replaces the environment's, so one is
	/// only created where neither has one.) `hosts` remembers where, for DetachEffect.
	private void AttachEffect(CompositorEffect effect, Camera3D cam, List<(Node Owner, Compositor Comp, bool Created)> hosts)
	{
		foreach (var h in hosts)
			if (h.Comp.CompositorEffects.Contains(effect) && (h.Owner == cam || (cam.Compositor == null && h.Owner is WorldEnvironment)))
				return;
		Node owner = cam;
		Compositor comp = cam.Compositor;
		bool created = false;
		if (comp == null && !_isPreview && FindFirst<WorldEnvironment>() is WorldEnvironment we && we.Compositor != null)
		{
			owner = we;
			comp = we.Compositor;
		}
		if (comp == null)
		{
			comp = new Compositor();
			cam.Compositor = comp;
			created = true;
		}
		Godot.Collections.Array<CompositorEffect> effects = comp.CompositorEffects;
		if (!effects.Contains(effect))
		{
			effects.Add(effect);
			comp.CompositorEffects = effects;
		}
		hosts.Add((owner, comp, created));
	}

	/// Takes `effect` out of the compositors it was added to; a compositor we created goes once it holds
	/// nothing else (the other effect may still use it).
	private static void DetachEffect(CompositorEffect effect, List<(Node Owner, Compositor Comp, bool Created)> hosts)
	{
		foreach (var (owner, comp, created) in hosts)
		{
			if (!IsInstanceValid(owner) || !IsInstanceValid(comp))
				continue;
			Godot.Collections.Array<CompositorEffect> effects = comp.CompositorEffects;
			if (effects.Remove(effect))
				comp.CompositorEffects = effects;
			if (created && effects.Count == 0 && owner is Camera3D cam && cam.Compositor == comp)
			{
				cam.Compositor = null;
				comp.Dispose(); // ours: let it go now, not at a GC after the renderer is gone
			}
		}
		hosts.Clear();
	}

	private void DetachContactShadows()
	{
		if (_contact != null)
		{
			DetachEffect(_contact, _contactHosts);
			_contact.Release(); // GPU resources freed while the renderer still runs
			_contact.Dispose();
		}
		_contactHosts.Clear();
		_contact = null;
		if (_contactOn)
		{
			_contactOn = false;
			SetMaterialParam(RCGISN.rcgi_contact_on, false);
			SetMaterialParam(RCGISN.rcgi_contact_mask, new Variant()); // see DetachScreenGi
			SetMaterialParam(RCGISN.rcgi_contact_mask_depth, new Variant());
			Array.Clear(_contactLights);
		}
	}

	// ---------------------------------------------------------------- GI at reduced resolution (GiResolution)

	private RCGIScreenGi _screenGi;
	private float[] _moverBoxes = [];
	private int _moversCurrent;

	/// Moving objects for the screen GI (RCGIManager.PushMoverBoxes): 12 floats per box, the first
	/// `current` where they are now, the rest where they were lately.
	public void SetMoverBoxes(float[] boxes, int current)
	{
		_moverBoxes = boxes;
		_moversCurrent = current;
		if (_screenGi != null)
		{
			_screenGi.MoversCurrent = current;
			_screenGi.Movers = boxes;
		}
	}
	private readonly List<(Node Owner, Compositor Comp, bool Created)> _screenGiHosts = [];
	private bool _screenGiOn;
	private RCGIScreenGi.Inputs _screenGiInputs;
	private float _reflectRoughness = -1f; // what the materials were given (rcgi_reflect_roughness)
	private int _reflectScale = 1; // likewise (rcgi_reflect_scale; the shader's default)

	/// RCGIScreenGi attached to the camera(s) while the materials use the GI (at any GiResolution: the opaque
	/// materials' GI comes only from it), fed the materials' GI inputs (textures, region table, biases) whenever they change.
	private void UpdateScreenGi()
	{
		int scale = Mathf.Clamp(GiResolution, 1, 32);
		if (EffectiveMode != ModeRc)
		{
			DetachScreenGi();
			return;
		}
		_screenGi ??= new RCGIScreenGi();
		_screenGi.Movers = _moverBoxes;
		_screenGi.MoversCurrent = _moversCurrent;
		List<Camera3D> cameras = _effectCameras;
		ViewCameras(cameras);
		_screenGi.DynRays = 1 << Math.Clamp(System.Numerics.BitOperations.Log2((uint)Math.Max(DynamicLightBounceRays, 1)), 4, 8); // 16..256
		_screenGi.DynStrength = Mathf.Max(DynamicLightBounce, 0f);
		ulong nowUsec = Time.GetTicksUsec();
		float frameDt = _dynBlendUsec == 0 ? 1f / 60f : Mathf.Clamp((nowUsec - _dynBlendUsec) / 1e6f, 0f, 0.25f);
		_dynBlendUsec = nowUsec;
		_screenGi.DynBlend = DynamicLightBounceBlend <= 0f ? 1f : 1f - Mathf.Exp(-frameDt / DynamicLightBounceBlend);
		_screenGi.DynLights = PackDynamicLights(cameras.Count > 0 && IsInstanceValid(cameras[0]) ? cameras[0].GlobalPosition : Vector3.Zero);
		_screenGiHosts.RemoveAll(h => !IsInstanceValid(h.Owner));
		foreach (Camera3D c in cameras)
			AttachEffect(_screenGi, c, _screenGiHosts);

		// What the materials sample, handed to the effect when anything differs.
		Texture2Drd Tex(StringName n) => _materialParams.TryGetValue(n, out Variant v) ? v.Obj as Texture2Drd : null;
		float F(StringName n, float d) => _materialParams.TryGetValue(n, out Variant v) ? (float)v.AsDouble() : d;
		int I(StringName n, int d) => _materialParams.TryGetValue(n, out Variant v) ? v.AsInt32() : d;
		bool B(StringName n, bool d) => _materialParams.TryGetValue(n, out Variant v) ? v.AsBool() : d;
		var inp = new RCGIScreenGi.Inputs
		{
			ProbeData = Tex(RCGISN.rc_probe_data),
			Irradiance = Tex(RCGISN.rc_irradiance),
			Visibility = Tex(RCGISN.rc_visibility),
			RegionCount = I(RCGISN.rc_region_count, 0),
			VisRes = I(RCGISN.rc_vis_res, 12),
			Tile = I(RCGISN.rc_tile, 8),
			Scale = scale,
			VisRange = F(RCGISN.rc_vis_range, 2f),
			NormalBias = F(RCGISN.rc_normal_bias, 0.25f),
			ViewBias = F(RCGISN.rc_view_bias, 0.25f),
			UseVisibility = B(RCGISN.rc_use_visibility, true),
			SmoothVisibility = B(RCGISN.rc_smooth_visibility, true),
			Rc = Rc,
			Reflections = Reflections,
			ReflectRoughness = Mathf.Clamp(ReflectionMaxRoughness, 0f, 1f),
			ReflectDistance = Mathf.Max(ReflectionDistance, 0.1f),
			Energy = F(RCGISN.rc_energy, 1f),
			ReflectScale = Math.Clamp(ReflectionResolution, 1, 8),
			ReflectShadowed = Math.Clamp(ReflectionShadowedLights, 0, 4),
			ReflectBlur = Mathf.Max(ReflectionBlur, 0f),
			ReflectTemporal = ReflectionTemporal,
			ReflectSpread = Math.Clamp(ReflectionTemporalSpread, 2, 4),
			ReflectBounces = Math.Clamp(ReflectionBounces, 1, 4),
		};
		if (_materialParams.TryGetValue(RCGISN.rc_region_table, out Variant table))
		{
			float[] t = table.AsFloat32Array();
			Array.Copy(t, inp.RegionTable, Math.Min(t.Length, inp.RegionTable.Length));
		}
		_screenGi.UpdateTextures();
		if (!SameInputs(inp, _screenGiInputs))
		{
			_screenGiInputs = inp;
			_screenGi.SetInputs(inp);
		}
		if (_screenGi.Ready && !_screenGiOn)
		{
			_screenGiOn = true;
			SetMaterialParam(RCGISN.rcgi_screen_gi, _screenGi.Gi);
			SetMaterialParam(RCGISN.rcgi_reflection, _screenGi.Reflection);
			SetMaterialParam(RCGISN.rcgi_screen_gi_on, true);
		}
		bool reflect = _screenGiOn && Reflections && Rc != null;
		float maxRough = reflect ? Mathf.Clamp(ReflectionMaxRoughness, 0f, 1f) : -1f; // < 0: off
		if (maxRough != _reflectRoughness)
		{
			_reflectRoughness = maxRough;
			SetMaterialParam(RCGISN.rcgi_reflect_roughness, maxRough);
		}
		int reflectScale = Math.Clamp(ReflectionResolution, 1, 8);
		if (reflectScale != _reflectScale)
		{
			_reflectScale = reflectScale;
			SetMaterialParam(RCGISN.rcgi_reflect_scale, reflectScale);
		}
	}

	private static bool SameInputs(RCGIScreenGi.Inputs a, RCGIScreenGi.Inputs b) =>
		b != null && a.ProbeData == b.ProbeData && a.Irradiance == b.Irradiance && a.Visibility == b.Visibility
		&& a.RegionCount == b.RegionCount && a.VisRes == b.VisRes && a.Tile == b.Tile && a.Scale == b.Scale
		&& a.VisRange == b.VisRange && a.NormalBias == b.NormalBias && a.ViewBias == b.ViewBias
		&& a.UseVisibility == b.UseVisibility && a.SmoothVisibility == b.SmoothVisibility
		&& a.Rc == b.Rc && a.Reflections == b.Reflections && a.ReflectRoughness == b.ReflectRoughness
		&& a.ReflectDistance == b.ReflectDistance && a.Energy == b.Energy && a.ReflectScale == b.ReflectScale
		&& a.ReflectShadowed == b.ReflectShadowed && a.ReflectBlur == b.ReflectBlur
		&& a.ReflectTemporal == b.ReflectTemporal && a.ReflectSpread == b.ReflectSpread && a.ReflectBounces == b.ReflectBounces
		&& a.RegionTable.AsSpan().SequenceEqual(b.RegionTable);

	private void DetachScreenGi()
	{
		if (_screenGiOn)
		{
			_screenGiOn = false;
			SetMaterialParam(RCGISN.rcgi_screen_gi_on, false);
			// Not left pointing at textures that are freed below: a material with an empty texture
			// can't be drawn at all ("uniforms were never supplied").
			SetMaterialParam(RCGISN.rcgi_screen_gi, new Variant());
			SetMaterialParam(RCGISN.rcgi_reflection, new Variant());
			_reflectRoughness = -1f;
			SetMaterialParam(RCGISN.rcgi_reflect_roughness, -1f);
		}
		if (_screenGi != null)
		{
			DetachEffect(_screenGi, _screenGiHosts);
			_screenGi.Release();
			_screenGi.Dispose();
		}
		_screenGiHosts.Clear();
		_screenGi = null;
		_screenGiInputs = null;
	}

	// ---------------------------------------------------------------- skeleton mesh occlusion capsules

	private const int MaxCapsules = 64;
	private const int CapsuleFloats = MaxCapsules * 8 + 4; // + the bounding sphere in the last texel
	private readonly float[] _capsules = new float[CapsuleFloats], _capsulesUploaded = new float[CapsuleFloats];
	private ImageTexture _capsuleTexture;
	private int _capsuleCount = -1;
	private float _capsuleStrength = -1f;

	/// Capsules for the material's skeleton mesh occlusion (rcgi_surface: rcgi_capsules, 2 texels each:
	/// end a + radius, end b, then the bounding sphere in texel MaxCapsules * 2), from the skinned pieces' boxes at their current pose. Only while
	/// SkeletonMeshesAffectGi is off (otherwise the probes already see the skeleton meshes).
	private readonly SortedSet<int> _capsuleSlots = []; // mesh slots that held a skeleton mesh piece
	private readonly List<int> _capsuleGone = [];

	private void UpdateCapsules()
	{
		int n = 0;
		Vector3 lo = Vector3.Inf, hi = -Vector3.Inf;
		if (!_skeletonMeshesAffectGi && SkeletonMeshOcclusion > 0f)
		{
			int boxes = _boxes.Count;
			// Only the slots skeleton mesh pieces were put in (walking every traced mesh piece of the level,
			// each with a Godot validity check, cost ~0.5 ms of main thread a frame in a big level). A slot
			// reused by something else drops out here.
			_capsuleGone.Clear();
			foreach (int i in _capsuleSlots)
			{
				if (n >= MaxCapsules)
					break;
				MeshSource m = i < _meshes.Count ? _meshes[i] : default;
				if (m.Skeleton == null)
				{
					_capsuleGone.Add(i);
					continue;
				}
				if (!m.Alive || m.Deform != null || !IsInstanceValid(m.Node) || !PrimVisible(boxes + i))
					continue;
				Transform3D xf = MeshTransform(i);
				Vector3 h = (m.Blas.Hi - m.Blas.Lo) * 0.5f;
				Vector3 c = xf * ((m.Blas.Lo + m.Blas.Hi) * 0.5f);
				Vector3 ax = xf.Basis.Column0 * h.X, ay = xf.Basis.Column1 * h.Y, az = xf.Basis.Column2 * h.Z;
				float lx = ax.Length(), ly = ay.Length(), lz = az.Length();
				Vector3 axis;
				float len, r;
				if (lx >= ly && lx >= lz) { axis = ax; len = lx; r = 0.5f * (ly + lz); }
				else if (ly >= lz) { axis = ay; len = ly; r = 0.5f * (lx + lz); }
				else { axis = az; len = lz; r = 0.5f * (lx + ly); }
				r *= SkeletonMeshOcclusionRadius;
				Vector3 dir = len > 1e-5f ? axis / len : Vector3.Up;
				float half = Mathf.Max(len - r, 0f);
				Vector3 a = c - dir * half, b = c + dir * half;
				int o = n * 8;
				_capsules[o] = a.X; _capsules[o + 1] = a.Y; _capsules[o + 2] = a.Z; _capsules[o + 3] = r;
				_capsules[o + 4] = b.X; _capsules[o + 5] = b.Y; _capsules[o + 6] = b.Z; _capsules[o + 7] = 0f;
				Vector3 ext = Vector3.One * (half + r);
				lo = lo.Min(c - ext);
				hi = hi.Max(c + ext);
				n++;
			}
			foreach (int i in _capsuleGone)
				_capsuleSlots.Remove(i);
		}
		if (n != _capsuleCount)
		{
			_capsuleCount = n;
			SetMaterialParam(RCGISN.rcgi_capsule_count, n);
		}
		if (n == 0)
			return;
		// Shading skips points outside this sphere: the occlusion is negligible beyond ~4 radii. It goes in
		// the texture's last texel: a material param changing every frame (an animated player) has to be set
		// on every material of the level, which cost ~0.4 ms of main thread a frame in a big level.
		Vector3 centre = (lo + hi) * 0.5f;
		int bo = MaxCapsules * 8;
		_capsules[bo] = centre.X; _capsules[bo + 1] = centre.Y; _capsules[bo + 2] = centre.Z;
		_capsules[bo + 3] = (hi - lo).Length() * 0.5f + 1.5f;
		if (SkeletonMeshOcclusion != _capsuleStrength)
		{
			_capsuleStrength = SkeletonMeshOcclusion;
			SetMaterialParam(RCGISN.rcgi_capsule_strength, SkeletonMeshOcclusion);
		}
		if (_capsuleTexture != null && _capsules.AsSpan(0, n * 8).SequenceEqual(_capsulesUploaded.AsSpan(0, n * 8))
			&& _capsules.AsSpan(bo, 4).SequenceEqual(_capsulesUploaded.AsSpan(bo, 4)))
			return;
		Array.Copy(_capsules, _capsulesUploaded, CapsuleFloats);
		var bytes = new byte[CapsuleFloats * 4];
		Buffer.BlockCopy(_capsules, 0, bytes, 0, bytes.Length);
		Image img = Image.CreateFromData(MaxCapsules * 2 + 1, 1, false, Image.Format.Rgbaf, bytes);
		if (_capsuleTexture == null)
		{
			_capsuleTexture = ImageTexture.CreateFromImage(img);
			SetMaterialParam(RCGISN.rcgi_capsules, _capsuleTexture);
		}
		else
		{
			_capsuleTexture.Update(img);
		}
	}

	private static bool InGroupUp(Node node, StringName group)
	{
		for (Node n = node; n != null; n = n.GetParent())
			if (n.IsInGroup(group))
				return true;
		return false;
	}

	/// The longest side (m) of everything drawn in the RigidBody3D this mesh is part of; 0 = in none.
	private static float LooseSizeOf(MeshInstance3D mi)
	{
		Node n = mi.GetParent();
		while (n != null && n is not RigidBody3D)
			n = n.GetParent();
		if (n is not RigidBody3D body)
			return 0f;
		// In the body's space (however it is turned now), at its scale in the world.
		Transform3D toBody = body.GlobalTransform.Orthonormalized().AffineInverse();
		Aabb all = toBody * mi.GlobalTransform * mi.GetAabb();
		foreach (Node other in body.FindChildren("*", "MeshInstance3D", true, false))
			if (other is MeshInstance3D part && part != mi && part.Mesh != null)
				all = all.Merge(toBody * part.GlobalTransform * part.GetAabb());
		return Mathf.Max(all.GetLongestAxisSize(), 1e-3f);
	}

	private bool ShouldTrack(Node3D mi)
	{
		if (IsAncestorOf(mi) && (_bakedCsg == null || !_bakedCsg.IsAncestorOf(mi)))
			return false; // our own debug meshes
		if (_isPreview && mi.Owner == null)
			return false; // editor helpers (volume outlines, gizmos): not part of the edited scene
		bool inGroup = false;
		for (Node n = mi; n != null; n = n.GetParent())
		{
			if (n.IsInGroup(RCGISN.rcgi_ignore) || n is RCGIVolume)
				return false;
			inGroup |= n.IsInGroup(RCGISN.rcgi);
		}
		return inGroup || (_level != null && _level.IsAncestorOf(mi)) || InShared(mi);
	}

	/// The material a surface really uses, seen through our own conversion (a node that left and came
	/// back still carries the GI material we gave it). A custom ShaderMaterial: the stand-in it is traced as
	/// (RCGI.Materials.cs), or null if RCGI leaves it alone.
	private BaseMaterial3D SourceMaterial(Material m)
	{
		if (m is BaseMaterial3D b)
			return b;
		if (m is not ShaderMaterial sm)
			return null;
		return _sourceOf.TryGetValue(sm, out BaseMaterial3D src) ? src : CustomStandIn(sm);
	}

	/// The GI material for a source material: for a StandardMaterial3D rcgi_surface until the engine's own
	/// code for it arrives (RCGI.Materials.cs), for a custom shader the shader itself or an injected copy.
	private ShaderMaterial Convert(BaseMaterial3D src)
	{
		if (_converted.TryGetValue(src, out ShaderMaterial sm))
			return sm;
		bool getsGi = true;
		if (_custom.TryGetValue(src, out CustomInfo custom))
		{
			sm = CustomGiMaterial(custom, out getsGi);
		}
		else
		{
			sm = new ShaderMaterial { Shader = SurfaceShader(src) };
			RequestNative(src);
		}
		ApplySourceParams(sm, src);
		if (getsGi)
		{
			// Everything the GI managers set so far (mode, probe textures, energy, debug view...).
			foreach (var (name, value) in _materialParams)
				sm.SetShaderParameter(name, value);
			_levelMaterials.Add(sm);
		}
		_converted[src] = sm;
		_sourceOf[sm] = src;
		_materialSigs[src] = MaterialSignature(src);
		return sm;
	}

	/// The source material's own values on its GI material (Convert, and again when it is edited).
	private void ApplySourceParams(ShaderMaterial sm, BaseMaterial3D src)
	{
		if (_custom.TryGetValue(src, out CustomInfo custom))
		{
			if (sm != custom.User)
				CopyCustomParams(sm, custom);
			return;
		}
		sm.NextPass = src.NextPass;
		sm.RenderPriority = src.RenderPriority;
		if (_native.TryGetValue(src, out NativeInfo native))
		{
			CopyNativeParams(sm, src, native);
			return;
		}
		sm.SetShaderParameter(RCGISN.albedo, src.AlbedoColor);
		if (src.AlbedoTexture != null)
			sm.SetShaderParameter(RCGISN.albedo_texture, src.AlbedoTexture);
		if (src.NormalEnabled && src.NormalTexture != null)
		{
			sm.SetShaderParameter(RCGISN.normal_texture, src.NormalTexture);
			sm.SetShaderParameter(RCGISN.normal_scale, src.NormalScale);
		}
		sm.SetShaderParameter(RCGISN.uv1_scale, src.Uv1Scale);
		sm.SetShaderParameter(RCGISN.uv1_offset, src.Uv1Offset);
		sm.SetShaderParameter(RCGISN.uv1_blend_sharpness, src.Uv1TriplanarSharpness);
		sm.SetShaderParameter(RCGISN.alpha_scissor_threshold, src.AlphaScissorThreshold);
		sm.SetShaderParameter(RCGISN.roughness, src.Roughness);
		sm.SetShaderParameter(RCGISN.metallic, src.Metallic);
		sm.SetShaderParameter(RCGISN.emission_color, src.Emission);
		ApplyEmissionScale(sm, src);
	}

	// ---------------------------------------------------------------- material edits

	private readonly Dictionary<BaseMaterial3D, string> _materialSigs = [];
	// PollMaterialEdits' round: the materials it looks at, and how far it got.
	private readonly List<BaseMaterial3D> _materialRound = [];
	private int _materialRoundAt;
	/// Frames one round over all materials takes: how late an edit is seen at most.
	private const int MaterialPollFrames = 15;

	/// Everything of a source material that its GI material or its traced colours depend on.
	private static string MaterialSignature(BaseMaterial3D m) =>
		$"{m.AlbedoColor}|{m.AlbedoTexture?.GetInstanceId()}|{m.Transparency}|{m.CullMode}|{m.EmissionEnabled}|{m.Emission}|" +
		$"{m.EmissionEnergyMultiplier}|{m.Roughness}|{m.Metallic}|{m.NormalEnabled}|{m.NormalTexture?.GetInstanceId()}|{m.NormalScale}|" +
		$"{m.Uv1Scale}|{m.Uv1Offset}|{m.Uv1Triplanar}|{m.Uv1WorldTriplanar}|{m.Uv1TriplanarSharpness}|{m.AlphaScissorThreshold}";

	/// A share of the materials each frame, all of them within MaterialPollFrames (all at once was a hitch of
	/// milliseconds): source materials edited since they were converted (inspector, scripts) update
	/// their GI material and the traced colours / transparency of everything using them; the GI then
	/// relights (or, for glass, re-traces) around those objects.
	private void PollMaterialEdits()
	{
		if (_materialRoundAt >= _materialRound.Count)
		{
			_materialRound.Clear();
			_materialRound.AddRange(_materialSigs.Keys);
			_materialRoundAt = 0;
		}
		int end = Math.Min(_materialRoundAt + (_materialRound.Count + MaterialPollFrames - 1) / MaterialPollFrames, _materialRound.Count);
		List<BaseMaterial3D> changed = null;
		for (; _materialRoundAt < end; _materialRoundAt++)
		{
			BaseMaterial3D src = _materialRound[_materialRoundAt];
			SyncMaterialValues(src);
			if (IsInstanceValid(src) && MaterialSignature(src) != _materialSigs[src])
				(changed ??= []).Add(src);
		}
		if (changed == null)
			return;
		_soundSlots = []; // what sound takes them for may have changed too
		_soundPrimsDirty = true;
		foreach (BaseMaterial3D src in changed)
		{
			_materialSigs[src] = MaterialSignature(src);
			ShaderMaterial sm = _converted[src];
			if (_native.ContainsKey(src))
				RequestNative(src); // a new transparency or culling is new engine code too
			else if (!_custom.ContainsKey(src))
				sm.Shader = SurfaceShader(src);
			ApplySourceParams(sm, src);
			bool transparent = src.Transparency != BaseMaterial3D.TransparencyEnum.Disabled;
			Color albedo = TracedAlbedo(src), transmit = transparent ? Transmittance(src) : default;
			float coverage = transparent ? Coverage(src) : 1f;
			Color emission = src.EmissionEnabled ? src.Emission.SrgbToLinear() : new Color(0, 0, 0);
			float energy = src.EmissionEnabled ? src.EmissionEnergyMultiplier : 0f;
			for (int i = 0; i < _boxes.Count; i++)
				if (_boxes[i].Alive && _boxes[i].Material == sm)
				{
					_structureChanged |= _boxes[i].Transparent != transparent // other BVH
						|| transparent // glass colour / coverage (packed beside the transmittance)
						|| _boxes[i].Spec != SurfaceSpec(src); // repacked
					_boxes[i] = _boxes[i] with { Albedo = albedo, Emission = emission, EmissionEnergy = energy, Transparent = transparent, Transmit = transmit,
						Coverage = coverage, Spec = SurfaceSpec(src) };
				}
			for (int i = 0; i < _meshes.Count; i++)
				if (_meshes[i].Alive && _meshes[i].Material == sm && _meshes[i].Skeleton == null)
				{
					_structureChanged |= _meshes[i].Transparent != transparent;
					MeshSource m = _meshes[i];
					m.Albedo = albedo;
					m.Emission = emission;
					m.EmissionEnergy = energy;
					m.Transparent = transparent;
					m.Transmit = transmit;
					m.Coverage = coverage;
					m.Tex = TracedTextureOf(src); // its layer is looked up again (UpdateTracedTextures)
					m.AlphaTest = IsAlphaTested(src) && m.Tex.Texture != null;
					m.AlphaCut = AlphaCutOf(src);
					m.Spec = SurfaceSpec(src);
					_meshes[i] = m;
					_structureChanged = true;
				}
		}
		_snapFrame = ulong.MaxValue; // re-read colours this frame
		RetraceTexturedBoxes(); // a box's texture set or removed
	}

	/// Instanced geometry RCGI lights but never traces: MultiMeshInstance3D (vegetation, scattered props) and
	/// GPUParticles3D. Their instances are too many and too small to trace, and leaves or grass in the GI would
	/// shade the ground and walls behind them as solid shells.
	private static bool IsLitOnlyKind(Node node) => node is MultiMeshInstance3D or GpuParticles3D;

	/// The meshes a MultiMeshInstance3D / GPUParticles3D draws (its mesh / its draw passes; null where none).
	private static Mesh[] LitOnlyMeshes(GeometryInstance3D g)
	{
		if (g is MultiMeshInstance3D mmi)
			return [mmi.Multimesh?.Mesh];
		if (g is GpuParticles3D p)
		{
			var list = new Mesh[p.DrawPasses];
			for (int pass = 0; pass < list.Length; pass++)
				list[pass] = p.GetDrawPassMesh(pass);
			return list;
		}
		return [];
	}

	/// Copies of meshes with GI materials on their surfaces (RegisterLitOnly), per source mesh.
	private readonly Dictionary<Mesh, Mesh> _litOnlyMeshes = [];
	/// Renderer-side mesh swaps of lit-only MultiMeshes: (node, draw pass (0), GI copy, source mesh).
	private readonly List<(GeometryInstance3D Node, int Pass, Mesh Copy, Mesh Source)> _litOnlySwaps = [];

	/// Gives a MultiMeshInstance3D / GPUParticles3D the GI's light, on the renderer only (nothing reaches the
	/// saved scene or the shared resources): one material for all its surfaces as the instance's material
	/// override, else (a MultiMesh with several materials) a copy of its mesh with each surface's GI material
	/// drawn in its place. It adds nothing to the traced scene, the probe placement or the sound.
	private void RegisterLitOnly(GeometryInstance3D g)
	{
		if (g == null || !_litOnly.Add(g))
			return;
		Mesh[] meshes = LitOnlyMeshes(g);
		BaseMaterial3D whole = SourceMaterial(g.MaterialOverride);
		BaseMaterial3D first = whole;
		bool same = true;
		foreach (Mesh mesh in meshes)
			for (int s = 0; mesh != null && s < mesh.GetSurfaceCount() && whole == null; s++)
			{
				BaseMaterial3D src = SourceMaterial(mesh.SurfaceGetMaterial(s));
				first ??= src;
				same &= src == first;
			}
		if (first == null)
			return;
		if (same)
		{
			ShaderMaterial sm = Convert(first);
			RenderingServer.InstanceGeometrySetMaterialOverride(g.GetInstance(), sm.GetRid());
			_rsOverrides.Add((g, -1, sm));
			return;
		}
		if (g is not MultiMeshInstance3D)
		{
			// The renderer's particles aren't reachable from here to swap their draw pass meshes.
			GD.PushWarning($"GI: '{g.Name}': particles with more than one material are left without the GI's light.");
			return;
		}
		for (int pass = 0; pass < meshes.Length; pass++)
		{
			if (meshes[pass] is not Mesh mesh)
				continue;
			if (!_litOnlyMeshes.TryGetValue(mesh, out Mesh copy))
			{
				copy = (Mesh)mesh.Duplicate();
				for (int s = 0; s < copy.GetSurfaceCount(); s++)
					if (SourceMaterial(mesh.SurfaceGetMaterial(s)) is BaseMaterial3D src)
						copy.SurfaceSetMaterial(s, Convert(src));
				_litOnlyMeshes[mesh] = copy;
			}
			_litOnlySwaps.Add((g, pass, copy, mesh));
			SwapLitOnlyMesh(g, pass, copy);
		}
	}

	private static void SwapLitOnlyMesh(GeometryInstance3D g, int pass, Mesh mesh)
	{
		if (g is MultiMeshInstance3D mmi && mmi.Multimesh != null)
			RenderingServer.MultimeshSetMesh(mmi.Multimesh.GetRid(), mesh.GetRid());
	}

	/// Starts tracking a mesh instance: converts its materials and adds its box / mesh pieces.
	private void Register(MeshInstance3D mi)
	{
		if (mi == null || mi.Mesh == null || !_tracked.Add(mi))
			return;
		_registerGen[mi] = ++_registerCount;
		_structureChanged = true;
		_snapFrame = ulong.MaxValue;
		_pollAll = true;
		BaseMaterial3D whole = SourceMaterial(mi.MaterialOverride);
		if (mi.IsInGroup(RCGISN.rcgi_untraced) || (mi.HasMeta(RCGISN.rcgi_untraced) && mi.GetMeta(RCGISN.rcgi_untraced).AsBool()))
		{
			// Lit, not traced (a stand-in is): only the materials.
			for (int surface = 0; surface < mi.Mesh.GetSurfaceCount(); surface++)
			{
				BaseMaterial3D src = whole ?? SourceMaterial(OwnSurfaceMaterial(mi, surface))
					?? SourceMaterial(mi.Mesh.SurfaceGetMaterial(surface));
				if (src != null)
					UseGiMaterial(mi, surface, Convert(src));
			}
			if (whole != null)
				DropWholeOverride(mi);
			return;
		}
		BaseMaterial3D boxSrc = mi.Mesh is BoxMesh boxMesh
			? whole ?? SourceMaterial(OwnSurfaceMaterial(mi, 0)) ?? SourceMaterial(boxMesh.Material) : null;
		if (mi.Mesh is BoxMesh box && !TexturedBox(boxSrc)) // textured: traced as a mesh below (its UVs)
		{
			BaseMaterial3D src = boxSrc;
			if (src == null)
				return;
			ShaderMaterial sm = Convert(src);
			UseGiMaterial(mi, 0, sm);
			if (whole != null)
				DropWholeOverride(mi);
			int slot = _freeBoxes.Count > 0 ? _freeBoxes.Pop() : _boxes.Count;
			bool transparent = src.Transparency != BaseMaterial3D.TransparencyEnum.Disabled;
			var source = new BoxSource
			{
				Alive = true,
				Node = mi,
				Size = box.Size,
				Transparent = transparent,
				Transmit = transparent ? Transmittance(src) : default,
				Coverage = transparent ? Coverage(src) : 1f,
				Albedo = TracedAlbedo(src),
				Emission = src.EmissionEnabled ? src.Emission.SrgbToLinear() : new Color(0, 0, 0),
				EmissionEnergy = src.EmissionEnabled ? src.EmissionEnergyMultiplier : 0f,
				Material = sm,
				Spec = SurfaceSpec(src),
				MovesGi = InGroupUp(mi, RCGISN.rcgi_moving_gi),
				LooseSize = LooseSizeOf(mi),
			};
			if (slot == _boxes.Count)
				_boxes.Add(source);
			else
				_boxes[slot] = source;

			if (_initialCollect && transparent)
			{
				// Glass: not solid for placement, but probes near it stay on (TransparentDistance).
				Transform3D t = mi.GlobalTransform;
				_sdfTransparent.Add(new Obb
				{
					Center = t.Origin,
					InvRotation = t.Basis.Orthonormalized().Transposed(),
					Half = t.Basis.Scale.Abs() * box.Size * 0.5f,
				});
			}
			if (_initialCollect && !transparent)
			{
				// Probe placement's distance field: the boxes present at start.
				Transform3D t = mi.GlobalTransform;
				var obb = new Obb
				{
					Center = t.Origin,
					InvRotation = t.Basis.Orthonormalized().Transposed(),
					Half = t.Basis.Scale.Abs() * box.Size * 0.5f,
				};
				_sdfBoxes.Add(obb);
				_staticSignature = null;
				if (source.EmissionEnergy > 0f && (source.Emission.R + source.Emission.G + source.Emission.B) > 0f)
				{
					_sdfEmissive.Add(obb); // glowing: probes keep EmissiveClearance from it
					RCGIBoxBvh.BoxBounds(t * new Transform3D(Basis.FromScale(box.Size), Vector3.Zero), out Vector3 elo, out Vector3 ehi);
					_sdfEmissiveBounds.Add(new Aabb(elo, ehi - elo));
				}
			}
			return;
		}

		if (_terrainNodes.Contains(mi) || mi.IsInGroup(RCGISN.rcgi_terrain) || (mi.HasMeta(RCGISN.rcgi_terrain) && mi.GetMeta(RCGISN.rcgi_terrain).AsBool()))
		{
			RegisterTerrain(mi, whole);
			return;
		}

		// Any other mesh: each surface with a StandardMaterial3D / ORMMaterial3D (material_override,
		// surface override or the mesh's own material) is converted and traced as its own instance(s).
		for (int surface = 0; surface < mi.Mesh.GetSurfaceCount(); surface++)
		{
			BaseMaterial3D src = whole ?? SourceMaterial(OwnSurfaceMaterial(mi, surface))
				?? SourceMaterial(mi.Mesh.SurfaceGetMaterial(surface));
			if (src == null)
				continue;
			ShaderMaterial sm = Convert(src);
			UseGiMaterial(mi, surface, sm);
			if (IsSkinned(mi.Mesh, surface))
				sm.SetShaderParameter(RCGISN.rcgi_capsule_receive, false); // skeleton meshes: no capsule self-occlusion (SSAO's job)
			bool transparent = src.Transparency != BaseMaterial3D.TransparencyEnum.Disabled;
			if (IsSkinned(mi.Mesh, surface))
			{
				// Hair cards, eyelashes on skeleton meshes: not in the GI (their alpha-cut shapes would be solid
				// shells shadowing the face), only in reflections, as solid surfaces of their average colour.
				if (transparent && _initialCollect)
					_untracedTransparent++;
				AddSkinnedSurface(mi, surface, src, sm, reflectOnly: transparent);
				continue;
			}
			var key = (mi.Mesh, surface);
			if (_noRoom.Contains(key))
				continue;
			int gen = _registerGen[mi];
			int s = surface;
			bool movesGi = InGroupUp(mi, RCGISN.rcgi_moving_gi);
			float looseSize = LooseSizeOf(mi);
			void Add(RCGIMeshBlas blas)
			{
				if (blas == null || !IsCurrent(mi, gen))
					return;
				AddMeshPiece(new MeshSource
				{
					Alive = true,
					Node = mi,
					Surface = s,
					Blas = blas,
					TwoSided = mi.HasMeta(RCGISN.rcgi_two_sided) && mi.GetMeta(RCGISN.rcgi_two_sided).AsBool(),
					Albedo = TracedAlbedo(src),
					Emission = src.EmissionEnabled ? src.Emission.SrgbToLinear() : new Color(0, 0, 0),
					EmissionEnergy = src.EmissionEnabled ? src.EmissionEnergyMultiplier : 0f,
					Material = sm,
					Transparent = transparent,
					Transmit = transparent ? Transmittance(src) : default,
					Coverage = transparent ? Coverage(src) : 1f,
					Tex = TracedTextureOf(src),
					AlphaTest = IsAlphaTested(src) && src.AlbedoTexture != null && !src.Uv1Triplanar,
					AlphaCut = AlphaCutOf(src),
					Spec = SurfaceSpec(src),
					MovesGi = movesGi,
					LooseSize = looseSize,
				});
				_structureChanged = true;
			}
			if (AddBudget > 0f && _loadSteps == null && src.AlbedoTexture != null && !src.Uv1Triplanar)
				_texWaiting.Enqueue(src.AlbedoTexture);
			if (_blasCache.TryGetValue(key, out RCGIMeshBlas cached))
				Add(cached);
			else
				// Built on a background task; the piece is added when it's done (FinishBlasJobs).
				QueueBlas(key, () => RCGIMeshBlas.StartRigid(mi.Mesh, s), $"{mi.Name} surface {surface}",
					pieces => _blasCache[key] = pieces.GetValueOrDefault(0), // null = can't be traced, don't retry
					pieces => Add(pieces.GetValueOrDefault(0)));
		}
		if (whole != null)
			DropWholeOverride(mi); // the per-surface GI materials take over
	}

	private bool AddMeshPiece(MeshSource piece)
	{
		int slot = _freeMeshes.Count > 0 ? _freeMeshes.Pop() : _meshes.Count;
		if (!AllocHitRange(slot, piece.Blas.TriCount, out piece.HitBase))
		{
			if (slot < _meshes.Count)
				_freeMeshes.Push(slot);
			GD.PushWarning($"GI: out of mesh hit ids; part of {piece.Node.Name} is lit but not traced.");
			return false;
		}
		if (slot == _meshes.Count)
			_meshes.Add(piece);
		else
			_meshes[slot] = piece;
		if (piece.Skeleton != null)
			_capsuleSlots.Add(slot);
		piece.Blas.Users++;
		return true;
	}

	/// Stops tracing a node: its slots are freed (and parked until reused). Its converted materials stay.
	private void Unregister(MeshInstance3D mi)
	{
		if (_tracked.Contains(mi))
			Unregister([mi]);
	}

	/// Any number of tracked meshes at once: one pass over the scene, and one change of it.
	private void Unregister(HashSet<MeshInstance3D> gone)
	{
		if (gone.Count == 0)
			return;
		_tracked.ExceptWith(gone);
		foreach (MeshInstance3D mi in gone)
			_registerGen.Remove(mi); // a BVH still being built for it isn't added (IsCurrent)
		if (_terrains.RemoveAll(t => gone.Contains(t.Node)) > 0)
			TerrainsChanged();
		_structureChanged = true;
		_snapFrame = ulong.MaxValue;
		for (int i = 0; i < _boxes.Count; i++)
			if (_boxes[i].Alive && _boxes[i].Node != null && gone.Contains(_boxes[i].Node))
			{
				_boxes[i] = _boxes[i] with { Alive = false };
				_freeBoxes.Push(i);
			}
		for (int i = 0; i < _meshes.Count; i++)
			if (_meshes[i].Alive && _meshes[i].Node is MeshInstance3D mesh && gone.Contains(mesh))
			{
				_meshes[i] = _meshes[i] with { Alive = false };
				_freeMeshes.Push(i);
				_deformStaticDirty |= _meshes[i].Deform != null;
				if (--_meshes[i].Blas.Users == 0)
					_noRoom.Clear(); // its space can be reclaimed: what didn't fit before may now
			}
	}

	/// A BoxMesh traced as a mesh instead of an oriented box: one with an albedo texture while TracedTextures
	/// shows textures (an oriented box has a single colour).
	private bool TexturedBox(BaseMaterial3D src)
		=> src?.AlbedoTexture != null && !src.Uv1Triplanar && TracedTextures != TracedTextureMode.Average;

	/// BoxMeshes whose texture now decides otherwise (TracedTextures switched on / off, a texture set or
	/// removed) are registered again, as boxes or as meshes.
	private void RetraceTexturedBoxes()
	{
		var traced = new Dictionary<MeshInstance3D, (bool AsBox, ShaderMaterial Material)>();
		foreach (BoxSource b in _boxes)
			if (b.Alive && b.Node != null)
				traced[b.Node] = (true, b.Material);
		foreach (MeshSource m in _meshes)
			if (m.Alive && m.Node is MeshInstance3D mi && mi.Mesh is BoxMesh)
				traced.TryAdd(mi, (false, m.Material));
		List<MeshInstance3D> redo = null;
		foreach (var (mi, (asBox, sm)) in traced)
			if (IsInstanceValid(mi) && mi.Mesh is BoxMesh && sm != null && asBox == TexturedBox(SourceMaterial(sm)))
				(redo ??= []).Add(mi);
		if (redo == null)
			return;
		foreach (MeshInstance3D mi in redo)
		{
			Unregister(mi);
			Register(mi);
		}
	}

	/// Runs a BVH build that appends to the shared node / triangle lists; rolls it back if the result
	/// doesn't fit TriangleCapacity, then reclaims the BVHs nothing uses any more and tries once more.
	/// Publishes the new data (BlasVersion) on success. noRoom: failed for lack of space only.
	private List<RCGIMeshBlas> BuildWithinCapacity(Func<(List<RCGIMeshBlas>, string)> build, string what, out bool noRoom)
	{
		noRoom = false;
		for (int attempt = 0; ; attempt++)
		{
			int nodes0 = _blasNodeList.Count, tris0 = _triangleList.Count;
			(List<RCGIMeshBlas> result, string error) = build();
			if (result == null || result.Count == 0)
			{
				_blasNodeList.RemoveRange(nodes0, _blasNodeList.Count - nodes0); // partial skinned builds
				_triangleList.RemoveRange(tris0, _triangleList.Count - tris0);
				GD.PushWarning($"GI: {what} is lit but not traced ({error}).");
				return null;
			}
			int tris = _triangleList.Count / RCGIMeshBlas.TriangleStride;
			int nodes = _blasNodeList.Count / RCGIBoxBvh.NodeStride;
			if (tris <= TriangleCapacity && nodes <= 2 * TriangleCapacity)
			{
				PublishBlas();
				return result;
			}
			_blasNodeList.RemoveRange(nodes0, _blasNodeList.Count - nodes0);
			_triangleList.RemoveRange(tris0, _triangleList.Count - tris0);
			if (attempt > 0 || !ReclaimUnused())
			{
				noRoom = true;
				GD.PushWarning($"GI: {what} ({tris - tris0 / RCGIMeshBlas.TriangleStride} triangles) doesn't fit TriangleCapacity " +
					$"({TriangleCapacity}, {tris0 / RCGIMeshBlas.TriangleStride} in use); it is lit but not traced.");
				return null;
			}
		}
	}

	private void PublishBlas()
	{
		_blasDirty = true; // applied by the next RefreshGeometry
		_blasEdits++;
	}

	private int _blasEdits; // changes to _blasNodeList / _triangleList

	/// Drops the cached BVHs no live piece uses (removed meshes) and packs the rest to the front of the
	/// buffers. Moved BVHs only change NodeBase / TriBase: node skip indices and hit ids are relative to
	/// them, so instances (re-packed next RefreshGeometry) and RC's cached hits stay valid.
	private bool ReclaimUnused()
	{
		int freedTris = 0;
		foreach (var key in new List<(Mesh, int)>(_blasCache.Keys))
			if (_blasCache[key] is { Users: 0 } b)
			{
				freedTris += b.TriCount;
				_blasCache.Remove(key);
			}
		foreach (var key in new List<(Mesh, int, Skin)>(_skinnedCache.Keys))
		{
			Dictionary<int, RCGIMeshBlas> pieces = _skinnedCache[key];
			if (pieces.Count == 0)
				continue;
			bool used = false;
			foreach (RCGIMeshBlas p in pieces.Values)
				used |= p.Users > 0;
			if (used)
				continue;
			foreach (RCGIMeshBlas p in pieces.Values)
				freedTris += p.TriCount;
			_skinnedCache.Remove(key);
			_deformTemplates.Remove(key);
		}
		foreach (RCGIMeshBlas d in new List<RCGIMeshBlas>(_deformBlas))
			if (d.Users == 0)
			{
				freedTris += d.TriCount;
				_deformBlas.Remove(d);
			}
		foreach (Dictionary<int, RCGIMeshBlas> pieces in _staleSkinned)
			foreach (RCGIMeshBlas p in pieces.Values)
				freedTris += p.Users == 0 ? p.TriCount : 0;
		_staleSkinned.RemoveAll(pieces => { foreach (RCGIMeshBlas p in pieces.Values) if (p.Users > 0) return false; return true; });
		if (freedTris == 0)
			return false;

		var live = new List<RCGIMeshBlas>();
		foreach (RCGIMeshBlas b in _blasCache.Values)
			if (b != null)
				live.Add(b);
		foreach (Dictionary<int, RCGIMeshBlas> pieces in _skinnedCache.Values)
			live.AddRange(pieces.Values);
		live.AddRange(_deformBlas);
		live.Sort((a, b) => a.TriBase.CompareTo(b.TriBase));
		byte[] nodes = _blasNodeList.ToArray(), tris = _triangleList.ToArray();
		_blasNodeList.Clear();
		_triangleList.Clear();
		_blasCompacted = true;
		foreach (RCGIMeshBlas b in live)
		{
			int nodeBase = _blasNodeList.Count / RCGIBoxBvh.NodeStride, triBase = _triangleList.Count / RCGIMeshBlas.TriangleStride;
			_blasNodeList.AddRange(new ArraySegment<byte>(nodes, b.NodeBase * RCGIBoxBvh.NodeStride, b.NodeCount * RCGIBoxBvh.NodeStride));
			_triangleList.AddRange(new ArraySegment<byte>(tris, b.TriBase * RCGIMeshBlas.TriangleStride, b.TriCount * RCGIMeshBlas.TriangleStride));
			b.NodeBase = nodeBase;
			b.TriBase = triBase;
		}
		_structureChanged = true;
		_snapFrame = ulong.MaxValue;
		PublishBlas();
		RCGILog.Info($"GI: reclaimed {freedTris} triangles of unused mesh BVHs; {_triangleList.Count / RCGIMeshBlas.TriangleStride} of {TriangleCapacity} in use.");
		return true;
	}

	private double _blasMs, _textureMs;
	private int _skinnedBones, _skinnedPieces;

	/// Groups a skinned surface's binds into rigid pieces: binds -> their bones, then, deepest bones first,
	/// a bone whose piece (world size at load, including what its children already handed it) is smaller
	/// than MinBonePieceSize (or is a leaf, with MergeLeafBones) hands everything to its parent - if that
	/// parent has its own triangles in this surface. Each bind maps to its final bone and that
	/// bone's bind pose (from the skin, or derived from the skeleton rest for bones without one).
	private Dictionary<int, (int Piece, Transform3D Space)> PlanBonePieces(SkeletonRest skeleton, Transform3D[] bindPoses,
		int[] bindBones, Transform3D meshToWorld, Dictionary<int, Aabb> bindBounds)
	{
		int boneCount = skeleton.Parent.Length;
		var boneBox = new Dictionary<int, Aabb>();
		int anyBind = -1;
		foreach (var (bind, box) in bindBounds)
		{
			if (bind >= bindPoses.Length || bindBones[bind] < 0 || bindBones[bind] >= boneCount)
				continue;
			int bone = bindBones[bind];
			// World size at the rest pose, through the same chain skinning uses (node x bone pose x bind
			// pose): mesh vertices aren't in the node's units (her armature is scaled 0.005; the bind
			// poses scale back up), so meshToWorld alone made every piece ~200x too small.
			Aabb w = (meshToWorld * skeleton.GlobalRest[bone] * bindPoses[bind]) * box;
			boneBox[bone] = boneBox.TryGetValue(bone, out Aabb have) ? have.Merge(w) : w;
			anyBind = bind;
		}
		var plan = new Dictionary<int, (int, Transform3D)>();
		if (anyBind < 0)
			return plan;
		System.Threading.Interlocked.Add(ref _skinnedBones, boneBox.Count); // on a build task

		// Deepest bones first, so a merged finger tip has reached the middle segment before that one is
		// tested (with the tip's triangles included).
		var depth = new int[boneCount];
		var order = new List<int>(boneCount);
		for (int b = 0; b < boneCount; b++)
		{
			for (int p = skeleton.Parent[b]; p >= 0; p = skeleton.Parent[p])
				depth[b]++;
			order.Add(b);
		}
		order.Sort((a, b) => depth[b].CompareTo(depth[a]));
		var mergedInto = new int[boneCount];
		Array.Fill(mergedInto, -1);
		var isLeaf = new bool[boneCount];
		Array.Fill(isLeaf, true);
		for (int b = 0; b < boneCount; b++)
			if (skeleton.Parent[b] >= 0)
				isLeaf[skeleton.Parent[b]] = false;
		// Only merge into a parent that has triangles of its own in this surface. Otherwise a piece would
		// travel up through bones this mesh doesn't use (a hands-only mesh: forearm, upper arm, shoulder)
		// and end up on a bone that moves nothing like it - both hands met in the spine as one rigid
		// piece spanning their T-pose.
		var ownGeometry = new HashSet<int>(boneBox.Keys);
		float min = MinBonePieceSize;
		if (min > 0f || MergeLeafBones)
		{
			foreach (int bone in order)
			{
				int parent = skeleton.Parent[bone];
				if (parent < 0 || !ownGeometry.Contains(parent) || !boneBox.TryGetValue(bone, out Aabb box))
					continue;
				Vector3 size = box.Size;
				bool small = Mathf.Max(size.X, Mathf.Max(size.Y, size.Z)) < min;
				if (!small && !(MergeLeafBones && isLeaf[bone]))
					continue;
				boneBox.Remove(bone);
				boneBox[parent] = boneBox.TryGetValue(parent, out Aabb have) ? have.Merge(box) : box;
				mergedInto[bone] = parent;
			}
		}
		System.Threading.Interlocked.Add(ref _skinnedPieces, boneBox.Count);

		// Bind pose of a bone without its own bind: Godot's bind poses are inverse(global rest) x M for a
		// mesh-to-skeleton offset M shared by all binds; recover M from any bind.
		var bindOfBone = new Dictionary<int, int>();
		for (int b = 0; b < bindPoses.Length; b++)
			if (bindBones[b] >= 0 && !bindOfBone.ContainsKey(bindBones[b]))
				bindOfBone[bindBones[b]] = b;
		Transform3D offset = skeleton.GlobalRest[bindBones[anyBind]] * bindPoses[anyBind];
		Transform3D BindPoseOf(int bone) => bindOfBone.TryGetValue(bone, out int b)
			? bindPoses[b]
			: skeleton.GlobalRest[bone].AffineInverse() * offset;

		foreach (int bind in bindBounds.Keys)
		{
			if (bind >= bindPoses.Length || bindBones[bind] < 0 || bindBones[bind] >= boneCount)
				continue;
			int bone = bindBones[bind];
			while (mergedInto[bone] >= 0)
				bone = mergedInto[bone];
			plan[bind] = (bone, BindPoseOf(bone));
		}
		return plan;
	}

	/// SkinnedTraceScale / SkinnedTraceLength / SkinnedJointOverlap / ReflectionHairReduction changed since the skinned BVHs were
	/// built: they are built again (the skeleton meshes re-registered; the old BVHs freed once unused).
	private void RebuildSkinnedIfChanged()
	{
		Vector3 k = SkinnedPieceScale();
		var sig = new Vector4(k.X, k.Y, Math.Max(ReflectionHairReduction, 1), Mathf.Clamp(SkinnedJointOverlap, 0f, 0.5f));
		if (float.IsNaN(_skinnedBuildSig.X) || sig == _skinnedBuildSig)
		{
			_skinnedBuildSig = sig; // first frame: what the initial build used
			return;
		}
		_skinnedBuildSig = sig;
		var nodes = new HashSet<MeshInstance3D>();
		foreach (MeshSource m in _meshes)
			if (m.Alive && m.Skeleton != null && m.Node is MeshInstance3D mi && IsInstanceValid(mi))
				nodes.Add(mi);
		_staleSkinned.AddRange(_skinnedCache.Values);
		_skinnedCache.Clear();
		_deformTemplates.Clear();
		foreach (MeshInstance3D mi in nodes)
		{
			Unregister(mi);
			Register(mi);
		}
		RCGILog.Info($"GI: skinned traced shapes rebuilt ({nodes.Count} skeleton meshes).");
	}

	/// SkinnedTraceScale across the bone, times SkinnedTraceLength along it (bone space y).
	private Vector3 SkinnedPieceScale()
	{
		float k = Mathf.Clamp(SkinnedTraceScale, 0.05f, 4f);
		return new Vector3(k, k * Mathf.Clamp(SkinnedTraceLength, 0.05f, 4f), k);
	}

	private static bool IsSkinned(Mesh mesh, int surface)
	{
		return mesh is ArrayMesh am && (am.SurfaceGetFormat(surface) & Mesh.ArrayFormat.FormatBones) != 0;
	}

	/// A skinned surface: one traced piece per skin bind (rigid approximation, see RCGIMeshBlas.BuildSkinned),
	/// each following its bone. Without a skeleton it is lit but not traced.
	private void AddSkinnedSurface(MeshInstance3D mi, int surface, BaseMaterial3D src, ShaderMaterial sm, bool reflectOnly)
	{
		var skeleton = mi.GetNodeOrNull<Skeleton3D>(mi.Skeleton);
		if (skeleton == null)
		{
			GD.PushWarning($"GI: {mi.Name} is skinned but has no Skeleton3D; it is lit but not traced.");
			return;
		}
		// Skin binds (the mesh's bone indices) -> skeleton bones + bind poses. Without a Skin, Godot binds
		// every bone with the inverse of its global rest.
		Skin skin = mi.Skin;
		int binds = skin != null ? skin.GetBindCount() : skeleton.GetBoneCount();
		var bindPoses = new Transform3D[binds];
		var bindBones = new int[binds];
		for (int b = 0; b < binds; b++)
		{
			if (skin != null)
			{
				bindPoses[b] = skin.GetBindPose(b);
				int bone = skin.GetBindBone(b);
				bindBones[b] = bone >= 0 ? bone : skeleton.FindBone(skin.GetBindName(b));
			}
			else
			{
				bindPoses[b] = skeleton.GetBoneGlobalRest(b).AffineInverse();
				bindBones[b] = b;
			}
		}

		var cacheKey = (mi.Mesh, surface, skin);
		if (_noRoom.Contains(cacheKey))
			return;
		int gen = _registerGen[mi];
		var like = new MeshSource
		{
			Alive = true,
			Node = mi,
			Surface = surface,
			Skeleton = skeleton,
			TwoSided = true,
			ReflectOnly = reflectOnly,
			Albedo = TracedAlbedo(src),
			Emission = src.EmissionEnabled ? src.Emission.SrgbToLinear() : new Color(0, 0, 0),
			EmissionEnergy = src.EmissionEnabled ? src.EmissionEnergyMultiplier : 0f,
			Material = sm,
			Tex = TracedTextureOf(src),
			// Hair cards: their texture's holes cut out (else solid sheets of their average colour).
			AlphaTest = reflectOnly && src.AlbedoTexture != null && !src.Uv1Triplanar,
			AlphaCut = AlphaCutOf(src),
			Spec = SurfaceSpec(src),
		};
		void Add(Dictionary<int, RCGIMeshBlas> pieces)
		{
			if (!IsCurrent(mi, gen) || !IsInstanceValid(skeleton))
				return;
			foreach (var (key, blas) in pieces)
			{
				RCGIMeshBlas.JointInfo joint = blas.Joint; // joint piece: its bones' skinning matrices blended
				int bone = joint?.Bones[0] ?? key;
				if (bone < 0 || bone >= skeleton.GetBoneCount() || (joint != null && Array.Exists(joint.Bones, b => b < 0 || b >= skeleton.GetBoneCount())))
					continue;
				if (!AddMeshPiece(like with { Blas = blas, Bone = bone }))
					break;
			}
			// Reflections: the whole surface, deformed (after the pieces: making room may reclaim unused BVHs).
			AddDeformed(cacheKey, mi, surface, skeleton, skin, bindBones, bindPoses, like, reflectOnly);
			_structureChanged = true;
		}
		if (_skinnedCache.TryGetValue(cacheKey, out Dictionary<int, RCGIMeshBlas> cached))
		{
			Add(cached);
			return;
		}
		// Piece sizes are measured at the rest pose through the skinning chain, so where the node stands
		// doesn't matter; its scale does (and is shared by later instances of this mesh). The skeleton's
		// rest pose is copied here: the pieces are planned on the build's background task.
		Transform3D meshToWorld = mi.GlobalTransform;
		var rest = new SkeletonRest(skeleton);
		QueueBlas(cacheKey, () => RCGIMeshBlas.StartSkinned(mi.Mesh, surface,
				bounds => PlanBonePieces(rest, bindPoses, bindBones, meshToWorld, bounds), bindBones, bindPoses, reflectOnly ? Math.Max(ReflectionHairReduction, 1) : 1, SkinnedPieceScale(),
				reflectOnly ? 0f : Mathf.Clamp(SkinnedJointOverlap, 0f, 0.5f), // hair cards: no joint pieces
				deform: true),
			$"{mi.Name} surface {surface}", pieces => _skinnedCache[cacheKey] = pieces, Add);
	}

	/// A skeleton's bone hierarchy and rest poses, copied for use off the main thread.
	private sealed class SkeletonRest
	{
		public readonly int[] Parent;
		public readonly Transform3D[] GlobalRest;

		public SkeletonRest(Skeleton3D skeleton)
		{
			int n = skeleton.GetBoneCount();
			Parent = new int[n];
			GlobalRest = new Transform3D[n];
			for (int b = 0; b < n; b++)
			{
				Parent[b] = skeleton.GetBoneParent(b);
				GlobalRest[b] = skeleton.GetBoneGlobalRest(b);
			}
		}
	}

	// ---------------------------------------------------------------- background BVH builds

	/// A mesh surface's BVH being built (RCGIMeshBlas.Job). Every registration that needs it while it runs
	/// waits on the same job.
	private sealed class BlasJob
	{
		public object Key;
		public RCGIMeshBlas.Job Job;
		public string What;
		public Action<Dictionary<int, RCGIMeshBlas>> Cache;
		public readonly List<Action<Dictionary<int, RCGIMeshBlas>>> Waiters = [];
	}

	private readonly List<BlasJob> _blasJobs = [];
	private readonly Dictionary<object, BlasJob> _blasJobByKey = [];
	private readonly Dictionary<MeshInstance3D, int> _registerGen = [];
	private int _registerCount;

	/// Whether `mi` is still tracked by the registration that numbered it `gen` (not removed, or removed
	/// and added again, while its BVH was being built).
	private bool IsCurrent(MeshInstance3D mi, int gen) =>
		IsInstanceValid(mi) && _tracked.Contains(mi) && _registerGen.TryGetValue(mi, out int g) && g == gen;

	/// Starts a BVH build (or joins the one running for `key`); `done` gets the result on the main thread.
	private void QueueBlas(object key, Func<RCGIMeshBlas.Job> start, string what, Action<Dictionary<int, RCGIMeshBlas>> cache,
		Action<Dictionary<int, RCGIMeshBlas>> done)
	{
		if (!_blasJobByKey.TryGetValue(key, out BlasJob job))
		{
			job = new BlasJob { Key = key, Job = start(), What = what, Cache = cache };
			_blasJobs.Add(job);
			_blasJobByKey[key] = job;
		}
		job.Waiters.Add(done);
	}

	/// Main thread, while no GI worker reads the scene: finished builds go into the shared buffers (in the
	/// order they were started), and their waiting pieces are added. wait: finish all, waiting for them.
	private void FinishBlasJobs(bool wait)
	{
		for (int i = 0; i < _blasJobs.Count;)
		{
			BlasJob j = _blasJobs[i];
			if (!j.Job.IsCompleted)
			{
				if (!wait)
				{
					i++;
					continue;
				}
				long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
				j.Job.Wait();
				_blasMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			}
			FinishBlasJob(i);
		}
	}

	/// A build that is done.
	private void FinishBlasJob(int i)
	{
		BlasJob j = _blasJobs[i];
		_blasJobs.RemoveAt(i);
		_blasJobByKey.Remove(j.Key);
		Dictionary<int, RCGIMeshBlas> built = null;
		List<RCGIMeshBlas> fitted = BuildWithinCapacity(() =>
		{
			built = j.Job.Append(_blasNodeList, _triangleList, out string error);
			return (built.Count > 0 ? new List<RCGIMeshBlas>(built.Values) : null, error);
		}, j.What, out bool noRoom);
		if (noRoom)
		{
			_noRoom.Add(j.Key);
			return;
		}
		Dictionary<int, RCGIMeshBlas> pieces = fitted != null ? built : [];
		if (fitted != null && j.Job.Deform is RCGIMeshBlas.DeformSource deform)
			_deformTemplates[j.Key] = deform; // CPU only: each instance appends its own copy (AddDeformed)
		j.Cache(pieces);
		foreach (var done in j.Waiters)
			done(pieces);
		_snapFrame = ulong.MaxValue;
		_pollAll = true;
	}

	private int _untracedTransparent;
	private readonly Dictionary<string, Shader> _surfaceShaders = [];
	private readonly Dictionary<Texture2D, Color> _textureAverages = [];

	/// The rcgi_surface variant matching a source material's transparency and culling: the opaque,
	/// single-sided one is rcgi_surface.gdshader, the others are built here from the same include.
	private Shader SurfaceShader(BaseMaterial3D src)
	{
		bool doubleSided = src.CullMode == BaseMaterial3D.CullModeEnum.Disabled;
		string alpha = src.Transparency switch
		{
			BaseMaterial3D.TransparencyEnum.AlphaScissor or BaseMaterial3D.TransparencyEnum.AlphaHash => "scissor",
			BaseMaterial3D.TransparencyEnum.Alpha => "blend",
			BaseMaterial3D.TransparencyEnum.AlphaDepthPrePass => "prepass",
			_ => "",
		};
		bool normalMap = src.NormalEnabled && src.NormalTexture != null;
		string triplanar = !src.Uv1Triplanar ? "" : src.Uv1WorldTriplanar ? "world" : "local";
		string key = alpha + (doubleSided ? "|double" : "") + (normalMap ? "|normal" : "") +
			(triplanar != "" ? "|tri-" + triplanar : "");
		if (_surfaceShaders.TryGetValue(key, out Shader shader))
			return shader;
		if (key == "")
		{
			shader = GD.Load<Shader>(RCGIPaths.Core + "/rcgi_surface.gdshader");
		}
		else
		{
			var modes = new List<string>();
			if (doubleSided)
				modes.Add("cull_disabled");
			if (alpha == "prepass")
				modes.Add("depth_prepass_alpha");
			var code = new System.Text.StringBuilder("shader_type spatial;\n");
			if (modes.Count > 0)
				code.Append($"render_mode {string.Join(", ", modes)};\n");
			if (doubleSided)
				code.Append("#define GI_DOUBLE_SIDED\n");
			if (alpha == "scissor")
				code.Append("#define GI_ALPHA_SCISSOR\n");
			else if (alpha != "")
				code.Append("#define GI_ALPHA_BLEND\n");
			if (normalMap)
				code.Append("#define GI_NORMAL_MAP\n");
			if (triplanar != "")
				code.Append("#define GI_TRIPLANAR\n");
			if (triplanar == "world")
				code.Append("#define GI_TRIPLANAR_WORLD\n");
			code.Append($"#include \"{RCGIPaths.Core}/rcgi_surface.gdshaderinc\"\n");
			shader = new Shader { Code = code.ToString() };
		}
		_surfaceShaders[key] = shader;
		return shader;
	}

	/// Linear albedo a surface is traced with: albedo colour x its texture's average colour (weighted by
	/// texture alpha), so bounce light picks up the material's colour.
	/// What a transparent material lets through (linear rgb). Alpha blend (glass): tinted by its colour,
	/// the more the more opaque it is - fully opaque coloured glass passes only its colour. Alpha scissor
	/// / hash (foliage, fences): untinted light through the cut-out part (average alpha = coverage).
	private Color Transmittance(BaseMaterial3D src)
	{
		Color c = src.AlbedoColor.SrgbToLinear();
		float alpha = src.AlbedoColor.A;
		if (src.AlbedoTexture != null)
		{
			Color t = TextureAverage(src.AlbedoTexture);
			c = new Color(c.R * t.R, c.G * t.G, c.B * t.B);
			alpha *= t.A;
		}
		alpha = Mathf.Clamp(alpha, 0f, 1f);
		if (src.Transparency is BaseMaterial3D.TransparencyEnum.AlphaScissor or BaseMaterial3D.TransparencyEnum.AlphaHash)
			return new Color(1f - alpha, 1f - alpha, 1f - alpha);
		var white = new Color(1, 1, 1);
		return white.Lerp(new Color(c.R, c.G, c.B), alpha);
	}

	/// A transparent material's alpha (with its texture's average alpha): how much of its own colour covers
	/// what's behind it in reflections (rcgi_reflect glass layer).
	private float Coverage(BaseMaterial3D src)
	{
		float alpha = src.AlbedoColor.A;
		if (src.AlbedoTexture != null)
			alpha *= TextureAverage(src.AlbedoTexture).A;
		return Mathf.Clamp(alpha, 0f, 1f);
	}

	private Color TracedAlbedo(BaseMaterial3D src)
	{
		Color c = src.AlbedoColor.SrgbToLinear();
		if (src.AlbedoTexture != null)
		{
			Color t = TextureAverage(src.AlbedoTexture);
			c = new Color(c.R * t.R, c.G * t.G, c.B * t.B);
		}
		c.A = 1f;
		return c;
	}

	private static readonly float[] SrgbToLinearLut = BuildSrgbLut();

	private static float[] BuildSrgbLut()
	{
		var lut = new float[256];
		for (int i = 0; i < 256; i++)
			lut[i] = new Color(i / 255f, 0, 0).SrgbToLinear().R;
		return lut;
	}

	/// The smallest mip level of `img` that is still at least `minSize` px on its shorter side, as its
	/// own image (still compressed if the texture is); the image itself if it has no mipmaps.
	private static Image SmallMip(Image img, int minSize)
	{
		if (img == null || img.IsEmpty() || !img.HasMipmaps())
			return img;
		int w = img.GetWidth(), h = img.GetHeight(), level = 0;
		while (Math.Min(w >> (level + 1), h >> (level + 1)) >= minSize)
			level++;
		if (level == 0)
			return img;
		byte[] data = img.GetData();
		long start = img.GetMipmapOffset(level);
		long end = level + 1 < img.GetMipmapCount() + 1 && img.GetMipmapOffset(level + 1) > start ? img.GetMipmapOffset(level + 1) : data.Length;
		var mip = new byte[end - start];
		Array.Copy(data, start, mip, 0, mip.Length);
		Image small = Image.CreateFromData(Math.Max(w >> level, 1), Math.Max(h >> level, 1), false, img.GetFormat(), mip);
		return small != null && !small.IsEmpty() ? small : img;
	}

	private Color TextureAverage(Texture2D tex)
	{
		if (_textureAverages.TryGetValue(tex, out Color cached))
			return cached;
		long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		var avg = new Color(1, 1, 1);
		Image whole = tex.GetImage();
		// its traced layer needs the picture too: kept small until that is made (BuildTextureLayer), not read twice
		if (TracedTextures != TracedTextureMode.Average && !_texLayerOf.ContainsKey(tex))
			_texImages[tex] = SmallMip(whole, PowerOfTwoSize(TracedTextureSize));
		Image img = SmallMip(whole, 64);
		if (img != null && !img.IsEmpty() && (!img.IsCompressed() || img.Decompress() == Error.Ok))
		{
			// The smallest mip of at least 64 px (the full 4k image decompressed and read pixel by pixel
			// took ~100 ms at load), averaged over all its pixels in linear space, weighted by alpha.
			if (img.GetFormat() != Image.Format.Rgba8)
				img.Convert(Image.Format.Rgba8);
			byte[] d = img.GetData();
			double r = 0, g = 0, b = 0, wsum = 0;
			for (int i = 0; i + 3 < d.Length; i += 4)
			{
				float a = d[i + 3] / 255f;
				r += SrgbToLinearLut[d[i]] * a;
				g += SrgbToLinearLut[d[i + 1]] * a;
				b += SrgbToLinearLut[d[i + 2]] * a;
				wsum += a;
			}
			if (wsum > 0)
				avg = new Color((float)(r / wsum), (float)(g / wsum), (float)(b / wsum), (float)(wsum / (d.Length / 4)));
		}
		else
		{
			GD.PushWarning($"GI: couldn't read {tex.ResourcePath} for its average colour; traced as white.");
		}
		_textureAverages[tex] = avg;
		_textureMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
		return avg;
	}

	/// Sets a parameter on every GI material, and remembers it for materials converted later.

	public void SetMaterialParam(StringName name, Variant value)
	{
		_materialParams[name] = value;
		foreach (ShaderMaterial m in _levelMaterials)
			m.SetShaderParameter(name, value);
	}

	/// Distance straight down from p to the first box surface (as placed at load time), or +infinity if
	/// none within maxDistance. Used to keep probes at walking height in open rooms.
	public float DistanceBelow(Vector3 p, float maxDistance)
	{
		float best = _meshSdf.DistanceBelow(p, maxDistance);
		foreach (TerrainSource t in _terrainSnapshot)
		{
			float d = t.Terrain.DistanceBelow(p);
			if (d <= maxDistance)
				best = MathF.Min(best, d);
		}
		foreach (Obb b in _sdfBoxes)
		{
			// Ray p + t * (0, -1, 0) against the box, in its local frame.
			Vector3 o = b.InvRotation * (p - b.Center);
			Vector3 d = b.InvRotation * Vector3.Down;
			float t0 = 0f, t1 = maxDistance;
			bool hit = true;
			for (int a = 0; a < 3 && hit; a++)
			{
				if (Mathf.Abs(d[a]) < 1e-8f)
				{
					hit = Mathf.Abs(o[a]) <= b.Half[a];
					continue;
				}
				float ta = (-b.Half[a] - o[a]) / d[a], tb = (b.Half[a] - o[a]) / d[a];
				t0 = Mathf.Max(t0, Mathf.Min(ta, tb));
				t1 = Mathf.Min(t1, Mathf.Max(ta, tb));
				hit = t0 <= t1;
			}
			if (hit)
				best = Mathf.Min(best, t0);
		}
		return best;
	}

	/// Exact signed distance to the nearest box (as placed at load time). Negative inside.
	public float SceneDistance(Vector3 p)
	{
		float best = float.MaxValue;
		foreach (Obb b in _sdfBoxes)
			best = Mathf.Min(best, ObbDistance(b, p));
		foreach (TerrainSource t in _terrainSnapshot)
			best = MathF.Min(best, t.Terrain.Distance(p));
		return MathF.Min(best, _meshSdf.Distance(p, MathF.Min(best, 1000f)));
	}

	/// SceneDistance, exact when below maxDistance; otherwise returns maxDistance. Only looks at boxes
	/// within maxDistance through a uniform grid, so it's much faster for short ranges (probe placement
	/// only compares distances with clearances and the far-from-surface limit). Thread-safe.
	public float SceneDistance(Vector3 p, float maxDistance)
	{
		// One read of each: the main thread may swap in new geometry while a placement worker runs.
		SdfGrid g = _sdfGrid ?? BuildSdfGrid();
		Vector3 lo = (p - Vector3.One * maxDistance - g.Min) / SdfGridCell;
		Vector3 hi = (p + Vector3.One * maxDistance - g.Min) / SdfGridCell;
		int x0 = Math.Max(0, (int)Mathf.Floor(lo.X)), x1 = Math.Min(g.Dims.X - 1, (int)Mathf.Floor(hi.X));
		int y0 = Math.Max(0, (int)Mathf.Floor(lo.Y)), y1 = Math.Min(g.Dims.Y - 1, (int)Mathf.Floor(hi.Y));
		int z0 = Math.Max(0, (int)Mathf.Floor(lo.Z)), z1 = Math.Min(g.Dims.Z - 1, (int)Mathf.Floor(hi.Z));
		float best = maxDistance;
		foreach (TerrainSource t in _terrainSnapshot)
			best = MathF.Min(best, t.Terrain.Distance(p));
		RCGIMeshSdf meshSdf = _meshSdf;
		best = MathF.Min(best, meshSdf.Distance(p, best));
		// Big boxes (floors, walls) sit in many cells: test each box once.
		Span<ulong> seen = stackalloc ulong[(g.Boxes.Count + 63) / 64];
		for (int z = z0; z <= z1; z++)
		for (int y = y0; y <= y1; y++)
		for (int x = x0; x <= x1; x++)
		{
			foreach (int i in g.Cells[x + g.Dims.X * (y + g.Dims.Y * z)])
			{
				ulong bit = 1UL << (i & 63);
				if ((seen[i >> 6] & bit) != 0)
					continue;
				seen[i >> 6] |= bit;
				best = MathF.Min(best, ObbDistance(g.Boxes[i], p));
			}
		}
		return best;
	}

	private static float ObbDistance(in Obb b, Vector3 p)
	{
		// Plain floats (called up to ~125 times per probe at load; Godot's Basis / Vector3 helpers were
		// most of the placement time).
		float dx = p.X - b.Center.X, dy = p.Y - b.Center.Y, dz = p.Z - b.Center.Z;
		Basis r = b.InvRotation;
		float qx = MathF.Abs(r.Row0.X * dx + r.Row0.Y * dy + r.Row0.Z * dz) - b.Half.X;
		float qy = MathF.Abs(r.Row1.X * dx + r.Row1.Y * dy + r.Row1.Z * dz) - b.Half.Y;
		float qz = MathF.Abs(r.Row2.X * dx + r.Row2.Y * dy + r.Row2.Z * dz) - b.Half.Z;
		float ox = MathF.Max(qx, 0f), oy = MathF.Max(qy, 0f), oz = MathF.Max(qz, 0f);
		return MathF.Sqrt(ox * ox + oy * oy + oz * oz) + MathF.Min(MathF.Max(qx, MathF.Max(qy, qz)), 0f);
	}

	private const float SdfGridCell = 2f; // m
	/// Box lookup for SceneDistance, with the box list it indexes (kept together: see EmissiveGrid).
	private sealed class SdfGrid
	{
		public int[][] Cells;
		public Vector3 Min;
		public Vector3I Dims;
		public List<Obb> Boxes;
	}
	private volatile SdfGrid _sdfGrid;
	private readonly object _sdfGridLock = new();

	/// Each box (its world AABB) is listed in every grid cell it overlaps. A box outside the cells a
	/// query covers is farther than the query's range, so skipping it never changes the result.
	private SdfGrid BuildSdfGrid()
	{
		lock (_sdfGridLock)
		{
			if (_sdfGrid is SdfGrid built)
				return built;
			List<Obb> boxes = _sdfBoxes; // the list this grid indexes
			var boxLo = new Vector3[boxes.Count];
			var boxHi = new Vector3[boxes.Count];
			Vector3 min = Vector3.Inf, max = -Vector3.Inf;
			for (int i = 0; i < boxes.Count; i++)
			{
				Obb b = boxes[i];
				Basis toWorld = b.InvRotation.Transposed();
				Vector3 half = new Vector3(
					Mathf.Abs(toWorld.X.X) * b.Half.X + Mathf.Abs(toWorld.Y.X) * b.Half.Y + Mathf.Abs(toWorld.Z.X) * b.Half.Z,
					Mathf.Abs(toWorld.X.Y) * b.Half.X + Mathf.Abs(toWorld.Y.Y) * b.Half.Y + Mathf.Abs(toWorld.Z.Y) * b.Half.Z,
					Mathf.Abs(toWorld.X.Z) * b.Half.X + Mathf.Abs(toWorld.Y.Z) * b.Half.Y + Mathf.Abs(toWorld.Z.Z) * b.Half.Z);
				boxLo[i] = b.Center - half;
				boxHi[i] = b.Center + half;
				min = min.Min(boxLo[i]);
				max = max.Max(boxHi[i]);
			}
			if (boxes.Count == 0)
				min = max = Vector3.Zero;
			var dims = new Vector3I(
				Math.Max(1, (int)Mathf.Ceil((max.X - min.X) / SdfGridCell)),
				Math.Max(1, (int)Mathf.Ceil((max.Y - min.Y) / SdfGridCell)),
				Math.Max(1, (int)Mathf.Ceil((max.Z - min.Z) / SdfGridCell)));
			var lists = new List<int>[dims.X * dims.Y * dims.Z];
			for (int i = 0; i < boxes.Count; i++)
			{
				Vector3 lo = (boxLo[i] - min) / SdfGridCell, hi = (boxHi[i] - min) / SdfGridCell;
				for (int z = Math.Max(0, (int)lo.Z); z <= Math.Min(dims.Z - 1, (int)hi.Z); z++)
				for (int y = Math.Max(0, (int)lo.Y); y <= Math.Min(dims.Y - 1, (int)hi.Y); y++)
				for (int x = Math.Max(0, (int)lo.X); x <= Math.Min(dims.X - 1, (int)hi.X); x++)
					(lists[x + dims.X * (y + dims.Y * z)] ??= []).Add(i);
			}
			var grid = new int[lists.Length][];
			for (int c = 0; c < lists.Length; c++)
				grid[c] = lists[c]?.ToArray() ?? [];
			return _sdfGrid = new SdfGrid { Cells = grid, Min = min, Dims = dims, Boxes = boxes };
		}
	}

	// ---------------------------------------------------------------- GPU packing (shared layouts)

	// Per-frame geometry GPU data, refreshed at most once per process frame (RefreshGeometry).
	private ulong _geometryRefreshFrame = ulong.MaxValue;
	private int _geometryVersion;
	private byte[] _boxData = [];
	private byte[] _instanceData = [];
	private byte[] _bvhNodes = [];
	private byte[] _bvhPrims = [];
	private Transform3D[] _primXf = [];

	/// Increases whenever BoxData / InstanceData / BvhNodes / BvhPrims change (a box or mesh moved, was
	/// shown/hidden or changed colour). GI managers upload them only when this differs from what they
	/// uploaded.
	public int GeometryVersion { get { RefreshGeometry(); return _geometryVersion; } }

	// Change stamps: primitive i (box i, mesh m at box count + m) last changed (added, removed, moved,
	// shown / hidden, recoloured) at refresh _primStamp[i]. The GI managers only look at primitives
	// stamped after their last look, so their per-frame cost follows what changes, not the world size.
	private byte[] _emitterData = new byte[EmitterStride];
	private int _emitterCount;
	public const int EmitterStride = 80; // rc_scene.comp Emitter
	/// Glowing boxes for rc_scene's splat_emitters (same version as BoxData).
	public byte[] EmitterData { get { RefreshGeometry(); return _emitterData; } }
	public int EmitterCount { get { RefreshGeometry(); return _emitterCount; } }

	/// Glowing boxes and (non-skinned) mesh instances as boxes for rc_emitters.comp: centre, full-length
	/// world axes, emission. A mesh is its bounding box, its emission scaled by mesh area / box area so
	/// the box gives out the mesh's power. Must match rc_scene emitter_splatted.
	private byte[] PackEmitters(int boxes, out int count)
	{
		var list = new List<int>();
		for (int i = 0; i < _primAlive.Length; i++)
			if (_primAlive[i] && !PrimTransparent(i, boxes) && _primEmission[i].R + _primEmission[i].G + _primEmission[i].B > 0f
				&& (i < boxes || _meshes[i - boxes].Skeleton == null))
				list.Add(i);
		var packed = new List<float>();
		for (int k = 0; k < list.Count; k++)
		{
			int i = list[k];
			Transform3D xf = _primXf[i];
			Color emission = _primEmission[i];
			Vector3 center = xf.Origin, a0 = xf.Basis.Column0, a1 = xf.Basis.Column1, a2 = xf.Basis.Column2;
			if (i < boxes)
			{
				Put(center, a0, a1, a2, emission);
				continue;
			}
			// Mesh: xf is mesh -> world; one box per emitter part (RCGIMeshBlas.EmitterParts), each with
			// emission scaled by its triangles' area over the box's (the box gives out their power).
			RCGIMeshBlas blas = _meshes[i - boxes].Blas;
			float scale2 = Mathf.Pow(Mathf.Abs(xf.Basis.Determinant()), 2f / 3f);
			foreach (var (lo, hi, area) in blas.EmitterParts(_triangleData))
			{
				Vector3 size = (hi - lo).Max(new Vector3(0.01f, 0.01f, 0.01f));
				Vector3 b0 = xf.Basis.Column0 * size.X, b1 = xf.Basis.Column1 * size.Y, b2 = xf.Basis.Column2 * size.Z;
				float boxArea = 2f * (b0.Cross(b1).Length() + b1.Cross(b2).Length() + b2.Cross(b0).Length());
				Put(xf * ((lo + hi) * 0.5f), b0, b1, b2, emission * Mathf.Clamp(area * scale2 / Mathf.Max(boxArea, 1e-6f), 0f, 1f));
			}
		}
		count = packed.Count / (EmitterStride / 4);
		return ToBytes(packed.Count > 0 ? packed.ToArray() : new float[EmitterStride / 4]);

		void Put(Vector3 c, Vector3 x, Vector3 y, Vector3 z, Color e)
		{
			int o = packed.Count;
			packed.AddRange(new float[EmitterStride / 4]);
			var f = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(packed).Slice(o, EmitterStride / 4);
			f[0] = c.X; f[1] = c.Y; f[2] = c.Z;
			f[4] = x.X; f[5] = x.Y; f[6] = x.Z;
			f[8] = y.X; f[9] = y.Y; f[10] = y.Z;
			f[12] = z.X; f[13] = z.Y; f[14] = z.Z;
			f[16] = e.R; f[17] = e.G; f[18] = e.B; f[19] = 1f;
		}
	}

	private long _geometryClock;
	private long[] _primStamp = [];
	public long GeometryClock { get { RefreshGeometry(); return _geometryClock; } }
	public long PrimStamp(int i) => i < _primStamp.Length ? _primStamp[i] : long.MaxValue;
	/// Box buffer (binding 1), in Boxes order (layout in core/rcgi_geometry.comp). Per box, BoxStride bytes:
	/// 3 vec4 rows of the affine world_to_local (unit cube), then 6 halves: albedo rgb (linear),
	/// emission rgb (linear * energy), 2 halves padding.
	public byte[] BoxData { get { RefreshGeometry(); return _boxData; } }
	/// Mesh instance buffer (binding 19), in Meshes order: InstanceStride bytes each, laid out like a box
	/// (world_to_local in mesh space) plus the surface's BVH node / triangle offsets.
	public byte[] InstanceData { get { RefreshGeometry(); return _instanceData; } }
	/// Top-level BVH node buffer (binding 15, RCGIBoxBvh.NodeStride bytes per node).
	public byte[] BvhNodes { get { RefreshGeometry(); return _bvhNodes; } }
	/// Top-level leaf primitive list (binding 16): uint primitive index per entry (boxes, then meshes).
	public byte[] BvhPrims { get { RefreshGeometry(); return _bvhPrims; } }
	private byte[] _tbvhNodes = EmptyBvh(), _tbvhPrims = new byte[4];
	private int _transparentCount;
	/// Transparent primitives' BVH (same version as BvhNodes) and how many there are.
	public byte[] TransparentBvhNodes { get { RefreshGeometry(); return _tbvhNodes; } }
	public byte[] TransparentBvhPrims { get { RefreshGeometry(); return _tbvhPrims; } }
	public int TransparentCount { get { RefreshGeometry(); return _transparentCount; } }

	/// The colours box i is traced with: linear albedo and emission * energy (black when hidden).
	public void BoxColors(int i, out Color albedo, out Color emission)
	{
		Snapshot();
		albedo = _primAlbedo[i];
		emission = _primEmission[i];
	}

	/// The colours mesh surface i is traced with (black when hidden).
	public void MeshColors(int i, out Color albedo, out Color emission)
	{
		Snapshot();
		albedo = _primAlbedo[_boxes.Count + i];
		emission = _primEmission[_boxes.Count + i];
	}

	/// Whether mesh instance i is traced: alive, and not a skeleton mesh's bone piece while SkeletonMeshesAffectGi
	/// is off (deformed skeleton meshes are: reflections show them either way).
	public bool MeshTraced(int i)
	{
		MeshSource m = _meshes[i];
		return m.Alive && IsInstanceValid(m.Node) && (_skeletonMeshesAffectGi || m.Skeleton == null || m.Deform != null);
	}

	/// Box i's node transform this frame (alive boxes only).
	public Transform3D BoxTransform(int i)
	{
		Snapshot();
		return _boxXf[i];
	}

	/// Whether primitive `slot` (boxes, then meshes) is visible in the tree this frame.
	public bool PrimVisible(int slot)
	{
		Snapshot();
		return _primVisible[slot];
	}

	/// Every local light packed with WriteLight (LightFloats each, in LocalLights order), this frame.
	/// A new array each frame: callers may keep it as their previous-frame signature.
	public float[] LightSignature
	{
		get
		{
			Snapshot();
			return _lightSig;
		}
	}

	private ulong _snapFrame = ulong.MaxValue;
	private Transform3D[] _boxXf = [];
	private int[] _boxIdle = []; // frames since box i's transform / visibility last changed (capped)
	private bool _pollAll = true;
	private int _pollPhase;
	private const int BoxHotFrames = 300, ColdPollEvery = 4;
	private bool[] _primVisible = [];
	private Color[] _primAlbedo = [], _primEmission = [];
	private uint[] _primLayers = []; // meshes' render layers (CasterLayers): lights' shadow_caster_mask picks the GI shadow casters
	private float[] _lightSig = [];
	private int[] _lightIdle = [], _meshIdle = [];

	/// Reads what the GI managers and RefreshGeometry need from the scene tree once per frame (each
	/// property read is an engine call; change detection and the geometry upload used to repeat them).
	private void Snapshot()
	{
		if (_captured)
			return;
		ulong frame = Engine.GetProcessFrames();
		int boxes = _boxes.Count, prims = boxes + _meshes.Count;
		if (frame == _snapFrame && _primVisible.Length == prims && _lightSig.Length == _localLights.Count * LightFloats)
			return;
		_snapFrame = frame;
		if (_primVisible.Length != prims)
		{
			_primVisible = new bool[prims];
			_primAlbedo = new Color[prims];
			_primEmission = new Color[prims];
			_primLayers = new uint[prims];
			_pollAll = true; // the visibility of the ones not read this frame would be lost
		}
		if (_boxXf.Length != boxes)
		{
			_boxXf = new Transform3D[boxes];
			_boxIdle = new int[boxes];
			_pollAll = true;
		}
		// Engine reads are the cost here. Boxes that changed in the last BoxHotFrames frames are read every
		// frame; the rest (walls, furniture) a quarter per frame, so a box that starts moving after
		// standing still is seen within ColdPollEvery - 1 frames.
		bool all = _pollAll;
		_pollAll = false;
		_pollPhase = (_pollPhase + 1) % ColdPollEvery;
		for (int i = 0; i < boxes; i++)
		{
			BoxSource b = _boxes[i];
			bool alive = b.Alive && IsInstanceValid(b.Node);
			bool visible = false;
			if (alive)
			{
				if (all || _boxIdle[i] < BoxHotFrames || i % ColdPollEvery == _pollPhase)
				{
					Transform3D xf = b.Node.GlobalTransform;
					visible = b.Node.IsVisibleInTree();
					if (!all && Trembles(xf, _boxXf[i], Vector3.Zero, b.Size * 0.5f))
						xf = _boxXf[i];
					bool changed = all || xf != _boxXf[i] || visible != _primVisible[i];
					_boxIdle[i] = changed ? 0 : Math.Min(_boxIdle[i] + 1, BoxHotFrames);
					_boxXf[i] = xf;
				}
				else
				{
					visible = _primVisible[i];
				}
			}
			_soundPrimsDirty |= visible != _primVisible[i];
			_primVisible[i] = visible;
			if (b.Transparent)
			{
				_primAlbedo[i] = visible ? b.Transmit : new Color(1, 1, 1); // hidden glass lets everything through
				_primEmission[i] = new Color(0, 0, 0);
			}
			else
				TracedColors(visible, b.Albedo, b.Emission, b.EmissionEnergy, out _primAlbedo[i], out _primEmission[i]);
		}
		Node lastNode = null;
		bool lastVisible = false;
		uint lastLayers = 0;
		for (int i = 0; i < _meshes.Count; i++)
		{
			MeshSource m = _meshes[i];
			bool visible = false;
			if (m.Alive && IsInstanceValid(m.Node))
			{
				if (m.Node == lastNode) // a skinned mesh's bone pieces share their node
				{
					visible = lastVisible;
					_primLayers[boxes + i] = lastLayers;
				}
				else if (all || i >= _meshIdle.Length || _meshIdle[i] < BoxHotFrames || i % ColdPollEvery == _pollPhase
					|| boxes + i >= _primVisible.Length)
				{
					visible = m.Node.IsVisibleInTree();
					uint layers = m.Node.Layers & CasterLayers;
					if (i < _meshIdle.Length && (visible != _primVisible[boxes + i] || layers != _primLayers[boxes + i]))
						_meshIdle[i] = 0;
					_primLayers[boxes + i] = layers;
				}
				else
				{
					visible = _primVisible[boxes + i];
				}
				lastNode = m.Node;
				lastVisible = visible;
				lastLayers = _primLayers[boxes + i];
			}
			_soundPrimsDirty |= visible != _primVisible[boxes + i];
			_primVisible[boxes + i] = visible;
			if (m.Transparent && !TracedAlphaTest(m))
			{
				_primAlbedo[boxes + i] = visible ? m.Transmit : new Color(1, 1, 1);
				_primEmission[boxes + i] = new Color(0, 0, 0);
				continue;
			}
			TracedColors(visible, m.Albedo, m.Emission, m.EmissionEnergy, out _primAlbedo[boxes + i], out _primEmission[boxes + i]);
		}
		// Lights: like boxes, the ones that changed lately every frame, the others a quarter per frame.
		var sig = new float[_localLights.Count * LightFloats];
		bool allLights = _lightIdle.Length != _localLights.Count || _lightSig.Length != sig.Length;
		if (_lightIdle.Length != _localLights.Count)
			_lightIdle = new int[_localLights.Count];
		for (int i = 0; i < _localLights.Count; i++)
		{
			int o = i * LightFloats;
			if (allLights || all || _lightIdle[i] < BoxHotFrames || i % ColdPollEvery == _pollPhase)
			{
				WriteLight(_localLights[i], sig, o);
				bool changed = allLights || !sig.AsSpan(o, LightFloats).SequenceEqual(_lightSig.AsSpan(o, LightFloats));
				_lightIdle[i] = changed ? 0 : Math.Min(_lightIdle[i] + 1, BoxHotFrames);
			}
			else
			{
				Array.Copy(_lightSig, o, sig, o, LightFloats);
			}
		}
		_lightSig = sig;
		ReadSky(out _skyTop, out _skyHorizon, out _skyGround);
		UpdateSkyMap();

	}

	private Color _skyTop, _skyHorizon, _skyGround;

	// The GI managers' update runs on a worker (RCGIManager.Frame.cs) that reads this snapshot.
	private volatile bool _captured;

	/// Reads this frame's snapshot (boxes, meshes, lights, sky, packed geometry) from the scene tree and
	/// keeps it as it is until JoinGi: the GI worker reads it while the engine goes on. Main thread.
	public void CaptureFrame()
	{
		if (_captured)
			return; // a second manager (streaming) this frame: same snapshot
		// Only the scene tree reads here; packing and the top-level BVH (RefreshGeometry) run on the GI
		// worker that first asks for them.
		Snapshot();
		RefreshMeshTransforms();
		_captureCount++;
		_captured = true;
	}

	/// A GI manager's frame is still running on its worker.
	private bool GiBusy => (Rc?.Busy ?? false) || (_pendingRc != null && _pendingRc.Busy);

	/// Waits for the GI managers' workers; the snapshot may change again. Before anything changes the
	/// scene's tracked nodes, lists or packed data.
	private void JoinGi()
	{
		Rc?.JoinFrame();
		_pendingRc?.JoinFrame();
		_captured = false;
	}

	private void TracedColors(bool visible, Color baseAlbedo, Color baseEmission, float energy, out Color albedo, out Color emission)
	{
		albedo = visible ? baseAlbedo : new Color(0, 0, 0);
		float e = visible ? energy * _emissionScale : 0;
		emission = new Color(baseEmission.R * e, baseEmission.G * e, baseEmission.B * e);
	}

	/// Mesh instance i's current local-to-world transform: its node's, times the bone's pose (relative to
	/// the skeleton) for skinned pieces, as Godot's skinning applies them.
	public Transform3D MeshTransform(int i)
	{
		RefreshMeshTransforms();
		return _meshXf[i];
	}

	private Transform3D[] _meshXf;
	private bool[] _meshXfFresh = [];
	private ulong _meshXfFrame = ulong.MaxValue;

	/// How far (metres) any point of a rigid object may be from where the GI has it before the GI moves it.
	/// A physics body that never quite comes to rest trembles by a fraction of this for good; followed, it
	/// re-traced and re-placed the probes around it several times a second.
	private const float TrembleDistance = 0.001f;

	/// `xf` is within TrembleDistance of `held` (where the GI has the object) for a box at `center` with
	/// half size `half` in its space. Against the held transform, not the last frame's: slow movement adds up
	/// and is followed in steps.
	private static bool Trembles(in Transform3D xf, in Transform3D held, Vector3 center, Vector3 half)
	{
		if (xf == held)
			return true;
		Vector3 x = xf.Basis.X - held.Basis.X, y = xf.Basis.Y - held.Basis.Y, z = xf.Basis.Z - held.Basis.Z;
		Vector3 middle = xf.Origin - held.Origin + x * center.X + y * center.Y + z * center.Z;
		return middle.Length() + x.Length() * half.X + y.Length() * half.Y + z.Length() * half.Z < TrembleDistance;
	}

	/// Once per frame: rigid meshes every frame, skinned pieces every SkinnedUpdateInterval frames (bone
	/// poses read once here instead of by every user).
	private void RefreshMeshTransforms()
	{
		if (_captured)
			return;
		ulong frame = Engine.GetProcessFrames();
		bool resized = _meshXf == null || _meshXf.Length != _meshes.Count;
		if (frame == _meshXfFrame && !resized)
			return; // (a piece added later in the frame - a finished BLAS job - must still get its slot)
		_meshXfFrame = frame;
		if (resized)
		{
			var grown = new Transform3D[_meshes.Count];
			if (_meshXf != null)
				Array.Copy(_meshXf, grown, Math.Min(_meshXf.Length, grown.Length));
			_meshXf = grown;
			_meshXfFresh = new bool[_meshes.Count];
			Array.Resize(ref _meshIdle, _meshes.Count);
		}
		bool skinnedDue = frame % (ulong)Math.Max(SkinnedUpdateInterval, 1) == 0;
		// A skinned mesh's bone pieces (hundreds for a character) share their node and skeleton, one after
		// another: the node's transform, the skeleton's validity and its poses are read once per run.
		Node lastNode = null;
		Transform3D lastNodeXf = default;
		Skeleton3D lastSkeleton = null;
		bool lastSkeletonValid = false;
		for (int i = 0; i < _meshes.Count; i++)
		{
			MeshSource m = _meshes[i];
			if (!m.Alive || !IsInstanceValid(m.Node))
			{
				_meshXfFresh[i] = false; // a reused slot reads its pose straight away
				continue;
			}
			if (m.Deform != null)
			{
				// Deformed (reflections): mesh space at the node; the pose is in its triangles (UpdateDeformFrame).
				Transform3D nodeXf = m.Node.GlobalTransform;
				_meshIdle[i] = _meshXfFresh[i] && nodeXf == _meshXf[i] ? Math.Min(_meshIdle[i] + 1, BoxHotFrames) : 0;
				_meshXfFresh[i] = true;
				_meshXf[i] = nodeXf;
				continue;
			}
			if (m.Skeleton != lastSkeleton)
			{
				lastSkeleton = m.Skeleton;
				lastSkeletonValid = m.Skeleton != null && IsInstanceValid(m.Skeleton);
			}
			bool skinned = lastSkeletonValid;
			if (skinned && !skinnedDue && _meshXfFresh[i])
				continue;
			// Rigid pieces that stood still for a while: a quarter per frame (as boxes).
			if (!skinned && _meshXfFresh[i] && _meshIdle[i] >= BoxHotFrames && i % ColdPollEvery != _pollPhase)
				continue;
			bool fresh = _meshXfFresh[i];
			_meshXfFresh[i] = true;
			Transform3D xf;
			if (skinned && m.Node == lastNode)
				xf = lastNodeXf;
			else
			{
				xf = m.Node.GlobalTransform;
				lastNode = skinned ? m.Node : null; // rigid ones may be the same node's surfaces
				lastNodeXf = xf;
			}
			if (skinned && m.Blas.Joint is RCGIMeshBlas.JointInfo j) // joint piece: as skinning, a weighted matrix sum
			{
				Transform3D[] poses = SkeletonPoses(m.Skeleton);
				var sum = new Affine();
				for (int k = 0; k < j.Bones.Length; k++)
				{
					int bone = j.Bones[k];
					Transform3D pose = poses != null && bone < poses.Length ? poses[bone] : m.Skeleton.GetBoneGlobalPose(bone);
					sum.AddProduct(pose, j.Binds[k], j.Weights[k]);
				}
				xf = sum.After(xf);
			}
			else if (skinned)
				xf *= BonePose(m.Skeleton, m.Bone); // as drawn, SkeletonModifier3Ds included
			if (fresh && !skinned && Trembles(xf, _meshXf[i], (m.Blas.Lo + m.Blas.Hi) * 0.5f, (m.Blas.Hi - m.Blas.Lo) * 0.5f))
				xf = _meshXf[i];
			_meshIdle[i] = fresh && xf == _meshXf[i] ? Math.Min(_meshIdle[i] + 1, BoxHotFrames) : 0;
			_meshXf[i] = xf;
		}
		UpdateDeformFrame();
	}

	/// An affine transform as plain floats, for the per-piece skinning above: the editor runs Godot's math
	/// types from its Debug API without JIT optimization (a Transform3D multiply ~0.4 us), and a character
	/// is hundreds of pieces.
	private struct Affine
	{
		private float _a, _b, _c, _d, _e, _f, _g, _h, _i, _x, _y, _z; // basis rows (a b c) (d e f) (g h i), origin

		/// this += (p * q) * w.
		public void AddProduct(in Transform3D p, in Transform3D q, float w)
		{
			Vector3 p0 = p.Basis.Row0, p1 = p.Basis.Row1, p2 = p.Basis.Row2;
			Vector3 q0 = q.Basis.Row0, q1 = q.Basis.Row1, q2 = q.Basis.Row2, qo = q.Origin;
			_a += w * (p0.X * q0.X + p0.Y * q1.X + p0.Z * q2.X);
			_b += w * (p0.X * q0.Y + p0.Y * q1.Y + p0.Z * q2.Y);
			_c += w * (p0.X * q0.Z + p0.Y * q1.Z + p0.Z * q2.Z);
			_d += w * (p1.X * q0.X + p1.Y * q1.X + p1.Z * q2.X);
			_e += w * (p1.X * q0.Y + p1.Y * q1.Y + p1.Z * q2.Y);
			_f += w * (p1.X * q0.Z + p1.Y * q1.Z + p1.Z * q2.Z);
			_g += w * (p2.X * q0.X + p2.Y * q1.X + p2.Z * q2.X);
			_h += w * (p2.X * q0.Y + p2.Y * q1.Y + p2.Z * q2.Y);
			_i += w * (p2.X * q0.Z + p2.Y * q1.Z + p2.Z * q2.Z);
			_x += w * (p0.X * qo.X + p0.Y * qo.Y + p0.Z * qo.Z + p.Origin.X);
			_y += w * (p1.X * qo.X + p1.Y * qo.Y + p1.Z * qo.Z + p.Origin.Y);
			_z += w * (p2.X * qo.X + p2.Y * qo.Y + p2.Z * qo.Z + p.Origin.Z);
		}

		/// left * this.
		public readonly Transform3D After(in Transform3D left)
		{
			Vector3 l0 = left.Basis.Row0, l1 = left.Basis.Row1, l2 = left.Basis.Row2;
			Transform3D r;
			r.Basis.Row0 = new Vector3(l0.X * _a + l0.Y * _d + l0.Z * _g, l0.X * _b + l0.Y * _e + l0.Z * _h, l0.X * _c + l0.Y * _f + l0.Z * _i);
			r.Basis.Row1 = new Vector3(l1.X * _a + l1.Y * _d + l1.Z * _g, l1.X * _b + l1.Y * _e + l1.Z * _h, l1.X * _c + l1.Y * _f + l1.Z * _i);
			r.Basis.Row2 = new Vector3(l2.X * _a + l2.Y * _d + l2.Z * _g, l2.X * _b + l2.Y * _e + l2.Z * _h, l2.X * _c + l2.Y * _f + l2.Z * _i);
			r.Origin = new Vector3(
				l0.X * _x + l0.Y * _y + l0.Z * _z + left.Origin.X,
				l1.X * _x + l1.Y * _y + l1.Z * _z + left.Origin.Y,
				l2.X * _x + l2.Y * _y + l2.Z * _z + left.Origin.Z);
			return r;
		}
	}

	/// Skinned pieces (skeleton meshes): they don't affect RC's merge masks and visibility maps (MESH_DYNAMIC).
	public bool IsSkinnedNode(Node node)
	{
		foreach (MeshSource m in _meshes)
			if (m.Alive && m.Node == node)
				return m.Skeleton != null;
		return false;
	}

	/// World AABB of mesh instance i placed at `xf` (from MeshTransform).
	public Aabb MeshBounds(int i, Transform3D xf)
	{
		if (_meshes[i].Deform is { HasPublished: true } d)
			return d.Published; // deformed: where the pose put it (world space)
		RCGIMeshBlas b = _meshes[i].Blas;
		return xf * new Aabb(b.Lo, b.Hi - b.Lo);
	}

	/// Re-packs boxes and mesh instances once per frame. The top-level BVH is rebuilt only when a
	/// transform changed or something was added / removed; the version only increases when the packed
	/// data differs. Dead slots are parked (their transform maps everything far outside them) and left
	/// out of the top-level BVH.
	private void RefreshGeometry()
	{
		lock (_geometryLock)
		{
			// Captured (CaptureFrame): once per capture, on the first GI worker that asks. Else once per frame.
			if (_captured ? _geometryCapture == _captureCount : Engine.GetProcessFrames() == _geometryRefreshFrame)
				return;
			_geometryCapture = _captureCount;
			_geometryRefreshFrame = Engine.GetProcessFrames();
			RefreshGeometryLocked();
		}
	}

	private readonly object _geometryLock = new();
	private long _captureCount, _geometryCapture = -1;

	private void RefreshGeometryLocked()
	{
		_geometryClock++;
		if (_blasDirty)
		{
			_blasDirty = false;
			BlasNodesKept = _blasCompacted ? 0 : Math.Min(_blasNodeData.Length, _blasNodeList.Count);
			TrianglesKept = _blasCompacted ? 0 : Math.Min(_triangleData.Length, _triangleList.Count);
			_blasCompacted = false;
			_blasNodeData = _blasNodeList.ToArray();
			_triangleData = _triangleList.ToArray();
			_blasVersion++;
			_structureChanged = true; // compaction may have moved surfaces' NodeBase / TriBase: repack all
		}

		int boxes = _boxes.Count, meshes = _meshes.Count, prims = boxes + meshes;
		Snapshot();
		if (_hitPagesDirty)
		{
			_hitPagesDirty = false;
			var pages = new byte[Math.Max(_hitPages.Count, 1) * 4];
			for (int p = 0; p < _hitPages.Count; p++)
				BinaryPrimitives.WriteInt32LittleEndian(pages.AsSpan(p * 4), _hitPages[p]);
			_hitPageData = pages;
			_structureChanged = true; // uploaded with the instance data (GeometryVersion)
		}
		bool structural = _structureChanged || _primXf.Length != prims || _boxData.Length != boxes * BoxStride
			|| _instanceData.Length != meshes * InstanceStride;
		_structureChanged = false;
		if (_boxRaw.Length != boxes)
			_boxRaw = new Transform3D[boxes];
		if (_primDynamic.Length != prims)
		{
			// Kept across resizes (slots don't move): a structural change mustn't make every moving object
			// static for a frame (each switch re-traces its area).
			Array.Resize(ref _primDynamic, prims);
			Array.Resize(ref _primMovedTicks, prims);
			Array.Resize(ref _primXfTicks, prims);
			Array.Resize(ref _primSpeedXf, prims);
			Array.Resize(ref _primSpeedTicks, prims);
		}
		long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		long settleTicks = (long)(Mathf.Max(MovingObjectSettleTime, 0.05f) * System.Diagnostics.Stopwatch.Frequency);
		float fastMove = MovingObjectDynamicSpeed, fastTurn = Mathf.DegToRad(MovingObjectDynamicTurnSpeed);
		float fastScale = Mathf.Log(1f + Mathf.Max(MovingObjectDynamicScaleSpeed, 0f));
		bool movingAffectsGi = _movingObjectsAffectGi;
		if (_primXf.Length != prims)
		{
			_primXf = new Transform3D[prims];
			_primStamp = new long[prims];
			_primAlive = new bool[prims];
			_packedAlbedo = new Color[prims];
			_packedEmission = new Color[prims];
			_packedLayers = new uint[prims];
		}

		// What changed since the last pack: only those primitives are re-packed, and the top-level BVH is
		// refitted (not rebuilt) when the same primitives just moved - every few frames while a skeleton mesh
		// animates. Exact comparisons: a static node recomputes the identical transform.
		_dirtyPrims.Clear();
		bool moved = structural, aliveChanged = false, deformMoved = false, soundMoved = structural;
		for (int i = 0; i < prims; i++)
		{
			bool isBox = i < boxes;
			bool alive = isBox
				? _boxes[i].Alive && IsInstanceValid(_boxes[i].Node)
				: MeshTraced(i - boxes);
			Transform3D xf = default;
			if (alive && isBox)
			{
				Transform3D raw = _boxXf[i];
				if (!structural && _primAlive[i] && raw == _boxRaw[i])
					xf = _primXf[i]; // unchanged: skip rebuilding the scaled transform
				else
					xf = raw * new Transform3D(Basis.FromScale(_boxes[i].Size), Vector3.Zero);
				_boxRaw[i] = raw;
			}
			else if (alive)
			{
				xf = MeshTransform(i - boxes);
			}
			bool dirty = structural;
			// Dynamic (MovingObjectsAffectGi off): while it moves, turns or scales faster than the
			// MovingObjectDynamic* speeds, until it has been slower for MovingObjectSettleTime.
			bool canMove = alive && !movingAffectsGi && CanGoDynamic(i, boxes);
			if (canMove && _primAlive[i] && xf != _primXf[i])
			{
				if (_primXfTicks[i] != 0 && MovedFast(i, xf, nowTicks, fastMove, fastTurn, fastScale))
					_primMovedTicks[i] = nowTicks; // (_primMovedTicks: when it was last fast)
				_primXfTicks[i] = nowTicks;
			}
			else if (!canMove || !_primAlive[i])
				_primXfTicks[i] = alive ? nowTicks : 0;
			bool dynamic = canMove && (PrimLoose(i)
				|| (_primMovedTicks[i] != 0 && nowTicks - _primMovedTicks[i] < settleTicks));
			if (!alive)
				_primMovedTicks[i] = 0; // a free slot: whatever takes it starts static
			if (dynamic != _primDynamic[i])
			{
				_primDynamic[i] = dynamic;
				dirty = true; // flags repacked; the scene stamps it so the GI managers see the switch
			}
			if (alive != _primAlive[i])
			{
				aliveChanged = dirty = true;
				soundMoved |= SoundBlocks(i, boxes);
			}
			else if (alive && xf != _primXf[i])
			{
				moved = dirty = true;
				soundMoved |= SoundBlocks(i, boxes);
			}
			else if (alive && !isBox && DeformBoundsChanged(i - boxes))
			{
				moved = deformMoved = true; // its pose left its bounds: the top level is refitted (and uploaded)
			}
			else if (alive && (_primAlbedo[i] != _packedAlbedo[i] || _primEmission[i] != _packedEmission[i]
				|| _primLayers[i] != _packedLayers[i]))
			{
				dirty = true;
			}
			_primAlive[i] = alive;
			if (alive)
				_primXf[i] = xf;
			if (dirty)
			{
				_dirtyPrims.Add(i);
				_primStamp[i] = _geometryClock;
			}
		}

		if (_dirtyPrims.Count > 0)
		{
			// New arrays: the render thread may still be uploading the previous ones.
			byte[] boxBytes = structural ? new byte[boxes * BoxStride] : (byte[])_boxData.Clone();
			byte[] instBytes = structural ? new byte[meshes * InstanceStride] : (byte[])_instanceData.Clone();
			foreach (int i in _dirtyPrims)
			{
				_packedAlbedo[i] = _primAlbedo[i];
				_packedEmission[i] = _primEmission[i];
				_packedLayers[i] = _primLayers[i];
				if (i < boxes)
				{
					Span<byte> dst = boxBytes.AsSpan(i * BoxStride, BoxStride);
					if (!_primAlive[i])
						WriteParked(dst);
					else
					{
						WriteRowsAndColors(dst, _primXf[i].AffineInverse(), _primAlbedo[i], _primEmission[i]);
						uint glass = _boxes[i].Transparent ? WriteGlass(dst, _boxes[i].Albedo, _boxes[i].Coverage, _primVisible[i]) : 0u;
						BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(60), _boxes[i].Spec | glass | (_primDynamic[i] ? 1u : 0u)); // colors.w (bit 0 BOX_MOVING)
					}
					continue;
				}
				int m = i - boxes;
				Span<byte> inst = instBytes.AsSpan(m * InstanceStride, InstanceStride);
				if (!_primAlive[i])
				{
					WriteParked(inst);
					continue;
				}
				WriteRowsAndColors(inst, _primXf[i].AffineInverse(), _primAlbedo[i], _primEmission[i]);
				BinaryPrimitives.WriteInt32LittleEndian(inst.Slice(64), _meshes[m].Blas.NodeBase);
				BinaryPrimitives.WriteInt32LittleEndian(inst.Slice(68), _meshes[m].Blas.TriBase);
				bool alphaTest = TracedAlphaTest(_meshes[m]);
				BinaryPrimitives.WriteInt32LittleEndian(inst.Slice(72), // MESH_TWO_SIDED | DYNAMIC | REFLECT_ONLY | ALPHA_TEST | NO_REFLECT | MOVING, render layers << 8
					(_meshes[m].TwoSided || alphaTest ? 1 : 0) | (_meshes[m].Skeleton != null ? 2 : 0) | (_meshes[m].ReflectOnly ? 8 : 0)
					| (alphaTest ? 16 : 0) | (_meshes[m].NoReflect ? 32 : 0) | (_primDynamic[i] ? 64 : 0) | (int)(_primLayers[i] << 8));
				BinaryPrimitives.WriteInt32LittleEndian(inst.Slice(76), _meshes[m].HitBase);
				PackTexture(inst.Slice(80), _meshes[m].Tex);
				uint alphaBits = alphaTest ? AlphaBits(_meshes[m].AlphaCut)
					: _meshes[m].Transparent ? WriteGlass(inst, _meshes[m].Albedo, _meshes[m].Coverage, _primVisible[i]) : 0u;
				BinaryPrimitives.WriteUInt32LittleEndian(inst.Slice(60), SurfaceFlags() | _meshes[m].Spec | alphaBits); // colors.w
			}
			_boxData = boxBytes;
			_instanceData = instBytes;
			_emitterData = PackEmitters(boxes, out _emitterCount);
			_geometryVersion++;
		}
		else if (deformMoved)
			_geometryVersion++; // nothing to repack, but the top-level BVH changes below
		SoundGeometryChanged(soundMoved, structural || aliveChanged, nowTicks);

		if (!moved && !aliveChanged)
			return;
		if (_primLo.Length != prims)
		{
			_primLo = new Vector3[prims];
			_primHi = new Vector3[prims];
		}
		int aliveCount = 0;
		for (int i = 0; i < prims; i++)
		{
			if (!_primAlive[i])
				continue;
			aliveCount++;
			if (i < boxes)
			{
				RCGIBoxBvh.BoxBounds(_primXf[i], out _primLo[i], out _primHi[i]);
			}
			else
			{
				Aabb w = MeshBounds(i - boxes, _primXf[i]).Grow(1e-3f);
				_primLo[i] = w.Position;
				_primHi[i] = w.End;
			}
		}
		if (!structural && !aliveChanged && _bvhBuilt && _bvhRefits < BvhRefitsBeforeRebuild)
		{
			_bvhNodes = RCGIBoxBvh.Refit(_bvhNodes, _bvhPrims, _primLo, _primHi);
			if (_transparentCount > 0)
				_tbvhNodes = RCGIBoxBvh.Refit(_tbvhNodes, _tbvhPrims, _primLo, _primHi);
			_bvhRefits++;
			return;
		}
		_bvhRefits = 0;
		_bvhBuilt = aliveCount > 0;
		// Opaque primitives in the main BVH, transparent ones in their own (rcgi_geometry transmittance).
		(_bvhNodes, _bvhPrims, _) = BuildBvh(prims, boxes, transparent: false);
		(_tbvhNodes, _tbvhPrims, _transparentCount) = BuildBvh(prims, boxes, transparent: true);
	}

	// Per primitive (boxes, then meshes): dynamic now (MovingObjectsAffectGi off), and when it last moved
	// (Stopwatch ticks, 0 = not since it came).
	private bool[] _primDynamic = [];
	private long[] _primMovedTicks = [];
	private long[] _primXfTicks = []; // when _primXf last changed (for the speed of the next change)
	private Transform3D[] _primSpeedXf = []; // where it was at _primSpeedTicks: its speed is measured from there
	private long[] _primSpeedTicks = [];
	private const double SpeedWindow = 0.1; // s
	private const float SpeedAtOnce = 3f; // times the limits: fast without waiting for the window

	/// Primitive i has just gone from _primXf[i] to xf: faster than the limits? Over SpeedWindow, not from the last
	/// step: physics moves things in steps, and two of them in frames 8 ms apart made a door at 70 degrees/s look
	/// twice as fast. It went out of the GI and back several times a second, each time with a full update.
	private bool MovedFast(int i, Transform3D xf, long now, float move, float turn, float scale)
	{
		double second = System.Diagnostics.Stopwatch.Frequency;
		if ((now - _primXfTicks[i]) / second > SpeedWindow || _primSpeedTicks[i] == 0)
		{
			_primSpeedXf[i] = _primXf[i]; // it stood still until now
			_primSpeedTicks[i] = now;
			return false;
		}
		double step = Math.Max((now - _primXfTicks[i]) / second, 1.0 / Math.Max(Engine.PhysicsTicksPerSecond, 1));
		if (FastChange(_primXf[i], xf, step, move * SpeedAtOnce, turn * SpeedAtOnce, scale * SpeedAtOnce))
			return true;
		double over = (now - _primSpeedTicks[i]) / second;
		if (over < SpeedWindow)
			return _primDynamic[i]; // as it was, until measured again
		bool fast = FastChange(_primSpeedXf[i], xf, over, move, turn, scale);
		_primSpeedXf[i] = xf;
		_primSpeedTicks[i] = now;
		return fast;
	}

	// Whether a transform went from a to b in dt seconds faster than the given move (m/s), turn (rad/s) or
	// scale (log of the size ratio a second) speeds.
	private static bool FastChange(Transform3D a, Transform3D b, double dt, float move, float turn, float scale)
	{
		if (dt <= 1e-5)
			return false; // same tick: no speed to tell
		float t = (float)dt;
		if (a.Origin.DistanceTo(b.Origin) > move * t)
			return true;
		Vector3 sa = a.Basis.Scale, sb = b.Basis.Scale;
		for (int k = 0; k < 3; k++)
			if (sa[k] > 1e-6f && sb[k] > 1e-6f && Mathf.Abs(Mathf.Log(sb[k] / sa[k])) > scale * t)
				return true;
		Quaternion qa = a.Basis.Orthonormalized().GetRotationQuaternion(), qb = b.Basis.Orthonormalized().GetRotationQuaternion();
		return qa.AngleTo(qb) > turn * t;
	}

	/// Whether primitive `slot` (boxes, then meshes) is a moving object the GI leaves out for now
	/// (MovingObjectsAffectGi off). Any thread; as of the last RefreshGeometry.
	public bool PrimDynamic(int slot)
	{
		bool[] d = _primDynamic;
		return slot < d.Length && d[slot];
	}

	/// Whether primitive `slot` (boxes, then meshes) is part of a small loose physics object the GI always
	/// leaves out (LooseObjectSize).
	public bool PrimLoose(int slot)
	{
		if (_movingObjectsAffectGi)
			return false;
		float size = slot < _boxes.Count ? _boxes[slot].LooseSize : _meshes[slot - _boxes.Count].LooseSize;
		return size > 0f && size <= LooseObjectSize && CanGoDynamic(slot, _boxes.Count);
	}

	/// Whether primitive i may be left out of the GI while it moves: not a skeleton mesh (they have their
	/// own switch), not glowing (its light would go), not opted in (rcgi_moving_gi).
	private bool CanGoDynamic(int i, int boxes)
	{
		if (i < boxes)
		{
			BoxSource b = _boxes[i];
			return !b.MovesGi && !(b.EmissionEnergy > 0f && b.Emission.R + b.Emission.G + b.Emission.B > 0f);
		}
		MeshSource m = _meshes[i - boxes];
		return !m.MovesGi && m.Skeleton == null && m.Deform == null && !m.ReflectOnly
			&& !(m.EmissionEnergy > 0f && m.Emission.R + m.Emission.G + m.Emission.B > 0f);
	}

	private bool PrimTransparent(int i, int boxes) =>
		i < boxes ? _boxes[i].Transparent : _meshes[i - boxes].Transparent && !TracedAlphaTest(_meshes[i - boxes]);

	private (byte[] Nodes, byte[] Prims, int Count) BuildBvh(int prims, int boxes, bool transparent)
	{
		int count = 0;
		for (int i = 0; i < prims; i++)
			if (_primAlive[i] && PrimTransparent(i, boxes) == transparent)
				count++;
		if (count == 0)
			return (EmptyBvh(), new byte[4], 0);
		var lo = new Vector3[count];
		var hi = new Vector3[count];
		var primOf = new int[count];
		for (int i = 0, k = 0; i < prims; i++)
		{
			if (!_primAlive[i] || PrimTransparent(i, boxes) != transparent)
				continue;
			lo[k] = _primLo[i];
			hi[k] = _primHi[i];
			primOf[k++] = i;
		}
		var order = new int[count];
		byte[] nodes = RCGIBoxBvh.Build(lo, hi, order);
		var primBytes = new byte[order.Length * 4];
		for (int k = 0; k < order.Length; k++)
			BinaryPrimitives.WriteInt32LittleEndian(primBytes.AsSpan(k * 4), primOf[order[k]]);
		return (nodes, primBytes, count);
	}

	/// Refits in a row before a full rebuild: a refitted tree loosens as things move away from where it
	/// was built (a skeleton mesh crossing a room stretches the nodes it started in).
	private const int BvhRefitsBeforeRebuild = 30;
	private int _bvhRefits;
	private bool _bvhBuilt;
	private bool[] _primAlive = [];
	private Transform3D[] _boxRaw = []; // box node transforms the packed _primXf were built from
	private Color[] _packedAlbedo = [], _packedEmission = [];
	private uint[] _packedLayers = [];
	private Vector3[] _primLo = [], _primHi = [];
	private readonly List<int> _dirtyPrims = [];

	/// A dead slot: world_to_local sends every point to (1e6, 1e6, 1e6) and every direction to 0, so no
	/// ray can hit it (a RC ray whose cached hit pointed at it just misses until its area is re-traced).
	private static void WriteParked(Span<byte> dst)
	{
		dst.Clear();
		for (int row = 0; row < 3; row++)
			BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(row * 16 + 12), 1e6f);
	}

	/// One node that no ray enters (inverted bounds), skip = 1 = node count: traversal ends at once.
	private static byte[] EmptyBvh()
	{
		var b = new byte[RCGIBoxBvh.NodeStride];
		for (int k = 0; k < 3; k++)
		{
			BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(k * 4), 1e30f);
			BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(16 + k * 4), -1e30f);
		}
		BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), 1);
		return b;
	}

	/// 3 vec4 rows of the affine world_to_local, then 8 halves: albedo rgb, emission rgb, 2 padding.
	private static uint AlphaBits(float alpha) => ((uint)Mathf.RoundToInt(Mathf.Clamp(alpha, 0f, 1f) * 127f)) << 1;

	/// A transparent box / instance (after WriteRowsAndColors): its colour in the emission halves (glass
	/// doesn't glow; the albedo halves hold its transmittance) for reflections to shade it; returns its
	/// coverage for colors.w bits 1-7 (rcgi_geometry hit_glass). Hidden: nothing to see.
	private static uint WriteGlass(Span<byte> dst, Color albedo, float coverage, bool visible)
	{
		if (!visible)
			return 0u;
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(54), (Half)albedo.R);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(56), (Half)albedo.G);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(58), (Half)albedo.B);
		return AlphaBits(coverage);
	}

	private static void WriteRowsAndColors(Span<byte> dst, Transform3D w2l, Color albedo, Color emission)
	{
		for (int row = 0; row < 3; row++)
		{
			Span<byte> r = dst.Slice(row * 16, 16);
			BinaryPrimitives.WriteSingleLittleEndian(r, w2l.Basis.X[row]);
			BinaryPrimitives.WriteSingleLittleEndian(r.Slice(4), w2l.Basis.Y[row]);
			BinaryPrimitives.WriteSingleLittleEndian(r.Slice(8), w2l.Basis.Z[row]);
			BinaryPrimitives.WriteSingleLittleEndian(r.Slice(12), w2l.Origin[row]);
		}
		Span<float> halves = stackalloc float[8] { albedo.R, albedo.G, albedo.B, emission.R, emission.G, emission.B, 0, 0 };
		Span<byte> c = dst.Slice(48, 16);
		for (int k = 0; k < 8; k++)
			BinaryPrimitives.WriteHalfLittleEndian(c.Slice(k * 2), (Half)Mathf.Min(halves[k], 65000f));
	}

	/// The 20 render layers: a mesh's Layers and a light's ShadowCasterMask, compared on the GPU for GI shadow rays.
	private const uint CasterLayers = 0xFFFFF;

	/// Writes one light's GPU data (4 vec4) at f[o..o+15]; all zero if it doesn't feed GI.
	/// Layout: position+range, colour+decay, spot direction+cos(angle) (w < -1.5 = omni), x cone exponent,
	/// y shadow_caster_mask (meshes on none of its layers don't shadow it in the GI, like in Godot).
	/// f[o+15] = 1 marks a contributing light (ignored by the GPU).
	public bool WriteLight(Light3D light, float[] f, int o)
	{
		Array.Clear(f, o, LightFloats);
		if (!IncludeLocalLights || !IsInstanceValid(light) || !light.IsVisibleInTree() || light.LightBakeMode == Light3D.BakeMode.Disabled)
			return false;
		if (!_dynamicLightsInProbes && RCGIManager.IsDynamicLight(light))
			return false; // its bounce is drawn by the screen GI (PackDynamicLights)
		Transform3D xf = GiTransform(light);

		float range, decay, cosCone = -2f, coneExp = 1f;
		Vector3 dir = Vector3.Zero;
		if (light is SpotLight3D spot)
		{
			range = spot.SpotRange;
			decay = spot.SpotAttenuation;
			cosCone = Mathf.Cos(Mathf.DegToRad(spot.SpotAngle));
			coneExp = 1f / Mathf.Max(spot.SpotAngleAttenuation, 1e-4f);
			dir = -xf.Basis.Z.Normalized(); // spots shine along -Z
		}
		else
		{
			var omni = (OmniLight3D)light;
			range = omni.OmniRange;
			decay = omni.OmniAttenuation;
		}

		// Godot multiplies non-physical light energy by PI (the diffuse BRDF divides it back out).
		Color c = light.LightColor.SrgbToLinear() * (light.LightEnergy * Mathf.Pi * light.LightIndirectEnergy);
		PutVec4(f, o + 0, xf.Origin, range);
		f[o + 4] = c.R; f[o + 5] = c.G; f[o + 6] = c.B; f[o + 7] = decay;
		PutVec4(f, o + 8, dir, cosCone);
		f[o + 12] = coneExp;
		f[o + 13] = light.ShadowCasterMask & CasterLayers; // exact in a float (20 bits)
		f[o + 15] = 1f;
		return true;
	}

	/// Moving lights for their bounce in the screen GI (DynamicLightsInProbes off): WriteLight's first 16
	/// floats at their current transform plus their x axis (4), for at most RCGIScreenGi.MaxDynLights, the
	/// nearest to `eye` first. Empty when none.
	private float[] PackDynamicLights(Vector3 eye)
	{
		if (_dynamicLightsInProbes || !IncludeLocalLights)
			return [];
		_dynPick.Clear();
		foreach (Light3D light in _localLights)
			if (IsInstanceValid(light) && light.IsVisibleInTree() && light.LightBakeMode != Light3D.BakeMode.Disabled
				&& light.LightEnergy * light.LightIndirectEnergy > 0f && RCGIManager.IsDynamicLight(light))
				_dynPick.Add(light);
		if (_dynPick.Count == 0)
			return [];
		if (_dynPick.Count > RCGIScreenGi.MaxDynLights)
			_dynPick.Sort((a, b) => a.GlobalPosition.DistanceSquaredTo(eye).CompareTo(b.GlobalPosition.DistanceSquaredTo(eye)));
		int n = Math.Min(_dynPick.Count, RCGIScreenGi.MaxDynLights);
		var f = new float[n * 20];
		for (int i = 0; i < n; i++)
		{
			Light3D light = _dynPick[i];
			Transform3D xf = light.GlobalTransform;
			float range, decay, cosCone = -2f, coneExp = 1f;
			Vector3 dir = Vector3.Zero;
			if (light is SpotLight3D spot)
			{
				range = spot.SpotRange;
				decay = spot.SpotAttenuation;
				cosCone = Mathf.Cos(Mathf.DegToRad(spot.SpotAngle));
				coneExp = 1f / Mathf.Max(spot.SpotAngleAttenuation, 1e-4f);
				dir = -xf.Basis.Z.Normalized();
			}
			else
			{
				var omni = (OmniLight3D)light;
				range = omni.OmniRange;
				decay = omni.OmniAttenuation;
			}
			Color c = light.LightColor.SrgbToLinear() * (light.LightEnergy * Mathf.Pi * light.LightIndirectEnergy);
			int o = i * 20;
			PutVec4(f, o, xf.Origin, range);
			f[o + 4] = c.R; f[o + 5] = c.G; f[o + 6] = c.B; f[o + 7] = decay;
			PutVec4(f, o + 8, dir, cosCone);
			f[o + 12] = coneExp;
			f[o + 13] = light.ShadowCasterMask & CasterLayers;
			PutVec4(f, o + 16, xf.Basis.X.Normalized(), 0f);
		}
		return f;
	}

	private readonly List<Light3D> _dynPick = [];

	// Moving lights where the GI has them (DynamicLightStep): held transform, and since when a step waits.
	private readonly Dictionary<Light3D, (Transform3D Xf, ulong WaitingSince)> _heldLights = [];

	/// Where the GI has the light: its transform, or for a moving light the one it was last stepped to.
	private Transform3D GiTransform(Light3D light)
	{
		Transform3D now = light.GlobalTransform;
		if (!RCGIManager.IsDynamicLight(light))
			return now;
		if (!_heldLights.TryGetValue(light, out var held))
		{
			_heldLights[light] = (now, 0);
			return now;
		}
		bool moved = now.Origin.DistanceTo(held.Xf.Origin) > DynamicLightStep
			|| (light is not OmniLight3D && held.Xf.Basis.Z.Normalized().AngleTo(now.Basis.Z.Normalized()) > Mathf.DegToRad(DynamicLightTurn));
		if (!moved)
		{
			if (held.WaitingSince != 0)
				_heldLights[light] = (held.Xf, 0);
			return held.Xf;
		}
		ulong t = Time.GetTicksMsec();
		ulong since = held.WaitingSince != 0 ? held.WaitingSince : t;
		bool waited = (t - since) / 1000f >= DynamicLightMaxWait;
		if (Rc != null && Rc.MoverWorkPending && !waited)
		{
			_heldLights[light] = (held.Xf, since); // the last step's relight is still going
			return held.Xf;
		}
		_heldLights[light] = (now, 0);
		return now;
	}

	private float[] _packedLightSig;
	private byte[] _packedLights = new byte[LightFloats * 4];
	private int _packedLightCount;

	/// Contributing lights (layout of WriteLight), any number. Repacked only when a light changed (the
	/// same array is returned otherwise, so the GI skips the upload).
	public byte[] PackLights(out int count)
	{
		float[] sig = LightSignature;
		if (_packedLightSig == null || !sig.AsSpan().SequenceEqual(_packedLightSig))
		{
			_packedLightSig = (float[])sig.Clone();
			int n = 0;
			for (int o = 0; o < sig.Length; o += LightFloats)
				if (sig[o + 15] > 0.5f) // contributing (WriteLight)
					n++;
			var f = new float[Mathf.Max(n, 1) * LightFloats];
			int k = 0;
			for (int o = 0; o < sig.Length; o += LightFloats)
				if (sig[o + 15] > 0.5f)
					Array.Copy(sig, o, f, k++ * LightFloats, LightFloats);
			_packedLights = ToBytes(f);
			_packedLightCount = n;
		}
		count = _packedLightCount;
		return _packedLights;
	}

	public bool SunOn => Sun != null && Sun.IsVisibleInTree() && Sun.LightBakeMode != Light3D.BakeMode.Disabled;

	/// Direction toward the sun (light travels along the node's -Z).
	public Vector3 SunDirection => SunOn ? Sun.GlobalBasis.Z.Normalized() : Vector3.Up;

	/// Linear colour * energy * PI * indirect energy (Godot's non-physical light units).
	public Color SunColor => SunOn ? Sun.LightColor.SrgbToLinear() * (Sun.LightEnergy * Mathf.Pi * Sun.LightIndirectEnergy) : new Color(0, 0, 0);

	/// Linear sky colours * sky energy: from the environment's ProceduralSkyMaterial, or its background
	/// colour when the background is a plain colour (e.g. underground levels).
	public void GetSky(out Color top, out Color horizon, out Color ground)
	{
		Snapshot();
		top = _skyTop;
		horizon = _skyHorizon;
		ground = _skyGround;
	}

	private void ReadSky(out Color top, out Color horizon, out Color ground)
	{
		// What the camera shows behind the level. No environment, or a background that isn't a colour or a
		// sky (canvas, keep, camera feed) = black. (A built-in blue sky used to light every level whose
		// environment had no ProceduralSkyMaterial - e.g. the default Clear Color background - from above.)
		Color t = new(0, 0, 0), h = t, g = t;
		float energy = 1f;
		Godot.Environment env = Environment;
		if (env != null && env.BackgroundMode is Godot.Environment.BGMode.Color or Godot.Environment.BGMode.ClearColor)
		{
			t = h = g = env.BackgroundMode == Godot.Environment.BGMode.Color
				? env.BackgroundColor
				: ProjectSettings.GetSetting("rendering/environment/defaults/default_clear_color", new Color(0.3f, 0.3f, 0.3f)).AsColor();
			energy = env.BackgroundEnergyMultiplier;
		}
		else if (env?.BackgroundMode == Godot.Environment.BGMode.Sky && env.Sky?.SkyMaterial is ProceduralSkyMaterial psm)
		{
			t = psm.SkyTopColor;
			h = psm.SkyHorizonColor;
			g = psm.GroundBottomColor;
			energy = psm.SkyEnergyMultiplier;
		}
		else if (env?.BackgroundMode == Godot.Environment.BGMode.Sky && env.Sky?.SkyMaterial != null)
		{
			// Physical / shader skies (and pictures not ready yet) can't be read here: a neutral daylight sky
			// stands in. Sky pictures: SkyMap.
			t = new(0.25f, 0.45f, 0.8f);
			h = new(0.65f, 0.72f, 0.8f);
			g = new(0.2f, 0.18f, 0.16f);
		}
		top = t.SrgbToLinear() * energy;
		horizon = h.SrgbToLinear() * energy;
		ground = g.SrgbToLinear() * energy;
	}

	public float[] SunSignature()
	{
		var sig = new float[7];
		if (!SunOn)
			return sig;
		Vector3 d = Sun.GlobalBasis.Z;
		Color c = Sun.LightColor * (Sun.LightEnergy * Sun.LightIndirectEnergy);
		sig[0] = d.X; sig[1] = d.Y; sig[2] = d.Z; sig[3] = c.R; sig[4] = c.G; sig[5] = c.B; sig[6] = 1;
		return sig;
	}

	// ---------------------------------------------------------------- helpers

	public static void PutVec4(float[] f, int o, Vector3 v, float w)
	{
		f[o] = v.X; f[o + 1] = v.Y; f[o + 2] = v.Z; f[o + 3] = w;
	}

	public static void PutColor(float[] f, int o, Color c, float scale)
	{
		f[o] = c.R * scale; f[o + 1] = c.G * scale; f[o + 2] = c.B * scale; f[o + 3] = 1;
	}

	public static byte[] ToBytes(float[] f)
	{
		var bytes = new byte[f.Length * 4];
		Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
		return bytes;
	}
}
