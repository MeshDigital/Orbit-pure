using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Services;
using SLSKDONET.Services.Sharing;
using Xunit;

namespace SLSKDONET.Tests.Services.Sharing;

public sealed class DownloadGateTests
{
    private DateTime _now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private bool _enabled = true;
    private readonly HashSet<string> _trusted = new(StringComparer.OrdinalIgnoreCase);
    private int _words;

    private DownloadGate Gate() => new(() => _enabled, _trusted.Contains, () => _now, () => (4000 + ++_words).ToString());

    [Fact]
    public void Off_OrTrusted_LetsEveryoneThrough()
    {
        var gate = Gate();
        _trusted.Add("Friend");

        Assert.Equal(GateDecision.Open, gate.Check("friend").Decision);
        Assert.False(gate.IsHeld("friend"));

        _enabled = false;
        Assert.Equal(GateDecision.Open, gate.Check("ann").Decision);
        Assert.False(gate.IsHeld("ann"));
    }

    [Fact]
    public void FirstRequest_SendsOneWord_AndHoldsUntilTheRightReply()
    {
        var gate = Gate();
        var unlocked = new List<string>();
        gate.Unlocked += unlocked.Add;

        var first = gate.Check("ann");
        Assert.Equal(GateDecision.HoldAndSendWord, first.Decision);
        Assert.Equal("4001", first.Word);
        Assert.True(gate.IsHeld("ann"));

        // More files from Ann: held, no second message.
        Assert.Equal((GateDecision.Hold, (string?)null), gate.Check("ANN"));

        Assert.False(gate.TryUnlock("ann", "4002"));
        Assert.False(gate.TryUnlock("bob", "4001"));
        Assert.Empty(unlocked);

        Assert.True(gate.TryUnlock("ann", "  \"4001.\" "));
        Assert.Equal(new[] { "ann" }, unlocked);
        Assert.False(gate.IsHeld("ann"));
        Assert.Equal(GateDecision.Open, gate.Check("ann").Decision);

        // The word is used up.
        Assert.False(gate.TryUnlock("ann", "4001"));
    }

    [Fact]
    public void NoReplyWithinTheHour_DropsTheFiles_ThenTurnsDown_ThenANewWordNextDay()
    {
        var gate = Gate();
        gate.Check("ann");

        _now += DownloadGate.HoldFor - TimeSpan.FromMinutes(1);
        Assert.False(gate.IsHoldOver("ann"));

        _now += TimeSpan.FromMinutes(1);
        Assert.True(gate.IsHoldOver("ann"));
        Assert.Equal(GateDecision.Refuse, gate.Check("ann").Decision);

        // A late reply on the same day still counts.
        Assert.True(gate.TryUnlock("ann", "4001"));
        Assert.Equal(GateDecision.Open, gate.Check("ann").Decision);

        gate.Check("bob");
        _now += DownloadGate.WordGoodFor;
        Assert.False(gate.TryUnlock("bob", "4002"));
        Assert.Equal((GateDecision.HoldAndSendWord, "4003"), gate.Check("bob"));
    }

    [Fact]
    public void AnUnlock_LastsSevenDays()
    {
        var gate = Gate();
        gate.Check("ann");
        gate.TryUnlock("ann", "4001");

        _now += DownloadGate.UnlockFor - TimeSpan.FromMinutes(1);
        Assert.Equal(GateDecision.Open, gate.Check("ann").Decision);

        _now += TimeSpan.FromMinutes(1);
        Assert.Equal(GateDecision.HoldAndSendWord, gate.Check("ann").Decision);
    }

    [Fact]
    public void FilesQueuedBeforeAWordWentOut_AreNotHeld()
    {
        // The gate was just turned on: people already waiting keep their place.
        var gate = Gate();
        Assert.False(gate.IsHeld("ann"));
        Assert.False(gate.IsHoldOver("ann"));
    }

    [Fact]
    public void Unlocks_SaveAndRestore_SkippingOnesThatAreOver()
    {
        var gate = Gate();
        gate.Check("ann");
        gate.TryUnlock("ann", "4001");
        var saved = gate.Unlocks();
        Assert.Equal("ann", saved.Single().Username);

        var restored = Gate();
        restored.Restore(saved.Append(("old", _now.AddMinutes(-1))));
        Assert.Equal(GateDecision.Open, restored.Check("ann").Decision);
        Assert.Equal(GateDecision.HoldAndSendWord, restored.Check("old").Decision);
    }

    [Fact]
    public void TheWordMessage_IsAnsweredByOrbitsOwnAutoSolver()
    {
        var message = DownloadGate.WordMessage("4821");

        var match = PeerVerificationChallengeService.ChallengePattern.Match(message);

        Assert.True(match.Success);
        Assert.Equal("4821", match.Groups[3].Value);
    }

    [Theory]
    [InlineData(null, "ORBIT download check. Reply only with this word / Antworte nur mit diesem Wort: 4821. This unlocks downloads for 7 days.")]
    [InlineData("   ", "ORBIT download check. Reply only with this word / Antworte nur mit diesem Wort: 4821. This unlocks downloads for 7 days.")]
    [InlineData("Hoi! Stuur {WORD} terug, dan mag je {days} dagen downloaden.", "Hoi! Stuur 4821 terug, dan mag je 7 dagen downloaden.")]
    [InlineData("Send the word back to download", "Send the word back to download 4821")]
    [InlineData("{word} {word}", "4821 4821")]
    public void TheWordMessage_FollowsTheUsersText(string? template, string expected)
        => Assert.Equal(expected, DownloadGate.WordMessage("4821", template));

    [Fact]
    public void ATypedMessage_IsMadeOneLine_AndCapped()
    {
        Assert.Equal("Reply with {word} please", DownloadGate.NormaliseMessage("  Reply with {word}\r\n\tplease  "));
        Assert.Equal("", DownloadGate.NormaliseMessage(null));
        Assert.Equal(DownloadGate.MostMessageLength, DownloadGate.NormaliseMessage(new string('a', 1000)).Length);
    }

    [Fact]
    public void RealWords_AreFourDigits()
    {
        var gate = new DownloadGate(() => true, _ => false);
        var word = gate.Check("ann").Word;
        Assert.Matches("^[1-9][0-9]{3}$", word);
    }
}
