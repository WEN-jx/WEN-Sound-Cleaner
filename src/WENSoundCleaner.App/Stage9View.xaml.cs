using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.App;

/// <summary>
/// 「音效包重复清理」面板的代码后置。
///
/// ============================================================
/// 【本文件只做三件事】
/// ============================================================
///   1. 事件转发（把点击转成视图模型上的一次调用）；
///   2. 弹窗（确认、结果）；
///   3. 调系统外壳（在资源管理器里打开一个文件夹）。
///
/// 这里【没有】任何业务判断：该不该删、能不能删、删哪个 ——
/// 全部在视图模型和 Core 里。本文件不参与决策。
///
/// 尤其是：本文件里没有任何删除文件的调用。
/// 这个界面上唯一能删东西的动作，是视图模型转给 Core 的
/// 「把整个目录发送到回收站」。
///
/// ============================================================
/// 【Stage 9.6：空文件夹已经搬走】
/// ============================================================
/// 本文件以前还管着「空文件夹清理」（它当时挤在这一页右边的 330px 窄栏里）。
/// 现在它在 App/EmptyFolderView.xaml，入口是顶栏「⋯ 更多 → 工具 → 空文件夹」。
/// 所以这一页从「两列」变成了【单列】，本文件也不再有任何空文件夹处理器。
/// </summary>
public partial class Stage9View : UserControl
{
    /// <summary>构造面板。</summary>
    public Stage9View()
    {
        InitializeComponent();
    }

    private Stage9ViewModel? ViewModel => DataContext as Stage9ViewModel;

    // ================================================================
    // 分析（音效包重复清理的唯一入口）
    //
    // ⚠️ 这里【没有】「选择文件夹」「扫描」这样的按钮 ——
    // A / B 不是扫出来的，是从【已有的精确重复结果】聚合出来的。
    // ================================================================

    private async void AnalyzePackagePairsButton_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;

        if (viewModel is null)
        {
            return;
        }

        try
        {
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

    // ================================================================
    // 分页（纯转发）
    // ================================================================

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

    // ================================================================
    // 打开文件夹（只调系统外壳，不做任何判断）
    // ================================================================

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

    // ================================================================
    // 删除整个音效包
    //
    // 三步，中间隔着用户亲手按下的那一下（需求 §5、§十五）：
    //   1. BuildDeletePlan   只读地算一份计划
    //   2. 确认窗口          包名称 / 完整路径 / 文件数量 / 总大小 / 与对方包共有多少重复
    //                        + 一句话写死「将整个文件夹及其内容移入回收站」
    //   3. DeletePackageAsync 只有确认之后才真正执行
    //
    // 第 2 步取消的话，第 3 步根本不会被调用 —— 磁盘上一切照旧。
    //
    // ⚠️ 一次只删【一侧】：按钮在 A 面板上就是删 A，在 B 面板上就是删 B。
    // 从界面上看，用户永远知道自己要删哪一个 —— 因为那个按钮就在那一侧。
    // ================================================================

    private async void DeleteSideButton_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;

        if (viewModel is null || sender is not FrameworkElement { Tag: PackageSideViewModel side })
        {
            return;
        }

        // ---------- 1. 只读地算一份计划 ----------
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

        // ---------- 2. 最后一道闸门 ----------
        var confirm = new PackageCleanupConfirmWindow(plan) { Owner = Window.GetWindow(this) };

        if (confirm.ShowDialog() != true)
        {
            return;
        }

        // ---------- 3. 真正执行 ----------
        try
        {
            var result = await viewModel.Packages.DeletePackageAsync(plan);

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

    // ================================================================
    // 合并音效包（需求 §四–§八）
    //
    // ================================================================
    // 【这条路径上没有任何一个动作是「按下就立刻发生」的】
    // ================================================================
    //   1. 打开窗口 → 窗口自己去 Core 要一份【只读的】计划；
    //   2. 用户看预览：将复制多少、将跳过多少、有没有内容冲突；
    //   3. 确认之后才按「开始合并」；
    //   4. 合并完之后【重新分析】，界面上的数字全部从数据库重算 ——
    //      绝不在本地把几个数字改一改就当成结果。
    //
    // ⚠️ 方向（A → B / B → A）在【页面上】就选好了，不需要用户在窗口里再选一次。
    // ⚠️ 这一层是【音效包级】的：没有「保留 A / 保留 B」这样的文件级按钮。
    //
    // 用户在窗口里按「取消」的话，这里什么都不会发生：
    // 计划是只读的，丢掉就丢掉了，磁盘上一个字节都没变。
    // ================================================================

    /// <summary>「开始整理（合并音效包）…」—— 用页面上选好的整理方向。</summary>
    private async void MergePackagesButton_Click(object sender, RoutedEventArgs e) =>
        await OpenMergeWindowAsync();

    /// <summary>
    /// 第三部分的「查看详情 / 收起详情」。
    ///
    /// ⚠️ 默认是收起的 —— 用户第一眼要看到的是「这两个音效包是什么关系」，
    /// 而不是一屏文件。展开之后也【没有】任何文件级的决定按钮。
    /// </summary>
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
            // 还没选中一对包 —— 按钮本来就是灰的，走到这里说明状态刚好变了。
            return;
        }

        var window = new MergeWindow(merge) { Owner = Window.GetWindow(this) };

        window.ShowDialog();

        if (!merge.IsFinished)
        {
            // 用户取消了。计划是只读的，所以磁盘上什么都没发生 ——
            // 这里也【不该】去刷新什么，界面上的数字本来就还是对的。
            return;
        }

        try
        {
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

    // ================================================================
    // 空文件夹
    //
    // ⚠️ 它【已经搬走】了 —— 现在是 App/EmptyFolderView.xaml + .xaml.cs，
    //    入口在顶栏「⋯ 更多 → 工具 → 空文件夹」。
    //
    // 搬走的理由见 EmptyFolderView.xaml 顶部：它和本页的
    // 「音效包重复清理」毫无关系，而且是低频工具，不该常驻在主工作区上。
    //
    // 本文件里【不再】有任何空文件夹相关的处理器。
    // ================================================================
}
