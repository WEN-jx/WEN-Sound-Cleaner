using System.Collections.ObjectModel;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>「音效包重复清理」主列表的两种组织方式（用户选择：两种都做，可切换）。</summary>
public enum PackagePairViewMode
{
    /// <summary>按音效包：一行一个包，点进去看它和谁重复。</summary>
    Packages,

    /// <summary>按音效包对：一行一对，直接看 A ↔ B。</summary>
    Pairs,
}

/// <summary>
/// 「音效包重复清理」的视图模型（Stage 9.1 需求 §一–§十五）。
///
/// ============================================================
/// 【这一页回答的问题：这两个音效包是什么关系】
/// ============================================================
/// ⚠️ 它【不是】「精确重复」的另一种列表。两者是两个层级：
///
///   · <b>精确重复</b>（文件级）：找到完全相同的文件、决定删除哪一个。
///     那里才有「文件 A / 文件 B / Hash / 大小 / 路径 / 音频参数」
///     和 <c>[保留 A] [保留 B]</c>。
///
///   · <b>音效包重复清理</b>（音效包级）：判断两个音效包是什么关系。
///     这里【不许】出现任何文件级的决定按钮。
///
/// 选好一对包之后，页面自上而下是五段：
///   1. 两个音效包      —— A 有多少 / B 有多少 / 各自多大
///   2. 核心结论        —— 「B 完全包含 A」「B 比 A 多 59 个文件。」
///   3. 对比详情        —— 完全相同 / A 独有 / B 独有 / 内容冲突（默认收起，点「查看详情」才列文件）
///   4. 文件完整度      —— 「B 是内容更完整的音效包。」（不是完全包含时说清为什么）
///   5. 整理方式        —— A → B 还是 B → A（「保留」= 保留整个音效包）
///
/// ============================================================
/// 【它和旧设计最根本的区别：A / B 不是扫出来的】
/// ============================================================
/// 旧设计让用户【自己选两个文件夹，各自扫描一遍】——
/// 那等于让用户先猜「哪两个目录可能重复」，再让程序去验证。
/// 用户根本不知道自己要找什么，这个界面就帮不上任何忙。
///
/// 新设计的链路是【单向】的，而且没有任何一步需要用户提供 A / B：
///
///     扫描 → 算 Hash → 精确重复（哪些 Hash 有多份）
///       → DuplicateFilePair    （具体哪两个文件重复）
///       → SoundPackagePair     （按父文件夹聚合成包对）
///       → 本视图模型           （把包对展示出来）
///
/// A / B 是【算出来的结果】，不是【输入的参数】。
/// 本类里没有任何一行代码去扫描目录、也没有任何一行去重算 Hash ——
/// 它只调用 <see cref="IPackagePairService"/>，而那一层只走 SQL。
///
/// ============================================================
/// 【12,952 个包对：绝不一次性变成 UI 对象】
/// ============================================================
/// 真实库是 12,952 对 / 2,993 个包。把它们全变成界面行对象
/// （每行还带一堆格式化字符串）会白占几十兆内存，而用户一屏只看得到二十行。
///
/// 所以列表【分页】：只有当前这一页的几百行会被造成对象。
/// 分析结果本身留在 Core 的只读记录里（那是 12,952 个小对象，不是 12,952 个界面行）。
///
/// ============================================================
/// 【本类里唯一会动用户东西的动作】
/// ============================================================
/// 整包删除，而且必须经过「用户点按钮 → 弹出确认窗口 → 用户在确认窗口里再点一次」。
/// 本类【没有任何】删除单个音频文件的能力 —— 接口上就没有这样的入参。
/// </summary>
public sealed class PackagePairViewModel : ObservableObject
{
    /// <summary>每页显示多少行。真实数据下一屏远远看不到这么多。</summary>
    public const int DefaultPageSize = 200;

    private readonly AppServices _services;

    private PackagePairAnalysis _analysis = PackagePairAnalysis.Empty;

    private bool _isBusy;

    /// <summary>R2：主界面正在执行一次文件移动。</summary>
    private bool _isFileMoveInProgress;
    private bool _isAnalyzing;
    private bool _hasAnalyzed;
    private string _statusText = "还没有分析。点「分析重复音效包」开始。";
    private string _summaryText = string.Empty;

    private PackagePairViewMode _viewMode = PackagePairViewMode.Packages;
    private string _filterText = string.Empty;
    private int _pageSize = DefaultPageSize;

    // ---------- 包视图 ----------
    private readonly List<SoundPackageDuplicateSummary> _filteredPackages = [];
    private int _packagePage = 1;
    private SoundPackageRow? _selectedPackage;
    private readonly List<SoundPackagePair> _partnerPairs = [];
    private PackagePairRow? _selectedPartner;

    // ---------- 包对视图 ----------
    private readonly List<SoundPackagePair> _filteredPairs = [];
    private int _pairPage = 1;
    private PackagePairRow? _selectedPair;

    // ---------- A / B 对比（Stage 9.2：完整的文件夹差异） ----------
    private FolderComparison _comparison = FolderComparison.Empty;
    private bool _hasComparison;
    private string _comparisonTitleText = "还没有选择要对比的一对音效包。";
    private string _summaryLineText = string.Empty;
    private string _relationTitleText = string.Empty;
    private string _relationAccentKey = "Accent";
    private string _relationExplanationText = string.Empty;
    private string _certaintyNoteText = string.Empty;
    private bool _hasCertaintyNote;
    private string _completenessText = string.Empty;
    private string _overlapWarningText = string.Empty;
    private bool _hasOverlapWarning;
    private string _metadataNoteText = string.Empty;
    private bool _hasMetadataNote;
    private string _comparisonNoteText = string.Empty;
    private string _conflictBlockNoteText = string.Empty;
    private bool _hasConflictBlockNote;
    private string _deleteStatusText = string.Empty;
    private string _mergeStatusText = string.Empty;

    // ---------- 第三部分：对比详情（默认收起，点「查看详情」才展开） ----------
    private bool _showDetails;

    // ---------- 第五部分：整理方式（A → B / B → A） ----------
    private MergeDirection _mergeDirection = MergeDirection.AtoB;

