using System;
using System.Collections.ObjectModel;
using System.Linq;
using ReactiveUI;
using SLSKDONET.Services.Transitions;

namespace SLSKDONET.ViewModels;

/// <summary>
/// One entry in the unified Technique dropdown (Epic #517 / #531): Auto, the transitions timed from
/// the tracks' cues (Drop Handover, Drop Sync, Rolling, Relaxed, 1-Bar Drop Swap), the fixed-length
/// techniques (Cut, Crossfade, Echo-out, Filter sweep, EQ swap, Loop, Custom), plus any legacy user
/// templates from <c>TransitionTemplates</c> under a divider when non-empty.
/// </summary>
public sealed record TechniqueOption(
    string Key,
    string Label,
    bool IsEnabled = true,
    bool IsDivider = false,
    UserTransitionPreset? UserPreset = null)
{
    public override string ToString() => Label;
}

public partial class MixTransitionViewModel
{
    private bool _syncingTechnique;
    private TechniqueOption? _selectedTechniqueOption;

    /// <summary>The transitions TransitionPlanner times from both tracks' cues, in the order the
    /// dropdown lists them. Playback picks one of these when the pair is left on Auto.</summary>
    internal static readonly string[] CuePlannedTechniques = { "Drop Handover", "Drop Sync", "Rolling", "Relaxed", "1-Bar Drop Swap" };

    /// <summary>True when <see cref="SelectedPreset"/> holds the transition Auto picked, not one the
    /// user chose: the dropdown then stays on Auto and names the pick ("Auto · Relaxed").</summary>
    private bool _autoPickedPreset;

    /// <summary>
    /// Unified Technique dropdown items (Epic #517 / #531). Replaces the preset chip catalogue.
    /// </summary>
    public ObservableCollection<TechniqueOption> TechniqueOptions { get; } = new();

    public TechniqueOption? SelectedTechniqueOption
    {
        get => _selectedTechniqueOption;
        set
        {
            if (value is null || value.IsDivider || !value.IsEnabled) return;
            if (ReferenceEquals(_selectedTechniqueOption, value)) return;

            this.RaiseAndSetIfChanged(ref _selectedTechniqueOption, value);
            if (_syncingTechnique) return;

            _syncingTechnique = true;
            try
            {
                if (value.UserPreset is not null)
                {
                    SelectedUserPreset = value.UserPreset;
                }
                else
                {
                    ApplyBuiltInTechnique(value.Key);
                }
            }
            finally
            {
                _syncingTechnique = false;
            }
            // Picking Auto re-plans while syncing is suppressed: show what it picked now.
            RefreshAutoTechniqueOption();
        }
    }

    private void InitTechniqueDropdown()
    {
        RebuildTechniqueOptions();
        UserPresets.CollectionChanged += (_, _) => RebuildTechniqueOptions();
        PropertyChanged += (_, e) =>
        {
            if (_syncingTechnique) return;
            if (e.PropertyName is nameof(SelectedPreset) or nameof(SelectedUserPreset) or nameof(CustomLoopEnabled))
            {
                RefreshAutoTechniqueOption();
            }
        };
    }

    /// <summary>Renames the Auto entry after a (re)plan and re-selects the entry matching the state.</summary>
    private void RefreshAutoTechniqueOption()
    {
        string label = BuildAutoTechniqueLabel();
        int index = TechniqueOptions.ToList().FindIndex(o => o.Key == "Auto");
        if (index >= 0 && TechniqueOptions[index].Label != label)
        {
            _syncingTechnique = true;
            try { TechniqueOptions[index] = new TechniqueOption("Auto", label); }
            finally { _syncingTechnique = false; }
        }
        SyncSelectedTechniqueFromState();
    }

