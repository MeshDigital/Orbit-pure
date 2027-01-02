using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using ReactiveUI;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Services.EditLab;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels.EditLab;

/// <summary>What the blend designer control reads and drives. Implemented by <see cref="EditLabViewModel"/>.</summary>
public interface IBlendDesignerHost
{
    BlendSettings? Blend { get; }
    /// <summary>Where the playhead is in the blend (0..1), or null when it's outside.</summary>
    double? BlendPlayhead { get; }

    event Action? ArrangementChanged;
    event Action? PlayheadChanged;

    void BeginClipGesture();
    void EndClipGesture();
    void CancelClipGesture();
    void SetBlendMove(BlendLayer layer, BlendMove move);
}

/// <summary>
/// The Blend panel: track A hands over to track B, one layer at a time. While the arrangement is
/// what the blend laid out, every change is laid out (and heard) right away; once clips were edited
/// by hand it waits for "Lay out again", so handwork is never replaced unasked.
/// </summary>
public sealed partial class EditLabViewModel : IBlendDesignerHost
{
    private BlendRecipeStore _recipeStore = null!;

    private bool _showBlend;
    public bool ShowBlend { get => _showBlend; set => this.RaiseAndSetIfChanged(ref _showBlend, value); }

    public BlendSettings? Blend => HasProject ? Editor.Project.Blend : null;
    public bool HasBlend => Blend != null;
    public bool HasNoBlend => Blend == null;

    /// <summary>Clips were changed by hand since the blend was laid out.</summary>
    public bool BlendIsStale { get; private set; }

    public ReactiveCommand<Unit, Unit> CreateBlendCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> RebuildBlendCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> SwapBlendTracksCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> SeparateBlendStemsCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> PlayBlendCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> SaveRecipeCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> DeleteRecipeCommand { get; private set; } = null!;

    private void InitializeBlend()
    {
        _recipeStore = new BlendRecipeStore(_store.RootDirectory);
        CreateBlendCommand = ReactiveCommand.Create(CreateBlend, this.WhenAnyValue(x => x.CanCreateBlend));
        RebuildBlendCommand = ReactiveCommand.Create(() => ChangeBlend(_ => { }, force: true), this.WhenAnyValue(x => x.HasBlend));
        SwapBlendTracksCommand = ReactiveCommand.Create(SwapBlendTracks, this.WhenAnyValue(x => x.CanCreateBlend));
        SeparateBlendStemsCommand = ReactiveCommand.CreateFromTask(() => Guard(SeparateBlendStemsAsync), this.WhenAnyValue(x => x.CanSeparateBlendStems));
        PlayBlendCommand = ReactiveCommand.CreateFromTask(() => Guard(PlayBlendAsync), this.WhenAnyValue(x => x.HasBlend));
        SaveRecipeCommand = ReactiveCommand.CreateFromTask(() => Guard(SaveRecipeAsync), this.WhenAnyValue(x => x.HasBlend, x => x.RecipeNameText, (b, n) => b && !string.IsNullOrWhiteSpace(n)));
        DeleteRecipeCommand = ReactiveCommand.CreateFromTask(() => Guard(DeleteRecipeAsync), this.WhenAnyValue(x => x.CanDeleteRecipe));
    }

    // ── Tracks ──────────────────────────────────────────────────────────────

    private string? _blendHashA, _blendHashB;

    /// <summary>The track that plays first.</summary>
    public EditSourceItemViewModel? BlendTrackA
    {
        get => Sources.FirstOrDefault(s => s.Hash == (Blend?.TrackA ?? _blendHashA));
        set => PickBlendTracks(value?.Hash, BlendTrackB?.Hash);
    }

    public EditSourceItemViewModel? BlendTrackB
    {
        get => Sources.FirstOrDefault(s => s.Hash == (Blend?.TrackB ?? _blendHashB));
        set => PickBlendTracks(BlendTrackA?.Hash, value?.Hash);
    }

