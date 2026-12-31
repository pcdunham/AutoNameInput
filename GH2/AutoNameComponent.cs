using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Eto.Forms;
using Grasshopper2.Components;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.UI;
using Grasshopper2.UI.InputPanel;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using GrasshopperIO;
using Rhino;

namespace AutoNameInput.GH2;

/// <summary>Which input objects may be renamed. Values are saved in files: never renumber.</summary>
public enum NamingMode { All = 0, Selected = 1, DefaultsOnly = 2 }

/// <summary>
/// Names input objects after the inputs they feed.
/// Process and the solution events run on worker threads, so they only record what is wanted;
/// everything that touches the document happens in <see cref="RunPass"/> on the UI thread.
/// </summary>
[IoId("841C0FD2-B151-45AA-83E5-54E17744275A")]
public sealed class AutoNameComponent : Component
{
    private static readonly Name ModeKey = new("AutoNameMode");
    private static readonly Name KindsKey = new("AutoNameKinds");
    private static readonly Name AssignedIdsKey = new("AutoNameAssignedIds");
    private static readonly Name AssignedNamesKey = new("AutoNameAssignedNames");

    private static readonly (NamingMode Mode, string Label)[] Modes =
    {
        (NamingMode.DefaultsOnly, "Default-name inputs"),
        (NamingMode.Selected, "Selected inputs"),
        (NamingMode.All, "All inputs"),
    };

    private NamingMode _mode = NamingMode.DefaultsOnly;
    private InputKind _kinds = InputKind.All;

    // Written by Process on a worker thread, read on the UI thread.
    private volatile bool _enabled;
    private volatile int _lastChanged;
    private int _runRequested;
    private int _passQueued;

    // Input object id -> name this component last gave it. An object stays managed only while it still
    // has that name, so manual renames are respected. Saved with the document.
    private readonly Dictionary<Guid, string> _assigned = new();
    // Input object id -> target ids seen on the last pass, used to spot newly plugged wires.
    private readonly Dictionary<Guid, HashSet<Guid>> _knownTargets = new();
    private Document? _watched;

    public AutoNameComponent() : base(new Nomen(
        "Auto Name Input",
        "Automatically name sliders, toggles, value lists and other input objects after the inputs they are connected to.",
        "Params", "Util"))
    {
        DocumentChanged += OnDocumentChanged;
    }

    public AutoNameComponent(IReader reader) : base(reader)
    {
        if (reader.HasItem(ModeKey))
        {
            var mode = (NamingMode)reader.Integer32(ModeKey);
            if (Enum.IsDefined(mode)) _mode = mode;
        }
        if (reader.HasItem(KindsKey)) _kinds = (InputKind)reader.Integer32(KindsKey) & InputKind.All;
        if (reader.HasItem(AssignedIdsKey) && reader.HasItem(AssignedNamesKey))
        {
            foreach (var (id, name) in reader.GuidArray(AssignedIdsKey).Zip(reader.StringArray(AssignedNamesKey)))
                _assigned[id] = name;
        }
        DocumentChanged += OnDocumentChanged;
    }

    public override void Store(IWriter writer)
    {
        base.Store(writer);
        writer.Integer32(ModeKey, (int)_mode);
        writer.Integer32(KindsKey, (int)_kinds);
        if (_assigned.Count == 0) return;
        var assigned = _assigned.ToArray();
        writer.GuidArray(AssignedIdsKey, assigned.Select(a => a.Key).ToArray());
        writer.StringArray(AssignedNamesKey, assigned.Select(a => a.Value).ToArray());
    }

    protected override void AddInputs(InputAdder inputs)
    {
        inputs.AddBoolean("Enable", "En", "Name inputs automatically after every solution.").Set(true);
        inputs.AddBoolean("Run Now", "Rn", "Run a single naming pass, even when Enable is off. Use a button.").Set(false);
    }

