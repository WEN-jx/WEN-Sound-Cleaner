using System.Windows;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Cleanup;

namespace WENSoundCleaner.App;

/// <summary>
/// 清理结果窗口。
///
/// 只负责把 <see cref="CleanupResult"/> 显示出来。它不刷新任何东西 ——
/// 界面刷新是执行完清理之后由视图模型重新查 Core 完成的，
/// 和这个窗口没有任何关系。
/// </summary>
public partial class CleanupResultWindow : Window
{
    public CleanupResultWindow(CleanupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        ViewModel = new CleanupResultViewModel(result);
        DataContext = ViewModel;
    }

    /// <summary>这个窗口上显示的内容。</summary>
    public CleanupResultViewModel ViewModel { get; }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
