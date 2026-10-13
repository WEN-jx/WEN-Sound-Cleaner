using System.Collections.ObjectModel;
using System.Globalization;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 「可撤销的清理批次」列表里的一行。
///
/// 字段全部是格式化好的字符串 —— 界面不做任何计算。
/// </summary>
public sealed record RestoreBatchRow(string BatchId, int FileCount, long TotalBytes, DateTime RecycledTime)
{
    /// <summary>这一批是什么时候做的清理。</summary>
    public string TimeText => RecycledTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);

    /// <summary>这一批现在还能恢复几个文件。</summary>
    public string FileCountText => $"{FileCount:N0} 个文件";

    /// <summary>这些文件一共多大。</summary>
    public string TotalBytesText => SizeText.Format(TotalBytes);

    /// <summary>列表里显示的那一行。</summary>
    public string SummaryText => $"{TimeText}　·　{FileCountText}　·　{TotalBytesText}";

    /// <summary>批次号（单独一行显示，方便用户核对）。</summary>
    public string BatchIdText => $"批次号：{BatchId}";

    /// <summary>从 Core 的候选记录转成展示行。</summary>
    public static RestoreBatchRow From(RecycleBatchCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        return new RestoreBatchRow(
            candidate.BatchId, candidate.FileCount, candidate.TotalBytes, candidate.RecycledTime);
    }
}

/// <summary>
/// 撤销（Stage 8）面板的视图模型。
///
/// ============================================================
/// 【和 Stage 7 清理面板的结构完全一样】
/// ============================================================
/// 四步，中间隔着用户亲手按下的那一下：
///   1. <see cref="RefreshAsync"/>    —— 只读地列出「哪些清理还能撤销」
///   2. <see cref="BeginRestoreAsync"/> —— 只读地算一份恢复计划（重新查数据库 + 读回收站）
///   3. （界面弹确认窗口，用户点「恢复文件」或「取消」）
///   4. <see cref="RunRestoreAsync"/> —— 真正执行；<see cref="AbandonRestore"/> —— 什么都没发生
///
/// ============================================================
/// 【这一块为什么必须存在，而不是「让用户自己去资源管理器还原」】
/// ============================================================
/// 用户自己在资源管理器里还原，数据库里那一条 Files 记录会永远停在 DELETED ——
/// 程序从此认为那个文件不在磁盘上了，重复检测也会少算一份。
/// 走这里的撤销，恢复成功之后状态会被改回 ACTIVE，重复组会自动重新出现。
///
/// ============================================================
/// 【本类里没有任何 WPF 类型】
/// ============================================================
/// 弹哪个窗口、按钮叫什么，全部由 MainWindow 决定。
/// </summary>
public sealed class RestoreViewModel : ObservableObject
{
    private readonly IRestoreService _restore;
    private readonly Progress<RestoreProgress> _progress;

    private RestoreBatchRow? _selectedBatch;
    private bool _loading;
    private bool _restoreRunning;
    private CancellationTokenSource? _cancellation;

    private string _statusText = "还没有检查可撤销的清理。";
    private string _progressText = string.Empty;
    private double _progressValue;
    private bool _progressIndeterminate;

    public RestoreViewModel(IRestoreService restore)
    {
        _restore = restore ?? throw new ArgumentNullException(nameof(restore));

        // Progress<T> 会捕获创建它时的同步上下文，也就是界面线程 ——
        // 所以进度回调天然回到界面线程，这里不需要自己写 Dispatcher。
        _progress = new Progress<RestoreProgress>(OnProgress);
    }

    /// <summary>现在还能撤销的清理批次，最新的在最前面。</summary>
    public ObservableCollection<RestoreBatchRow> Batches { get; } = [];

    /// <summary>用户在列表里选中的批次。</summary>
    public RestoreBatchRow? SelectedBatch
    {
        get => _selectedBatch;
        set
        {
            if (SetProperty(ref _selectedBatch, value))
            {
                OnPropertyChanged(nameof(CanRestore));
            }
        }
    }

    /// <summary>正在列批次 / 正在恢复时不能重复触发。</summary>
    public bool Busy => _loading || _restoreRunning;

    /// <summary>「刷新」按钮能不能点。</summary>
    public bool CanRefresh => !Busy;

