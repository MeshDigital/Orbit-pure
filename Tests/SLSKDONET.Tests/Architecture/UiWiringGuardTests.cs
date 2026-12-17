using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// Ratchet guards against "placebo" UI: buttons that do nothing, Command bindings that point
/// at members the view model doesn't have, and exceptions swallowed by empty catch blocks.
/// Each ratchet constant is the count when the guard was introduced; it may only go down.
/// </summary>
public class UiWiringGuardTests
{
    /// <summary>
    /// Buttons / RepeatButtons / MenuItems / ToggleButtons in Views/**/*.axaml with no Command,
    /// Click, Flyout, IsChecked binding or code-behind hookup. RATCHET: may only go down.
    /// </summary>
    private const int MaxUnwiredControls = 0;

    /// <summary>
    /// Command="{Binding Foo}" bindings whose resolvable x:DataType has no member producing Foo
    /// (property or [RelayCommand]-generated FooCommand). These are dead buttons.
    /// RATCHET: may only go down.
    /// </summary>
    private const int MaxMissingBoundCommands = 0;

    /// <summary>
    /// Empty (or comment-only) catch blocks in ViewModels/, Services/ and Engine/.
    /// A catch whose body is a comment starting with "// intentional:" is exempt, so document
    /// genuine best-effort cases that way. RATCHET: may only go down.
    /// </summary>
    private const int MaxSilentCatches = 93;

    private static readonly HashSet<string> ClickableElements = new(StringComparer.Ordinal)
        { "Button", "RepeatButton", "MenuItem", "ToggleButton" };

    private static readonly HashSet<string> TemplateScopes = new(StringComparer.Ordinal)
        { "Style", "ControlTheme", "ControlTemplate", "Setter" };

    private static readonly HashSet<string> WiringAttributes = new(StringComparer.Ordinal)
        { "Command", "Click", "Flyout", "PointerPressed", "PointerReleased", "Tapped", "DoubleTapped", "ItemsSource" };

