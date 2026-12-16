using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels.EditLab;
using SLSKDONET.ViewModels.Workstation;
using Xunit;

namespace SLSKDONET.HeadlessTests;

[Collection("HeadlessMainWindow")]
public sealed class EditLabStemRoutingHeadlessTests
{
    [Fact]
    public void OpenStemWorkspaceRequest_WithOpenStemRack_LoadsTrackInEditLab_AndNotInHiddenWorkstationDeck()
    {
        var tempWav = Path.Combine(Path.GetTempPath(), $"orbit-stem-route-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(tempWav, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)))
            {
                var samples = new float[44100 * 2];
                writer.WriteSamples(samples, 0, samples.Length);
            }

            HeadlessUiHost.Run(s =>
            {
                s.Reset();
                s.Provider.GetRequiredService<AppConfig>().LabsEnabled = true;
                var bus = s.Provider.GetRequiredService<IEventBus>();
                var editLab = s.Provider.GetRequiredService<EditLabViewModel>();
                var workstation = s.Provider.GetRequiredService<WorkstationViewModel>();

                var trackHash = "headless-stem-route-" + Guid.NewGuid().ToString("N");
                var track = new PlaylistTrack
                {
                    Id = Guid.NewGuid(),
                    PlaylistId = Guid.NewGuid(),
                    TrackUniqueHash = trackHash,
                    Title = "Headless Stem Track",
                    Artist = "Headless Artist",
                    Status = TrackStatus.Downloaded,
                    ResolvedFilePath = tempWav,
                };

                bus.Publish(new OpenStemWorkspaceRequestEvent(track, OpenStemRack: true));

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline &&
                       (s.MainVm.CurrentPageType != PageType.EditLab ||
                        editLab.Sources.All(src => src.Hash != trackHash)))
                {
                    s.PumpUi(5);
                    System.Threading.Thread.Sleep(15);
                }

                Assert.Equal(PageType.EditLab, s.MainVm.CurrentPageType);
                Assert.Contains(editLab.Sources, src => src.Hash == trackHash);
                Assert.DoesNotContain(workstation.Decks, d => string.Equals(d.Deck.LoadedFilePath, tempWav, StringComparison.OrdinalIgnoreCase));
            });
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { /* best effort */ }
        }
    }
}
