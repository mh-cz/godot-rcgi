using Godot;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

/// GI materials for every shader. Each traced surface shows a material that writes RCGI's indirect light
/// (rcgi_gi.gdshaderinc, RCGI_APPLY at the end of fragment()):
///   StandardMaterial3D / ORMMaterial3D (EngineMaterialCode): the code the engine itself generates for the
///     material, with RCGI_APPLY injected and every parameter copied across, so every feature looks as it
///     does without RCGI. That code arrives a frame after it is asked for (RCGINativeShader); until then, and
///     wherever the engine doesn't hand it out, rcgi_surface (a minimal hand-written copy) stands in.
///   Other spatial ShaderMaterials (CustomShaders): used as they are when they include rcgi_gi.gdshaderinc
///     themselves (opt-in); otherwise a copy with RCGI_APPLY injected; shaders that can't take it (their own
///     IRRADIANCE, a return in fragment(), relative includes) keep their look without RCGI's light. Unshaded
///     ones, and materials with the metadata rcgi_ignore = true, are left alone and not traced.
/// Tracing reads a StandardMaterial3D's properties; a custom material is traced as a stand-in
/// StandardMaterial3D (CustomStandIn) of its usual uniforms (albedo colour / texture, roughness, metallic)
/// or of its metadata rcgi_albedo, rcgi_emission, rcgi_emission_energy, else mid-grey.
public partial class RCGI
{
	private const string NativeGroup = "_native_shader_source_visualizer"; // Material::inspect_native_shader_code
	private const int NativeTries = 10; // frames a material's code is asked for before it keeps the fallback
	private const int NativePollFrames = 60; // every material asked again this often: edits that changed its code

	/// A StandardMaterial3D shown with its engine-generated code: that shader (as the engine has it: a new one
	/// once a feature is switched), its parameters, and their values as last copied.
	private sealed class NativeInfo
	{
		public Rid Shader;
		public StringName[] Params;
		public object[] Values;
	}

	/// A custom ShaderMaterial and what RCGI shows for it.
	private sealed class CustomInfo
	{
		public ShaderMaterial User;
		public string Code; // its shader code when last looked at
		public bool OptIn; // includes rcgi_gi.gdshaderinc itself: shown as it is
		public bool Passive; // can't take RCGI_APPLY: shown as it is, without RCGI's light
		public StringName[] Params;
		public object[] Values;
	}

	private readonly Dictionary<BaseMaterial3D, NativeInfo> _native = [];
	private readonly Dictionary<BaseMaterial3D, int> _nativeWanted = []; // value: tries left
	private readonly HashSet<BaseMaterial3D> _nativeAsked = []; // answers still to come
	private readonly Dictionary<string, Shader> _patchedShaders = [];
	private RCGINativeShader _nativeGrab;
	private int _nativePollFrame;
	private bool? _canInspect;

	private readonly Dictionary<BaseMaterial3D, CustomInfo> _custom = []; // stand-in -> its custom material
	private readonly Dictionary<ShaderMaterial, BaseMaterial3D> _standInOf = []; // null: not one RCGI takes

	// ---------------------------------------------------------------- engine-generated code

	private void RequestNative(BaseMaterial3D src)
	{
		if (!_nativeAsked.Contains(src))
			_nativeWanted[src] = NativeTries;
	}

