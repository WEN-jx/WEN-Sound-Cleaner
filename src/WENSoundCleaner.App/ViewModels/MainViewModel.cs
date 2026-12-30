using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Metadata;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Core.Snapshot;
using WENSoundCleaner.Core.Workflows;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 文件列表里的一行。专门给界面用的展示对象，字段都是已经格式化好的。
///
/// 为什么不直接用 Core 的 FileModel：
///   1. FileModel 是数据库模型，不该被界面格式化逻辑污染；
///   2. 界面只拿一页（最多几百行），转换成展示对象几乎没有开销；
///   3. 以后界面要显示别的列，改这里就行，不用动 Core。
/// </summary>
public sealed record FileRow(
    long Id,
    string Filename,
    string Extension,
    string SizeText,
    DateTime ModifiedTime,
    string Status,
    string FullPath);

/// <summary>
/// 一个后台任务正常收尾时要弹给用户看的内容。
///
/// 分成标题和正文两段，是因为托盘气泡本来就是「一行标题 + 若干行正文」的结构，
/// 而标题走的是 Win32 的 64 字符定长缓冲区，比正文的 255 短得多 ——
/// 合成一个字符串的话，裁剪规则就说不清楚了。
/// </summary>
public sealed record TaskFinishedNotice(string Title, string Message);

