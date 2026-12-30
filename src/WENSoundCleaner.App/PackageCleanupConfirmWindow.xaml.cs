using System.Windows;
using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.App;

/// <summary>
/// 删除音效包之前的确认窗口。
///
/// 本文件没有业务逻辑：它只把 <see cref="PackageDeletePlan"/> 显示出来，
/// 然后返回用户按了哪个按钮。所有文案都在计划对象里算好了。
///
/// 这个窗口【不会】删除任何东西 —— 它只是把「要删什么」讲清楚。
/// 真正动手的是调用方在 <c>ShowDialog() == true</c> 之后做的事。
/// </summary>
public partial class PackageCleanupConfirmWindow : Window
{
    /// <param name="plan">只读的删除计划（要删哪些包、总计多少）。</param>
    public PackageCleanupConfirmWindow(PackageDeletePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);
        DataContext = plan;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