	/// Every frame: asks the engine for the generated shader of each material waiting for it, and every
	/// NativePollFrames for all of them again (a feature switched in the inspector or by a script makes a
	/// new shader). The answers come at the end of the frame (NativeAnswered).
	private void PumpNativeShaders()
	{
		if (!EngineMaterialCode)
			return;
		if (++_nativePollFrame % NativePollFrames == 0)
			foreach (BaseMaterial3D src in _native.Keys)
				RequestNative(src);
		if (_nativeWanted.Count == 0)
			return;
		_canInspect ??= ClassDB.ClassHasMethod("Material", "inspect_native_shader_code");
		if (_canInspect == false)
		{
			_nativeWanted.Clear(); // this engine build doesn't hand it out: the fallback stays
			return;
		}
		if (_nativeGrab == null)
		{
			_nativeGrab = new RCGINativeShader { Name = "NativeShaders" };
			AddChild(_nativeGrab, false, InternalMode.Back); // never saved, not in the scene dock
			_nativeGrab.AddToGroup(NativeGroup);
		}
		// The editor's own viewer is in the group too: out of it while asking, or it opens a window for each
		// answer. (The engine picks the nodes when asked; only the calls themselves are deferred.)
		var others = new List<Node>();
		foreach (Node n in GetTree().GetNodesInGroup(NativeGroup))
			if (n != _nativeGrab)
			{
				others.Add(n);
				n.RemoveFromGroup(NativeGroup);
			}
		foreach (BaseMaterial3D src in new List<BaseMaterial3D>(_nativeWanted.Keys))
		{
			if (!IsInstanceValid(src) || _nativeAsked.Contains(src))
			{
				_nativeWanted.Remove(src);
				continue;
			}
			_nativeAsked.Add(src);
			src.InspectNativeShaderCode();
			// Queued right behind the engine's answer (if it gave one): Last is then this material's shader.
			Callable.From(() => NativeAnswered(src)).CallDeferred();
		}
		foreach (Node n in others)
			n.AddToGroup(NativeGroup);
	}

	private void NativeAnswered(BaseMaterial3D src)
	{
		_nativeAsked.Remove(src);
		Rid shader = _nativeGrab.Last;
		_nativeGrab.Last = default;
		if (!shader.IsValid)
		{
			// No shader yet (made at the end of the frame the material was created): next frame, a few times.
			if (_nativeWanted.TryGetValue(src, out int tries) && --tries > 0)
				_nativeWanted[src] = tries;
			else
				_nativeWanted.Remove(src);
			return;
		}
		_nativeWanted.Remove(src);
		if (!IsInstanceValid(src) || !_converted.TryGetValue(src, out ShaderMaterial sm))
			return;
		if (_native.TryGetValue(src, out NativeInfo known) && known.Shader == shader)
			return; // unchanged
		string patched = InjectGi(RenderingServer.ShaderGetCode(shader), native: true);
		if (patched == null)
			return;
		var names = new List<StringName>();
		foreach (Godot.Collections.Dictionary p in RenderingServer.GetShaderParameterList(shader))
			names.Add(p["name"].AsStringName());
		_native[src] = new NativeInfo { Shader = shader, Params = names.ToArray() };
		sm.Shader = PatchedShader(patched);
		ApplySourceParams(sm, src);
		foreach (var (name, value) in _materialParams)
			sm.SetShaderParameter(name, value);
	}

	/// One Shader per distinct patched code (materials of the same features share it, as the engine's do).
	private Shader PatchedShader(string code)
	{
		if (!_patchedShaders.TryGetValue(code, out Shader shader))
			_patchedShaders[code] = shader = new Shader { Code = code };
		return shader;
	}

	/// The engine-generated material's parameters onto its GI material: its own values (textures, which the
	/// engine keeps as RIDs, as the material's texture objects), emission times EmissionScale.
	private void CopyNativeParams(ShaderMaterial sm, BaseMaterial3D src, NativeInfo info)
	{
		Rid mat = src.GetRid();
		info.Values = new object[info.Params.Length];
		for (int i = 0; i < info.Params.Length; i++)
		{
			Variant v = RenderingServer.MaterialGetParam(mat, info.Params[i]);
			info.Values[i] = v.Obj;
			if (v.VariantType == Variant.Type.Rid)
				v = TextureWithRid(src, v.AsRid());
			sm.SetShaderParameter(info.Params[i], v);
		}
		ApplyEmissionScale(sm, src);
	}

