using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services.Timeline;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Tests.Services
{
    // ─────────────────────────────────────────────────────────────────────────────
    // Task 13.1 — TimelineCommandStack undo/redo tests
    // ─────────────────────────────────────────────────────────────────────────────

    public class TimelineCommandStackTests
    {
        private static TimelineSession MakeSession()
        {
            var s = new TimelineSession { ProjectBpm = 120, BeatsPerBar = 4 };
            var t = s.AddTrack("Main");
            t.AddClip(new TimelineClip
            {
                Id = Guid.Parse("11111111-0000-0000-0000-000000000001"),
                TrackUniqueHash = "hash1",
                StartBeat = 0,
                LengthBeats = 8,
            });
            return s;
        }

        [Fact]
        public void MoveClipCommand_Execute_ChangesStartBeat()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new MoveClipCommand(trackId, clipId, 4.0));

            Assert.Equal(4.0, session.Tracks[0].Clips[0].StartBeat);
        }

        [Fact]
        public void MoveClipCommand_Undo_RestoresOriginalStartBeat()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new MoveClipCommand(trackId, clipId, 4.0));
            stack.Undo();

            Assert.Equal(0.0, session.Tracks[0].Clips[0].StartBeat);
        }

        [Fact]
        public void Redo_ReappliesCommand()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new MoveClipCommand(trackId, clipId, 8.0));
            stack.Undo();
            stack.Redo();

            Assert.Equal(8.0, session.Tracks[0].Clips[0].StartBeat);
        }

        [Fact]
        public void CanUndo_FalseWhenStackEmpty()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            Assert.False(stack.CanUndo);
        }

        [Fact]
        public void CanRedo_TrueAfterUndo()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new MoveClipCommand(trackId, clipId, 4.0));
            stack.Undo();

            Assert.True(stack.CanRedo);
        }

        [Fact]
        public void NewCommandClearsRedoStack()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new MoveClipCommand(trackId, clipId, 4.0));
            stack.Undo();
            // Push a new command — redo stack should be cleared
            stack.Push(new MoveClipCommand(trackId, clipId, 12.0));

            Assert.False(stack.CanRedo);
        }

        [Fact]
        public void TrimClipCommand_Execute_ModifiesLengthAndStart()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new TrimClipCommand(trackId, clipId, 2.0, 4.0));

            var clip = session.Tracks[0].Clips[0];
            Assert.Equal(2.0, clip.StartBeat);
            Assert.Equal(4.0, clip.LengthBeats);
        }

        [Fact]
        public void TrimClipCommand_Undo_RestoresOriginalValues()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new TrimClipCommand(trackId, clipId, 2.0, 4.0));
            stack.Undo();

            var clip = session.Tracks[0].Clips[0];
            Assert.Equal(0.0,  clip.StartBeat);
            Assert.Equal(8.0,  clip.LengthBeats);
        }

        [Fact]
        public void SplitClipCommand_Execute_CreatesTwoClips()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            // Split the 8-beat clip at beat 4
            stack.Push(new SplitClipCommand(trackId, clipId, 4.0));

            Assert.Equal(2, session.Tracks[0].Clips.Count);
            Assert.Equal(0.0, session.Tracks[0].Clips[0].StartBeat);
            Assert.Equal(4.0, session.Tracks[0].Clips[0].LengthBeats);
            Assert.Equal(4.0, session.Tracks[0].Clips[1].StartBeat);
            Assert.Equal(4.0, session.Tracks[0].Clips[1].LengthBeats);
        }

        [Fact]
        public void SplitClipCommand_Undo_ReturnsToSingleClip()
        {
            var session = MakeSession();
            var stack   = new TimelineCommandStack(session);
            var trackId = session.Tracks[0].Id;
            var clipId  = session.Tracks[0].Clips[0].Id;

            stack.Push(new SplitClipCommand(trackId, clipId, 4.0));
            stack.Undo();

            Assert.Single(session.Tracks[0].Clips);
            Assert.Equal(8.0, session.Tracks[0].Clips[0].LengthBeats);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Task 13.2 — TimelineViewModel snap + undo command tests
    // ─────────────────────────────────────────────────────────────────────────────

    public class TimelineViewModelTests
    {
        private static TimelineViewModel MakeVm()
        {
            var vm = new TimelineViewModel();
            vm.Session.AddTrack("T1").AddClip(new TimelineClip
            {
                Id = Guid.Parse("22222222-0000-0000-0000-000000000001"),
                TrackUniqueHash = "hash1",
                StartBeat  = 0,
                LengthBeats = 8,
            });
            return vm;
        }

        [Fact]
        public void MoveClip_SnapsToQuarterGrid()
        {
            var vm      = MakeVm();
            vm.SnapResolution = GridResolution.Quarter;
            var trackId = vm.Session.Tracks[0].Id;
            var clipId  = vm.Session.Tracks[0].Clips[0].Id;

            vm.MoveClip(trackId, clipId, 3.7);

            Assert.Equal(4.0, vm.Session.Tracks[0].Clips[0].StartBeat);
        }

        [Fact]
        public void MoveClip_ClampedToZero()
        {
            var vm      = MakeVm();
            var trackId = vm.Session.Tracks[0].Id;
            var clipId  = vm.Session.Tracks[0].Clips[0].Id;

            vm.MoveClip(trackId, clipId, -5.0);

            Assert.Equal(0.0, vm.Session.Tracks[0].Clips[0].StartBeat);
        }

        [Fact]
        public void UndoCommand_CanExecute_AfterMove()
        {
            var vm      = MakeVm();
            var trackId = vm.Session.Tracks[0].Id;
            var clipId  = vm.Session.Tracks[0].Clips[0].Id;

            vm.MoveClip(trackId, clipId, 4.0);

            Assert.True(vm.CanUndo);
        }

        [Fact]
        public void NewSession_ClearsUndoStack()
        {
            var vm      = MakeVm();
            var trackId = vm.Session.Tracks[0].Id;
            var clipId  = vm.Session.Tracks[0].Clips[0].Id;

            vm.MoveClip(trackId, clipId, 4.0);
            vm.NewSessionCommand.Execute().Subscribe();

            Assert.False(vm.CanUndo);
        }

        [Fact]
        public void ExportJson_RoundTrip_PreservesProjectBpm()
        {
            var vm = new TimelineViewModel();
            vm.Session.ProjectBpm = 140.0;

            bool ok = vm.ImportJson(vm.ExportJson());

            Assert.True(ok);
            Assert.Equal(140.0, vm.Session.ProjectBpm);
        }
    }
}