    /// <summary>
    /// 「恢复文件…」按钮能不能点。
    ///
    /// 唯一的硬条件是【选中了一个批次】——
    /// 没选就点，等于让程序自己决定恢复哪一批，那是不允许的。
    /// </summary>
    public bool CanRestore => !Busy && _selectedBatch is not null;

    /// <summary>列表里有没有东西。用来决定显示列表还是显示「没有可撤销的清理」。</summary>
    public bool HasBatches => Batches.Count > 0;

    /// <summary>面板上的一句话状态。</summary>
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>恢复进度的一句话。</summary>
    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    /// <summary>恢复进度百分比。</summary>
    public double ProgressValue
    {
        get => _progressValue;
        private set => SetProperty(ref _progressValue, value);
    }

    /// <summary>进度未知（正在读回收站）时显示滚动条。</summary>
    public bool ProgressIndeterminate
    {
        get => _progressIndeterminate;
        private set => SetProperty(ref _progressIndeterminate, value);
    }

    /// <summary>恢复进行中时「取消恢复」能不能点。</summary>
    public bool CanCancel => _restoreRunning && _cancellation is not null;

    /// <summary>
    /// 恢复流程是否真的在跑（不含「正在读批次列表」那一步）。
    ///
    /// ⚠️ 和 <see cref="Busy"/> 的区别就在这一点上：Busy 把「读批次列表」
    /// 也算进去了，因为那一步确实要禁用按钮。但进度条不该在只是读一下列表的
    /// 时候冒出来 —— 它代表的是「正在搬文件」这件事。
    /// 界面用这个属性决定要不要显示进度条。
    /// </summary>
    public bool RestoreRunning
    {
        get => _restoreRunning;
        private set
        {
            if (SetProperty(ref _restoreRunning, value))
            {
                OnPropertyChanged(nameof(CanCancel));
            }
        }
    }

    // ================================================================
    // 第一步：列出可撤销的批次（只读）
    // ================================================================

    /// <summary>
    /// 重新查一遍「哪些清理还能撤销」。
    ///
    /// 【只查 Operations 表】，绝不扫描 Files 表，更不扫描回收站目录 ——
    /// Operations 只有几百行，Files 有 33 万行。
    /// </summary>
    public async Task RefreshAsync()
    {
        _loading = true;
        NotifyBusyChanged();

        StatusText = "正在检查可撤销的清理…";

        try
        {
            var candidates = await _restore.FindUndoableBatchesAsync();

            var previous = _selectedBatch?.BatchId;

            Batches.Clear();
            foreach (var candidate in candidates)
            {
                Batches.Add(RestoreBatchRow.From(candidate));
            }

            // 尽量保住用户原来的选择（刷新一次不该让选择跳掉）。
            SelectedBatch = Batches.FirstOrDefault(row =>
                    string.Equals(row.BatchId, previous, StringComparison.Ordinal))
                ?? Batches.FirstOrDefault();

            OnPropertyChanged(nameof(HasBatches));

            StatusText = DescribeCandidates(candidates.Count);
        }
        catch (Exception exception)
        {
            Batches.Clear();
            SelectedBatch = null;
            OnPropertyChanged(nameof(HasBatches));

            StatusText = $"检查可撤销的清理失败：{exception.Message}";
        }
        finally
        {
            _loading = false;
            NotifyBusyChanged();
        }
    }

    // ================================================================
    // 第二步：生成恢复计划（只读）
    // ================================================================

    /// <summary>
    /// 算出「这一次能恢复哪些文件」。
    ///
    /// 会【重新查一遍数据库 + 重新读一遍回收站】，而不是拿列表上显示的数字来用：
    /// 用户可能在两秒钟里把回收站清空了，也可能自己已经把文件还原回去了。
    ///
    /// 返回的计划可能是空的 —— 那种情况下界面【不要】弹确认窗口。
    /// </summary>
    public async Task<RestorePlan> BeginRestoreAsync()
    {
        if (_selectedBatch is not { } batch)
        {
            StatusText = "请先选择一个要恢复的批次。";
            return RestorePlan.Empty;
        }

        RestoreRunning = true;
        ProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressText = string.Empty;
        StatusText = "正在检查回收站…";
        NotifyBusyChanged();

        try
        {
            var plan = await _restore.BuildPlanAsync(new RestoreRequest(batch.BatchId));

            StatusText = plan.IsEmpty
                ? DescribeEmptyPlan(plan)
                : $"恢复计划已就绪：可以恢复 {plan.ReadyCount:N0} 个文件 · {SizeText.Format(plan.ReadyBytes)}。";

            return plan;
        }
        catch (Exception exception)
        {
            StatusText = $"整理恢复计划失败：{exception.Message}";
            return RestorePlan.Empty;
        }
        finally
        {
            ProgressIndeterminate = false;
            NotifyBusyChanged();
        }
    }

