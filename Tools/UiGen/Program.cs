using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace UiGen;

internal static class Program
{
    private static readonly XNamespace Av = "https://github.com/avaloniaui";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Old = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    /// <summary>
    /// Repository root that owns <c>UI/Windows/*.xaml</c>. Defaults to the parent of the tool
    /// directory so the generator works from any checkout; <c>UIGEN_ROOT</c> overrides it.
    /// </summary>
    private static string FindRoot()
    {
        var env = Environment.GetEnvironmentVariable("UIGEN_ROOT");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VPetLLM.csproj"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Cannot locate VPetLLM.csproj; set UIGEN_ROOT.");
    }

    private static int Main(string[] args)
    {
        var Root = FindRoot();
        var uiDir = Path.Combine(Root, "UI");
        var outDir = Environment.GetEnvironmentVariable("UIGEN_OUT") ?? Path.Combine(uiDir, "Avalonia");
        var only = args.Length > 0 ? args[0] : null;

        // Handler signatures come from the real code-behind, so event selection matches the
        // Avalonia branch instead of guessing from the WPF event name.
        Events.Load(Root);

        var files = Directory.GetFiles(uiDir, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "Avalonia" + Path.DirectorySeparatorChar))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        int ok = 0, fail = 0;
        foreach (var file in files)
        {
            var rel = file.Substring(uiDir.Length + 1);
            var name = Path.GetFileNameWithoutExtension(file);
            if (only != null && !name.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;

            var target = OutputPathFor(rel);
            try
            {
                var doc = XDocument.Load(file, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
                var gen = new Converter(file, doc).Run();
                var text = Serialize(gen);
                var abs = Path.Combine(outDir, target);
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                File.WriteAllText(abs, text, new UTF8Encoding(false));
                Console.WriteLine($"OK   {rel,-46} -> {target,-56} {text.Length,8} bytes");
                ok++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL {rel,-46} {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                fail++;
            }
        }

        Console.WriteLine($"done ok={ok} fail={fail}");
        return fail == 0 ? 0 : 1;
    }

    // Maps a WPF markup path (relative to UI) to the Avalonia output path (relative to UI/Avalonia).
    internal static string OutputPathFor(string rel)
    {
        var name = Path.GetFileNameWithoutExtension(rel);
        var dir = Path.GetDirectoryName(rel) ?? "";
        var axaml = name + ".axaml";
        return dir switch
        {
            "Styles" => name switch
            {
                "Colors" => Path.Combine("Settings", "ColorsStyles.axaml"),
                "Controls" => Path.Combine("Settings", "CommonSettingsStyles.axaml"),
                "QuickSetup" => Path.Combine("Settings", "QuickSetupStyles.axaml"),
                "PluginPanel" => Path.Combine("Settings", "PluginPanelStyles.axaml"),
                _ => Path.Combine("Settings", axaml)
            },
            "Controls" => Path.Combine("Settings", axaml),
            _ => name switch
            {
                "winSettingNew" or "winSimpleSetting" or "winOnboarding" => Path.Combine("Settings", axaml),
                "winContextEditor" or "winRecordEditor" => axaml,
                _ => Path.Combine("Windows", axaml)
            }
        };
    }

    private static string Serialize(XDocument doc)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "    ",
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
            OmitXmlDeclaration = true,
            Encoding = new UTF8Encoding(false)
        };
        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, settings))
        {
            doc.Save(w);
        }
        return sb.ToString() + "\n";
    }
}
