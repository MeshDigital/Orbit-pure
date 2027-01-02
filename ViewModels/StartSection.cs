using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows.Input;

namespace SLSKDONET.ViewModels;

/// <summary>One real thing to begin with on an otherwise empty page: a drive, a playlist, a missing track.</summary>
public sealed record StartOption(string Title, string Detail, ICommand Command)
{
    public ICommand Command { get; } = Command;
}

/// <summary>The short list of <see cref="StartOption"/>s an empty page offers. Hidden while it has none.</summary>
public sealed class StartSection : ReactiveUI.ReactiveObject
{
    /// <summary>More than this is a list to manage, not a start.</summary>
    public const int MaxOptions = 6;

    public ObservableCollection<StartOption> Options { get; } = new();
    public bool HasOptions => Options.Count > 0;

    public void Show(IEnumerable<StartOption> options)
    {
        Options.Clear();
        foreach (var option in options)
        {
            if (Options.Count == MaxOptions) break;
            Options.Add(option);
        }
        ReactiveUI.IReactiveObjectExtensions.RaisePropertyChanged(this, nameof(HasOptions));
    }
}