    private void PickBlendTracks(string? a, string? b)
    {
        // A combo box writes null back while its list is being rebuilt; that isn't a choice.
        if (a == null || b == null || (a == BlendTrackA?.Hash && b == BlendTrackB?.Hash)) return;
        // Picking the other side's track swaps the two.
        if (a == b) (a, b) = a == BlendTrackA?.Hash ? (BlendTrackB!.Hash, a) : (b, BlendTrackA!.Hash);
        (_blendHashA, _blendHashB) = (a, b);
        if (HasBlend) CreateBlend(Sources.First(s => s.Hash == a), Sources.First(s => s.Hash == b), keepMoves: true);
        RaiseBlendProperties();
    }

    /// <summary>Why a blend can't be made, or empty.</summary>
    public string BlendBlocker => !HasProject ? "Open an edit first." : BlendLayout.Blocker(BlendTrackA?.Source, BlendTrackB?.Source) ?? "";
    public bool HasBlendBlocker => BlendBlocker.Length > 0;
    public bool CanCreateBlend => !HasBlendBlocker;

    private void CreateBlend()
    {
        if (BlendTrackA is { } a && BlendTrackB is { } b) CreateBlend(a, b, keepMoves: false);
    }

    private void CreateBlend(EditSourceItemViewModel a, EditSourceItemViewModel b, bool keepMoves)
    {
        if (BlendLayout.Blocker(a.Source, b.Source) is { } blocker)
        {
            Status = blocker;
            return;
        }
        var old = keepMoves ? Blend : null;
        Editor.Mutate(p =>
        {
            EditProjectEditor.ApplyBase(p, p.FindSource(a.Hash)!);
            var blend = BlendLayout.Suggest(p, p.FindSource(a.Hash)!, p.FindSource(b.Hash)!);
            if (old != null)
                (blend.Moves, blend.RecipeName, blend.KeyLock, blend.MatchLevel) = (old.Moves, old.RecipeName, old.KeyLock, old.MatchLevel);
            p.Blend = blend;
            BlendLayout.Apply(p);
        });
        SelectClip(null);
        PixelsPerBar = 600.0 / (Blend!.LengthBars + 2 * BlendLayout.ContextBars); // the whole blend in view
        SeekToBar(Editor.Project.LoopStartBar ?? 0);
        Status = NumFormat.Ui($"Blend ready: \"{a.Title}\" into \"{b.Title}\" over {Blend!.LengthBars} bars. Press Space to hear it; drag the curves to change it.");
    }

    private void SwapBlendTracks()
    {
        if (BlendTrackA is { } a && BlendTrackB is { } b) PickBlendTracks(b.Hash, a.Hash);
    }

    /// <summary>Changes the blend as one undo step and lays it out again, unless clips were edited by hand.</summary>
    private void ChangeBlend(Action<BlendSettings> change, string? coalesce = null, bool moveLoop = false, bool force = false)
    {
        if (Blend == null) return;
        bool layOut = force || !BlendIsStale;
        try
        {
            if (layOut)
            {
                // Try on a copy first, so a track that can't be laid out never leaves half an arrangement.
                var probe = EditProjectStore.Deserialize(EditProjectStore.Serialize(Editor.Project));
                change(probe.Blend!);
                BlendLayout.Apply(probe);
            }
            Editor.Mutate(p =>
            {
                change(p.Blend!);
                if (layOut) BlendLayout.Apply(p, moveLoop || force);
            }, coalesce);
            if (!layOut) Status = "You changed clips by hand, so the blend wasn't laid out again. Press \"Lay out again\" to replace them.";
        }
        catch (InvalidOperationException ex)
        {
            Status = ex.Message;
        }
    }

    // ── Where and how long ──────────────────────────────────────────────────

    public static IReadOnlyList<int> BlendLengthOptions { get; } = new[] { 1, 2, 4, 8, 16, 32, 64 };

    public IReadOnlyList<BlendPoint> BlendOutPoints { get; private set; } = Array.Empty<BlendPoint>();
    public IReadOnlyList<BlendPoint> BlendInPoints { get; private set; } = Array.Empty<BlendPoint>();

