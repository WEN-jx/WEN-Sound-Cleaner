using System.Collections.ObjectModel;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.Core.Directories;
using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>空文件夹列表里的一行。</summary>
public sealed class EmptyFolderRowViewModel : ObservableObject
{
    private bool _isSelected;

    /// <param name="folder">空文件夹。</param>
    public EmptyFolderRowViewModel(EmptyFolder folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        Folder = folder;
    }

    /// <summary>底层的空文件夹。</summary>
    public EmptyFolder Folder { get; }

    /// <summary>用户勾选了这个空目录。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>目录名。</summary>
    public string Name => Folder.Name;

    /// <summary>完整路径。</summary>
    public string FullPath => Folder.FullPath;
}

/// <summary>
/// 「音效包清理」标签页的视图模型。
///
/// ============================================================
/// 【这个面板上有两块，它们之间没有关系】
/// ============================================================
///   1. <see cref="Packages"/> —— 「音效包重复清理」（Stage 9.1 重做的部分）
///      数据来自【精确重复】已经算好的 Hash：精确重复 → 文件对 → 按父文件夹聚合成包对。
///      ⚠️ 它【不扫描磁盘、不重算 Hash】。A / B 是算出来的结果，不是用户输入的参数。
///
///   2. 空文件夹清理（Stage 9 原有功能，【保留不改】）
///      它不读 Files 表、不算 Hash、和音效包毫无关系 ——
///      只走一遍目录树，看哪些目录里什么都没有。
///
/// ============================================================
/// 【已经删掉的东西：旧版「A / B 各扫一个文件夹」】
/// ============================================================
/// 旧设计让用户先给「音效库 A」和「音效库 B」各选一个文件夹、各自扫描一遍，
/// 再在扫描结果里找重复。那个设计是反的 ——
/// 它等于要求用户先猜「哪两个目录可能重复」，而用户根本不知道要找什么。
/// 现在的链路是单向的、不需要用户提供任何 A / B：
///
///     扫描 → 算 Hash → 精确重复 → 文件对 → 包对 → 界面
///
/// 本类里【没有任何一行】会去扫目录或算 Hash。
/// </summary>
public sealed class Stage9ViewModel : ObservableObject
{
    private readonly AppServices _services;

    private bool _isBusy;

    /// <summary>R2：主界面正在执行一次文件移动。</summary>
    private bool _isFileMoveInProgress;

    // ---------- 空文件夹部分 ----------
    private string _emptyRootPath = string.Empty;
    private string _emptyStatusText = "还没有扫描。";
    private bool _isScanningEmptyFolders;
    private string _emptyProgressText = string.Empty;

    /// <summary>
    /// 当前这次空文件夹扫描的取消源。没有扫描在跑时是 null。
    ///
    /// 需求 §7 要求界面上必须有「取消扫描」。扫描是【流式】的
    /// （见 <see cref="EmptyFolderScanner"/>），循环每转一圈都会看一次 token，
    /// 所以取消能在一瞬间生效，并且返回的是【已经扫到的部分结果】而不是异常。
    /// </summary>
    private CancellationTokenSource? _emptyScanCancellation;

    /// <param name="services">服务组合根。</param>
    public Stage9ViewModel(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;

        Packages = new PackagePairViewModel(services);

        // 两块功能共用同一个 SQLite 文件。用户完全可能一边删包、一边清空文件夹 ——
        // 两边同时写库会撞上「database is locked」。
        // 所以只要有一块在忙，另一块的按钮就一起灰掉：宁可让用户等，
        // 也不要让他看到一个「点了报错」的按钮。
        Packages.PropertyChanged += OnPackagesPropertyChanged;

        // 删掉一个包之后，它的父目录可能也空了（需求 §11–§12）。
        // 那件事属于「空文件夹清理」的地盘 —— 只加进列表、只提示，【绝不自动删】。
        // 由这里订阅、而不是让删包逻辑直接改别人的列表：
        // 删包只负责删包，它不该知道「空文件夹列表」这个东西存在。
        Packages.PackagesDeleted += OnPackagesDeleted;
    }

    /// <summary>
    /// 「音效包重复清理」面板（Stage 9.1 的主功能）。
    ///
    /// 它自己管自己的忙碌状态和进度；本类只借用它的 <c>IsBusy</c> 来防止并发写库。
    /// </summary>
    public PackagePairViewModel Packages { get; }

    /// <summary>有任何 Stage 9 的操作在跑（分析 / 删包 / 扫描空文件夹 / 清理）。</summary>
    public bool IsBusy => _isBusy || Packages.IsBusy;

