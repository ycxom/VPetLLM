using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace UiGen;

internal sealed class StyleDef
{
    public string? Key;
    public string TargetType = "";
    public string? BasedOnKey;
    public List<XElement> Setters = new();
    public List<XElement> Triggers = new();      // direct Style.Triggers children
    public XElement? TemplateTriggersHost;       // the ControlTemplate that owns triggers
    public XElement? InlineOwner;                // element carrying a *.Style property element
    public XElement Source = null!;
}

/// <summary>Turns one WPF markup document into its Avalonia dialect equivalent.</summary>
internal sealed partial class Converter
{
    private static readonly XNamespace Old = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Av = "https://github.com/avaloniaui";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private readonly string _file;
    private readonly XDocument _doc;
    private readonly List<string> _warnings = new();
    private readonly Dictionary<string, StyleDef> _styles = new(StringComparer.Ordinal);
    private readonly List<XElement> _emittedStyles = new();
    private readonly List<XElement> _themes = new();
    private readonly Dictionary<string, string> _styleTagBindings = new(StringComparer.Ordinal);
    private int _autoId;

    public Converter(string file, XDocument doc)
    {
        _file = file;
        _doc = doc;
    }

    public XDocument Run()
    {
        var root = _doc.Root!;
        NormalizeNamespaces(root);
        ReplaceWindowsIcons(root);
        NormalizeAll(root);
        CollectStyles(root);
        CollectInlineStyles(root);
        RewriteStyles();
        var content = NormalizeContent(root);
        var result = content.Name.LocalName == "ResourceDictionary"
            ? RebuildStyleDictionary(content)
            : Rebuild(content);
        // Data templates live both in views and inside style dictionaries, so the trigger pass
        // runs over the assembled document.
        RewriteDataTemplates(result);
        HoistRemainingTriggers(result);
        RemoveEmptyPropertyElements(result);
        foreach (var w in _warnings) Console.WriteLine($"     warn {w}");
        return new XDocument(result);
    }

    private const string WindowsIconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";
    private const string AvaloniaIconFont = "avares://VPetLLM/UI/Avalonia/Fonts#remixicon";

    private static readonly Dictionary<string, string> IconGlyphs = new(StringComparer.Ordinal)
    {
        ["\uE710"] = "\uEA13", // Add
        ["\uE70D"] = "\uEA4E", // Expand
        ["\uEC4A"] = "\uED3F", // Test
        ["\uE721"] = "\uF0D1", // Search
        ["\uE70F"] = "\uEC86", // Edit
        ["\uE712"] = "\uEF79", // More
        ["\uE968"] = "\uEE4F", // Empty list
        ["\uE72B"] = "\uEA60", // Back
        ["\uE7B3"] = "\uECB5", // View key
        ["\uE72C"] = "\uF064", // Refresh
        ["\uE76C"] = "\uEA6E", // Open profile
    };

    private static void ReplaceWindowsIcons(XElement root)
    {
        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Name.LocalName == "FontFamily" && element.Value == WindowsIconFont)
                element.Value = AvaloniaIconFont;

            var font = element.Attribute("FontFamily");
            if (font?.Value == WindowsIconFont)
                font.Value = AvaloniaIconFont;
            else if (font?.Value != "{StaticResource IconFont}" &&
                     element.Attribute("Style")?.Value != "{StaticResource IconButton}")
                continue;

