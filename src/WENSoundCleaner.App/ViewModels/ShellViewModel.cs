namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 一级工作区 —— 也就是「真正干活的地方」。
///
/// ============================================================
/// 【为什么只有两个】
/// ============================================================
/// 整个软件里，用户「打开它就是为了干这件事」的只有两件：
///   1. 音效包重复清理（文件夹级：哪些音效包是重复的、该留哪个包）
///   2. 精确重复（文件级：哪些文件字节完全一样、该留哪一份）
///
/// 其余的（音效库、文件列表、空文件夹、扫描状态）都是【为了这两件事服务】的，
/// 所以它们不该和这两个抢视觉权重 —— 见 <see cref="ShellPanel"/>。
///
/// 顺序就是界面上从左到右的顺序：音效包重复清理在前。
/// </summary>
public enum ShellWorkspace
{
    /// <summary>音效包重复清理（文件夹级）。</summary>
    PackageCleanup = 0,

    /// <summary>精确重复（文件级）。</summary>
    ExactDuplicate = 1,
}

/// <summary>
/// 可以被打开 / 关闭的辅助面板与工具。
///
/// ============================================================
/// 【分层】—— 这决定了谁能和谁同时出现
/// ============================================================
///   · <see cref="Library"/> / <see cref="FileList"/>  二级辅助面板
///       —— 两个是【同一层】，互相排斥（不允许「左边音效库 + 右边文件列表」）；
///   · <see cref="MoreMenu"/>                          轻量弹出菜单
///       —— 浮在一切之上，点外部 / 按 Esc / 点菜单项都会关掉它；
///          它【不】关掉已经打开的辅助面板（用户可能就是要一边看列表一边用工具）；
///   · <see cref="TaskCenter"/>                        系统状态面板
///       —— 打开它会关掉二级面板（它是系统级的，不该和内容面板叠在一起）；
///   · <see cref="EmptyFolders"/>                      工具页
///       —— 占据主工作区，打开它会关掉二级面板。
///
/// 这套分层不是随手定的：它对应需求里「同层级辅助面板互斥」和
/// 「Esc 一次只关一层」两条规则。
/// </summary>
public enum ShellPanel
{
    /// <summary>全部关闭。</summary>
    None = 0,

    /// <summary>音效库（二级辅助面板，从左侧滑出）。</summary>
    Library = 1,

    /// <summary>文件列表（二级辅助面板，从右侧滑出）。</summary>
    FileList = 2,

    /// <summary>⋯ 更多（轻量弹出菜单）。</summary>
    MoreMenu = 3,

    /// <summary>后台任务（四级：扫描 / Hash / 补读的进度与操作）。</summary>
    TaskCenter = 4,

    /// <summary>空文件夹（三级工具）。</summary>
    EmptyFolders = 5,
}

/// <summary>
/// 外壳（主窗口框架）的视图模型：只回答一个问题 ——
/// <b>现在哪些辅助面板是打开的、为什么打开、什么时候必须关掉。</b>
///
/// ============================================================
/// 【为什么这件事要单独一个类】
/// ============================================================
/// 需求里对辅助面板的开关规则写得很细（默认关闭、同层互斥、切页全关、
/// Esc 逐层、不自动打开、不因记住尺寸而自动打开……）。这些规则如果散在
/// <c>MainWindow.xaml.cs</c> 的事件处理器里，就没法被测试直接断言 ——
/// 只能靠「真的去点一下看看」，而点不到的路径（比如「扫描完成后不许自动打开面板」）
/// 就永远没人守。
///
/// 所以它们全部集中在这里，成为一个可以逐条写断言的纯状态机。
///
/// ============================================================
/// 【这个类里绝不出现的东西】
/// ============================================================
/// 没有任何 <c>System.Windows</c> 类型（没有 Visibility / GridLength / Thickness），
/// 没有动画，没有计时器。界面怎么把这个状态画出来（滑入 / 淡出 / 覆盖 / 挤压）
/// 是 XAML 的事，本类一概不关心。
/// </summary>
public sealed class ShellViewModel : ObservableObject
{
    /// <summary>音效库面板的默认标题。</summary>
    public const string LibraryDefaultTitle = "音效库";

