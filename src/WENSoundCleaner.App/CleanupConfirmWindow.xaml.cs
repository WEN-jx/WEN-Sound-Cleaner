using System.Windows;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Cleanup;

namespace WENSoundCleaner.App;

/// <summary>
/// 清理确认窗口。
///
/// 只做两件事：把计划交给视图模型去格式化、把用户的选择变成 DialogResult。
/// 没有任何文件操作 —— 真正执行的是 <see cref="MainWindow"/> 里
/// 拿到 DialogResult 之后才发起的那一步。
///
/// <c>ShowDialog()</c> 返回 true 才代表用户亲手按了「发送到回收站」；
/// 点取消、按 Esc、点右上角关闭，全都返回 false/null。
/// </summary>
public partial class CleanupConfirmWindow : Window
{
    public CleanupConfirmWindow(CleanupPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        ViewModel = new CleanupConfirmViewModel(plan);
        DataContext = ViewModel;
    }

    /// <summary>这个窗口上显示的内容。</summary>
    public CleanupConfirmViewModel ViewModel { get; }

    /// <summary>用户要执行的那份计划。</summary>
    public CleanupPlan Plan => ViewModel.Plan;

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