	private static Variant TextureWithRid(BaseMaterial3D src, Rid rid)
	{
		if (rid.IsValid)
			for (int t = 0; t < (int)BaseMaterial3D.TextureParam.Max; t++)
				if (src.GetTexture((BaseMaterial3D.TextureParam)t) is Texture2D tex && tex.GetRid() == rid)
					return tex;
		return default;
	}

	/// Whether any parameter value of an engine-generated material changed since it was copied.
	private static bool NativeValuesChanged(BaseMaterial3D src, NativeInfo info)
	{
		if (info.Values == null)
			return true;
		Rid mat = src.GetRid();
		for (int i = 0; i < info.Params.Length; i++)
			if (!SameValue(RenderingServer.MaterialGetParam(mat, info.Params[i]).Obj, info.Values[i]))
				return true;
		return false;
	}

	/// Uniform values as Variant.Obj gives them: arrays (a fresh copy each read) by their contents.
	private static bool SameValue(object a, object b)
		=> a is Array || b is Array ? System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(a, b) : Equals(a, b);

	/// Emission on screen times EmissionScale (Convert, edits, and the setting itself).
	private void ApplyEmissionScale(ShaderMaterial sm, BaseMaterial3D src)
	{
		if (_custom.ContainsKey(src))
			return; // a custom shader's emission is its own
		if (_native.TryGetValue(src, out NativeInfo info))
		{
			if (Array.IndexOf(info.Params, RCGISN.emission_energy) >= 0)
				sm.SetShaderParameter(RCGISN.emission_energy,
					RenderingServer.MaterialGetParam(src.GetRid(), RCGISN.emission_energy).AsSingle() * _emissionScale);
			return;
		}
		sm.SetShaderParameter(RCGISN.emission_energy, (src.EmissionEnabled ? src.EmissionEnergyMultiplier : 0f) * _emissionScale);
	}

	// ---------------------------------------------------------------- custom shaders

	/// The stand-in StandardMaterial3D a custom ShaderMaterial is traced as (and keyed by everywhere a source
	/// material is), or null for one RCGI leaves alone: not spatial, unshaded, rcgi_ignore, CustomShaders off.
	private BaseMaterial3D CustomStandIn(ShaderMaterial user)
	{
		if (_standInOf.TryGetValue(user, out BaseMaterial3D standIn))
			return standIn;
		string code = user.Shader?.Code;
		bool take = CustomShaders && code != null && user.Shader.GetMode() == Shader.Mode.Spatial
			&& !(user.HasMeta(RCGISN.rcgi_ignore) && user.GetMeta(RCGISN.rcgi_ignore).AsBool());
		CustomInfo info = take ? DescribeCustom(user, code) : null;
		if (info == null)
		{
			_standInOf[user] = null;
			return null;
		}
		standIn = new StandardMaterial3D();
		_standInOf[user] = standIn;
		_custom[standIn] = info;
		UpdateStandIn(standIn, info);
		return standIn;
	}

	/// What RCGI shows for a custom shader, or null for an unshaded one (no light to add, nothing to trace).
	private static CustomInfo DescribeCustom(ShaderMaterial user, string code)
	{
		string bare = StripComments(code);
		if (HasRenderMode(bare, "unshaded"))
			return null;
		bool optIn = bare.Contains("rcgi_gi.gdshaderinc") || Regex.IsMatch(bare, @"\bRCGI_APPLY\b");
		var info = new CustomInfo { User = user, Code = code, OptIn = optIn };
		info.Passive = !optIn && InjectGi(code, native: false) == null;
		var names = new List<StringName>();
		foreach (Godot.Collections.Dictionary p in user.Shader.GetShaderUniformList())
			names.Add(p["name"].AsStringName());
		info.Params = names.ToArray();
		return info;
	}

