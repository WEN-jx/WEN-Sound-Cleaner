using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.App.Services;

/// <summary>用户可选的主题偏好（WEN Studio Design System v2.0）。</summary>
public enum ThemePreference
{
    FollowSystem = 0,
    Dark = 1,
    Light = 2,
    WarmSlate = 3,
    Midnight = 4,
}

/// <summary>实际渲染的 4 套官方色板。</summary>
public enum ResolvedTheme
{
    Dark = 0,
    Light = 1,
    WarmSlate = 2,
    Midnight = 3,
}

public sealed record ThemeOption(ThemePreference Preference, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>完整语义色板（严格对应 WEN_STUDIO_DESIGN_SYSTEM.md 第六节）。</summary>
public sealed record ThemePalette(
    ResolvedTheme Theme,
    bool IsLight,
    string Canvas,
    string Panel,
    string Card,
    string Raised,
    string Hover,
    string Pressed,
    string AltRow,
    string BorderSubtle,
    string Border,
    string BorderStrong,
    string Text,
    string TextSecondary,
    string TextMuted,
    string Accent,
    string AccentHover,
    string AccentPressed,
    string AccentSoft,
    string AccentSoftHover,
    string AccentSoftPressed,
    string AccentBorder,
    string AccentFg,
    string Ok,
    string OkSoft,
    string OkBorder,
    string Warn,
    string WarnSoft,
    string WarnBorder,
    string Danger,
    string DangerHover,
    string DangerPressed,
    string DangerSoft,
    string DangerSoftHover,
    string DangerSoftPressed,
    string DangerBorder,
    string DangerFg,
    string ScrollThumb,
    string ScrollThumbHover)
{
    public IReadOnlyList<(string Key, string Hex)> ToBrushEntries() =>
    [
        ("AudioToolCanvasBrush", Canvas),
        ("AudioToolPanelBrush", Panel),
        ("AudioToolBackgroundBrush", Canvas),
        ("AudioToolCardBrush", Card),
        ("AudioToolRaisedBrush", Raised),
        ("AudioToolSunkenBrush", Canvas),
        ("AudioToolHoverBrush", Hover),
        ("AudioToolPressedBrush", Pressed),
        ("AudioToolAltRowBrush", AltRow),
        ("AudioToolBorderSubtleBrush", BorderSubtle),
        ("AudioToolBorderBrush", Border),
        ("AudioToolBorderStrongBrush", BorderStrong),
        ("AudioToolTextBrush", Text),
        ("AudioToolTextSecondaryBrush", TextSecondary),
        ("AudioToolTextMutedBrush", TextMuted),
        ("AudioToolAccentBrush", Accent),
        ("AudioToolAccentHoverBrush", AccentHover),
        ("AudioToolAccentPressedBrush", AccentPressed),
        ("AudioToolAccentSoftBrush", AccentSoft),
        ("AudioToolAccentSoftHoverBrush", AccentSoftHover),
        ("AudioToolAccentSoftPressedBrush", AccentSoftPressed),
        ("AudioToolAccentBorderBrush", AccentBorder),
        ("AudioToolAccentFgBrush", AccentFg),
        ("AudioToolOkBrush", Ok),
        ("AudioToolOkSoftBrush", OkSoft),
        ("AudioToolOkBorderBrush", OkBorder),
        ("AudioToolWarnBrush", Warn),
        ("AudioToolWarnSoftBrush", WarnSoft),
        ("AudioToolWarnBorderBrush", WarnBorder),
        ("AudioToolDangerBrush", Danger),
        ("AudioToolDangerHoverBrush", DangerHover),
        ("AudioToolDangerPressedBrush", DangerPressed),
        ("AudioToolDangerSoftBrush", DangerSoft),
        ("AudioToolDangerSoftHoverBrush", DangerSoftHover),
        ("AudioToolDangerSoftPressedBrush", DangerSoftPressed),
        ("AudioToolDangerBorderBrush", DangerBorder),
        ("AudioToolDangerFgBrush", DangerFg),
        ("AudioToolScrollThumbBrush", ScrollThumb),
        ("AudioToolScrollThumbHoverBrush", ScrollThumbHover),
    ];
}

/// <summary>
/// 多主题实时切换管理器（免重启热更新所有窗口、浮层、弹窗与系统托盘菜单）。
/// </summary>
public static class ThemeManager
{
    public static readonly IReadOnlyList<ThemeOption> Options =
    [
        new(ThemePreference.FollowSystem, "跟随系统"),
        new(ThemePreference.Dark, "黑夜工作室"),
        new(ThemePreference.Light, "明亮白天"),
        new(ThemePreference.WarmSlate, "石墨暖灰"),
        new(ThemePreference.Midnight, "午夜深蓝"),
    ];

    public static readonly ThemePalette DarkPalette = new(
        Theme: ResolvedTheme.Dark,
        IsLight: false,
        Canvas: "#FF121417",
        Panel: "#FF181B20",
        Card: "#FF1E2228",
        Raised: "#FF242931",
        Hover: "#FF2B313B",
        Pressed: "#FF343C48",
        AltRow: "#FF161A1F",
        BorderSubtle: "#FF262B34",
        Border: "#FF323944",
        BorderStrong: "#FF444D5B",
        Text: "#FFECEFF4",
        TextSecondary: "#FFA4AEBC",
        TextMuted: "#FF7E8A9B",
        Accent: "#FF2DD4A0",
        AccentHover: "#FF4CE0B3",
        AccentPressed: "#FF14B381",
        AccentSoft: "#FF112922",
        AccentSoftHover: "#FF183A30",
        AccentSoftPressed: "#FF0D211B",
        AccentBorder: "#FF1F5E4B",
        AccentFg: "#FF0B1310",
        Ok: "#FF34D399",
        OkSoft: "#FF122A22",
        OkBorder: "#FF1E5C45",
        Warn: "#FFF5B041",
        WarnSoft: "#FF2B2212",
        WarnBorder: "#FF5E461B",
        Danger: "#FFF06464",
        DangerHover: "#FFF57E7E",
        DangerPressed: "#FFD94C4C",
        DangerSoft: "#FF2D1719",
        DangerSoftHover: "#FF3C1E21",
        DangerSoftPressed: "#FF241214",
        DangerBorder: "#FF632A2E",
        DangerFg: "#FF140A0A",
        ScrollThumb: "#FF3A424E",
        ScrollThumbHover: "#FF505B6B");

    public static readonly ThemePalette LightPalette = new(
        Theme: ResolvedTheme.Light,
        IsLight: true,
        Canvas: "#FFEEF1F5",
        Panel: "#FFF6F8FA",
        Card: "#FFFFFFFF",
        Raised: "#FFF0F3F7",
        Hover: "#FFE5EAF1",
        Pressed: "#FFD8E0EA",
        AltRow: "#FFF7F9FC",
        BorderSubtle: "#FFE2E7EE",
        Border: "#FFCDD5E0",
        BorderStrong: "#FFAEBAC9",
        Text: "#FF171C24",
        TextSecondary: "#FF434E5E",
        TextMuted: "#FF5E6B7D",
        Accent: "#FF0B7D5B",
        AccentHover: "#FF096348",
        AccentPressed: "#FF074F39",
        AccentSoft: "#FFE2F6EF",
        AccentSoftHover: "#FFD2EFE5",
        AccentSoftPressed: "#FFBCE4D6",
        AccentBorder: "#FF86CFAF",
        AccentFg: "#FFFFFFFF",
        Ok: "#FF0E7A53",
        OkSoft: "#FFE2F6EE",
        OkBorder: "#FF8BD1B3",
        Warn: "#FF9A5D00",
        WarnSoft: "#FFFDF2DD",
        WarnBorder: "#FFE6C27A",
        Danger: "#FFC13333",
        DangerHover: "#FFA62828",
        DangerPressed: "#FF8B2020",
        DangerSoft: "#FFFDE8E8",
        DangerSoftHover: "#FFF9D6D6",
        DangerSoftPressed: "#FFF2BFC0",
        DangerBorder: "#FFE5A9A9",
        DangerFg: "#FFFFFFFF",
        ScrollThumb: "#FFBCC6D3",
        ScrollThumbHover: "#FF9AA8BA");

    public static readonly ThemePalette WarmSlatePalette = new(
        Theme: ResolvedTheme.WarmSlate,
        IsLight: false,
        Canvas: "#FF1A1917",
        Panel: "#FF23211E",
        Card: "#FF2A2724",
        Raised: "#FF322F2B",
        Hover: "#FF3B3732",
        Pressed: "#FF46413B",
        AltRow: "#FF201E1B",
        BorderSubtle: "#FF35322D",
        Border: "#FF433F39",
        BorderStrong: "#FF57524B",
        Text: "#FFF2EDE6",
        TextSecondary: "#FFB7AEA3",
        TextMuted: "#FF8F867B",
        Accent: "#FF2DD4A0",
        AccentHover: "#FF4CE0B3",
        AccentPressed: "#FF14B381",
        AccentSoft: "#FF132A23",
        AccentSoftHover: "#FF1B3A30",
        AccentSoftPressed: "#FF0E211B",
        AccentBorder: "#FF22634F",
        AccentFg: "#FF0B1310",
        Ok: "#FF34D399",
        OkSoft: "#FF142B22",
        OkBorder: "#FF216047",
        Warn: "#FFF5B041",
        WarnSoft: "#FF2E2414",
        WarnBorder: "#FF644A1D",
        Danger: "#FFF06464",
        DangerHover: "#FFF57E7E",
        DangerPressed: "#FFD94C4C",
        DangerSoft: "#FF31191A",
        DangerSoftHover: "#FF402022",
        DangerSoftPressed: "#FF271415",
        DangerBorder: "#FF692D31",
        DangerFg: "#FF140A0A",
        ScrollThumb: "#FF4C4740",
        ScrollThumbHover: "#FF635D54");

    public static readonly ThemePalette MidnightPalette = new(
        Theme: ResolvedTheme.Midnight,
        IsLight: false,
        Canvas: "#FF0E131C",
        Panel: "#FF141B27",
        Card: "#FF1B2433",
        Raised: "#FF222D3F",
        Hover: "#FF2A374C",
        Pressed: "#FF34435C",
        AltRow: "#FF121925",
        BorderSubtle: "#FF232E40",
        Border: "#FF2F3D54",
        BorderStrong: "#FF415370",
        Text: "#FFEBF1F8",
        TextSecondary: "#FFA2B1C6",
        TextMuted: "#FF7B8CA6",
        Accent: "#FF2DD4A0",
        AccentHover: "#FF4CE0B3",
        AccentPressed: "#FF14B381",
        AccentSoft: "#FF102A28",
        AccentSoftHover: "#FF173A36",
        AccentSoftPressed: "#FF0C201E",
        AccentBorder: "#FF1E6359",
        AccentFg: "#FF0B1310",
        Ok: "#FF34D399",
        OkSoft: "#FF112B25",
        OkBorder: "#FF1E604F",
        Warn: "#FFF5B041",
        WarnSoft: "#FF292014",
        WarnBorder: "#FF5E451E",
        Danger: "#FFF06464",
        DangerHover: "#FFF57E7E",
        DangerPressed: "#FFD94C4C",
        DangerSoft: "#FF2C161D",
        DangerSoftHover: "#FF3C1E26",
        DangerSoftPressed: "#FF231117",
        DangerBorder: "#FF632B39",
        DangerFg: "#FF140A0A",
        ScrollThumb: "#FF38475F",
        ScrollThumbHover: "#FF4E6282");

    private static bool _systemHooked;
    private static ThemePreference _currentPreference = ThemePreference.Dark;
    private static ThemePalette _currentPalette = DarkPalette;

    public static ThemePreference CurrentPreference => _currentPreference;

    public static ThemePalette CurrentPalette => _currentPalette;

    public static event EventHandler<ThemePalette>? ThemeChanged;

    public static ThemePreference ParsePreference(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ThemePreference.Dark;
        }

        return Enum.TryParse<ThemePreference>(raw.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : ThemePreference.Dark;
    }

    public static string GetDisplayName(ThemePreference preference) =>
        Options.FirstOrDefault(o => o.Preference == preference)?.DisplayName ?? "黑夜工作室";

    public static ResolvedTheme Resolve(ThemePreference preference) => preference switch
    {
        ThemePreference.FollowSystem => DetectWindowsPrefersLight() ? ResolvedTheme.Light : ResolvedTheme.Dark,
        ThemePreference.Light => ResolvedTheme.Light,
        ThemePreference.WarmSlate => ResolvedTheme.WarmSlate,
        ThemePreference.Midnight => ResolvedTheme.Midnight,
        _ => ResolvedTheme.Dark,
    };

    public static ThemePalette GetPalette(ResolvedTheme resolved) => resolved switch
    {
        ResolvedTheme.Light => LightPalette,
        ResolvedTheme.WarmSlate => WarmSlatePalette,
        ResolvedTheme.Midnight => MidnightPalette,
        _ => DarkPalette,
    };

    /// <summary>启动时读取设置并挂接系统深浅偏好监听。</summary>
    public static void Initialize(UiSettingsStore? settingsStore)
    {
        EnsureSystemHook();
        var pref = settingsStore is null
            ? ThemePreference.Dark
            : ParsePreference(settingsStore.Load().Theme);
        Apply(pref, persistTo: null);
    }

    /// <summary>注销系统偏好监听（退出时调用）。</summary>
    public static void Shutdown()
    {
        if (!_systemHooked) return;
        _systemHooked = false;
        try
        {
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
        }
        catch
        {
            // 退出阶段忽略系统事件解绑异常
        }
    }

    /// <summary>立即热切换主题并可选持久化到 ui-settings.json。</summary>
    public static void Apply(ThemePreference preference, UiSettingsStore? persistTo = null)
    {
        EnsureSystemHook();

        _currentPreference = preference;
        var resolved = Resolve(preference);
        _currentPalette = GetPalette(resolved);

        if (persistTo is not null)
        {
            var settings = persistTo.Load();
            settings.Theme = preference.ToString();
            persistTo.Save(settings);
        }

        ApplyToCurrentTree();
        ThemeChanged?.Invoke(null, _currentPalette);
    }

    /// <summary>把当前生效色板刷入单个独立窗口（供窗口构造/STA 测试使用）。</summary>
    public static void ApplyToWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        ApplyPaletteToDictionary(window.Resources, _currentPalette);
        ApplyToVisualDescendants(window, _currentPalette);
    }

    private static void ApplyToCurrentTree()
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        ApplyPaletteToDictionary(app.Resources, _currentPalette);

        foreach (Window window in app.Windows)
        {
            ApplyPaletteToDictionary(window.Resources, _currentPalette);
            ApplyToVisualDescendants(window, _currentPalette);
        }
    }

    private static void ApplyToVisualDescendants(DependencyObject root, ThemePalette palette)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Resources is not null && fe.Resources.MergedDictionaries.Count > 0)
            {
                ApplyPaletteToDictionary(fe.Resources, palette);
            }

            ApplyToVisualDescendants(child, palette);
        }
    }

    private static void ApplyPaletteToDictionary(ResourceDictionary dictionary, ThemePalette palette)
    {
        var isThemeDictionary = dictionary.Contains("AudioToolBackgroundBrush");
        if (isThemeDictionary)
        {
            foreach (var (key, hex) in palette.ToBrushEntries())
            {
                var color = (Color)ColorConverter.ConvertFromString(hex);
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                dictionary[key] = brush;
            }
        }

        foreach (var merged in dictionary.MergedDictionaries)
        {
            ApplyPaletteToDictionary(merged, palette);
        }
    }

    private static void EnsureSystemHook()
    {
        if (_systemHooked) return;
        try
        {
            SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
            _systemHooked = true;
        }
        catch
        {
            // 非交互式环境忽略
        }
    }

    private static void OnSystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_currentPreference != ThemePreference.FollowSystem)
        {
            return;
        }

        var app = Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted)
        {
            return;
        }

        app.Dispatcher.InvokeAsync(() =>
        {
            var next = GetPalette(Resolve(ThemePreference.FollowSystem));
            if (next.Theme == _currentPalette.Theme)
            {
                return;
            }

            _currentPalette = next;
            ApplyToCurrentTree();
            ThemeChanged?.Invoke(null, _currentPalette);
        }, DispatcherPriority.Background);
    }

    private static bool DetectWindowsPrefersLight()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",
                0);
            return value is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }
}
