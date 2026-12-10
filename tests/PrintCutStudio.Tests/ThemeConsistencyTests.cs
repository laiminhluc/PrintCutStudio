using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace PrintCutStudio.Tests;

/// <summary>
/// Automated Light/Dark WPF theme regression guards.
/// Runs on every `dotnet test PrintCutStudio.sln` to prevent invisible text, unthemed popups
/// (e.g. Aero2 white ContextMenu in Dark Mode), missing theme tokens, or hardcoded UI colors.
/// </summary>
public sealed class ThemeConsistencyTests
{
    private static readonly XNamespace WpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    // Interactive / popup WPF controls that fall back to light Aero2 system templates unless explicitly styled in ControlStyles.xaml
    private static readonly HashSet<string> ControlsRequiringExplicitThemeStyle = new(StringComparer.Ordinal)
    {
        "Button", "CheckBox", "ComboBox", "ComboBoxItem", "ContextMenu",
        "DataGrid", "DatePicker", "Expander", "GroupBox",
        "ListBox", "ListBoxItem", "ListView", "Menu", "MenuItem",
        "PasswordBox", "ProgressBar", "RadioButton", "ScrollBar",
        "Separator", "Slider", "TabControl", "TabItem", "TextBox", "ToolTip", "TreeView"
    };

