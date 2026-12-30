using System.Windows;

namespace WENSoundCleaner.App;

/// <summary>
/// 「关闭窗口不会退出软件」的一次性提示窗口。
///
/// 它【不】自己决定要不要显示、也【不】自己保存「不再提示」——
/// 那两件事都由 App 做（它才知道设置文件在哪、以及这次该不该弹）。
/// 本窗口只负责显示和把勾选状态交出去。
/// </summary>
public partial class CloseToTrayHintWindow : Window
{
    public CloseToTrayHintWindow()
    {
        InitializeComponent();
        Services.ThemeManager.ApplyToWindow(this);
    }

    /// <summary>用户勾了「不再提示」。</summary>
    public bool DoNotShowAgain => DoNotShowAgainCheckBox.IsChecked == true;

    private void OkButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