    /// <summary>文件列表面板的默认标题。</summary>
    public const string FileListDefaultTitle = "文件列表";

    /// <summary>面板宽度下限 / 上限（见需求 §25.25：音效库 220~280、文件列表 300~420）。</summary>
    public const double LibraryPanelMinWidth = 220;
    public const double LibraryPanelMaxWidth = 280;
    public const double FileListPanelMinWidth = 300;
    public const double FileListPanelMaxWidth = 420;

    private ShellWorkspace _activeWorkspace = ShellWorkspace.PackageCleanup;
    private ShellPanel _activePanel = ShellPanel.None;
    private string _libraryPanelTitle = LibraryDefaultTitle;
    private string _fileListPanelTitle = FileListDefaultTitle;
    private double _libraryPanelWidth = 260;
    private double _fileListPanelWidth = 380;

    // ================================================================
    // 一级工作区
    // ================================================================

    /// <summary>
    /// 当前的一级工作区。
    ///
    /// ⚠️ 切换工作区【必须】把所有辅助面板关掉，而且【不记住】它们的打开状态
    /// （需求 §25.22 / §25.23）。理由：用户在「音效包重复清理」里打开文件列表
    /// 是想看这个包的独有文件；切到「精确重复」之后，那个列表说的已经不是
    /// 他现在看的东西了 —— 留着它只会让人以为「这边也有这 18 个文件」。
    /// 宁可让用户再点一次，也不要让他看着一份过期上下文的数据做决定。
    /// </summary>
    public ShellWorkspace ActiveWorkspace
    {
        get => _activeWorkspace;
        set
        {
            if (!SetProperty(ref _activeWorkspace, value))
            {
                return;
            }

            CloseAllPanels();

            OnPropertyChanged(nameof(ActiveWorkspaceIndex));
            OnPropertyChanged(nameof(IsPackageWorkspaceActive));
            OnPropertyChanged(nameof(IsDuplicateWorkspaceActive));
        }
    }

    /// <summary>
    /// 给 <c>TabControl.SelectedIndex</c> 用的整数形式。
    ///
    /// 之所以不直接把 <see cref="ActiveWorkspace"/> 绑到 SelectedIndex：
    /// 那样得写一个值转换器，而转换器一旦写错是【运行期】才报错的东西。
    /// 这里把换算收在一个属性里，两边都能绑。
    /// </summary>
    public int ActiveWorkspaceIndex
    {
        get => (int)_activeWorkspace;
        set
        {
            var normalized = value switch
            {
                (int)ShellWorkspace.ExactDuplicate => ShellWorkspace.ExactDuplicate,
                _ => ShellWorkspace.PackageCleanup,
            };

            ActiveWorkspace = normalized;
        }
    }

    /// <summary>当前是不是「音效包重复清理」。顶栏的分段按钮用它显示选中态。</summary>
    public bool IsPackageWorkspaceActive => _activeWorkspace == ShellWorkspace.PackageCleanup;

    /// <summary>当前是不是「精确重复」。</summary>
    public bool IsDuplicateWorkspaceActive => _activeWorkspace == ShellWorkspace.ExactDuplicate;

    // ================================================================
    // 辅助面板
    // ================================================================

