using System.Reactive;
using ReactiveUI;
using SLSKDONET.Services.Audio;

namespace SLSKDONET.ViewModels;

/// <summary>The open track's sound in detail: for the waveform when you zoom in, and for the selected cue's close-up.</summary>
public sealed partial class CueForgeViewModel
{
    private const double ClosestViewSeconds = 4;
    private WaveformDetailLoader _detail = null!;

    public WaveformDetail? WaveformDetail => _detail.Detail;
    public string WaveformDetailNote => _detail.Note;

    /// <summary>Puts the selected cue at an exact moment, from the close-up.</summary>
    public ReactiveCommand<double, Unit> MoveSelectedCueCommand { get; private set; } = null!;

    private void InitializeCloseUp()
    {
        _detail = new WaveformDetailLoader(_logger, () =>
        {
            this.RaisePropertyChanged(nameof(WaveformDetail));
            this.RaisePropertyChanged(nameof(WaveformDetailNote));
            this.RaisePropertyChanged(nameof(MaxZoomLevel));
        });
        MoveSelectedCueCommand = ReactiveCommand.Create<double>(Session.MoveSelectedCueTo);
    }
}
