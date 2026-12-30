using System.IO;
using System.Windows.Media;
using WENSoundCleaner.App;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.UiTests;

[Collection("UI")]
public sealed class ThemeManagerTests
{
    [Fact]
    public void Palettes_MatchWenStudioDesignSystemV2Tokens()
    {
        Assert.Equal("#FF121417", ThemeManager.DarkPalette.Canvas);
        Assert.Equal("#FF2DD4A0", ThemeManager.DarkPalette.Accent);
        Assert.Equal("#FF0B1310", ThemeManager.DarkPalette.AccentFg);

        Assert.Equal("#FFEEF1F5", ThemeManager.LightPalette.Canvas);
        Assert.Equal("#FF0B7D5B", ThemeManager.LightPalette.Accent);
        Assert.Equal("#FFFFFFFF", ThemeManager.LightPalette.AccentFg);

        Assert.Equal("#FF1A1917", ThemeManager.WarmSlatePalette.Canvas);
        Assert.Equal("#FF2DD4A0", ThemeManager.WarmSlatePalette.Accent);

        Assert.Equal("#FF0E131C", ThemeManager.MidnightPalette.Canvas);
        Assert.Equal("#FF2DD4A0", ThemeManager.MidnightPalette.Accent);

        Assert.Equal("跟随系统", ThemeManager.Options[0].ToString());
        Assert.Equal("黑夜工作室", ThemeManager.Options[1].ToString());
        Assert.Equal("明亮白天", ThemeManager.Options[2].ToString());
        Assert.Equal("石墨暖灰", ThemeManager.Options[3].ToString());
        Assert.Equal("午夜深蓝", ThemeManager.Options[4].ToString());
    }

    [Fact]
    public void Apply_PersistsThemeAndHotSwapsWindowBackground()
    {
        using var data = new TempDataRoot();
        var store = new UiSettingsStore(Path.Combine(data.Root, "Database", "ui-settings.json"));

        var (darkBg, lightBg, warmBg, midnightBg, persisted) = StaTestHost.RunOnStaThread(() =>
        {
            var services = AppServices.Create(
                new AppPaths(data.Root),
                new FakeRecycleBinService(),
                journalMode: "memory");
            var vm = new MainViewModel(services);
            var window = new MainWindow(vm);

            try
            {
                window.Show();

                ThemeManager.Apply(ThemePreference.Dark, store);
                ThemeManager.ApplyToWindow(window);
                var d = ((SolidColorBrush)window.Background).Color;

                ThemeManager.Apply(ThemePreference.Light, store);
                ThemeManager.ApplyToWindow(window);
                var l = ((SolidColorBrush)window.Background).Color;

                ThemeManager.Apply(ThemePreference.WarmSlate, store);
                ThemeManager.ApplyToWindow(window);
                var w = ((SolidColorBrush)window.Background).Color;

                ThemeManager.Apply(ThemePreference.Midnight, store);
                ThemeManager.ApplyToWindow(window);
                var m = ((SolidColorBrush)window.Background).Color;

                var saved = store.Load().Theme;
                ThemeManager.Apply(ThemePreference.Dark, persistTo: null);
                return (d, l, w, m, saved);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal((Color)ColorConverter.ConvertFromString("#FF121417"), darkBg);
        Assert.Equal((Color)ColorConverter.ConvertFromString("#FFEEF1F5"), lightBg);
        Assert.Equal((Color)ColorConverter.ConvertFromString("#FF1A1917"), warmBg);
        Assert.Equal((Color)ColorConverter.ConvertFromString("#FF0E131C"), midnightBg);
        Assert.Equal("Midnight", persisted);
    }
}
