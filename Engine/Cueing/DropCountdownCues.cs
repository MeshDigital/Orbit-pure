using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;

namespace SLSKDONET.Engine.Cueing;

/// <summary>One cue of a drop group before it becomes an OrbitCue or CuePointEntity.</summary>
public readonly record struct DropGroupCue(double Timestamp, string Name, bool IsDrop, int SlotIndex, string Color, int BarsBefore);

/// <summary>
/// Cue templates and the standard layout for drops and their countdown ("build-in") cues —
/// anchored from the drop backward, the way electronic music is phrased. One definition shared
/// by automatic cue generation and both cue editors (Cue Forge, Flow Builder).
///
/// Templates (bars before the drop):
///   DnB / Bass      −16 −8   (also Hardstyle, Techno: 16-bar phrasing)
///   Long Blend      −32 −16  (House, Tech House, Trance: 32/64-bar cycles)
///   Quick Mix       −8 −4    (Hip-Hop, Pop, open format: 4/8-bar phrasing)
///   Custom          user-defined, e.g. "32,16,8"
///   Auto            picks one of the above from the track's genre
///
/// Layout (hot cue pads, CDJ/controller-friendly names, colours):
///   A B C  = Drop 1 group — [IN -16]  [IN -8]  [DROP 1]   orange / red-orange
///   D E F  = Drop 2 group — [IN2 -16] [IN2 -8] [DROP 2]   purple / cyan
///   G      = [OUT] mix-out (last drop + 32 bars)          red
///   H      = free for loops
/// Drop 2's countdowns say "IN2" so a CDJ screen never shows two identical labels.
/// With "countdowns as memory cues" the countdowns take no pad (A B D E stay free, the drops keep
/// C and F so every track has the same pad layout); CDJs count down to the next memory cue anyway.
///
/// Placing a drop by hand (<see cref="PlaceDrop"/>) does everything else: numbers the drops by
/// position, lays out their countdowns, keeps [OUT] after the last drop and removes the analysis'
/// auto cues. A countdown belongs to a drop while it sits exactly its stated bars before it, so
/// dragging a drop moves its countdowns along; one moved or renamed by hand stays put.
/// </summary>
public static class DropCountdownCues
{
    public const string Off = "Off";
    public const string Auto = "Auto";
    public const string DnB = "DnB / Bass (−16 −8)";
    public const string LongBlend = "Long Blend / House (−32 −16)";
    public const string QuickMix = "Quick Mix / Hip-Hop (−8 −4)";
    public const string Custom = "Custom";
    public const string DefaultCustomBars = "32,16,8";

    /// <summary>Choices offered in the editors and Settings (valid AppConfig.DropCountdownMode values).</summary>
    public static IReadOnlyList<string> Modes { get; } = new[] { Auto, DnB, LongBlend, QuickMix, Custom, Off };

    public const string OutName = "[OUT]";
    public static string DropName(int number) => $"[DROP {number}]";
    /// <summary>"[IN -16]" before Drop 1, "[IN2 -16]" before Drop 2 (and so on).</summary>
    public static string CountdownName(int bars, int dropNumber = 1) =>
        dropNumber <= 1 ? $"[IN -{bars}]" : $"[IN{dropNumber} -{bars}]";
    /// <summary>"[D1 +16]" after Drop 1, "[D2 +16]" after Drop 2 (memory cues).</summary>
    public static string PostDropName(int bars, int dropNumber = 1) =>
        $"[D{Math.Max(1, dropNumber)} +{bars}]";

    public const int OutPad = 6;          // G
    public const string OutColor = "#FF0000";

    /// <summary>Default bars after the last drop where [OUT] sits (the end of its main section).</summary>
    public const int OutBarsAfterLastDrop = 32;

    /// <summary>Presets for [OUT] bars after the last drop.</summary>
    public static IReadOnlyList<int> OutBarsPresets { get; } = new[] { 16, 32, 48, 64 };

    // ── Templates ───────────────────────────────────────────────────────────────────────────

