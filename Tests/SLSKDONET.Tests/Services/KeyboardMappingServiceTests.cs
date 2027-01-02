using System;
using System.Linq;
using System.Text.Json;
using Avalonia.Input;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Services.Input;
using SLSKDONET.ViewModels.Settings;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// Unit tests for the keyboard mapping engine — Task 15 of Epic #119.
/// Tests cover resolution, modifier semantics, deck routing, conflict detection,
/// profile import/export, and built-in presets.
/// </summary>
public class KeyboardMappingServiceTests
{
    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static KeyboardMappingService CreateService(KeyboardProfile? profile = null)
    {
        // Use a temp directory so the service never touches AppData in CI
        var svc = new KeyboardMappingService(NullLogger<KeyboardMappingService>.Instance);
        if (profile != null)
            svc.LoadProfile(profile);
        return svc;
    }

    private static KeyboardProfile SingleBinding(
        Key key,
        KeyModifiers mods,
        KeyboardAction action,
        int deck = 0) => new()
    {
        Name = "test",
        Bindings = { new KeyboardBinding { Key = key, Modifiers = mods, Action = action, Deck = deck } }
    };

    // ─── Resolution ──────────────────────────────────────────────────────────

    [Fact]
    public void Resolve_MatchingKeyAndModifiers_ReturnsAction()
    {
        using var svc = CreateService(SingleBinding(Key.Space, KeyModifiers.None, KeyboardAction.PlayPause));

        var result = svc.Resolve(Key.Space, KeyModifiers.None);

        Assert.Equal(KeyboardAction.PlayPause, result);
    }

    [Fact]
    public void Resolve_NoMatchingBinding_ReturnsNull()
    {
        using var svc = CreateService(SingleBinding(Key.Space, KeyModifiers.None, KeyboardAction.PlayPause));

        var result = svc.Resolve(Key.Q, KeyModifiers.None);

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_WrongKey_ReturnsNull()
    {
        using var svc = CreateService(SingleBinding(Key.A, KeyModifiers.None, KeyboardAction.Cue));

        Assert.Null(svc.Resolve(Key.B, KeyModifiers.None));
    }

    // ─── Modifier semantics ─────────────────────────────────────────────────

    [Fact]
    public void Resolve_CtrlA_DoesNotMatchPlainA()
    {
        using var svc = CreateService(SingleBinding(Key.A, KeyModifiers.None, KeyboardAction.PlayPause));

        // Ctrl+A must NOT match a plain-A binding
        Assert.Null(svc.Resolve(Key.A, KeyModifiers.Control));
    }

    [Fact]
    public void Resolve_ShiftCtrlA_DoesNotMatchCtrlA()
    {
        using var svc = CreateService(SingleBinding(Key.A, KeyModifiers.Control, KeyboardAction.HotCue1));

        Assert.Null(svc.Resolve(Key.A, KeyModifiers.Control | KeyModifiers.Shift));
    }

    [Fact]
    public void Resolve_ExactModifiersMatch_ReturnsAction()
    {
        using var svc = CreateService(SingleBinding(Key.F1, KeyModifiers.Shift, KeyboardAction.SetHotCue1));

        Assert.Equal(KeyboardAction.SetHotCue1, svc.Resolve(Key.F1, KeyModifiers.Shift));
    }

    // ─── Deck routing ────────────────────────────────────────────────────────

    [Fact]
    public void Resolve_DeckSpecificBinding_OverridesGlobalForSameKey()
    {
        var profile = new KeyboardProfile
        {
            Name = "deck-test",
            Bindings =
            {
                new KeyboardBinding { Key = Key.Space, Modifiers = KeyModifiers.None, Action = KeyboardAction.PlayPause, Deck = 0 }, // global
                new KeyboardBinding { Key = Key.Space, Modifiers = KeyModifiers.None, Action = KeyboardAction.Cue,       Deck = 1 }, // deck 1 specific
            }
        };
        using var svc = CreateService(profile);

        // When querying for deck 1, the deck-specific binding wins
        Assert.Equal(KeyboardAction.Cue, svc.Resolve(Key.Space, KeyModifiers.None, deck: 1));
    }

    [Fact]
    public void Resolve_DeckSpecificBinding_FallsBackToGlobalForOtherDecks()
    {
        var profile = new KeyboardProfile
        {
            Name = "deck-fallback",
            Bindings =
            {
                new KeyboardBinding { Key = Key.Space, Modifiers = KeyModifiers.None, Action = KeyboardAction.PlayPause, Deck = 0 },
                new KeyboardBinding { Key = Key.Space, Modifiers = KeyModifiers.None, Action = KeyboardAction.Cue,       Deck = 1 },
            }
        };
        using var svc = CreateService(profile);

        // Deck 2 has no specific binding → falls back to global
        Assert.Equal(KeyboardAction.PlayPause, svc.Resolve(Key.Space, KeyModifiers.None, deck: 2));
    }

    // ─── Conflict detection ──────────────────────────────────────────────────

    [Fact]
    public void GetConflicts_NoDuplicates_ReturnsEmpty()
    {
        using var svc = CreateService(KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault));

        // The built-in preset should not contain internal conflicts
        Assert.Empty(svc.GetConflicts());
    }

