using System.Windows;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.App;

/// <summary>
/// 恢复确认窗口。
///
/// 只做两件事：把计划交给视图模型去格式化、把用户的选择变成 DialogResult。
/// 没有任何文件操作 —— 真正执行的是 <see cref="MainWindow"/> 里
/// 拿到 DialogResult 之后才发起的那一步。
///
/// <c>ShowDialog()</c> 返回 true 才代表用户亲手按了「恢复文件」；
/// 点取消、按 Esc、点右上角关闭，全都返回 false/null。
/// </summary>
public partial class RestoreConfirmWindow : Window
{
    public RestoreConfirmWindow(RestorePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        ViewModel = new RestoreConfirmViewModel(plan);
        DataContext = ViewModel;
    }

    /// <summary>这个窗口上显示的内容。</summary>
    public RestoreConfirmViewModel ViewModel { get; }

    /// <summary>用户要执行的那份计划。</summary>
    public RestorePlan Plan => ViewModel.Plan;

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
