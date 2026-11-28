using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace UiGen;

/// <summary>
/// Picks the Avalonia routed event for a WPF handler by reading the handler's real signature out of
/// the shared code-behind. A handler compiled only in the <c>VPET_AVALONIA</c> branch tells us the
/// exact event-args type, which removes the guesswork around Tapped/PointerReleased/IsCheckedChanged.
/// </summary>
internal static class Events
{
    private sealed class Signature
    {
        public string Args = "";
        public bool AvaloniaOnly;
    }

    private static readonly Dictionary<string, List<Signature>> ByHandler = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal);
    private static bool _loaded;

    private static readonly Regex UsingAlias = new(
        @"^\s*using\s+(?<alias>\w+)\s*=\s*(?:Avalonia|VPetLLM)[\w.]*\.(?<type>\w+)\s*;",
        RegexOptions.Compiled);

    private static readonly Regex MethodDecl = new(
        @"^\s*(?:private|public|protected|internal)?\s*(?:static\s+|async\s+|override\s+|virtual\s+)*void\s+(?<name>\w+)\s*\((?<args>[^)]*)\)",
        RegexOptions.Compiled);

    public static void Load(string sourceRoot)
    {
        if (_loaded) return;
        _loaded = true;
        if (!Directory.Exists(sourceRoot)) return;

        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;

            var text = File.ReadAllText(file);
            IndexDefaultCtors(text);
            foreach (var line in text.Split('\n'))
            {
                var m = UsingAlias.Match(line);
                if (m.Success) Aliases[m.Groups["alias"].Value] = m.Groups["type"].Value;
            }

            // Track #if VPET_AVALONIA nesting so a signature can be tagged as the Avalonia branch.
            var stack = new Stack<bool>();
            var avaloniaDepth = 0;
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.TrimStart();
                if (line.StartsWith("#if", StringComparison.Ordinal))
                {
                    var isAvalonia = line.Contains("VPET_AVALONIA", StringComparison.Ordinal);
                    stack.Push(isAvalonia);
                    if (isAvalonia) avaloniaDepth++;
                    continue;
                }
                if (line.StartsWith("#else", StringComparison.Ordinal))
                {
                    if (stack.Count > 0)
                    {
                        var wasAvalonia = stack.Pop();
                        stack.Push(!wasAvalonia);
                        avaloniaDepth += wasAvalonia ? -1 : 1;
                    }
                    continue;
                }
                if (line.StartsWith("#endif", StringComparison.Ordinal))
                {
                    if (stack.Count > 0 && stack.Pop()) avaloniaDepth--;
                    continue;
                }

                var decl = MethodDecl.Match(rawLine);
                if (!decl.Success) continue;
                var args = ParseArgs(decl.Groups["args"].Value);
                if (args == null) continue;

                var name = decl.Groups["name"].Value;
                if (!ByHandler.TryGetValue(name, out var list))
                    ByHandler[name] = list = new List<Signature>();
                list.Add(new Signature
                {
                    Args = args,
                    AvaloniaOnly = avaloniaDepth > 0,
                });
            }
        }
    }

    /// <summary>Extracts the event-args type name from a parameter list, following using-aliases.</summary>
    private static string? ParseArgs(string raw)
    {
        var parts = raw.Split(',');
        if (parts.Length < 2) return null;
        var second = parts[1].Trim();
        var space = second.LastIndexOf(' ');
        if (space < 0) return null;
        var type = second[..space].Trim();
        if (type.EndsWith("?", StringComparison.Ordinal)) type = type[..^1];
        if (type.Contains('.')) type = type[(type.LastIndexOf('.') + 1)..];
        if (Aliases.TryGetValue(type, out var real)) type = real;
        return type;
    }

    /// <summary>
    /// Returns the Avalonia event name to emit, or null when the handler cannot be resolved and the
    /// caller should fall back to the table's default.
    /// </summary>
    public static string? Resolve(string wpfEvent, string handler, string ownerType)
    {
        // A Checked/Unchecked pair whose handlers collapsed into one IsCheckedChanged method.
        if (wpfEvent is "Checked" or "Unchecked" or "Indeterminate")
        {
            var stem = handler.EndsWith("_Checked", StringComparison.Ordinal) ? handler[..^"_Checked".Length]
                : handler.EndsWith("_Unchecked", StringComparison.Ordinal) ? handler[..^"_Unchecked".Length]
                : null;
            if (stem != null && ByHandler.ContainsKey(stem + "_IsCheckedChanged"))
                return "IsCheckedChanged";
            if (HasAvaloniaSignature(handler, "RoutedEventArgs")) return "IsCheckedChanged";
            return "IsCheckedChanged";
        }

        if (!ByHandler.TryGetValue(handler, out var sigs)) return null;
        var avalonia = sigs.Where(s => s.AvaloniaOnly).Select(s => s.Args).ToList();
        if (avalonia.Count == 0) avalonia = sigs.Select(s => s.Args).ToList();

        var preferred = wpfEvent switch
        {
            "MouseLeftButtonUp" => new[] { "Tapped", "PointerReleased" },
            "MouseLeftButtonDown" => new[] { "PointerPressed" },
            "MouseDoubleClick" => new[] { "DoubleTapped" },
            "Loaded" => new[] { "Loaded" },
            "Unloaded" => new[] { "Unloaded" },
            "MouseEnter" => new[] { "PointerEntered" },
            "MouseLeave" => new[] { "PointerExited" },
            "PasswordChanged" => new[] { "TextChanged" },
            "ScrollViewer.ScrollChanged" => new[] { "ScrollChanged" },
            _ => null
        };
        if (preferred == null) return null;

        foreach (var candidate in preferred)
        {
            if (!Names.EventArgs.TryGetValue(candidate, out var wanted)) continue;
            if (avalonia.Any(a => wanted.Contains(a, StringComparer.Ordinal))) return candidate;
        }
        return null;
    }

    private static bool HasAvaloniaSignature(string handler, string argsType)
        => ByHandler.TryGetValue(handler, out var sigs)
           && sigs.Any(s => s.AvaloniaOnly && s.Args == argsType);

    /// <summary>Rewrites a handler name whose Avalonia branch renamed the method.</summary>
    public static string RenameHandler(string handler, string wpfEvent)
    {
        if (wpfEvent is not ("Checked" or "Unchecked" or "Indeterminate")) return handler;
        var stem = handler.EndsWith("_Checked", StringComparison.Ordinal) ? handler[..^"_Checked".Length]
            : handler.EndsWith("_Unchecked", StringComparison.Ordinal) ? handler[..^"_Unchecked".Length]
            : null;
        if (stem == null) return handler;
        return ByHandler.ContainsKey(stem + "_IsCheckedChanged") ? stem + "_IsCheckedChanged" : handler;
    }

    /// <summary>
    /// Picks the handler name that actually exists for the resolved Avalonia event. The WPF handler
    /// is often compiled only into the <c>#else</c> branch while the Avalonia branch renamed it
    /// (<c>Window_MouseLeftButtonDown</c> → <c>Window_PointerPressed</c>), so a plain rename of the
    /// event attribute would not compile.
    /// </summary>
    public static string? ResolveHandler(string handler, string eventName)
    {
        // 1. The WPF handler name may still exist in the Avalonia branch under the same name.
        if (MatchesAvalonia(handler, eventName)) return handler;

        // 2. Checked/Unchecked pairs collapse into one IsCheckedChanged method.
        foreach (var suffix in new[] { "_Checked", "_Unchecked" })
        {
            if (!handler.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var candidate = handler[..^suffix.Length] + "_" + eventName;
            if (MatchesAvalonia(candidate, eventName)) return candidate;
        }

        // 3. Same stem, event token swapped: <Stem>_<WpfEvent> → <Stem>_<AvaloniaEvent>.
        var underscore = handler.LastIndexOf('_');
        if (underscore > 0)
        {
            var candidate = handler[..underscore] + "_" + eventName;
            if (MatchesAvalonia(candidate, eventName)) return candidate;
        }

        // 4. The name compiles as declared (only in the non-Avalonia branch); keep it rather than
        //    emitting something unknown, and let the build report a real mismatch.
        return ByHandler.ContainsKey(handler) ? handler : null;
    }

    private static bool MatchesAvalonia(string handler, string eventName)
    {
        if (!ByHandler.TryGetValue(handler, out var sigs)) return false;
        if (!Names.EventArgs.TryGetValue(eventName, out var wanted)) return true;
        var avalonia = sigs.Where(s => s.AvaloniaOnly).ToList();
        if (avalonia.Count == 0) return false;
        return avalonia.Any(s => wanted.Contains(s.Args, StringComparer.Ordinal));
    }


    private static readonly HashSet<string> DefaultCtorTypes = new(StringComparer.Ordinal);

    private static readonly Regex DefaultCtor = new(
        @"^\s*(?:public|internal|protected)\s+(?<type>\w+)\s*\(\s*\)",
        RegexOptions.Compiled);

    /// <summary>
    /// True when the code-behind declares a parameterless constructor. Avalonia's XAML compiler
    /// emits a compiled-binding loader that needs one; for a view that only has parameterized
    /// constructors the generator must not emit <c>x:CompileBindings</c>.
    /// </summary>
    public static bool HasParameterlessCtor(string typeName)
    {
        var simple = typeName.Contains('.') ? typeName[(typeName.LastIndexOf('.') + 1)..] : typeName;
        return DefaultCtorTypes.Contains(simple);
    }

    private static void IndexDefaultCtors(string text)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            var m = DefaultCtor.Match(rawLine);
            if (m.Success) DefaultCtorTypes.Add(m.Groups["type"].Value);
        }
    }
}