    /// <summary>The phrase the blend starts at, or null when it starts somewhere else.</summary>
    public BlendPoint? BlendOutPoint
    {
        get => BlendOutPoints.FirstOrDefault(p => Blend != null && Math.Abs(p.Bar - Blend.OutBar) < 1e-6);
        set { if (value != null && value.Bar != Blend?.OutBar) ChangeBlend(b => b.OutBar = value.Bar, moveLoop: true); }
    }

    public BlendPoint? BlendInPoint
    {
        get => BlendInPoints.FirstOrDefault(p => Blend != null && Math.Abs(p.Bar - Blend.InBar) < 1e-6);
        set { if (value != null && value.Bar != Blend?.InBar) ChangeBlend(b => b.InBar = value.Bar); }
    }

    /// <summary>1-based bar of track A at which the blend starts.</summary>
    public decimal? BlendOutBar
    {
        get => (decimal)Math.Round((Blend?.OutBar ?? 0) + 1, 4);
        set { if (value is { } v && v != BlendOutBar) ChangeBlend(b => b.OutBar = (double)v - 1, "blend-out", moveLoop: true); }
    }

    public decimal? BlendInBar
    {
        get => (decimal)Math.Round((Blend?.InBar ?? 0) + 1, 4);
        set { if (value is { } v && v != BlendInBar) ChangeBlend(b => b.InBar = (double)v - 1, "blend-in"); }
    }

    public int BlendLength
    {
        get => Blend?.LengthBars ?? 16;
        set
        {
            if (Blend is not { } blend || value <= 0 || value == blend.LengthBars) return;
            // A run-up into a drop keeps landing on that drop.
            bool landsOnDrop = BlendInPoint is { } at && at.Label.StartsWith("So ", StringComparison.Ordinal);
            double drop = blend.InBar + blend.LengthBars;
            ChangeBlend(b =>
            {
                b.LengthBars = value;
                if (landsOnDrop) b.InBar = Math.Max(0, drop - value);
            }, moveLoop: true);
        }
    }

    public decimal? BlendNudgeMs
    {
        get => (decimal)Math.Round(Blend?.NudgeMs ?? 0, 1);
        set { if (value is { } v && v != BlendNudgeMs) ChangeBlend(b => b.NudgeMs = (double)v, "blend-nudge"); }
    }

    public bool BlendKeyLock { get => Blend?.KeyLock ?? true; set { if (value != BlendKeyLock) ChangeBlend(b => b.KeyLock = value); } }
    public bool BlendMatchLevel { get => Blend?.MatchLevel ?? true; set { if (value != BlendMatchLevel) ChangeBlend(b => b.MatchLevel = value); } }

    /// <summary>What matching does to track B: "+2.3 % · -1.5 dB".</summary>
    public string BlendFacts
    {
        get
        {
            if (Blend is not { } blend || BlendTrackA?.Source is not { } a || BlendTrackB?.Source is not { } b) return "";
            var match = EditMatching.Resolve(Editor.Project, new EditClip { SourceHash = b.TrackHash, TempoMode = ClipTempoMode.Follow }, b);
            var facts = new List<string> { $"B {EditMatching.FormatStretch(match.StretchPercent)}" };
            if (match.Semitones != 0) facts.Add(EditMatching.FormatSemitones(match.Semitones));
            if (blend.MatchLevel && a.LoudnessLufs != null && b.LoudnessLufs != null)
                facts.Add(BlendLayout.LevelMatchDb(a, b).ToString("+0.0;-0.0;0.0", System.Globalization.CultureInfo.InvariantCulture) + " dB");
            if (match.SourceKey != null && Editor.Project.Key != null)
                facts.Add(EditKeyMath.IsCompatible(match.ResultKey, Editor.Project.Key) ? "keys fit" : "keys clash");
            return string.Join(" · ", facts);
        }
    }

    // ── Stems ───────────────────────────────────────────────────────────────

    private bool BlendStemsReady => new[] { BlendTrackA, BlendTrackB }.All(t => t != null && EditLabSourceService.HasAllStems(t.Source));