    protected override void AddOutputs(OutputAdder outputs)
    {
        outputs.AddText("Status", "St", "Current naming mode and watcher status.");
        outputs.AddInteger("Changed", "Ch", "Number of objects renamed by the latest pass that renamed anything.");
    }

    protected override void Process(IDataAccess access)
    {
        access.GetItem(0, out bool enabled);
        access.GetItem(1, out bool runNow);
        _enabled = enabled;
        // The pass itself runs once this solution has stopped.
        if (runNow) Interlocked.Exchange(ref _runRequested, 1);

        access.SetItem(0, enabled ? $"ON | {_mode} | {InputKinds.Summary(_kinds)} | watching solutions" : "OFF");
        access.SetItem(1, _lastChanged);
    }

    #region Settings

    // Public with setters because PropertyAction undoes changes by property name.
    public NamingMode Mode
    {
        get => _mode;
        set { if (_mode != value) { _mode = value; SettingsChanged(); } }
    }

    public InputKind Kinds
    {
        get => _kinds;
        set { value &= InputKind.All; if (_kinds != value) { _kinds = value; SettingsChanged(); } }
    }

    private void SettingsChanged() => Document?.Solution.DelayedExpire(this);

    private void ChangeMode(NamingMode mode)
    {
        if (_mode == mode) return;
        AddUndoRecord(new VerbNoun("Change", "auto-name mode"), new PropertyAction(this, nameof(Mode), Effects.None, false));
        Mode = mode;
    }

    private void ChangeKinds(InputKind kinds)
    {
        if (_kinds == kinds) return;
        AddUndoRecord(new VerbNoun("Change", "auto-name input types"), new PropertyAction(this, nameof(Kinds), Effects.None, false));
        Kinds = kinds;
    }

    public override void AppendToInputPanel(InputPanel panel)
    {
        base.AppendToInputPanel(panel);

        using (panel.BeginCategory("Rename"))
        {
            var modes = new RadioButtonList { Orientation = Orientation.Vertical };
            foreach (var (_, label) in Modes) modes.Items.Add(label);
            modes.SelectedIndex = Array.FindIndex(Modes, m => m.Mode == _mode);
            modes.SelectedIndexChanged += (_, _) =>
            {
                if (modes.SelectedIndex >= 0) ChangeMode(Modes[modes.SelectedIndex].Mode);
            };
            panel.Add(modes);
        }

        using (panel.BeginCategory("Input types"))
        {
            foreach (var (kind, label, _) in InputKinds.Table)
            {
                panel.AddCheck(label, (_kinds & kind) != 0,
                    on => ChangeKinds(on ? _kinds | kind : _kinds & ~kind), $"Rename {label} objects.");
            }
        }
    }

    #endregion

    #region Watching

    private void OnDocumentChanged(object? sender, ObjectDocumentEventArgs e)
    {
        if (ReferenceEquals(_watched, e.NewDocument)) return;
        if (_watched != null) _watched.Solution.SolutionStopped -= OnSolutionStopped;
        _watched = e.NewDocument;
        if (_watched != null) _watched.Solution.SolutionStopped += OnSolutionStopped;
    }

    private void OnSolutionStopped(object? sender, SolutionEventArgs e)
    {
        if (!_enabled && Volatile.Read(ref _runRequested) == 0) return;
        // Fast solutions (dragging a slider) can stop many times before the UI thread is free; one pass is enough.
        if (Interlocked.Exchange(ref _passQueued, 1) == 1) return;
        RhinoApp.InvokeOnUiThread(new System.Action(RunPass));
    }

