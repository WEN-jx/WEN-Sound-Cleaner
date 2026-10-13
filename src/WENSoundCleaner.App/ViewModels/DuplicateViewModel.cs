using System.Collections.ObjectModel;
using System.ComponentModel;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 重复组列表里的一行。界面展示用的对象，字段都已经格式化好。
/// </summary>
/// <param name="FileHash">
/// 完整的 SHA-256。它既是「向 Core 查询这一组包含哪些文件」的凭据，
/// 也是「用户保留了哪一份」的组 Key —— 一个 Hash 就是一个组，天然稳定唯一。
/// </param>
/// <param name="ShortHash">截断后的 Hash，只用于显示（完整 64 位在列表里太占地方）。</param>
/// <param name="CopyCount">这一组有几份。</param>
/// <param name="CopyCountText">份数 + 单个文件大小，例如「3 份 · 1.95 MB」。</param>
/// <param name="TotalSizeText">这一组所有文件加起来占多少空间。</param>
/// <param name="WastedText">只留一份能省下的空间，例如「3.91 MB」。</param>
public sealed record DuplicateGroupRow(
    string FileHash,
    string ShortHash,
    long CopyCount,
    string CopyCountText,
    string TotalSizeText,
    string WastedText);

/// <summary>
/// 重复组里的一个文件。
///
/// 与 Stage 5 的只读 record 相比，本阶段多了两样东西：
///   1. <see cref="IsKept"/> —— 可双向绑定，界面上的「保留」单选框直接连它；
///   2. 音频元数据（Duration / SampleRate / BitDepth / Channels / Format），
///      供右侧的 File Details 面板显示。
///
/// 元数据【允许为 null】：Stage 4/5 还没有解析音频头，这几列在数据库里就是空的。
/// 界面会显示成「—」，绝不根据扩展名之类的东西去猜。
/// </summary>
public sealed class DuplicateFileRow : ObservableObject
{
    private bool _isKept;

    public DuplicateFileRow(FileModel file, bool isKept)
    {
        ArgumentNullException.ThrowIfNull(file);

        Id = file.Id;
        Filename = file.Filename;
        Extension = file.Extension;
        FileSize = file.FileSize;
        ModifiedTime = file.ModifiedTime;
        Status = file.Status;
        FullPath = file.FullPath;

        Duration = file.Duration;
        SampleRate = file.SampleRate;
        BitDepth = file.BitDepth;
        Channels = file.Channels;
        Format = file.Format;

        // 这里必须写全限定名：本类有一个同名的 SizeText 属性，
        // 不加限定的话编译器分不清「属性」和「那个格式化工具类」。
        SizeText = ViewModels.SizeText.Format(file.FileSize);
        ModifiedText = file.ModifiedTime.ToString("yyyy-MM-dd HH:mm:ss");

        _isKept = isKept;
    }

    public long Id { get; }

    public string Filename { get; }

    public string Extension { get; }

    public long FileSize { get; }

    public string SizeText { get; }

    public DateTime ModifiedTime { get; }

    public string ModifiedText { get; }

    public string Status { get; }

    public string FullPath { get; }

    // ---------------- 音频元数据（可能为 null） ----------------

    /// <summary>时长（秒）。为 null 表示还没解析出来。</summary>
    public double? Duration { get; }

    /// <summary>采样率（Hz）。为 null 表示还没解析出来。</summary>
    public int? SampleRate { get; }

    /// <summary>位深。为 null 表示还没解析出来。</summary>
    public int? BitDepth { get; }

    /// <summary>声道数。为 null 表示还没解析出来。</summary>
    public int? Channels { get; }

    /// <summary>容器格式。为 null 表示还没解析出来 —— 【不要】拿扩展名去顶替它。</summary>
    public string? Format { get; }

    /// <summary>
    /// 用户是否把这一份标记为「保留」。
    ///
    /// 界面上的单选框双向绑定它；<see cref="DuplicateViewModel"/> 会监听它的变化，
    /// 保证「同一个组最多只有一个保留」。
    ///
    /// 注意：这个标记【只活在内存里】，不改磁盘上的文件，也不改数据库。
    /// </summary>
    public bool IsKept
    {
        get => _isKept;
        set => SetProperty(ref _isKept, value);
    }
}

/// <summary>File Details 面板里的一行：左边标签，右边值。</summary>
public sealed record DetailRow(string Label, string Value);