    /// <summary>Maps settings from earlier versions ("32,16,8", "16,8", …) to Custom with those
    /// bars, and unknown values to Auto.</summary>
    public static (string Mode, string CustomBars) Normalize(string? mode, string? customBars)
    {
        string custom = string.IsNullOrWhiteSpace(customBars) ? DefaultCustomBars : customBars.Trim();
        if (string.IsNullOrWhiteSpace(mode)) return (Auto, custom);
        if (Modes.Contains(mode)) return (mode, custom);
        if (ParseBars(mode).Length > 0) return (Custom, mode.Trim());
        return (Auto, custom);
    }

    /// <summary>Bars before the drop for <paramref name="mode"/>, largest first.</summary>
    public static IReadOnlyList<int> ResolveBars(string? mode, string? genre, double bpm, string? customBars = null)
    {
        var (m, custom) = Normalize(mode, customBars);
        return m switch
        {
            Off => Array.Empty<int>(),
            DnB => new[] { 16, 8 },
            LongBlend => new[] { 32, 16 },
            QuickMix => new[] { 8, 4 },
            Custom => ParseBars(custom),
            _ => ResolveBars(AutoTemplate(genre, bpm), genre, bpm),
        };
    }

    /// <summary>The template "Auto" picks for a genre (and for the tempo when the genre is unknown).</summary>
    public static string AutoTemplate(string? genre, double bpm)
    {
        string g = (genre ?? string.Empty).ToLowerInvariant();
        if (Regex.IsMatch(g, @"hip[\s-]?hop|\brap\b|r&b|\brnb\b|\bpop\b|reggaeton|dancehall|afrobeat|open[\s-]?format"))
            return QuickMix;
        if (g.Contains("hardstyle") || g.Contains("hardcore") || g.Contains("hard dance")
            || (g.Contains("techno") && !g.Contains("tech house")))
            return DnB;
        return GenreFamilyClassifier.Classify(genre, (float)bpm).Family == GenreFamily.FourOnTheFloor ? LongBlend : DnB;
    }