    [Fact]
    public void GetConflicts_SameKeyDifferentActions_ReturnsConflict()
    {
        var profile = new KeyboardProfile
        {
            Name = "conflict",
            Bindings =
            {
                new KeyboardBinding { Key = Key.Q, Modifiers = KeyModifiers.None, Action = KeyboardAction.PlayPause, Deck = 0 },
                new KeyboardBinding { Key = Key.Q, Modifiers = KeyModifiers.None, Action = KeyboardAction.Cue,       Deck = 0 },
            }
        };
        using var svc = CreateService(profile);

        var conflicts = svc.GetConflicts().ToList();
        Assert.Single(conflicts);
        var (a, b) = conflicts[0];
        // One must be PlayPause and the other Cue (order is not specified)
        Assert.Contains(KeyboardAction.PlayPause, new[] { a.Action, b.Action });
        Assert.Contains(KeyboardAction.Cue,       new[] { a.Action, b.Action });
    }

    [Fact]
    public void GetConflicts_SameKeyDifferentDecks_NoConflict()
    {
        var profile = new KeyboardProfile
        {
            Name = "no-conflict-decks",
            Bindings =
            {
                new KeyboardBinding { Key = Key.Q, Modifiers = KeyModifiers.None, Action = KeyboardAction.PlayPause, Deck = 1 },
                new KeyboardBinding { Key = Key.Q, Modifiers = KeyModifiers.None, Action = KeyboardAction.PlayPause, Deck = 2 },
            }
        };
        using var svc = CreateService(profile);

        // Different decks → no conflict
        Assert.Empty(svc.GetConflicts());
    }

    // ─── Profile import / export ─────────────────────────────────────────────

    [Fact]
    public void Profile_RoundTrip_ToJsonAndFromJson_PreservesBindings()
    {
        var original = KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault);
        var json     = original.ToJson();
        var restored = KeyboardProfile.FromJson(json);

