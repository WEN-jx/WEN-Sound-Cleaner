using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.App;

/// <summary>
/// 「音效包重复清理」面板的代码后置。
/// 本文件只负责事件转发、确认弹窗与系统外壳打开文件夹，不直接删除任何用户文件。
/// </summary>
public partial class Stage9View : UserControl
{
    private void SetBadgeBrush(string resourceKey) =>
        OneClickStateBadge.SetResourceReference(TextBlock.ForegroundProperty, resourceKey);

    private sealed record CachedPlanEnvelope(
        long DbFileSize,
        long DbLastWriteUtcTicks,
        ConsolidationPlan Plan);

    private static readonly JsonSerializerOptions PlanJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static AppServices? CurrentServices => (Application.Current as App)?.Services;

    private static string? GetStateSnapshotPath(AppServices? services) =>
        services is null ? null : Path.Combine(services.Paths.DatabaseDirectory, "oneclick-state.json");

    private static string? GetPlanCachePath(AppServices? services) =>
        services is null ? null : Path.Combine(services.Paths.DatabaseDirectory, "oneclick-plan.json");

    private static (long Size, long LastWriteUtcTicks) ReadDbFingerprint(AppServices services)
    {
        try
        {
            var info = new FileInfo(services.Paths.DatabaseFile);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (0L, 0L);
        }
        catch
        {
            return (0L, 0L);
        }
    }