/// <summary>
/// 「精确重复」面板的视图模型。
///
/// ============================================================
/// 【Stage 6 新增：用户可以做决定，但什么都还不会发生】
/// ============================================================
/// 本阶段用户能做的最后一件事，就是把某一组里的某一份标记为「保留」。
/// 这个标记：
///   · 只存在于内存（<see cref="KeepSelection"/>），关掉程序就没了；
///   · 【不】写数据库，【不】动磁盘上的任何文件；
///   · 其他文件只是「未被选中」，不是「待删除」——
///     真正的清理是 Stage 7 的事，而且必须由用户明确确认。
///
/// 程序依然【不会】根据路径长短、文件名、修改时间、大小之类的线索
/// 自动挑一份留下来。这个判断权完全属于用户。
///
/// ============================================================
/// 【33 万文件下的行为】
/// ============================================================
///   · 统计数字：一条 SQL 聚合，不加载任何记录；
///   · 重复组：分页，每页默认 50 组；
///   · 组内文件：只在用户点了某一组之后才查，并且有硬上限。
/// 所以无论音频库里有 1000 条还是 33 万条记录，界面上的对象数量都是常数级。
///
/// ============================================================
/// 【本类不含任何 WPF 引用】
/// ============================================================
/// 没有 Button / DataGrid / MessageBox / Clipboard，一行都没有。
/// 界面要做什么交互（打开文件夹、复制路径）由 MainWindow 负责，
/// 这里只负责「当前选中的是哪个文件」和「用户标记了哪一份保留」。
/// </summary>
public sealed class DuplicateViewModel : ObservableObject
{
    /// <summary>一次最多列出多少个组内文件。防止极端情况下把整张表读进内存。</summary>
    private const int GroupFileLimit = 500;

    /// <summary>元数据为空时界面上显示的占位符。</summary>
    public const string MissingValueText = "—";

    private readonly IFileQueryService _files;
    private readonly ICleanupService _cleanup;
    private readonly Progress<CleanupProgress> _cleanupProgress;
    private readonly KeepSelection _selection = new();

    private string _summaryText = "正在统计…";
    private string _summaryDetailText = string.Empty;
    private string _summaryGroupCountText = "—";
    private string _summaryFileCountText = "—";
    private string _summaryRecoverableText = "—";

    private ObservableCollection<DuplicateGroupRow> _groups = [];
    private DuplicateGroupRow? _selectedGroup;
    private int _page = 1;
    private int _totalPages;
    private string _pageText = "第 0 / 0 页";
    private int _pageSize = FileQuery.DefaultDuplicateGroupPageSize;
    private bool _loading;

    /// <summary>加载请求的序号。用来丢弃「过期」的查询结果，详见 <see cref="LoadPageAsync"/>。</summary>
    private int _loadGeneration;

    private ObservableCollection<DuplicateFileRow> _groupFiles = [];
    private DuplicateFileRow? _selectedGroupFile;
    private string _groupHeaderText = "选中左侧任意一组，这里显示组内的文件";
    private string _groupNoteText = string.Empty;

    private ObservableCollection<DetailRow> _fileDetails = [];
    private string _detailHeaderText = "选中一个文件，这里显示它的详细信息";

    /// <summary>
    /// 防止「程序取消别人」被当成「用户又点了一下」再反过来触发一轮。
    /// 详见 <see cref="OnGroupFilePropertyChanged"/>。
    /// </summary>
    private bool _applyingKeep;

    // ---------------- 清理（Stage 7） ----------------

    private bool _cleanupRunning;
    private string _cleanupStatusText = string.Empty;
    private string _cleanupProgressText = string.Empty;
    private double _cleanupProgressValue;
    private bool _cleanupProgressIndeterminate;
    private CancellationTokenSource? _cleanupCancellation;

    public DuplicateViewModel(IFileQueryService files, ICleanupService cleanup)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _cleanup = cleanup ?? throw new ArgumentNullException(nameof(cleanup));

