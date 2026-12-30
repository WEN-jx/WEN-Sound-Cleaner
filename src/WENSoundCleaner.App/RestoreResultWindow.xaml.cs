using System.Windows;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.App;

/// <summary>
/// 恢复结果窗口。
///
/// 只负责把 <see cref="RestoreResult"/> 显示出来。它不刷新任何东西 ——
/// 界面刷新是执行完恢复之后由视图模型重新查 Core 完成的，
/// 和这个窗口没有任何关系。
/// </summary>
public partial class RestoreResultWindow : Window
{
    public RestoreResultWindow(RestoreResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        ViewModel = new RestoreResultViewModel(result);
        DataContext = ViewModel;
    }

    /// <summary>这个窗口上显示的内容。</summary>
    public RestoreResultViewModel ViewModel { get; }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