    private static void SavePlanCache(AppServices services, ConsolidationPlan plan)
    {
        var path = GetPlanCachePath(services);
        if (path is null) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var (size, ticks) = ReadDbFingerprint(services);
            var envelope = new CachedPlanEnvelope(size, ticks, plan);
            var json = JsonSerializer.Serialize(envelope, PlanJsonOptions);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            services.Logger.Warn($"保存归并方案快照失败：{ex.Message}", ex);
        }
    }

    private static ConsolidationPlan? TryLoadPlanCache(AppServices services)
    {
        var path = GetPlanCachePath(services);
        if (path is null || !File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var envelope = JsonSerializer.Deserialize<CachedPlanEnvelope>(json, PlanJsonOptions);
            if (envelope?.Plan is not { Steps.Count: > 0 } plan)
            {
                return null;
            }

            // 数据库文件大小或修改时间已变化 → 快照失效，自动重新分析。
            var (size, ticks) = ReadDbFingerprint(services);
            if (envelope.DbFileSize != size || envelope.DbLastWriteUtcTicks != ticks)
            {
                services.Logger.Info("检测到数据库已更新，已自动忽略过期的归并方案快照。");
                ClearPlanCache(services);
                return null;
            }

            return plan;
        }
        catch (Exception ex)
        {
            services.Logger.Warn($"读取归并方案快照失败：{ex.Message}", ex);
            return null;
        }
    }

    private static void ClearPlanCache(AppServices? services)
    {
        var path = GetPlanCachePath(services);
        if (path is null) return;
        try
        {
            JobCheckpointStore.DeleteReally(path);
        }
        catch (Exception ex)
        {
            services?.Logger.Warn($"清理归并方案快照失败：{ex.Message}", ex);
        }
    }

    /// <summary>构造面板。</summary>
    public Stage9View()
    {
        InitializeComponent();
        Loaded += Stage9View_Loaded;
    }

    private void Stage9View_Loaded(object sender, RoutedEventArgs e)
    {
        RestoreOneClickStateSnapshot();
    }

    private static void SaveOneClickStateSnapshot(AppServices services, string badge, string status)
    {
        var path = GetStateSnapshotPath(services);
        if (path is null) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var payload = JsonSerializer.Serialize(new
            {
                Badge = badge,
                Status = status,
                SavedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            });
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, payload, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            services.Logger.Warn($"保存归并状态快照失败：{ex.Message}", ex);
        }
    }

    private void RestoreOneClickStateSnapshot()
    {
        var services = CurrentServices;
        var path = GetStateSnapshotPath(services);
        if (path is null || !File.Exists(path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var badge = doc.RootElement.TryGetProperty("Badge", out var b) ? b.GetString() : null;
            var status = doc.RootElement.TryGetProperty("Status", out var s) ? s.GetString() : null;
            var savedAt = doc.RootElement.TryGetProperty("SavedAt", out var t) ? t.GetString() : null;
            if (!string.IsNullOrWhiteSpace(badge) && !string.IsNullOrWhiteSpace(status))
            {
                OneClickStateBadge.Text = badge;
                OneClickStatusText.Text = string.IsNullOrWhiteSpace(savedAt) ? status : $"[上次记录 {savedAt}] {status}";
            }
        }
        catch (Exception ex)
        {
            services?.Logger.Warn($"读取归并状态快照失败：{ex.Message}", ex);
        }
    }

    private Stage9ViewModel? ViewModel => DataContext as Stage9ViewModel;

    private async void AnalyzePackagePairsButton_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            ClearPlanCache(CurrentServices);
            await viewModel.Packages.AnalyzeAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                exception.Message,
                "分析重复音效包",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void OneClickConsolidationButton_Click(object sender, RoutedEventArgs e)
    {
        var services = CurrentServices;
        if (services is null)
        {
            return;
        }

        OneClickConsolidationButton.IsEnabled = false;

        var progress = new Progress<string>(status =>
        {
            OneClickStatusText.Text = status;
        });

        var detailedProgress = new Progress<OneClickProgressUpdate>(u =>
        {
            OneClickStateBadge.Text = $"⚙ {u.StageLabel}";
            OneClickStatusText.Text = u.DetailText;
            OneClickPercentText.Text = $"{u.Percent:0.0}%";
            OneClickEtaText.Text = u.EtaText;
            OneClickProgressBar.IsIndeterminate = false;
            OneClickProgressBar.Value = Math.Clamp(u.Percent, 0.0, 100.0);
        });

        try
        {
            var service = new OneClickConsolidationService(
                services.Database,
                services.PackageCleanup,
                new FileSystemFileMover(),
                services.Operations);

            var forceFresh = false;
            ConsolidationPlan plan;
            bool usedCache;

            while (true)
            {
                OneClickStateBadge.Text = "⏳ 步骤 1/3 · 分析";
                SetBadgeBrush("AudioToolWarnBrush");
                OneClickStatusText.Text = "正在读取本地数据库并聚合重复音效包簇…";
                OneClickPercentText.Text = "0.0%";
                OneClickEtaText.Text = "正在估算剩余时间…";
                OneClickProgressBar.IsIndeterminate = false;
                OneClickProgressBar.Value = 0;
                OneClickProgressBar.Visibility = Visibility.Visible;

                var cachedPlan = forceFresh ? null : TryLoadPlanCache(services);
                usedCache = cachedPlan is not null;
                plan = cachedPlan ?? await Task.Run(() => service.BuildPlan(progress, detailedProgress: detailedProgress));

                if (!usedCache && plan.Steps.Count > 0)
                {
                    SavePlanCache(services, plan);
                }

                OneClickProgressBar.Visibility = Visibility.Collapsed;

                if (plan.Steps.Count == 0 && plan.ManualReviewSteps.Count == 0)
                {
                    OneClickStateBadge.Text = "● 无需整理";
                    SetBadgeBrush("AudioToolTextMutedBrush");
                    OneClickStatusText.Text = "没发现可以自动整理的重复音效包（可以先在右上角「●」里完成扫描和指纹计算）。";
                    MessageBox.Show(
                        Window.GetWindow(this),
                        "目前没有检测到可以自动整理的重复音效包。\n请先完成扫描和内容指纹计算后再试。",
                        "智能整理重复包",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                OneClickStateBadge.Text = "⏸ 等你确认";
                SetBadgeBrush("AudioToolAccentBrush");
                OneClickStatusText.Text = $"整理清单已准备好：{plan.TotalClusters:N0} 组相似包，待处理 {plan.TotalRedundantPackages:N0} 个重复包，已跳过 {plan.ManualReviewSteps.Count:N0} 个冲突包。";

                var review = new OneClickReviewWindow(plan, usedCache) { Owner = Window.GetWindow(this) };
                review.ShowDialog();

                if (review.Decision == OneClickReviewDecision.Reanalyze)
                {
                    ClearPlanCache(services);
                    forceFresh = true;
                    continue;
                }

                if (review.Decision != OneClickReviewDecision.Confirm)
                {
                    OneClickStateBadge.Text = "● 已取消";
                    SetBadgeBrush("AudioToolTextMutedBrush");
                    OneClickStatusText.Text = "用户已取消本次归并，未改动任何文件。";
                    return;
                }

                break;
            }

            OneClickStateBadge.Text = "⚙ 步骤 3/3 · 正在执行";
            SetBadgeBrush("AudioToolAccentBrush");
            OneClickStatusText.Text = "准备迁移独有文件并将冗余包安全送入回收站…";
            OneClickPercentText.Text = "0.0%";
            OneClickEtaText.Text = "正在估算剩余时间…";
            OneClickProgressBar.Value = 0;
            OneClickProgressBar.Visibility = Visibility.Visible;

            var result = await service.ExecutePlanAsync(plan, userConfirmed: true, progress: progress, detailedProgress: detailedProgress);
            ClearPlanCache(services);

            OneClickProgressBar.Value = 100;
            OneClickPercentText.Text = "100.0%";
            OneClickEtaText.Text = "已全部完成";
            OneClickStateBadge.Text = result.Errors.Count == 0 ? "✓ 已完成" : "⚠ 部分完成";
            SetBadgeBrush(result.Errors.Count == 0 ? "AudioToolOkBrush" : "AudioToolWarnBrush");
            OneClickStatusText.Text = $"完成：迁移 {result.MovedUniqueFiles:N0} 个独有文件，回收站清理 {result.RecycledPackages:N0} 个冗余包，释放 {SizeText.Format(result.FreedBytes)}。";
            SaveOneClickStateSnapshot(services, OneClickStateBadge.Text, OneClickStatusText.Text);
            (Application.Current as App)?.ViewModel?.RecordNotification($"[一键归并] {OneClickStatusText.Text}");

            var msg = $"重复音效包整理完成！\n"
                      + $"• 已合并新音效：{result.MovedUniqueFiles:N0} 个\n"
                      + $"• 已移进回收站的重复包：{result.RecycledPackages:N0} 个\n"
                      + $"• 实际腾出空间：{SizeText.Format(result.FreedBytes)}\n"
                      + $"• 整理后的目标文件夹：{result.UpdatedTargetDirectories.Count:N0} 个";
            if (result.Errors.Count > 0)
            {
                msg += $"\n\n部分项目已安全跳过或未完成（共 {result.Errors.Count} 条，前 6 条）：\n" + string.Join("\n", result.Errors.Take(6));
            }

            MessageBox.Show(
                Window.GetWindow(this),
                msg,
                "智能整理重复包完成",
                MessageBoxButton.OK,
                result.Errors.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);

            if (ViewModel is not null)
            {
                await ViewModel.Packages.AnalyzeAsync();
            }
        }
        catch (Exception exception)
        {
            services.Logger.Warn($"一键归并清理异常：{exception.Message}", exception);
            OneClickStateBadge.Text = "✕ 出错";
            SetBadgeBrush("AudioToolDangerBrush");
            OneClickStatusText.Text = $"执行异常：{exception.Message}";
            MessageBox.Show(
                Window.GetWindow(this),
                $"一键归并清理出错：{exception.Message}",
                "一键智能归并清理",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            OneClickProgressBar.Visibility = Visibility.Collapsed;
            OneClickConsolidationButton.IsEnabled = true;
        }
    }

    private void FirstPackagePageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.FirstPackagePage();

    private void PreviousPackagePageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.PreviousPackagePage();

    private void NextPackagePageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.NextPackagePage();

    private void LastPackagePageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.LastPackagePage();

    private void FirstPairPageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.FirstPairPage();

    private void PreviousPairPageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.PreviousPairPage();

    private void NextPairPageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.NextPairPage();

    private void LastPairPageButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.LastPairPage();

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path } || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!Directory.Exists(path))
        {
            MessageBox.Show(
                Window.GetWindow(this),
                $"磁盘上找不到这个文件夹：\n{path}\n\n它可能已经被移动或删除了。",
                "打开文件夹",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                exception.Message,
                "打开文件夹",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void DeleteSideButton_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;

        if (viewModel is null || sender is not FrameworkElement { Tag: PackageSideViewModel side })
        {
            return;
        }

        var plan = viewModel.Packages.BuildDeletePlan(side);

        if (plan.IsEmpty)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                "还没有选中要对比的一对音效包。",
                "删除音效包",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            return;
        }

        var confirm = new PackageCleanupConfirmWindow(plan) { Owner = Window.GetWindow(this) };

        if (confirm.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var result = await viewModel.Packages.DeletePackageAsync(plan);
            (Application.Current as App)?.ViewModel?.RecordNotification(
                $"[整包删除] 已移入回收站 {result.DeletedPackages} 个音效包（{SizeText.Format(result.DeletedBytes)}）。");

            new PackageCleanupResultWindow(result) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                exception.Message,
                "删除音效包",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void MergePackagesButton_Click(object sender, RoutedEventArgs e) =>
        await OpenMergeWindowAsync();

    private void ToggleDetailsButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.Packages.ToggleDetails();

    private async Task OpenMergeWindowAsync()
    {
        var viewModel = ViewModel;

        if (viewModel is null || !viewModel.Packages.CanMerge)
        {
            return;
        }

        MergeWindowViewModel merge;

        try
        {
            merge = viewModel.Packages.CreateMergeViewModel();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var window = new MergeWindow(merge) { Owner = Window.GetWindow(this) };

        window.ShowDialog();

        if (!merge.IsFinished)
        {
            return;
        }

        try
        {
            (Application.Current as App)?.ViewModel?.RecordNotification($"[音效包合并] {merge.ResultSummaryText}");
            await viewModel.Packages.RefreshAfterMergeAsync(merge.ResultSummaryText);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                exception.Message,
                "合并音效包",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