	/// The GI material for a custom shader (Convert): the shader itself (opt-in, or passive: then it gets none
	/// of RCGI's uniforms), or an injected copy.
	private ShaderMaterial CustomGiMaterial(CustomInfo info, out bool getsGi)
	{
		getsGi = !info.Passive;
		if (info.OptIn || info.Passive)
			return info.User;
		return new ShaderMaterial { Shader = PatchedShader(InjectGi(info.Code, native: false)) };
	}

	/// A custom material's own uniform values onto its injected copy.
	private static void CopyCustomParams(ShaderMaterial sm, CustomInfo info)
	{
		info.Values = new object[info.Params.Length];
		for (int i = 0; i < info.Params.Length; i++)
		{
			Variant v = info.User.GetShaderParameter(info.Params[i]);
			info.Values[i] = v.Obj;
			sm.SetShaderParameter(info.Params[i], v);
		}
		sm.NextPass = info.User.NextPass;
		sm.RenderPriority = info.User.RenderPriority;
	}

	private static bool CustomValuesChanged(CustomInfo info)
	{
		if (info.Values == null)
			return true;
		for (int i = 0; i < info.Params.Length; i++)
			if (!SameValue(info.User.GetShaderParameter(info.Params[i]).Obj, info.Values[i]))
				return true;
		return false;
	}

	private static readonly string[] AlbedoNames = ["albedo", "albedo_color", "base_color", "color", "tint"];
	private static readonly string[] AlbedoTextureNames = ["texture_albedo", "albedo_texture", "albedo_tex", "main_texture", "texture"];

	/// The stand-in's traced values from the custom material: metadata rcgi_albedo / rcgi_emission /
	/// rcgi_emission_energy first, then the usual uniform names, else mid-grey; transparency and culling from
	/// what the shader writes and its render_mode. Its MaterialSignature changing re-traces it (PollMaterialEdits).
	private static void UpdateStandIn(BaseMaterial3D standIn, CustomInfo info)
	{
		ShaderMaterial user = info.User;
		string bare = StripComments(info.Code);
		Variant Uniform(string[] names, Variant.Type type)
		{
			foreach (string n in names)
				if (Array.IndexOf(info.Params, (StringName)n) >= 0)
				{
					Variant v = user.GetShaderParameter(n);
					if (v.VariantType == Variant.Type.Nil) // never set on the material: the shader's default
						v = RenderingServer.ShaderGetParameterDefault(user.Shader.GetRid(), n);
					if (v.VariantType == type)
						return v;
				}
			return default;
		}
		Color albedo = new(0.5f, 0.5f, 0.5f);
		Texture2D texture = null;
		if (user.HasMeta(RCGISN.rcgi_albedo))
			albedo = user.GetMeta(RCGISN.rcgi_albedo).AsColor();
		else
		{
			Variant c = Uniform(AlbedoNames, Variant.Type.Color);
			Variant t = Uniform(AlbedoTextureNames, Variant.Type.Object);
			texture = t.Obj as Texture2D;
			if (c.VariantType == Variant.Type.Color)
				albedo = c.AsColor();
			else if (texture != null)
				albedo = Colors.White;
		}
		standIn.AlbedoColor = albedo;
		standIn.AlbedoTexture = texture;
		Variant rough = Uniform(["roughness"], Variant.Type.Float), metal = Uniform(["metallic"], Variant.Type.Float);
		standIn.Roughness = rough.VariantType == Variant.Type.Float ? rough.AsSingle() : 1f;
		standIn.Metallic = metal.VariantType == Variant.Type.Float ? metal.AsSingle() : 0f;
		standIn.EmissionEnabled = user.HasMeta(RCGISN.rcgi_emission);
		if (standIn.EmissionEnabled)
		{
			standIn.Emission = user.GetMeta(RCGISN.rcgi_emission).AsColor();
			standIn.EmissionEnergyMultiplier = user.HasMeta(RCGISN.rcgi_emission_energy) ? user.GetMeta(RCGISN.rcgi_emission_energy).AsSingle() : 1f;
		}
		standIn.Transparency = Regex.IsMatch(bare, @"\b(ALPHA_SCISSOR_THRESHOLD|ALPHA_HASH_SCALE)\b") ? BaseMaterial3D.TransparencyEnum.AlphaScissor
			: !Regex.IsMatch(bare, @"\bALPHA\s*[-+*/]?=") ? BaseMaterial3D.TransparencyEnum.Disabled
			: HasRenderMode(bare, "depth_prepass_alpha") ? BaseMaterial3D.TransparencyEnum.AlphaDepthPrePass
			: BaseMaterial3D.TransparencyEnum.Alpha;
		standIn.CullMode = HasRenderMode(bare, "cull_disabled") || HasRenderMode(bare, "cull_front")
			? BaseMaterial3D.CullModeEnum.Disabled : BaseMaterial3D.CullModeEnum.Back;
	}

