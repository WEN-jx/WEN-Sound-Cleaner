using System.Windows;
using System.Windows.Controls;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Merge;

namespace WENSoundCleaner.App;

/// <summary>
/// 「合并音效包」窗口的代码后置。
///
/// ============================================================
/// 【和 Stage9View 一样的规矩：这里没有业务判断】
/// ============================================================
///   1. 事件转发（点击 → 视图模型上的一次调用）；
///   2. 关窗。
///
/// ⚠️ 本窗口属于【音效包级】：「某一个同名文件留哪一份」在这里
/// 【根本没有入口】—— 没有「保留 A / 保留 B」这类按钮。
/// 那是「精确重复」那一页的事。
///
/// 本文件里【没有任何】复制文件、删除文件、写数据库的代码。
/// 那些动作全在 Core 的 MergeService 里，而且每一条在执行之前
/// 都会按当下的磁盘和数据库状态重新校验一遍。
/// </summary>
public partial class MergeWindow : Window
{
    /// <param name="viewModel">合并窗口的视图模型。</param>
    public MergeWindow(MergeWindowViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        DataContext = viewModel;
        Loaded += OnLoaded;
    }

    /// <summary>合并窗口的视图模型。</summary>
    public MergeWindowViewModel ViewModel => (MergeWindowViewModel)DataContext;

    /// <summary>窗口打开之后才算计划 —— 算计划要读数据库，不该在构造函数里做。</summary>
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        await ViewModel.LoadAsync();
    }

    // ================================================================
    // 方向（需求 §四）
    // ================================================================

    private async void DirectionRadio_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag })
        {
            return;
        }

        var direction = string.Equals(tag, "BtoA", StringComparison.Ordinal)
            ? MergeDirection.BtoA
            : MergeDirection.AtoB;

        await ViewModel.SetDirectionAsync(direction);
    }

    // ================================================================
    // 执行 / 关闭
    // ================================================================

    private async void StartMergeButton_Click(object sender, RoutedEventArgs e)
    {
        // CanExecute 已经挡过一次（按钮是灰的），这里再挡一次是刻意的：
        // 按钮的可用性走绑定，而绑定失效（例如某次 PropertyChanged 漏了）
        // 的后果是「合并已经结束了还被按了一下」。
        if (!ViewModel.CanExecute)
        {
            return;
        }

        await ViewModel.ExecuteAsync();
    }

    /// <summary>
    /// 合并【正在进行】时绝不允许关窗。
    ///
    /// ============================================================
    /// 【为什么连标题栏上的 × 都要挡住】
    /// ============================================================
    /// 关掉窗口不会让已经在跑的复制停下来 —— 它只是让用户看不见了。
    /// 用户会以为自己「取消了」，而磁盘上的文件其实还在一个一个地出现。
    /// 与其让他对着一个正在变的磁盘猜，不如让他看见进度。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (ViewModel.IsBusy)
        {
            e.Cancel = true;
            return;
        }

        base.OnClosing(e);
    }

    /// <summary>
    /// 取消 / 关闭。
    ///
    /// ⚠️ 合并【正在进行】时绝不关窗：关掉窗口不会让已经在跑的复制停下来，
    /// 用户会以为「我取消了」，而磁盘上的文件其实还在变。
    /// </summary>
    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy)
        {
            return;
        }

        Close();
    }
}
