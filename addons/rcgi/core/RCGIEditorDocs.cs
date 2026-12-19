#if TOOLS
using Godot;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

/// Inspector tooltips from the scripts' own /// comments (Redot doesn't read C# doc comments). Each script
/// with exported settings defines
///     public string _get_property_warning(StringName property) => RCGIEditorDocs.Describe(this, property);
/// and the inspector puts the result at the top of that property's tooltip. Its warning formatting is
/// closed off, so the text reads as a normal description.
///
/// A non-empty result also tints the property's label with the warning colour, and the inspector asks for
/// it on every refresh, not just for tooltips. So the text is only returned while the mouse is over that
/// property, which is when a tooltip can open. A label may stay tinted while hovered.
///
/// Parsing: the /// lines right above an [Export] member describe it; an [Export] member with no comment of
/// its own, directly below another exported member, shares that one's (e.g. NormalBias / ViewBias).
public static class RCGIEditorDocs
{
	private static readonly Dictionary<string, (ulong Modified, Dictionary<string, string> Docs)> _cache = [];

	public static string Describe(GodotObject obj, StringName property) => Describe(obj, property, null);

	/// The same, and for properties the script doesn't declare (inherited from an engine class), the text in `notes`
	/// (keyed by the property's inspector name, snake_case). It goes above the engine's own description.
	public static string Describe(GodotObject obj, StringName property, IReadOnlyDictionary<string, string> notes)
	{
		if (!Engine.IsEditorHint() || obj == null)
			return "";
		string name = property;
		if (!IsHovered(name))
			return "";
		string text = null;
		if (notes != null && notes.TryGetValue(name, out string note))
			text = Escape(note);
		else if (obj.GetScript().AsGodotObject() is Script script && !string.IsNullOrEmpty(script.ResourcePath))
			Load(script.ResourcePath)?.TryGetValue(name, out text);
		if (string.IsNullOrEmpty(text))
			return "";
		// The inspector shows it as "[b][color=warning]" + text + "[/color][/b]": close those first and
		// leave an empty pair for its closing tags.
		return "[/color][/b]" + text + "[b][color=#00000000]";
	}

	private static string Escape(string text) => text.Replace("[", "[lb]");

	private static bool IsHovered(string property)
	{
		Control c = EditorInterface.Singleton.GetBaseControl()?.GetViewport()?.GuiGetHoveredControl();
		while (c != null && c is not EditorProperty)
			c = c.GetParent() as Control;
		return c is EditorProperty ep && ep.GetEditedProperty() == property;
	}

	private static Dictionary<string, string> Load(string path)
	{
		ulong modified = FileAccess.GetModifiedTime(path);
		if (_cache.TryGetValue(path, out var cached) && cached.Modified == modified)
			return cached.Docs;
		string source = FileAccess.GetFileAsString(path);
		if (string.IsNullOrEmpty(source))
			return null;
		Dictionary<string, string> docs = Parse(source);
		_cache[path] = (modified, docs);
		return docs;
	}

	private static readonly Regex ExportAttr = new(@"\[Export(\(|\])");
	private static readonly Regex XmlTag = new(@"<[^>]+>");

	private static Dictionary<string, string> Parse(string source)
	{
		var docs = new Dictionary<string, string>();
		var pending = new List<string>();
		string last = null; // previous line was this exported member (shares its comment)
		bool awaitDecl = false; // [Export] on its own line: the declaration follows
		foreach (string raw in source.Split('\n'))
		{
			string t = raw.Trim();
			if (t.StartsWith("///"))
			{
				pending.Add(t.Substring(3).Trim());
				last = null;
				continue;
			}
			if (t.StartsWith("//"))
				continue;
			Match m = ExportAttr.Match(t);
			if (t.StartsWith("[Export") && !m.Success)
				continue; // [ExportGroup] / [ExportSubgroup] / [ExportCategory]
			string decl = null;
			if (m.Success)
			{
				int close = t.IndexOf(']', m.Index);
				string rest = close >= 0 ? t.Substring(close + 1).Trim() : "";
				while (rest.StartsWith("[") && rest.IndexOf(']') > 0)
					rest = rest.Substring(rest.IndexOf(']') + 1).Trim();
				if (rest.Length == 0)
				{
					awaitDecl = true;
					continue;
				}
				decl = rest;
			}
			else if (awaitDecl && t.Length > 0)
			{
				decl = t;
			}
			if (decl != null)
			{
				awaitDecl = false;
				string head = Regex.Split(decl, @"=>|[={;]")[0].Trim();
				string[] words = head.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
				if (words.Length > 0)
				{
					string name = words[^1];
					string text = pending.Count > 0 ? Format(pending) : last != null && docs.TryGetValue(last, out string prev) ? prev : "";
					docs[name] = text;
					last = name;
				}
				pending.Clear();
				continue;
			}
			pending.Clear();
			last = null;
		}
		return docs;
	}

	/// Comment lines -> one paragraph per blank comment line, BBCode-safe.
	private static string Format(List<string> lines)
	{
		var sb = new StringBuilder();
		foreach (string line in lines)
		{
			string l = XmlTag.Replace(line, "").Replace("[", "[lb]");
			if (l.Length == 0)
			{
				sb.Append('\n');
				continue;
			}
			if (sb.Length > 0 && sb[^1] != '\n')
				sb.Append(l.StartsWith("- ") ? '\n' : ' ');
			sb.Append(l);
		}
		return sb.ToString().Trim();
	}
}
#endif
