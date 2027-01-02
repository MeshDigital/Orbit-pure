using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SLSKDONET.Services.Sharing;

/// <summary>What the gate says about one download request.</summary>
public enum GateDecision
{
    /// <summary>The gate is off, the person is trusted or unlocked: queue as normal.</summary>
    Open,

    /// <summary>A word was sent a moment ago: queue the file but hold it until they reply.</summary>
    Hold,

    /// <summary>New request from someone locked: send them a word, queue the file and hold it.</summary>
    HoldAndSendWord,

    /// <summary>They were sent a word, didn't reply in time, and their held files were dropped: turn it down.</summary>
    Refuse
}

/// <summary>
/// Optional gate on downloads from this library: the first time someone asks for a file, ORBIT sends
/// them a word in chat, holds their files, and starts them once they reply with that word. A reply
/// unlocks the person for <see cref="UnlockFor"/>. It stops scrapers and leechers that never read
/// chat; a client that answers these messages (ORBIT's own auto-solver included) gets through.
/// Thread-safe. It never calls out while holding its lock, so the upload queue may ask it questions
/// under the queue's lock.
/// </summary>
public sealed class DownloadGate
{
    /// <summary>How long a right reply unlocks a person for.</summary>
    public static readonly TimeSpan UnlockFor = TimeSpan.FromDays(7);

    /// <summary>How long held files wait for a reply before they are dropped.</summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromHours(1);

    /// <summary>How long a word stays good. No new word goes to the same person within this time.</summary>
    public static readonly TimeSpan WordGoodFor = TimeSpan.FromHours(24);

    /// <summary>The reply to a download request from someone who let their word go unanswered.</summary>
    public const string RefuseReply = "Reply to my chat message to unlock downloads";

    /// <summary>
    /// The standard chat message with the word: the common gate-bot wording in English and German,
    /// so people recognise it and clients that answer such messages (ORBIT's own auto-solver too) can.
    /// </summary>
    public const string StandardMessage =
        "ORBIT download check. Reply only with this word / Antworte nur mit diesem Wort: {word}. This unlocks downloads for {days} days.";

    /// <summary>The longest message a user can set (Settings → Sharing).</summary>
    public const int MostMessageLength = 400;

    /// <summary>
    /// The chat message with the word. <paramref name="template"/> is the user's own text (empty for
    /// <see cref="StandardMessage"/>): <c>{word}</c> becomes the word and <c>{days}</c> the days an
    /// unlock lasts. A text without <c>{word}</c> gets the word added at the end, so the person always
    /// has something to reply with.
    /// </summary>
    public static string WordMessage(string word, string? template = null)
    {
        var text = string.IsNullOrWhiteSpace(template) ? StandardMessage : template.Trim();
        if (text.IndexOf("{word}", StringComparison.OrdinalIgnoreCase) < 0)
            text += " {word}";

        return Regex.Replace(text, @"\{(word|days)\}", m =>
            m.Groups[1].Value.Equals("word", StringComparison.OrdinalIgnoreCase) ? word : UnlockFor.Days.ToString(System.Globalization.CultureInfo.InvariantCulture),
            RegexOptions.IgnoreCase);
    }

    /// <summary>What the user typed, made fit to send: one line, trimmed, at most <see cref="MostMessageLength"/> characters.</summary>
    public static string NormaliseMessage(string? text)
    {
        var line = Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
        return line.Length > MostMessageLength ? line[..MostMessageLength].TrimEnd() : line;
    }

    /// <summary>Sent once the right word comes back.</summary>
    public static string UnlockedMessage
        => $"Thanks, downloads are unlocked for {UnlockFor.Days} days.";

    private readonly object _lock = new();
    private readonly Func<bool> _enabled;
    private readonly Func<string, bool> _trusted;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<string> _newWord;
    private readonly Dictionary<string, Challenge> _challenges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _unlockedUntil = new(StringComparer.OrdinalIgnoreCase);

