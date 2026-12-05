using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows.Input;
using ReactiveUI;
using SLSKDONET.Services.Export;
using SLSKDONET.Services.Intake;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Intake;

/// <summary>A folder with music in it, on the drive being taken in (#691).</summary>
public sealed class IntakeFolderNode : ReactiveObject
{
    private bool? _isChecked;
    private bool _isExpanded;

    internal IntakeFolderNode(string name, string path, IntakeFolderNode? parent, Action<IntakeFolderNode> toggle)
    {
        Name = name;
        Path = path;
        Parent = parent;
        Depth = parent == null ? 0 : parent.Depth + 1;
        ToggleCommand = new RelayCommand(() => toggle(this));
    }

    public string Name { get; }
    /// <summary>Relative to the drive, with '/'; empty for the drive itself.</summary>
    public string Path { get; }
    public int Depth { get; }
    public double IndentWidth => Depth * 16;
    public ICommand ToggleCommand { get; }
    internal IntakeFolderNode? Parent { get; }
    internal List<IntakeFolderNode> Children { get; } = new();
    internal Action? TicksChanged { get; set; }

    /// <summary>Tracks directly in this folder, and whether they are to be checked.</summary>
    internal int OwnCount { get; set; }
    internal long OwnBytes { get; set; }
    internal bool OwnIncluded { get; set; } = true;

    internal int Count { get; set; }
    internal long Bytes { get; set; }
    public bool HasChildren => Children.Count > 0;
    public string CountText => CountFormat.N(Count);
    public string SizeText => UsbExportPlanner.FormatBytes(Bytes);

    public bool IsExpanded { get => _isExpanded; internal set => this.RaiseAndSetIfChanged(ref _isExpanded, value); }

    /// <summary>Null when only part of the folder is ticked. Setting it ticks or unticks everything inside.</summary>
    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (value is not { } ticked || _isChecked == value) return;
            SetAll(ticked);
            for (var p = Parent; p != null; p = p.Parent) p.UpdateFromContents();
            TicksChanged?.Invoke();
        }
    }

    private void SetAll(bool ticked)
    {
        OwnIncluded = ticked;
        foreach (var child in Children) child.SetAll(ticked);
        UpdateFromContents();
    }

    internal void UpdateFromContents()
    {
        var parts = Children.Select(c => c._isChecked).ToList();
        if (OwnCount > 0) parts.Add(OwnIncluded);
        bool? state = parts.All(p => p == true) ? true : parts.All(p => p == false) ? false : null;
        this.RaiseAndSetIfChanged(ref _isChecked, state, nameof(IsChecked));
    }
}

/// <summary>The folders found on a drive, ticked or not, before anything on it is checked (#691).</summary>
public sealed class IntakeFolderChoice : ReactiveObject
{
    private readonly IntakeFolderNode _root;
    private readonly List<IntakeFolderNode> _all = new();

    public IntakeFolderChoice(IntakeListing listing, IReadOnlyCollection<string> excluded)
    {
        Listing = listing;
        _root = Add(listing.Label, string.Empty, null);
        var byPath = new Dictionary<string, IntakeFolderNode>(StringComparer.Ordinal) { [string.Empty] = _root };
        foreach (var (path, size) in listing.Files)
        {
            var node = _root;
            foreach (var part in IntakeScanService.RelativeFolder(listing.Root, path).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var key = node.Path.Length == 0 ? part : node.Path + "/" + part;
                if (!byPath.TryGetValue(key, out var child))
                    node.Children.Add(byPath[key] = child = Add(part, key, node));
                node = child;
            }
            node.OwnCount++;
            node.OwnBytes += size;
        }

        // Deepest first, so every folder adds up and gets its tick from what's inside it.
        foreach (var node in _all.OrderByDescending(n => n.Depth))
        {
            node.Children.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            node.Count = node.OwnCount + node.Children.Sum(c => c.Count);
            node.Bytes = node.OwnBytes + node.Children.Sum(c => c.Bytes);
            node.OwnIncluded = !IntakeScanService.IsExcluded(node.Path, excluded);
            node.UpdateFromContents();
            node.TicksChanged = OnChanged;
        }
        Rows.Add(_root);
        Toggle(_root);
    }

    public IntakeListing Listing { get; }

    /// <summary>The folders on screen: a folder's subfolders follow it while it is open.</summary>
    public ObservableCollection<IntakeFolderNode> Rows { get; } = new();

    /// <summary>False when all music is in one folder, so there is nothing to choose.</summary>
    public bool HasChoice => _all.Count(n => n.OwnCount > 0) > 1;

    public int SelectedCount => _all.Where(n => n.OwnIncluded).Sum(n => n.OwnCount);
    public bool CanStart => SelectedCount > 0;
    public string StartText => CanStart
        ? $"Check {CountFormat.N(SelectedCount)} tracks ({UsbExportPlanner.FormatBytes(_all.Where(n => n.OwnIncluded).Sum(n => n.OwnBytes))})"
        : "Tick a folder to check";

    /// <summary>
    /// What to leave out. "a/b/" is a folder with everything in it, including folders added to it later; "a/b" is only
    /// the tracks directly in it.
    /// </summary>
    public IReadOnlyCollection<string> Excluded()
    {
        var result = new List<string>();
        void Visit(IntakeFolderNode node)
        {
            if (node.IsChecked == false) { result.Add(node.Path + "/"); return; }
            if (node.OwnCount > 0 && !node.OwnIncluded) result.Add(node.Path);
            foreach (var child in node.Children) Visit(child);
        }
        Visit(_root);
        return result;
    }

    private IntakeFolderNode Add(string name, string path, IntakeFolderNode? parent)
    {
        var node = new IntakeFolderNode(name, path, parent, Toggle);
        _all.Add(node);
        return node;
    }

    private void Toggle(IntakeFolderNode node)
    {
        int at = Rows.IndexOf(node) + 1;
        if (at == 0 || !node.HasChildren) return;
        node.IsExpanded = !node.IsExpanded;
        if (node.IsExpanded)
            foreach (var child in node.Children) Rows.Insert(at++, child);
        else
            while (at < Rows.Count && Rows[at].Depth > node.Depth)
            {
                Rows[at].IsExpanded = false;
                Rows.RemoveAt(at);
            }
    }

    private void OnChanged()
    {
        this.RaisePropertyChanged(nameof(SelectedCount));
        this.RaisePropertyChanged(nameof(CanStart));
        this.RaisePropertyChanged(nameof(StartText));
    }
}
