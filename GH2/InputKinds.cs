using System;
using System.Collections.Generic;
using System.Linq;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;

namespace AutoNameInput.GH2;

/// <summary>Input object types that can be renamed. Values are saved in files: append only, never renumber.</summary>
[Flags]
public enum InputKind
{
    None = 0,
    NumberSlider = 1 << 0,
    Toggle = 1 << 1,
    Button = 1 << 2,
    Panel = 1 << 3,
    ValueList = 1 << 4,
    TextInput = 1 << 5,
    Numberline = 1 << 6,
    Protractor = 1 << 7,
    ColourSwatch = 1 << 8,
    GradientEditor = 1 << 9,
    DatePicker = 1 << 10,
    PresetPicker = 1 << 11,
    ConstantPicker = 1 << 12,
    ComplexPicker = 1 << 13,
    Value = 1 << 14,
    All = (1 << 15) - 1,
}

internal static class InputKinds
{
    /// <summary>Panel order and labels for the per-type checkboxes.</summary>
    public static readonly (InputKind Kind, string Label, Type Type)[] Table =
    {
        (InputKind.NumberSlider, "Slider", typeof(NumberSliderObject)),
        (InputKind.Toggle, "Toggle", typeof(ToggleObject)),
        (InputKind.Button, "Button", typeof(ButtonObject)),
        (InputKind.TextInput, "Text Input", typeof(TextInputObject)),
        (InputKind.ValueList, "Value List", typeof(ValueListObject)),
        (InputKind.Panel, "Panel", typeof(DataPanelObject)),
        (InputKind.Numberline, "Numberline", typeof(NumberPickerObject)),
        (InputKind.Protractor, "Protractor", typeof(ProtractorObject)),
        (InputKind.ColourSwatch, "Colour Swatch", typeof(ColourSwatchObject)),
        (InputKind.GradientEditor, "Gradient Editor", typeof(GradientEditorObject)),
        (InputKind.DatePicker, "Date Picker", typeof(TemporalPickerObject)),
        (InputKind.PresetPicker, "Preset Picker", typeof(PresetPickerObject)),
        (InputKind.ConstantPicker, "Constant Picker", typeof(ConstantPickerObject)),
        (InputKind.ComplexPicker, "Complex Picker", typeof(ComplexPickerObject)),
        (InputKind.Value, "Value", typeof(ValueObject)),
    };

    private static readonly Dictionary<Type, InputKind> ByType = Table.ToDictionary(t => t.Type, t => t.Kind);
    private static readonly Dictionary<Type, (string User, string Type)> Defaults = new();

    public static InputKind KindOf(IParameter param)
    {
        if (!ByType.TryGetValue(param.GetType(), out var kind)) return InputKind.None;
        // A panel with something plugged into it is a viewer, not an input.
        if (kind == InputKind.Panel && param.Inputs.Count > 0) return InputKind.None;
        return kind;
    }

    /// <summary>True if the object still has the name it was given when placed ("num", "list", ...), or none.</summary>
    public static bool HasDefaultName(IParameter param)
    {
        var name = param.UserName?.Trim();
        if (string.IsNullOrEmpty(name)) return true;
        var (user, type) = DefaultsFor(param.GetType());
        return name.Equals(user, StringComparison.OrdinalIgnoreCase) || name.Equals(type, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The name of this type of object ("Slider"), whatever this one has been renamed to.</summary>
    public static string TypeName(IParameter param) => DefaultsFor(param.GetType()).Type;

    // Ask Grasshopper for the defaults rather than hard-coding them. UI thread only.
    private static (string User, string Type) DefaultsFor(Type type)
    {
        if (!Defaults.TryGetValue(type, out var names))
        {
            var fresh = (IDocumentObject)Activator.CreateInstance(type)!;
            names = (fresh.UserName?.Trim() ?? "", fresh.Nomen.Name.Trim());
            Defaults[type] = names;
        }
        return names;
    }

    public static string Summary(InputKind kinds) => kinds switch
    {
        InputKind.All => "all types",
        InputKind.None => "no types",
        _ => string.Join(", ", Table.Where(t => (kinds & t.Kind) != 0).Select(t => t.Label)),
    };
}
