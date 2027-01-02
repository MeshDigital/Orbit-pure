using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels.Library;

/// <summary>
/// A node in the playlist sidebar tree: either a folder (which can nest other folders
/// and playlists) or a leaf wrapping a single playlist card.
/// </summary>
/// <remarks>
/// Nodes outlive a reload of the playlists (see <see cref="PlaylistTreeBuilder"/>): a reload swaps
/// in the new card or folder and raises <see cref="PropertyChanged"/>, so the sidebar keeps its
/// rows instead of building every row's template again.
/// </remarks>
public abstract class PlaylistTreeNodeViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public abstract string DisplayName { get; }
    public virtual IEnumerable<PlaylistTreeNodeViewModel> Children => Enumerable.Empty<PlaylistTreeNodeViewModel>();

    protected void Raise(string propertyName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class PlaylistTreeFolderNodeViewModel : PlaylistTreeNodeViewModel
{
    private PlaylistFolder _folder;

    public PlaylistTreeFolderNodeViewModel(PlaylistFolder folder)
    {
        _folder = folder;
    }

    public PlaylistFolder Folder
    {
        get => _folder;
        internal set
        {
            if (ReferenceEquals(_folder, value)) return;
            _folder = value;
            Raise(nameof(Folder));
            Raise(nameof(DisplayName));
        }
    }

    public ObservableCollection<PlaylistTreeNodeViewModel> ChildNodes { get; } = new();

    public override string DisplayName => Folder.Name;
    public override IEnumerable<PlaylistTreeNodeViewModel> Children => ChildNodes;
}

/// <summary>A line between playlists, with an optional name on it.</summary>
public sealed class PlaylistTreeDividerNodeViewModel : PlaylistTreeNodeViewModel
{
    private string _name;

    public PlaylistTreeDividerNodeViewModel(PlaylistJob divider) => (Divider, _name) = (divider, divider.SourceTitle);

    public PlaylistJob Divider { get; private set; }
    public override string DisplayName => _name;
    public bool HasName => _name.Length > 0;

    internal void Update(PlaylistJob divider)
    {
        Divider = divider;
        if (_name == divider.SourceTitle) return;
        _name = divider.SourceTitle;
        Raise(nameof(DisplayName));
        Raise(nameof(HasName));
    }
}

public sealed class PlaylistTreeCardNodeViewModel : PlaylistTreeNodeViewModel
{
    private LibraryPlaylistCardViewModel _card;

    public PlaylistTreeCardNodeViewModel(LibraryPlaylistCardViewModel card)
    {
        _card = card;
    }

    public LibraryPlaylistCardViewModel Card
    {
        get => _card;
        internal set
        {
            if (ReferenceEquals(_card, value)) return;
            _card = value;
            Raise(nameof(Card));
            Raise(nameof(DisplayName));
        }
    }

    public override string DisplayName => Card.Name;
}