    private const string XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>
    /// A window that is its own DataContext must create its commands first. A button reads a get-only
    /// command once, so "DataContext = this" above the assignments leaves every button dead: the error
    /// window's Open logs, Clear all and Close were (found 2026-12-16).
    /// </summary>
    [Fact]
    public void ViewsThatAreTheirOwnDataContext_CreateTheirCommandsFirst()
    {
        var offenders = new List<string>();
        foreach (var file in RepoGuard.ViewAxamlFiles().Select(f => f + ".cs").Where(File.Exists))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, @"\bDataContext\s*=\s*this\s*;(?<rest>.*?)\n    \}", RegexOptions.Singleline))
                if (Regex.Match(m.Groups["rest"].Value, @"^\s*(this\.)?(?<name>\w+Command)\s*=[^=]", RegexOptions.Multiline) is { Success: true } late)
                    offenders.Add($"{Path.GetFileName(file)}: {late.Groups["name"].Value} is created after DataContext = this");
        }
        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    // ───────────────────────────── Placebo buttons ─────────────────────────────

    [Fact]
    public void UnwiredClickableControls_OnlyGoDown()
    {
        var unwired = FindUnwiredControls();
        var report = string.Join("\n  ", unwired.Take(40));
        Assert.True(unwired.Count <= MaxUnwiredControls,
            $"Unwired clickable controls rose to {unwired.Count} (ratchet max {MaxUnwiredControls}). " +
            $"Give each a Command/Click/Flyout, or remove it. First 40:\n  {report}");
    }

    internal static List<string> FindUnwiredControls()
    {
        var results = new List<string>();
        foreach (var file in RepoGuard.ViewAxamlFiles().OrderBy(f => f, StringComparer.Ordinal))
        {
            var doc = LoadXaml(file);
            if (doc == null) continue;
            var axamlText = File.ReadAllText(file);
            var codeBehindPath = file + ".cs";
            var codeBehind = File.Exists(codeBehindPath) ? File.ReadAllText(codeBehindPath) : string.Empty;

            foreach (var el in doc.Descendants())
            {
                if (!ClickableElements.Contains(el.Name.LocalName)) continue;
                if (el.Ancestors().Any(a => TemplateScopes.Contains(a.Name.LocalName))) continue;
                if (IsWired(el, axamlText, codeBehind)) continue;

                var line = ((IXmlLineInfo)el).LineNumber;
                var label = Attr(el, "Content") ?? Attr(el, "Header") ?? Attr(el, "ToolTip.Tip")
                            ?? Attr(el, "Name") ?? (string?)el.Attribute(XName.Get("Name", XamlNs)) ?? "";
                results.Add($"{RepoGuard.Rel(file)}:{line}  <{el.Name.LocalName}> {Trim(label)}");
            }
        }
        return results;
    }

    private static bool IsWired(XElement el, string axamlText, string codeBehind)
    {
        foreach (var a in el.Attributes())
        {
            var name = a.Name.LocalName;
            if (WiringAttributes.Contains(name)) return true;
            if (name == "IsChecked" && a.Value.Contains("Binding", StringComparison.Ordinal)) return true;
            if (name == "IsHitTestVisible" && a.Value == "False") return true; // purely decorative
        }

        foreach (var child in el.Elements())
        {
            var n = child.Name.LocalName;
            if (n.EndsWith(".Flyout", StringComparison.Ordinal) ||
                n.EndsWith(".ContextFlyout", StringComparison.Ordinal) ||
                n.EndsWith(".ContextMenu", StringComparison.Ordinal) ||
                n == "MenuItem" ||
                n.EndsWith("Interaction.Behaviors", StringComparison.Ordinal))
                return true;
        }

        // Routed Click handled on a container: <StackPanel Button.Click="...">
        if (el.Ancestors().Any(anc => anc.Attributes().Any(a => a.Name.LocalName.EndsWith(".Click", StringComparison.Ordinal))))
            return true;

        // x:Name only counts when something actually uses it for wiring.
        var xName = (string?)el.Attribute(XName.Get("Name", XamlNs)) ?? Attr(el, "Name");
        if (!string.IsNullOrEmpty(xName))
        {
            var n = Regex.Escape(xName);
            if (Regex.IsMatch(codeBehind, $@"\b{n}\s*\??\.\s*(Click|Command|AddHandler|IsCheckedChanged|Checked|Unchecked|PointerPressed|PointerReleased|Tapped)\b"))
                return true;
            foreach (Match m in Regex.Matches(codeBehind, $@"(?:(\w+)\s*=\s*(?:this\.)?FindControl<\w+>\(\s*""{n}""\s*\))|(?:FindControl<\w+>\(\s*""{n}""\s*\)\s*is\s+(?:\w+\s+|\{{\s*\}}\s*)(\w+))"))
            {
                var v = Regex.Escape(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                if (Regex.IsMatch(codeBehind, $@"\b{v}\s*\??\.\s*(Click|Command|AddHandler|IsCheckedChanged|Checked|Unchecked)\b"))
                    return true;
            }
            // A toggle whose IsChecked drives other elements: IsVisible="{Binding #MyToggle.IsChecked}"
            if (axamlText.Contains($"#{xName}.IsChecked", StringComparison.Ordinal) ||
                Regex.IsMatch(axamlText, $@"ElementName={n}\b[^}}]*IsChecked|IsChecked[^}}]*ElementName={n}\b"))
                return true;
        }

        return false;
    }

    // ───────────────────────────── Bound commands ─────────────────────────────

    private static readonly Regex CommandBindingRegex = new(
        @"^\{\s*(?:Compiled|Reflection)?Binding\s+(?:Path\s*=\s*)?([A-Za-z_]\w*)\s*(?:,|\})", RegexOptions.Compiled);

    [Fact]
    public void BoundCommands_ExistOnTheirDataType_OnlyGoDown()
    {
        var misses = FindMissingBoundCommands();
        var report = string.Join("\n  ", misses);
        Assert.True(misses.Count <= MaxMissingBoundCommands,
            $"Command bindings to members that don't exist on the x:DataType rose to {misses.Count} " +
            $"(ratchet max {MaxMissingBoundCommands}). Each is a dead button:\n  {report}");
    }

    internal static List<string> FindMissingBoundCommands()
    {
        var index = CSharpTypeIndex.Build();
        var misses = new List<string>();

        foreach (var file in RepoGuard.ViewAxamlFiles().OrderBy(f => f, StringComparer.Ordinal))
        {
            var doc = LoadXaml(file);
            if (doc == null) continue;

            foreach (var el in doc.Descendants())
            {
                var cmd = el.Attributes().FirstOrDefault(a => a.Name.LocalName == "Command");
                if (cmd == null) continue;
                var value = cmd.Value.Trim();
                if (value.Contains("ElementName", StringComparison.Ordinal) ||
                    value.Contains("RelativeSource", StringComparison.Ordinal) ||
                    value.Contains("Source=", StringComparison.Ordinal))
                    continue;
                var m = CommandBindingRegex.Match(value);
                if (!m.Success) continue;
                var member = m.Groups[1].Value;

                var dataType = ResolveDataType(el);
                if (dataType == null) continue;
                var (ns, typeName) = dataType.Value;
                var members = index.GetBindableMembers(ns, typeName);
                if (members == null || members.Contains(member)) continue;

                var line = ((IXmlLineInfo)cmd).LineNumber;
                misses.Add($"{RepoGuard.Rel(file)}:{line}  {typeName}.{member}");
            }
        }
        return misses;
    }

    /// <summary>Nearest x:DataType in scope, or null if the DataContext can't be determined statically.</summary>
    private static (string Ns, string Type)? ResolveDataType(XElement el)
    {
        for (var e = el; e != null; e = e.Parent)
        {
            var dt = e.Attribute(XName.Get("DataType", XamlNs));
            if (dt != null) return ParseTypeRef(e, dt.Value);
            if (e != el && TemplateScopes.Contains(e.Name.LocalName)) return null;
            if (e.Name.LocalName is "DataTemplate" or "TreeDataTemplate") return null; // template without x:DataType
            if (e.Attributes().Any(a => a.Name.LocalName == "DataContext")) return null;
        }
        return null;
    }

    private static (string Ns, string Type)? ParseTypeRef(XElement scope, string value)
    {
        value = value.Trim();
        if (value.StartsWith("{", StringComparison.Ordinal)) return null;
        var parts = value.Split(':');
        if (parts.Length != 2) return null;
        var nsUri = scope.GetNamespaceOfPrefix(parts[0])?.NamespaceName;
        if (nsUri == null) return null;
        string clrNs;
        if (nsUri.StartsWith("clr-namespace:", StringComparison.Ordinal)) clrNs = nsUri["clr-namespace:".Length..];
        else if (nsUri.StartsWith("using:", StringComparison.Ordinal)) clrNs = nsUri["using:".Length..];
        else return null;
        var semi = clrNs.IndexOf(';');
        if (semi >= 0) clrNs = clrNs[..semi];
        var typeName = parts[1];
        if (!Regex.IsMatch(typeName, @"^\w+$")) return null;
        return (clrNs.Trim(), typeName);
    }

    // ───────────────────────────── Silent catches ─────────────────────────────

    private static readonly Regex SilentCatchRegex = new(
        @"\bcatch\b[ \t\r\n]*(?:\([^)]*\))?[ \t\r\n]*(?:when[ \t]*\((?:[^()]|\([^()]*\))*\)[ \t\r\n]*)?\{(?<body>(?:[ \t\r\n]|//[^\n]*|/\*(?:(?!\*/).)*\*/)*)\}",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex IntentionalRegex = new(@"^\s*//\s*[Ii]ntentional:", RegexOptions.Compiled);

    [Fact]
    public void SilentCatchBlocks_OnlyGoDown()
    {
        var perFile = FindSilentCatches();
        var total = perFile.Sum(x => x.Count);
        var top = string.Join("\n  ", perFile.Take(20).Select(x => $"{x.Count,4}  {x.File}"));
        Assert.True(total <= MaxSilentCatches,
            $"Empty/comment-only catch blocks rose to {total} (ratchet max {MaxSilentCatches}). " +
            "Log the exception, or mark a genuine best-effort case with '// intentional: <why>'. " +
            $"Top files:\n  {top}");
    }

    internal static List<(string File, int Count)> FindSilentCatches()
    {
        var results = new List<(string File, int Count)>();
        foreach (var dir in new[] { "ViewModels", "Services", "Engine" })
        {
            var full = Path.Combine(RepoGuard.Root, dir);
            if (!Directory.Exists(full)) continue;
            foreach (var file in RepoGuard.EnumerateFiles(full, "*.cs", skipTestData: true))
            {
                var text = File.ReadAllText(file);
                var count = SilentCatchRegex.Matches(text)
                    .Count(m => !IntentionalRegex.IsMatch(m.Groups["body"].Value));
                if (count > 0) results.Add((RepoGuard.Rel(file), count));
            }
        }
        return results.OrderByDescending(x => x.Count).ThenBy(x => x.File, StringComparer.Ordinal).ToList();
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static XDocument? LoadXaml(string file)
    {
        try { return XDocument.Load(file, LoadOptions.SetLineInfo); }
        catch (XmlException) { return null; } // intentional: malformed XAML fails the real build instead
    }

    private static string? Attr(XElement el, string localName) =>
        el.Attributes().FirstOrDefault(a => a.Name.LocalName == localName)?.Value;

    private static string Trim(string s)
    {
        s = s.Replace('\n', ' ').Replace('\r', ' ');
        return s.Length > 70 ? s[..70] + "…" : s;
    }

    /// <summary>Very small textual index of C# types: simple name → (namespace, source text, base types).</summary>
    private sealed class CSharpTypeIndex
    {
        private readonly Dictionary<string, List<(string Ns, string Text, List<string> Bases)>> _types = new(StringComparer.Ordinal);

        private static readonly Regex NamespaceRegex = new(@"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex TypeDeclRegex = new(
            @"\b(?:class|record)\s+(\w+)(?:\s*<[^>{]*>)?(?:\s*\([^)]*\))?\s*(?::\s*([^{\n]+))?", RegexOptions.Compiled);

        public static CSharpTypeIndex Build()
        {
            var index = new CSharpTypeIndex();
            var root = RepoGuard.Root;
            foreach (var file in RepoGuard.EnumerateFiles(root, "*.cs", skipTestData: true))
            {
                var rel = RepoGuard.Rel(file);
                if (rel.StartsWith("Tests/", StringComparison.Ordinal) ||
                    rel.StartsWith("External/", StringComparison.Ordinal) ||
                    rel.StartsWith("artifacts/", StringComparison.Ordinal) ||
                    rel.StartsWith("Tools/", StringComparison.Ordinal) ||
                    RepoGuard.IsLegacy(file))
                    continue;
                var text = File.ReadAllText(file);
                var ns = NamespaceRegex.Match(text) is { Success: true } nm ? nm.Groups[1].Value : string.Empty;
                foreach (Match m in TypeDeclRegex.Matches(text))
                {
                    var bases = m.Groups[2].Success
                        ? m.Groups[2].Value.Split(',').Select(b => Regex.Replace(b, @"<.*$|\bwhere\b.*$", "").Trim())
                            .Select(b => b.Contains('.') ? b[(b.LastIndexOf('.') + 1)..] : b)
                            .Where(b => Regex.IsMatch(b, @"^\w+$")).ToList()
                        : new List<string>();
                    if (!index._types.TryGetValue(m.Groups[1].Value, out var list))
                        index._types[m.Groups[1].Value] = list = new();
                    list.Add((ns, text, bases));
                }
            }
            return index;
        }

        // Property: public ICommand Foo { get; } / public ReactiveCommand<...> Foo => ...
        // The accessor brace may also sit on the next line (public ICommand? Foo\n    { get => ... }).
        private static readonly Regex PropertyDeclRegex = new(
            @"\b(?:public|internal|protected)\b[^;\n{=()]*?\b(\w+)[ \t]*(?:\r?\n[ \t]*)?(?:\{|=>)", RegexOptions.Compiled);

        // CommunityToolkit [RelayCommand] on DoFoo / DoFooAsync / OnDoFoo → DoFooCommand
        private static readonly Regex RelayCommandRegex = new(
            @"\[RelayCommand[^\]]*\][^(;{]*?\b(\w+)[ \t]*\(", RegexOptions.Compiled);

        private readonly Dictionary<string, HashSet<string>> _memberCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _fileMemberCache = new(StringComparer.Ordinal);

        /// <summary>
        /// Bindable member names declared by the type (all partial files) and its known base
        /// classes, or null when the type isn't declared in this repo (framework type: skip).
        /// </summary>
        public HashSet<string>? GetBindableMembers(string ns, string typeName)
        {
            var cacheKey = ns + "." + typeName;
            if (_memberCache.TryGetValue(cacheKey, out var cached)) return cached;
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (!Collect(ns, typeName, set, new HashSet<string>(StringComparer.Ordinal))) return null;
            _memberCache[cacheKey] = set;
            return set;
        }

        private bool Collect(string? ns, string typeName, HashSet<string> into, HashSet<string> visited)
        {
            if (!visited.Add(typeName)) return true;
            if (!_types.TryGetValue(typeName, out var decls)) return false;
            var matching = ns == null ? decls : decls.Where(d => d.Ns == ns).ToList();
            if (matching.Count == 0) matching = decls;
            foreach (var d in matching.DistinctBy(d => d.Text))
            {
                into.UnionWith(MembersOf(d.Text));
                foreach (var b in d.Bases) Collect(null, b, into, visited);
            }
            return true;
        }

        private HashSet<string> MembersOf(string text)
        {
            if (_fileMemberCache.TryGetValue(text, out var cached)) return cached;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in PropertyDeclRegex.Matches(text)) set.Add(m.Groups[1].Value);
            foreach (Match m in RelayCommandRegex.Matches(text))
            {
                var method = m.Groups[1].Value;
                if (method.EndsWith("Async", StringComparison.Ordinal)) method = method[..^"Async".Length];
                set.Add(method + "Command");
                if (method.Length > 2 && method.StartsWith("On", StringComparison.Ordinal) && char.IsUpper(method[2]))
                    set.Add(method[2..] + "Command");
            }
            _fileMemberCache[text] = set;
            return set;
        }
    }

    // ─────────────────── EventBus & DI wiring guards (#792 / SW07) ───────────────────

    private static readonly IReadOnlyDictionary<string, string> AllowedPublishedWithoutSubscriber =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> AllowedSubscribedWithoutPublisher =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SLSKDONET.Models.PerformanceSessionRecordedEvent"] =
                "PerformanceAnalystAgent is intentionally unregistered in App.Composition.cs until rebuild plan P6.1.",
            ["SLSKDONET.Models.SetExportRequestedEvent"] =
                "ExportAgent is intentionally unregistered in App.Composition.cs until rebuild plan P5.1.",
        };

    // Short list of concrete DI registrations that have no consumer yet or are redundant with direct instantiation.
    // May only shrink (see #804 / SW19); every entry must explain why it is not requested via DI.
    private static readonly IReadOnlyDictionary<string, string> AllowedUnrequestedConcreteServices =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SLSKDONET.ViewModels.Workstation.CueEditorViewModel"] =
                "Instantiated directly in WorkstationDeckViewModel; retired Workstation (#689).",
        };

    // Public ICommand properties on ViewModels that are known-unwired for an explicit, tracked reason.
    // Must stay empty or shrink (#805 / SW20).
    private static readonly IReadOnlyDictionary<string, string> AllowedUnwiredCommands =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SLSKDONET.ViewModels.ConnectionViewModel.DisconnectCommand"] =
                "ConnectionViewModel.cs is modified in open PR #826 (#794 STOP gate); deferred until #826 merges.",
        };

    [Fact]
    public void PublishedEvents_HaveAtLeastOneSubscriber()
    {
        var wiring = AssemblyWiringIndex.Load();
        var publishedOnly = wiring.PublishedEvents
            .Except(wiring.SubscribedEvents, StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var unexpected = publishedOnly
            .Where(e => !AllowedPublishedWithoutSubscriber.ContainsKey(e))
            .ToList();
        var stale = AllowedPublishedWithoutSubscriber.Keys
            .Where(e => !publishedOnly.Contains(e, StringComparer.Ordinal))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.True(unexpected.Count == 0,
            "Events published with no GetEvent<T>() subscriber anywhere in ORBIT.dll (connect or delete them):\n  " +
            string.Join("\n  ", unexpected));
        Assert.True(stale.Count == 0,
            "Stale entries in AllowedPublishedWithoutSubscriber (now subscribed or removed — delete from allowlist):\n  " +
            string.Join("\n  ", stale));
    }

    [Fact]
    public void SubscribedEvents_HaveAtLeastOnePublisher()
    {
        var wiring = AssemblyWiringIndex.Load();
        var subscribedOnly = wiring.SubscribedEvents
            .Except(wiring.PublishedEvents, StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var unexpected = subscribedOnly
            .Where(e => !AllowedSubscribedWithoutPublisher.ContainsKey(e))
            .ToList();
        var stale = AllowedSubscribedWithoutPublisher.Keys
            .Where(e => !subscribedOnly.Contains(e, StringComparer.Ordinal))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.True(unexpected.Count == 0,
            "Events subscribed via GetEvent<T>() with no Publish<T>() anywhere in ORBIT.dll (wire or delete them):\n  " +
            string.Join("\n  ", unexpected));
        Assert.True(stale.Count == 0,
            "Stale entries in AllowedSubscribedWithoutPublisher (now published or removed — delete from allowlist):\n  " +
            string.Join("\n  ", stale));
    }

    [Fact]
    public void RegisteredConcreteServices_AreRequestedSomewhere()
    {
        var wiring = AssemblyWiringIndex.Load();
        var unrequested = wiring.RegisteredConcreteServices
            .Where(s => !wiring.IsConcreteServiceRequested(s))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var unexpected = unrequested
            .Where(s => !AllowedUnrequestedConcreteServices.ContainsKey(s))
            .ToList();
        var stale = AllowedUnrequestedConcreteServices.Keys
            .Where(s => !unrequested.Contains(s, StringComparer.Ordinal))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.True(unexpected.Count == 0,
            "Concrete services registered in DI with no constructor parameter, GetService/GetRequiredService<T>(), or typeof(T) resolution " +
            "(resolve them on startup / from callers, or remove dead registrations):\n  " +
            string.Join("\n  ", unexpected));
        Assert.True(stale.Count == 0,
            "Stale entries in AllowedUnrequestedConcreteServices (now requested or removed — delete from allowlist):\n  " +
            string.Join("\n  ", stale));
    }

    [Fact]
    public void PublicViewModelCommands_AreReferencedInViewsOrCode()
    {
        var axamlTexts = RepoGuard.EnumerateFiles(RepoGuard.Root, "*.axaml", skipTestData: true)
            .Where(f => !RepoGuard.IsLegacy(f) &&
                        !RepoGuard.Rel(f).Contains("/Workstation", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText)
            .ToList();

        var prodCsLines = RepoGuard.EnumerateFiles(RepoGuard.Root, "*.cs", skipTestData: true)
            .Where(f =>
            {
                var rel = RepoGuard.Rel(f);
                return !rel.StartsWith("Tests/", StringComparison.Ordinal) &&
                       !rel.StartsWith("Tools/", StringComparison.Ordinal) &&
                       !rel.StartsWith("External/", StringComparison.Ordinal) &&
                       !rel.StartsWith("artifacts/", StringComparison.Ordinal) &&
                       !rel.Contains("/Workstation", StringComparison.OrdinalIgnoreCase) &&
                       !RepoGuard.IsLegacy(f);
            })
            .SelectMany(f => File.ReadLines(f))
            .Select(l =>
            {
                var docIdx = l.IndexOf("///", StringComparison.Ordinal);
                if (docIdx >= 0) l = l[..docIdx];
                var cmtIdx = l.IndexOf("//", StringComparison.Ordinal);
                return cmtIdx >= 0 ? l[..cmtIdx] : l;
            })
            .ToList();

        var commandType = typeof(System.Windows.Input.ICommand);
        var assembly = typeof(SLSKDONET.App).Assembly;
        var unwired = new List<string>();

        foreach (var type in assembly.GetTypes())
        {
            if (type.IsAbstract || !type.IsPublic) continue;
            if (type.Namespace is null) continue;
            bool inVmOrViews = type.Namespace.StartsWith("SLSKDONET.ViewModels", StringComparison.Ordinal) ||
                               string.Equals(type.Namespace, "SLSKDONET.Views", StringComparison.Ordinal);
            if (!inVmOrViews) continue;
            if (type.Namespace.StartsWith("SLSKDONET.ViewModels.Workstation", StringComparison.Ordinal)) continue;
            if (type.FullName is "SLSKDONET.ViewModels.DeckViewModel"
                              or "SLSKDONET.ViewModels.DeckSlotViewModel"
                              or "SLSKDONET.ViewModels.StemChannelViewModel"
                              or "SLSKDONET.ViewModels.StemMixerViewModel") continue;
            if (typeof(global::Avalonia.AvaloniaObject).IsAssignableFrom(type)) continue;

            foreach (var prop in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (!commandType.IsAssignableFrom(prop.PropertyType)) continue;
                string name = prop.Name;
                string fqName = $"{type.FullName}.{name}";

                bool inAxaml = axamlTexts.Any(t => Regex.IsMatch(t, $@"\b{Regex.Escape(name)}\b"));
                if (inAxaml) continue;

                var wordRx = new Regex($@"\b{Regex.Escape(name)}\b");
                var declRx = new Regex($@"^\s*(?:public|internal|protected)\b.*\b{Regex.Escape(name)}\b\s*(?:\{{|=>)");
                var assignRx = new Regex($@"^\s*(?:this\.)?{Regex.Escape(name)}\s*=");

                bool inProdCode = prodCsLines.Any(line =>
                    wordRx.IsMatch(line) &&
                    !declRx.IsMatch(line) &&
                    !assignRx.IsMatch(line));

                if (!inProdCode)
                    unwired.Add(fqName);
            }
        }

        unwired.Sort(StringComparer.Ordinal);
        var unexpected = unwired.Where(c => !AllowedUnwiredCommands.ContainsKey(c)).ToList();
        var stale = AllowedUnwiredCommands.Keys.Where(c => !unwired.Contains(c, StringComparer.Ordinal)).OrderBy(x => x, StringComparer.Ordinal).ToList();

        Assert.True(unexpected.Count == 0,
            "Public ICommand properties on ViewModels with no View XAML binding or production code usage (#805):\n  " +
            string.Join("\n  ", unexpected));
        Assert.True(stale.Count == 0,
            "Stale entries in AllowedUnwiredCommands (now wired or removed — delete from allowlist):\n  " +
            string.Join("\n  ", stale));
    }

    private sealed class AssemblyWiringIndex
    {
        private static readonly Regex TypeofRegex = new(
            @"\btypeof\s*\(\s*(?:global::)?(?:[\w]+\.)*([A-Za-z_]\w*)\s*\)",
            RegexOptions.Compiled);

        public HashSet<string> PublishedEvents { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SubscribedEvents { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RegisteredConcreteServices { get; } = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ctorParamTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _diResolvedTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _typeofSimpleNames = new(StringComparer.Ordinal);

        public bool IsConcreteServiceRequested(string fullName)
        {
            if (_ctorParamTypes.Contains(fullName) || _diResolvedTypes.Contains(fullName))
                return true;

            var simpleName = fullName.Contains('.', StringComparison.Ordinal)
                ? fullName[(fullName.LastIndexOf('.') + 1)..]
                : fullName;
            return _typeofSimpleNames.Contains(simpleName);
        }

        public static AssemblyWiringIndex Load()
        {
            var index = new AssemblyWiringIndex();
            var dllPath = typeof(SLSKDONET.App).Assembly.Location;
            using var fs = File.OpenRead(dllPath);
            using var pe = new PEReader(fs);
            var mr = pe.GetMetadataReader();
            var provider = new MetadataSignatureProvider();

            var singleRegistrations = new HashSet<string>(StringComparer.Ordinal);
            int msCount = mr.GetTableRowCount(TableIndex.MethodSpec);
            for (int row = 1; row <= msCount; row++)
            {
                var ms = mr.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row));
                var (parentName, methodName) = ResolveMethodTarget(mr, ms.Method);
                var args = ms.DecodeSignature(provider, null);
                if (args.IsDefaultOrEmpty) continue;

                if ((parentName == "IEventBus" || parentName == "EventBusService") && args.Length == 1)
                {
                    if (methodName == "Publish") index.PublishedEvents.Add(args[0]);
                    else if (methodName == "GetEvent") index.SubscribedEvents.Add(args[0]);
                }
                else if (parentName == "ServiceCollectionServiceExtensions" && args.Length == 1 &&
                    (methodName == "AddSingleton" || methodName == "AddTransient" || methodName == "AddScoped"))
                {
                    singleRegistrations.Add(args[0]);
                }
                else if ((parentName == "ServiceProviderServiceExtensions" ||
                          parentName == "ActivatorUtilities" ||
                          parentName == "IServiceProvider" ||
                          parentName == "ServiceProviderKeyedServiceExtensions") &&
                    (methodName == "GetService" ||
                     methodName == "GetRequiredService" ||
                     methodName == "GetServices" ||
                     methodName == "GetKeyedService" ||
                     methodName == "GetRequiredKeyedService" ||
                     methodName == "CreateInstance"))
                {
                    index._diResolvedTypes.Add(args[0]);
                }
            }

            var interfaceTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var th in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(th);
                var tdFull = MetadataSignatureProvider.GetFullTypeName(mr, td);
                if ((td.Attributes & TypeAttributes.Interface) != 0)
                    interfaceTypes.Add(tdFull);

                foreach (var mh in td.GetMethods())
                {
                    var md = mr.GetMethodDefinition(mh);
                    if (mr.GetString(md.Name) != ".ctor") continue;
                    var sig = md.DecodeSignature(provider, null);
                    foreach (var p in sig.ParameterTypes)
                    {
                        if (!string.Equals(p, tdFull, StringComparison.Ordinal))
                            index._ctorParamTypes.Add(p);
                    }
                }
            }

            foreach (var reg in singleRegistrations)
            {
                if (interfaceTypes.Contains(reg)) continue;
                var simple = reg.Contains('.', StringComparison.Ordinal)
                    ? reg[(reg.LastIndexOf('.') + 1)..]
                    : reg;
                if (simple.Length > 1 && simple[0] == 'I' && char.IsUpper(simple[1]))
                    continue;
                index.RegisteredConcreteServices.Add(reg);
            }

            ScanProductionTypeofCalls(index._typeofSimpleNames);
            return index;
        }

        private static (string Parent, string Method) ResolveMethodTarget(MetadataReader mr, EntityHandle methodHandle)
        {
            if (methodHandle.Kind == HandleKind.MemberReference)
            {
                var mem = mr.GetMemberReference((MemberReferenceHandle)methodHandle);
                var methodName = mr.GetString(mem.Name);
                var parentName = mem.Parent.Kind switch
                {
                    HandleKind.TypeReference => mr.GetString(mr.GetTypeReference((TypeReferenceHandle)mem.Parent).Name),
                    HandleKind.TypeDefinition => mr.GetString(mr.GetTypeDefinition((TypeDefinitionHandle)mem.Parent).Name),
                    _ => string.Empty
                };
                return (parentName, methodName);
            }
            if (methodHandle.Kind == HandleKind.MethodDefinition)
            {
                var md = mr.GetMethodDefinition((MethodDefinitionHandle)methodHandle);
                var methodName = mr.GetString(md.Name);
                var parentName = mr.GetString(mr.GetTypeDefinition(md.GetDeclaringType()).Name);
                return (parentName, methodName);
            }
            return (string.Empty, string.Empty);
        }

        private static void ScanProductionTypeofCalls(HashSet<string> target)
        {
            var root = RepoGuard.Root;
            foreach (var file in RepoGuard.EnumerateFiles(root, "*.cs", skipTestData: true))
            {
                var rel = RepoGuard.Rel(file);
                if (rel.Equals("App.Composition.cs", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("Tests/", StringComparison.Ordinal) ||
                    rel.StartsWith("Tools/", StringComparison.Ordinal) ||
                    rel.StartsWith("External/", StringComparison.Ordinal) ||
                    rel.StartsWith("artifacts/", StringComparison.Ordinal) ||
                    RepoGuard.IsLegacy(file))
                {
                    continue;
                }

                foreach (var line in File.ReadLines(file))
                {
                    var commentIdx = line.IndexOf("//", StringComparison.Ordinal);
                    var code = commentIdx >= 0 ? line[..commentIdx] : line;
                    foreach (Match m in TypeofRegex.Matches(code))
                        target.Add(m.Groups[1].Value);
                }
            }
        }
    }

    private sealed class MetadataSignatureProvider : ISignatureTypeProvider<string, object?>
    {
        public static string GetFullTypeName(MetadataReader reader, TypeDefinition td)
        {
            var name = reader.GetString(td.Name);
            var declaring = td.GetDeclaringType();
            if (!declaring.IsNil)
                return GetFullTypeName(reader, reader.GetTypeDefinition(declaring)) + "+" + name;

            var ns = reader.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;
        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            GetFullTypeName(reader, reader.GetTypeDefinition(handle));

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var tr = reader.GetTypeReference(handle);
            var ns = reader.GetString(tr.Namespace);
            var name = reader.GetString(tr.Name);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            "typespec";
    }
}
