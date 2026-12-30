using System.Windows;

namespace WENSoundCleaner.App;

/// <summary>
/// 清理空文件夹之前的确认窗口。
///
/// 和别的确认窗口一样：本文件不删除任何东西，只把「要做什么」讲清楚，
/// 然后返回用户按了哪个按钮。
/// </summary>
public partial class EmptyFolderCleanupConfirmWindow : Window
{
    /// <param name="folderCount">要清理的目录数。</param>
    /// <param name="scanRoot">本次扫描的根目录（受保护，不会被删）。</param>
    public EmptyFolderCleanupConfirmWindow(int folderCount, string scanRoot)
    {
        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);

        ConfirmEmptyFolderCountText.Text = $"{folderCount} 个目录";
        ConfirmEmptyFolderRootText.Text = scanRoot;
        ConfirmEmptyFolderRootText.ToolTip = scanRoot;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