    public bool BlendUseStems
    {
        get => Blend?.UseStems ?? false;
        set { if (value && value != BlendUseStems) ChangeBlend(b => b.UseStems = true); }
    }

    /// <summary>The two-band form that needs no stems.</summary>
    public bool BlendUseBands
    {
        get => !BlendUseStems;
        set { if (value && value != BlendUseBands) ChangeBlend(b => b.UseStems = false); }
    }

    public bool CanSeparateBlendStems => HasBlend && CanSeparateStems && !BlendStemsReady
        && !_separations.ContainsKey(BlendTrackA?.Hash ?? "") && !_separations.ContainsKey(BlendTrackB?.Hash ?? "");

    private async Task SeparateBlendStemsAsync()
    {
        var tracks = new[] { BlendTrackA, BlendTrackB };
        // One at a time: separation uses the whole graphics card.
        foreach (var track in tracks)
        {
            if (track == null || EditLabSourceService.HasAllStems(track.Source)) continue;
            await SeparateAsync(track);
            if (!EditLabSourceService.HasAllStems(track.Source)) return; // failed or cancelled; SeparateAsync said so
        }
        await _ui(() =>
        {
            if (!BlendStemsReady || BlendTrackA?.Hash != tracks[0]?.Hash || BlendTrackB?.Hash != tracks[1]?.Hash) return;
            BlendUseStems = true;
            if (!BlendIsStale) Status = "Stems ready: vocals, drums, bass and melody now blend separately.";
        });
    }

    // ── Moves ───────────────────────────────────────────────────────────────

    public double? BlendPlayhead
    {
        get
        {
            if (Blend is not { } blend) return null;
            double at = (PlayheadBar - BlendLayout.StartBar(Editor.Project, blend)) / blend.LengthBars;
            return at is >= 0 and <= 1 ? at : null;
        }
    }

    public void SetBlendMove(BlendLayer layer, BlendMove move)
    {
        move = move.Normalized();
        if (Blend == null || Blend.Moves[layer] == move) return;
        ChangeBlend(b =>
        {
            b.Moves[layer] = move;
            b.RecipeName = null;
        }, "blend-move");
    }

    private async Task PlayBlendAsync()
    {
        if (Blend is not { } blend) return;
        double start = BlendLayout.StartBar(Editor.Project, blend);
        if (!Editor.Project.HasLoopRegion || Editor.Project.LoopStartBar > start || Editor.Project.LoopEndBar < start + blend.LengthBars)
            Editor.SetLoop(Math.Max(0, start - BlendLayout.ContextBars), start + blend.LengthBars + BlendLayout.ContextBars);
        StopPreview();
        PlayheadBar = Editor.Project.LoopStartBar!.Value;
        await TogglePlayAsync();
    }

    // ── Recipes ─────────────────────────────────────────────────────────────

    public ObservableCollection<BlendRecipe> Recipes { get; } = new(BlendRecipe.BuiltIn);

    public BlendRecipe? SelectedRecipe
    {
        get => Recipes.FirstOrDefault(r => r.Name == Blend?.RecipeName);
        set
        {
            if (value == null || value.Name == Blend?.RecipeName) return;
            ChangeBlend(b =>
            {
                b.Moves = BlendRecipe.CompleteMoves(value.Moves);
                b.RecipeName = value.Name;
            });
            RecipeNameText = BlendRecipeStore.IsBuiltIn(value.Name) ? "" : value.Name;
        }
    }

    public string RecipeDescription => SelectedRecipe switch
    {
        null => "Your own moves. Save them to use them again on other tracks.",
        { Description.Length: > 0 } r => r.Description,
        _ => "One of your own blends.",
    };

    public bool CanDeleteRecipe => SelectedRecipe is { } r && !BlendRecipeStore.IsBuiltIn(r.Name);

    private string _recipeNameText = "";
    public string RecipeNameText { get => _recipeNameText; set => this.RaiseAndSetIfChanged(ref _recipeNameText, value ?? ""); }

