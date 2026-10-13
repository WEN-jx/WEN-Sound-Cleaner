using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.App;

/// <summary>
/// 「空文件夹」工具页的代码后置。
///
/// ============================================================
/// 【它原来在 Stage9View 的右栏里，现在单独一个文件】
/// ============================================================
/// 搬出来的理由见 EmptyFolderView.xaml 顶部的注释：它是低频工具，
/// 不该在主工作区上永久占一条 330px 的窄栏。
///
/// 逻辑一行都没改 —— 还是那三件事：
///   1. 事件转发（点击 → 视图模型）；
///   2. 弹窗（选目录、确认、结果）；
///   3. 调系统外壳（在资源管理器里打开目录）。
///
/// ⚠️ 本文件里没有任何「删除文件」的调用。整个界面上唯一能删东西的动作
/// 是视图模型转给 Core 的「把整个空目录发送到回收站」，而且必须
/// 逐个勾选 + 一次确认。
/// </summary>
public partial class EmptyFolderView : UserControl
{
    /// <summary>构造工具页。</summary>
    public EmptyFolderView()
    {
        InitializeComponent();
    }

    private Stage9ViewModel? ViewModel => DataContext as Stage9ViewModel;

    // ================================================================
    // 选根目录
    // ================================================================

    private void PickEmptyRootButton_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;

        if (viewModel is null)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "选择要扫描空文件夹的文件夹",
            Multiselect = false,
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        viewModel.SetEmptyRoot(dialog.FolderName);
    }

    // ================================================================
    // 扫描 / 取消
    // ================================================================

    private async void ScanEmptyFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;

        if (viewModel is null)
        {
            return;
        }

        try
        {
            await viewModel.ScanEmptyFoldersAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                exception.Message,
                "扫描空文件夹",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// 取消正在跑的空文件夹扫描（需求 §7）。
    ///
    /// 纯转发：本文件不判断「现在能不能取消」—— 那是视图模型和按钮可用性的事。
    /// 取消是只读操作，磁盘上什么都不会变。
    /// </summary>
    private void CancelEmptyFolderScanButton_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.CancelEmptyFolderScan();

    /// <summary>显示 / 隐藏空文件夹列表。</summary>
    private void ViewEmptyFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        EmptyFolderList.Visibility = EmptyFolderList.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void EmptyFolderCheckBox_Click(object sender, RoutedEventArgs e) =>
        ViewModel?.NotifyEmptySelectionChanged();

    // ================================================================
    // 打开目录（只调系统外壳，不做任何判断）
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
    // 清理选中空文件夹
    //
    // 三步，中间隔着用户亲手按下的那一下：
    //   1. 从界面上收集勾选项（一个都没勾就直说，不弹确认窗口）；
    //   2. 确认窗口（数量 + 根目录 + 「移入回收站」写死在窗口上）；
    //   3. 确认之后才真正执行。
    // 第 2 步取消的话，第 3 步根本不会被调用 —— 磁盘上一切照旧。
    // ================================================================

    private async void CleanEmptyFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;

        if (viewModel is null)
        {
            return;
        }

        // R2：按钮已经因为「移动中」而变灰，但这里【再挡一次】——
        // 「按钮变灰」本身不是保护，任何调用路径都必须自己拒绝。
        // Core 的操作闸门是第三层（也是唯一真正说了算的那一层）。
        if (viewModel.IsFileMoveInProgress)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                "正在移动文件，请等这次移动结束后再清理空文件夹。",
                "清理空文件夹",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            return;
        }

        var selected = viewModel.EmptyFolders.Where(row => row.IsSelected).ToList();

        if (selected.Count == 0)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                "还没有勾选任何空文件夹。",
                "清理空文件夹",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            return;
        }

        // ---------- 最后一道闸门 ----------
        var confirm = new EmptyFolderCleanupConfirmWindow(selected.Count, viewModel.EmptyRootPath)
        {
            Owner = Window.GetWindow(this),
        };

        if (confirm.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var result = await viewModel.CleanEmptyFoldersAsync();

            if (result.NewlyEmptyParents.Count > 0)
            {
                MessageBox.Show(
                    Window.GetWindow(this),
                    $"已清理 {result.DeletedCount} 个空文件夹。\n\n"
                    + $"另外有 {result.NewlyEmptyParents.Count} 个父目录在清理之后也变空了，"
                    + "它们已经被加入列表 —— 但【没有】自动删除，请你自己再确认一次。",
                    "清理空文件夹",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                exception.Message,
                "清理空文件夹",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