        // 和扫描 / Hash 一样：Progress<T> 捕获创建它时的同步上下文。
        // 视图模型在界面线程上构造，所以进度回调会被自动切回界面线程。
        _cleanupProgress = new Progress<CleanupProgress>(OnCleanupProgress);
    }

    // ================================================================
    // 绑定给界面的属性
    // ================================================================

    /// <summary>顶部统计的第一行：重复组 / 重复文件 / 理论可释放。</summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>顶部统计的第二行：口径说明（提醒这些数字只统计 ACTIVE 文件）。</summary>
    public string SummaryDetailText
    {
        get => _summaryDetailText;
        private set => SetProperty(ref _summaryDetailText, value);
    }

    // ---------------- 摘要卡上的三个大数字（Stage 9.6 · 工作区重构） ----------------
    //
    // ⚠️ 它们和 SummaryText 是【同一个数据源的两种排版】，不是两套统计。
    //    SummaryText 是一句话（托盘 / 日志 / 无障碍读屏都靠它），
    //    这三个是摘要卡上的三块大字号数字。
    //
    //    之所以要拆开：把「重复组：3,241 · 重复文件：12,842 · 理论可释放：47.6 GB」
    //    当成一行字渲染时，三个数字的字号必须一样大 —— 但用户扫一眼最想先看到的
    //    是「有多少组」和「能省多少」，它们应该更醒目。用一句话做不到这一点。
    //
    //    两个来源都在 RenderSummary 里赋值，所以永远不会出现
    //    「卡片上 3,241 组、标题上 3,240 组」这种自相矛盾。

    /// <summary>摘要卡：重复组数量。</summary>
    public string SummaryGroupCountText
    {
        get => _summaryGroupCountText;
        private set => SetProperty(ref _summaryGroupCountText, value);
    }

    /// <summary>摘要卡：重复文件数量。</summary>
    public string SummaryFileCountText
    {
        get => _summaryFileCountText;
        private set => SetProperty(ref _summaryFileCountText, value);
    }

    /// <summary>摘要卡：理论可释放空间。</summary>
    public string SummaryRecoverableText
    {
        get => _summaryRecoverableText;
        private set => SetProperty(ref _summaryRecoverableText, value);
    }

    public ObservableCollection<DuplicateGroupRow> Groups
    {
        get => _groups;
        private set => SetProperty(ref _groups, value);
    }

    public DuplicateGroupRow? SelectedGroup
    {
        get => _selectedGroup;
        set => SetProperty(ref _selectedGroup, value);
    }

    public string PageText
    {
        get => _pageText;
        private set => SetProperty(ref _pageText, value);
    }

    public int PageSize
    {
        get => _pageSize;
        set => SetProperty(ref _pageSize, value);
    }

    public IReadOnlyList<int> PageSizeOptions { get; } = [25, 50, 100, 200];

    public bool Loading
    {
        get => _loading;
        private set
        {
            if (SetProperty(ref _loading, value))
            {
                OnPropertyChanged(nameof(CanNavigate));
                OnPropertyChanged(nameof(CanCleanup));
            }
        }
    }

    /// <summary>
    /// 现在能不能翻页 / 刷新。
    ///
    /// 在 33 万行的库上，一次重复分组查询要几百毫秒。
    /// 不拦一下的话，用户连点五下「下一页」会同时发起五个查询，
    /// 最后回来的那个不一定是最后点的那一页。
    /// </summary>
    public bool CanNavigate => !_loading;

    public ObservableCollection<DuplicateFileRow> GroupFiles
    {
        get => _groupFiles;
        private set => SetProperty(ref _groupFiles, value);
    }

    public DuplicateFileRow? SelectedGroupFile
    {
        get => _selectedGroupFile;
        set
        {
            if (SetProperty(ref _selectedGroupFile, value))
            {
                OnPropertyChanged(nameof(HasSelectedGroupFile));
                RenderFileDetails();
            }
        }
    }

    /// <summary>有没有选中组内文件。界面用它决定「打开所在文件夹 / 复制路径」能不能点。</summary>
    public bool HasSelectedGroupFile => _selectedGroupFile is not null;

    /// <summary>组内文件列表上方的标题。</summary>
    public string GroupHeaderText
    {
        get => _groupHeaderText;
        private set => SetProperty(ref _groupHeaderText, value);
    }

    /// <summary>组内文件列表下方的补充说明（例如「文件太多，只显示前 500 个」）。</summary>
    public string GroupNoteText
    {
        get => _groupNoteText;
        private set => SetProperty(ref _groupNoteText, value);
    }

    // ---------------- File Details ----------------

    /// <summary>右侧 File Details 面板的内容。</summary>
    public ObservableCollection<DetailRow> FileDetails
    {
        get => _fileDetails;
        private set => SetProperty(ref _fileDetails, value);
    }

    public string DetailHeaderText
    {
        get => _detailHeaderText;
        private set => SetProperty(ref _detailHeaderText, value);
    }

    // ---------------- 保留选择 ----------------

    /// <summary>
    /// 已经做出选择的组数。注意是【组数】不是文件数 ——
    /// 一个组最多只会有一个保留文件。
    /// </summary>
    public int KeepCount => _selection.Count;

    /// <summary>有没有任何选择。界面用它决定「清除全部选择」能不能点。</summary>
    public bool HasAnyKeep => !_selection.IsEmpty;

    /// <summary>当前这一组有没有选择。界面用它决定「取消本组保留」能不能点。</summary>
    public bool HasKeepInCurrentGroup =>
        _selectedGroup is { } group && _selection.HasSelection(group.FileHash);

    /// <summary>
    /// 选择状态的一句话说明。
    ///
    /// 用词上刻意只说「保留」和「未选择」，绝不说「待删除 / 垃圾文件」——
    /// 因为本阶段根本没有删除计划。
    /// </summary>
    public string KeepSummaryText
    {
        get
        {
            if (_selection.IsEmpty)
            {
                return "尚未标记要保留的文件。程序不会替你挑，也不会删任何东西。";
            }

            return $"已标记保留 {_selection.Count:N0} 组。"
                 + "这只是当前程序运行期间的选择，关掉程序就消失；磁盘和数据库都没有任何改动。";
        }
    }

    /// <summary>取某一组当前标记保留的文件主键。没选过返回 null。</summary>
    public long? GetKeptFileId(string groupKey) => _selection.GetKeptFileId(groupKey);

    /// <summary>当前所有选择的快照（组 Key → 文件主键）。供测试与诊断使用。</summary>
    public IReadOnlyDictionary<string, long> KeepSnapshot => _selection.Snapshot;

    // ================================================================
    // 清理（Stage 7）
    //
    // 整个流程分四步，中间隔着用户点确认的那一下：
    //   1. BeginCleanupAsync    —— 只读地算出「打算把哪些文件发送到回收站」
    //   2. （界面弹确认窗口，用户点「发送到回收站」或「取消」）
    //   3. RunCleanupAsync      —— 真正执行
    //   4. AbandonCleanup       —— 用户点了取消，什么都没发生
    //
    // 视图模型里【没有任何 WPF 类型】：弹哪个窗口、怎么弹由 MainWindow 决定。
    // ================================================================

    /// <summary>「执行清理」这一整套流程是否正在进行（含生成计划和等待确认）。</summary>
    public bool CleanupRunning
    {
        get => _cleanupRunning;
        private set
        {
            if (SetProperty(ref _cleanupRunning, value))
            {
                OnPropertyChanged(nameof(CanCleanup));
            }
        }
    }

    /// <summary>
    /// 「执行清理」按钮能不能点。
    ///
    /// 唯一的硬条件是【至少标记了一组保留】——
    /// 一组都没选就点清理，等于让程序自己决定删什么，那是绝对不允许的。
    /// （是否正在扫描 / 计算 Hash 由 MainViewModel 再叠加一层判断。）
    /// </summary>
    public bool CanCleanup => !_cleanupRunning && !_loading && HasAnyKeep;

    /// <summary>清理面板上的一句话状态。</summary>
    public string CleanupStatusText
    {
        get => _cleanupStatusText;
        private set => SetProperty(ref _cleanupStatusText, value);
    }

    /// <summary>清理进度的一句话（已处理 / 成功 / 失败 / 跳过）。</summary>
    public string CleanupProgressText
    {
        get => _cleanupProgressText;
        private set => SetProperty(ref _cleanupProgressText, value);
    }

    /// <summary>清理进度百分比。</summary>
    public double CleanupProgressValue
    {
        get => _cleanupProgressValue;
        private set => SetProperty(ref _cleanupProgressValue, value);
    }

    /// <summary>进度未知时显示成「滚动条」。计划已经算出来时不会用到。</summary>
    public bool CleanupProgressIndeterminate
    {
        get => _cleanupProgressIndeterminate;
        private set => SetProperty(ref _cleanupProgressIndeterminate, value);
    }

    /// <summary>清理进行中时「取消清理」能不能点。</summary>
    public bool CanCancelCleanup => _cleanupRunning && _cleanupCancellation is not null;

    /// <summary>
    /// 第一步：生成清理计划（只读，不改任何东西）。
    ///
    /// 会重新查一遍数据库，而不是拿界面上显示的数字来用。
    /// 返回的 <see cref="CleanupPlan"/> 可能是空的（例如文件都没了）——
    /// 那种情况下界面【不要】弹确认窗口，直接告诉用户没什么可清理的。
    /// </summary>
    public async Task<CleanupPlan> BeginCleanupAsync()
    {
        CleanupRunning = true;
        CleanupStatusText = "正在整理清理计划…";
        CleanupProgressText = string.Empty;
        CleanupProgressValue = 0;
        CleanupProgressIndeterminate = true;
        OnPropertyChanged(nameof(CanCancelCleanup));

        try
        {
            var plan = await _cleanup.BuildPlanAsync(new CleanupRequest(_selection.Snapshot));

            CleanupStatusText = plan.IsEmpty
                ? DescribeEmptyPlan(plan)
                : $"清理计划已就绪：{plan.GroupCount:N0} 组 · {plan.FileCount:N0} 个文件 · 理论可释放 {SizeText.Format(plan.TotalBytes)}。";

            return plan;
        }
        catch (Exception exception)
        {
            CleanupStatusText = $"整理清理计划失败：{exception.Message}";
            return CleanupPlan.Empty;
        }
        finally
        {
            CleanupProgressIndeterminate = false;
            OnPropertyChanged(nameof(CanCancelCleanup));
        }
    }

    /// <summary>
    /// 用户点了「取消」，什么都没发生。把状态收拾干净。
    /// </summary>
    public void AbandonCleanup()
    {
        CleanupRunning = false;
        CleanupProgressIndeterminate = false;
        CleanupProgressValue = 0;
        CleanupProgressText = string.Empty;
        CleanupStatusText = "已取消，没有对任何文件做任何操作。";
        OnPropertyChanged(nameof(CanCancelCleanup));
    }

    /// <summary>
    /// 第三步：执行清理计划。
    ///
    /// 执行完之后会做两件事，都不依赖重启程序：
    ///   1. 把「已经不再是重复组」的那些保留选择从 Session 里移除；
    ///   2. 重新查一遍统计、组列表、组详情。
    /// </summary>
    public async Task<CleanupResult> RunCleanupAsync(CleanupPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        _cleanupCancellation = new CancellationTokenSource();

        CleanupProgressIndeterminate = false;
        CleanupProgressValue = 0;
        CleanupProgressText = "正在发送到回收站…";
        CleanupStatusText = "清理进行中…";
        OnPropertyChanged(nameof(CanCancelCleanup));

        CleanupResult result;

        try
        {
            result = await _cleanup.ExecuteAsync(plan, _cleanupProgress, _cleanupCancellation.Token);
        }
        catch (Exception exception)
        {
            // ExecuteAsync 内部已经逐文件兜住异常了，走到这里说明是更外层的意外。
            CleanupStatusText = $"清理过程中出现意外：{exception.Message}";
            result = new CleanupResult("(失败)", cancelled: false, []);
        }
        finally
        {
            _cleanupCancellation?.Dispose();
            _cleanupCancellation = null;

            CleanupRunning = false;
            CleanupProgressIndeterminate = false;
            OnPropertyChanged(nameof(CanCancelCleanup));
        }

        CleanupStatusText = DescribeResult(result);

        // 清理会改变数据库（成功的文件变成 DELETED），所以选择与列表都要重新对齐。
        await PruneKeepSelectionAsync();
        await RefreshAsync();

        return result;
    }

    /// <summary>取消正在进行的清理。还没轮到的文件会被放下，数据库里保持原状态。</summary>
    public void CancelCleanup()
    {
        if (_cleanupCancellation is not { } cancellation)
        {
            return;
        }

        CleanupStatusText = "正在取消…（已经进回收站的文件不会被自动还原）";
        cancellation.Cancel();
        OnPropertyChanged(nameof(CanCancelCleanup));
    }

    /// <summary>
    /// 清理结束后整理保留选择：
    /// 已经【不再是重复组】的那些组，把它的选择从 Session 里移除。
    ///
    /// 为什么必须做：一个组被彻底清理干净之后只剩保留文件一份，
    /// 它已经不出现在重复列表里了。这时还留着一个指向它的选择，
    /// 下次点「执行清理」就会带上一组根本不存在的东西 —— 只会让人困惑。
    ///
    /// 反过来，部分成功（还有副本没清掉）的组仍然是重复组，
    /// 它的选择必须【保留】—— 用户的选择没有被这次操作作废。
    /// </summary>
    public async Task PruneKeepSelectionAsync()
    {
        if (_selection.IsEmpty)
        {
            return;
        }

        var stale = new List<string>();

        foreach (var fileHash in _selection.Snapshot.Keys)
        {
            // 只问「这个 Hash 现在还有没有两个及以上的 ACTIVE 文件」——
            // 重复组的定义和 Stage 5 完全一致，不需要新的 SQL。
            var files = await _files.GetFilesByHashAsync(fileHash, 2);

            if (files.Count < 2)
            {
                stale.Add(fileHash);
            }
        }

        if (stale.Count == 0)
        {
            return;
        }

        foreach (var fileHash in stale)
        {
            _selection.Clear(fileHash);
        }

        ApplyKeepToRows(keptFileId: null);
        RaiseKeepStates();
    }

    private void OnCleanupProgress(CleanupProgress progress)
    {
        CleanupProgressValue = progress.Percent;
        CleanupProgressText = progress.Describe();
    }

    private static string DescribeEmptyPlan(CleanupPlan plan)
    {
        if (plan.SkippedGroups.Count == 0)
        {
            return "没有需要清理的文件。";
        }

        // 跳过原因是必须让用户看到的：悄悄少清理几个文件比报错更糟。
        return $"没有可以清理的文件。有 {plan.SkippedGroups.Count:N0} 组被跳过："
             + string.Join("；", plan.SkippedGroups.Take(3).Select(group => group.Reason));
    }

    private static string DescribeResult(CleanupResult result)
    {
        if (result.TotalCount == 0)
        {
            return "没有需要清理的文件。";
        }

        var text =
            $"已发送到回收站 {result.SucceededCount:N0} 个（实际释放 {SizeText.Format(result.SucceededBytes)}）· " +
            $"失败 {result.FailedCount:N0} 个 · 未执行 {result.SkippedCount:N0} 个";

        if (result.Cancelled)
        {
            text += $" · 已取消，还有 {result.NotProcessedCount:N0} 个没有处理";
        }

        return text + "。";
    }

    // ================================================================
    // 加载
    // ================================================================

    /// <summary>
    /// 重新统计并回到第一页，同时清空右侧的组内文件。
    ///
    /// 扫描或 Hash 结束之后调用，让界面上的重复信息和数据库保持一致。
    /// 之所以要清空选中项：数据可能已经完全变了，
    /// 保留一个「指向已经不存在的那一组」的选中状态只会让人困惑。
    ///
    /// 注意【不清空保留选择】：那是用户已经做出的决定，
    /// 重新统计一下不应该把它抹掉。
    /// </summary>
    public Task RefreshAsync() => LoadPageAsync(1);

    /// <summary>
    /// 加载第 <paramref name="page"/> 页重复组。
    ///
    /// ============================================================
    /// 【为什么要有 _loadGeneration】
    /// ============================================================
    /// 查询是异步的，而用户可能在一次查询还没回来时又点了一下。
    /// 如果不管，先发出的那次如果后返回，就会把后发出的结果覆盖掉 ——
    /// 界面上就会停在「用户早就翻过去的那一页」。
    ///
    /// 所以每次加载领一个递增的号，回来的时候对一下号：
    /// 不是最新一次请求的结果，直接丢掉，一个字都不往界面上写。
    ///
    /// ============================================================
    /// 【为什么翻页不会弄丢「保留」选择】
    /// ============================================================
    /// 选择存在 <see cref="KeepSelection"/> 里，和「当前显示哪一页」「当前选中哪一组」
    /// 完全无关。翻页只是把 <see cref="Groups"/> 换掉，一个选择都不会动。
    /// </summary>
    public async Task LoadPageAsync(int page)
    {
        var generation = ++_loadGeneration;

        Loading = true;

        try
        {
            var summary = await _files.GetDuplicateSummaryAsync();
            var result = await _files.GetDuplicateGroupsAsync(Math.Max(page, 1), PageSize);

            // 期间又有人发起了一次加载，这次的结果已经过期了
            if (generation != _loadGeneration)
            {
                return;
            }

            RenderSummary(summary);

            _page = result.Page;
            _totalPages = result.TotalPages;

            var rows = new List<DuplicateGroupRow>(result.Items.Count);
            foreach (var item in result.Items)
            {
                rows.Add(new DuplicateGroupRow(
                    item.FileHash,
                    ShortenHash(item.FileHash),
                    item.CopyCount,
                    $"{item.CopyCount:N0} 份 · {SizeText.Format(item.FileSize)}",
                    SizeText.Format(item.FileSize * item.CopyCount),
                    SizeText.Format(item.WastedBytes)));
            }

            Groups = new ObservableCollection<DuplicateGroupRow>(rows);
            PageText = $"第 {result.Page} / {Math.Max(result.TotalPages, 1)} 页 · 共 {result.TotalCount:N0} 组";

            ClearGroupDetail();
        }
        catch (Exception exception)
        {
            if (generation != _loadGeneration)
            {
                return;
            }

            SummaryText = $"统计失败：{exception.Message}";
            SummaryDetailText = string.Empty;
            SummaryGroupCountText = "—";
            SummaryFileCountText = "—";
            SummaryRecoverableText = "—";
            Groups = [];
            PageText = "第 0 / 0 页";
            ClearGroupDetail();
        }
        finally
        {
            // 只有最新的那次请求才负责把「加载中」关掉，
            // 否则先返回的旧请求会提前解除禁用，界面又变成可以连点了。
            if (generation == _loadGeneration)
            {
                Loading = false;
            }
        }
    }

    /// <summary>跳转到指定页（自动夹到合法范围）。</summary>
    public Task GoToPageAsync(int page)
    {
        var target = Math.Clamp(page, 1, Math.Max(_totalPages, 1));
        return LoadPageAsync(target);
    }

    public Task GoToFirstPageAsync() => GoToPageAsync(1);

    public Task GoToPreviousPageAsync() => GoToPageAsync(_page - 1);

    public Task GoToNextPageAsync() => GoToPageAsync(_page + 1);

    public Task GoToLastPageAsync() => GoToPageAsync(_totalPages);

    /// <summary>改变每页组数后回到第一页。</summary>
    public Task ApplyPageSizeAsync() => LoadPageAsync(1);

    // ================================================================
    // 组内文件
    // ================================================================

    /// <summary>
    /// 用户选中一个重复组之后，加载这一组包含哪些文件。
    ///
    /// 这是唯一一次「可能返回多个文件」的查询，但仍然：
    ///   · 只查一个 Hash，不是整张表；
    ///   · 有 500 条硬上限。
    ///
    /// 每一行的「保留」状态会从 <see cref="KeepSelection"/> 里恢复 ——
    /// 这就是「切走再切回来，之前的选择还在」的实现。
    /// </summary>
    public async Task SelectGroupAsync()
    {
        if (SelectedGroup is not { } group)
        {
            ClearGroupDetail();
            return;
        }

        GroupHeaderText = $"×{group.CopyCount:N0} · SHA-256: {group.FileHash}";
        GroupNoteText = string.Empty;

        ReplaceGroupFiles([]);
        SelectedGroupFile = null;

        try
        {
            var files = await _files.GetFilesByHashAsync(group.FileHash, GroupFileLimit);
            var keptFileId = _selection.GetKeptFileId(group.FileHash);

            var rows = new List<DuplicateFileRow>(files.Count);
            foreach (var file in files)
            {
                // 默认是「未选择」。只有用户自己之前选过的那一份才会显示为保留。
                var isKept = keptFileId is { } kept && kept == file.Id;
                rows.Add(new DuplicateFileRow(file, isKept));
            }

            ReplaceGroupFiles(rows);

            // 只自动「选中」一行用于显示详情，【不】自动把它标记为保留 ——
            // 「哪一份该留」必须由用户自己决定。
            SelectedGroupFile = rows.Count > 0 ? rows[0] : null;

            if (rows.Count < group.CopyCount)
            {
                GroupNoteText = $"这一组共有 {group.CopyCount:N0} 份，为保证界面流畅只列出了前 {rows.Count:N0} 个。";
            }

            RaiseKeepStates();
        }
        catch (Exception exception)
        {
            GroupNoteText = $"读取组内文件失败：{exception.Message}";
        }
    }

    // ================================================================
    // 保留选择
    // ================================================================

    /// <summary>取消当前这一组的保留选择。</summary>
    public void ClearCurrentGroupKeep()
    {
        if (_selectedGroup is not { } group)
        {
            return;
        }

        if (!_selection.Clear(group.FileHash))
        {
            return;
        }

        ApplyKeepToRows(keptFileId: null);
        RaiseKeepStates();
    }

    /// <summary>清除全部选择。</summary>
    public void ClearAllKeeps()
    {
        if (!_selection.ClearAll())
        {
            return;
        }

        ApplyKeepToRows(keptFileId: null);
        RaiseKeepStates();
    }

    /// <summary>
    /// 组内某一行的「保留」状态被改变时调用。
    ///
    /// ============================================================
    /// 【为什么用 PropertyChanged 而不是让界面直接调用本方法】
    /// ============================================================
    /// 界面上的单选框双向绑定 <see cref="DuplicateFileRow.IsKept"/>，
    /// 用户一点，属性就变了 —— 不需要在 MainWindow 里写任何转发代码，
    /// 视图模型也不需要认识 Button / RadioButton。
    /// </summary>
    private void OnGroupFilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DuplicateFileRow.IsKept))
        {
            return;
        }

        // 正在由本方法批量改状态，不要再当成一次用户操作
        if (_applyingKeep)
        {
            return;
        }

        if (sender is not DuplicateFileRow row || _selectedGroup is not { } group)
        {
            return;
        }

        if (!row.IsKept)
        {
            // 用户把当前这一份取消了。如果这一组本来就只有它被选中，就把组的选择也清掉。
            if (_selection.IsKept(group.FileHash, row.Id))
            {
                _selection.Clear(group.FileHash);
                RaiseKeepStates();
            }

            return;
        }

        if (!_selection.Keep(group.FileHash, row.Id))
        {
            return;
        }

        // 一个组最多一个保留：把同组的其他行全部取消。
        ApplyKeepToRows(keptFileId: row.Id);
        RaiseKeepStates();
    }

    /// <summary>
    /// 把界面上的「保留」状态与选择表对齐。
    /// <paramref name="keptFileId"/> 为 null 表示这一组没有任何保留。
    /// </summary>
    private void ApplyKeepToRows(long? keptFileId)
    {
        _applyingKeep = true;

        try
        {
            foreach (var row in GroupFiles)
            {
                row.IsKept = keptFileId is { } kept && kept == row.Id;
            }
        }
        finally
        {
            _applyingKeep = false;
        }
    }

    private void RaiseKeepStates()
    {
        OnPropertyChanged(nameof(KeepCount));
        OnPropertyChanged(nameof(HasAnyKeep));
        OnPropertyChanged(nameof(HasKeepInCurrentGroup));
        OnPropertyChanged(nameof(KeepSummaryText));

        // 「执行清理」的可用性直接由「有没有选择」决定，所以一起刷新。
        OnPropertyChanged(nameof(CanCleanup));
    }

    /// <summary>
    /// 换掉组内文件列表，并维护 PropertyChanged 订阅。
    ///
    /// 旧行一定要退订：它们马上就会被界面丢掉，
    /// 但订阅关系是强引用，不退订就等于让整份旧列表一直活着。
    /// </summary>
    private void ReplaceGroupFiles(IReadOnlyList<DuplicateFileRow> rows)
    {
        foreach (var row in GroupFiles)
        {
            row.PropertyChanged -= OnGroupFilePropertyChanged;
        }

        var collection = new ObservableCollection<DuplicateFileRow>(rows);

        foreach (var row in collection)
        {
            row.PropertyChanged += OnGroupFilePropertyChanged;
        }

        GroupFiles = collection;
    }

    // ================================================================
    // File Details
    // ================================================================

    /// <summary>
    /// 根据当前选中的文件重建详情面板。
    ///
    /// 元数据为空时一律显示「—」。
    /// 特别是 Format：即使扩展名是 .wav，只要数据库里没有解析出格式，
    /// 也显示「—」—— 【绝不】拿扩展名去冒充音频格式。
    /// </summary>
    private void RenderFileDetails()
    {
        if (SelectedGroupFile is not { } file)
        {
            FileDetails = [];
            DetailHeaderText = "选中一个文件，这里显示它的详细信息";
            return;
        }

        DetailHeaderText = file.Filename;

        var hash = _selectedGroup?.FileHash ?? MissingValueText;

        FileDetails =
        [
            new DetailRow("文件名", file.Filename),
            new DetailRow("完整路径", file.FullPath),
            new DetailRow("文件大小", $"{file.SizeText}（{file.FileSize:N0} 字节）"),
            new DetailRow("修改时间", file.ModifiedText),
            new DetailRow("状态", file.Status),
            new DetailRow("SHA-256", hash),
            new DetailRow("时长", FormatDuration(file.Duration)),
            new DetailRow("采样率", FormatSampleRate(file.SampleRate)),
            new DetailRow("位深", FormatBitDepth(file.BitDepth)),
            new DetailRow("声道数", FormatChannels(file.Channels)),
            new DetailRow("格式", FormatFormat(file.Format)),
        ];
    }

    private static string FormatDuration(double? seconds) =>
        seconds is { } value ? $"{value:F3} 秒" : MissingValueText;

    private static string FormatSampleRate(int? hertz) =>
        hertz is { } value ? $"{value:N0} Hz" : MissingValueText;

    private static string FormatBitDepth(int? bits) =>
        bits is { } value ? $"{value} bit" : MissingValueText;

    private static string FormatChannels(int? channels) =>
        channels is { } value ? $"{value}" : MissingValueText;

    private static string FormatFormat(string? format) =>
        string.IsNullOrWhiteSpace(format) ? MissingValueText : format;

    // ================================================================
    // 内部辅助
    // ================================================================

    private void ClearGroupDetail()
    {
        SelectedGroup = null;
        ReplaceGroupFiles([]);
        SelectedGroupFile = null;
        GroupHeaderText = "选中左侧任意一组，这里显示组内的文件";
        GroupNoteText = string.Empty;
    }

    private void RenderSummary(DuplicateSummary summary)
    {
        if (summary.GroupCount == 0)
        {
            SummaryText = "没有发现精确重复";
            SummaryDetailText = "只有 SHA-256 完全一致、且状态为 ACTIVE 的文件才会被算作重复。";

            SummaryGroupCountText = "0";
            SummaryFileCountText = "0";
            SummaryRecoverableText = SizeText.Format(0);
            return;
        }

        SummaryText =
            $"重复组：{summary.GroupCount:N0} · " +
            $"重复文件：{summary.FileCount:N0} · " +
            $"理论可释放：{SizeText.Format(summary.RecoverableBytes)}";

        SummaryDetailText =
            "口径：仅统计 ACTIVE 且已计算 Hash 的文件；" +
            "「理论可释放」按每组只保留一份计算。这只是统计，程序不会自动删除任何文件。";

        // 摘要卡上的三块大数字。和上面那句话【同源】——
        // 不会出现「卡片上 3,241 组、标题上 3,240 组」这种自相矛盾。
        SummaryGroupCountText = summary.GroupCount.ToString("N0");
        SummaryFileCountText = summary.FileCount.ToString("N0");
        SummaryRecoverableText = SizeText.Format(summary.RecoverableBytes);
    }

    /// <summary>把 64 位 Hash 截成便于阅读的短形式。</summary>
    private static string ShortenHash(string hash)
    {
        const int visible = 16;

        if (string.IsNullOrEmpty(hash))
        {
            return string.Empty;
        }

        return hash.Length <= visible ? hash : string.Concat(hash.AsSpan(0, visible), "…");
    }
}