    /// <summary>用户点了「取消」，什么都没发生。把状态收拾干净。</summary>
    public void AbandonRestore()
    {
        RestoreRunning = false;
        ProgressIndeterminate = false;
        ProgressValue = 0;
        ProgressText = string.Empty;
        StatusText = "已取消，没有对任何文件做任何操作。";
        NotifyBusyChanged();
    }

    // ================================================================
    // 第四步：执行
    // ================================================================

    /// <summary>
    /// 执行恢复计划。
    ///
    /// 执行完之后必须刷新两样东西：
    ///   1. 可撤销批次列表（这一批可能已经被恢复干净，不该再出现在列表里）；
    ///   2. 重复组列表（恢复回来的文件可能让一个重复组重新出现）。
    /// </summary>
    public async Task<RestoreResult> RunRestoreAsync(RestorePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        _cancellation = new CancellationTokenSource();

        ProgressIndeterminate = false;
        ProgressValue = 0;
        ProgressText = "正在把文件搬回原处…";
        StatusText = "恢复进行中…";
        NotifyBusyChanged();

        RestoreResult result;

        try
        {
            result = await _restore.ExecuteAsync(plan, _progress, _cancellation.Token);
        }
        catch (Exception exception)
        {
            // ExecuteAsync 内部已经逐文件兜住异常了，走到这里说明是更外层的意外。
            StatusText = $"恢复过程中出现意外：{exception.Message}";
            result = new RestoreResult("(失败)", cancelled: false, []);
        }
        finally
        {
            _cancellation?.Dispose();
            _cancellation = null;

            RestoreRunning = false;
            ProgressIndeterminate = false;
            NotifyBusyChanged();
        }

        ProgressText = string.Empty;

        // 恢复会改变数据库（成功的文件变回 ACTIVE），所以批次列表要重新查一遍。
        await RefreshAsync();

        StatusText = DescribeResult(result);

        return result;
    }

    /// <summary>
    /// 取消正在进行的恢复。
    ///
    /// 还没轮到的文件会被放下；已经搬回去的文件【不会】被自动送回回收站 ——
    /// 那等于用一个不可逆的操作去撤销另一个操作。
    /// </summary>
    public void CancelRestore()
    {
        if (_cancellation is not { } cancellation)
        {
            return;
        }

        StatusText = "正在取消…（已经恢复的文件不会被自动送回回收站）";
        cancellation.Cancel();
        NotifyBusyChanged();
    }

    // ================================================================
    // 辅助
    // ================================================================

    private void OnProgress(RestoreProgress progress)
    {
        ProgressValue = progress.Percent;
        ProgressText = progress.Describe();
    }

    private void NotifyBusyChanged()
    {
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanRestore));
        OnPropertyChanged(nameof(CanCancel));
    }

    private static string DescribeCandidates(int count) => count switch
    {
        0 => "没有可以撤销的清理。",
        1 => "有 1 次清理可以撤销。",
        _ => $"有 {count:N0} 次清理可以撤销。",
    };

    private static string DescribeEmptyPlan(RestorePlan plan)
    {
        if (plan.TotalCount == 0)
        {
            return "这一批已经没有可以恢复的文件了。";
        }

        return plan.DescribeBlocked() ?? "这一批现在没有可以恢复的文件。";
    }

    private static string DescribeResult(RestoreResult result)
    {
        if (result.Cancelled)
        {
            return $"已取消：恢复了 {result.Restored:N0} 个，还有 {result.NotProcessed:N0} 个没有处理。";
        }

        if (result.Restored == 0)
        {
            return result.Failed + result.Skipped > 0
                ? "没有任何文件被恢复，原因见结果窗口。"
                : "没有需要恢复的文件。";
        }

        if (result.AllRestored)
        {
            return $"全部完成：{result.Restored:N0} 个文件已恢复到原来的位置。";
        }

        return $"部分完成：{result.Restored:N0} 个已恢复，"
             + $"{result.Failed + result.Skipped:N0} 个没有恢复。";
    }
}