    private async Task RefreshRecipesAsync()
    {
        var own = await _recipeStore.LoadAsync();
        await _ui(() =>
        {
            Recipes.Clear();
            foreach (var r in BlendRecipe.BuiltIn.Concat(own)) Recipes.Add(r);
            RaiseBlendProperties();
        });
    }

    private async Task SaveRecipeAsync()
    {
        if (Blend is not { } blend) return;
        var name = RecipeNameText.Trim();
        await _recipeStore.SaveAsync(new BlendRecipe { Name = name, Moves = new(blend.Moves) });
        await _ui(() => Editor.Mutate(p => { if (p.Blend != null) p.Blend.RecipeName = name; }));
        await RefreshRecipesAsync();
        Status = $"Saved \"{name}\". It's in the list for every blend from now on.";
    }

    private async Task DeleteRecipeAsync()
    {
        if (SelectedRecipe is not { } recipe) return;
        await _recipeStore.DeleteAsync(recipe.Name);
        await _ui(() => Editor.Mutate(p => { if (p.Blend != null) p.Blend.RecipeName = null; }));
        await RefreshRecipesAsync();
        Status = $"Deleted \"{recipe.Name}\". This blend keeps its moves.";
    }

    private void RaiseBlendProperties()
    {
        if (Blend is { } blend && (BlendTrackA == null || BlendTrackB == null))
        {
            // A track of the blend was removed from the edit: the blend goes with it, its clips stay.
            (_blendHashA, _blendHashB) = (null, null);
            if (Editor.Project.FindSource(blend.TrackA) == null || Editor.Project.FindSource(blend.TrackB) == null) Editor.Project.Blend = null;
        }
        if (Blend is { } current) (_blendHashA, _blendHashB) = (current.TrackA, current.TrackB);
        else
        {
            if (Sources.All(s => s.Hash != _blendHashA)) _blendHashA = (Sources.FirstOrDefault(s => s.IsBase && s.Hash != _blendHashB) ?? Sources.FirstOrDefault(s => s.Hash != _blendHashB))?.Hash;
            if (Sources.All(s => s.Hash != _blendHashB) || _blendHashA == _blendHashB) _blendHashB = Sources.FirstOrDefault(s => s.Hash != _blendHashA)?.Hash;
        }

        BlendIsStale = HasBlend && !BlendLayout.Matches(Editor.Project);
        bool usable = HasBlend && !HasBlendBlocker;
        // Keep the same list while nothing in it changed, or the open combo box would lose its choice.
        var outPoints = usable ? BlendLayout.OutPoints(Editor.Project, BlendTrackA!.Source) : Array.Empty<BlendPoint>();
        if (!outPoints.SequenceEqual(BlendOutPoints)) BlendOutPoints = outPoints;
        var inPoints = usable ? BlendLayout.InPoints(Editor.Project, BlendTrackB!.Source, Blend!.LengthBars) : Array.Empty<BlendPoint>();
        if (!inPoints.SequenceEqual(BlendInPoints)) BlendInPoints = inPoints;

        foreach (var name in BlendProperties) this.RaisePropertyChanged(name);
    }

    private static readonly string[] BlendProperties =
    {
        nameof(Blend), nameof(HasBlend), nameof(HasNoBlend), nameof(BlendIsStale), nameof(BlendTrackA), nameof(BlendTrackB), nameof(BlendBlocker),
        nameof(HasBlendBlocker), nameof(CanCreateBlend), nameof(BlendOutPoints), nameof(BlendInPoints), nameof(BlendOutPoint), nameof(BlendInPoint),
        nameof(BlendOutBar), nameof(BlendInBar), nameof(BlendLength), nameof(BlendNudgeMs), nameof(BlendKeyLock), nameof(BlendMatchLevel),
        nameof(BlendFacts), nameof(BlendUseStems), nameof(BlendUseBands), nameof(CanSeparateBlendStems), nameof(SelectedRecipe),
        nameof(RecipeDescription), nameof(CanDeleteRecipe),
    };
}
