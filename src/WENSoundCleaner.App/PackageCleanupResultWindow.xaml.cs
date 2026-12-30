using System.Windows;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.App;

/// <summary>
/// 音效包删除结果的展示行。
///
/// 它只是把 <see cref="PackageCleanupItemResult"/> 翻译成界面上的几个字符串，
/// 不含任何判断 —— 结果本身在 Core 里已经定好了。
/// </summary>
/// <param name="Name">包名。</param>
/// <param name="FullPath">包的完整路径。</param>
/// <param name="OutcomeText">「已删除」/「已跳过」/「失败」。</param>
/// <param name="DetailText">「42 个文件 / 3 个目录 · 1.2 GB」。</param>
/// <param name="Reason">跳过或失败的原因；成功时为 null。</param>
public sealed record PackageCleanupResultRow(
    string Name,
    string FullPath,
    string OutcomeText,
    string DetailText,
    string? Reason);

/// <summary>
/// 删除音效包之后的结果窗口。
///
/// 报的是【实际结果】：真的有多少文件和目录进了回收站。
/// 失败和跳过都带上原因，绝不悄悄吞掉。
/// </summary>
public partial class PackageCleanupResultWindow : Window
{
    /// <param name="result">Core 返回的真实结果。</param>
    public PackageCleanupResultWindow(PackageCleanupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        var rows = result.Items
            .Select(item => new PackageCleanupResultRow(
                Name: item.Name,
                FullPath: item.PackagePath,
                OutcomeText: Describe(item.Outcome),
                DetailText: item.DeletedFiles == 0 && item.DeletedDirectories == 0
                    ? "没有删除任何东西"
                    : $"{item.DeletedFiles} 个文件 / {item.DeletedDirectories} 个目录 · "
                      + SizeText.Format(item.DeletedBytes),
                Reason: item.Reason))
            .ToList();

        ResultItemsControl.ItemsSource = rows;

        ResultHeadlineText.Text = result.NothingHappened
            ? "没有删除任何东西"
            : $"已删除 {result.DeletedPackages} 个音效包文件夹";

        var parts = new List<string>
        {
            $"实际进入回收站：{result.DeletedFiles} 个文件 · {result.DeletedDirectories} 个目录 · "
            + SizeText.Format(result.DeletedBytes),
        };

        if (result.SkippedPackages > 0)
        {
            parts.Add($"跳过 {result.SkippedPackages} 个包");
        }

        if (result.FailedPackages > 0)
        {
            parts.Add($"失败 {result.FailedPackages} 个包");
        }

        if (result.Cancelled)
        {
            parts.Add("（已取消，下面是已经处理完的部分）");
        }

        ResultSummaryText.Text = string.Join("　·　", parts);
    }

    private static string Describe(PackageCleanupOutcome outcome) => outcome switch
    {
        PackageCleanupOutcome.Deleted => "已删除",
        PackageCleanupOutcome.Skipped => "已跳过",
        _ => "失败",
    };

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