    public DownloadGate(Func<bool> enabled, Func<string, bool> trusted, Func<DateTime>? utcNow = null, Func<string>? newWord = null)
    {
        _enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        _trusted = trusted ?? throw new ArgumentNullException(nameof(trusted));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _newWord = newWord ?? (() => RandomNumberGenerator.GetInt32(1000, 10000).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>A person was unlocked by their reply (save the unlocks, start their held files).</summary>
    public event Action<string>? Unlocked;

    /// <summary>Decides on one download request. On <see cref="GateDecision.HoldAndSendWord"/> the word to send comes with it.</summary>
    public (GateDecision Decision, string? Word) Check(string username)
    {
        if (string.IsNullOrWhiteSpace(username) || IsOpenWithoutLock(username, out var now))
            return (GateDecision.Open, null);

        lock (_lock)
        {
            if (IsUnlocked(username, now))
                return (GateDecision.Open, null);

            if (_challenges.TryGetValue(username, out var challenge))
            {
                var age = now - challenge.SentAtUtc;
                if (age < HoldFor)
                    return (GateDecision.Hold, null);
                if (age < WordGoodFor)
                    return (GateDecision.Refuse, null);
            }

            var word = _newWord();
            _challenges[username] = new Challenge(word, now);
            return (GateDecision.HoldAndSendWord, word);
        }
    }

    /// <summary>
    /// Whether this person's queued files must wait: the gate is on, they are locked and were sent a
    /// word. Files queued before a word went out (the gate was just turned on) are not held.
    /// </summary>
    public bool IsHeld(string username)
    {
        if (string.IsNullOrWhiteSpace(username) || IsOpenWithoutLock(username, out var now))
            return false;

        lock (_lock)
            return !IsUnlocked(username, now) && _challenges.ContainsKey(username);
    }

    /// <summary>Held, and the word went out longer than <see cref="HoldFor"/> ago: drop their files.</summary>
    public bool IsHoldOver(string username)
    {
        if (string.IsNullOrWhiteSpace(username) || IsOpenWithoutLock(username, out var now))
            return false;

        lock (_lock)
            return !IsUnlocked(username, now)
                   && _challenges.TryGetValue(username, out var challenge)
                   && now - challenge.SentAtUtc >= HoldFor;
    }

    /// <summary>
    /// A chat message came in. When it is the word this person was sent (and still good), they are
    /// unlocked and <see cref="Unlocked"/> fires. Surrounding spaces, quotes and full stops are ignored.
    /// </summary>
    public bool TryUnlock(string username, string? message)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(message))
            return false;

        var reply = message.Trim().Trim('"', '\'', '.', '!', ' ');
        var now = _utcNow();
        lock (_lock)
        {
            if (!_challenges.TryGetValue(username, out var challenge)
                || now - challenge.SentAtUtc >= WordGoodFor
                || !string.Equals(reply, challenge.Word, StringComparison.OrdinalIgnoreCase))
                return false;

            _challenges.Remove(username);
            _unlockedUntil[username] = now + UnlockFor;
        }

        Unlocked?.Invoke(username);
        return true;
    }

    /// <summary>The unlocks still running, to save.</summary>
    public IReadOnlyList<(string Username, DateTime UntilUtc)> Unlocks()
    {
        var now = _utcNow();
        lock (_lock)
            return _unlockedUntil.Where(kv => kv.Value > now).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    /// <summary>Puts back saved unlocks; ones already over are skipped.</summary>
    public void Restore(IEnumerable<(string Username, DateTime UntilUtc)> unlocks)
    {
        var now = _utcNow();
        lock (_lock)
        {
            foreach (var (username, until) in unlocks)
            {
                if (!string.IsNullOrWhiteSpace(username) && until > now)
                    _unlockedUntil[username.Trim()] = until;
            }
        }
    }

    /// <summary>Forgets words and unlocks that are over, so the lists don't grow for ever.</summary>
    public void Prune()
    {
        var now = _utcNow();
        lock (_lock)
        {
            foreach (var name in _challenges.Where(kv => now - kv.Value.SentAtUtc >= WordGoodFor).Select(kv => kv.Key).ToList())
                _challenges.Remove(name);
            foreach (var name in _unlockedUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                _unlockedUntil.Remove(name);
        }
    }

    private bool IsOpenWithoutLock(string username, out DateTime now)
    {
        now = _utcNow();
        return !_enabled() || _trusted(username);
    }

    private bool IsUnlocked(string username, DateTime now)
        => _unlockedUntil.TryGetValue(username, out var until) && until > now;

    private readonly record struct Challenge(string Word, DateTime SentAtUtc);
}
