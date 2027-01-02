using System.Threading.Tasks;
using Avalonia.Input;

namespace SLSKDONET.Services
{
    /// <summary>
    /// What can be dragged inside ORBIT, and how. Avalonia carries only text for formats of our own, so a drag that
    /// needs the object itself also keeps it here until the drag ends (see <see cref="StartAsync"/>).
    /// </summary>
    public static class DragContext
    {
        public static readonly DataFormat<string> QueueTrackFormat = Format("QueueTrack");

        /// <summary>A library track, as its hash. From the Library the row itself comes along (<see cref="Payload{T}"/>).</summary>
        public static readonly DataFormat<string> LibraryTrackFormat = Format("LibraryTrack");

        /// <summary>Sets page lane: a slot card, to reorder the set (slot id).</summary>
        public static readonly DataFormat<string> SetSlotFormat = Format("SetSlot");

        /// <summary>Playlist tree: a playlist or a folder, to reorganize the tree (id).</summary>
        public static readonly DataFormat<string> PlaylistCardNodeFormat = Format("PlaylistCardNode");
        public static readonly DataFormat<string> PlaylistFolderNodeFormat = Format("PlaylistFolderNode");

        /// <summary>These three carry their object only.</summary>
        public static readonly DataFormat<string> DownloadGroupFormat = Format("DownloadGroup");
        public static readonly DataFormat<string> FlowCardFormat = Format("FlowCard");
        public static readonly DataFormat<string> WorkstationTrackFormat = Format("WorkstationTrack");

        private static object? _payload;

        /// <summary>Drags one thing: its text, and optionally the object it stands for.</summary>
        public static async Task<DragDropEffects> StartAsync(
            PointerEventArgs e, DataFormat<string> format, string value, DragDropEffects effects, object? payload = null)
        {
            _payload = payload;
            try { return await DragDrop.DoDragDropAsync(e, Data(format, value), effects); }
            finally { _payload = null; }
        }

        /// <summary>The dragged object, when the drag has this format and carries a <typeparamref name="T"/>.</summary>
        public static T? Payload<T>(DragEventArgs e, DataFormat<string> format) where T : class =>
            e.DataTransfer.Contains(format) ? _payload as T : null;

        private static DataTransfer Data(DataFormat<string> format, string value)
        {
            var data = new DataTransfer();
            var item = DataTransferItem.Create(format, value);
            if (format == WorkstationTrackFormat) item.SetText(value); // "Artist - Title", for other programs
            data.Add(item);
            return data;
        }

        private static DataFormat<string> Format(string name) => DataFormat.CreateStringApplicationFormat("ORBIT-" + name);
    }
}