    /// <param name="services">服务组合根。</param>
    public PackagePairViewModel(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;

        SideA = new PackageSideViewModel("A", "音效包 A");
        SideB = new PackageSideViewModel("B", "音效包 B");
    }

    // ================================================================
    // 分析
    // ================================================================

    /// <summary>正在跑分析（真实库约 5 秒）。</summary>
    public bool IsAnalyzing
    {
        get => _isAnalyzing;
        private set
        {
            if (SetProperty(ref _isAnalyzing, value))
            {
                OnPropertyChanged(nameof(CanAnalyze));
                OnPropertyChanged(nameof(CanStartDelete));
                OnPropertyChanged(nameof(CanMerge));
            }
        }
    }

    /// <summary>有任何操作在跑（分析 / 删除 / 合并）。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanAnalyze));
                OnPropertyChanged(nameof(CanStartDelete));
                OnPropertyChanged(nameof(CanMerge));
            }
        }
    }

    /// <summary>可以开始分析。</summary>
    public bool CanAnalyze => !IsBusy && !IsAnalyzing;

    /// <summary>
    /// R2：主界面正在执行一次文件移动。
    ///
    /// 合并会独占 Core 的操作闸门，所以移动期间「合并音效包」不能开始。
    /// ⚠️ 只挡【合并】这个会动文件的操作；「分析」是只读的，不挡。
    /// </summary>
    public bool IsFileMoveInProgress
    {
        get => _isFileMoveInProgress;
        set
        {
            if (SetProperty(ref _isFileMoveInProgress, value))
            {
                OnPropertyChanged(nameof(CanMerge));
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>「2,993 个音效包 · 12,952 对重复关系 · 共 1.4 GB」。</summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>已经跑过一次分析（用来区分「还没分析」和「分析了但没有重复」）。</summary>
    public bool HasAnalyzed
    {
        get => _hasAnalyzed;
        private set => SetProperty(ref _hasAnalyzed, value);
    }

    /// <summary>
    /// 分析出来的包对总数（不受过滤和分页影响）。
    ///
    /// ⚠️ 这是【结果的总数】，不是界面行的数量 ——
    /// 界面行只有当前这一页。两者必须能分别问出来，
    /// 否则「共 12,952 行」和「界面上有 12,952 个对象」就分不清了。
    /// </summary>
    public int TotalPairCount => _analysis.PairCount;

    /// <summary>分析出来的、有跨包重复的音效包总数。</summary>
    public int TotalPackageCount => _analysis.PackageCount;

    /// <summary>过滤之后还剩多少个包（不受分页影响）。</summary>
    public int VisiblePackageCount => _filteredPackages.Count;

    /// <summary>过滤之后还剩多少对包（不受分页影响）。</summary>
    public int VisiblePairCount => _filteredPairs.Count;

    /// <summary>
    /// 从【已有的精确重复结果】算出所有有重复关系的音效包对。
    ///
    /// ⚠️ 它不扫描磁盘、不重算 Hash。用的是「精确重复」页早就算好的东西。
    /// </summary>
    public async Task AnalyzeAsync()
    {
        if (!CanAnalyze)
        {
            return;
        }

        IsAnalyzing = true;
        StatusText = "正在从精确重复结果里聚合音效包…";

        try
        {
            _analysis = await _services.PackagePairs.LoadAnalysisAsync();

            HasAnalyzed = true;

            OnPropertyChanged(nameof(TotalPairCount));
            OnPropertyChanged(nameof(TotalPackageCount));

            StatusText = _analysis.Truncated
                ? $"结果过多，只显示了前 {_analysis.PairCount:N0} 对（已达上限）。"
                : _analysis.IsEmpty
                    ? "没有发现跨音效包的重复音频。（要先扫描并计算 Hash。）"
                    : $"分析完成：{_analysis.PackageCount:N0} 个音效包有跨包重复，共 {_analysis.PairCount:N0} 对。";

            SummaryText = _analysis.IsEmpty
                ? string.Empty
                : $"{_analysis.PackageCount:N0} 个音效包 · {_analysis.PairCount:N0} 对重复关系 · "
                  + $"重复音频合计 {SizeText.Format(_analysis.TotalSharedBytes)}";

            ResetSelection();
            ApplyFilter();
        }
        catch (Exception exception)
        {
            StatusText = $"分析失败：{exception.Message}";
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    // ================================================================
    // 视图切换 / 过滤 / 分页
    // ================================================================

    public PackagePairViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (!SetProperty(ref _viewMode, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsPackageView));
            OnPropertyChanged(nameof(IsPairView));
            ApplyFilter();
        }
    }

    public bool IsPackageView
    {
        get => _viewMode == PackagePairViewMode.Packages;
        set
        {
            if (value)
            {
                ViewMode = PackagePairViewMode.Packages;
            }
        }
    }

    public bool IsPairView
    {
        get => _viewMode == PackagePairViewMode.Pairs;
        set
        {
            if (value)
            {
                ViewMode = PackagePairViewMode.Pairs;
            }
        }
    }

    /// <summary>按包名或路径过滤（只影响显示，不影响分析结果）。</summary>
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
            {
                ApplyFilter();
            }
        }
    }

    public IReadOnlyList<int> PageSizeOptions { get; } = [50, 100, 200, 500, 1000];

    public int PageSize
    {
        get => _pageSize;
        set
        {
            var clamped = Math.Clamp(value, 10, 1000);

            if (SetProperty(ref _pageSize, clamped))
            {
                _packagePage = 1;
                _pairPage = 1;
                RefreshCurrentPage();
            }
        }
    }

    // ================================================================
    // 包视图
    // ================================================================

    /// <summary>当前这一页的音效包（只有这一页是界面对象）。</summary>
    public ObservableCollection<SoundPackageRow> Packages { get; } = [];

    public SoundPackageRow? SelectedPackage
    {
        get => _selectedPackage;
        set
        {
            if (SetProperty(ref _selectedPackage, value))
            {
                LoadPartners();
            }
        }
    }

    /// <summary>选中的这个包的全部对手包。</summary>
    public ObservableCollection<PackagePairRow> Partners { get; } = [];

    public PackagePairRow? SelectedPartner
    {
        get => _selectedPartner;
        set
        {
            if (SetProperty(ref _selectedPartner, value))
            {
                ComparisonLoad = LoadComparisonForPairAsync(value?.Source);
            }
        }
    }

    public string PackagePageText => BuildPageText(_packagePage, _filteredPackages.Count);

    public bool CanGoToPreviousPackagePage => _packagePage > 1;

    public bool CanGoToNextPackagePage => _packagePage < TotalPages(_filteredPackages.Count, _pageSize);

    /// <summary>「（当前这个包）和 N 个包有重复关系」。</summary>
    public string PartnerHeaderText => _selectedPackage is null
        ? "先在左边选一个音效包。"
        : $"{_selectedPackage.Name} 和 {_partnerPairs.Count:N0} 个包有重复关系：";

    // ================================================================
    // 包对视图
    // ================================================================

    /// <summary>当前这一页的音效包对。</summary>
    public ObservableCollection<PackagePairRow> Pairs { get; } = [];

    public PackagePairRow? SelectedPair
    {
        get => _selectedPair;
        set
        {
            if (SetProperty(ref _selectedPair, value))
            {
                ComparisonLoad = LoadComparisonForPairAsync(value?.Source);
            }
        }
    }

    /// <summary>
    /// 最近一次「选中 → 读对照」的任务。
    ///
    /// 选中即开始读，用户不该等 —— 所以那两个 setter 都是「即发即忘」。
    /// 但「等它读完」这件事本身是有意义的：界面想在读完之后再做点什么
    /// （比如把明细滚到顶部），或者测试想验证「选中一行 → 明细真的出来了」，
    /// 都需要一个能 await 的东西。没有它，这条路径就只能靠赌时间。
    /// </summary>
    public Task ComparisonLoad { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// 选中一对包并把 A / B 对照读出来（按两个包目录的完整路径定位）。
    ///
    /// 包视图里点一个对手包、和包对视图里点一行，走的是同一条
    /// 「选中 → 读对照」的路；把它写成一个方法，两条路就不会各写一遍、慢慢长歪。
    /// </summary>
    /// <returns>找得到这一对就是 true。</returns>
    public async Task<bool> SelectPairAsync(string packagePathA, string packagePathB)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathB);

        var pair = _analysis.Pairs.FirstOrDefault(candidate =>
            (PathHelper.AreSame(candidate.PackagePathA, packagePathA)
                && PathHelper.AreSame(candidate.PackagePathB, packagePathB))
            || (PathHelper.AreSame(candidate.PackagePathA, packagePathB)
                && PathHelper.AreSame(candidate.PackagePathB, packagePathA)));

        if (pair is null)
        {
            return false;
        }

        // 已经在当前页里就复用那一行（界面上会高亮它），否则临时造一行。
        SelectedPair = Pairs.FirstOrDefault(row => ReferenceEquals(row.Source, pair))
            ?? new PackagePairRow(pair);

        await ComparisonLoad;

        return true;
    }

    public string PairPageText => BuildPageText(_pairPage, _filteredPairs.Count);

    public bool CanGoToPreviousPairPage => _pairPage > 1;

    public bool CanGoToNextPairPage => _pairPage < TotalPages(_filteredPairs.Count, _pageSize);

    /// <summary>
    /// 一句话的分类汇总：「完全相同 96 个 ／ A 独有 28 个 ／ B 独有 87 个 ／ 内容冲突 3 个」。
    ///
    /// ⚠️ 四个数字各有各的名字，绝不并成一句「124 个音频 · 61 个重复」——
    /// 用户没法从那种写法里判断到底哪一类有多少个（需求 §一、§三）。
    /// </summary>
    public string SummaryLineText
    {
        get => _summaryLineText;
        private set => SetProperty(ref _summaryLineText, value);
    }

    /// <summary>
    /// 第三部分「对比详情」是不是展开了。
    ///
    /// ============================================================
    /// 【默认必须收起】
    /// ============================================================
    /// 用户打开这个页面第一眼要理解的是
    /// <b>「这两个音效包到底是什么关系」</b>，而不是
    /// 「这里有两个文件，你选择保留哪一个」。
    ///
    /// 所以默认只显示四个计数，一个文件都不列；
    /// 只有他亲手点「查看详情」之后，才展开具体文件清单
    /// （而且那个清单里也【没有】任何文件级的决定按钮）。
    /// </summary>
    public bool ShowDetails
    {
        get => _showDetails;
        private set
        {
            if (SetProperty(ref _showDetails, value))
            {
                OnPropertyChanged(nameof(DetailsButtonText));
                OnPropertyChanged(nameof(HasDetails));
            }
        }
    }

    /// <summary>「查看详情」/「收起详情」。</summary>
    public string DetailsButtonText => ShowDetails ? "收起详情" : "查看详情";

    /// <summary>有明细可以看（选好了一对包）。</summary>
    public bool HasDetails => HasComparison;

    /// <summary>展开 / 收起对比详情。</summary>
    public void ToggleDetails() => ShowDetails = !ShowDetails;

    /// <summary>
    /// 收起对比详情。已经收起时是安全的空操作。
    ///
    /// ⚠️ 它和 <see cref="ToggleDetails"/> 的区别是「幂等」：
    /// 主窗口按 Esc 的时候要的是「把展开的东西收起来」，
    /// 而不是「切换一下」—— 用 Toggle 的话，如果此刻本来是收起的，
    /// 按一次 Esc 反而会把它【展开】。这是 Esc 处理里最容易写错的一处。
    /// </summary>
    public void CollapseDetails()
    {
        if (ShowDetails)
        {
            ShowDetails = false;
        }
    }

    // ================================================================
    // 第五部分：整理方式（A → B / B → A）
    //
    // ================================================================
    // ⚠️ 方向选择【只在用户决定整理音效包时才出现】。
    //    「保留」在这里的含义是【保留整个音效包】，不是「保留某一个具体文件」——
    //    那是「精确重复」那一层的说法。
    // ================================================================

    /// <summary>当前的整理方向（A → B = 以 B 作为最终音效包）。</summary>
    public MergeDirection MergeDirection
    {
        get => _mergeDirection;
        set
        {
            if (SetProperty(ref _mergeDirection, value))
            {
                OnPropertyChanged(nameof(IsMergeAtoB));
                OnPropertyChanged(nameof(IsMergeBtoA));
                OnPropertyChanged(nameof(DirectionSummaryText));
            }
        }
    }

    /// <summary>「A → B」是不是当前选中的整理方式。</summary>
    public bool IsMergeAtoB
    {
        get => _mergeDirection == MergeDirection.AtoB;
        set
        {
            if (value)
            {
                MergeDirection = MergeDirection.AtoB;
            }
        }
    }

    /// <summary>「B → A」是不是当前选中的整理方式。</summary>
    public bool IsMergeBtoA
    {
        get => _mergeDirection == MergeDirection.BtoA;
        set
        {
            if (value)
            {
                MergeDirection = MergeDirection.BtoA;
            }
        }
    }

    /// <summary>
    /// 「整理方式：A → B（把 A 独有的文件并进 B，最终以 B 作为音效包）」。
    ///
    /// ⚠️ 必须写清「保留的是整个音效包」——
    /// 否则用户会以为这是在挑某一个文件。
    /// </summary>
    public string DirectionSummaryText => _mergeDirection == MergeDirection.AtoB
        ? $"整理方式：A → B —— 把 {SideA.Name} 独有的文件并进 {SideB.Name}，最终以 {SideB.Name} 这个音效包为准。"
        : $"整理方式：B → A —— 把 {SideB.Name} 独有的文件并进 {SideA.Name}，最终以 {SideA.Name} 这个音效包为准。";

    public string ComparisonTitleText
    {
        get => _comparisonTitleText;
        private set => SetProperty(ref _comparisonTitleText, value);
    }

    /// <summary>
    /// 「B 完全包含 A」—— 整个界面上最重要的一句话（需求 §一）。
    ///
    /// ⚠️ 必须带方向。旧界面上的「一侧被完全覆盖」用户看完不知道是谁覆盖谁，
    /// 而方向恰恰是他决定「删哪一个 / 往哪个方向合并」的唯一依据。
    /// </summary>
    public string RelationTitleText
    {
        get => _relationTitleText;
        private set => SetProperty(ref _relationTitleText, value);
    }

    /// <summary>关系卡片语义色键（Accent / Warn / Danger），冲突与部分重叠不再误用绿色。</summary>
    public string RelationAccentKey
    {
        get => _relationAccentKey;
        private set => SetProperty(ref _relationAccentKey, value);
    }

    /// <summary>「B 包含 A 中的全部文件，并额外拥有 12 个文件。」</summary>
    public string RelationExplanationText
    {
        get => _relationExplanationText;
        private set => SetProperty(ref _relationExplanationText, value);
    }

    /// <summary>
    /// 有文件还没算过 Hash 时的提醒（需求 §三）。
    ///
    /// 那些文件的内容是未知的，只能按【路径】判断归属 ——
    /// 不说清楚，用户会以为「A 独有 28 个」里的每一个都确认过在 B 里没有同样内容。
    /// </summary>
    public string CertaintyNoteText
    {
        get => _certaintyNoteText;
        private set => SetProperty(ref _certaintyNoteText, value);
    }

    public bool HasCertaintyNote
    {
        get => _hasCertaintyNote;
        private set => SetProperty(ref _hasCertaintyNote, value);
    }

    /// <summary>「文件完整度」这一段自动生成的结论（需求 §三）。</summary>
    public string CompletenessText
    {
        get => _completenessText;
        private set => SetProperty(ref _completenessText, value);
    }

    /// <summary>「文件完整度」这个标题（和 Core 里的写法保持同一份）。</summary>
    public string CompletenessTitleText => FolderRelation.CompletenessTitle;

    /// <summary>
    /// 「部分重叠」的提醒（需求 §十五）。
    ///
    /// 用户看到「共有 61 个重复」很容易以为删了只损失 61 个，
    /// 实际上【整个包】都会进回收站 —— 包括那些不重复的。
    /// </summary>
    public string OverlapWarningText
    {
        get => _overlapWarningText;
        private set => SetProperty(ref _overlapWarningText, value);
    }

    public bool HasOverlapWarning
    {
        get => _hasOverlapWarning;
        private set => SetProperty(ref _hasOverlapWarning, value);
    }

    /// <summary>「其中 N 个文件的音频信息还没读过」——必须说出来，不能装作一致。</summary>
    public string MetadataNoteText
    {
        get => _metadataNoteText;
        private set => SetProperty(ref _metadataNoteText, value);
    }

    public bool HasMetadataNote
    {
        get => _hasMetadataNote;
        private set => SetProperty(ref _hasMetadataNote, value);
    }

    public string ComparisonNoteText
    {
        get => _comparisonNoteText;
        private set => SetProperty(ref _comparisonNoteText, value);
    }

    /// <summary>
    /// 有内容冲突时，<b>为什么「合并之后删除源音效包」这件事做不了</b> —— 直接把原因说出来。
    ///
    /// ============================================================
    /// 【为什么必须由页面自己说出来，而不是等用户去点】
    /// ============================================================
    /// 「不能删源音效包」这个判断在合并预览窗口里（那个复选框是灰的），
    /// 用户是在【按下「开始整理」之后】才看到的。于是他的体验是：
    /// 「我明明只想留一个包，为什么那个框点不动？」—— 却看不到任何解释。
    ///
    /// 所以这句话提前写在页面上：先说清「有冲突、冲突是什么、
    /// 因此合并后暂时不能删源包」，再让用户决定要不要整理。
    ///
    /// ⚠️ 措辞必须和合并窗口里那一份【说的是同一件事】：
    /// 冲突 = 同一条相对路径上两边内容不同 ⇒ 源包里那一份在目标包里
    /// 没有对应物 ⇒ 删源包会连这些内容一起丢掉。
    /// </summary>
    public string ConflictBlockNoteText
    {
        get => _conflictBlockNoteText;
        private set => SetProperty(ref _conflictBlockNoteText, value);
    }

    /// <summary>要不要显示上面那句话（只有真的有内容冲突时才显示）。</summary>
    public bool HasConflictBlockNote
    {
        get => _hasConflictBlockNote;
        private set => SetProperty(ref _hasConflictBlockNote, value);
    }

    /// <summary>A 侧（自己的文件数、总大小、格式构成、打开文件夹、删除）。</summary>
    public PackageSideViewModel SideA { get; }

    /// <summary>B 侧。</summary>
    public PackageSideViewModel SideB { get; }

    /// <summary>
    /// 四个分类摘要行：相同文件 / A 独有 / B 独有 / 内容冲突（需求 §二）。
    ///
    /// ⚠️ 默认【不展开】—— 展开才造文件行对象，而且有上限。
    /// 一个包可以有几千个文件，四个分类一次性造出上万个界面对象
    /// 正是这个项目一直在避免的事。
    /// </summary>
    public ObservableCollection<DiffCategoryRow> Categories { get; } = [];

    /// <summary>选好了一对包，可以看明细 / 删除 / 合并。</summary>
    public bool HasComparison
    {
        get => _hasComparison;
        private set
        {
            if (SetProperty(ref _hasComparison, value))
            {
                OnPropertyChanged(nameof(CanStartDelete));
                OnPropertyChanged(nameof(CanMerge));
            }
        }
    }

    /// <summary>可以执行整包删除。</summary>
    public bool CanStartDelete => HasComparison && !IsBusy && !IsAnalyzing;

    /// <summary>
    /// 可以开始整理（需求 §四）。
    ///
    /// ⚠️ 只要比出了一个非空的差异就能整理 —— 哪怕只有冲突。
    /// 但「开始整理」按下去只是打开【预览窗口】，真正的复制还要用户再确认一次。
    /// </summary>
    public bool CanMerge =>
        HasComparison && !_comparison.IsEmpty && !IsBusy && !IsAnalyzing && !IsFileMoveInProgress;

    /// <summary>A 包目录（合并和打开文件夹都用它）。</summary>
    public string PackagePathA => _comparison.PackageA.PackagePath;

    /// <summary>B 包目录。</summary>
    public string PackagePathB => _comparison.PackageB.PackagePath;

    public string DeleteStatusText
    {
        get => _deleteStatusText;
        private set => SetProperty(ref _deleteStatusText, value);
    }

    /// <summary>合并做完之后的一句话结果。</summary>
    public string MergeStatusText
    {
        get => _mergeStatusText;
        private set => SetProperty(ref _mergeStatusText, value);
    }

    /// <summary>
    /// 一次整包删除【已经执行完】之后触发，带的是 Core 返回的真实结果。
    ///
    /// 存在的理由只有一个：删掉一个包之后，它的父目录可能也空了。
    /// 那件事属于「空文件夹清理」的地盘，本类不该越界去改别人的列表 ——
    /// 所以只把结果广播出去，由持有空文件夹列表的那一层决定怎么处理。
    /// </summary>
    public event EventHandler<PackageCleanupResult>? PackagesDeleted;

    // ================================================================
    // 分页导航
    // ================================================================

    public void FirstPackagePage() => GoToPackagePage(1);

    public void PreviousPackagePage() => GoToPackagePage(_packagePage - 1);

    public void NextPackagePage() => GoToPackagePage(_packagePage + 1);

    public void LastPackagePage() => GoToPackagePage(TotalPages(_filteredPackages.Count, _pageSize));

    public void FirstPairPage() => GoToPairPage(1);

    public void PreviousPairPage() => GoToPairPage(_pairPage - 1);

    public void NextPairPage() => GoToPairPage(_pairPage + 1);

    public void LastPairPage() => GoToPairPage(TotalPages(_filteredPairs.Count, _pageSize));

    private void GoToPackagePage(int page)
    {
        var target = Math.Clamp(page, 1, Math.Max(TotalPages(_filteredPackages.Count, _pageSize), 1));

        if (target == _packagePage)
        {
            return;
        }

        _packagePage = target;
        FillPackagePage();
    }

    private void GoToPairPage(int page)
    {
        var target = Math.Clamp(page, 1, Math.Max(TotalPages(_filteredPairs.Count, _pageSize), 1));

        if (target == _pairPage)
        {
            return;
        }

        _pairPage = target;
        FillPairPage();
    }

    // ================================================================
    // 整包删除（需求 §十四 / §十五）
    // ================================================================

    /// <summary>
    /// 算一份「删除某一侧整个音效包」的计划给确认窗口看。
    ///
    /// ⚠️ 纯只读：不删任何东西，也不写数据库。用户取消的话这份计划直接被丢掉。
    ///
    /// 需求 §十五 要求确认窗口说清【真实影响】：不只是「这个包多大」，
    /// 还要说「和对方包共有多少重复文件」—— 因为用户很容易以为
    /// 「删掉的只是那些重复的」，实际上整个文件夹都会走。
    /// </summary>
    /// <param name="side">要删哪一侧（A 或 B）。</param>
    public PackageDeletePlan BuildDeletePlan(PackageSideViewModel side)
    {
        ArgumentNullException.ThrowIfNull(side);

        if (!HasComparison || !side.HasPath)
        {
            return new PackageDeletePlan([], 0, 0, 0);
        }

        var other = ReferenceEquals(side, SideA) ? SideB : SideA;

        var entry = new PackageDeleteEntry(
            SideLabel: side.SideLabel,
            SideTitle: side.Title,
            Name: side.Name,
            FullPath: side.FullPath,
            FileCount: side.FileCount,
            HashedFileCount: side.HashedFileCount,
            TotalSize: side.TotalSize,
            PartnerTitle: other.Title,
            PartnerName: other.Name,
            SharedFileCount: SharedFileCount,
            SharedBytes: SharedBytes);

        return new PackageDeletePlan(
            Entries: [entry],
            TotalPackages: 1,
            TotalFiles: side.FileCount,
            TotalBytes: side.TotalSize);
    }

    /// <summary>
    /// 真正执行整包删除。
    ///
    /// 只有在用户于确认窗口里亲手按下「删除整个音效包 A / B」之后才会被调用。
    /// 传进来的是【确认窗口上那份计划】，所以执行的和用户看到的是同一批包。
    /// </summary>
    public async Task<PackageCleanupResult> DeletePackageAsync(PackageDeletePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (plan.IsEmpty)
        {
            return new PackageCleanupResult(string.Empty, false, [], []);
        }

        IsBusy = true;
        DeleteStatusText = "正在删除音效包…";

        PackageCleanupResult result;

        try
        {
            var request = new PackageCleanupRequest(
                Packages: [.. plan.Entries.Select(entry => new PackageCleanupItem(
                    PackagePath: entry.FullPath,
                    Name: entry.Name,
                    FileCount: entry.FileCount,
                    TotalSize: entry.TotalSize))],

                // 已注册的音频库根目录【永远不许删】。
                // 音频直接放在库根目录下时，按「包 = 直接父目录」的规则
                // 那个库根目录本身就是「一个包」—— 用户很可能以为在删一个子文件夹。
                ProtectedRoots: [.. _services.Libraries.GetLibraries().Select(library => library.RootPath)]);

            result = await _services.PackageCleanup.ExecuteAsync(request);
        }
        catch (Exception exception)
        {
            DeleteStatusText = $"删除失败：{exception.Message}";
            throw;
        }
        finally
        {
            IsBusy = false;
        }

        // 包没了，之前的分析结果就过期了 —— 必须重算，否则用户会看到
        // 一个已经不存在的包，点删除只会得到「文件夹已经不存在」。
        //
        // ⚠️ 顺序不能反：重算必须在 IsBusy 回到 false 之后。
        // AnalyzeAsync 自己会看 CanAnalyze（= !IsBusy），
        // 在忙碌状态里调它会被直接挡掉 —— 于是界面留着一条已死的包对。
        await AnalyzeAsync();

        // AnalyzeAsync 会重置选择（进而清空状态文字），所以这句话必须写在它【之后】。
        DeleteStatusText = result.NothingHappened
            ? "没有删除任何东西。"
            : $"已删除 {result.DeletedPackages} 个音效包（{result.DeletedFiles} 个文件 / "
              + $"{result.DeletedDirectories} 个目录）。已记入「本次清理回收站」（批次 {Shorten(result.BatchId)}）。";

        PackagesDeleted?.Invoke(this, result);

        return result;
    }

    private static string Shorten(string batchId) =>
        string.IsNullOrEmpty(batchId) ? "—" : batchId.Length <= 8 ? batchId : batchId[..8];

    // ================================================================
    // 合并音效包（需求 §四–§八）
    // ================================================================

    /// <summary>
    /// 造一个「合并音效包」窗口的视图模型。
    ///
    /// ============================================================
    /// 【为什么由这里造，而不是让代码后置直接去拿服务】
    /// ============================================================
    /// 代码后置只该做「事件转发 + 弹窗」，不该知道 <c>AppServices</c> 里
    /// 有哪些服务。让它拿到路径和方向、由这里把服务接上，
    /// 换服务实现的时候界面一行都不用改。
    ///
    /// ⚠️ 这里【只造视图模型】。它不会复制、不会删除、不会写数据库 ——
    /// 窗口打开之后第一件事是「算一份计划给用户看」。
    /// </summary>
    /// <param name="direction">整理方向（用户在「整理方式」里选的那一个）。</param>
    public MergeWindowViewModel CreateMergeViewModel(MergeDirection direction)
    {
        if (!HasComparison)
        {
            throw new InvalidOperationException("还没有选中要整理的一对音效包。");
        }

        return new MergeWindowViewModel(_services.Merge, PackagePathA, PackagePathB, direction);
    }

    /// <summary>
    /// 按当前选中的「整理方式」造合并窗口的视图模型。
    ///
    /// 界面上的「开始整理」按的就是这一个 —— 方向在页面上已经选过了，
    /// 不需要用户在预览窗口里再选一次。
    /// </summary>
    public MergeWindowViewModel CreateMergeViewModel() => CreateMergeViewModel(_mergeDirection);

    /// <summary>
    /// 合并做完之后刷新界面。
    ///
    /// ============================================================
    /// 【必须重新分析，不能只在本地改数字】
    /// ============================================================
    /// 合并会真的往目标包里写文件、并且登记进数据库。于是：
    ///   · 包对关系可能变了（两边一样了 → 这一对从「有重复」里消失）；
    ///   · 文件数、总大小、四个分类的数字全都变了。
    /// 在本地把那几个数字改一改，迟早会和数据库对不上 ——
    /// 那时候界面上写的东西就是假的。
    ///
    /// ⚠️ 顺序不能反：<see cref="AnalyzeAsync"/> 会重置选择、清空对比，
    /// 所以结果文字必须写在它【之后】。
    /// </summary>
    /// <param name="message">要显示给用户的结果。</param>
    public async Task RefreshAfterMergeAsync(string message)
    {
        var pathA = _comparison.PackageA.PackagePath;
        var pathB = _comparison.PackageB.PackagePath;

        await AnalyzeAsync();

        if (pathA.Length > 0 && pathB.Length > 0)
        {
            // 合并之后这一对可能已经不再是「有重复关系的一对」了
            // （两边完全一样时它就从分析结果里消失了）—— 那就不选，
            // 界面会如实显示「还没有选择要对比的一对音效包」。
            await SelectPairAsync(pathA, pathB);
        }

        MergeStatusText = message;
    }

    // ================================================================
    // 内部
    // ================================================================

    private void ResetSelection()
    {
        _selectedPackage = null;
        _selectedPartner = null;
        _selectedPair = null;

        OnPropertyChanged(nameof(SelectedPackage));
        OnPropertyChanged(nameof(SelectedPartner));
        OnPropertyChanged(nameof(SelectedPair));

        _partnerPairs.Clear();
        Partners.Clear();
        OnPropertyChanged(nameof(PartnerHeaderText));

        ClearComparison();
    }

    private void ApplyFilter()
    {
        _filteredPackages.Clear();
        _filteredPairs.Clear();

        var needle = _filterText?.Trim() ?? string.Empty;

        foreach (var package in _analysis.Packages)
        {
            if (Matches(package.Name, package.PackagePath, needle))
            {
                _filteredPackages.Add(package);
            }
        }

        foreach (var pair in _analysis.Pairs)
        {
            if (Matches(pair.NameA, pair.PackagePathA, needle)
                || Matches(pair.NameB, pair.PackagePathB, needle))
            {
                _filteredPairs.Add(pair);
            }
        }

        _packagePage = 1;
        _pairPage = 1;

        OnPropertyChanged(nameof(VisiblePackageCount));
        OnPropertyChanged(nameof(VisiblePairCount));

        FillPackagePage();
        FillPairPage();
    }

    private static bool Matches(string name, string path, string needle) =>
        needle.Length == 0
        || name.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || path.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>刷新当前页（页大小变了之后用）。</summary>
    private void RefreshCurrentPage()
    {
        FillPackagePage();
        FillPairPage();
    }

    /// <summary>
    /// 只把【当前这一页】的包变成界面行对象。
    ///
    /// 这是「12,952 个包对不会一次性变成 UI 数据」的落点：
    /// 过滤后仍然只取 [skip, skip+PageSize) 这一段。
    /// </summary>
    private void FillPackagePage()
    {
        Packages.Clear();

        foreach (var package in Page(_filteredPackages, _packagePage))
        {
            Packages.Add(new SoundPackageRow(package));
        }

        OnPropertyChanged(nameof(PackagePageText));
        OnPropertyChanged(nameof(CanGoToPreviousPackagePage));
        OnPropertyChanged(nameof(CanGoToNextPackagePage));
    }

    private void FillPairPage()
    {
        Pairs.Clear();

        foreach (var pair in Page(_filteredPairs, _pairPage))
        {
            Pairs.Add(new PackagePairRow(pair));
        }

        OnPropertyChanged(nameof(PairPageText));
        OnPropertyChanged(nameof(CanGoToPreviousPairPage));
        OnPropertyChanged(nameof(CanGoToNextPairPage));
    }

    private IEnumerable<T> Page<T>(List<T> source, int page)
    {
        var skip = (page - 1) * _pageSize;

        if (skip >= source.Count)
        {
            yield break;
        }

        var take = Math.Min(_pageSize, source.Count - skip);

        for (var index = 0; index < take; index++)
        {
            yield return source[skip + index];
        }
    }

    private static int TotalPages(int count, int pageSize) =>
        count == 0 ? 1 : (int)Math.Ceiling(count / (double)pageSize);

    private string BuildPageText(int page, int total) =>
        total == 0
            ? "第 0 / 0 页"
            : $"第 {page} / {TotalPages(total, _pageSize)} 页 · 共 {total:N0} 行";

    private void LoadPartners()
    {
        _partnerPairs.Clear();
        Partners.Clear();
        _selectedPartner = null;

        OnPropertyChanged(nameof(SelectedPartner));

        if (_selectedPackage is not null)
        {
            // 一个包最多 106 个对手（真实数据），不需要分页。
            _partnerPairs.AddRange(_analysis.PairsFor(_selectedPackage.PackagePath));

            foreach (var pair in _partnerPairs)
            {
                Partners.Add(new PackagePairRow(pair));
            }
        }

        OnPropertyChanged(nameof(PartnerHeaderText));
    }

    /// <summary>
    /// 读某一对包的【完整差异】（相同 / A 独有 / B 独有 / 内容冲突）。
    ///
    /// ============================================================
    /// 【为什么不是「读重复明细」】
    /// ============================================================
    /// 旧的对照只读【两边共有的重复文件】—— 于是「A 独有」「B 独有」
    /// 「内容冲突」这三类在界面上根本不存在，用户看到的只有一句话
    /// 「一侧被完全覆盖」，连是谁覆盖谁都不知道。
    ///
    /// 现在读的是整个文件夹的差异。选择行的时候是「即发即忘」地调它
    /// （用户点一下不该等），但方法本身是 public 的：测试需要能 await 它，
    /// 否则「选中一行 → 明细出来了」这条路径就只能靠赌时间。
    /// </summary>
    public async Task LoadComparisonForPairAsync(SoundPackagePair? pair)
    {
        if (pair is null)
        {
            ClearComparison();
            return;
        }

        try
        {
            var comparison = await _services.PackagePairs.GetFolderComparisonAsync(
                pair.PackagePathA,
                pair.PackagePathB);

            ApplyComparison(comparison);
        }
        catch (Exception exception)
        {
            ClearComparison();
            ComparisonTitleText = $"读取对比结果失败：{exception.Message}";
        }
    }

    private void ApplyComparison(FolderComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);

        _comparison = comparison;

        SideA.Load(comparison.PackageA);
        SideB.Load(comparison.PackageB);

        ComparisonTitleText = $"{comparison.PackageA.Name}  ⟷  {comparison.PackageB.Name}";

        // ---------- 结论：谁包含谁（需求 §一） ----------
        var relation = comparison.Relation;

        RelationTitleText = relation.Title;
        RelationAccentKey = relation.ConflictCount > 0
            ? "Danger"
            : relation.Kind == FolderRelationKind.Differ
                ? "Warn"
                : "Accent";
        RelationExplanationText = relation.Explanation;
        CertaintyNoteText = relation.CertaintyNote;
        HasCertaintyNote = CertaintyNoteText.Length > 0;

        // ---------- 文件完整度（需求 §三） ----------
        CompletenessText = relation.CompletenessConclusion;

        // ---------- 第三部分：四个数字各说各的（需求 §二） ----------
        SummaryLineText =
            $"完全相同 {comparison.IdenticalCount:N0} 个 ／ A 独有 {comparison.OnlyInACount:N0} 个 ／ "
            + $"B 独有 {comparison.OnlyInBCount:N0} 个 ／ 内容冲突 {comparison.ConflictCount:N0} 个";

        // ⚠️ 换了一对包就把详情收起来 —— 默认永远只显示「关系」，
        //    要看具体文件必须用户自己再点一次「查看详情」。
        ShowDetails = false;

        RebuildCategories(comparison);

        // ---------- 删除整个包的提醒 ----------
        // 只有真的存在「只在一侧」的文件时才说 —— 两边完全一致时这句话是废话。
        if (comparison.OnlyInACount > 0 || comparison.OnlyInBCount > 0)
        {
            HasOverlapWarning = true;
            OverlapWarningText =
                "⚠️ 删除的是【整个音效包文件夹】，不只是重复的那些："
                + $"{comparison.PackageA.Name} 里有 {comparison.OnlyInACount:N0} 个、"
                + $"{comparison.PackageB.Name} 里有 {comparison.OnlyInBCount:N0} 个文件只存在于自己那一边 —— "
                + "删掉哪一侧，那些文件就会跟着一起进回收站。";
        }
        else
        {
            HasOverlapWarning = false;
            OverlapWarningText = string.Empty;
        }

        // ---------- 音频信息还没读过（需求 §九：不许装作一致） ----------
        var unread = CountFilesWithUnreadMetadata(comparison);

        if (unread > 0)
        {
            HasMetadataNote = true;
            MetadataNoteText =
                $"其中 {unread:N0} 个文件的音频信息【未读取】—— 这只代表程序还没读过它们的文件头，"
                + "不代表两边属性相同。点主界面的「补读音频信息」之后这里才会有确定结论。";
        }
        else
        {
            HasMetadataNote = false;
            MetadataNoteText = string.Empty;
        }

        ComparisonNoteText = BuildComparisonNote(comparison);

        // ---------- 有冲突时，提前说清「为什么合并后不能删源包」 ----------
        if (comparison.ConflictCount > 0)
        {
            HasConflictBlockNote = true;
            ConflictBlockNoteText =
                $"存在 {comparison.ConflictCount:N0} 个内容冲突（同一条相对路径上两边内容不同），"
                + "因此为了防止误删，合并之后【暂时不能删除源音效包】—— "
                + "源包里那些版本的对应物在目标包里并不存在，删掉它们就等于把那些内容一起送走。"
                + "要处理这些具体文件（保留哪一份），请到「精确重复」页面。";
        }
        else
        {
            HasConflictBlockNote = false;
            ConflictBlockNoteText = string.Empty;
        }

        HasComparison = true;

        // HasComparison 已经是 true 时 SetProperty 不会触发通知，
        // 但「能不能合并」依赖的是【这一次】算出来的差异是不是空的 ——
        // 换了一对包之后它可能从「能合」变成「没什么可合」，所以必须显式说一次。
        OnPropertyChanged(nameof(CanMerge));
        OnPropertyChanged(nameof(HasDetails));
        OnPropertyChanged(nameof(PackagePathA));
        OnPropertyChanged(nameof(PackagePathB));
        OnPropertyChanged(nameof(DirectionSummaryText));
    }

    /// <summary>
    /// 造四个分类摘要行（需求 §二）。
    ///
    /// ⚠️ 只造摘要行，不造文件行 —— 文件行要等用户点开某一类才造，
    /// 而且有上限（见 <see cref="DiffCategoryRow.MaxRows"/>）。
    /// </summary>
    private void RebuildCategories(FolderComparison comparison)
    {
        Categories.Clear();

        var pathA = comparison.PackageA.PackagePath;
        var pathB = comparison.PackageB.PackagePath;

        // 顺序是固定的：相同 → A 独有 → B 独有 → 冲突。
        // 冲突放最后是刻意的 —— 它是唯一需要用户动手的一类。
        Categories.Add(new DiffCategoryRow(DiffCategory.Identical, comparison.IdenticalEntries, pathA, pathB));
        Categories.Add(new DiffCategoryRow(DiffCategory.OnlyInA, comparison.OnlyInAEntries, pathA, pathB));
        Categories.Add(new DiffCategoryRow(DiffCategory.OnlyInB, comparison.OnlyInBEntries, pathA, pathB));
        Categories.Add(new DiffCategoryRow(DiffCategory.Conflict, comparison.ConflictEntries, pathA, pathB));
    }

    private static int CountFilesWithUnreadMetadata(FolderComparison comparison)
    {
        var count = 0;

        foreach (var category in AllCategories)
        {
            foreach (var entry in comparison.Entries(category))
            {
                if ((entry.A is { Attributes.IsEmpty: true }) || (entry.B is { Attributes.IsEmpty: true }))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static readonly DiffCategory[] AllCategories =
    [
        DiffCategory.Identical,
        DiffCategory.OnlyInA,
        DiffCategory.OnlyInB,
        DiffCategory.Conflict,
    ];

    private static string BuildComparisonNote(FolderComparison comparison)
    {
        var parts = new List<string>
        {
            "配对依据是 SHA-256（不是文件名）：内容相同但名字不同的文件也会被正确配成一对。",
        };

        var renamed = 0;

        foreach (var entry in comparison.IdenticalEntries)
        {
            if (entry.PathsDiffer)
            {
                renamed++;
            }
        }

        if (renamed > 0)
        {
            parts.Add($"其中 {renamed:N0} 个文件的路径不同、内容完全相同 —— 它们算「重复文件」，不算「冲突」。");
        }

        if (comparison.UnanalyzedCountA > 0 || comparison.UnanalyzedCountB > 0)
        {
            parts.Add("还有一部分文件没算过 Hash，它们只能按路径判断归属。");
        }

        if (comparison.Truncated)
        {
            parts.Add("文件太多，两边的清单都被截断到上限了 —— 上面的数字是【已读到的部分】，不是全部。");
        }

        return string.Join(" ", parts);
    }

    private void ClearComparison()
    {
        SideA.Clear();
        SideB.Clear();

        _comparison = FolderComparison.Empty;

        Categories.Clear();

        HasComparison = false;
        HasOverlapWarning = false;
        HasMetadataNote = false;
        HasCertaintyNote = false;
        HasConflictBlockNote = false;

        ShowDetails = false;

        OverlapWarningText = string.Empty;
        MetadataNoteText = string.Empty;
        CertaintyNoteText = string.Empty;
        ComparisonNoteText = string.Empty;
        ConflictBlockNoteText = string.Empty;
        SummaryLineText = string.Empty;
        RelationTitleText = string.Empty;
        RelationAccentKey = "Accent";
        RelationExplanationText = string.Empty;
        CompletenessText = string.Empty;
        ComparisonTitleText = "还没有选择要对比的一对音效包。";
        DeleteStatusText = string.Empty;
        MergeStatusText = string.Empty;
    }

    /// <summary>
    /// 当前这一对包【内容相同】的文件数。
    ///
    /// ⚠️ 这是「两边重复的量」，不是包自己的规模 —— 两者必须分开显示（需求 §三）。
    /// </summary>
    private int SharedFileCount => _comparison.IdenticalCount;

    /// <summary>这些重复文件的字节数（单边，不含副本）。</summary>
    private long SharedBytes => _comparison.IdenticalBytes;
}