    private void RunPass()
    {
        Interlocked.Exchange(ref _passQueued, 0);
        bool requested = Interlocked.Exchange(ref _runRequested, 0) == 1;
        var document = _watched;
        if (document == null || document.State != DocumentState.Active) return;
        if (Activity != ObjectActivity.Enabled || !(_enabled || requested)) return;

        try
        {
            int changed = Rename(document);
            if (changed == 0) return;
            _lastChanged = changed;
            document.Modify();
            // Refresh the Changed output. The pass after that solution finds nothing to rename, so this ends there.
            document.Solution.DelayedExpire(this);
        }
        catch (Exception ex)
        {
            // An exception here would surface in Rhino's message loop, far from its cause.
            RhinoApp.WriteLine($"Auto Name Input: {ex.Message}");
        }
    }

    #endregion

    #region Naming

    private int Rename(Document document)
    {
        var inputs = document.Objects.Forwards.OfType<IParameter>()
            .Select(p => (Param: p, Kind: InputKinds.KindOf(p)))
            .Where(p => p.Kind != InputKind.None)
            .ToList();

        var present = inputs.Select(i => i.Param.InstanceId).ToHashSet();
        foreach (var id in _assigned.Keys.Where(id => !present.Contains(id)).ToList()) _assigned.Remove(id);
        foreach (var id in _knownTargets.Keys.Where(id => !present.Contains(id)).ToList()) _knownTargets.Remove(id);

        int changed = 0;
        foreach (var (input, kind) in inputs)
        {
            if ((_kinds & kind) == 0) continue;
            if (_mode == NamingMode.Selected && !input.Selected) continue;
            if (_mode == NamingMode.DefaultsOnly && !IsManaged(input) && !InputKinds.HasDefaultName(input))
            {
                Release(input);
                continue;
            }

            var name = PickName(document, input);
            if (name == null) continue;
            if (input.UserName != name || input.Nomen.Name != name)
            {
                // The canvas draws UserName normally but Nomen.Name when "Show Full Names" is on, so set both.
                input.UserName = name;
                input.ModifyNameAndInfo(name, null);
                input.OnLayoutChanged();
                changed++;
            }
            _assigned[input.InstanceId] = name;
        }
        return changed;
    }

    // The user renamed this object by hand: stop managing it and give it back its type name ("Slider").
    private void Release(IParameter input)
    {
        if (!_assigned.Remove(input.InstanceId, out var name) || input.Nomen.Name != name) return;
        input.ModifyNameAndInfo(InputKinds.TypeName(input), null);
        input.OnLayoutChanged();
    }

    private bool IsManaged(IParameter input) =>
        _assigned.TryGetValue(input.InstanceId, out var name)
        && string.Equals(name, input.UserName, StringComparison.Ordinal);

    // A newly connected target wins, so plugging an object in somewhere else renames it even if the old wire
    // is still attached. Otherwise keep the current name if it still matches a target, else use the first one.
    private string? PickName(Document document, IParameter input)
    {
        var targets = new List<(Guid Id, string Name)>();
        CollectTargets(document, input, targets, new HashSet<Guid> { input.InstanceId });

        _knownTargets.TryGetValue(input.InstanceId, out var known);
        _knownTargets[input.InstanceId] = targets.Select(t => t.Id).ToHashSet();
        if (targets.Count == 0) return null;

        if (known != null)
        {
            for (int i = targets.Count - 1; i >= 0; i--)
                if (!known.Contains(targets[i].Id)) return targets[i].Name;
        }
        return targets.Any(t => t.Name == input.UserName) ? input.UserName : targets[0].Name;
    }

    // Relays only route wires, so look through them to the real target.
    private static void CollectTargets(Document document, IParameter source, List<(Guid, string)> targets, HashSet<Guid> visited)
    {
        foreach (var id in source.Outputs.Forwards)
        {
            if (!visited.Add(id) || document.Objects.FindParameter(id) is not { } target) continue;
            if (target is Relay) CollectTargets(document, target, targets, visited);
            else if (TargetName(target) is { } name) targets.Add((id, name));
        }
    }

    private static string? TargetName(IParameter target)
    {
        var name = target.Nomen.Name?.Trim();
        if (string.IsNullOrEmpty(name)) name = target.UserName?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    #endregion
}