    /// <summary>Parses optional comma-separated bar offsets after each drop (e.g. "16,32"), smallest first.</summary>
    public static IReadOnlyList<int> ParsePostDropBars(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<int>()
            : text.Split(new[] { ',', ' ', '/', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => int.TryParse(p.TrimStart('+', '-', '−'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
                .Where(n => n is > 0 and <= 128)
                .Distinct()
                .OrderBy(n => n)
                .ToArray();

    private static int[] ParseBars(string text) => text
        .Split(new[] { ',', ' ', '/', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => int.TryParse(p.TrimStart('-', '−'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
        .Where(n => n is > 0 and <= 128)
        .Distinct()
        .OrderByDescending(n => n)
        .ToArray();

    // ── Layout ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Drop number from "[DROP 2]" or the older "Drop 2" (optionally with a suffix such as " ✓AI").</summary>
    public static int? DropNumber(string? name)
    {
        var m = Regex.Match(name ?? string.Empty, @"^\[?DROP (\d+)\]?", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    public static string DropColor(int number) => number switch { 1 => "#FF4500", 2 => "#00CCFF", _ => "#FF0000" };
    public static string CountdownColor(int dropNumber) => dropNumber switch { 1 => "#FFA500", 2 => "#8800FF", _ => "#FF6600" };

    /// <summary>Hot cue pad of drop <paramref name="number"/> (C / F), or -1 (memory cue) beyond Drop 2.</summary>
    public static int DropPad(int number) => number switch { 1 => 2, 2 => 5, _ => -1 };

    /// <summary>
    /// A drop, its pre-drop countdowns, and optional post-drop memory cues laid out: names, pads
    /// and colours. Countdowns before the track start and post-drop cues past track end are skipped.
    /// The two countdowns closest to the drop get the group's pads (A B / D E); further ones are
    /// memory cues — all of them with <paramref name="countdownsAsMemoryCues"/>. Post-drop cues
    /// ([D1 +16], …) are always memory cues (<c>SlotIndex = -1</c>).
    /// </summary>
    public static List<DropGroupCue> Layout(int dropNumber, double dropTime, IReadOnlyList<int> bars, double bpm,
        bool countdownsAsMemoryCues = false, IReadOnlyList<int>? postDropBars = null, double duration = 0)
    {
        var group = new List<DropGroupCue>();
        double bar = bpm > 0 ? 240.0 / bpm : 0;
        int dropPad = DropPad(dropNumber);
        var closestFirst = bars.Distinct().OrderBy(b => b).ToList();
        for (int i = 0; i < closestFirst.Count && bar > 0; i++)
        {
            double t = dropTime - closestFirst[i] * bar;
            if (t < -1e-6) continue;
            int pad = !countdownsAsMemoryCues && dropPad >= 0 && i < 2 ? dropPad - 1 - i : -1;
            group.Add(new DropGroupCue(Math.Max(0, t), CountdownName(closestFirst[i], dropNumber), false, pad, CountdownColor(dropNumber), closestFirst[i]));
        }
        group.Add(new DropGroupCue(dropTime, DropName(dropNumber), true, dropPad, DropColor(dropNumber), 0));
        if (postDropBars is { Count: > 0 } && bar > 0)
        {
            foreach (int b in postDropBars.Where(x => x is > 0 and <= 128).Distinct().OrderBy(x => x))
            {
                double t = dropTime + b * bar;
                if (duration > 0 && t >= duration - 1e-6) continue;
                group.Add(new DropGroupCue(t, PostDropName(b, dropNumber), false, -1, CountdownColor(dropNumber), -b));
            }
        }
        return group.OrderBy(c => c.Timestamp).ToList();
    }

    /// <summary>Where [OUT] goes: <paramref name="outBarsAfterLastDrop"/> bars after the last drop
    /// on the bar grid, leaving at least 16 bars to mix out; null when the track is too short.</summary>
    public static double? OutTime(double lastDrop, double bpm, double downbeat, double duration,
        int outBarsAfterLastDrop = OutBarsAfterLastDrop)
    {
        if (bpm <= 0) return null;
        int outBars = Math.Clamp(outBarsAfterLastDrop, 4, 128);
        double bar = 240.0 / bpm;
        double t = lastDrop + outBars * bar;
        if (duration > 0)
        {
            double latest = downbeat + Math.Floor((duration - 16 * bar - downbeat) / bar) * bar;
            t = Math.Min(t, latest);
        }
        t = downbeat + Math.Round((t - downbeat) / bar) * bar;
        return t > lastDrop + 4 * bar && (duration <= 0 || t < duration) ? t : null;
    }

    // ── Linking ─────────────────────────────────────────────────────────────────────────────

    private static readonly Regex CountdownPattern = new(@"^(?:\[IN(?:\d+)? -(\d+)\]|(\d+) Bars to .+)$", RegexOptions.Compiled);
    private static readonly Regex PostDropPattern = new(@"^\[D\d+ \+(\d+)\]$", RegexOptions.Compiled);

    /// <summary>Bars-before-drop a countdown name states ("[IN -16]", "[IN2 -16]", or the older "16 Bars to Drop 1").</summary>
    public static int? CountdownBars(string? name)
    {
        var m = CountdownPattern.Match(name ?? string.Empty);
        if (!m.Success) return null;
        return int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>Bars-after-drop a post-drop cue name states ("[D1 +16]", "[D2 +32]").</summary>
    public static int? PostDropBars(string? name)
    {
        var m = PostDropPattern.Match(name ?? string.Empty);
        if (!m.Success) return null;
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>True when <paramref name="cue"/> is a countdown sitting exactly its stated number of
    /// bars before a drop at <paramref name="dropTime"/>.</summary>
    public static bool IsCountdownFor(OrbitCue cue, double dropTime, double bpm)
    {
        if (cue.Role != CueRole.Build || bpm <= 0 || CountdownBars(cue.Name) is not { } n) return false;
        double bar = 240.0 / bpm;
        return Math.Abs(cue.Timestamp - Math.Max(0, dropTime - n * bar)) <= bar / 8;
    }

    /// <summary>True when <paramref name="cue"/> is a post-drop marker sitting exactly its stated
    /// number of bars after a drop at <paramref name="dropTime"/>.</summary>
    public static bool IsPostDropFor(OrbitCue cue, double dropTime, double bpm)
    {
        if (cue.IsLoop || bpm <= 0 || PostDropBars(cue.Name) is not { } n) return false;
        double bar = 240.0 / bpm;
        return Math.Abs(cue.Timestamp - (dropTime + n * bar)) <= bar / 8;
    }

    /// <summary>
    /// Rebuilds <paramref name="drop"/>'s countdowns (and optional post-drop memory cues) for its
    /// current position (removing the ones linked to it at <paramref name="previousDropTime"/> when
    /// it just moved). A cue holding one of the group's pads becomes a memory cue. With no bars
    /// (template Off) and no post-drop rules, or no tempo, the list is returned unchanged.
    /// </summary>
    public static List<OrbitCue> Rebuild(IEnumerable<OrbitCue> cues, OrbitCue drop, IReadOnlyList<int> bars, double bpm,
        double? previousDropTime = null, bool countdownsAsMemoryCues = false,
        IReadOnlyList<int>? postDropBars = null, double duration = 0)
    {
        var list = cues.ToList();
        if (bpm <= 0 || drop.Role != CueRole.Drop) return list;
        if (bars.Count == 0 && postDropBars == null) return list;

        double oldTime = previousDropTime ?? drop.Timestamp;
        if (bars.Count > 0)
            list.RemoveAll(c => c != drop && (IsCountdownFor(c, oldTime, bpm) || IsCountdownFor(c, drop.Timestamp, bpm)));
        if (postDropBars != null)
            list.RemoveAll(c => c != drop && (IsPostDropFor(c, oldTime, bpm) || IsPostDropFor(c, drop.Timestamp, bpm)));

        int number = DropNumber(drop.Name) ?? NumberAmongDrops(list, drop);
        foreach (var spec in Layout(number, drop.Timestamp, bars, bpm, countdownsAsMemoryCues, postDropBars, duration).Where(s => !s.IsDrop))
        {
            if (spec.SlotIndex >= 0) FreePad(list, spec.SlotIndex, drop);
            list.Add(new OrbitCue
            {
                Timestamp = spec.Timestamp,
                Name = spec.Name,
                Role = spec.BarsBefore > 0 ? CueRole.Build : CueRole.Custom,
                Color = spec.Color,
                Source = CueSource.User,
                SlotIndex = spec.SlotIndex,
                Confidence = 1.0,
            });
        }
        return list.OrderBy(c => c.Timestamp).ToList();
    }

    /// <summary>
    /// The one-click drop: puts a drop at <paramref name="time"/> and does the rest.
    /// <list type="bullet">
    /// <item>With a <paramref name="number"/> (Drop 1 / Drop 2 buttons, keys 1 / 2), that drop is set here.</item>
    /// <item>Without one, a drop within 8 bars moves here; otherwise a second drop is added. With two drops
    /// already, only one ORBIT guessed (<see cref="OrbitCue.IsDetectedDrop"/> or an auto cue) gives way. When you
    /// set both yourself, nothing changes: ask which one first (<see cref="BothDropsAreYours"/>).</item>
    /// <item>The other drop always stays where it is.</item>
    /// <item>A cue already on that beat becomes the drop instead of a duplicate.</item>
    /// <item>The analysis' other auto cues stay exactly as they are, except the build-in cues of a drop that moves.</item>
    /// <item>Drops are numbered by position (earliest = Drop 1) unless a number was given, and each
    /// gets its name, colour, pad and countdowns from <paramref name="bars"/>.</item>
    /// <item>[OUT] (pad G) follows the last drop, unless you moved or renamed it yourself.</item>
    /// </list>
    /// </summary>
    public static List<OrbitCue> PlaceDrop(IEnumerable<OrbitCue> cues, double time, int? number,
        IReadOnlyList<int> bars, double bpm, double downbeat, double duration, out OrbitCue drop,
        bool countdownsAsMemoryCues = false,
        int outBarsAfterLastDrop = OutBarsAfterLastDrop,
        IReadOnlyList<int>? postDropBars = null)
    {
        var list = cues.ToList();
        double bar = bpm > 0 ? 240.0 / bpm : 1;
        double? outBefore = CurrentOutTime(list, bpm, downbeat, duration, outBarsAfterLastDrop);
        var drops = Drops(list);
        var numbers = drops.ToDictionary(d => d, d => DropNumber(d.Name) ?? drops.IndexOf(d) + 1);
        var nearestFirst = drops.OrderBy(d => Math.Abs(d.Timestamp - time)).ToList();

        OrbitCue? target;
        if (number is { } n)
        {
            target = drops.FirstOrDefault(d => numbers[d] == n)
                     ?? nearestFirst.FirstOrDefault(d => Math.Abs(d.Timestamp - time) <= bar / 8);
        }
        else
        {
            target = nearestFirst.FirstOrDefault(d => Math.Abs(d.Timestamp - time) <= 8 * bar);
            if (target == null && drops.Count >= 2)
            {
                target = nearestFirst.FirstOrDefault(IsGuess);
                if (target == null) { drop = nearestFirst[0]; return list; }
            }
        }

        if (target != null)
        {
            list = RemoveFor(list, target.Timestamp, bpm);
            target.Timestamp = time;
        }
        else
        {
            target = list.FirstOrDefault(c => !c.IsLoop && c.Role != CueRole.Drop && Math.Abs(c.Timestamp - time) <= bar / 8);
            if (target == null)
            {
                target = new OrbitCue { Timestamp = time, Confidence = 1.0 };
                list.Add(target);
            }
            else target.Timestamp = time;
        }
        target.Role = CueRole.Drop;
        target.Source = CueSource.User;
        target.IsDetectedDrop = false;
        target.IsLoop = false;
        drop = target;

        if (number is { } forced)
        {
            // The drop that had this number already moved here; one on the same beat can't have it as well.
            foreach (var other in Drops(list).Where(d => d != target && Math.Abs(d.Timestamp - time) <= bar / 8).ToList())
                list.Remove(other);
            foreach (var d in Drops(list))
            {
                int own = d == target ? forced : numbers[d];
                if ((own <= 2 && !IsUntouched(d, own)) || d == target) list = Relabel(list, d, own, bars, bpm, countdownsAsMemoryCues, postDropBars, duration);
            }
        }
        else
        {
            int i = 0;
            foreach (var d in Drops(list))
                if (!IsUntouched(d, ++i)) list = Relabel(list, d, i, bars, bpm, countdownsAsMemoryCues, postDropBars, duration);
        }

        return UpdateOut(list, outBefore, bpm, downbeat, duration, outBarsAfterLastDrop);
    }

    /// <summary>An analysis drop that keeps its number: its own cues are left alone too.</summary>
    private static bool IsUntouched(OrbitCue drop, int number) =>
        drop.Source == CueSource.Auto && DropNumber(drop.Name) == number;

    /// <summary>
    /// An analysis drop was moved from <paramref name="from"/>: the cues around it move along with it, at the
    /// distances they had, and become yours. One that would fall outside the track goes. Everything else stays.
    /// </summary>
    public static List<OrbitCue> MoveWithDrop(IEnumerable<OrbitCue> cues, OrbitCue drop, double from, double bpm, double duration)
    {
        var list = cues.ToList();
        double delta = drop.Timestamp - from;
        foreach (var cue in list.Where(c => c != drop && (IsCountdownFor(c, from, bpm) || IsPostDropFor(c, from, bpm))).ToList())
        {
            double at = cue.Timestamp + delta;
            if (at < 0 || (duration > 0 && at > duration)) { list.Remove(cue); continue; }
            cue.Timestamp = at;
            cue.Source = CueSource.User;
        }
        return list.OrderBy(c => c.Timestamp).ToList();
    }

    /// <summary>A drop you didn't place yourself.</summary>
    private static bool IsGuess(OrbitCue drop) => drop.IsDetectedDrop || drop.Source == CueSource.Auto;

    /// <summary>True when the track has two drops you set yourself and <paramref name="time"/> is near neither:
    /// placing a drop there without saying which one would cost you one of them.</summary>
    public static bool BothDropsAreYours(IEnumerable<OrbitCue> cues, double time, double bpm)
    {
        var drops = Drops(cues);
        double bar = bpm > 0 ? 240.0 / bpm : 1;
        return drops.Count >= 2 && !drops.Any(IsGuess) && drops.All(d => Math.Abs(d.Timestamp - time) > 8 * bar);
    }

    /// <summary>After a drop was moved or deleted (or rules changed): rebuilds the build-in and
    /// post-drop cues of every drop (names, colours and pads of your drops are left as they are)
    /// and moves [OUT] with the last drop. With <paramref name="onlyYours"/> the cues around the analysis' own
    /// drops stay as they are; a rule change rebuilds those as well.</summary>
    public static List<OrbitCue> Refresh(IEnumerable<OrbitCue> cues, IReadOnlyList<int> bars, double bpm, double downbeat,
        double duration, double? outBefore, bool countdownsAsMemoryCues = false,
        int outBarsAfterLastDrop = OutBarsAfterLastDrop,
        IReadOnlyList<int>? postDropBars = null, bool onlyYours = false)
    {
        var list = cues.ToList();
        foreach (var d in Drops(list).Where(d => !onlyYours || d.Source != CueSource.Auto))
            list = Rebuild(list, d, bars, bpm, countdownsAsMemoryCues: countdownsAsMemoryCues, postDropBars: postDropBars, duration: duration);
        return UpdateOut(list, outBefore, bpm, downbeat, duration, outBarsAfterLastDrop);
    }

    /// <summary>Where [OUT] would be for the current drops (to tell later whether it was moved by hand).</summary>
    public static double? CurrentOutTime(IEnumerable<OrbitCue> cues, double bpm, double downbeat, double duration,
        int outBarsAfterLastDrop = OutBarsAfterLastDrop)
    {
        var last = Drops(cues).LastOrDefault();
        return last == null ? null : OutTime(last.Timestamp, bpm, downbeat, duration, outBarsAfterLastDrop);
    }

    private static List<OrbitCue> Relabel(List<OrbitCue> list, OrbitCue drop, int number, IReadOnlyList<int> bars, double bpm,
        bool countdownsAsMemoryCues, IReadOnlyList<int>? postDropBars, double duration)
    {
        drop.Name = DropName(number);
        drop.Color = DropColor(number);
        int pad = DropPad(number);
        if (pad >= 0) FreePad(list, pad, drop);
        drop.SlotIndex = pad;
        return Rebuild(list, drop, bars, bpm, countdownsAsMemoryCues: countdownsAsMemoryCues, postDropBars: postDropBars, duration: duration);
    }

    /// <summary>True for the cues this layout owns by name: drops, countdowns, post-drop cues and [OUT].</summary>
    public static bool IsLayoutCue(string? name) =>
        DropNumber(name) != null || CountdownBars(name) != null || PostDropBars(name) != null || name == OutName;

    /// <summary>[OUT] moves with the last drop while it's still where the drops put it; a missing one
    /// is created; one you moved or renamed is left alone.</summary>
    public static List<OrbitCue> MoveOut(List<OrbitCue> list, double? outBefore, double bpm, double downbeat, double duration,
        int outBarsAfterLastDrop = OutBarsAfterLastDrop) => UpdateOut(list, outBefore, bpm, downbeat, duration, outBarsAfterLastDrop);

    private static List<OrbitCue> UpdateOut(List<OrbitCue> list, double? outBefore, double bpm, double downbeat, double duration,
        int outBarsAfterLastDrop = OutBarsAfterLastDrop)
    {
        var target = CurrentOutTime(list, bpm, downbeat, duration, outBarsAfterLastDrop);
        double tolerance = bpm > 0 ? 30.0 / bpm : 0.1;
        var existing = list.FirstOrDefault(c => c.Name == OutName && !c.IsLoop);
        if (target == null)
        {
            // No drops left: an [OUT] the drops placed goes with them.
            if (existing != null && outBefore is { } was && Math.Abs(existing.Timestamp - was) <= tolerance) list.Remove(existing);
            return list;
        }
        if (existing == null)
        {
            FreePad(list, OutPad, null);
            list.Add(new OrbitCue
            {
                Timestamp = target.Value, Name = OutName, Role = CueRole.Outro, Color = OutColor,
                Source = CueSource.User, SlotIndex = OutPad, Confidence = 1.0,
            });
        }
        else if (outBefore is { } before && Math.Abs(existing.Timestamp - before) <= tolerance)
        {
            existing.Timestamp = target.Value;
        }
        return list.OrderBy(c => c.Timestamp).ToList();
    }

    private static List<OrbitCue> Drops(IEnumerable<OrbitCue> cues) =>
        cues.Where(c => c.Role == CueRole.Drop && !c.IsLoop).OrderBy(c => c.Timestamp).ToList();

    private static void FreePad(List<OrbitCue> list, int pad, OrbitCue? owner)
    {
        foreach (var other in list.Where(c => c != owner && !c.IsLoop && c.SlotIndex == pad)) other.SlotIndex = -1;
    }

    private static int NumberAmongDrops(IEnumerable<OrbitCue> cues, OrbitCue drop)
    {
        int i = Drops(cues).IndexOf(drop);
        return i >= 0 ? i + 1 : 1;
    }

    /// <summary>Removes the countdowns and post-drop cues of a drop at <paramref name="dropTime"/> (when it's deleted, moved or stops being a drop).</summary>
    public static List<OrbitCue> RemoveFor(IEnumerable<OrbitCue> cues, double dropTime, double bpm) =>
        cues.Where(c => !IsCountdownFor(c, dropTime, bpm) && !IsPostDropFor(c, dropTime, bpm)).ToList();

    /// <summary>
    /// Detects a clear 2nd drop after the user manually places Drop 1 (e.g. DnB arrangement:
    /// Drop 1 -> Breakdown -> Drop 2). Checks structural phrase segments first; when phrases are
    /// absent or don't label a 2nd drop, falls back to the stored <paramref name="energyCurve"/>
    /// looking for a clear breakdown valley followed by a sustained return to Drop 1's energy level.
    /// Always snaps to the bar grid and returns null rather than guessing on flat tracks.
    /// </summary>
    public static double? DetectSecondDrop(
        double firstDropSeconds,
        IReadOnlyList<PhraseSegment>? phrases,
        double bpm,
        double downbeat,
        double duration,
        IReadOnlyList<float>? energyCurve = null)
    {
        if (bpm <= 0) return null;

        double bar = 240.0 / bpm;
        double minAfterBreakdown = firstDropSeconds + 24.0 * bar;
        double minWithoutBreakdown = firstDropSeconds + 32.0 * bar;
        double maxDropTime = duration > 0 ? duration - 8.0 * bar : double.MaxValue;

        if (phrases != null && phrases.Count > 0)
        {
            bool sawBreakAfterFirstDrop = false;
            double? fallbackDrop = null;

            foreach (var p in phrases.OrderBy(seg => seg.Start))
            {
                if (p.Start <= firstDropSeconds + 4.0 * bar) continue;
                if (p.Start >= maxDropTime) break;

                string label = p.Label ?? string.Empty;
                bool isBreakOrBuild =
                    label.Contains("Breakdown", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Bridge", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Build", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Verse", StringComparison.OrdinalIgnoreCase);

                if (isBreakOrBuild)
                {
                    sawBreakAfterFirstDrop = true;
                    continue;
                }

                bool isDrop =
                    label.Contains("Drop", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Chorus", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Climax", StringComparison.OrdinalIgnoreCase);

                if (!isDrop) continue;

                if (sawBreakAfterFirstDrop && p.Start >= minAfterBreakdown)
                {
                    return SnapToBar(p.Start, bar, downbeat, duration);
                }

                if (fallbackDrop == null && p.Start >= minWithoutBreakdown)
                {
                    fallbackDrop = SnapToBar(p.Start, bar, downbeat, duration);
                }
            }

            if (fallbackDrop != null) return fallbackDrop;
        }

        if (energyCurve is { Count: >= 32 } && duration > 0)
            return DetectSecondDropFromEnergyCurve(firstDropSeconds, energyCurve, bar, downbeat, duration);

        return null;
    }

    private static double? DetectSecondDropFromEnergyCurve(
        double firstDropSeconds,
        IReadOnlyList<float> curve,
        double bar,
        double downbeat,
        double duration)
    {
        int n = curve.Count;
        double step = duration / n;
        if (step <= 0) return null;

        int IndexOf(double seconds) => Math.Clamp((int)Math.Floor(seconds / step), 0, n - 1);

        // Reference Drop 1 energy: mean over the 16 bars following Drop 1.
        int d1Start = IndexOf(firstDropSeconds);
        int d1End = IndexOf(Math.Min(duration, firstDropSeconds + 16.0 * bar));
        if (d1End <= d1Start) return null;

        double drop1Sum = 0;
        for (int i = d1Start; i <= d1End; i++) drop1Sum += curve[i];
        double drop1Energy = drop1Sum / (d1End - d1Start + 1);
        if (drop1Energy < 0.1) return null;

        double valleyThreshold = drop1Energy * 0.60;
        double deepValleyThreshold = drop1Energy * 0.50;
        double returnThreshold = drop1Energy * 0.75;

        int minValleySamples = Math.Max(2, (int)Math.Round(4.0 * bar / step));
        int sustainSamples = Math.Max(2, (int)Math.Round(8.0 * bar / step));

        int searchStart = IndexOf(firstDropSeconds + 16.0 * bar);
        int minReturnIdx = IndexOf(firstDropSeconds + 24.0 * bar);
        int searchEnd = IndexOf(duration - 16.0 * bar);
        if (searchEnd <= minReturnIdx) return null;

        int lowRun = 0;
        bool sawDeepDip = false;
        bool sawBreakdown = false;

        for (int i = searchStart; i <= searchEnd; i++)
        {
            float e = curve[i];
            if (e <= valleyThreshold)
            {
                lowRun++;
                if (e <= deepValleyThreshold) sawDeepDip = true;
                if (lowRun >= minValleySamples && sawDeepDip) sawBreakdown = true;
                continue;
            }

            if (sawBreakdown && i >= minReturnIdx && e >= returnThreshold)
            {
                // Confirm sustained high energy over the next 8 bars (not a brief build snare/riser).
                int sustainEnd = Math.Min(n - 1, i + sustainSamples);
                double sustainSum = 0;
                for (int j = i; j <= sustainEnd; j++) sustainSum += curve[j];
                double sustainMean = sustainSum / (sustainEnd - i + 1);

                if (sustainMean >= returnThreshold)
                {
                    double rawTime = i * step;
                    return SnapToBar(rawTime, bar, downbeat, duration);
                }
            }

            // Reset partial low run if energy bounced back before a real breakdown formed.
            if (!sawBreakdown)
            {
                lowRun = 0;
                sawDeepDip = false;
            }
        }

        return null;
    }

    private static double SnapToBar(double seconds, double bar, double downbeat, double duration)
    {
        double snapped = downbeat + Math.Round((seconds - downbeat) / bar) * bar;
        return duration > 0 ? Math.Clamp(snapped, 0, duration) : Math.Max(0, snapped);
    }
}