/// <summary>
/// 主界面的视图模型。
///
/// ============================================================
/// 【职责边界】
/// ============================================================
/// 本类【只做三件事】：
///   1. 保存界面要显示的状态（进度、计数、文件列表）；
///   2. 把用户操作转成对 Core 服务的调用（开始扫描 / 暂停 / 继续 / 取消 / 分页查询）；
///   3. 把服务返回的结果和进度翻译成界面能直接绑定的属性。
///
/// 它【不包含任何业务逻辑】：
///   · 不知道目录怎么遍历；
///   · 不知道增量判断规则；
///   · 不知道 Hash 怎么算；
///   · 不写一行 SQL；
///   · 不引用任何 WPF 控件（Button / ProgressBar / MessageBox 一个都没有）。
///
/// 所以以后要换一套全新的界面，只需要重写 MainWindow，
/// 这个视图模型和整个 Core 都可以原样复用。
///
/// 「精确重复」那一块被拆到了 <see cref="DuplicateViewModel"/>，
/// 通过 <see cref="Duplicates"/> 暴露给界面 —— 它同样是纯视图模型，没有任何 WPF 引用。
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>状态下拉框里「不筛选」那一项的文字。</summary>
    public const string AllStatusesLabel = "全部";

    private readonly AppServices _services;
    private readonly Progress<ScanProgress> _scanProgress;
    private readonly Progress<HashProgress> _hashProgress;
    private readonly Progress<MetadataBackfillProgress> _metadataProgress;

    private IScanSession? _scanSession;
    private IHashSession? _hashSession;

    private bool _disposed;
    private bool _isScanning;
    private bool _isHashing;

    private LibraryModel? _selectedLibrary;
    private string _librarySummaryText = "—";

    private string _scanStatusText = "空闲";
    private string _currentFileText = "—";
    private string _scannedCountText = "0";
    private string _errorCountText = "0";
    private string _scanResultText = string.Empty;
    private double _scanProgressValue;

    /// <summary>
    /// 扫描进度条是不是「不确定态」（任务在跑，但总数还没统计出来）。
    ///
    /// ⚠️ 初值必须是 false —— 它代表的是【空闲】。
    ///    写成 true 的话，程序一打开、一次扫描都没跑过，
    ///    任务中心里那根进度条就会被画成【满格的浅蓝长条】：
    ///    它其实不动（模板里没有任何动画），但看起来就像一直在跑。
    ///    这正是需求 §十一 要消掉的那种「即使没有扫描也一直在那里」。
    ///    只有「任务已经在跑、但总数还不知道」才是 true。
    /// </summary>
    private bool _scanProgressIndeterminate;

    private string _hashStatusText = "空闲";
    private string _hashResultText = string.Empty;
    private double _hashProgressValue;

    /// <summary>
    /// Hash 的计数文字，例如「12,438 / 172,122」。
    ///
    /// 扫描有「数量」行、补读有计数，Hash 之前【什么都没有】——
    /// 而它恰恰是最慢的那个（一个库十几万个文件要读几十 GB）。
    /// 只有一根进度条、连「还剩多少个」都看不到，用户没法判断要不要等。
    /// </summary>
    private string _hashedCountText = "0";

    /// <summary>Hash 进度条的不确定态。初值 false = 空闲，理由同 <see cref="_scanProgressIndeterminate"/>。</summary>
    private bool _hashProgressIndeterminate;

    // ---------------- 音频信息补读（Stage 9.1） ----------------

    private IMetadataBackfillSession? _metadataSession;
    private bool _isBackfillingMetadata;
    private string _backfillStatusText = "空闲";
    private string _backfillCountText = string.Empty;
    private string _backfillResultText = string.Empty;
    private double _backfillProgressValue;

    /// <summary>补读进度条的不确定态。初值 false = 空闲，理由同 <see cref="_scanProgressIndeterminate"/>。</summary>
    private bool _backfillProgressIndeterminate;

    // ---------------- 后台任务中心 / 状态栏（Stage 9.6 · 工作区重构） ----------------
    //
    // 这一块只做一件事：把「三个后台任务里现在有没有在跑的、跑到哪了」
    // 汇总成两句能直接绑上去的字。
    //
    // ⚠️ 它【不】负责「要不要显示」—— 那是外壳（ShellViewModel）的事。
    // 这里只回答「如果显示，该显示什么」。

    /// <summary>刚刚完成的任务的短提示（例如「扫描完成」）。空字符串 = 没有提示。</summary>
    private string _taskNoticeText = string.Empty;

    /// <summary>
    /// 启动时检测到的音效库变化摘要（阶段 6）。空字符串 = 没有要提示的。
    ///
    /// ⚠️ 它和 <see cref="TaskNoticeText"/> 的**显示策略刻意不同**：
    ///    任务提示几秒后自己消失；而这一条是「你的音效库和上次确认过的不一样了」——
    ///    属于用户需要看一眼再决定的信息，自动消失等于没提示。
    ///    所以它一直留着，直到用户点「知道了」。
    /// </summary>
    private string _libraryChangeNotice = string.Empty;
    private readonly Lock _notificationIoLock = new();

    private string NotificationLogPath => System.IO.Path.Combine(
        _services.Paths.DatabaseDirectory, "notifications.log");

    public System.Collections.ObjectModel.ObservableCollection<string> NotificationHistory { get; } = [];

    public string NotificationEntryText => $"历史 {NotificationHistory.Count}";

    public void RecordNotification(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var sanitized = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var entry = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {sanitized}";
        NotificationHistory.Insert(0, entry);
        while (NotificationHistory.Count > 300) NotificationHistory.RemoveAt(NotificationHistory.Count - 1);
        OnPropertyChanged(nameof(NotificationEntryText));

        var snapshot = NotificationHistory.Reverse().ToArray();
        var path = NotificationLogPath;
        var logger = _services.Logger;
        _ = Task.Run(() =>
        {
            lock (_notificationIoLock)
            {
                try
                {
                    var dir = System.IO.Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                    var tmp = path + ".tmp";
                    System.IO.File.WriteAllLines(tmp, snapshot, new System.Text.UTF8Encoding(false));
                    System.IO.File.Move(tmp, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    logger.Warn($"写入通知历史失败：{ex.Message}", ex);
                }
            }
        });
    }

    public void LoadPersistedNotifications()
    {
        try
        {
            lock (_notificationIoLock)
            {
                if (!System.IO.File.Exists(NotificationLogPath)) return;
                var lines = System.IO.File.ReadAllLines(NotificationLogPath, System.Text.Encoding.UTF8);
                foreach (var line in lines.Reverse().Take(300))
                {
                    if (!string.IsNullOrWhiteSpace(line)) NotificationHistory.Add(line);
                }
            }
            OnPropertyChanged(nameof(NotificationEntryText));
        }
        catch (Exception ex)
        {
            _services.Logger.Warn($"读取通知历史失败：{ex.Message}", ex);
        }
    }

    public void ClearNotifications()
    {
        NotificationHistory.Clear();
        OnPropertyChanged(nameof(NotificationEntryText));
        var path = NotificationLogPath;
        var logger = _services.Logger;
        _ = Task.Run(() =>
        {
            lock (_notificationIoLock)
            {
                try
                {
                    JobCheckpointStore.DeleteReally(path);
                }
                catch (Exception ex)
                {
                    logger.Warn($"清空通知历史失败：{ex.Message}", ex);
                }
            }
        });
    }

    /// <summary>后台任务中心当前选中的页（0=扫描 1=Hash 2=补读）。界面上只是个视觉分组。</summary>
    private int _taskCenterTabIndex;

    // ---------------- 系统托盘 / 任务进度保护（Stage 9.5 / Patch） ----------------

    private string _trayText = TrayTooltip.Build(TrayTooltip.Ready);

    /// <summary>
    /// 上次程序没跑完的任务（启动时查一次）。没有的话是 null。
    /// </summary>
    private JobCheckpoint? _unfinishedTask;

    /// <summary>
    /// 续跑起点。点「继续任务」之后，下一次 <see cref="StartScanAsync"/> 会带上它。
    /// </summary>
    private JobResumePoint? _pendingResume;

    private ObservableCollection<FileRow> _fileRows = [];
    private int _filePage = 1;
    private int _fileTotalPages;
    private long _fileTotalCount;
    private string _filePageText = "第 0 / 0 页";
    private string _fileFilterText = string.Empty;
    private string _fileStatusFilter = AllStatusesLabel;
    private int _filePageSize = FileQuery.DefaultPageSize;
    private bool _fileListLoading;

    // ---------------- 单文件移动（V1.6 Step 3） ----------------

    private FileRow? _selectedFileRow;
    private bool _isMovingFile;
    private string _moveStatusText = string.Empty;

    public MainViewModel(AppServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        LoadPersistedNotifications();

        // Progress<T> 会捕获【创建它时】的同步上下文。
        // 视图模型是在界面线程上构造的，所以进度回调会自动被切回界面线程，
        // 界面代码不需要自己写 Dispatcher.Invoke。
        _scanProgress = new Progress<ScanProgress>(OnScanProgress);
        _hashProgress = new Progress<HashProgress>(OnHashProgress);
        _metadataProgress = new Progress<MetadataBackfillProgress>(OnMetadataBackfillProgress);

        Duplicates = new DuplicateViewModel(_services.Files, _services.Cleanup);
        Restore = new RestoreViewModel(_services.Restore);
        Stage9 = new Stage9ViewModel(_services);

        // Platform 的「等待用户授权」清单（Stage 6-C）。
        //
        // ⚠️ _services.Platform 为 null 表示「按配置不接入 Platform」——
        //    那时候这一段视图模型恒为空、界面上一行都不显示，
        //    与 V1.0.0 的单机界面逐像素一致。
        PlatformAuthorization = new PlatformAuthorizationViewModel(_services.Platform);
        PlatformAuthorization.PropertyChanged += OnPlatformAuthorizationPropertyChanged;

        // 外壳（顶部命令栏 / 辅助面板 / 状态栏）的状态机。
        // 它【不认识】本类，本类也不去驱动它的开关。
        //
        // ⚠️ 面板宽度【不】从设置里读。
        //    两个辅助面板都是固定宽度的浮层，界面上没有 GridSplitter / Thumb，
        //    用户根本改不了宽度 —— 之前把它写进设置文件，结果是一条
        //    只有读、没有写的死配置。宽度现在就是 ShellViewModel 里
        //    夹紧到 220–280 / 300–420 的常量（需求 §25.25）。
        Shell = new ShellViewModel();

        // 打开后台任务面板时把「待授权清单」重新读一遍。
        //
        // ⚠️ 为什么必须在**打开的那一刻**读：清单变化是事件通知的，
        //    而事件可能在订阅之前就发生过（程序刚启动、Platform 那边
        //    已经派过任务了）。只靠事件的话，用户会看到一份过期（空）的清单，
        //    而那正是「任务永远没人处理」这个 bug 的另一种形态。
        Shell.PropertyChanged += OnShellPropertyChanged;

        // 「执行清理」的可用性 = 「有保留选择」AND「没有别的任务在跑」。
        // 前半句在 Duplicates 里，后半句在本类里，所以这里要盯着它的变化。
        Duplicates.PropertyChanged += OnDuplicatesPropertyChanged;

        ReloadLibraries();

        // 启动时就把重复信息算一遍（走后台线程，不会卡住界面）。
        // 重复检测是跨音频库的，所以这里不依赖用户选了哪个库。
        _ = Duplicates.RefreshAsync();

        // 「可撤销的清理」也顺手查一次 —— 只读，只查 Operations 表，很便宜。
        _ = Restore.RefreshAsync();
    }

    // ================================================================
    // 绑定给界面的属性
    // ================================================================

    /// <summary>
    /// 「精确重复」面板的视图模型。
    ///
    /// 界面通过 <c>{Binding Duplicates.xxx}</c> 绑定它。
    /// 之所以单独拆一个视图模型而不是全塞进本类：
    /// 重复检测是一块独立的功能，界面以后要把它挪到别的窗口、
    /// 或者换成完全不同的呈现方式，都不需要动本类。
    /// </summary>
    public DuplicateViewModel Duplicates { get; }

    /// <summary>
    /// 撤销（Stage 8）面板的视图模型。
    ///
    /// 和 <see cref="Duplicates"/> 一样单独拆一个：撤销是一块独立的功能，
    /// 界面通过 <c>{Binding Restore.xxx}</c> 绑定它。
    /// </summary>
    public RestoreViewModel Restore { get; }

    /// <summary>
    /// Stage 9 面板的视图模型：音效包（A / B 双组对照）+ 空文件夹清理。
    ///
    /// 和前两个一样单独拆一个：这一块【不参与】音频扫描、Hash 和重复判断，
    /// 它读的是数据库里已经算好的包清单，以及磁盘上目录本身的空 / 非空状态。
    /// 界面通过 <c>{Binding Stage9.xxx}</c> 绑定它。
    /// </summary>
    public Stage9ViewModel Stage9 { get; }

    /// <summary>
    /// 「等待你授权的任务」那一段的视图模型（Stage 6-C）。
    ///
    /// ============================================================
    /// 【它为什么必须存在】
    /// ============================================================
    /// Platform 上处于 <c>WaitingForUser</c> 的任务，用 <c>ListPendingTasks</c>
    /// 【看不到】—— 也就是说，如果没有这一段界面，用户永远没有机会批准它们，
    /// 那些任务会在 Platform 上一直卡着，而 Cleaner 这边看起来一切正常。
    ///
    /// ⚠️ 未接入 Platform 时它恒为空、<see cref="PlatformAuthorizationViewModel.ShowSection"/>
    ///    恒为 false ⇒ 界面上【一个像素都不会多】。
    /// </summary>
    public PlatformAuthorizationViewModel PlatformAuthorization { get; }

    /// <summary>
    /// 外壳（顶部命令栏 / 辅助面板 / 状态栏）的视图模型。
    ///
    /// 单独拆一个类的理由见 <see cref="ShellViewModel"/>：需求里对辅助面板的
    /// 开关规则写得很细，那些规则必须能被逐条断言，而不能散在事件处理器里。
    /// </summary>
    public ShellViewModel Shell { get; }

    public string AppTitle => $"{AppInfo.Name}";

    public string VersionText => $"版本 {AppInfo.Version} · {AppInfo.Stage}";

    public string DataPathText => $"数据目录：{_services.Paths.DataRoot}";

    public ObservableCollection<LibraryModel> Libraries { get; } = [];

    public IReadOnlyList<string> StatusOptions { get; } =
        [AllStatusesLabel, FileStatuses.Active, FileStatuses.Missing,
         FileStatuses.Unreadable, FileStatuses.Deleted];

    public IReadOnlyList<int> PageSizeOptions { get; } = [50, 100, 200, 500];

    public LibraryModel? SelectedLibrary
    {
        get => _selectedLibrary;
        set
        {
            if (SetProperty(ref _selectedLibrary, value))
            {
                OnPropertyChanged(nameof(CanStartScan));
                OnPropertyChanged(nameof(CanStartHash));
                OnPropertyChanged(nameof(CanStartMetadataBackfill));
                OnPropertyChanged(nameof(CanMoveSelectedFile));
            }
        }
    }

    public string LibrarySummaryText
    {
        get => _librarySummaryText;
        private set => SetProperty(ref _librarySummaryText, value);
    }

    // ---------------- 扫描 ----------------

    public string ScanStatusText
    {
        get => _scanStatusText;
        private set => SetProperty(ref _scanStatusText, value);
    }

    public string CurrentFileText
    {
        get => _currentFileText;
        private set => SetProperty(ref _currentFileText, value);
    }

    public string ScannedCountText
    {
        get => _scannedCountText;
        private set => SetProperty(ref _scannedCountText, value);
    }

    public string ErrorCountText
    {
        get => _errorCountText;
        private set => SetProperty(ref _errorCountText, value);
    }

    public string ScanResultText
    {
        get => _scanResultText;
        private set => SetProperty(ref _scanResultText, value);
    }

    public double ScanProgressValue
    {
        get => _scanProgressValue;
        private set => SetProperty(ref _scanProgressValue, value);
    }

    /// <summary>总数还没统计出来时，进度条显示成不确定状态。</summary>
    public bool ScanProgressIndeterminate
    {
        get => _scanProgressIndeterminate;
        private set => SetProperty(ref _scanProgressIndeterminate, value);
    }

    // ---------------- Hash ----------------

    public string HashStatusText
    {
        get => _hashStatusText;
        private set => SetProperty(ref _hashStatusText, value);
    }

    public string HashResultText
    {
        get => _hashResultText;
        private set => SetProperty(ref _hashResultText, value);
    }

    /// <summary>Hash 的计数文字（「已算 / 总数」）。界面上的「数量」那一行绑它。</summary>
    public string HashedCountText
    {
        get => _hashedCountText;
        private set => SetProperty(ref _hashedCountText, value);
    }

    public double HashProgressValue
    {
        get => _hashProgressValue;
        private set => SetProperty(ref _hashProgressValue, value);
    }

    public bool HashProgressIndeterminate
    {
        get => _hashProgressIndeterminate;
        private set => SetProperty(ref _hashProgressIndeterminate, value);
    }

    // ---------------- 音频信息补读（Stage 9.1） ----------------

    public string BackfillStatusText
    {
        get => _backfillStatusText;
        private set => SetProperty(ref _backfillStatusText, value);
    }

    public string BackfillResultText
    {
        get => _backfillResultText;
        private set => SetProperty(ref _backfillResultText, value);
    }

    public double BackfillProgressValue
    {
        get => _backfillProgressValue;
        private set => SetProperty(ref _backfillProgressValue, value);
    }

    public bool BackfillProgressIndeterminate
    {
        get => _backfillProgressIndeterminate;
        private set => SetProperty(ref _backfillProgressIndeterminate, value);
    }

    /// <summary>补读的计数文字，例如「12,438 / 537,953」。</summary>
    public string BackfillCountText
    {
        get => _backfillCountText;
        private set => SetProperty(ref _backfillCountText, value);
    }

    // ================================================================
    // 后台任务中心 + 状态栏（Stage 9.6 · 工作区重构）
    //
    // ============================================================
    // 【为什么要「汇总」而不是把三个任务各显示一行】
    // ============================================================
    // 重构前，扫描 / Hash / 补读三块进度条【永远】画在主界面下方，
    // 各自一行「状态」+ 一根进度条。三个都不跑的时候，屏幕上就是
    // 三行「空闲」加三根一动不动的进度条 —— 占着一大块地方，
    // 却什么信息都没有。
    //
    // 现在的规则是：
    //   · 主界面上【一行都不留】。只有细状态栏左侧那一句；
    //   · 想看细节（按钮、三条进度、结果文字）→ 点顶栏的 ● 打开后台任务面板；
    //   · 三个都不跑 → 那一句就是「空闲」，面板也自动收起。
    //
    // 所以这里需要的是「当前到底哪个任务在跑、跑到哪了」这一个投影，
    // 而不是三份并列的状态。
    // ================================================================

    /// <summary>三个后台任务里有没有任何一个在跑。</summary>
    public bool HasActiveTask => IsScanning || IsHashing || IsBackfillingMetadata;

    /// <summary>正在跑的任务个数。顶栏那个入口用它决定显示「●」还是「● 2」。</summary>
    public int RunningTaskCount =>
        (IsScanning ? 1 : 0) + (IsHashing ? 1 : 0) + (IsBackfillingMetadata ? 1 : 0);

    /// <summary>
    /// 还有几条外部任务在等用户点头（Stage 6-C）。
    ///
    /// ⚠️ 它和 <see cref="RunningTaskCount"/> 是**两回事**：
    ///    待授权任务【没有在跑】—— 它停在那里等一个决定。
    ///    把它算进「正在跑的任务数」会让用户以为程序正在动他的文件。
    /// </summary>
    public int AwaitingTaskCount => PlatformAuthorization.AwaitingCount;

    /// <summary>
    /// 顶栏「后台任务」入口上的字。
    ///
    /// 空闲时就是一个点（需求 §25.29 要的「安静」），有任务时带上个数。
    /// 刻意【不】写「后台任务」四个字：那是一个常年挂着的入口，
    /// 写着名字就等于在主界面上多留了一块内容。
    ///
    /// ⚠️ 有待授权任务时**必须**把这件事说出来（Stage 6-C）：
    ///    那是一个【需要用户做点什么】的状态，而入口平时只是一个安静的小点 ——
    ///    不显示出来，用户永远不会知道有人在等他批准，任务就会一直卡着。
    ///    用「待授权」而不是「已完成」这类词，是因为它确实还没执行。
    /// </summary>
    public string TaskEntryText => (RunningTaskCount, AwaitingTaskCount) switch
    {
        (0, 0) => "●",
        (0, var awaiting) => $"● 待授权 {awaiting}",
        (var running, 0) => $"● {running}",
        (var running, var awaiting) => $"● {running} · 待授权 {awaiting}",
    };

    /// <summary>
    /// 刚刚完成的任务的短提示（「扫描完成」之类）。
    ///
    /// 它显示几秒钟就会自己消失（由界面上的定时器调用 <see cref="ClearTaskNotice"/>），
    /// 而不是像以前那样把「已完成」永久留在屏幕上。
    /// </summary>
    public string TaskNoticeText => _taskNoticeText;

    /// <summary>有没有完成提示要显示。</summary>
    public bool HasTaskNotice => _taskNoticeText.Length > 0;

    // ---------------- 启动变动检测（阶段 6） ----------------

    /// <summary>
    /// 启动时检测到的音效库变化摘要。空字符串 = 没有变化要提示。
    ///
    /// 它只讲**变化项**（哪个库新增 / 消失了哪些顶层条目、哪个库无法确认），
    /// 绝不会把整个音效库复述一遍 —— 用户的库有几十万个文件，复述没有价值。
    /// </summary>
    public string LibraryChangeNotice => _libraryChangeNotice;

    /// <summary>有没有音效库变化提示要显示。</summary>
    public bool HasLibraryChangeNotice => _libraryChangeNotice.Length > 0;

    /// <summary>显示一条音效库变化提示（由启动流程在后台检测完成后调用）。</summary>
    public void ShowLibraryChangeNotice(string summary)
    {
        _libraryChangeNotice = summary ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(_libraryChangeNotice))
        {
            RecordNotification($"[音效库变动] {_libraryChangeNotice}");
        }

        OnPropertyChanged(nameof(LibraryChangeNotice));
        OnPropertyChanged(nameof(HasLibraryChangeNotice));
    }

    /// <summary>用户点了「知道了」—— 收起变化提示。</summary>
    public void DismissLibraryChangeNotice()
    {
        if (_libraryChangeNotice.Length == 0)
        {
            return;
        }

        _libraryChangeNotice = string.Empty;
        OnPropertyChanged(nameof(LibraryChangeNotice));
        OnPropertyChanged(nameof(HasLibraryChangeNotice));
    }

    /// <summary>
    /// 把当前音频库状态拍成快照并保存（阶段 6）。
    ///
    /// ⚠️ 调用点只有两个，都是**任务级**时点：一次完整确认的整库扫描结束之后、
    ///    以及程序正常退出之前。绝不逐文件写（需求明令禁止）。
    /// </summary>
    /// <returns>保存成功返回 true。任何失败都返回 false，**绝不抛异常**。</returns>
    public async Task<bool> SaveLibraryStateAsync(string reason)
    {
        try
        {
            var libraries = _services.Libraries.GetLibraries();

            if (libraries.Count == 0)
            {
                return false;
            }

            var summaries = new Dictionary<long, LibrarySummary>();

            foreach (var library in libraries)
            {
                try
                {
                    summaries[library.Id] = await _services.Files.GetSummaryAsync(library.Id);
                }
                catch (Exception)
                {
                    // 统计摘要只是诊断信息，取不到不影响变动检测。
                }
            }

            return SaveLibraryStateCore(libraries, id => summaries.GetValueOrDefault(id), reason);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 同步版本，给**退出流程**用。
    ///
    /// ⚠️ 它【不查统计摘要】：那要走异步查询，而退出路径上不该再去等任何异步操作。
    ///    变动检测真正依赖的只有「顶层条目名」，统计摘要本来就只是诊断信息。
    /// </summary>
    public bool TrySaveLibraryStateNow(string reason)
    {
        try
        {
            var libraries = _services.Libraries.GetLibraries();

            if (libraries.Count == 0)
            {
                return false;
            }

            return SaveLibraryStateCore(libraries, _ => null, reason);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool SaveLibraryStateCore(
        IReadOnlyList<LibraryModel> libraries,
        Func<long, LibrarySummary?> summaryLookup,
        string reason)
    {
        var snapshot = LibraryStateCapture.Capture(libraries, summaryLookup, reason);

        return _services.LibraryState.TrySave(snapshot);
    }

    /// <summary>清掉完成提示。界面上的定时器到点之后调用它。</summary>
    public void ClearTaskNotice()
    {
        if (_taskNoticeText.Length == 0)
        {
            return;
        }

        _taskNoticeText = string.Empty;
        OnPropertyChanged(nameof(TaskNoticeText));
        OnPropertyChanged(nameof(HasTaskNotice));
        RaiseTaskSummaryStates();
    }

    /// <summary>
    /// 状态栏左边那一句。空闲时是「空闲」，有任务时是「正在扫描 · 12,438 / 537,953」。
    ///
    /// ⚠️ 这里刻意【不】包含「扫描文件路径」那一长串。路径放在
    /// <see cref="StatusBarDetailText"/> 里，由界面决定放哪（状态栏放不下就省略）。
    /// 把两者拼在一起的话，状态栏会被一条长路径撑开，把右边的内容挤走。
    /// </summary>
    public string StatusBarText
    {
        get
        {
            if (HasTaskNotice)
            {
                return _taskNoticeText;
            }

            if (IsScanning)
            {
                return $"正在扫描 · {_scannedCountText}";
            }

            if (IsHashing)
            {
                // ⚠️ 这里用【计数】而不是 HashStatusText。
                //    HashStatusText 只是「正在处理…」这种状态词，从头到尾一个字都不变 ——
                //    状态栏于是永远停在「正在计算 Hash · 正在处理…」，
                //    用户看不出它到底在走还是卡住了。
                //    扫描和补读这一行都带数字，Hash 没有理由是例外。
                return $"正在计算 Hash · {_hashedCountText}";
            }

            if (IsBackfillingMetadata)
            {
                return string.IsNullOrEmpty(_backfillCountText)
                    ? "正在补读音频信息"
                    : $"正在补读音频信息 · {_backfillCountText}";
            }

            return "空闲";
        }
    }

    /// <summary>
    /// 状态栏的第二段（当前正在处理的文件路径）。
    ///
    /// 只有扫描才有这个概念 —— Hash 和补读是一个一个文件读，没有「当前路径」
    /// 值得占用这一行。空闲时是空字符串。
    /// </summary>
    public string StatusBarDetailText =>
        IsScanning && !string.IsNullOrEmpty(_currentFileText) ? _currentFileText : string.Empty;

    /// <summary>状态栏那根细进度条的值。</summary>
    public double StatusBarProgressValue
    {
        get
        {
            if (IsScanning)
            {
                return _scanProgressValue;
            }

            if (IsHashing)
            {
                return _hashProgressValue;
            }

            if (IsBackfillingMetadata)
            {
                return _backfillProgressValue;
            }

            return 0;
        }
    }

    /// <summary>状态栏那根细进度条是不是不确定态。</summary>
    public bool StatusBarProgressIndeterminate
    {
        get
        {
            if (IsScanning)
            {
                return _scanProgressIndeterminate;
            }

            if (IsHashing)
            {
                return _hashProgressIndeterminate;
            }

            if (IsBackfillingMetadata)
            {
                return _backfillProgressIndeterminate;
            }

            return false;
        }
    }

    /// <summary>
    /// 状态栏要不要显示进度条。
    ///
    /// ⚠️ 空闲时【必须】是 false。需求 §十一 点名批评的就是
    /// 「没有扫描也一直有东西在动」—— 一个 <c>IsIndeterminate="True"</c>
    /// 的进度条即使没在扫描也会自己跑蚂蚁线，那正是要消掉的东西。
    /// </summary>
    public bool ShowStatusBarProgress => HasActiveTask;

    /// <summary>后台任务面板里默认展开哪一块（0=扫描 1=Hash 2=补读）。</summary>
    public int TaskCenterTabIndex
    {
        get => _taskCenterTabIndex;
        set => SetProperty(ref _taskCenterTabIndex, value);
    }

    // ================================================================
    // 系统托盘 / 任务进度保护（Stage 9.5 / Patch）
    //
    // ⚠️ 编号说明：这个功能最初被写成「Stage 9」，后来 Stage 9 被
    // 「音效包（文件夹级）管理与空文件夹清理」正式占用，于是它改成
    // 非编号的 Stage 9.5 / Patch。见 AppInfo.TrayFeature。
    // ================================================================

    /// <summary>
    /// 托盘图标上悬停时显示的文字。
    ///
    /// 它是【纯展示】的：从进度回调里算出来，不读磁盘、不查数据库。
    /// 长度上限由 <see cref="TrayTooltip"/> 保证。
    /// </summary>
    public string TrayText
    {
        get => _trayText;
        private set
        {
            if (SetProperty(ref _trayText, value))
            {
                TrayTextChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>托盘文案变了。托盘实现订阅它去更新悬停提示。</summary>
    public event EventHandler? TrayTextChanged;

    /// <summary>
    /// 一个后台任务正常收尾了。参数是给用户看的通知内容。
    ///
    /// 只在【正常完成】时触发 —— 取消和失败不该弹「完成」通知。
    /// 托盘实现订阅它去弹气泡，而且同一个任务只会弹一次。
    /// </summary>
    public event EventHandler<TaskFinishedNotice>? TaskFinished;

    /// <summary>当前是否有任务在跑。界面用它决定「关闭时要不要提示」。</summary>
    public bool HasRunningTask => IsScanning || IsHashing;

    /// <summary>
    /// 检查上次是不是有任务没做完。
    ///
    /// 【只在启动时调用一次】，结果记在 <see cref="_unfinishedTask"/> 里。
    /// 「根目录还在不在」的判断在这里做 —— Core 的策略类是纯逻辑，
    /// 由界面负责告诉它磁盘的真实情况。
    /// </summary>
    public JobResumeDecision CheckForUnfinishedTask()
    {
        var checkpoint = _services.Checkpoints.TryRead();

        var decision = JobResumePolicy.Evaluate(checkpoint, Directory.Exists);

        _unfinishedTask = decision.ShouldPrompt ? decision.Checkpoint : null;

        return decision;
    }

    /// <summary>
    /// 用户在恢复对话框上点了「继续任务」：把起点准备好，并【真的把任务重新跑起来】。
    /// 返回给用户看的错误信息（成功为 null）。
    ///
    /// ============================================================
    /// 【为什么这里要自己启动任务，而不是只记一个起点】
    /// ============================================================
    /// 用户按的是「继续任务」，不是「记住我想要继续」。
    /// 如果只把起点记下来、等他自己再去点一次「开始扫描」，
    /// 那这个按钮的语义就变成了「取消」，跟他看到的话对不上。
    ///
    /// ⚠️ 但【绝不能】按 processedFiles 去跳过前 N 个文件 —— 那正是需求第六条
    /// 点名的坑。真正的「不重复处理」由扫描本来就有的大小 + 修改时间增量保证：
    /// 把整棵树原样再走一遍，处理过且没变化的文件会被自动跳过。
    /// </summary>
    public async Task<string?> ResumeUnfinishedTaskAsync()
    {
        if (_unfinishedTask is not { } checkpoint)
        {
            return null;
        }

        var library = Libraries.FirstOrDefault(candidate => candidate.Id == checkpoint.LibraryId);

        if (library is null)
        {
            // 快照指向的音频库已经从列表里消失了。
            // 这时【必须】停下来：继续走下去的话，SelectedLibrary 会是列表里的
            // 第一个库，于是「继续上次那个任务」会变成「把另一个库从头扫一遍」——
            // 用户以为自己续上了，实际上跑的是完全不相干的事。
            return $"上次那个音频库已经不在列表里了（Id = {checkpoint.LibraryId}），无法继续。\n" +
                   "它可能已经被移除。请重新添加音频库，再手动开始一次扫描。";
        }

        SelectedLibrary = library;

        if (string.Equals(checkpoint.TaskType, JobKind.Hash, StringComparison.Ordinal))
        {
            // Hash 任务没有「续跑位置」这个概念 —— 它本来就只挑还没算过 Hash 的文件，
            // 所以重新跑一次就等于接着上次继续。
            return await StartHashAsync();
        }

        _pendingResume = JobResumePoint.From(checkpoint);

        return await StartScanAsync();
    }

    /// <summary>
    /// 放弃上次那个没做完的任务：删掉快照，并清掉待用的续跑起点。
    ///
    /// 用户在恢复对话框上点「重新开始」或「取消」时调用。
    /// 【绝不】碰数据库里的任何记录 —— 放弃的只是「上次停在哪」这条线索，
    /// 已经扫描出来的结果一条都不会丢。
    /// </summary>
    public void DiscardUnfinishedTask()
    {
        _pendingResume = null;
        _unfinishedTask = null;
        _services.Checkpoints.TryDelete();
    }

    /// <summary>当前待用的续跑起点（没有则为 null）。测试用它验证「继续」确实被记下了。</summary>
    public JobResumePoint? PendingResume => _pendingResume;

    // ---------------- 文件列表 ----------------

    public ObservableCollection<FileRow> FileRows
    {
        get => _fileRows;
        private set => SetProperty(ref _fileRows, value);
    }

    public string FilePageText
    {
        get => _filePageText;
        private set => SetProperty(ref _filePageText, value);
    }

    public string FileFilterText
    {
        get => _fileFilterText;
        set => SetProperty(ref _fileFilterText, value);
    }

    public string FileStatusFilter
    {
        get => _fileStatusFilter;
        set => SetProperty(ref _fileStatusFilter, value);
    }

    public int FilePageSize
    {
        get => _filePageSize;
        set => SetProperty(ref _filePageSize, value);
    }

    public bool FileListLoading
    {
        get => _fileListLoading;
        private set => SetProperty(ref _fileListLoading, value);
    }

    /// <summary>
    /// 文件列表面板打开时用的标题（带上下文）。
    ///
    /// 需求 §25.5：面板的标题必须能说明「它是为什么打开的」。
    /// 一个永远写「文件列表」的标题等于没说 —— 用户看到一屏文件，
    /// 却不知道这些是哪个库的。
    ///
    /// 所以标题里带上【当前音频库的名字】和【这一页加载完之后的条数】。
    /// 精确到实时的条数由面板内部的「第 N / M 页 · 共 X 条」负责 ——
    /// 那个是活的，标题不跟它抢。
    /// </summary>
    public string FileListPanelContextTitle =>
        ShellViewModel.BuildFileListTitle(
            SelectedLibrary?.Name ?? "全部音频库",
            _fileTotalCount);

    // ---------------- 单文件移动（V1.6 Step 3） ----------------
    //
    // 这一块和「执行清理」「恢复文件」两块完全对称，只有三步：
    //   1. 记住用户在文件列表里选中了哪一行；
    //   2. 把「选中一行 + 选一个目标目录」转成 Core 的一份【只读计划】；
    //   3. 用户确认之后交给 Core 的工作流执行，再把结果如实翻给界面。
    //
    // ⚠️ 本类【不知道】怎么搬文件，也【不判断】能不能搬 ——
    //    那 12 条校验全在 Core 的 FileMoveService 里。这里只是把
    //    「用户点了哪一行、选了哪个目录」翻译成一次 Core 调用。

    /// <summary>文件列表里当前选中的那一行（没选中是 null）。</summary>
    public FileRow? SelectedFileRow
    {
        get => _selectedFileRow;
        set
        {
            if (SetProperty(ref _selectedFileRow, value))
            {
                OnPropertyChanged(nameof(CanMoveSelectedFile));
            }
        }
    }

    /// <summary>一次移动正在进行中。</summary>
    public bool IsMovingFile
    {
        get => _isMovingFile;
        private set
        {
            if (_isMovingFile == value)
            {
                return;
            }

            // ⚠️⚠️ 顺序是有意的：【先把派生状态推出去，再广播 IsMovingFile】。
            //
            //    R2：移动期间，「清理空文件夹」「合并音效包」这两块住在别的视图模型里，
            //    它们自己不知道「移动」这件事，由这里推一把让它们的按钮跟着灰掉。
            //
            //    如果按 SetProperty 的写法（先赋值 + 通知，再推派生状态），那么
            //    「IsMovingFile 变成 true」这条通知发出去的那一刻，
            //    Stage9.IsFileMoveInProgress 还是 false —— 任何订阅这条通知的代码
            //    （命令重新求值、状态栏、以后可能加的联动）都会看到一个
            //    「移动已经开始了、可清理按钮还亮着」的中间态。
            //    一次同步方法里的中间态界面虽然来不及重绘，但它是【可以观测到的】，
            //    所以这里不给自己留这个缝。
            //
            // ⚠️ 这只是【第二层保护】—— 真正能不能开始由 Core 的闸门决定。
            Stage9.IsFileMoveInProgress = value;

            _isMovingFile = value;
            OnPropertyChanged(nameof(IsMovingFile));
            RaiseCommandStates();
        }
    }

    /// <summary>移动那一块最近一次的结果文字（空字符串 = 还没有结果）。</summary>
    public string MoveStatusText
    {
        get => _moveStatusText;
        private set => SetProperty(ref _moveStatusText, value);
    }

    /// <summary>
    /// 现在能不能对选中的那一行发起移动。
    ///
    /// 五个条件，缺一不可：
    ///   · 文件列表里选中了一行；
    ///   · 有当前音频库（源记录必须属于它）；
    ///   · 没有扫描 / Hash / 补读在跑；
    ///   · 没有另一次移动在跑。
    ///
    /// ⚠️ 这只是【界面上的】可用性，是为了让用户少走一步。
    ///    它【不构成任何安全保证】—— 真正「能不能搬」由 Core 的 12 条校验决定，
    ///    而且那 12 条会在真正动手之前【全部重跑一遍】（计划只是一份快照）。
    /// </summary>
    public bool CanMoveSelectedFile =>
        !_isMovingFile
        && _selectedFileRow is not null
        && SelectedLibrary is not null
        && !IsScanning
        && !IsHashing
        && !IsBackfillingMetadata;

    /// <summary>
    /// 为「把选中的那一行搬到 <paramref name="targetDirectory"/>」算一份【只读】计划。
    ///
    /// 返回 null 表示界面还没准备好（没选行 / 没选库）。
    ///
    /// ⚠️ 计划不碰磁盘、不写数据库，所以可以放心地在确认弹窗【之前】调用 ——
    ///    用户看到的「能不能搬、不能搬是为什么」就是从这里来的。
    ///    目标文件名沿用源文件名：本步骤只做「搬家」，不做重命名。
    /// </summary>
    public FileMovePlan? BuildMovePlanForSelectedFile(string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        if (SelectedLibrary is not { } library || _selectedFileRow is not { } row)
        {
            return null;
        }

        var targetPath = Path.Combine(targetDirectory, Path.GetFileName(row.FullPath));

        return _services.Workflow.BuildPlan(new FileMoveRequest(row.FullPath, targetPath, library.Id));
    }

    /// <summary>
    /// 执行一份【用户已经确认过】的移动计划，并在结束之后刷新界面。
    ///
    /// ⚠️ 它不重新算计划：用户确认的那一份就是真正执行的那一份。
    ///    但计划只是快照 —— Core 在动手之前会把 12 条校验全部重跑一遍，
    ///    从用户看到计划到点下确认之间磁盘可能已经变了。
    ///
    /// 返回 null 表示连 Core 都抛了异常（Core 承诺不抛，这是最后一道保险）。
    /// </summary>
    public async Task<FileMoveWorkflowResult?> RunMoveAsync(FileMovePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        IsMovingFile = true;

        try
        {
            var result = await _services.Workflow.ExecuteAsync(plan);
            MoveStatusText = result.Message;
            return result;
        }
        catch (Exception exception)
        {
            // 界面绝不允许因为一次移动而崩掉。Core 说它不抛，但真抛了也必须
            // 变成一个能看的提示，而不是一个未处理异常。
            MoveStatusText = $"移动失败：{exception.Message}";
            return null;
        }
        finally
        {
            IsMovingFile = false;

            // 无论成败都要刷新：一次「搬成功了但数据库没同步上」的移动
            // 恰恰是最需要让用户立刻在界面上看到不一致的那种。
            await RefreshAfterMoveAsync();
        }
    }

    /// <summary>
    /// 移动结束之后，把界面上所有依赖数据库的东西重新查一遍。
    ///
    /// 一次移动会同时动到四样东西，一样都不能少：
    ///   · 音频库摘要（多了一条 MISSING、多了一条 ACTIVE）；
    ///   · 文件列表（旧路径那一行没了、新路径那一行出现）；
    ///   · 精确重复组（搬走的那一份可能不再和谁重复了）；
    ///   · 音效包重复关系（包里的文件变了，跨包重复关系跟着变）。
    ///
    /// ⚠️ 这里【不】重新扫描整个库。移动之后需要复核的那两个目录，
    ///    已经在 Core 的工作流里扫过了（见 <see cref="FileMoveWorkflow"/>）；
    ///    界面这一层只负责「重新查一遍数据库，把新结论显示出来」。
    ///
    /// ⚠️ 音效包关系是【从精确重复结果聚合出来的缓存】，所以：
    ///    · 必须在 <c>Duplicates</c> 刷新【之后】重算，否则会显示一份对不上的关系；
    ///    · 只在用户【真的算过】这一页时才重算 —— 真实库上那是一次几秒的全表聚合，
    ///      用户根本没打开过这一页的时候替他跑一遍纯属浪费。
    /// </summary>
    public async Task RefreshAfterMoveAsync()
    {
        await RefreshLibrarySummaryAsync();
        await LoadPageAsync(1);
        await Duplicates.RefreshAsync();

        if (Stage9.Packages.HasAnalyzed)
        {
            await Stage9.Packages.AnalyzeAsync();
        }
    }

    // ---------------- 按钮可用状态 ----------------

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool IsHashing
    {
        get => _isHashing;
        private set
        {
            if (SetProperty(ref _isHashing, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool CanAddLibrary => !IsScanning && !IsHashing;

    public bool CanStartScan => !IsScanning && !IsHashing && !IsMovingFile && SelectedLibrary is not null;

    public bool CanPauseScan => _scanSession is { Status: JobStatus.Preparing or JobStatus.Running };

    public bool CanResumeScan => _scanSession is { Status: JobStatus.Paused };

    public bool CanCancelScan => _scanSession is { Status: JobStatus.Preparing or JobStatus.Running or JobStatus.Paused };

    public bool CanStartHash => !IsScanning && !IsHashing && !IsMovingFile && SelectedLibrary is not null;

    /// <summary>
    /// 「取消」能不能点。
    ///
    /// ⚠️ 这个按钮是 V1.5 验收走查时补上的。
    ///    在此之前，Hash 一旦开跑就【没有任何办法停下来】——
    ///    <see cref="_hashSession"/> 的 Cancel() 只在关窗口的 Dispose 里被调用过。
    ///    扫描有「取消」、补读有「取消补读」，只有 Hash 没有；
    ///    而一个音效库可能有十几万个文件没算过 Hash，读下来是几十 GB 的磁盘。
    ///    会话本来就支持取消，缺的只是一个入口。
    ///
    /// ⚠️⚠️ 判据是 <see cref="IsHashing"/>，【不是】会话的 <c>Status</c>。
    ///    第一版写成 `_hashSession is { Status: Running or … }`，结果是灰的 ——
    ///    因为 <see cref="RaiseCommandStates"/> 只在 `_hashSession = session`
    ///    那一瞬间被调用过一次，而【那一刻会话还没开始跑】（Status 还是 Idle），
    ///    之后进度回调再也不会重新求值这个属性，按钮就永远亮不起来。
    ///    IsHashing 的 setter 会调 RaiseCommandStates()，
    ///    所以用它当判据，起止两个时刻都会自动刷新。
    /// </summary>
    public bool CanCancelHash => IsHashing && _hashSession is not null;

    /// <summary>
    /// 「执行清理」能不能点。
    ///
    /// 两个条件缺一不可：
    ///   1. 用户在「精确重复」里至少标记了一组保留 —— 一组都没选就点清理，
    ///      等于让程序自己决定删什么，绝对不允许；
    ///   2. 当前没有扫描 / Hash / 移动任务在跑。
    ///      扫描、Hash、清理、移动都要用数据库的写事务批次，而 DatabaseService 的批次
    ///      【不支持嵌套】，两个一起跑会直接抛异常；R1 之后它们还会抢同一把操作闸门。
    /// </summary>
    public bool CanRunCleanup => Duplicates.CanCleanup && !IsScanning && !IsHashing && !IsMovingFile;

    /// <summary>清理进行中时「取消清理」能不能点。</summary>
    public bool CanCancelCleanup => Duplicates.CanCancelCleanup;

    // ================================================================
    // 音频库
    // ================================================================

    /// <summary>重新从数据库加载音频库列表。</summary>
    public void ReloadLibraries()
    {
        var selectedId = SelectedLibrary?.Id;

        Libraries.Clear();
        foreach (var library in _services.Libraries.GetLibraries())
        {
            Libraries.Add(library);
        }

        SelectedLibrary = Libraries.FirstOrDefault(l => l.Id == selectedId) ?? Libraries.FirstOrDefault();
        _ = RefreshLibrarySummaryAsync();
    }

    /// <summary>
    /// 添加音频库。
    /// 成功返回 null；失败返回给用户看的错误信息（由界面决定怎么展示）。
    /// </summary>
    public Task<string?> AddLibraryAsync(string folderPath)
    {
        try
        {
            var library = _services.Libraries.AddLibrary(Path.GetFileName(folderPath), folderPath);

            ReloadLibraries();
            SelectedLibrary = Libraries.FirstOrDefault(l => l.Id == library.Id) ?? SelectedLibrary;

            return Task.FromResult<string?>(null);
        }
        catch (LibraryConflictException exception)
        {
            return Task.FromResult<string?>(exception.Message);
        }
        catch (Exception exception)
        {
            return Task.FromResult<string?>(exception.Message);
        }
    }

    /// <summary>切换音频库：刷新摘要并把文件列表翻回第一页。</summary>
    public async Task SelectLibraryAsync()
    {
        await RefreshLibrarySummaryAsync();
        await LoadPageAsync(1);
    }

    /// <summary>刷新当前音频库的统计摘要（数量、大小等，全部由 SQLite 聚合算出）。</summary>
    public async Task RefreshLibrarySummaryAsync()
    {
        if (SelectedLibrary is not { } library)
        {
            LibrarySummaryText = "—";
            FileRows = [];
            FilePageText = "第 0 / 0 页";
            return;
        }

        try
        {
            var summary = await _services.Files.GetSummaryAsync(library.Id);

            LibrarySummaryText =
                $"共 {summary.TotalCount:N0} 条 · 在用 {summary.ActiveCount:N0} · " +
                $"丢失 {summary.MissingCount:N0} · 读不了 {summary.UnreadableCount:N0} · " +
                $"已算 Hash {summary.HashedCount:N0} · 合计 {FormatSize(summary.TotalSize)}";
        }
        catch (Exception exception)
        {
            LibrarySummaryText = $"读取摘要失败：{exception.Message}";
        }
    }

    // ================================================================
    // 扫描
    // ================================================================

    /// <summary>开始扫描当前选中的音频库。返回 null 表示启动成功。</summary>
    public Task<string?> StartScanAsync()
    {
        // R2：移动期间不许开始扫描（Core 的闸门也会拒绝，这里是第二层保护）。
        if (IsScanning || IsHashing || IsMovingFile)
        {
            return Task.FromResult<string?>(null);
        }

        if (SelectedLibrary is not { } library)
        {
            return Task.FromResult<string?>("请先在列表里选择一个音频库。");
        }

        ResetScanDisplay();
        ClearTaskNotice();

        // 续跑起点只对【这一次】扫描有效，取走就清掉。
        // 否则用户点一次「继续」之后，往后每一次普通扫描都会莫名其妙地
        // 把进度条画成从中途开始。
        var resumeFrom = _pendingResume;
        _pendingResume = null;

        var session = _services.Scanner.StartScan(
            new ScanRequest
            {
                LibraryId = library.Id,
                ResumeFrom = resumeFrom,
            },
            _scanProgress);

        _scanSession = session;
        IsScanning = true;
        RaiseCommandStates();

        // 不 await：让界面立刻回到可交互状态。扫描完成后由 ContinueAfterScanAsync 收尾。
        _ = ContinueAfterScanAsync(session);

        return Task.FromResult<string?>(null);
    }

    private async Task ContinueAfterScanAsync(IScanSession session)
    {
        TaskFinishedNotice? finishedNotice = null;

        try
        {
            var result = await session.Completion;
            RenderScanResult(result);

            if (result.Status == JobStatus.Completed)
            {
                TrayText = TrayTooltip.Build(TrayTooltip.Completed);

                // ⚠️ 只有【完全确认】才说「扫描完成」。
                //    有目录 / 文件没读到的时候，数据库状态是不完整的，
                //    这时候说「完成」等于替用户下了一个我们并不掌握的结论。
                if (result.IsFullyConfirmed)
                {
                    SetTaskNotice("扫描完成");

                    // 阶段 6：一次【完整确认】的扫描结束，正是「上次确认过的状态」
                    // 最有权威的来源 ⇒ 在这里拍一份快照，供下次启动做变动检测。
                    // ⚠️ 它内部吞掉一切异常：存不下快照不该影响「扫描完成」这个结论。
                    await SaveLibraryStateAsync(LibraryStateCapture.ReasonScanCompleted);

                    // 通知正文按需求的样子写：一共处理了多少、新增多少、跳过多少、失败多少。
                    finishedNotice = new TaskFinishedNotice(
                        "音效库扫描完成",
                        $"共处理 {result.ScannedCount:N0} 个文件\n" +
                        $"新增 {result.AddedCount:N0}\n" +
                        $"跳过 {result.SkippedCount:N0}\n" +
                        $"失败 {result.ErrorCount:N0}");
                }
                else
                {
                    SetTaskNotice("⚠ 扫描未能完整确认");

                    finishedNotice = new TaskFinishedNotice(
                        "音效库扫描未能完整确认",
                        $"共处理 {result.ScannedCount:N0} 个文件\n" +
                        $"有 {result.ErrorCount:N0} 处没能读取\n" +
                        "未执行缺失文件标记");
                }
            }
            else
            {
                TrayText = TrayTooltip.Build(TrayTooltip.Ready);

                if (result.Status == JobStatus.Failed)
                {
                    SetTaskNotice("⚠ 扫描未完成");
                }
            }
        }
        catch (Exception exception)
        {
            ScanResultText = $"扫描失败：{exception.Message}";
            TrayText = TrayTooltip.Build(TrayTooltip.Ready);
        }
        finally
        {
            session.Dispose();

            if (ReferenceEquals(_scanSession, session))
            {
                _scanSession = null;
            }

            IsScanning = false;
            RaiseCommandStates();

            await RefreshLibrarySummaryAsync();
            await LoadPageAsync(1);

            // 扫描可能改变了文件状态（新增 / 丢失 / 内容变化），重复信息必须跟着刷新
            await Duplicates.RefreshAsync();
        }

        // 通知放在 finally 之后：【先】把界面和数据库都收拾干净，
        // 【再】弹气泡。否则用户点通知回到窗口时，看到的可能还是旧数据。
        if (finishedNotice is not null)
        {
            TaskFinished?.Invoke(this, finishedNotice);
        }
    }

    public void PauseScan()
    {
        _scanSession?.Pause();
        RaiseCommandStates();
    }

    public void ResumeScan()
    {
        _scanSession?.Resume();
        RaiseCommandStates();
    }

    public void CancelScan()
    {
        _scanSession?.Cancel();
        ScanStatusText = "正在取消…";
        RaiseCommandStates();
    }

    /// <summary>
    /// 取消正在跑的 Hash。
    ///
    /// 和 <see cref="CancelScan"/> 一样：只发取消信号，【不】在这里改任何数据。
    /// 已经算完并提交的那些 Hash 留在库里 —— 它们是有效结果，取消不该把它们丢掉，
    /// 下次再跑会从没算过的那些继续。
    /// </summary>
    public void CancelHash()
    {
        _hashSession?.Cancel();
        HashStatusText = "正在取消…";
        RaiseCommandStates();
    }

    private void OnScanProgress(ScanProgress progress)
    {
        ScanStatusText = DescribeStatus(progress.Status);

        if (!string.IsNullOrEmpty(progress.CurrentFile))
        {
            CurrentFileText = progress.CurrentFile;
        }

        // 用 EffectiveScannedCount（上次 + 本次）而不是 ScannedCount：
        // 续跑时后者从 0 开始涨，用户会以为刚才那几万个白扫了。
        ScannedCountText = progress.TotalCount is long total
            ? $"{progress.EffectiveScannedCount:N0} / {total:N0}"
            : $"{progress.EffectiveScannedCount:N0}（正在统计总数…）";

        ErrorCountText = progress.ErrorCount.ToString("N0");

        if (progress.ProgressPercent is double percent)
        {
            ScanProgressIndeterminate = false;
            ScanProgressValue = percent;
        }
        else
        {
            ScanProgressIndeterminate = true;
        }

        UpdateTrayTextForScan(progress);
    }

    /// <summary>
    /// 把扫描进度翻译成托盘上那一行字。
    ///
    /// 需求要求的样子是：
    ///     WEN Sound Cleaner
    ///     正在扫描：12,583 / 86,421
    /// 没有任务时显示「就绪」。
    /// </summary>
    private void UpdateTrayTextForScan(ScanProgress progress)
    {
        if (progress.Status is JobStatus.Cancelled or JobStatus.Failed)
        {
            TrayText = TrayTooltip.Build(TrayTooltip.Ready);
            return;
        }

        if (progress.Status == JobStatus.Completed)
        {
            TrayText = TrayTooltip.Build(TrayTooltip.Completed);
            return;
        }

        var action = progress.Status == JobStatus.Paused ? "已暂停" : "正在扫描";

        TrayText = TrayTooltip.Build(
            TrayTooltip.ProgressLine(action, progress.EffectiveScannedCount, progress.TotalCount));
    }

    private void ResetScanDisplay()
    {
        ScanProgressIndeterminate = true;
        ScanProgressValue = 0;
        CurrentFileText = "—";
        ScannedCountText = "0";
        ErrorCountText = "0";
        ScanStatusText = "正在准备…";
        ScanResultText = string.Empty;
        TrayText = TrayTooltip.Build("正在准备扫描…");
    }

    private void RenderScanResult(ScanResult result)
    {
        if (result.Status == JobStatus.Completed)
        {
            ScanProgressIndeterminate = false;

            // ⚠️ 这里【清空】进度条，而不是留在 100%。
            //    留在 100% 的话，任务结束后它就一直是一根满格的长条，
            //    和「空闲」两个字摆在一起 —— 用户看到的是「它是不是还在跑」。
            //    需求 §十四：任务结束 = 自动收起 / 清空 / 隐藏，界面回到安静状态。
            //    「跑完了」这件事由状态文字和那几秒的完成提示负责，不靠进度条。
            ScanProgressValue = 0;
        }

        ScanStatusText = DescribeStatus(result.Status);

        // ⚠️ 判据是 IsFullyConfirmed，【不是】Status == Completed。
        //    「跑完了」和「结果可以信」是两件事：只要有一处目录 / 文件没能读取，
        //    这次的数据库状态就是不完整的 —— 那时候说「扫描完成」，
        //    用户就会以为数据库已经可以信了，而其实并没有。
        var summary = result.Status switch
        {
            JobStatus.Cancelled => "扫描已取消。",
            JobStatus.Failed => "扫描失败。",
            _ => result.IsFullyConfirmed ? "扫描完成。" : "扫描未能完整确认。",
        };

        // 局部扫描要说清楚范围：否则用户看到「新增 0」会以为整个库都没变，
        // 而实际上这次只看了其中一个目录。
        var scope = result.IsLocalScan
            ? $"（局部扫描，只检查了 {result.ScanRoots.Count:N0} 个目录）"
            : string.Empty;

        // 没有执行缺失标记时必须说出来 —— 否则用户会以为
        // 「丢失」那一列反映的是当下磁盘的真实情况。
        var missingNote = result.Status == JobStatus.Completed && !result.MissingCheckPerformed
            ? " " + (result.MissingCheckSkippedReason ?? "未执行缺失文件标记。")
            : string.Empty;

        var truncated = result.ErrorsTruncated ? "（错误明细已截断）" : string.Empty;

        ScanResultText =
            $"{summary}{scope}共发现 {result.TotalFiles:N0} 个音频文件，" +
            $"新增 {result.AddedCount:N0}，更新 {result.UpdatedCount:N0}，" +
            $"跳过（未变化）{result.SkippedCount:N0}，恢复 {result.RestoredCount:N0}，" +
            $"标记为丢失 {result.MissingCount:N0}，错误 {result.ErrorCount:N0}{truncated}。" +
            $"耗时 {result.Elapsed.TotalSeconds:F1} 秒。{missingNote}";
    }

    // ================================================================
    // Hash
    // ================================================================

    /// <summary>对当前选中的音频库计算尚未计算的 Hash。</summary>
    public Task<string?> StartHashAsync()
    {
        // R2：移动期间不许开始算 Hash（Core 的闸门也会拒绝，这里是第二层保护）。
        if (IsScanning || IsHashing || IsMovingFile)
        {
            return Task.FromResult<string?>(null);
        }

        if (SelectedLibrary is not { } library)
        {
            return Task.FromResult<string?>("请先在列表里选择一个音频库。");
        }

        HashProgressIndeterminate = true;
        HashProgressValue = 0;
        HashStatusText = "正在准备…";
        HashedCountText = "0";
        HashResultText = string.Empty;
        ClearTaskNotice();

        var session = _services.Hasher.StartHash(
            new HashRequest { LibraryId = library.Id },
            _hashProgress);

        _hashSession = session;
        IsHashing = true;
        RaiseCommandStates();

        _ = ContinueAfterHashAsync(session);

        return Task.FromResult<string?>(null);
    }

    private async Task ContinueAfterHashAsync(IHashSession session)
    {
        TaskFinishedNotice? finishedNotice = null;

        try
        {
            var result = await session.Completion;

            if (result.Status == JobStatus.Completed)
            {
                HashProgressIndeterminate = false;

                // 同上：结束时清空，不留 100%（需求 §十四）。
                HashProgressValue = 0;
                TrayText = TrayTooltip.Build(TrayTooltip.Completed);
                SetTaskNotice("Hash 计算完成");

                finishedNotice = new TaskFinishedNotice(
                    "Hash 计算完成",
                    $"共处理 {result.TotalCount:N0} 个文件\n" +
                    $"成功 {result.HashedCount:N0}\n" +
                    $"失败 {result.ErrorCount:N0}");
            }
            else
            {
                TrayText = TrayTooltip.Build(TrayTooltip.Ready);

                if (result.Status == JobStatus.Failed)
                {
                    SetTaskNotice("⚠ Hash 未完成");
                }
            }

            HashStatusText = DescribeStatus(result.Status);

            var summary = result.Status switch
            {
                JobStatus.Cancelled => "Hash 计算已取消。",
                JobStatus.Failed => "Hash 计算失败。",
                _ => "Hash 计算完成。",
            };

            var truncated = result.ErrorsTruncated ? "（错误明细已截断）" : string.Empty;

            HashResultText =
                $"{summary}待处理 {result.TotalCount:N0} 个，成功 {result.HashedCount:N0} 个，" +
                $"读取 {FormatSize(result.ProcessedBytes)}，错误 {result.ErrorCount:N0}{truncated}。" +
                $"耗时 {result.Elapsed.TotalSeconds:F1} 秒。";
        }
        catch (Exception exception)
        {
            HashResultText = $"Hash 计算失败：{exception.Message}";
            TrayText = TrayTooltip.Build(TrayTooltip.Ready);
        }
        finally
        {
            session.Dispose();

            if (ReferenceEquals(_hashSession, session))
            {
                _hashSession = null;
            }

            IsHashing = false;
            RaiseCommandStates();

            await RefreshLibrarySummaryAsync();

            // 刚算完 Hash，重复组正是这一刻才「成立」的，必须刷新
            await Duplicates.RefreshAsync();
        }

        // 同扫描：收拾干净之后再弹通知。
        if (finishedNotice is not null)
        {
            TaskFinished?.Invoke(this, finishedNotice);
        }
    }

    private void OnHashProgress(HashProgress progress)
    {
        HashStatusText = DescribeStatus(progress.Status);

        HashedCountText = $"{progress.HashedCount:N0} / {progress.TotalCount:N0}";

        if (progress.ProgressPercent is double percent)
        {
            HashProgressIndeterminate = false;
            HashProgressValue = percent;
        }
        else
        {
            HashProgressIndeterminate = true;
        }

        TrayText = progress.Status switch
        {
            JobStatus.Cancelled or JobStatus.Failed => TrayTooltip.Build(TrayTooltip.Ready),
            JobStatus.Completed => TrayTooltip.Build(TrayTooltip.Completed),
            JobStatus.Paused => TrayTooltip.Build(
                TrayTooltip.ProgressLine("已暂停", progress.HashedCount, progress.TotalCount)),
            _ => TrayTooltip.Build(
                TrayTooltip.ProgressLine("正在计算 Hash", progress.HashedCount, progress.TotalCount)),
        };
    }

    // ================================================================
    // 音频信息补读（Stage 9.1）
    //
    // ============================================================
    // 【为什么它必须是一个「由用户亲手点」的按钮】
    // ============================================================
    // 真实库有 53.7 万个文件，实测要跑【1 小时（按目录顺序）到 5 小时（全随机）】。
    // 这种事绝不能偷偷在后台自己开始：
    //   · 用户会突然发现磁盘一直在响，却不知道是谁在动；
    //   · 它会和用户正在做的别的事抢磁盘。
    //
    // 所以这里只提供入口和进度，跑不跑、什么时候跑，由用户决定。
    //
    // 【它和扫描 / Hash 的关系】
    //   扫描     → 有哪些文件（写 FullPath / FileSize / ModifiedTime）
    //   算 Hash  → 内容是否重复（写 FileHash，读【整个文件】）
    //   补读     → 技术属性（写六个 metadata 列，只读【文件头】）
    // 三者互不依赖，也不互相覆盖。补读【绝不重算 Hash】。
    //
    // 【续跑不需要任何额外机制】
    //   「还没读过」这件事本身就写在数据库里（Format IS NULL），
    //   所以中途取消、或者关掉软件明天再跑，都直接从剩下的开始。
    // ================================================================

    /// <summary>正在补读音频信息。</summary>
    public bool IsBackfillingMetadata
    {
        get => _isBackfillingMetadata;
        private set
        {
            if (SetProperty(ref _isBackfillingMetadata, value))
            {
                RaiseCommandStates();
            }
        }
    }

    /// <summary>可以开始补读。</summary>
    public bool CanStartMetadataBackfill =>
        !IsScanning && !IsHashing && !IsBackfillingMetadata && !IsMovingFile && SelectedLibrary is not null;

    /// <summary>可以取消正在跑的补读。</summary>
    public bool CanCancelMetadataBackfill => IsBackfillingMetadata;

    /// <summary>
    /// 开始补读当前音频库的音频信息。
    ///
    /// 只处理 <c>Status = ACTIVE 且 Format IS NULL</c> 的文件 ——
    /// 已经读过的不会被重复读，所以再点一次不会重头再来。
    /// </summary>
    public Task<string?> StartMetadataBackfillAsync()
    {
        // R2：移动期间不许开始补读（Core 的闸门也会拒绝，这里是第二层保护）。
        if (IsScanning || IsHashing || IsBackfillingMetadata || IsMovingFile)
        {
            return Task.FromResult<string?>(null);
        }

        if (SelectedLibrary is not { } library)
        {
            return Task.FromResult<string?>("请先在列表里选择一个音频库。");
        }

        BackfillProgressIndeterminate = true;
        BackfillProgressValue = 0;
        BackfillStatusText = "正在准备…";
        BackfillCountText = string.Empty;
        BackfillResultText = string.Empty;
        ClearTaskNotice();

        var session = _services.MetadataBackfill.Start(library.Id, _metadataProgress);

        _metadataSession = session;
        IsBackfillingMetadata = true;
        RaiseCommandStates();

        _ = ContinueAfterMetadataBackfillAsync(session);

        return Task.FromResult<string?>(null);
    }

    /// <summary>取消正在跑的补读。已经读到的那些【保留】。</summary>
    public void CancelMetadataBackfill()
    {
        try
        {
            _metadataSession?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 会话可能刚好在这一瞬间自己结束了，忽略
        }
    }

    private async Task ContinueAfterMetadataBackfillAsync(IMetadataBackfillSession session)
    {
        TaskFinishedNotice? finishedNotice = null;

        try
        {
            var result = await session.Completion;

            if (result.Status == JobStatus.Completed)
            {
                BackfillProgressIndeterminate = false;

                // 同上：结束时清空，不留 100%（需求 §十四）。
                BackfillProgressValue = 0;
                TrayText = TrayTooltip.Build(TrayTooltip.Completed);
                SetTaskNotice("音频信息补读完成");

                finishedNotice = new TaskFinishedNotice(
                    "音频信息补读完成",
                    $"共处理 {result.ProcessedCount:N0} 个文件\n" +
                    $"读到信息 {result.ReadCount:N0}\n" +
                    $"读不出内容 {result.UnknownCount:N0}");
            }
            else
            {
                TrayText = TrayTooltip.Build(TrayTooltip.Ready);

                if (result.Status == JobStatus.Failed)
                {
                    SetTaskNotice("⚠ 补读未完成");
                }
            }

            BackfillStatusText = DescribeStatus(result.Status);

            var summary = result.Status switch
            {
                JobStatus.Cancelled => "音频信息补读已取消。",
                JobStatus.Failed => "音频信息补读失败。",
                _ => "音频信息补读完成。",
            };

            // ⚠️ 「读不出内容」必须如实说出来，而不是把它算进「成功」。
            // 这些文件的 metadata 仍然是空的（下次还会被取出来重试），
            // 界面上的那些列会一直显示「—」。把它们藏起来会让用户以为补读没生效。
            var unknown = result.UnknownCount > 0
                ? $"其中 {result.UnknownCount:N0} 个读不出内容（不是音频、或者文件已经不在磁盘上），" +
                  "这些文件的属性会一直显示「—」。"
                : string.Empty;

            BackfillResultText =
                $"{summary}待处理 {result.TotalCount:N0} 个，读到信息 {result.ReadCount:N0} 个。" +
                unknown +
                $"耗时 {result.Elapsed.TotalSeconds:F1} 秒。";
        }
        catch (Exception exception)
        {
            BackfillResultText = $"音频信息补读失败：{exception.Message}";
            TrayText = TrayTooltip.Build(TrayTooltip.Ready);
        }
        finally
        {
            session.Dispose();

            if (ReferenceEquals(_metadataSession, session))
            {
                _metadataSession = null;
            }

            IsBackfillingMetadata = false;
            RaiseCommandStates();

            await RefreshLibrarySummaryAsync();
        }

        // 同扫描 / Hash：收拾干净之后再弹通知。
        if (finishedNotice is not null)
        {
            TaskFinished?.Invoke(this, finishedNotice);
        }
    }

    private void OnMetadataBackfillProgress(MetadataBackfillProgress progress)
    {
        BackfillStatusText = DescribeStatus(progress.Status);

        if (progress.TotalCount > 0)
        {
            BackfillProgressIndeterminate = false;
            BackfillProgressValue = progress.Fraction * 100;
            BackfillCountText = $"{progress.ProcessedCount:N0} / {progress.TotalCount:N0}";
        }
        else
        {
            BackfillProgressIndeterminate = true;
            BackfillCountText = string.Empty;
        }

        TrayText = progress.Status switch
        {
            JobStatus.Cancelled or JobStatus.Failed => TrayTooltip.Build(TrayTooltip.Ready),
            JobStatus.Completed => TrayTooltip.Build(TrayTooltip.Completed),
            JobStatus.Paused => TrayTooltip.Build(
                TrayTooltip.ProgressLine("已暂停补读", progress.ProcessedCount, progress.TotalCount)),
            _ => TrayTooltip.Build(
                TrayTooltip.ProgressLine("正在补读音频信息", progress.ProcessedCount, progress.TotalCount)),
        };
    }

    // ================================================================
    // 文件列表（分页）
    // ================================================================

    /// <summary>
    /// 加载第 <paramref name="page"/> 页文件。
    ///
    /// 这是界面读取文件数据的唯一方式：每次只取一页，
    /// 不会因为音频库里有 33 万条记录就把界面卡死。
    /// </summary>
    public async Task LoadPageAsync(int page)
    {
        if (SelectedLibrary is not { } library)
        {
            return;
        }

        FileListLoading = true;

        try
        {
            var query = new FileQuery
            {
                LibraryId = library.Id,
                Status = string.Equals(FileStatusFilter, AllStatusesLabel, StringComparison.Ordinal)
                    ? null
                    : FileStatusFilter,
                FilenameContains = string.IsNullOrWhiteSpace(FileFilterText) ? null : FileFilterText.Trim(),
                SortBy = FileSortField.Id,
                Page = Math.Max(page, 1),
                PageSize = FilePageSize,
            };

            var result = await _services.Files.GetFilesAsync(query);

            _filePage = result.Page;
            _fileTotalPages = result.TotalPages;
            _fileTotalCount = result.TotalCount;

            var rows = new List<FileRow>(result.Items.Count);
            foreach (var item in result.Items)
            {
                rows.Add(new FileRow(
                    item.Id,
                    item.Filename,
                    item.Extension,
                    FormatSize(item.FileSize),
                    item.ModifiedTime,
                    item.Status,
                    item.FullPath));
            }

            FileRows = new ObservableCollection<FileRow>(rows);
            FilePageText = $"第 {result.Page} / {Math.Max(result.TotalPages, 1)} 页 · 共 {result.TotalCount:N0} 条";

            // 整份列表换掉了 ⇒ 之前选中的那一行对象已经不在列表里了。
            // 不主动清掉的话，界面会拿着一个指向「上一页某一行」的引用，
            // 而「移动到…」按钮看上去还是可用的。
            SelectedFileRow = null;
        }
        catch (Exception exception)
        {
            FileRows = [];
            FilePageText = $"加载失败：{exception.Message}";
            SelectedFileRow = null;
        }
        finally
        {
            FileListLoading = false;
        }
    }

    /// <summary>跳转到指定页（会自动夹到合法范围）。</summary>
    public Task GoToPageAsync(int page)
    {
        var target = Math.Clamp(page, 1, Math.Max(_fileTotalPages, 1));
        return LoadPageAsync(target);
    }

    public Task GoToFirstPageAsync() => GoToPageAsync(1);

    public Task GoToPreviousPageAsync() => GoToPageAsync(_filePage - 1);

    public Task GoToNextPageAsync() => GoToPageAsync(_filePage + 1);

    public Task GoToLastPageAsync() => GoToPageAsync(_fileTotalPages);

    /// <summary>应用筛选条件并回到第一页。</summary>
    public Task ApplyFilterAsync() => LoadPageAsync(1);

    // ================================================================
    // 收尾
    // ================================================================

    /// <summary>窗口关闭时调用：取消正在进行的任务，避免后台线程还在跑。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Duplicates.PropertyChanged -= OnDuplicatesPropertyChanged;
        PlatformAuthorization.PropertyChanged -= OnPlatformAuthorizationPropertyChanged;
        Shell.PropertyChanged -= OnShellPropertyChanged;

        // 待授权清单的订阅也要摘掉：它的变化通知可能来自接单循环的后台线程，
        // 窗口已经关掉之后再去更新界面集合是没有意义的。
        PlatformAuthorization.Dispose();

        try
        {
            _scanSession?.Cancel();
            _hashSession?.Cancel();

            // 补读也要停：它只读文件头、不动文件，但也不能在窗口关掉之后
            // 还占着磁盘。已经读到的那些已经在数据库里了，取消不会丢。
            _metadataSession?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 会话可能已经自己释放了，忽略
        }
    }

    // ================================================================
    // 内部辅助
    // ================================================================

    private void RaiseCommandStates()
    {
        OnPropertyChanged(nameof(CanAddLibrary));
        OnPropertyChanged(nameof(CanStartScan));
        OnPropertyChanged(nameof(CanPauseScan));
        OnPropertyChanged(nameof(CanResumeScan));
        OnPropertyChanged(nameof(CanCancelScan));
        OnPropertyChanged(nameof(CanStartHash));
        OnPropertyChanged(nameof(CanCancelHash));
        OnPropertyChanged(nameof(CanStartMetadataBackfill));
        OnPropertyChanged(nameof(CanCancelMetadataBackfill));
        OnPropertyChanged(nameof(CanRunCleanup));
        OnPropertyChanged(nameof(CanCancelCleanup));
        OnPropertyChanged(nameof(CanMoveSelectedFile));
    }

    /// <summary>
    /// 状态栏 / 后台任务入口那些「由好几个属性拼出来」的属性，一次全部通知出去。
    ///
    /// 由 <see cref="OnPropertyChanged"/> 的覆写自动调用（见下面的依赖表），
    /// 所以业务代码里【不需要】记得手动补 —— 这正是把它做成覆写而不是
    /// 手写调用的原因：漏一处的表现是「界面上那个数字不刷新」，不报错、不崩。
    /// </summary>
    private void RaiseTaskSummaryStates()
    {
        OnPropertyChanged(nameof(HasActiveTask));
        OnPropertyChanged(nameof(RunningTaskCount));
        OnPropertyChanged(nameof(AwaitingTaskCount));
        OnPropertyChanged(nameof(TaskEntryText));
        OnPropertyChanged(nameof(StatusBarText));
        OnPropertyChanged(nameof(StatusBarDetailText));
        OnPropertyChanged(nameof(StatusBarProgressValue));
        OnPropertyChanged(nameof(StatusBarProgressIndeterminate));
        OnPropertyChanged(nameof(ShowStatusBarProgress));

        // ⚠️⚠️ 「暂停 / 继续 / 取消」这些按钮的可用性也必须在这里跟着刷。
        //
        //    它们是按【会话状态】判断的（Preparing / Running / Paused），
        //    而会话是 StartScan() / StartHash() 【立刻返回】的：
        //    那一刻它的状态还是 JobStatus.Idle，因为真正干活的后台线程还没起来。
        //    于是启动时算出来的是「不能取消」，而 RaiseCommandStates() 之后
        //    再也没有被调用过 —— 按钮就【永久灰着】，用户既停不了扫描也停不了 Hash。
        //
        //    这个 bug 是 V1.5 的验收走查抓出来的：在真实库上跑 Hash（172,122 个文件），
        //    点了「取消」没反应，导出一整棵自动化树才发现按钮是灰的。
        //    扫描其实有同样的毛病（暂停 / 继续 / 取消三个一起灰）。
        //
        //    进度回调本来就会走到这里，所以在这里补一次就够了 ——
        //    每 100 毫秒多通知五个属性，代价可以忽略。
        OnPropertyChanged(nameof(CanPauseScan));
        OnPropertyChanged(nameof(CanResumeScan));
        OnPropertyChanged(nameof(CanCancelScan));
        OnPropertyChanged(nameof(CanCancelHash));
        OnPropertyChanged(nameof(CanCancelMetadataBackfill));
    }

    /// <summary>
    /// 哪些属性变了会影响到「状态栏那一句 / 顶栏那个 ●」。
    ///
    /// 这张表是这一块的唯一定义处。加了一个新的进度属性却忘了加到这里，
    /// 症状是状态栏少刷新一次 —— 所以宁可把「可能会影响」的都列进来，
    /// 多通知几次的代价只是重算一个字符串。
    /// </summary>
    private static readonly HashSet<string> TaskSummaryDependencies =
    [
        nameof(IsScanning),
        nameof(IsHashing),
        nameof(IsBackfillingMetadata),
        nameof(ScanStatusText),
        nameof(ScannedCountText),
        nameof(CurrentFileText),
        nameof(ScanProgressValue),
        nameof(ScanProgressIndeterminate),
        nameof(HashStatusText),
        nameof(HashedCountText),
        nameof(HashProgressValue),
        nameof(HashProgressIndeterminate),
        nameof(BackfillStatusText),
        nameof(BackfillCountText),
        nameof(BackfillProgressValue),
        nameof(BackfillProgressIndeterminate),
    ];

    protected override void OnPropertyChanged(string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);

        if (propertyName is not null && TaskSummaryDependencies.Contains(propertyName))
        {
            RaiseTaskSummaryStates();
        }
    }

    /// <summary>
    /// 设一条「刚刚完成」的短提示。
    ///
    /// ⚠️ 它【不会】打开后台任务面板 —— 需求 §25.14 明确要求
    /// 「任务完成时不要自动打开面板（如果用户正在别处工作）」。
    /// 这里只改一句状态栏文字，用户想看细节自己去点那个 ●。
    /// </summary>
    private void SetTaskNotice(string text)
    {
        _taskNoticeText = text;

        OnPropertyChanged(nameof(TaskNoticeText));
        OnPropertyChanged(nameof(HasTaskNotice));
        RaiseTaskSummaryStates();

        // 界面上挂着一个几秒的定时器，到点调 ClearTaskNotice()。
        // 定时器放在界面层是因为它属于「显示多久」这种纯表现的事，
        // 而且放进视图模型之后测试就得等真实时间，会变得又慢又不稳。
        TaskNoticeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>完成提示出现了。界面订阅它去起那个几秒的定时器。</summary>
    public event EventHandler? TaskNoticeChanged;

    private void OnDuplicatesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DuplicateViewModel.CanCleanup))
        {
            OnPropertyChanged(nameof(CanRunCleanup));
            return;
        }

        if (e.PropertyName is nameof(DuplicateViewModel.CanCancelCleanup))
        {
            OnPropertyChanged(nameof(CanCancelCleanup));
        }
    }

    /// <summary>
    /// 待授权清单的条数变了 ⇒ 顶栏那个入口的徽标要跟着变。
    ///
    /// ⚠️ 只盯 <c>AwaitingCount</c> 一个属性：它是「还有几条在等」这件事的
    ///    唯一权威值，其余（ShowSection / StatusText…）界面自己绑着，
    ///    不需要从这里再转一手。
    /// </summary>
    private void OnPlatformAuthorizationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlatformAuthorizationViewModel.AwaitingCount))
        {
            OnPropertyChanged(nameof(AwaitingTaskCount));
            OnPropertyChanged(nameof(TaskEntryText));
        }
    }

    /// <summary>
    /// 外壳状态变化。
    ///
    /// 目前只关心一件事：**后台任务面板被打开了** —— 那一刻把待授权清单重读一遍。
    /// 理由见构造函数里的长注释（事件可能早于订阅发生）。
    /// </summary>
    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsTaskCenterOpen)
            && Shell.IsTaskCenterOpen)
        {
            PlatformAuthorization.Refresh();
        }
    }

    /// <summary>
    /// 清理完成之后，把界面上所有依赖数据库的东西重新查一遍。
    ///
    /// 需要刷新的六样东西，一样都不能少：
    ///   统计数字 / 重复组数量 / 重复文件数量 / 理论可释放空间 / 组列表 / 组详情。
    /// 全部重新查 Core，【不】依赖重启程序。
    /// </summary>
    public async Task RefreshAfterCleanupAsync()
    {
        // DuplicateViewModel.RunCleanupAsync 里已经刷过一次重复面板，
        // 这里负责音频库摘要和「文件列表」页。
        if (!string.IsNullOrWhiteSpace(Duplicates.CleanupStatusText))
        {
            RecordNotification($"[重复清理] {Duplicates.CleanupStatusText}");
        }
        await RefreshLibrarySummaryAsync();
        await LoadPageAsync(1);
    }

    /// <summary>
    /// 恢复完成之后，把界面上所有依赖数据库的东西重新查一遍。
    ///
    /// 恢复会把 Files 状态改回 ACTIVE，于是：
    ///   · 重复组可能【重新出现】（恢复回来的文件又和保留的那一份重复了）；
    ///   · 文件列表页的状态列会变；
    ///   · 音频库摘要里的状态计数会变。
    /// 这三样都必须重新查，绝不能靠界面自己推算。
    /// </summary>
    public async Task RefreshAfterRestoreAsync()
    {
        // RestoreViewModel.RunRestoreAsync 里已经刷过一次可撤销批次列表，
        // 这里负责重复面板、音频库摘要和「文件列表」页。
        if (!string.IsNullOrWhiteSpace(Restore.StatusText))
        {
            RecordNotification($"[撤销恢复] {Restore.StatusText}");
        }
        await Duplicates.RefreshAsync();
        await RefreshLibrarySummaryAsync();
        await LoadPageAsync(1);
    }

    private static string DescribeStatus(JobStatus status) => status switch
    {
        JobStatus.Idle => "空闲",
        JobStatus.Preparing => "正在统计文件数量…",
        JobStatus.Running => "正在处理…",
        JobStatus.Paused => "已暂停",
        JobStatus.Completed => "已完成",
        JobStatus.Cancelled => "已取消",
        JobStatus.Failed => "失败",
        _ => status.ToString(),
    };

    /// <summary>把字节数格式化成人类可读的大小。</summary>
    private static string FormatSize(long bytes) => SizeText.Format(bytes);
}
