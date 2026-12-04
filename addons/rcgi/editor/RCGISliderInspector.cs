#if TOOLS
using Godot;
using System;
using System.Globalization;

/// Whole-number settings of RCGI / RCGIVolume (range hint with step 1) as sliders: Godot's inspector shows
/// those as a number with up/down arrows, without a slider bar. A slider plus a number box for exact values;
/// range, "or greater" / "or less" and the unit suffix come from the setting's hint.
[Tool]
public partial class RCGISliderInspector : EditorInspectorPlugin
{
	public override bool _CanHandle(GodotObject obj) => obj is RCGI || obj is RCGIVolume;

	public override bool _ParseProperty(GodotObject obj, Variant.Type type, string name, PropertyHint hint, string hintString,
		PropertyUsageFlags usage, bool wide)
	{
		if ((type != Variant.Type.Int && type != Variant.Type.Float) || hint != PropertyHint.Range)
			return false;
		string[] parts = hintString.Split(',');
		if (parts.Length < 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double min)
			|| !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double max))
			return false;
		bool isInt = type == Variant.Type.Int;
		// Without a step ints step by 1 (arrows), floats by the editor's default float step (already a slider).
		double step = isInt ? 1 : 0;
		bool orGreater = false, orLess = false;
		string suffix = "";
		for (int i = 2; i < parts.Length; i++)
		{
			string p = parts[i].Trim();
			if (i == 2 && double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
				step = s;
			else if (p == "or_greater")
				orGreater = true;
			else if (p == "or_less")
				orLess = true;
			else if (p.StartsWith("suffix:"))
				suffix = p.Substring(7);
		}
		if (step != 1)
			return false; // Godot's own slider
		var editor = new RCGISliderProperty();
		editor.Setup(min, max, isInt, orGreater, orLess, suffix);
		AddPropertyEditor(name, editor);
		return true;
	}
}

/// A slider + number box for one whole-number setting (RCGISliderInspector).
[Tool]
public partial class RCGISliderProperty : EditorProperty
{
	private HSlider _slider;
	private SpinBox _spin;
	private bool _isInt, _updating;

	public void Setup(double min, double max, bool isInt, bool orGreater, bool orLess, string suffix)
	{
		_isInt = isInt;
		float scale = EditorInterface.Singleton.GetEditorScale();
		var box = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_slider = new HSlider
		{
			MinValue = min,
			MaxValue = max,
			Step = 1,
			AllowGreater = orGreater,
			AllowLesser = orLess,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
			Scrollable = false, // the mouse wheel scrolls the inspector, never changes a setting
		};
		int count = (int)Math.Round(max - min);
		if (count > 0 && count <= 16) // a tick per value on short ranges
		{
			_slider.TickCount = count + 1;
			_slider.TicksOnBorders = true;
		}
		_spin = new SpinBox
		{
			MinValue = min,
			MaxValue = max,
			Step = 1,
			AllowGreater = orGreater,
			AllowLesser = orLess,
			Suffix = suffix,
			SelectAllOnFocus = true,
			CustomMinimumSize = new Vector2(76 * scale, 0),
		};
		box.AddChild(_slider);
		box.AddChild(_spin);
		AddChild(box);
		AddFocusable(_slider);
		AddFocusable(_spin.GetLineEdit());
		// By method name (not a C# delegate), as RCGIPlugin: survives the editor's C# reloads.
		_slider.Connect(Godot.Range.SignalName.ValueChanged, new Callable(this, MethodName.OnValueChanged));
		_spin.Connect(Godot.Range.SignalName.ValueChanged, new Callable(this, MethodName.OnValueChanged));
	}

	private void OnValueChanged(double value)
	{
		if (_updating)
			return;
		EmitChanged(GetEditedProperty(), _isInt ? Variant.From((long)Math.Round(value)) : Variant.From(value));
	}

	public override void _UpdateProperty()
	{
		if (_slider == null)
			return;
		double value = GetEditedObject().Get(GetEditedProperty()).AsDouble();
		_updating = true;
		_slider.SetValueNoSignal(value);
		_spin.SetValueNoSignal(value);
		_updating = false;
	}
}
#endif
