using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Logging;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

[Collection("HeadlessMainWindow")]
public sealed class LibraryHealthOverlayHeadlessTests
{
    [Fact]
    public void VisitingLibrary_LazyCreatesLibraryHealthView_AndEmitsZeroBindingErrors()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var previousSink = Logger.Sink;
            var bindingErrors = new List<string>();
            Logger.Sink = new RecordingBindingSink(previousSink, bindingErrors);

            try
            {
                s.Navigation.NavigateTo("Library");
                s.PumpUi(15);

                Assert.True(
                    bindingErrors.Count == 0,
                    $"Expected 0 binding errors on first Library visit, got {bindingErrors.Count}:\n  " +
                    string.Join("\n  ", bindingErrors));
                Assert.Empty(s.Window.GetVisualDescendants().OfType<LibraryHealthView>());
                Assert.Empty(s.Window.GetVisualDescendants().OfType<LibrarySourcesView>());

                var libraryVm = s.Provider.GetRequiredService<LibraryViewModel>();
                libraryVm.OpenLibraryHealthCommand.Execute(null);
                s.PumpUi(10);

                var mountedHealth = Assert.Single(s.Window.GetVisualDescendants().OfType<LibraryHealthView>());
                Assert.Same(libraryVm.LibraryHealthViewModel, mountedHealth.DataContext);
                Assert.True(
                    bindingErrors.Count == 0,
                    $"Expected 0 binding errors after opening Library Health, got {bindingErrors.Count}:\n  " +
                    string.Join("\n  ", bindingErrors));

                libraryVm.CloseLibraryHealthCommand.Execute(null);
                s.PumpUi(10);
                Assert.Empty(s.Window.GetVisualDescendants().OfType<LibraryHealthView>());

                libraryVm.OpenSourcesCommand.Execute(null);
                s.PumpUi(10);

                var mountedSources = Assert.Single(s.Window.GetVisualDescendants().OfType<LibrarySourcesView>());
                Assert.Same(libraryVm.LibrarySourcesViewModel, mountedSources.DataContext);
                Assert.True(
                    bindingErrors.Count == 0,
                    $"Expected 0 binding errors after opening Library Sources, got {bindingErrors.Count}:\n  " +
                    string.Join("\n  ", bindingErrors));

                libraryVm.OpenSourcesCommand.Execute("Close");
                s.PumpUi(10);
                Assert.Empty(s.Window.GetVisualDescendants().OfType<LibrarySourcesView>());
            }
            finally
            {
                Logger.Sink = previousSink;
                s.Reset();
            }
        });
    }

    private sealed class RecordingBindingSink : ILogSink
    {
        private readonly ILogSink? _inner;
        private readonly List<string> _bindingErrors;

        public RecordingBindingSink(ILogSink? inner, List<string> bindingErrors)
        {
            _inner = inner;
            _bindingErrors = bindingErrors;
        }

        public bool IsEnabled(LogEventLevel level, string area) =>
            (string.Equals(area, LogArea.Binding, StringComparison.Ordinal) && level >= LogEventLevel.Warning)
            || (_inner?.IsEnabled(level, area) ?? false);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        {
            if (string.Equals(area, LogArea.Binding, StringComparison.Ordinal) && level >= LogEventLevel.Warning)
            {
                lock (_bindingErrors)
                    _bindingErrors.Add($"{level}: {messageTemplate} ({source?.GetType().Name})");
            }
            _inner?.Log(level, area, source, messageTemplate);
        }

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (string.Equals(area, LogArea.Binding, StringComparison.Ordinal) && level >= LogEventLevel.Warning)
            {
                var detail = propertyValues is { Length: > 0 }
                    ? $"{messageTemplate} [{string.Join(", ", propertyValues)}]"
                    : messageTemplate;
                lock (_bindingErrors)
                    _bindingErrors.Add($"{level}: {detail} ({source?.GetType().Name})");
            }
            _inner?.Log(level, area, source, messageTemplate, propertyValues);
        }
    }
}