    /// <summary>当前打开的面板。同一时刻最多只有一个（轻量菜单除外，见类注释）。</summary>
    public ShellPanel ActivePanel
    {
        get => _activePanel;
        private set
        {
            if (!SetProperty(ref _activePanel, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsLibraryPanelOpen));
            OnPropertyChanged(nameof(IsFileListPanelOpen));
            OnPropertyChanged(nameof(IsMoreMenuOpen));
            OnPropertyChanged(nameof(IsTaskCenterOpen));
            OnPropertyChanged(nameof(IsEmptyFolderToolOpen));
            OnPropertyChanged(nameof(IsAnyPanelOpen));
            OnPropertyChanged(nameof(IsAnyAuxiliaryPanelOpen));
        }
    }

    public bool IsLibraryPanelOpen => _activePanel == ShellPanel.Library;

    public bool IsFileListPanelOpen => _activePanel == ShellPanel.FileList;

    public bool IsMoreMenuOpen => _activePanel == ShellPanel.MoreMenu;

    public bool IsTaskCenterOpen => _activePanel == ShellPanel.TaskCenter;

    public bool IsEmptyFolderToolOpen => _activePanel == ShellPanel.EmptyFolders;

    /// <summary>有没有任何面板打开着。界面用它决定要不要铺那层「点外面关掉」的遮罩。</summary>
    public bool IsAnyPanelOpen => _activePanel != ShellPanel.None;

    /// <summary>打开的是不是二级辅助面板（音效库 / 文件列表）。</summary>
    public bool IsAnyAuxiliaryPanelOpen =>
        _activePanel is ShellPanel.Library or ShellPanel.FileList;

    // ---------------- 标题（需求 §25.5：面板必须知道自己是【为什么】打开的） ----------------

    /// <summary>
    /// 音效库面板的标题。
    ///
    /// 它不能永远写「音效库」—— 从「看某个包的文件」这条路进来的时候，
    /// 标题应该是那个包的名字，否则用户得自己回忆「我刚才点的是哪个」。
    /// </summary>
    public string LibraryPanelTitle
    {
        get => _libraryPanelTitle;
        private set => SetProperty(ref _libraryPanelTitle, value);
    }

    /// <summary>
    /// 文件列表面板的标题。例如「A 独有 · 18 个文件」「重复文件 · 12 个」。
    ///
    /// 一个不带上下文的「文件列表」标题等于没说 —— 用户看到 18 行文件，
    /// 却不知道这 18 个是「A 独有」还是「冲突」。
    /// </summary>
    public string FileListPanelTitle
    {
        get => _fileListPanelTitle;
        private set => SetProperty(ref _fileListPanelTitle, value);
    }

    // ---------------- 尺寸（需求 §25.24：只记住尺寸，绝不因为记住尺寸而自动打开） ----------------

    /// <summary>音效库面板宽度。夹在 220~280 之间。</summary>
    public double LibraryPanelWidth
    {
        get => _libraryPanelWidth;
        set => SetProperty(ref _libraryPanelWidth, Clamp(value, LibraryPanelMinWidth, LibraryPanelMaxWidth));
    }

    /// <summary>文件列表面板宽度。夹在 300~420 之间。</summary>
    public double FileListPanelWidth
    {
        get => _fileListPanelWidth;
        set => SetProperty(ref _fileListPanelWidth, Clamp(value, FileListPanelMinWidth, FileListPanelMaxWidth));
    }

    // ================================================================
    // 开关
    // ================================================================

    /// <summary>
    /// 点顶栏入口：开着就关、关着就开。
    ///
    /// ⚠️ 这是【唯一】会打开面板的用户动作之一。需求 §25.18 明确禁止
    /// 「鼠标悬停自动打开」、§25.19 禁止「鼠标移开自动关闭」——
    /// 所以本类里没有任何和悬停有关的东西，只有这个方法。
    /// </summary>
    public void Toggle(ShellPanel panel, string? contextTitle = null)
    {
        if (panel == ShellPanel.None)
        {
            CloseAllPanels();
            return;
        }

        if (_activePanel == panel)
        {
            CloseAllPanels();
            return;
        }

        Open(panel, contextTitle);
    }

