using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;

namespace SLSKDONET.ViewModels.Library;

public class SmartCrateEditorViewModel : ReactiveObject
{
    private readonly SmartCrateService _smartCrateService;
    private readonly ILogger<SmartCrateEditorViewModel> _logger;
    private readonly SmartCrateDefinitionEntity? _existingEntity;
    /// <summary>What the crate already asks for, including rules this editor has no field for (instrumental only).</summary>
    private readonly SmartCrateRules _rules = new();
    private readonly string? _loadedGenre;

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set => this.RaiseAndSetIfChanged(ref _name, value);
    }

    // Rules
    private string? _mood;
    public string? Mood
    {
        get => _mood;
        set => this.RaiseAndSetIfChanged(ref _mood, value);
    }
    
    private string? _subGenre;
    public string? SubGenre
    {
        get => _subGenre;
        set => this.RaiseAndSetIfChanged(ref _subGenre, value);
    }

    private double? _minBpm;
    public double? MinBpm
    {
        get => _minBpm;
        set => this.RaiseAndSetIfChanged(ref _minBpm, value);
    }

    private double? _maxBpm;
    public double? MaxBpm
    {
        get => _maxBpm;
        set => this.RaiseAndSetIfChanged(ref _maxBpm, value);
    }

    private int? _minEnergy;
    /// <summary>1–10, as energy is shown everywhere else; stored as 0–1.</summary>
    public int? MinEnergy
    {
        get => _minEnergy;
        set => this.RaiseAndSetIfChanged(ref _minEnergy, value);
    }

    private int? _maxEnergy;
    public int? MaxEnergy
    {
        get => _maxEnergy;
        set => this.RaiseAndSetIfChanged(ref _maxEnergy, value);
    }

    private string? _errorMessage;
    /// <summary>Shown in the editor when saving fails, so the dialog stays open instead of closing as if cancelled.</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        set => this.RaiseAndSetIfChanged(ref _errorMessage, value);
    }

    public ObservableCollection<string> AvailableVibes { get; } = new()
    {
         "Aggressive", "Chaotic", "Energetic", "Happy", 
         "Party", "Relaxed", "Sad", "Dark"
    };

    public ReactiveCommand<Unit, SmartCrateDefinitionEntity?> SaveCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }

    public SmartCrateEditorViewModel(
        SmartCrateService smartCrateService,
        ILogger<SmartCrateEditorViewModel> logger,
        SmartCrateDefinitionEntity? existing = null)
    {
        _smartCrateService = smartCrateService;
        _logger = logger;
        _existingEntity = existing;

        if (existing != null)
        {
            Name = existing.Name;
            try
            {
                var rules = JsonSerializer.Deserialize<SmartCrateRules>(existing.RulesJson);
                if (rules != null)
                {
                    _rules = rules;
                    Mood = rules.Mood;
                    // A crate made from the genre list stores the genre itself; show its name.
                    SubGenre = _loadedGenre = rules.GetGenreKey()?.DisplayName ?? rules.SubGenre;
                    MinBpm = rules.MinBpm;
                    MaxBpm = rules.MaxBpm;
                    MinEnergy = Utils.EnergyScale.Lowest(rules.MinEnergy);
                    MaxEnergy = Utils.EnergyScale.Highest(rules.MaxEnergy);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to parse existing crate rules");
            }
        }

        SaveCommand = ReactiveCommand.CreateFromTask(SaveAsync, 
            this.WhenAnyValue(x => x.Name, name => !string.IsNullOrWhiteSpace(name)));
            
        CancelCommand = ReactiveCommand.Create(() => { });
    }

    private async Task<SmartCrateDefinitionEntity?> SaveAsync()
    {
        ErrorMessage = null;
        try
        {
            var rules = _rules;
            rules.Mood = string.IsNullOrWhiteSpace(Mood) ? null : Mood;
            if (SubGenre != _loadedGenre)
            {
                rules.SetGenreKey(null);
                rules.SubGenre = string.IsNullOrWhiteSpace(SubGenre) ? null : SubGenre;
            }
            rules.MinBpm = MinBpm;
            rules.MaxBpm = MaxBpm;
            rules.MinEnergy = MinEnergy / 10.0;
            rules.MaxEnergy = MaxEnergy / 10.0;

            if (_existingEntity != null)
            {
                // Update local model
                _existingEntity.Name = Name;
                _existingEntity.RulesJson = JsonSerializer.Serialize(rules);
                _existingEntity.UpdatedAt = DateTime.UtcNow;
                
                // Persist
                await _smartCrateService.UpdateCrateAsync(_existingEntity, rules);
                return _existingEntity;
            }
            else
            {
                // Create
                return await _smartCrateService.CreateCrateAsync(Name, rules);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save smart crate");
            ErrorMessage = $"Could not save the crate: {ex.Message}";
            return null;
        }
    }
}
