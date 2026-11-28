using System;
using System.Collections.Generic;

namespace UiGen;

/// <summary>Type / property / event name tables for WPF → Avalonia conversion.</summary>
internal static class Names
{
    /// <summary>WPF element name → Avalonia element name.</summary>
    public static readonly Dictionary<string, string> Elements = new(StringComparer.Ordinal)
    {
        ["PasswordBox"] = "TextBox",
        ["Frame"] = "ContentControl",
        ["TextBoxBase"] = "TextBox",
        ["SpellCheck"] = "Control",
    };

    /// <summary>WPF property name → Avalonia property name.</summary>
    public static readonly Dictionary<string, string> Properties = new(StringComparer.Ordinal)
    {
        ["Visibility"] = "IsVisible",
        ["ToolTip"] = "ToolTip.Tip",
        ["SystemDecorations"] = "WindowDecorations",
        ["ItemContainerStyle"] = "ItemContainerTheme",
    };

    /// <summary>WPF routed event name → Avalonia event name (single best candidate).</summary>
    public static readonly Dictionary<string, string> Events = new(StringComparer.Ordinal)
    {
        ["MouseLeftButtonUp"] = "PointerReleased",
        ["MouseLeftButtonDown"] = "PointerPressed",
        ["MouseRightButtonUp"] = "PointerReleased",
        ["MouseDoubleClick"] = "DoubleTapped",
        ["MouseEnter"] = "PointerEntered",
        ["MouseLeave"] = "PointerExited",
        ["MouseMove"] = "PointerMoved",
        ["MouseWheel"] = "PointerWheelChanged",
        ["PreviewMouseWheel"] = "PointerWheelChanged",
        ["PreviewMouseDown"] = "PointerPressed",
        ["PreviewMouseUp"] = "PointerReleased",
        ["PreviewKeyDown"] = "KeyDown",
        ["PreviewKeyUp"] = "KeyUp",
        ["Checked"] = "IsCheckedChanged",
        ["Unchecked"] = "IsCheckedChanged",
        ["Indeterminate"] = "IsCheckedChanged",
        ["PasswordChanged"] = "TextChanged",
        ["ScrollViewer.ScrollChanged"] = "ScrollChanged",
        ["Loaded"] = "Loaded",
        ["Unloaded"] = "Unloaded",
        ["Click"] = "Click",
        ["TextChanged"] = "TextChanged",
        ["SelectionChanged"] = "SelectionChanged",
        ["KeyDown"] = "KeyDown",
        ["KeyUp"] = "KeyUp",
        ["SizeChanged"] = "SizeChanged",
        ["DataContextChanged"] = "DataContextChanged",
        ["Sorting"] = "Sorting",
        ["Closing"] = "Closing",
        ["Closed"] = "Closed",
        ["Activated"] = "Activated",
        ["Deactivated"] = "Deactivated",
        ["ValueChanged"] = "ValueChanged",
    };

    /// <summary>Event-argument types each Avalonia event name expects.</summary>
    public static readonly Dictionary<string, string[]> EventArgs = new(StringComparer.Ordinal)
    {
        ["Click"] = new[] { "RoutedEventArgs", "EventArgs" },
        ["IsCheckedChanged"] = new[] { "RoutedEventArgs", "EventArgs" },
        ["Loaded"] = new[] { "RoutedEventArgs", "EventArgs" },
        ["Unloaded"] = new[] { "RoutedEventArgs", "EventArgs" },
        ["PointerReleased"] = new[] { "PointerReleasedEventArgs", "PointerEventArgs" },
        ["PointerPressed"] = new[] { "PointerPressedEventArgs", "PointerEventArgs" },
        ["Tapped"] = new[] { "TappedEventArgs", "RoutedEventArgs" },
        ["DoubleTapped"] = new[] { "TappedEventArgs", "RoutedEventArgs" },
        ["PointerEntered"] = new[] { "PointerEventArgs", "RoutedEventArgs" },
        ["PointerExited"] = new[] { "PointerEventArgs", "RoutedEventArgs" },
        ["PointerMoved"] = new[] { "PointerEventArgs", "RoutedEventArgs" },
        ["PointerWheelChanged"] = new[] { "PointerWheelEventArgs", "RoutedEventArgs" },
        ["KeyDown"] = new[] { "KeyEventArgs", "RoutedEventArgs" },
        ["KeyUp"] = new[] { "KeyEventArgs", "RoutedEventArgs" },
        ["TextChanged"] = new[] { "TextChangedEventArgs", "RoutedEventArgs" },
        ["SelectionChanged"] = new[] { "SelectionChangedEventArgs", "RoutedEventArgs" },
        ["SizeChanged"] = new[] { "SizeChangedEventArgs", "EventArgs" },
        ["DataContextChanged"] = new[] { "EventArgs" },
        ["Sorting"] = new[] { "DataGridColumnEventArgs", "EventArgs" },
        ["ValueChanged"] = new[] { "RangeBaseValueChangedEventArgs", "RoutedEventArgs" },
        ["Closing"] = new[] { "WindowClosingEventArgs", "EventArgs" },
        ["Closed"] = new[] { "EventArgs" },
        ["Activated"] = new[] { "EventArgs" },
        ["Deactivated"] = new[] { "EventArgs" },
    };

    /// <summary>Attached properties dropped outright (no Avalonia counterpart).</summary>
    public static readonly HashSet<string> DropAttached = new(StringComparer.Ordinal)
    {
        "ScrollViewer.CanContentScroll",
        "VirtualizingPanel.IsVirtualizing",
        "VirtualizingPanel.VirtualizationMode",
        "VirtualizingPanel.ScrollUnit",
        "VirtualizingPanel.CacheLength",
        "VirtualizingPanel.CacheLengthUnit",
        "RenderOptions.BitmapScalingMode",
        "RenderOptions.EdgeMode",
        "TextOptions.TextFormattingMode",
        "TextOptions.TextRenderingMode",
        "TextOptions.TextHintingMode",
    };