	/// Every 15 frames (PollMaterialEdits, before it compares signatures): custom materials whose code or
	/// values changed update their injected copy and their stand-in (whose new signature then re-traces them);
	/// engine-generated ones whose values changed get them copied (their code: PumpNativeShaders).
	private void SyncMaterialValues()
	{
		foreach (var (standIn, info) in _custom)
		{
			if (!IsInstanceValid(info.User) || !_converted.TryGetValue(standIn, out ShaderMaterial sm))
				continue;
			string code = info.User.Shader?.Code;
			if (code != null && code != info.Code)
			{
				// Opt-in or passive can't become an injected copy in place (or back): that needs a restart.
				CustomInfo now = DescribeCustom(info.User, code);
				if (now != null && now.OptIn == info.OptIn && now.Passive == info.Passive)
				{
					info.Code = code;
					info.Params = now.Params;
					info.Values = null;
					if (sm != info.User)
						sm.Shader = PatchedShader(InjectGi(code, native: false));
				}
			}
			if (CustomValuesChanged(info))
			{
				if (sm != info.User)
					CopyCustomParams(sm, info);
				else
					info.Values = Array.ConvertAll(info.Params, n => info.User.GetShaderParameter(n).Obj);
				UpdateStandIn(standIn, info);
			}
		}
		foreach (var (src, info) in _native)
			if (IsInstanceValid(src) && _converted.TryGetValue(src, out ShaderMaterial sm) && NativeValuesChanged(src, info))
				CopyNativeParams(sm, src, info);
	}

	// ---------------------------------------------------------------- injection

	/// A spatial shader with RCGI's light added: the include after shader_type / render_mode (with
	/// RCGI_ALPHA_BLEND for alpha-blended shaders, RCGI_LIGHT where RCGI's light() matches the shader's own
	/// lighting), RCGI_APPLY as the last line of fragment() (one is added if it has none). Unshaded engine
	/// code comes back unchanged. Null where it can't be done: not spatial, unshaded custom shaders, shaders
	/// that write IRRADIANCE / RADIANCE themselves, a return in fragment() (it would skip RCGI_APPLY), a
	/// relative #include (the copy has no path to resolve it from).
	private static string InjectGi(string code, bool native)
	{
		if (string.IsNullOrEmpty(code))
			return null;
		string bare = StripComments(code);
		Match type = Regex.Match(bare, @"\bshader_type\s+spatial\s*;");
		if (!type.Success)
			return null;
		if (HasRenderMode(bare, "unshaded"))
			return native ? code : null;
		if (Regex.IsMatch(bare, @"\b(IRRADIANCE|RADIANCE)\b") || Regex.IsMatch(bare, "#include\\s+\"(?!res://)"))
			return null;
		int head = type.Index + type.Length;
		Match mode = Regex.Match(bare, @"\brender_mode\b[^;]*;");
		if (mode.Success && mode.Index + mode.Length > head)
			head = mode.Index + mode.Length;

		var sb = new StringBuilder(code);
		Match frag = Regex.Match(bare, @"\bvoid\s+fragment\s*\(\s*\)\s*\{");
		if (frag.Success)
		{
			int end = MatchingBrace(bare, frag.Index + frag.Length - 1);
			if (end < 0 || Regex.IsMatch(bare.Substring(frag.Index, end - frag.Index), @"\breturn\b"))
				return null;
			sb.Insert(end, "\tRCGI_APPLY;\n");
		}
		else
		{
			sb.Append("\nvoid fragment() {\n\tRCGI_APPLY;\n}\n");
		}

		bool blend = Regex.IsMatch(bare, @"\bALPHA\s*[-+*/]?=")
			&& !Regex.IsMatch(bare, @"\b(ALPHA_SCISSOR_THRESHOLD|ALPHA_HASH_SCALE)\b");
		var header = new StringBuilder("\n// RCGI: indirect light (RCGI.Materials.cs)\n");
		if (blend)
			header.Append("#define RCGI_ALPHA_BLEND\n");
		if (LightMatches(bare))
			header.Append("#define RCGI_LIGHT\n");
		header.Append($"#include \"{RCGIPaths.Core}/rcgi_gi.gdshaderinc\"\n");
		sb.Insert(head, header.ToString());
		return sb.ToString();
	}

