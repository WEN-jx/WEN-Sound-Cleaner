using System.Drawing;
using System.Windows.Forms;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.App.Services;

/// <summary>
/// 系统托盘图标的【唯一】实现。
///
/// ============================================================
/// 【这是整个程序里唯一碰 System.Windows.Forms 的文件】
/// ============================================================
/// WPF 自己【没有】系统托盘控件。要在通知区域放一个图标，
/// 现实里只有两条路：
///   1. 引第三方库（Hardcodet.NotifyIcon.Wpf 之类）；
///   2. 用 .NET 自带的 System.Windows.Forms.NotifyIcon。
///
/// 选 2。理由：
///   · 它是 .NET 桌面运行时【本来就带着】的，不需要新增任何 NuGet 包 ——
///     这个项目的依赖只有 Microsoft.Data.Sqlite，多一个包就多一份
///     还原失败、版本冲突、离线装不上的风险；
///   · 它被微软维护了二十年，托盘的各种系统边界情况（任务栏重建、
///     资源管理器重启、气泡通知队列）都处理过了；
///   · 唯一代价是 App 项目要开 UseWindowsForms。
///
/// 但 UseWindowsForms 会往【隐式 using】里塞 System.Windows.Forms，
/// 于是 Application / MessageBox / Clipboard / ComboBox 这些名字
/// 会和 WPF 的那一套撞车（CS0104 不明确的引用）。
/// 处理办法写在 csproj 里：把 System.Windows.Forms 从隐式 using 里摘掉，
/// 只在这个文件里显式 using。这样「谁在跟 WinForms 打交道」一眼可见，
/// 而不是整个项目的界面代码都被它渗透。
/// </summary>
internal sealed class TrayIconService : ITrayPresenter
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Icon? _ownedIcon;

    private bool _disposed;

    public TrayIconService()
    {
        _menu = BuildMenu();
        ThemeManager.ThemeChanged += OnThemeChanged;

        var icon = ResolveIcon(out var ownedIcon);
        _ownedIcon = ownedIcon;

        _notifyIcon = new NotifyIcon
        {
            Icon = icon,
            Text = TrayTooltip.Build(TrayTooltip.Ready),
            ContextMenuStrip = _menu,
            Visible = false,
        };

        // 双击图标 = 恢复主窗口。这是 Windows 托盘最根深蒂固的习惯，
        // 不做的话用户会以为图标是坏的。
        _notifyIcon.MouseDoubleClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
            {
                ShowRequested?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    /// <inheritdoc />
    public bool IsVisible => !_disposed && _notifyIcon.Visible;

    /// <inheritdoc />
    public event EventHandler? ShowRequested;

    /// <inheritdoc />
    public event EventHandler? HideRequested;

    /// <inheritdoc />
    public event EventHandler? StatusRequested;

    /// <inheritdoc />
    public event EventHandler? ExitRequested;

    /// <inheritdoc />
    public void Show()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.Visible = true;
        }
        catch (Exception)
        {
            // 托盘不可用（远程会话 / 通知区域被策略关掉）不该让程序崩。
            // 界面会通过 IsVisible 看到「托盘没起来」，从而保持「关闭 = 退出」的老行为 ——
            // 那比把窗口藏起来却没有任何办法再打开要好得多。
        }
    }

    /// <inheritdoc />
    public void UpdateTooltip(string text)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            // 长度上限在 TrayTooltip 里单点保证（实测 127，超过会抛异常）；
            // 这里再兜一层 try/catch，因为「托盘提示太长」抛的是异常而不是被截断 ——
            // 那是后台任务正在跑的时候，绝不能让它把程序带崩。
            _notifyIcon.Text = TrayTooltip.Truncate(text);
        }
        catch (Exception)
        {
            // 提示文字设不上就算了，不影响任何功能。
        }
    }

    /// <inheritdoc />
    public void Notify(string title, string message)
    {
        if (_disposed || !_notifyIcon.Visible)
        {
            return;
        }

        try
        {
            // 标题和正文走的是 Win32 的定长缓冲区，上限比悬停提示短得多，
            // 而且同样是「超了抛异常」而不是被截断。裁剪规则单点在 TrayTooltip 里。
            _notifyIcon.BalloonTipTitle = TrayTooltip.Truncate(title, TrayTooltip.MaxBalloonTitleLength);
            _notifyIcon.BalloonTipText = TrayTooltip.Truncate(message, TrayTooltip.MaxBalloonTextLength);
            _notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(5000);
        }
        catch (Exception)
        {
            // 气泡通知弹不出来不影响任务结果。
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ThemeManager.ThemeChanged -= OnThemeChanged;

        // 【顺序不能反】先 Visible = false 再 Dispose。
        // 直接 Dispose 有时会在通知区域留下一个「幽灵图标」：
        // 图标还在，但鼠标怎么点都没反应，要等用户把鼠标划过去才会消失。
        try
        {
            _notifyIcon.Visible = false;
        }
        catch (Exception)
        {
            // 忽略
        }

        _notifyIcon.Dispose();
        _menu.Dispose();

        // 从 exe 里抠出来的图标是我们自己 new 的，必须自己释放。
        // SystemIcons.Application 是共享对象，那种情况下 _ownedIcon 是 null，不能碰。
        _ownedIcon?.Dispose();
    }

    // ================================================================
    // 内部
    // ================================================================

    private ContextMenuStrip BuildMenu()
    {
        var palette = ThemeManager.CurrentPalette;
        var menu = new ContextMenuStrip
        {
            BackColor = ParseColor(palette.Panel),
            ForeColor = ParseColor(palette.Text),
            ShowImageMargin = false,
            Renderer = new StudioTrayMenuRenderer(),
        };

        // 菜单的内容和顺序由 Core 的 TrayMenu 决定（那里能被测试直接断言），
        // 这里只负责「照着那张表往 WinForms 菜单里塞控件」。
        foreach (var label in TrayMenu.Layout)
        {
            if (label is null)
            {
                menu.Items.Add(new ToolStripSeparator());
                continue;
            }

            menu.Items.Add(CreateItem(label, ResolveAction(label)));
        }

        return menu;
    }

    private void OnThemeChanged(object? sender, ThemePalette palette)
    {
        if (_disposed) return;
        try
        {
            var panel = ParseColor(palette.Panel);
            var text = ParseColor(palette.Text);
            _menu.BackColor = panel;
            _menu.ForeColor = text;
            foreach (ToolStripItem item in _menu.Items)
            {
                item.BackColor = panel;
                item.ForeColor = text;
            }
            _menu.Invalidate();
        }
        catch
        {
            // 托盘菜单已销毁或跨线程时忽略
        }
    }

    private static Color ParseColor(string hex)
    {
        var trimmed = hex.TrimStart('#');
        if (trimmed.Length == 8) trimmed = trimmed[2..];
        var val = Convert.ToInt32(trimmed, 16);
        return Color.FromArgb((val >> 16) & 0xFF, (val >> 8) & 0xFF, val & 0xFF);
    }

    private sealed class StudioTrayMenuRenderer : ToolStripProfessionalRenderer
    {
        public StudioTrayMenuRenderer() : base(new StudioTrayColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var palette = ThemeManager.CurrentPalette;
            e.TextColor = e.Item.Enabled
                ? ParseColor(palette.Text)
                : ParseColor(palette.TextMuted);
            base.OnRenderItemText(e);
        }
    }

    private sealed class StudioTrayColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => ParseColor(ThemeManager.CurrentPalette.Panel);
        public override Color ImageMarginGradientBegin => ParseColor(ThemeManager.CurrentPalette.Panel);
        public override Color ImageMarginGradientMiddle => ParseColor(ThemeManager.CurrentPalette.Panel);
        public override Color ImageMarginGradientEnd => ParseColor(ThemeManager.CurrentPalette.Panel);
        public override Color MenuBorder => ParseColor(ThemeManager.CurrentPalette.Border);
        public override Color MenuItemBorder => ParseColor(ThemeManager.CurrentPalette.AccentBorder);
        public override Color MenuItemSelected => ParseColor(ThemeManager.CurrentPalette.Hover);
        public override Color MenuItemSelectedGradientBegin => ParseColor(ThemeManager.CurrentPalette.Hover);
        public override Color MenuItemSelectedGradientEnd => ParseColor(ThemeManager.CurrentPalette.Hover);
        public override Color SeparatorDark => ParseColor(ThemeManager.CurrentPalette.BorderSubtle);
        public override Color SeparatorLight => ParseColor(ThemeManager.CurrentPalette.BorderSubtle);
    }

    /// <summary>把菜单项的文字映射到它该触发的事件。</summary>
    private Action ResolveAction(string label) => label switch
    {
        TrayMenu.ShowWindow => () => ShowRequested?.Invoke(this, EventArgs.Empty),
        TrayMenu.HideWindow => () => HideRequested?.Invoke(this, EventArgs.Empty),
        TrayMenu.ShowStatus => () => StatusRequested?.Invoke(this, EventArgs.Empty),
        TrayMenu.Exit => () => ExitRequested?.Invoke(this, EventArgs.Empty),

        // 理论上到不了这里（TrayMenu.Layout 里的每一项都有对应的事件）。
        // 留着它是为了「将来有人在 Core 里加了一项却忘了接事件」时，
        // 菜单不会因为找不到映射就整块建不出来。
        _ => static () => { },
    };

    private static ToolStripMenuItem CreateItem(string text, Action onClick)
    {
        var palette = ThemeManager.CurrentPalette;
        var item = new ToolStripMenuItem(text)
        {
            ForeColor = ParseColor(palette.Text),
            BackColor = ParseColor(palette.Panel),
            Padding = new Padding(8, 4, 16, 4),
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>
    /// 取一个托盘图标。
    ///
    /// 优先用程序自己的图标（ExtractAssociatedIcon 从 exe 里抠），
    /// 抠不出来就退回系统自带的通用应用图标 ——
    /// 宁可图标难看一点，也不要因为取不到图标就整个托盘功能不可用。
    /// </summary>
    private static Icon ResolveIcon(out Icon? owned)
    {
        try
        {
            var executable = Environment.ProcessPath;

            if (!string.IsNullOrWhiteSpace(executable))
            {
                var extracted = Icon.ExtractAssociatedIcon(executable);

                if (extracted is not null)
                {
                    owned = extracted;
                    return extracted;
                }
            }
        }
        catch (Exception)
        {
            // 落到下面的兜底
        }

        // 共享图标，【不能】由我们释放，所以 owned 保持 null。
        owned = null;
        return SystemIcons.Application;
    }
}