    private void OnPackagesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PackagePairViewModel.IsBusy))
        {
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanScanEmptyFolders));
            OnPropertyChanged(nameof(CanCleanEmptyFolders));
        }
    }

    private void OnPackagesDeleted(object? sender, PackageCleanupResult result)
    {
        if (result is not null)
        {
            AddNewlyEmptyParents(result.NewlyEmptyParents);
        }
    }

    // ================================================================
    // 空文件夹清理（需求 §7–§14）
    //
    // 【独立模块】它不读 Files 表、不算 Hash、和音效包毫无关系。
    // 用户在这里看到的就是「这个文件夹下有哪些目录是空的」。
    // ================================================================

    /// <summary>空文件夹扫描的根目录。</summary>
    public string EmptyRootPath
    {
        get => _emptyRootPath;
        set
        {
            if (SetProperty(ref _emptyRootPath, value))
            {
                OnPropertyChanged(nameof(HasEmptyRootPath));
                OnPropertyChanged(nameof(CanScanEmptyFolders));
            }
        }
    }

    /// <summary>选过根目录了。</summary>
    public bool HasEmptyRootPath => !string.IsNullOrWhiteSpace(EmptyRootPath);

    /// <summary>
    /// 用户换了一个根目录。
    ///
    /// 换目录时【必须清空上一轮的列表】—— 否则列表里会混着两个不同
    /// 根目录下的结果，用户勾选「清理」时就会按旧根目录去判保护、
    /// 按新根目录去删，两边对不上。
    ///
    /// 这个方法存在的意义是：让代码后置只做「把选到的路径交出去」，
    /// 而不用自己去改状态（状态该由视图模型自己维护）。
    /// </summary>
    public void SetEmptyRoot(string rootPath)
    {
        EmptyRootPath = rootPath;
        EmptyFolders.Clear();
        NotifyEmptySelectionChanged();
        EmptyProgressText = string.Empty;
        EmptyStatusText = "还没有扫描。";
    }

    /// <summary>发现的空文件夹。</summary>
    public ObservableCollection<EmptyFolderRowViewModel> EmptyFolders { get; } = [];

    /// <summary>状态文字（「已检查目录：125,830 / 发现空文件夹：327」）。</summary>
    public string EmptyStatusText
    {
        get => _emptyStatusText;
        private set => SetProperty(ref _emptyStatusText, value);
    }

    /// <summary>扫描过程中的实时进度文字。</summary>
    public string EmptyProgressText
    {
        get => _emptyProgressText;
        private set => SetProperty(ref _emptyProgressText, value);
    }

    /// <summary>正在扫描空文件夹。</summary>
    public bool IsScanningEmptyFolders
    {
        get => _isScanningEmptyFolders;
        private set
        {
            if (SetProperty(ref _isScanningEmptyFolders, value))
            {
                OnPropertyChanged(nameof(CanScanEmptyFolders));
                OnPropertyChanged(nameof(CanCleanEmptyFolders));
                OnPropertyChanged(nameof(CanCancelEmptyFolderScan));
            }
        }
    }

    /// <summary>可以开始扫描空文件夹。</summary>
    public bool CanScanEmptyFolders => !IsBusy && !IsScanningEmptyFolders && HasEmptyRootPath;

    /// <summary>
    /// 可以取消正在跑的空文件夹扫描（需求 §7）。
    ///
    /// 只在扫描期间为真 —— 没在扫的时候按钮是灰的，
    /// 这样用户不会对着一个点了没反应的按钮犯嘀咕。
    /// </summary>
    public bool CanCancelEmptyFolderScan => IsScanningEmptyFolders;

    /// <summary>
    /// 取消正在跑的空文件夹扫描。
    ///
    /// 取消【不会】让已经扫到的结果消失：扫描会带着部分结果正常返回，
    /// 状态文字里会写明「已取消，下面是已经扫到的部分结果」。
    /// 它也不动磁盘上的任何东西 —— 扫描本来就是只读的。
    /// </summary>
    public void CancelEmptyFolderScan()
    {
        var cancellation = _emptyScanCancellation;

        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 扫描刚好在这一瞬间结束了（源已经释放）。取消一个已经结束的扫描
            // 没有任何意义，也不该报错。
        }
    }

    /// <summary>勾选了多少个空文件夹。</summary>
    public int SelectedEmptyFolderCount => EmptyFolders.Count(row => row.IsSelected);

    /// <summary>
    /// R2：主界面正在执行一次文件移动。
    ///
    /// 移动会独占 Core 的操作闸门（见 <c>FileMoveWorkflow</c>），
    /// 所以移动期间「清理空文件夹」不能开始 —— 这里把按钮灰掉，
    /// 真正的拒绝仍然由 Core 的闸门做。
    ///
    /// ⚠️ 只挡【清理】这个会动文件的操作；「扫描空文件夹」是只读的，不挡
    ///    （R1 需求 §三.7：不得扩大锁的范围去阻塞无关只读操作）。
    /// </summary>
    public bool IsFileMoveInProgress
    {
        get => _isFileMoveInProgress;
        set
        {
            if (SetProperty(ref _isFileMoveInProgress, value))
            {
                OnPropertyChanged(nameof(CanCleanEmptyFolders));

                // 「合并音效包」也住在 Stage 9 面板里，同样得跟着灰掉。
                Packages.IsFileMoveInProgress = value;
            }
        }
    }

    /// <summary>可以清理选中的空文件夹。</summary>
    public bool CanCleanEmptyFolders =>
        !IsBusy && !IsScanningEmptyFolders && SelectedEmptyFolderCount > 0 && !IsFileMoveInProgress;

    /// <summary>「发现：327 个 · 已勾选：12 个」。</summary>
    public string EmptySummaryText => EmptyFolders.Count == 0
        ? "还没有发现空文件夹。"
        : $"发现：{EmptyFolders.Count} 个 · 已勾选：{SelectedEmptyFolderCount} 个";

    /// <summary>刷新「已勾选」相关的汇总（勾选变化后由界面调用）。</summary>
    public void NotifyEmptySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedEmptyFolderCount));
        OnPropertyChanged(nameof(EmptySummaryText));
        OnPropertyChanged(nameof(CanCleanEmptyFolders));
    }

    /// <summary>
    /// 扫描空文件夹。
    ///
    /// ============================================================
    /// 【它和音频扫描是完全两件事】
    /// ============================================================
    /// 本方法【不读数据库、不算 Hash、不碰 Files 表】。
    /// 它只是走一遍目录树，看哪些目录里什么都没有。
    ///
    /// 空文件夹的定义（需求 §8）：【没有任何文件】且【没有任何子目录】。
    /// 「只有隐藏文件」的目录【不算】空 —— 枚举时不按属性过滤，
    /// 否则会把用户特意放的 .gitkeep / 素材说明误判成垃圾。
    ///
    /// 流式、可取消、有进度。无权限的目录会被跳过并计数，
    /// 【不会】让整个扫描失败（需求 §15、§16）。
    /// </summary>
    public async Task ScanEmptyFoldersAsync(CancellationToken cancellationToken = default)
    {
        if (!CanScanEmptyFolders)
        {
            return;
        }

        // 用 linked 是为了让【两个来源】都能停：界面上的「取消扫描」按钮，
        // 以及调用方自己带进来的 token（测试就是这么用的）。
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _emptyScanCancellation = cancellation;

        IsScanningEmptyFolders = true;
        EmptyFolders.Clear();
        NotifyEmptySelectionChanged();
        EmptyProgressText = "正在检查目录…";
        EmptyStatusText = "正在扫描…";

        var progress = new Progress<EmptyFolderScanProgress>(OnEmptyFolderScanProgress);

        try
        {
            var result = await _services.EmptyFolders.ScanAsync(
                new EmptyFolderScanRequest(EmptyRootPath),
                progress,
                cancellation.Token);

            foreach (var folder in result.Folders)
            {
                EmptyFolders.Add(new EmptyFolderRowViewModel(folder));
            }

            NotifyEmptySelectionChanged();

            // 需求 §16 要求最终报告三个数：检查目录 / 空文件夹 / 跳过目录。
            var skipped = result.SkippedDirectories > 0
                ? $" · 跳过 {result.SkippedDirectories} 个（没有权限或读不到）"
                : string.Empty;

            var cancelled = result.Cancelled ? "（已取消，下面是已经扫到的部分结果）" : string.Empty;

            EmptyStatusText =
                $"已检查目录：{result.ScannedDirectories:N0} · 发现空文件夹：{result.Folders.Count:N0}{skipped}{cancelled}";

            EmptyProgressText = string.Empty;
        }
        catch (Exception exception)
        {
            EmptyStatusText = $"扫描失败：{exception.Message}";
            EmptyProgressText = string.Empty;
        }
        finally
        {
            // 先摘掉引用再置状态：这样「扫描结束」之后任何一次 Cancel 都只是空操作，
            // 不会撞上一个已经释放掉的取消源。
            _emptyScanCancellation = null;
            IsScanningEmptyFolders = false;
        }
    }

    private void OnEmptyFolderScanProgress(EmptyFolderScanProgress progress)
    {
        EmptyProgressText =
            $"已检查目录：{progress.ScannedDirectories:N0} · 发现空文件夹：{progress.EmptyFolders:N0}"
            + (progress.SkippedDirectories > 0 ? $" · 跳过：{progress.SkippedDirectories:N0}" : string.Empty);
    }

    /// <summary>
    /// 清理勾选的空文件夹。
    ///
    /// 根目录保护（需求 §13）由 Core 的 <see cref="EmptyFolderGuard"/> 在真正动手前
    /// 【逐个】再判一次 —— 扫描时挡过一次，这里再挡一次是刻意的：
    /// 列表可能来自上一轮扫描，也可能被别处拼出来。
    /// </summary>
    public async Task<EmptyFolderCleanupResult> CleanEmptyFoldersAsync()
    {
        var selected = EmptyFolders
            .Where(row => row.IsSelected)
            .Select(row => row.Folder)
            .ToList();

        if (selected.Count == 0)
        {
            return new EmptyFolderCleanupResult(string.Empty, false, [], []);
        }

        if (IsFileMoveInProgress)
        {
            // R2：移动正在进行 —— 一个目录都不动。
            // Core 的闸门也会拒绝这次调用，这里只是让用户看到一句明确的话。
            EmptyStatusText = "正在移动文件，请等这次移动结束后再清理空文件夹。";
            return new EmptyFolderCleanupResult(string.Empty, false, [], []);
        }

        _isBusy = true;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanScanEmptyFolders));
        OnPropertyChanged(nameof(CanCleanEmptyFolders));

        EmptyStatusText = "正在清理空文件夹…";

        var progress = new Progress<EmptyFolderCleanupProgress>(p =>
            EmptyProgressText = $"正在清理… {p.Processed}/{p.Total}");

        try
        {
            var result = await _services.EmptyFolderCleanup.ExecuteAsync(
                new EmptyFolderCleanupRequest(selected, EmptyRootPath),
                progress);

            // 把已经删掉的从列表里移除；失败的留在列表里，让用户看得见。
            var removed = result.Items
                .Where(item => item.Outcome == EmptyFolderCleanupOutcome.Deleted)
                .Select(item => item.FullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (var index = EmptyFolders.Count - 1; index >= 0; index--)
            {
                if (removed.Contains(EmptyFolders[index].FullPath))
                {
                    EmptyFolders.RemoveAt(index);
                }
            }

            NotifyEmptySelectionChanged();

            var parts = new List<string>
            {
                $"已清理 {result.DeletedCount} 个",
            };

            if (result.SkippedCount > 0)
            {
                parts.Add($"跳过 {result.SkippedCount} 个");
            }

            if (result.FailedCount > 0)
            {
                parts.Add($"失败 {result.FailedCount} 个");
            }

            // 需求 §11–§12：删完之后新变空的父目录【只识别、不自动删】，
            // 而是加进列表让用户再确认一次。
            if (result.NewlyEmptyParents.Count > 0)
            {
                AddNewlyEmptyParents(result.NewlyEmptyParents);
                parts.Add($"另有 {result.NewlyEmptyParents.Count} 个父目录也变空了，已加入列表（需要你再次确认）");
            }

            EmptyStatusText = string.Join(" · ", parts);
            EmptyProgressText = string.Empty;

            return result;
        }
        catch (Exception exception)
        {
            EmptyStatusText = $"清理失败：{exception.Message}";
            EmptyProgressText = string.Empty;

            return new EmptyFolderCleanupResult(string.Empty, false, [], []);
        }
        finally
        {
            _isBusy = false;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanScanEmptyFolders));
            OnPropertyChanged(nameof(CanCleanEmptyFolders));
        }
    }

    /// <summary>
    /// 把「删完包 / 清完空目录之后新变空的父目录」加进空文件夹列表。
    ///
    /// 需求 §11–§12：父目录可能也空了 —— 这时候【只加进列表、只提示】，
    /// 绝不自动删。用户勾的是那个包，父目录从来没被勾过。
    ///
    /// 已经在列表里的不重复添加（可能上一轮扫描就已经发现它了）。
    /// </summary>
    public void AddNewlyEmptyParents(IReadOnlyList<EmptyFolder> parents)
    {
        ArgumentNullException.ThrowIfNull(parents);

        if (parents.Count == 0)
        {
            return;
        }

        var added = false;

        foreach (var parent in parents)
        {
            var exists = EmptyFolders.Any(row =>
                string.Equals(row.FullPath, parent.FullPath, StringComparison.OrdinalIgnoreCase));

            if (!exists)
            {
                EmptyFolders.Add(new EmptyFolderRowViewModel(parent));
                added = true;
            }
        }

        if (added)
        {
            NotifyEmptySelectionChanged();
        }
    }
}
