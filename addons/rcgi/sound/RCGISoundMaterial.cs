using Godot;
using System.Collections.Generic;

/// What a surface does to sound, for low and high frequencies apart: how much of it a bounce swallows and how much
/// a wall of it holds back. Low goes through walls, high doesn't: that is the muffling.
///
/// Which one an object is made of: the string metadata "sound_material" (names below) on its mesh node, a body
/// directly below it, its StandardMaterial3D, or any node above it, in this order. Without one it is guessed from
/// its material: see-through = glass, metallic = metal, else by its name or its texture's ("wood_planks"), else
/// concrete; a terrain is dirt. Loose things (rigid bodies): see Loose.
public sealed class RCGISoundMaterial
{
	public static readonly StringName Meta = "sound_material";

	/// Share of the energy a bounce swallows, 0..1.
	public readonly float AbsorbLow, AbsorbHigh;
	/// Decibels lost going through: for the surfaces, however thin, and for every metre inside.
	public readonly float SkinLow, SkinHigh, MetreLow, MetreHigh;

	private RCGISoundMaterial(float absorbLow, float absorbHigh, float skinLow, float skinHigh, float metreLow, float metreHigh)
	{
		AbsorbLow = absorbLow;
		AbsorbHigh = absorbHigh;
		SkinLow = skinLow;
		SkinHigh = skinHigh;
		MetreLow = metreLow;
		MetreHigh = metreHigh;
	}

	private static readonly Dictionary<string, RCGISoundMaterial> ByName = new()
	{
		//                  bounce       skin, dB     per metre, dB
		["concrete"] = new(0.10f, 0.15f, 8f, 16f, 70f, 150f),
		["rock"] = new(0.14f, 0.22f, 10f, 20f, 80f, 170f),
		["wood"] = new(0.18f, 0.14f, 9f, 17f, 90f, 200f),
		["metal"] = new(0.05f, 0.07f, 8f, 18f, 200f, 400f),
		["glass"] = new(0.12f, 0.06f, 5f, 12f, 100f, 250f),
		["dirt"] = new(0.35f, 0.55f, 10f, 22f, 60f, 140f),
		["cloth"] = new(0.30f, 0.75f, 1f, 5f, 15f, 60f),
	};

	/// Words in the names of materials and textures, for Guess.
	private static readonly (string Word, string Name)[] Words =
	[
		("wood", "wood"), ("plank", "wood"), ("metal", "metal"), ("steel", "metal"), ("iron", "metal"), ("rust", "metal"),
		("glass", "glass"), ("rock", "rock"), ("stone", "rock"), ("cliff", "rock"), ("dirt", "dirt"), ("soil", "dirt"), ("mud", "dirt"),
		("sand", "dirt"), ("gravel", "dirt"), ("grass", "dirt"), ("cloth", "cloth"), ("fabric", "cloth"), ("carpet", "cloth"),
		("curtain", "cloth"), ("concrete", "concrete"), ("brick", "concrete"), ("plaster", "concrete"), ("tile", "concrete"),
	];

	private static RCGISoundMaterial Fallback => ByName["concrete"];
	public static RCGISoundMaterial Ground => ByName["dirt"];

	/// The one its metadata names, null without any.
	public static RCGISoundMaterial Tagged(Node node, Material material)
	{
		if (node.HasMeta(Meta))
			return Named(node);
		foreach (Node c in node.GetChildren())
			if (c is PhysicsBody3D && c.HasMeta(Meta))
				return Named(c);
		if (material != null && material.HasMeta(Meta))
			return Named(material);
		for (Node n = node.GetParent(); n != null; n = n.GetParent())
			if (n.HasMeta(Meta))
				return Named(n);
		return null;
	}

	private static RCGISoundMaterial Named(GodotObject tagged)
	{
		string name = tagged.GetMeta(Meta).AsString();
		if (ByName.TryGetValue(name, out RCGISoundMaterial found))
			return found;
		string who = tagged is Node n ? n.Name : (tagged as Resource)?.ResourceName;
		GD.PushWarning($"GI: {who}: unknown {Meta} \"{name}\", taken for concrete. Known: {string.Join(", ", ByName.Keys)}");
		return Fallback;
	}

	/// What a material looks like it is.
	public static RCGISoundMaterial Guess(BaseMaterial3D material)
	{
		if (material == null)
			return Fallback;
		if (material.Transparency == BaseMaterial3D.TransparencyEnum.Alpha)
			return ByName["glass"];
		if (material.Metallic >= 0.5f)
			return ByName["metal"];
		string names = $"{material.ResourceName} {OwnFile(material)} {OwnFile(material.AlbedoTexture)}".ToLowerInvariant();
		foreach (var (word, name) in Words)
			if (names.Contains(word))
				return ByName[name];
		return Fallback;
	}

	/// Its file's name, "" for one inside a scene (that would be the scene's).
	private static string OwnFile(Resource r) =>
		r == null || r.ResourcePath.Contains("::") ? "" : r.ResourcePath.GetFile().GetBaseName();

	// Decibels a loose thing in the way takes off, per metre of its size, and the most of it.
	private const float LooseLow = 2.5f, LooseHigh = 9f, LooseMost = 2f;

	/// A crate, a barrel: free on all sides, so sound bends around it rather than going through. What it is made of
	/// hardly matters, its size does: a little treble goes, more the larger it is. Being this mild, one carried
	/// past doesn't make the sound jump either.
	public static RCGISoundMaterial Loose(float size)
	{
		RCGISoundMaterial wood = ByName["wood"];
		size = Mathf.Min(size, LooseMost);
		return new RCGISoundMaterial(wood.AbsorbLow, wood.AbsorbHigh, LooseLow * size, LooseHigh * size, 0f, 0f);
	}
}
