using System.IO;
using System.Windows;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.App;

public enum OneClickReviewDecision
{
    Cancel = 0,
    Confirm = 1,
    Reanalyze = 2,
}

public sealed record OneClickReviewRow(
    string ActionLabel,
    string Category,
    string SourceName,
    string SourcePath,
    string TargetName,
    string TargetPath,
    string UniqueText,
    string RedundantText,
    string SavedText,
    string Reason);

public partial class OneClickReviewWindow : Window
{
    private readonly IReadOnlyList<OneClickReviewRow> _executableRows;
    private readonly IReadOnlyList<OneClickReviewRow> _conflictRows;

    public OneClickReviewWindow(ConsolidationPlan plan, bool usedCache)
    {
        ArgumentNullException.ThrowIfNull(plan);
        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        _executableRows = [.. plan.Steps.Select(ToRow)];
        _conflictRows = [.. plan.ManualReviewSteps.Select(ToRow)];

        ClusterCountText.Text = $"{plan.TotalClusters:N0}";
        MoveCountText.Text = $"{plan.Steps.Sum(s => s.UniqueFileCountToMove):N0}";
        RecycleCountText.Text = $"{plan.TotalRedundantPackages:N0}";
        SavedBytesText.Text = SizeText.Format(plan.TotalEstimatedSavedBytes);

        CacheSourceBadge.Visibility = usedCache ? Visibility.Visible : Visibility.Collapsed;

        if (_conflictRows.Count > 0)
        {
            ConflictSkipBanner.Visibility = Visibility.Visible;
            ConflictSkipText.Text = $"⚠ 已自动保护并跳过 {_conflictRows.Count:N0} 个存在同名内容冲突的音效包（点击下方「已跳过（需人工核对）」查看明细）。";
            ShowConflictsRadio.Content = $"已跳过（需人工核对 · {_conflictRows.Count:N0}）";
        }
        else
        {
            ShowConflictsRadio.IsEnabled = false;
            ShowConflictsRadio.Content = "已跳过（需人工核对 · 0）";
        }

        ShowExecutableRadio.Content = $"可执行步骤（{_executableRows.Count:N0}）";
        ConfirmButton.IsEnabled = _executableRows.Count > 0;
        StepsDataGrid.ItemsSource = _executableRows;
    }

    public OneClickReviewDecision Decision { get; private set; } = OneClickReviewDecision.Cancel;

    private static OneClickReviewRow ToRow(ConsolidationStep step)
    {
        var label = step.Kind switch
        {
            ConsolidationActionKind.RecycleRedundantPackage => "移走重复",
            ConsolidationActionKind.MergeUniqueThenRecycle => "合并后移走",
            ConsolidationActionKind.RequiresManualReview => "先跳过",
            _ => "保持不动",
        };
        var srcName = Path.GetFileName(step.SourcePackagePath.TrimEnd('\\', '/'));
        var dstName = Path.GetFileName(step.TargetPackagePath.TrimEnd('\\', '/'));
        return new OneClickReviewRow(
            label,
            step.CategoryGroup,
            string.IsNullOrEmpty(srcName) ? step.SourcePackagePath : srcName,
            step.SourcePackagePath,
            string.IsNullOrEmpty(dstName) ? step.TargetPackagePath : dstName,
            step.TargetPackagePath,
            step.UniqueFileCountToMove.ToString("N0"),
            step.RedundantFileCount.ToString("N0"),
            SizeText.Format(step.EstimatedSavedBytes),
            step.Reason);
    }

    private void FilterRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (StepsDataGrid is null) return;
        StepsDataGrid.ItemsSource = ShowConflictsRadio.IsChecked == true ? _conflictRows : _executableRows;
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        Decision = OneClickReviewDecision.Confirm;
        DialogResult = true;
    }

    private void ReanalyzeButton_Click(object sender, RoutedEventArgs e)
    {
        Decision = OneClickReviewDecision.Reanalyze;
        DialogResult = false;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Decision = OneClickReviewDecision.Cancel;
        DialogResult = false;
    }
}