    /// <summary>Plain attributes dropped on Window roots.</summary>
    public static readonly HashSet<string> DropOnWindow = new(StringComparer.Ordinal)
    {
        "ResizeMode",
        "WindowStyle",
        "AllowsTransparency",
        "ShowInTaskbar",
        "Topmost",
        "UseLayoutRounding",
        "TextOptions.TextFormattingMode",
        "TextOptions.TextRenderingMode",
        "RenderOptions.BitmapScalingMode",
    };

    /// <summary>Plain attributes dropped on DataGrid.</summary>
    public static readonly HashSet<string> DropOnDataGrid = new(StringComparer.Ordinal)
    {
        "CanUserAddRows", "CanUserDeleteRows", "CanUserResizeRows",
        "HeadersVisibility", "GridLinesVisibility", "RowHeaderWidth",
        "ColumnHeaderStyle", "CellStyle", "RowStyle",
        "AlternatingRowBackground", "RowBackground",
        "SelectionUnit", "ClipboardCopyMode", "EnableRowVirtualization",
        "EnableColumnVirtualization", "CanUserResizeColumns",
        "ColumnWidth", "RowDetailsVisibilityMode", "FrozenColumnCount",
        "VerticalContentAlignment", "MinRowHeight", "CanUserResizeRows",
    };

    /// <summary>Attributes dropped on selector controls (ComboBox/ListBox/ListBoxItem).</summary>
    public static readonly HashSet<string> DropOnSelector = new(StringComparer.Ordinal)
    {
        "HorizontalContentAlignment", "VerticalContentAlignment", "ContentTemplate",
        "DisplayMemberPath", "SelectedValuePath", "ItemContainerStyle",
    };

    /// <summary>Attributes dropped on every element.</summary>
    public static readonly HashSet<string> DropAnywhere = new(StringComparer.Ordinal)
    {
        "SnapsToDevicePixels",
        "LineStackingStrategy",
        "FocusVisualStyle",
        "ColumnsInlinesMode",
    };

    /// <summary>Style setters that reference WPF-only members and are dropped from style output.</summary>
    private static readonly HashSet<string> UnsupportedSetters = new(StringComparer.Ordinal)
    {
        "ElementStyle", "EditingElementStyle", "HeaderStyle", "FocusVisualStyle",
        "ColumnHeaderStyle", "CellStyle", "RowStyle",
        "SnapsToDevicePixels", "LineStackingStrategy",
        "BasedOn", "Setter.Value",
    };

    /// <summary>DataGrid members WPF has and Avalonia does not (verified by reflection).</summary>
    public static readonly HashSet<string> UnsupportedDataGridSetters = new(StringComparer.Ordinal)
    {
        "AlternatingRowBackground", "CanUserResizeRows", "SelectionUnit", "MinRowHeight",
        "EnableRowVirtualization", "EnableColumnVirtualization", "VerticalContentAlignment",
        "CanUserAddRows", "CanUserDeleteRows",
    };

    /// <summary>Events that only exist on one Avalonia control family.</summary>
    private static readonly Dictionary<string, string[]> EventOwners = new(StringComparer.Ordinal)
    {
        ["TextChanged"] = new[] { "TextBox", "AutoCompleteBox", "NumericUpDown" },
        ["ScrollChanged"] = new[] { "ScrollViewer" },
        ["IsCheckedChanged"] = new[] { "ToggleButton", "CheckBox", "RadioButton", "MenuItem" },
        ["Sorting"] = new[] { "DataGrid" },
    };

    /// <summary>True when the resolved event actually exists on the owning control.</summary>
    public static bool EventSupported(string eventName, string ownerType)
    {
        if (!EventOwners.TryGetValue(eventName, out var owners)) return true;
        return Array.IndexOf(owners, ownerType) >= 0;
    }

    public static bool IsSupportedSetter(string property, string ownerType)
    {
        var name = StripOwner(property);
        if (UnsupportedSetters.Contains(name)) return false;
        if (name == "InitialShowDelay") return false;
        if (ownerType == "DataGrid" && UnsupportedDataGridSetters.Contains(name)) return false;
        if (name is "HorizontalContentAlignment" or "VerticalContentAlignment")
            return ownerType is not ("ListBox" or "ListBoxItem" or "DataGrid" or "ComboBox");
        if (name is "DisplayMemberPath" or "SelectedValuePath" or "ContentTemplate" or "ItemContainerStyle")
            return ownerType != "ComboBox";
        return true;
    }

    public static string MapSetterProperty(string property, string ownerType)
    {
        var name = property.Trim();
        if (name.Contains('.'))
        {
            var head = name[..name.IndexOf('.')];
            var tail = name[(name.IndexOf('.') + 1)..];
            if (head is "TextBlock" or "TextElement" or "Control") return tail;
            if (head is "ScrollViewer") return name;
            return tail.Length > 0 ? tail : name;
        }
        if (Properties.TryGetValue(name, out var mapped)) return mapped;
        // Unprefixed scroll-bar visibility only exists on DataGrid; elsewhere it is attached.
        if (name is "VerticalScrollBarVisibility" or "HorizontalScrollBarVisibility")
            return ownerType == "DataGrid" ? name : "ScrollViewer." + name;
        return name;
    }

    private static string StripOwner(string property)
    {
        var dot = property.LastIndexOf('.');
        return dot < 0 ? property : property[(dot + 1)..];
    }
}