    private static string FindAppDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "PrintCutStudio.App");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/PrintCutStudio.App from test base directory.");
    }

    private static Dictionary<string, (byte A, byte R, byte G, byte B)> LoadThemeColors(string xamlPath)
    {
        var doc = XDocument.Load(xamlPath);
        var map = new Dictionary<string, (byte, byte, byte, byte)>(StringComparer.Ordinal);
        foreach (var el in doc.Root!.Elements(WpfNs + "SolidColorBrush"))
        {
            string? key = el.Attribute(XNs + "Key")?.Value;
            string? colorHex = el.Attribute("Color")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(key), $"Missing x:Key on SolidColorBrush in {Path.GetFileName(xamlPath)}");
            Assert.False(string.IsNullOrWhiteSpace(colorHex), $"Missing Color on brush '{key}' in {Path.GetFileName(xamlPath)}");
            map[key!] = ParseHexColor(colorHex!);
        }
        return map;
    }

    private static (byte A, byte R, byte G, byte B) ParseHexColor(string hex)
    {
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6)
            return (255,
                byte.Parse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        if (s.Length == 8)
            return (
                byte.Parse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                byte.Parse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        throw new FormatException($"Unsupported hex color format: '{hex}'");
    }

    private static double ContrastRatio((byte A, byte R, byte G, byte B) fg, (byte A, byte R, byte G, byte B) bg)
    {
        static double Channel(byte c)
        {
            double s = c / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Lum((byte A, byte R, byte G, byte B) col)
            => 0.2126 * Channel(col.R) + 0.7152 * Channel(col.G) + 0.0722 * Channel(col.B);

        double l1 = Lum(fg);
        double l2 = Lum(bg);
        if (l1 < l2) (l1, l2) = (l2, l1);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    [Fact]
    public void DarkAndLightThemes_HaveIdenticalBrushKeys()
    {
        string themesDir = Path.Combine(FindAppDir(), "Themes");
        var dark = LoadThemeColors(Path.Combine(themesDir, "DarkTheme.xaml"));
        var light = LoadThemeColors(Path.Combine(themesDir, "LightTheme.xaml"));

        var missingInLight = dark.Keys.Except(light.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();
        var missingInDark = light.Keys.Except(dark.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();

        Assert.True(missingInLight.Count == 0, $"Keys present in DarkTheme.xaml but missing in LightTheme.xaml: {string.Join(", ", missingInLight)}");
        Assert.True(missingInDark.Count == 0, $"Keys present in LightTheme.xaml but missing in DarkTheme.xaml: {string.Join(", ", missingInDark)}");
    }

    [Fact]
    public void DarkAndLightThemes_MeetReadabilityContrastOnAllSurfaces()
    {
        string themesDir = Path.Combine(FindAppDir(), "Themes");
        var themeFiles = new[] { "DarkTheme.xaml", "LightTheme.xaml" };
        var primarySurfaces = new[]
        {
            "WindowBg", "ToolbarBg", "PanelBg", "CardBg", "PopupBg",
            "InputBg", "HoverBg", "SelectedBg", "SelectedInactiveBg", "StatusBarBg", "WarningBannerBg"
        };
        var secondarySurfaces = new[] { "WindowBg", "PanelBg", "CardBg", "PopupBg" };
        var white = ((byte)255, (byte)255, (byte)255, (byte)255);

        foreach (string file in themeFiles)
        {
            var colors = LoadThemeColors(Path.Combine(themesDir, file));

            foreach (string surface in primarySurfaces)
            {
                double ratio = ContrastRatio(colors["TextPrimary"], colors[surface]);
                Assert.True(ratio >= 4.5, $"{file}: TextPrimary on {surface} contrast ratio is {ratio:F2}:1 (< 4.5:1 WCAG AA).");
            }

            foreach (string surface in secondarySurfaces)
            {
                double ratio = ContrastRatio(colors["TextSecondary"], colors[surface]);
                Assert.True(ratio >= 3.0, $"{file}: TextSecondary on {surface} contrast ratio is {ratio:F2}:1 (< 3.0:1).");
            }

            double dangerBannerRatio = ContrastRatio(colors["DangerBannerText"], colors["DangerBannerBg"]);
            Assert.True(dangerBannerRatio >= 4.5, $"{file}: DangerBannerText on DangerBannerBg contrast ratio is {dangerBannerRatio:F2}:1 (< 4.5:1).");

            double whiteOnAccent = ContrastRatio(white, colors["AccentBrush"]);
            Assert.True(whiteOnAccent >= 3.0, $"{file}: White text on AccentBrush contrast ratio is {whiteOnAccent:F2}:1 (< 3.0:1).");

            double whiteOnDanger = ContrastRatio(white, colors["DangerBrush"]);
            Assert.True(whiteOnDanger >= 3.0, $"{file}: White text on DangerBrush contrast ratio is {whiteOnDanger:F2}:1 (< 3.0:1).");
        }
    }

    [Fact]
    public void AllWindows_DeclareDynamicWindowBgAndTextPrimary()
    {
        string appDir = FindAppDir();
        var xamlFiles = Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

        int checkedWindows = 0;
        foreach (string path in xamlFiles)
        {
            var doc = XDocument.Load(path);
            if (doc.Root?.Name != WpfNs + "Window")
                continue;

            checkedWindows++;
            string file = Path.GetFileName(path);
            string? bg = doc.Root.Attribute("Background")?.Value;
            string? fg = doc.Root.Attribute("Foreground")?.Value;

            Assert.Equal("{DynamicResource WindowBg}", bg);
            Assert.Equal("{DynamicResource TextPrimary}", fg);
        }

        Assert.True(checkedWindows >= 8, $"Expected >= 8 Window XAML files checked, found {checkedWindows}.");
    }

    [Fact]
    public void AllInteractiveAndPopupControlsUsedInViews_HaveExplicitStyleInControlStyles()
    {
        string appDir = FindAppDir();
        string controlStylesPath = Path.Combine(appDir, "Themes", "ControlStyles.xaml");
        var styleDoc = XDocument.Load(controlStylesPath);

        // Collect all implicit (unkeyed) <Style TargetType="..."> definitions in ControlStyles.xaml
        var styledTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var style in styleDoc.Root!.Elements(WpfNs + "Style"))
        {
            if (style.Attribute(XNs + "Key") != null)
                continue;
            string? target = style.Attribute("TargetType")?.Value;
            if (!string.IsNullOrWhiteSpace(target))
                styledTypes.Add(target.Replace("{x:Type ", "", StringComparison.Ordinal).TrimEnd('}').Trim());
        }

        var viewFiles = Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) &&
                        !p.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase) &&
                        !p.EndsWith("ControlStyles.xaml", StringComparison.OrdinalIgnoreCase));

        var violations = new List<string>();
        foreach (string file in viewFiles)
        {
            var doc = XDocument.Load(file);
            foreach (var el in doc.Descendants())
            {
                if (el.Name.Namespace != WpfNs)
                    continue;
                string typeName = el.Name.LocalName;
                if (ControlsRequiringExplicitThemeStyle.Contains(typeName) && !styledTypes.Contains(typeName))
                    violations.Add($"{Path.GetFileName(file)} uses <{typeName}> without an implicit Dark/Light <Style TargetType=\"{typeName}\"> in ControlStyles.xaml");
            }
        }

        Assert.True(violations.Count == 0, "Unthemed WPF controls detected:\n" + string.Join("\n", violations.Distinct()));
    }

    [Fact]
    public void AllViewsAndStyles_UseDynamicResourceForThemeBrushesAndAvoidUnapprovedHardcodedColors()
    {
        string appDir = FindAppDir();
        var themeKeys = LoadThemeColors(Path.Combine(appDir, "Themes", "DarkTheme.xaml")).Keys.ToHashSet(StringComparer.Ordinal);

        var xamlFiles = Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) &&
                        !p.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase));

        var brushAttributes = new[] { "Background", "Foreground", "BorderBrush", "Fill", "Stroke", "CaretBrush", "SelectionBrush" };
        var staticBrushRegex = new Regex(@"\{StaticResource\s+([A-Za-z0-9_]+)\}", RegexOptions.Compiled);
        var violations = new List<string>();

        foreach (string file in xamlFiles)
        {
            string fileName = Path.GetFileName(file);
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);

            foreach (var el in doc.Descendants())
            {
                foreach (var attr in el.Attributes())
                {
                    string val = attr.Value.Trim();

                    // 1. Theme color tokens MUST ALWAYS use DynamicResource (never StaticResource, which freezes Dark/Light switching!)
                    foreach (Match m in staticBrushRegex.Matches(val))
                    {
                        string resKey = m.Groups[1].Value;
                        if (themeKeys.Contains(resKey))
                        {
                            int line = ((System.Xml.IXmlLineInfo)attr).LineNumber;
                            violations.Add($"{fileName}:{line}: uses {{StaticResource {resKey}}} instead of {{DynamicResource {resKey}}}");
                        }
                    }

                    // 2. Reject hardcoded hex/named colors on UI brush properties (both direct attributes and Style/Trigger Setters)
                    string? effectiveBrushProp = null;
                    if (brushAttributes.Contains(attr.Name.LocalName, StringComparer.Ordinal))
                    {
                        effectiveBrushProp = attr.Name.LocalName;
                    }
                    else if (el.Name.LocalName == "Setter" && attr.Name.LocalName == "Value")
                    {
                        string? setterProp = el.Attribute("Property")?.Value;
                        if (setterProp != null && brushAttributes.Any(b => setterProp.Equals(b, StringComparison.Ordinal) || setterProp.EndsWith("." + b, StringComparison.Ordinal)))
                            effectiveBrushProp = setterProp;
                    }

                    if (effectiveBrushProp == null)
                        continue;

                    if (val.StartsWith('{') || val.Equals("Transparent", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (IsApprovedDomainVisualColor(el, effectiveBrushProp, val))
                        continue;

                    int lineNo = ((System.Xml.IXmlLineInfo)attr).LineNumber;
                    violations.Add($"{fileName}:{lineNo}: hardcoded {effectiveBrushProp}=\"{val}\" on <{el.Name.LocalName}> — use a {{DynamicResource ...}} token from DarkTheme/LightTheme instead.");
                }
            }
        }

        Assert.True(violations.Count == 0, "Theme violations found:\n" + string.Join("\n", violations));
    }

    private static bool IsApprovedDomainVisualColor(XElement el, string attrName, string value)
    {
        // 1. Cut-line color picker swatches (explicit user-chosen vector cut colors)
        if (el.Name.LocalName == "RadioButton" &&
            el.Attribute("Style")?.Value.Contains("ColorSwatchRadio", StringComparison.Ordinal) == true &&
            attrName == "Background")
            return true;

        // 2. Cut-order legend indicator dots/lines (matching Skia canvas stroke colors)
        if (el.Name.LocalName is "Ellipse" or "Rectangle" && attrName == "Fill" &&
            el.Attribute("Width") != null && el.Attribute("Height") != null)
            return true;

        // 3. Simulated white paper backdrop behind sticker thumbnails (and translucent white badge on that white card)
        if (el.Name.LocalName == "Border" && attrName == "Background" &&
            value is "White" or "#CCFFFFFF" &&
            (el.Descendants(WpfNs + "Image").Any() || el.Descendants(WpfNs + "Path").Any()))
            return true;

        // 4. White foreground/checkmark explicitly placed on solid AccentBrush / DangerBrush surfaces
        if (value.Equals("White", StringComparison.OrdinalIgnoreCase))
        {
            if (el.Name.LocalName == "Path" && el.Attribute(XNs + "Name")?.Value == "CheckMark" && attrName == "Stroke")
                return true;

            if (el.Name.LocalName == "TextBlock" && attrName == "Foreground" &&
                el.Parent?.Attribute("Background")?.Value is "{DynamicResource AccentBrush}" or "{DynamicResource DangerBrush}")
                return true;

            if (el.Name.LocalName == "Setter" && attrName.EndsWith("Foreground", StringComparison.Ordinal))
            {
                bool hasAccentOrDangerSiblingBg = el.Parent?.Elements(WpfNs + "Setter").Any(s =>
                    s.Attribute("Property")?.Value == "Background" &&
                    s.Attribute("Value")?.Value is "{DynamicResource AccentBrush}" or "{DynamicResource DangerBrush}") == true;
                if (hasAccentOrDangerSiblingBg)
                    return true;
            }
        }

        return false;
    }
}