	/// Whether RCGI's light() (Lambert diffuse, Schlick-GGX specular, contact shadows) can stand in for the
	/// shader's lighting: no light() of its own, the default diffuse / specular modes, and none of the light
	/// features a light() function replaces (rim, clearcoat, anisotropy, subsurface, backlight).
	private static bool LightMatches(string bare)
	{
		if (Regex.IsMatch(bare, @"\bvoid\s+light\s*\("))
			return false;
		foreach (string m in new[] { "diffuse_lambert_wrap", "diffuse_toon", "specular_toon", "specular_disabled", "vertex_lighting" })
			if (HasRenderMode(bare, m))
				return false;
		return !Regex.IsMatch(bare, @"\b(RIM|RIM_TINT|CLEARCOAT|CLEARCOAT_ROUGHNESS|ANISOTROPY|ANISOTROPY_FLOW|SSS_STRENGTH|SSS_TRANSMITTANCE_COLOR|BACKLIGHT)\s*=");
	}

	private static bool HasRenderMode(string bare, string mode)
	{
		foreach (Match m in Regex.Matches(bare, @"\brender_mode\b([^;]*);"))
			if (Regex.IsMatch(m.Groups[1].Value, $@"\b{mode}\b"))
				return true;
		return false;
	}

	/// The code with its comments blanked out (same length, line breaks kept), so offsets found in it are
	/// offsets in the code.
	private static string StripComments(string code)
	{
		var sb = new StringBuilder(code);
		for (int i = 0; i < sb.Length - 1; i++)
		{
			if (sb[i] == '/' && sb[i + 1] == '/')
			{
				for (; i < sb.Length && sb[i] != '\n'; i++)
					sb[i] = ' ';
			}
			else if (sb[i] == '/' && sb[i + 1] == '*')
			{
				for (; i < sb.Length && !(sb[i] == '*' && i + 1 < sb.Length && sb[i + 1] == '/'); i++)
					if (sb[i] != '\n')
						sb[i] = ' ';
				if (i + 1 < sb.Length)
				{
					sb[i] = ' ';
					sb[i + 1] = ' ';
					i++;
				}
			}
		}
		return sb.ToString();
	}

	/// Index of the '}' closing the '{' at open, or -1.
	private static int MatchingBrace(string bare, int open)
	{
		int depth = 0;
		for (int i = open; i < bare.Length; i++)
		{
			if (bare[i] == '{')
				depth++;
			else if (bare[i] == '}' && --depth == 0)
				return i;
		}
		return -1;
	}
}