        Assert.Equal(original.Name,          restored.Name);
        Assert.Equal(original.Bindings.Count, restored.Bindings.Count);
    }

    [Fact]
    public void Profile_ToJson_ProducesValidJson()
    {
        var profile = KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault);
        var json    = profile.ToJson();

        // Should not throw
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("Name", out _));
        Assert.True(doc.RootElement.TryGetProperty("Bindings", out _));
    }

    [Fact]
    public void Profile_FromJson_WithUnknownFields_DoesNotThrow()
    {
        const string json = """
            {
              "Name": "custom",
              "Version": "1.0.0",
              "Description": "",
              "Bindings": [],
              "UnknownFutureField": 42
            }
            """;

        var profile = KeyboardProfile.FromJson(json);
        Assert.Equal("custom", profile.Name);
        Assert.Empty(profile.Bindings);
    }

    [Fact]
    public void Profile_FromJson_WithMalformedJson_ThrowsJsonException()
    {
        Assert.ThrowsAny<Exception>(() => KeyboardProfile.FromJson("{ not valid json"));
    }

    // ─── Built-in presets ────────────────────────────────────────────────────

    [Fact]
    public void BuiltIn_OrbitDefault_HasSpacePlayPause()
    {
        var profile  = KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault);
        var playBind = profile.Bindings.FirstOrDefault(b => b.Action == KeyboardAction.PlayPause);

        Assert.NotNull(playBind);
        Assert.Equal(Key.Space, playBind.Key);
        Assert.Equal(KeyModifiers.None, playBind.Modifiers);
    }

    [Fact]
    public void BuiltIn_OrbitDefault_HasNavigationShortcutsMatchingWindow()
    {
        var profile = KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault);

        Assert.Contains(profile.Bindings, b => b.Key == Key.D1 && b.Modifiers == KeyModifiers.Control && b.Action == KeyboardAction.NavigateHome);
        Assert.Contains(profile.Bindings, b => b.Key == Key.D2 && b.Modifiers == KeyModifiers.Control && b.Action == KeyboardAction.NavigateSearch);
        Assert.Contains(profile.Bindings, b => b.Key == Key.D3 && b.Modifiers == KeyModifiers.Control && b.Action == KeyboardAction.NavigateLibrary);
        Assert.Contains(profile.Bindings, b => b.Key == Key.D4 && b.Modifiers == KeyModifiers.Control && b.Action == KeyboardAction.NavigateDownloads);
        Assert.Contains(profile.Bindings, b => b.Key == Key.D5 && b.Modifiers == KeyModifiers.Control && b.Action == KeyboardAction.NavigateSettings);
        Assert.Contains(profile.Bindings, b => b.Key == Key.F  && b.Modifiers == KeyModifiers.Control && b.Action == KeyboardAction.SearchFocus);
        Assert.All(profile.Bindings, b => Assert.True(KeyboardActionInfo.IsLive(b.Action)));
    }

    [Fact]
    public void BuiltIn_AllPresets_HaveNonEmptyBindings()
    {
        foreach (BuiltInPreset preset in Enum.GetValues<BuiltInPreset>())
        {
            var profile = KeyboardProfile.GetBuiltIn(preset);
            Assert.NotEmpty(profile.Bindings);
        }
    }

    // ─── LoadProfile / ProfileChanged event ──────────────────────────────────

    [Fact]
    public void LoadProfile_FiresProfileChangedEvent()
    {
        using var svc = CreateService();
        bool firedAt  = false;
        svc.ProfileChanged += (_, _) => firedAt = true;

        svc.LoadProfile(new KeyboardProfile { Name = "Custom Profile" });

        Assert.True(firedAt);
    }

    [Fact]
    public void LoadProfile_UpdatesActiveProfile()
    {
        using var svc = CreateService();
        var custom    = new KeyboardProfile { Name = "Custom Profile" };

        svc.LoadProfile(custom);

        Assert.Equal("Custom Profile", svc.ActiveProfile.Name);
    }

    // ─── ActionTriggered event ────────────────────────────────────────────────

    [Fact]
    public void Resolve_Match_FiresActionTriggeredEvent()
    {
        using var svc = CreateService(SingleBinding(Key.Space, KeyModifiers.None, KeyboardAction.PlayPause));
        KeyboardAction? triggered = null;
        svc.ActionTriggered += (_, a) => triggered = a;

        svc.Resolve(Key.Space, KeyModifiers.None);

        Assert.Equal(KeyboardAction.PlayPause, triggered);
    }

    [Fact]
    public void Resolve_NoMatch_DoesNotFireActionTriggeredEvent()
    {
        using var svc = CreateService(SingleBinding(Key.Space, KeyModifiers.None, KeyboardAction.PlayPause));
        bool fired = false;
        svc.ActionTriggered += (_, _) => fired = true;

        svc.Resolve(Key.Q, KeyModifiers.None);

        Assert.False(fired);
    }

    // ─── Legacy profiles & Settings VM live-action filtering ─────────────────

    [Fact]
    public void LegacyProfileWithDeckActions_DeserializesCleanly_AndSettingsVmShowsOnlyLiveActionsAndIgnoresRetiredConflicts()
    {
        const string legacyJson = """
            {
              "Name": "Orbit Default (Legacy)",
              "Version": "1.0",
              "Description": "Old profile containing retired Workstation deck bindings",
              "Bindings": [
                { "Key": "Space", "Modifiers": "None", "Deck": 0, "Action": "PlayPause" },
                { "Key": "Q", "Modifiers": "None", "Deck": 0, "Action": "Cue" },
                { "Key": "Q", "Modifiers": "None", "Deck": 0, "Action": "Sync" },
                { "Key": "F2", "Modifiers": "None", "Deck": 0, "Action": "HotCue2" },
                { "Key": "OemOpenBrackets", "Modifiers": "None", "Deck": 0, "Action": "LoopIn" },
                { "Key": "F", "Modifiers": "Control", "Deck": 0, "Action": "SearchFocus" },
                { "Key": "D1", "Modifiers": "Control", "Deck": 0, "Action": "NavigateWorkstation" },
                { "Key": "D3", "Modifiers": "Control", "Deck": 0, "Action": "NavigateLibrary" }
              ]
            }
            """;

        var loaded = KeyboardProfile.FromJson(legacyJson);
        Assert.Equal("Orbit Default (Legacy)", loaded.Name);
        Assert.Contains(loaded.Bindings, b => b.Action == KeyboardAction.Cue);
        Assert.Contains(loaded.Bindings, b => b.Action == KeyboardAction.NavigateWorkstation);

        using var svc = CreateService(loaded);
        using var vm = new KeyboardMappingsViewModel(svc, telemetry: null, NullLogger<KeyboardMappingsViewModel>.Instance);

        Assert.Equal(KeyboardActionInfo.LiveActions.Count, vm.Bindings.Count);
        Assert.All(vm.Bindings, r => Assert.True(KeyboardActionInfo.IsLive(r.Action)));
        Assert.DoesNotContain(vm.Bindings, r => r.Action == KeyboardAction.Cue);
        Assert.DoesNotContain(vm.Bindings, r => r.Action == KeyboardAction.HotCue2);
        Assert.DoesNotContain(vm.Bindings, r => r.Action == KeyboardAction.LoopIn);
        Assert.DoesNotContain(vm.Bindings, r => r.Action == KeyboardAction.Sync);
        Assert.DoesNotContain(vm.Bindings, r => r.Action == KeyboardAction.NavigateWorkstation);

        // Retired actions colliding on Q (Cue vs Sync) must not be flagged as conflicts in Settings.
        Assert.Empty(vm.Conflicts);
    }

    [Fact]
    public void AnOlderProfile_GetsTheMiniPlayerKey_ButNotAShortcutTheUserRemoved()
    {
        var saved = KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault);
        saved.Version = "2.0";
        saved.Bindings.RemoveAll(b => b.Action is KeyboardAction.ToggleMiniPlayer or KeyboardAction.ToggleTopBar);

        Assert.True(KeyboardProfile.MigrateLegacyDefaults(saved));
        Assert.Single(saved.Bindings, b => b.Action == KeyboardAction.ToggleMiniPlayer && b.Key == global::Avalonia.Input.Key.M);
        Assert.DoesNotContain(saved.Bindings, b => b.Action == KeyboardAction.ToggleTopBar);
        Assert.False(KeyboardProfile.MigrateLegacyDefaults(saved)); // once
    }

    [Fact]
    public void AProfileFromTheLastVersion_GetsTheSearchKey_ButNotAMiniPlayerKeyTheUserRemoved()
    {
        var saved = KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault);
        saved.Version = "2.1";
        saved.Bindings.RemoveAll(b => b.Action is KeyboardAction.ToggleMiniPlayer or KeyboardAction.OpenCommandSearch);

        Assert.True(KeyboardProfile.MigrateLegacyDefaults(saved));
        Assert.Single(saved.Bindings, b => b.Action == KeyboardAction.OpenCommandSearch && b.Key == global::Avalonia.Input.Key.K);
        Assert.DoesNotContain(saved.Bindings, b => b.Action == KeyboardAction.ToggleMiniPlayer);
        Assert.False(KeyboardProfile.MigrateLegacyDefaults(saved)); // once
    }
}