    internal void RebuildTechniqueOptions()
    {
        string autoLabel = BuildAutoTechniqueLabel();
        var items = new System.Collections.Generic.List<TechniqueOption>
        {
            new("Auto", autoLabel),
            new("DividerCues", "─── Timed from cues ───", IsEnabled: false, IsDivider: true),
        };
        foreach (var name in CuePlannedTechniques)
            items.Add(new(name, name));
        items.AddRange(new TechniqueOption[]
        {
            new("DividerFixed", "─── Fixed length ───", IsEnabled: false, IsDivider: true),
            new("Cut", "Cut"),
            new("Crossfade", "Crossfade"),
            new("EchoOut", "Echo-out"),
            new("FilterSweep", "Filter sweep"),
            new("EqSwap", "EQ swap"),
            new("Loop", "Loop"),
            // The echo / filter / EQ-swap settings were only reachable through Loop or a saved
            // template, and a saved Custom transition showed as "Auto" (2026-11-28 test-drive).
            new("Custom", "Custom…"),
        });

        if (UserPresets.Count > 0)
        {
            items.Add(new("Divider", "─── Saved templates ───", IsEnabled: false, IsDivider: true));
            foreach (var preset in UserPresets)
            {
                items.Add(new($"Template:{preset.Id}", preset.Name, IsEnabled: true, IsDivider: false, UserPreset: preset));
            }
        }

        _syncingTechnique = true;
        try
        {
            TechniqueOptions.Clear();
            foreach (var item in items)
            {
                TechniqueOptions.Add(item);
            }
            SyncSelectedTechniqueFromState();
        }
        finally
        {
            _syncingTechnique = false;
        }
    }

    internal string BuildAutoTechniqueLabel() =>
        _autoPickedPreset && SelectedPreset != "Auto" ? $"Auto · {PresetDisplayName(SelectedPreset)}" : "Auto";

    private void ApplyBuiltInTechnique(string key)
    {
        switch (key)
        {
            case "Auto":
                CustomLoopEnabled = false;
                SelectedPreset = "Auto";
                break;
            case "Cut":
                CustomLoopEnabled = false;
                SelectedPreset = "Cut";
                break;
            case "Crossfade":
                CustomLoopEnabled = false;
                SelectedPreset = "Fade";
                break;
            case "EchoOut":
                CustomLoopEnabled = false;
                SelectedPreset = "EchoOut";
                break;
            case "FilterSweep":
                CustomLoopEnabled = false;
                SelectedPreset = "Rise";
                break;
            case "EqSwap":
                CustomLoopEnabled = false;
                SelectedPreset = "Blend";
                break;
            case "Loop":
                SelectedPreset = "Custom";
                CustomLoopEnabled = true;
                break;
            case "Custom":
                CustomLoopEnabled = false;
                SelectedPreset = "Custom";
                break;
            case var cuePlanned when Array.IndexOf(CuePlannedTechniques, cuePlanned) >= 0:
                CustomLoopEnabled = false;
                SelectedPreset = cuePlanned;
                break;
        }
    }

    private void SyncSelectedTechniqueFromState()
    {
        TechniqueOption? match = null;
        if (SelectedUserPreset is { } up)
        {
            match = TechniqueOptions.FirstOrDefault(o => o.UserPreset?.Id == up.Id);
        }

        if (match is null)
        {
            string key = _autoPickedPreset ? "Auto" : MapPresetToTechniqueKey(SelectedPreset, CustomLoopEnabled == true);
            match = TechniqueOptions.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.Ordinal))
                    ?? TechniqueOptions.FirstOrDefault();
        }

        _syncingTechnique = true;
        try
        {
            this.RaiseAndSetIfChanged(ref _selectedTechniqueOption, match, nameof(SelectedTechniqueOption));
        }
        finally
        {
            _syncingTechnique = false;
        }
    }

    internal static string MapPresetToTechniqueKey(string? presetName, bool loopEnabled)
    {
        if (loopEnabled) return "Loop";
        return presetName switch
        {
            "Cut" => "Cut",
            "Fade" or "Crossfade" => "Crossfade",
            "EchoOut" or "Melt" => "EchoOut",
            "Rise" or "FilterSweep" => "FilterSweep",
            "Blend" or "EqSwap" => "EqSwap",
            "Loop" or "DoubleDrop" => "Loop",
            "Custom" => "Custom",
            _ when Array.IndexOf(CuePlannedTechniques, presetName) >= 0 => presetName!,
            _ => "Auto",
        };
    }
}
