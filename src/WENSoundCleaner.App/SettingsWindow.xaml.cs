using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using WEN.Audio.Contracts;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Platform;

namespace WENSoundCleaner.App;

public partial class SettingsWindow : Window
{
    private readonly AppServices _services;
    private bool _loadingTheme;

    public SettingsWindow(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        InitializeComponent();
        ThemeManager.ApplyToWindow(this);

        LoadState();
    }

    private void LoadState()
    {
        _loadingTheme = true;
        ThemeComboBox.ItemsSource = ThemeManager.Options;
        ThemeComboBox.SelectedValue = ThemeManager.ParsePreference(_services.UiSettings.Load().Theme);
        _loadingTheme = false;

        var settings = _services.PlatformSettings.Load();
        PlatformEnabledCheckBox.IsChecked = settings.Enabled;
        PlatformPipeNameTextBox.Text = settings.PipeName ?? string.Empty;
        PlatformConfigPathText.Text = _services.Paths.PlatformSettingsFile;
        LogsPathText.Text = _services.Paths.LogsDirectory;

        RenderPlatformStatus();
        RefreshDbHealth();
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingTheme || ThemeComboBox.SelectedValue is not ThemePreference pref)
        {
            return;
        }

        ThemeManager.Apply(pref, _services.UiSettings);
        ThemeManager.ApplyToWindow(this);
        SaveFeedbackText.Text = $"✓ 已切换为「{ThemeManager.GetDisplayName(pref)}」";
        SaveFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolOkBrush");
    }

    private void RenderPlatformStatus()
    {
        if (_services.Platform is null)
        {
            PlatformStatusText.Text = "未启用";
            PlatformStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolTextMutedBrush");
            PlatformStatusBadge.SetResourceReference(Border.BackgroundProperty, "AudioToolRaisedBrush");
            PlatformStatusBadge.SetResourceReference(Border.BorderBrushProperty, "AudioToolBorderBrush");
            return;
        }

        var state = _services.Platform.State;
        PlatformStatusText.Text = state switch
        {
            ConnectionState.Connected => "● 已连接",
            ConnectionState.Connecting => "◐ 连接中…",
            ConnectionState.Unavailable => "● 平台不可用",
            _ => "○ 未连接",
        };

        var (fgKey, bgKey, bdKey) = state switch
        {
            ConnectionState.Connected => ("AudioToolOkBrush", "AudioToolOkSoftBrush", "AudioToolOkBorderBrush"),
            ConnectionState.Connecting => ("AudioToolWarnBrush", "AudioToolWarnSoftBrush", "AudioToolWarnBorderBrush"),
            ConnectionState.Unavailable => ("AudioToolDangerBrush", "AudioToolDangerSoftBrush", "AudioToolDangerBorderBrush"),
            _ => ("AudioToolTextSecondaryBrush", "AudioToolRaisedBrush", "AudioToolBorderBrush"),
        };

        PlatformStatusText.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        PlatformStatusBadge.SetResourceReference(Border.BackgroundProperty, bgKey);
        PlatformStatusBadge.SetResourceReference(Border.BorderBrushProperty, bdKey);
    }

    private void RefreshDbHealth()
    {
        try
        {
            var health = _services.Database.GetHealthSnapshot();
            DbPathText.Text = health.FilePath;
            DbSizeText.Text = SizeText.Format(health.FileSizeBytes);
            DbJournalText.Text = health.JournalMode.ToUpperInvariant();
            DbCountsText.Text = $"{health.LibraryCount:N0} 个库 · {health.TotalFileCount:N0} 条文件 · {health.HashedFileCount:N0} 条已算哈希";
        }
        catch (Exception ex)
        {
            DbActionStatusText.Text = $"读取数据状态失败：{ex.Message}";
            DbActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolDangerBrush");
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var current = _services.PlatformSettings.Load();
        var updated = new PlatformSettings
        {
            Enabled = PlatformEnabledCheckBox.IsChecked == true,
            PipeName = string.IsNullOrWhiteSpace(PlatformPipeNameTextBox.Text) ? null : PlatformPipeNameTextBox.Text.Trim(),
            HostExecutablePath = current.HostExecutablePath,
        };

        if (_services.PlatformSettings.Save(updated))
        {
            SaveFeedbackText.Text = "✓ 已保存（重启后生效）";
            SaveFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolOkBrush");
        }
        else
        {
            SaveFeedbackText.Text = "保存失败，请检查数据目录权限";
            SaveFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolDangerBrush");
        }
    }

    private async void AnalyzeDbButton_Click(object sender, RoutedEventArgs e)
    {
        await RunDbMaintenanceAsync("刷新查询加速", () => _services.Database.Analyze());
    }

    private async void VacuumDbButton_Click(object sender, RoutedEventArgs e)
    {
        await RunDbMaintenanceAsync("瘦身整理数据", () => _services.Database.Vacuum());
    }

    private async Task RunDbMaintenanceAsync(string label, Action action)
    {
        using var lease = _services.Operations.TryEnter($"数据库维护 ({label})");
        if (lease is null)
        {
            DbActionStatusText.Text = $"另一个任务正在进行中（{_services.Operations.CurrentOperation}），请稍后再试。";
            DbActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolWarnBrush");
            return;
        }

        AnalyzeDbButton.IsEnabled = false;
        VacuumDbButton.IsEnabled = false;
        DbActionStatusText.Text = $"正在执行 {label}…";
        DbActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolTextSecondaryBrush");

        try
        {
            await Task.Run(action);
            RefreshDbHealth();
            DbActionStatusText.Text = $"✓ {label} 完成。";
            DbActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolOkBrush");
        }
        catch (Exception ex)
        {
            _services.Logger.Warn($"数据库维护 {label} 失败：{ex.Message}", ex);
            DbActionStatusText.Text = $"{label} 失败：{ex.Message}";
            DbActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolDangerBrush");
        }
        finally
        {
            AnalyzeDbButton.IsEnabled = true;
            VacuumDbButton.IsEnabled = true;
        }
    }

    private void OpenLogsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_services.Paths.LogsDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_services.Paths.LogsDirectory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            DbActionStatusText.Text = $"无法打开日志文件夹：{ex.Message}";
            DbActionStatusText.SetResourceReference(TextBlock.ForegroundProperty, "AudioToolDangerBrush");
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