    /// <summary>
    /// 打开一个面板。
    ///
    /// 互斥规则在这里一处收口（需求 §25.7）：同一时刻只留一个面板。
    /// 因为界面上所有面板都绑在 <see cref="ActivePanel"/> 的派生属性上，
    /// 所以「先关掉别的」不需要在 XAML 里写第二遍。
    /// </summary>
    public void Open(ShellPanel panel, string? contextTitle = null)
    {
        if (panel == ShellPanel.None)
        {
            CloseAllPanels();
            return;
        }

        switch (panel)
        {
            case ShellPanel.Library:
                LibraryPanelTitle = string.IsNullOrWhiteSpace(contextTitle)
                    ? LibraryDefaultTitle
                    : contextTitle;
                break;

            case ShellPanel.FileList:
                FileListPanelTitle = string.IsNullOrWhiteSpace(contextTitle)
                    ? FileListDefaultTitle
                    : contextTitle;
                break;

            default:
                break;
        }

        ActivePanel = panel;
    }

    /// <summary>
    /// 关闭某一个面板（点它的 × 时用）。
    ///
    /// 关的不是当前打开的那个就什么都不做 —— 这样界面上「过期」的关闭请求
    /// 不会把用户刚打开的另一个面板顺手关掉。
    /// </summary>
    public void Close(ShellPanel panel)
    {
        if (_activePanel == panel)
        {
            ActivePanel = ShellPanel.None;
        }
    }

    /// <summary>
    /// 把所有面板关掉。
    ///
    /// 切工作区、按 Esc 到底、或者用户在别处做了一个「应该清场」的动作时调用。
    /// 关掉之后主工作区恢复它本来就一直有的完整宽度（见 <see cref="LibraryPanelWidth"/> 的说明：
    /// 面板是【覆盖】上去的，不是挤压主工作区的）。
    /// </summary>
    public void CloseAllPanels() => ActivePanel = ShellPanel.None;

    // ================================================================
    // Esc：一次只关一层（需求 §25.20）
    // ================================================================

    /// <summary>
    /// 用户按了 Esc。
    ///
    /// 优先级（一次只关一层，绝不一次全关）：
    ///   1. 轻量弹出菜单（⋯ 更多）—— 它是最上面那一层；
    ///   2. 工具页（空文件夹）；
    ///   3. 辅助面板 / 系统面板（音效库、文件列表、后台任务）。
    ///
    /// 返回 true 表示「这一下 Esc 我处理了」。返回 false 表示所有面板都已经关了 ——
    /// 这时候 Esc 该交给页面自己（例如把展开的「对比详情」收起来），
    /// 界面层不许把它当成「退出程序」之类的重动作。
    ///
    /// 确认对话框那一层由 WPF 的模态窗口自己处理（Esc 关对话框是系统行为），
    /// 所以这里不需要也不应该去管它。
    /// </summary>
    public bool HandleEscape()
    {
        switch (_activePanel)
        {
            case ShellPanel.None:
                return false;

            default:
                ActivePanel = ShellPanel.None;
                return true;
        }
    }

    // ================================================================
    // 上下文标题（需求 §25.5）
    // ================================================================

    /// <summary>
    /// 用「这一批文件是什么」拼一个文件列表标题，例如「A 独有 · 18 个文件」。
    ///
    /// 单独抽出来是因为拼法必须一致：标题里既要有【这批文件是什么】，
    /// 也要有【有几个】—— 只写「文件列表」等于没说，只写「18 个文件」
    /// 又不知道是哪种 18 个。
    /// </summary>
    public static string BuildFileListTitle(string what, long count) =>
        string.IsNullOrWhiteSpace(what)
            ? $"{FileListDefaultTitle} · {count:N0} 个文件"
            : $"{what} · {count:N0} 个文件";

    private static double Clamp(double value, double min, double max) =>
        double.IsNaN(value) ? min : Math.Clamp(value, min, max);
}