            var glyph = element.Attribute("Text") ?? element.Attribute("Content");
            if (glyph is null || glyph.Value.StartsWith("{Binding", StringComparison.Ordinal))
                continue;
            if (!IconGlyphs.TryGetValue(glyph.Value, out var portableGlyph))
                throw new InvalidOperationException($"Missing portable icon for '{glyph.Value}'.");
            glyph.Value = portableGlyph;
        }
    }

    // ---------------------------------------------------------------- namespaces

    private void NormalizeNamespaces(XElement root)
    {
        foreach (var attr in root.Attributes().Where(a => a.IsNamespaceDeclaration).ToList())
        {
            if (attr.Value == Old.NamespaceName) attr.Value = Av.NamespaceName;
        }
        // Compiled bindings need a parameterless constructor for the generated loader. The three
        // windows with only parameterized constructors keep the interpreted loader instead.
        var cls = root.Attribute(X + "Class")?.Value;
        if (cls == null || Events.HasParameterlessCtor(cls))
            root.SetAttributeValue(X + "CompileBindings", "False");
    }

    private static void NormalizeAll(XElement root)
    {
        foreach (var e in root.DescendantsAndSelf().ToList())
        {
            if (e.Name.LocalName == "PasswordBox") e.SetAttributeValue("PasswordChar", "\u25CF");
            RenameElement(e);
            // TargetType / BasedOn live in attributes, not element names.
            var tt = e.Attribute("TargetType");
            if (tt != null)
            {
                var cleaned = CleanTypeName(tt.Value);
                if (Names.Elements.TryGetValue(cleaned, out var mapped)) cleaned = mapped;
                if (cleaned == "TextBoxBase") cleaned = "TextBox";
                tt.Value = cleaned;
            }
        }
        foreach (var e in root.DescendantsAndSelf().ToList())
            foreach (var a in e.Attributes().Where(a => a.IsNamespaceDeclaration && a.Value == Old.NamespaceName).ToList())
                a.Remove();
    }

    private string PrefixFor(string clrNamespace)
    {
        var existing = _doc.Root!.Attributes()
            .Where(a => a.IsNamespaceDeclaration && a.Value.Contains(clrNamespace, StringComparison.Ordinal))
            .Select(a => a.Name.LocalName == "xmlns" ? "" : a.Name.LocalName)
            .FirstOrDefault();
        if (existing != null) return existing;
        return "ns" + (_autoId++);
    }

    // ---------------------------------------------------------------- styles

    private void CollectStyles(XElement root)
    {
        foreach (var style in root.Descendants().Where(e => e.Name.LocalName == "Style").ToList())
        {
            if (style.Parent == null) continue;
            if (style.Parent.Name.LocalName.EndsWith(".Style", StringComparison.Ordinal)) continue;
            var def = new StyleDef
            {
                Source = style,
                Key = style.Attribute(X + "Key")?.Value,
                TargetType = style.Attribute("TargetType")?.Value ?? "",
                BasedOnKey = ParseBasedOn(style.Attribute("BasedOn")?.Value)
            };
            var template = style.Elements().FirstOrDefault(e => e.Name.LocalName == "Setter" &&
                                                               e.Attribute("Property")?.Value == "Template");
            var tpl = template?.Descendants().FirstOrDefault(e => e.Name.LocalName == "ControlTemplate");
            if (tpl != null) def.TemplateTriggersHost = tpl;
            def.Setters = style.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
            var triggersHost = style.Elements().FirstOrDefault(e => e.Name.LocalName == "Style.Triggers");
            if (triggersHost != null) def.Triggers = triggersHost.Elements().ToList();
            if (def.Key != null) _styles[def.Key] = def;
        }
    }

    /// <summary>
    /// WPF allows an inline style on a single element. Avalonia has no attached Style, so each such
    /// block becomes a keyed style plus a class on the owning element.
    /// </summary>
    private void CollectInlineStyles(XElement root)
    {
        foreach (var prop in root.Descendants().Where(e => e.Name.LocalName.EndsWith(".Style", StringComparison.Ordinal)).ToList())
        {
            var owner = prop.Parent;
            var style = prop.Elements().FirstOrDefault(e => e.Name.LocalName == "Style");
            if (owner == null || style == null) { prop.Remove(); continue; }
            var key = "Inline" + _autoId++;
            style.SetAttributeValue(X + "Key", key);
            if (style.Attribute("TargetType") == null) style.SetAttributeValue("TargetType", owner.Name.LocalName);
            var def = new StyleDef
            {
                Source = style,
                Key = key,
                TargetType = style.Attribute("TargetType")!.Value,
                BasedOnKey = ParseBasedOn(style.Attribute("BasedOn")?.Value),
                InlineOwner = owner
            };
            def.Setters = style.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
            var triggersHost = style.Elements().FirstOrDefault(e => e.Name.LocalName == "Style.Triggers");
            if (triggersHost != null) def.Triggers = triggersHost.Elements().ToList();
            _styles[key] = def;

            var existing = owner.Attribute("Classes")?.Value;
            owner.SetAttributeValue("Classes", string.IsNullOrEmpty(existing) ? key : existing + " " + key);
            prop.Remove();
        }
    }

    private static string? ParseBasedOn(string? raw)
    {
        if (raw == null) return null;
        var m = Regex.Match(raw, @"StaticResource\s+(?:\{x:Type\s+)?([A-Za-z0-9_.]+)\}?\s*\}?");
        if (!m.Success) return null;
        var key = m.Groups[1].Value;
        // "{StaticResource {x:Type ComboBoxItem}}" means "inherit the default theme" — nothing to flatten.
        return key.Contains('.') ? null : key;
    }

    /// <summary>
    /// Flattens the BasedOn chain into one setter list. Avalonia rejects a style that sets the
    /// same property twice, so a derived setter replaces the inherited one instead of being
    /// appended next to it.
    /// </summary>
    private List<XElement> FlattenSetters(StyleDef def, HashSet<string>? seen = null)
    {
        seen ??= new HashSet<string>(StringComparer.Ordinal);
        var list = new List<XElement>();
        if (def.BasedOnKey != null && _styles.TryGetValue(def.BasedOnKey, out var parent) && seen.Add(def.BasedOnKey))
            list.AddRange(FlattenSetters(parent, seen));
        list.AddRange(def.Setters.Where(s => !IsTemplateSetter(s) && !IsItemContainerSetter(s)).Select(s => new XElement(s)));

        var order = new List<string>();
        var byProperty = new Dictionary<string, XElement>(StringComparer.Ordinal);
        var anonymous = new List<XElement>();
        foreach (var s in list)
        {
            var prop = s.Attribute("Property")?.Value;
            if (prop == null) { anonymous.Add(s); continue; }
            if (byProperty.ContainsKey(prop))
            {
                // Replace in place so the winning value keeps the derived position in the order.
                byProperty[prop] = s;
                continue;
            }
            byProperty[prop] = s;
            order.Add(prop);
        }
        var result = order.Select(p => byProperty[p]).ToList();
        result.AddRange(anonymous);
        return result;
    }

    /// <summary>Nearest ControlTemplate in the BasedOn chain, so an inherited one is not lost.</summary>
    private XElement? EffectiveTemplateSetter(StyleDef def, HashSet<string>? seen = null)
    {
        seen ??= new HashSet<string>(StringComparer.Ordinal);
        var own = def.Setters.FirstOrDefault(IsTemplateSetter);
        if (own != null) return own;
        if (def.BasedOnKey != null && _styles.TryGetValue(def.BasedOnKey, out var parent) && seen.Add(def.BasedOnKey))
            return EffectiveTemplateSetter(parent, seen);
        return null;
    }

    private static bool IsTemplateSetter(XElement s) => s.Attribute("Property")?.Value == "Template";

    private static bool IsItemContainerSetter(XElement s) => s.Attribute("Property")?.Value == "ItemContainerStyle";

    private static string SelectorFor(StyleDef def)
    {
        var type = CleanTypeName(def.TargetType);
        // DataGrid part styles (header/cell/row) cannot be referenced by key from the grid in
        // Avalonia; publishing them as global type selectors reproduces the WPF look.
        if (type is "DataGridColumnHeader" or "DataGridCell" or "DataGridRow") return type;
        return def.Key == null ? type : type + "." + def.Key;
    }

    private static string CleanTypeName(string raw)
    {
        var t = raw.Trim();
        if (t.IndexOf('{') >= 0) return "Control";
        if (t.Contains(':')) t = t[(t.IndexOf(':') + 1)..];
        return t;
    }

    private void RewriteStyles()
    {
        foreach (var def in _styles.Values)
        {
            var selector = SelectorFor(def);

            var baseStyle = new XElement(Av + "Style", new XAttribute("Selector", selector));
            foreach (var s in FlattenSetters(def))
            {
                var prop = s.Attribute("Property")!.Value;
                if (!Names.IsSupportedSetter(prop, def.TargetType)) continue;
                s.SetAttributeValue("Property", Names.MapSetterProperty(prop, def.TargetType));
                SettleSetter(s, def.TargetType);
                baseStyle.Add(s);
            }

            var templateSetter = EffectiveTemplateSetter(def);
            if (templateSetter != null)
            {
                var tpl = templateSetter.Descendants().FirstOrDefault(e => e.Name.LocalName == "ControlTemplate");
                // Avalonia TextBox templates must expose PART_TextPresenter; the WPF ones use
                // PART_ContentHost. DataGridCell also needs its native presenter and grid lines.
                if (tpl != null && CleanTypeName(def.TargetType) is not ("TextBox" or "AutoCompleteBox" or "DataGridCell"))
                {
                    var body = new XElement(tpl);
                    body.Attribute("TargetType")?.Remove();
                    body.Elements().Where(e => e.Name.LocalName == "ControlTemplate.Triggers").Remove();
                    foreach (var d in body.DescendantsAndSelf().ToList())
                    {
                        RenameElement(d);
                        RenamePropertyAttributes(d);
                        SettleAttributes(d);
                        if (d.Name.LocalName == "ContentPresenter" && d.Attribute("Content") == null &&
                            !d.Elements().Any(element => element.Name.LocalName == "ContentPresenter.Content"))
                        {
                            d.SetAttributeValue("Content", "{TemplateBinding Content}");
                            if (d.Attribute("ContentTemplate") == null)
                                d.SetAttributeValue("ContentTemplate", "{TemplateBinding ContentTemplate}");
                        }
                    }
                    baseStyle.Add(new XElement(Av + "Setter",
                        new XAttribute("Property", "Template"), body));
                }
            }

            if (baseStyle.Elements().Any()) _emittedStyles.Add(baseStyle);

            foreach (var trig in def.Triggers.Where(t => t.Name.LocalName is "Trigger" or "MultiTrigger"))
                EmitTriggerStyle(selector, trig, null);

            // DataTriggers attached to a keyed style become Tag-attribute selectors.
            var dataTriggers = def.Triggers.Where(t => t.Name.LocalName is "DataTrigger" or "MultiDataTrigger").ToList();
            if (dataTriggers.Count > 0)
            {
                if (def.InlineOwner != null) EmitOwnerDataTriggers(def, selector, dataTriggers);
                else if (def.Key != null) EmitStyleDataTriggers(def, selector, dataTriggers);
            }

            var itemSetter = def.Setters.FirstOrDefault(IsItemContainerSetter);
            if (itemSetter != null) EmitItemContainerTheme(def, itemSetter);

            if (def.TemplateTriggersHost != null)
            {
                var partTypes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var d in def.TemplateTriggersHost.Descendants())
                {
                    var partName = d.Attribute(X + "Name")?.Value;
                    if (partName != null) partTypes[partName] = d.Name.LocalName;
                }
                var triggers = def.TemplateTriggersHost.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "ControlTemplate.Triggers");
                if (triggers != null)
                    foreach (var trig in triggers.Elements())
                        EmitTriggerStyle(selector, trig, "/template/", partTypes);
            }
        }
    }

    /// <summary>Normalizes one setter to Avalonia syntax and drops members Avalonia lacks.</summary>
    private static void SettleSetter(XElement setter, string ownerType)
    {
        var prop = setter.Attribute("Property")?.Value;
        if (prop == null) return;

        if (prop == "IsVisible")
        {
            var value = setter.Attribute("Value")?.Value;
            if (value is "Collapsed" or "Hidden") setter.SetAttributeValue("Value", "False");
            else if (value == "Visible") setter.SetAttributeValue("Value", "True");
        }
        if (prop == "Effect")
        {
            setter.SetAttributeValue("Property", "BoxShadow");
            setter.SetAttributeValue("Value", "0 2 8 0 #1A000000");
        }
        if (prop == "StrokeDashArray")
        {
            var value = setter.Attribute("Value")?.Value;
            if (value != null && value.Contains(' ') && !value.Contains(','))
                setter.SetAttributeValue("Value", string.Join(",", value.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        }
        if (prop.Contains('.'))
        {
            var sub = prop[(prop.IndexOf('.') + 1)..];
            if (prop.StartsWith("TextBlock.", StringComparison.Ordinal) || prop.StartsWith("TextElement.", StringComparison.Ordinal))
                setter.SetAttributeValue("Property", sub);
        }
    }

    private static readonly Dictionary<string, string> PseudoClasses = new(StringComparer.Ordinal)
    {
        ["IsMouseOver"] = ":pointerover",
        ["IsPressed"] = ":pressed",
        ["IsEnabled"] = ":disabled",
        ["IsChecked"] = ":checked",
        ["IsSelected"] = ":selected",
        ["IsFocused"] = ":focus",
        ["IsKeyboardFocused"] = ":focus",
        ["IsPointerOver"] = ":pointerover",
    };

    private static readonly Dictionary<string, string> PseudoNegations = new(StringComparer.Ordinal)
    {
        [":pointerover"] = ":not(:pointerover)",
        [":pressed"] = ":not(:pressed)",
        [":checked"] = ":not(:checked)",
        [":selected"] = ":not(:selected)",
        [":focus"] = ":not(:focus)",
        [":disabled"] = ":enabled",
    };

    private void EmitTriggerStyle(string selector, XElement trigger, string? partPath,
                                  Dictionary<string, string>? partTypes = null)
    {
        var kind = trigger.Name.LocalName;
        if (kind is not ("Trigger" or "MultiTrigger"))
        {
            _warnings.Add($"{kind} left to data-template pass");
            return;
        }

        var conditions = kind == "Trigger"
            ? new[] { trigger }
            : trigger.Elements().FirstOrDefault(e => e.Name.LocalName == "MultiTrigger.Conditions")?.Elements().ToArray()
              ?? Array.Empty<XElement>();

        var parts = new List<string>();
        foreach (var c in conditions)
        {
            var prop = c.Attribute("Property")?.Value;
            var value = c.Attribute("Value")?.Value;
            if (prop == null || !PseudoClasses.TryGetValue(prop, out var pc))
            {
                _warnings.Add($"trigger property {prop} not mapped");
                return;
            }
            var truthy = !string.Equals(value, "False", StringComparison.OrdinalIgnoreCase);
            if (prop is "IsEnabled" or "IsFocused" or "IsKeyboardFocused") truthy = !truthy;
            if (truthy) parts.Add(pc);
            else if (PseudoNegations.TryGetValue(pc, out var negated)) parts.Add(negated);
            else { _warnings.Add($"trigger property {prop} has no negative pseudo-class"); return; }
        }
        var pseudo = string.Concat(parts);

        var setters = trigger.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
        if (setters.Count == 0) return;

        var baseSelector = selector + pseudo;
        var groups = new List<(string selector, List<XElement> setters)>();
        foreach (var s in setters)
        {
            var target = s.Attribute("TargetName")?.Value;
            var sel = baseSelector;
            if (target != null && partPath != null)
            {
                var (elem, _) = SplitTargetName(target, s.Attribute("Property")?.Value);
                var type = partTypes != null && partTypes.TryGetValue(elem, out var t) ? t : "";
                sel = baseSelector + " " + partPath + " " + (type.Length > 0 ? type + "#" + elem : elem);
            }
            var at = groups.FindIndex(g => g.selector == sel);
            if (at < 0) groups.Add((sel, new List<XElement> { s }));
            else groups[at].setters.Add(s);
        }

        foreach (var (sel, groupSetters) in groups)
        {
            var style = new XElement(Av + "Style", new XAttribute("Selector", sel));
            foreach (var s in groupSetters)
            {
                var copy = new XElement(s);
                copy.Attribute("TargetName")?.Remove();
                var prop = copy.Attribute("Property")?.Value;
                if (prop != null)
                {
                    if (prop.Contains('.'))
                    {
                        var (_, sub) = SplitTargetName(prop, prop);
                        if (sub != null) prop = sub;
                    }
                    copy.SetAttributeValue("Property", MapSetterProp(prop));
                    SettleSetter(copy, "");
                }
                style.Add(copy);
            }
            _emittedStyles.Add(style);
        }
    }

    /// <summary>
    /// A keyed style whose <c>Style.Triggers</c> hold value matches becomes extra
    /// <c>Type.key[Tag=value]</c> styles; the consuming element gets <c>Tag="{Binding path}"</c>.
    /// </summary>
    private void EmitStyleDataTriggers(StyleDef def, string selector, List<XElement> triggers)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trig in triggers)
        {
            var conds = Conditions(trig);
            var setters = trig.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
            if (conds.Length != 1 || setters.Count == 0)
            {
                _warnings.Add("style data trigger shape unsupported");
                continue;
            }
            var path = BindingPath(conds[0]);
            var value = conds[0].Attribute("Value")?.Value;
            if (path == null || value == null)
            {
                _warnings.Add("style data trigger binding unsupported");
                continue;
            }
            paths.Add(path);

            var style = new XElement(Av + "Style", new XAttribute("Selector", selector + "[Tag=" + value + "]"));
            foreach (var s in setters)
            {
                var copy = new XElement(s);
                copy.Attribute("TargetName")?.Remove();
                var prop = copy.Attribute("Property")?.Value;
                if (prop == null) continue;
                copy.SetAttributeValue("Property", Names.MapSetterProperty(prop, def.TargetType));
                SettleSetter(copy, def.TargetType);
                style.Add(copy);
            }
            _emittedStyles.Add(style);
        }

        if (paths.Count == 1)
            _styleTagBindings[def.Key!] = paths.First();
        else if (paths.Count > 1)
            _warnings.Add("style data triggers use several bindings");
    }

    /// <summary>Boolean data triggers on a single element become bound classes plus class selectors.</summary>
    private void EmitOwnerDataTriggers(StyleDef def, string selector, List<XElement> triggers)
    {
        var owner = def.InlineOwner!;
        var index = 0;
        foreach (var trig in triggers)
        {
            var conds = Conditions(trig);
            var setters = trig.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
            if (conds.Length == 0 || setters.Count == 0) { index++; continue; }

            // A pure null test on a single boolean-ish property collapses into a converter binding.
            var first = conds[0];
            var rawValue = first.Attribute("Value")?.Value ?? "";
            if (conds.Length == 1 && (rawValue is "{x:Null}" or "")
                && setters.All(s => s.Attribute("Property")?.Value == "Visibility"))
            {
                var path = BindingPath(first);
                if (path != null)
                {
                    owner.SetAttributeValue("IsVisible",
                        "{Binding " + path + ", Converter={x:Static StringConverters.IsNotNullOrEmpty}}");
                    index++;
                    continue;
                }
            }

            var condClasses = new List<(string binding, string cls)>();
            var ok = true;
            var classIndex = 0;
            foreach (var c in conds)
            {
                var path = BindingPath(c);
                if (path == null) { ok = false; break; }
                var v = c.Attribute("Value")?.Value ?? "";
                var negate = string.Equals(v, "False", StringComparison.OrdinalIgnoreCase);
                condClasses.Add((negate ? "!" + path : path, "t" + index + "_" + classIndex++));
            }
            if (!ok) { _warnings.Add("inline data trigger binding not understood"); index++; continue; }

            foreach (var (binding, cls) in condClasses)
                owner.SetAttributeValue("Classes." + cls, "{Binding " + binding + "}");

            var suffix = string.Concat(condClasses.Select(c => "." + c.cls));
            foreach (var s in setters)
            {
                var prop = s.Attribute("Property")?.Value;
                if (prop == null) continue;
                var style = new XElement(Av + "Style", new XAttribute("Selector", selector + suffix));
                SettleSetter(s, def.TargetType);
                var copy = new XElement(s);
                copy.SetAttributeValue("Property", Names.MapSetterProperty(prop, def.TargetType));
                SettleSetter(copy, def.TargetType);
                style.Add(copy);
                _emittedStyles.Add(style);
            }
            index++;
        }
    }

    /// <summary>WPF <c>ItemContainerStyle</c> becomes an Avalonia <c>ControlTheme</c>.</summary>
    private void EmitItemContainerTheme(StyleDef def, XElement setter)
    {
        var inner = setter.Descendants().FirstOrDefault(e => e.Name.LocalName == "Style");
        if (inner == null) return;
        var targetType = CleanTypeName(inner.Attribute("TargetType")?.Value ?? "ComboBoxItem");
        var key = (def.Key ?? "Inline") + "Item";
        var theme = new XElement(Av + "ControlTheme",
            new XAttribute(X + "Key", key),
            new XAttribute("TargetType", targetType));

        foreach (var s in inner.Elements().Where(e => e.Name.LocalName == "Setter"))
        {
            var prop = s.Attribute("Property")?.Value;
            if (prop is "Template" or "FocusVisualStyle") continue;
            var copy = new XElement(s);
            copy.SetAttributeValue("Property", Names.MapSetterProperty(prop ?? "", targetType));
            SettleSetter(copy, targetType);
            theme.Add(copy);
        }
        _themes.Add(theme);

        // The consuming style must point at the theme instead of an inline style.
        setter.SetAttributeValue("Property", "ItemContainerTheme");
        setter.SetAttributeValue("Value", "{StaticResource " + key + "}");
        foreach (var child in setter.Nodes().ToList())
            if (child is XElement) child.Remove();
    }

    private static XElement[] Conditions(XElement trig)
    {
        var kind = trig.Name.LocalName;
        if (kind == "DataTrigger" || kind == "Trigger") return new[] { trig };
        var host = trig.Elements().FirstOrDefault(e =>
            e.Name.LocalName is "MultiDataTrigger.Conditions" or "MultiTrigger.Conditions");
        return host?.Elements().ToArray() ?? Array.Empty<XElement>();
    }

    private static bool IsItemBinding(XElement cond)
        => string.Equals(cond.Attribute("Binding")?.Value?.Trim(), "{Binding}", StringComparison.Ordinal);

    /// <summary>Extracts a property path from a trigger binding, following ancestor hops into <c>$parent</c>.</summary>
    private static string? BindingPath(XElement cond)
    {
        var raw = cond.Attribute("Binding")?.Value;
        if (raw == null) return null;
        var m = Regex.Match(raw, @"\{Binding\s+(?:Path=)?([A-Za-z0-9_.\[\]]+)");
        if (!m.Success) return null;
        var path = m.Groups[1].Value;
        var ancestor = Regex.Match(raw, @"RelativeSource=\{RelativeSource\s+AncestorType=(?:x:Type\s+)?([A-Za-z0-9_:.]+)");
        if (ancestor.Success)
        {
            var type = ancestor.Groups[1].Value;
            var colon = type.IndexOf(':');
            if (colon >= 0) type = type[(colon + 1)..];
            path = "$parent[" + type + "]." + path;
        }
        return path;
    }

    private static string TypeOf(XElement el) => el.Name.LocalName;

    private static string MapSetterProp(string prop) => prop == "Visibility" ? "IsVisible" : prop;

    private static (string element, string? property) SplitTargetName(string target, string? fallbackProperty)
    {
        var dot = target.IndexOf('.');
        return dot <= 0 ? (target, null) : (target[..dot], target[(dot + 1)..]);
    }

    /// <summary>
    /// Avalonia resolves a local value over a style setter, so a literal default written on the
    /// element would defeat the trigger style. Move it into an unconditional named style instead.
    /// </summary>
    private static void MoveDefaultToBase(XElement el, string name, string prop, Dictionary<string, XElement> baseStyles)
    {
        var mapped = MapSetterProp(prop);
        var attr = el.Attribute(mapped);
        if (attr == null || attr.Value.Contains("{Binding", StringComparison.Ordinal)) return;
        var value = attr.Value;
        attr.Remove();

        var selector = TypeOf(el) + "#" + name;
        if (!baseStyles.TryGetValue(selector, out var style))
            baseStyles[selector] = style = new XElement(Av + "Style", new XAttribute("Selector", selector));
        style.Add(new XElement(Av + "Setter", new XAttribute("Property", mapped), new XAttribute("Value", value)));
    }

    // ---------------------------------------------------------------- content

    private XElement NormalizeContent(XElement root)
    {
        var copy = new XElement(root);
        foreach (var d in copy.DescendantsAndSelf().ToList())
        {
            if (d.Name.LocalName == "PasswordBox") d.SetAttributeValue("PasswordChar", "\u25CF");
            RenameElement(d);
        }
        SettlePropertyElements(copy);
        foreach (var d in copy.DescendantsAndSelf().ToList())
        {
            RenamePropertyAttributes(d);
            RewriteStyleReference(d);
            SettleAttributes(d);
            DropUnsupported(d);
        }
        return copy;
    }

    /// <summary>
    /// Handles WPF property-element blocks that Avalonia cannot express: inline tooltips, inline
    /// styles, grid-column styles and item container styles.
    /// </summary>
    private void SettlePropertyElements(XElement root)
    {
        foreach (var prop in root.Descendants().Where(e => e.Name.LocalName.Contains('.')).ToList())
        {
            var ln = prop.Name.LocalName;
            if (ln.EndsWith(".ToolTip", StringComparison.Ordinal))
            {
                var text = prop.Descendants().FirstOrDefault(e => e.Name.LocalName == "TextBlock");
                var value = text?.Attribute("Text")?.Value ?? prop.Value?.Trim();
                var owner = prop.Parent;
                prop.Remove();
                if (owner != null && !string.IsNullOrWhiteSpace(value))
                    owner.SetAttributeValue("ToolTip.Tip", value);
                continue;
            }
            if (ln.EndsWith(".Style", StringComparison.Ordinal))
            {
                // inline styles were hoisted during collection
                prop.Remove();
                continue;
            }
            if (ln.EndsWith(".ItemContainerStyle", StringComparison.Ordinal))
            {
                var owner = prop.Parent;
                var inner = prop.Elements().FirstOrDefault(e => e.Name.LocalName == "Style");
                if (owner == null || inner == null) { prop.Remove(); continue; }
                var targetType = CleanTypeName(inner.Attribute("TargetType")?.Value ?? "ComboBoxItem");
                var key = "ItemTheme" + _autoId++;
                var theme = new XElement(Av + "ControlTheme",
                    new XAttribute(X.Key()!, key), new XAttribute("TargetType", targetType));
                foreach (var s in inner.Elements().Where(e => e.Name.LocalName == "Setter"))
                {
                    var p = s.Attribute("Property")?.Value;
                    if (p is "Template" or "FocusVisualStyle") continue;
                    var copy = new XElement(s);
                    copy.SetAttributeValue("Property", Names.MapSetterProperty(p ?? "", targetType));
                    SettleSetter(copy, targetType);
                    theme.Add(copy);
                }
                _themes.Add(theme);
                owner.SetAttributeValue("ItemContainerTheme", "{StaticResource " + key + "}");
                prop.Remove();
                continue;
            }
            // Only style-carrying column property elements are dropped; CellTemplate/Header must stay.
            if (ln.EndsWith(".ElementStyle", StringComparison.Ordinal)
                || ln.EndsWith(".EditingElementStyle", StringComparison.Ordinal)
                || ln.EndsWith(".HeaderStyle", StringComparison.Ordinal)
                || ln.EndsWith(".FocusVisualStyle", StringComparison.Ordinal))
            {
                prop.Remove();
            }
        }
    }

    private static void RenameElement(XElement e)
    {
        if (e.Name.Namespace != Old && e.Name.Namespace != Av) return;
        var local = e.Name.LocalName;
        // Property elements (Grid.RowDefinitions, DataGrid.Columns, …) keep their dotted name but
        // must move to the Avalonia namespace, otherwise every child needs a redundant declaration.
        if (local.Contains('.'))
        {
            e.Name = Av + local;
            return;
        }
        e.Name = Av + (Names.Elements.TryGetValue(local, out var mapped) ? mapped : local);
    }

    private void RenamePropertyAttributes(XElement e)
    {
        foreach (var a in e.Attributes().ToList())
        {
            if (a.IsNamespaceDeclaration) continue;
            if (a.Name.Namespace == X) continue;
            var name = a.Name.LocalName;

            if (e.Name.LocalName == "Setter" && name == "Property")
            {
                var prop = a.Value;
                if (prop.Contains('.'))
                {
                    var (_, sub) = SplitTargetName(prop, null);
                    if (sub != null) a.Value = sub;
                    continue;
                }
                if (Names.Properties.TryGetValue(prop, out var mp)) a.Value = mp;
                continue;
            }

            if (Names.Properties.TryGetValue(name, out var propMapped))
            {
                var value = a.Value;
                a.Remove();
                e.SetAttributeValue(propMapped, value);
                continue;
            }

            // An attached event such as TextBoxBase.TextChanged has no Avalonia owner; keep the
            // bare event name when the owner really exposes it.
            var dot = name.IndexOf('.');
            if (dot > 0 && Names.Events.ContainsKey(name[(dot + 1)..]))
            {
                var bare = name[(dot + 1)..];
                var value = a.Value;
                a.Remove();
                if (Names.EventSupported(bare, e.Name.LocalName))
                    e.SetAttributeValue(bare, Events.ResolveHandler(value, bare) ?? value);
                continue;
            }

            if (Names.Events.TryGetValue(name, out var evMapped))
            {
                var value = a.Value;
                a.Remove();
                var resolved = Events.Resolve(name, value, e.Name.LocalName) ?? evMapped;
                if (resolved.Length == 0) continue;
                // Some Avalonia events only exist on certain controls; a mismatched attribute
                // would not compile and the code-behind wires those handlers itself.
                if (!Names.EventSupported(resolved, e.Name.LocalName)) continue;
                var handler = Events.ResolveHandler(value, resolved) ?? value;
                e.SetAttributeValue(resolved, handler);
            }
        }
    }

    private void RewriteStyleReference(XElement e)
    {
        var styleAttr = e.Attribute("Style");
        if (styleAttr == null) return;
        var m = Regex.Match(styleAttr.Value, @"\{StaticResource\s+([A-Za-z0-9_.]+)\s*\}");
        styleAttr.Remove();
        if (!m.Success) return;
        var key = m.Groups[1].Value;

        AddStyleClass(e, key);

        if (_styleTagBindings.TryGetValue(key, out var path))
        {
            var element = Regex.Match(e.Attribute("Tag")?.Value ?? "", @"^\{Binding ElementName=(\w+)\}$");
            if (path.StartsWith("Tag.", StringComparison.Ordinal) && element.Success)
                path = "#" + element.Groups[1].Value + path[3..];

            // A selector converts its literal to the runtime type of Tag, even while other
            // conditions are inactive. Keep all generated selector values in the string domain.
            e.SetAttributeValue("Tag", "{Binding " + path + ", StringFormat='{}{0}'}");
        }
    }

    private static void AddStyleClass(XElement element, string key)
    {
        var existing = element.Attribute("Classes")?.Value;
        if (string.IsNullOrEmpty(existing)) element.SetAttributeValue("Classes", key);
        else if (!existing.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(key))
            element.SetAttributeValue("Classes", existing + " " + key);
    }

    /// <summary>Normalizes single-attribute mismatches between the WPF and Avalonia vocabularies.</summary>
    private static void SettleAttributes(XElement e)
    {
        var local = e.Name.LocalName;

        // Explicit WPF tab items already exist in the markup. Apply their style class directly
        // instead of looking up a ControlTheme under a key that was converted into a selector.
        if (local == "TabControl" && e.Attribute("ItemContainerTheme") is { } tabTheme)
        {
            var match = Regex.Match(tabTheme.Value, @"^\{StaticResource\s+([\w.]+)\s*\}$");
            var tabs = e.Elements(Av + "TabItem").ToList();
            if (match.Success && tabs.Count > 0 && e.Attribute("ItemsSource") == null)
            {
                foreach (var tab in tabs) AddStyleClass(tab, match.Groups[1].Value);
                tabTheme.Remove();
            }
        }

        if (local == "ComboBox")
        {
            foreach (var (source, target) in new[]
            {
                ("DisplayMemberPath", "DisplayMemberBinding"),
                ("SelectedValuePath", "SelectedValueBinding"),
            })
            {
                if (e.Attribute(source) is not { } path) continue;
                e.SetAttributeValue(target, "{Binding " + path.Value + "}");
                path.Remove();
            }
        }

        var vis = e.Attribute("IsVisible");
        if (vis != null)
        {
            if (vis.Value is "Collapsed" or "Hidden") e.SetAttributeValue("IsVisible", "False");
            else if (vis.Value == "Visible") e.SetAttributeValue("IsVisible", "True");
        }

        var b = e.Attribute("IsVisible");
        if (b != null && b.Value.Contains("BoolToVis", StringComparison.Ordinal))
        {
            var inner = Regex.Match(b.Value, @"\{Binding\s+(?:Path=)?([^,}]+)");
            if (inner.Success) e.SetAttributeValue("IsVisible", "{Binding " + inner.Groups[1].Value.Trim() + "}");
        }

        foreach (var name in new[] { "Width", "Height", "MinWidth", "MinHeight", "MaxWidth", "MaxHeight" })
        {
            var a = e.Attribute(name);
            if (a != null && a.Value.Equals("auto", StringComparison.OrdinalIgnoreCase)
                && local is not ("RowDefinition" or "ColumnDefinition"))
                a.Value = "NaN";
        }

        if (local is "DataGridTemplateColumn" or "DataGridTextColumn" or "DataGridCheckBoxColumn"
            or "DataGridComboBoxColumn" or "ScaleTransform")
            e.Attribute(X + "Name")?.Remove();

        // Avalonia DataGrid columns expose CellTheme/CellStyleClasses instead of per-column styles.
        if (local is "DataGridTemplateColumn" or "DataGridTextColumn" or "DataGridCheckBoxColumn"
            or "DataGridComboBoxColumn")
        {
            foreach (var name in new[] { "ElementStyle", "EditingElementStyle", "HeaderStyle", "FocusVisualStyle" })
                e.Attribute(name)?.Remove();
        }

        if (local == "ScaleTransform")
        {
            e.Attribute("CenterX")?.Remove();
            e.Attribute("CenterY")?.Remove();
        }

        // Avalonia's ContentPresenter has no ContentSource; bind the template property instead.
        if (local == "ContentPresenter")
        {
            var source = e.Attribute("ContentSource")?.Value;
            if (source != null)
            {
                e.Attribute("ContentSource")!.Remove();
                e.SetAttributeValue("Content", "{TemplateBinding " + source + "}");
            }
        }

        // Unprefixed scroll-bar visibility only exists on DataGrid; everywhere else it is attached.
        if (local is not ("DataGrid" or "ScrollViewer"))
        {
            foreach (var name in new[] { "VerticalScrollBarVisibility", "HorizontalScrollBarVisibility" })
            {
                var a = e.Attribute(name);
                if (a == null) continue;
                var value = a.Value;
                a.Remove();
                e.SetAttributeValue("ScrollViewer." + name, value);
            }
        }

        var dash = e.Attribute("StrokeDashArray");
        if (dash != null && dash.Value.Contains(' ') && !dash.Value.Contains(','))
            dash.Value = string.Join(",", dash.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        var effect = e.Attribute("Effect");
        if (effect != null)
        {
            effect.Remove();
            e.SetAttributeValue("BoxShadow", "0 2 8 0 #1A000000");
        }

        if (local == "DataGrid")
        {
            e.Attribute("ColumnHeaderStyle")?.Remove();
            e.Attribute("CellStyle")?.Remove();
            e.Attribute("RowStyle")?.Remove();
        }
    }

    private void DropUnsupported(XElement e)
    {
        var local = e.Name.LocalName;
        foreach (var a in e.Attributes().ToList())
        {
            if (a.IsNamespaceDeclaration) continue;
            var name = a.Name.LocalName;
            if (Names.DropAttached.Contains(name))
            {
                a.Remove();
                continue;
            }
            if (Names.DropAnywhere.Contains(name))
            {
                a.Remove();
                continue;
            }
            if (local == "Window" && Names.DropOnWindow.Contains(name)) a.Remove();
            if (local == "DataGrid" && Names.DropOnDataGrid.Contains(name)) a.Remove();
            if (local is "ComboBox" or "ListBox" or "ListBoxItem" && Names.DropOnSelector.Contains(name)) a.Remove();
            if (name.Contains("VirtualizingPanel") || name.Contains("VirtualizingStackPanel")
                || name.Contains("RenderOptions") || name.Contains("TextOptions")
                || name.StartsWith("SpellCheck.", StringComparison.Ordinal))
                a.Remove();
            if (name.StartsWith("ToolTipService.", StringComparison.Ordinal))
            {
                var value = a.Value;
                a.Remove();
                e.SetAttributeValue("ToolTip.ShowDelay", value);
            }
        }

        if (local is "EventSetter" or "BooleanToVisibilityConverter" or "DropShadowEffect") e.Remove();
    }

    // ------------------------------------------------- data template triggers

    /// <summary>
    /// Avalonia has no <c>DataTemplate.Triggers</c>. Value matches become <c>Tag</c> attribute
    /// selectors; boolean conditions become bound <c>Classes.x</c> plus class selectors; a null/empty
    /// match becomes a <c>StringConverters</c> binding.
    /// </summary>
    private void RewriteDataTemplates(XElement copy)
    {
        foreach (var dt in copy.Descendants().Where(e => e.Name.LocalName == "DataTemplate").ToList())
        {
            var trigHost = dt.Elements().FirstOrDefault(e => e.Name.LocalName == "DataTemplate.Triggers");
            if (trigHost == null) continue;
            var tplRoot = dt.Elements().FirstOrDefault(e => e.Name.LocalName != "DataTemplate.Triggers");
            if (tplRoot == null) { trigHost.Remove(); continue; }

            var byName = new Dictionary<string, XElement>(StringComparer.Ordinal);
            foreach (var d in tplRoot.DescendantsAndSelf())
            {
                var n = d.Attribute(X + "Name")?.Value;
                if (n != null) byName[n] = d;
            }

            var styles = new List<XElement>();
            var baseStyles = new Dictionary<string, XElement>(StringComparer.Ordinal);
            var index = 0;

            foreach (var trig in trigHost.Elements().ToList())
            {
                var kind = trig.Name.LocalName;
                var conds = Conditions(trig).ToList();
                if (kind is not ("DataTrigger" or "MultiDataTrigger"))
                {
                    _warnings.Add($"unsupported {kind} in DataTemplate");
                    continue;
                }

                var setters = trig.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
                if (setters.Count == 0 || conds.Count == 0) continue;

                // (1) item-value match: <DataTrigger Binding="{Binding}" Value="URL">
                if (conds.All(IsItemBinding))
                {
                    var value = conds[0].Attribute("Value")?.Value ?? "";
                    foreach (var s in setters)
                    {
                        var target = s.Attribute("TargetName")?.Value;
                        var prop = s.Attribute("Property")?.Value;
                        if (target == null || prop == null || !byName.TryGetValue(target, out var el))
                        {
                            _warnings.Add("value trigger target missing");
                            continue;
                        }
                        el.SetAttributeValue("Tag", "{Binding}");
                        MoveDefaultToBase(el, target, prop, baseStyles);
                        var setter = new XElement(Av + "Setter",
                            new XAttribute("Property", MapSetterProp(prop)),
                            new XAttribute("Value", s.Attribute("Value")?.Value ?? ""));
                        NormalizeMultilineSetter(setter);
                        styles.Add(new XElement(Av + "Style",
                            new XAttribute("Selector", TypeOf(el) + "#" + target + "[Tag=" + value + "]"),
                            setter));
                    }
                    index++;
                    continue;
                }

                // (2) null / empty match.
                var first = conds[0];
                var rawValue = first.Attribute("Value")?.Value ?? "";
                if (conds.Count == 1 && (rawValue is "{x:Null}" or ""))
                {
                    var path = BindingPath(first);
                    var onlyVisibility = setters.All(s => s.Attribute("Property")?.Value == "Visibility");
                    if (path != null && onlyVisibility)
                    {
                        foreach (var s in setters)
                        {
                            var target = s.Attribute("TargetName")?.Value;
                            if (target == null || !byName.TryGetValue(target, out var el)) continue;
                            el.SetAttributeValue("IsVisible",
                                "{Binding " + path + ", Converter={x:Static StringConverters.IsNotNullOrEmpty}}");
                        }
                        index++;
                        continue;
                    }
                    _warnings.Add($"null-match trigger on {path ?? "?"} not expressible");
                    index++;
                    continue;
                }

                // (3) boolean conditions → bound classes + class selector.
                var okFlags = true;
                var condClasses = new List<(string binding, string cls)>();
                var classIndex = 0;
                foreach (var c in conds)
                {
                    var path = BindingPath(c);
                    var v = c.Attribute("Value")?.Value ?? "";
                    if (path == null) { okFlags = false; break; }
                    var cls = "t" + index + "_" + classIndex++;
                    var negate = string.Equals(v, "False", StringComparison.OrdinalIgnoreCase);
                    condClasses.Add((negate ? "!" + path : path, cls));
                }
                if (!okFlags) { _warnings.Add("boolean trigger binding not understood"); index++; continue; }

                var suffix = string.Concat(condClasses.Select(c => "." + c.cls));
                var anyTarget = false;
                foreach (var s in setters)
                {
                    var target = s.Attribute("TargetName")?.Value;
                    var prop = s.Attribute("Property")?.Value;
                    if (target == null || prop == null || !byName.TryGetValue(target, out var el))
                    {
                        _warnings.Add("trigger target missing");
                        continue;
                    }
                    anyTarget = true;
                    foreach (var (binding, cls) in condClasses)
                        if (el.Attribute("Classes." + cls) == null)
                            el.SetAttributeValue("Classes." + cls, "{Binding " + binding + "}");
                    MoveDefaultToBase(el, target, prop, baseStyles);
                    var setter = new XElement(Av + "Setter",
                        new XAttribute("Property", MapSetterProp(prop)),
                        new XAttribute("Value", s.Attribute("Value")?.Value ?? ""));
                    NormalizeMultilineSetter(setter);
                    styles.Add(new XElement(Av + "Style",
                        new XAttribute("Selector", TypeOf(el) + "#" + target + suffix),
                        setter));
                }
                if (!anyTarget) _warnings.Add("boolean trigger had no resolvable target");
                index++;
            }

            if (styles.Count == 0) { trigHost.Remove(); continue; }

            var host = new XElement(Av + tplRoot.Name.LocalName + ".Styles");
            foreach (var b in baseStyles.Values) host.Add(b);
            foreach (var st in styles) host.Add(st);
            tplRoot.AddFirst(host);
            trigHost.Remove();
        }
    }

    private static void NormalizeMultilineSetter(XElement setter)
    {
        var value = setter.Attribute("Value")?.Value;
        if (value is "Collapsed" or "Hidden") setter.SetAttributeValue("Value", "False");
        else if (value == "Visible") setter.SetAttributeValue("Value", "True");
    }

    private void HoistRemainingTriggers(XElement copy)
    {
        foreach (var host in copy.Descendants()
                     .Where(e => e.Name.LocalName.EndsWith(".Triggers", StringComparison.Ordinal)).ToList())
            host.Remove();
    }

    // ---------------------------------------------------------------- root assembly

    /// <summary>
    /// A markup file whose root is a bare <c>ResourceDictionary</c> becomes an Avalonia
    /// <c>Styles</c> document: brushes go to <c>Styles.Resources</c>, styles stay as selector styles.
    /// </summary>
    private XElement RebuildStyleDictionary(XElement content)
    {
        var styles = new XElement(Av + "Styles");
        styles.SetAttributeValue(XNamespace.Xmlns + "x", X.NamespaceName);
        var resources = new List<XElement>();

        foreach (var child in content.Elements())
        {
            var ln = child.Name.LocalName;
            if (ln == "Style") continue;
            if (ln == "ResourceDictionary.MergedDictionaries")
            {
                foreach (var inc in child.Descendants()
                             .Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute("Source") != null))
                    styles.Add(new XElement(Av + "StyleInclude",
                        new XAttribute("Source", IncludePath(inc.Attribute("Source")!.Value))));
                continue;
            }
            if (ln is "ControlTemplate" or "BooleanToVisibilityConverter" or "DropShadowEffect") continue;
            if (ln.EndsWith(".Triggers", StringComparison.Ordinal)) continue;
            resources.Add(new XElement(child));
        }

        resources.AddRange(_themes.Select(t => new XElement(t)));
        if (resources.Count > 0) styles.Add(new XElement(Av + "Styles.Resources", resources));
        foreach (var s in _emittedStyles) styles.Add(s);
        return styles;
    }

    private XElement Rebuild(XElement content)
    {
        var rootLocal = content.Name.LocalName;
        var newRoot = new XElement(content);
        newRoot.SetAttributeValue(XNamespace.Xmlns + "x", X.NamespaceName);

        var resources = newRoot.Elements().FirstOrDefault(e =>
            e.Name.LocalName is "Window.Resources" or "UserControl.Resources" or "Grid.Resources" or "Control.Resources");

        var keptResources = new List<XElement>();
        var includes = new List<XElement>();
        if (resources != null)
        {
            var dict = resources.Elements().FirstOrDefault(e => e.Name.LocalName == "ResourceDictionary");
            var source = dict ?? resources;
            var merged = source.Elements().FirstOrDefault(e => e.Name.LocalName == "ResourceDictionary.MergedDictionaries");
            if (merged != null)
                foreach (var inc in merged.Descendants()
                             .Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute("Source") != null))
                    includes.Add(new XElement(Av + "StyleInclude",
                        new XAttribute("Source", IncludePath(inc.Attribute("Source")!.Value))));

            foreach (var child in source.Elements())
            {
                var ln = child.Name.LocalName;
                if (ln is "ResourceDictionary.MergedDictionaries") continue;
                if (ln == "Style") continue;
                if (ln is "ControlTemplate" or "BooleanToVisibilityConverter" or "DropShadowEffect") continue;
                keptResources.Add(new XElement(child));
            }
            resources.Remove();
        }

        keptResources.AddRange(_themes.Select(t => new XElement(t)));

        var stylesHost = new XElement(Av + rootLocal + ".Styles");
        if (newRoot.Descendants(Av + "DataGrid").Any())
            stylesHost.Add(new XElement(Av + "StyleInclude",
                new XAttribute("Source", "avares://Avalonia.Controls.DataGrid/Themes/Simple.xaml")));
        foreach (var inc in includes) stylesHost.Add(inc);
        foreach (var s in _emittedStyles) stylesHost.Add(s);

        // Resources come before Styles: a Style that uses {StaticResource} on a resource defined
        // by the same view needs the dictionary to exist by the time the style is parsed.
        if (stylesHost.Elements().Any()) newRoot.AddFirst(stylesHost);
        if (keptResources.Count > 0)
            newRoot.AddFirst(new XElement(Av + rootLocal + ".Resources", keptResources));

        return newRoot;
    }

    private static string IncludePath(string wpfSource)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(wpfSource.Replace('/', '\\'));
        var target = name switch
        {
            "Colors" => "ColorsStyles",
            "Controls" => "CommonSettingsStyles",
            "QuickSetup" => "QuickSetupStyles",
            "PluginPanel" => "PluginPanelStyles",
            _ => name + "Styles"
        };
        return $"avares://VPetLLM/UI/Avalonia/Settings/{target}.axaml";
    }

    private static void RemoveEmptyPropertyElements(XElement root)
    {
        foreach (var e in root.Descendants()
                     .Where(e => e.Name.LocalName.Contains('.') && !e.Elements().Any()
                                 && !e.Nodes().OfType<XText>().Any(t => t.Value.Trim().Length > 0)).ToList())
            e.Remove();
    }
}

internal static class XExt
{
    public static XName Key(this XNamespace x) => x + "Key";
}
