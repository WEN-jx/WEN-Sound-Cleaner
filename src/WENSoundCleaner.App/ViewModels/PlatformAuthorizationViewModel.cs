using System.Collections.ObjectModel;
using System.ComponentModel;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 一条待授权任务里的一个文件（界面展示用）。
///
/// <paramref name="SourceText"/> / <paramref name="TargetText"/> 是【已经格式化好的】
/// 展示文字（取不到的时候是「—」），所以界面直接绑就行，不需要转换器。
/// </summary>
/// <param name="SourceText">源路径；取不到时是「—」。</param>
/// <param name="TargetText">目标路径；这个操作不涉及目标（例如计算 Hash）时是「—」。</param>
/// <param name="HasTarget">这个操作是否涉及目标位置。界面据此决定要不要画「目标」那一行。</param>
/// <param name="NoteText">补充说明；没有时是空串。</param>
/// <param name="HasNote">有没有补充说明。</param>
public sealed record AwaitingAssetLine(
    string SourceText,
    string TargetText,
    bool HasTarget,
    string NoteText,
    bool HasNote);

/// <summary>
/// 后台任务面板里的一条「等待你授权的任务」。
///
/// ============================================================
/// 【它为什么要可变（而不是像别的行一样做成 record）】
/// ============================================================
/// 这一行身上带着三种**交互中间状态**：
///   · <see cref="IsConfirming"/> —— 用户点了「批准并执行」，正在看二次确认；
///   · <see cref="IsBusy"/>       —— 批准 / 拒绝正在往返 Platform；
///   · <see cref="DecisionText"/> —— 上一次决定的结果说明。
/// 它们都不属于「Platform 上的任务数据」，而是**界面自己的状态**。
/// 清单刷新（<see cref="PlatformAuthorizationViewModel.Refresh"/>）时按 TaskId
/// 复用同一批行对象，正是为了不让这些中间状态在刷新里被抹掉。
///
/// ============================================================
/// ⭐⭐ 【这一行绝不代表「任务已完成」】
/// ============================================================
/// 一条任务出现在这里，意思是「它【还没有】被执行，在等用户点头」。
/// 所以 <see cref="StatusText"/> 在用户做出决定之前**必须**说清这一点，
/// 绝不能出现「已完成」「已处理」之类的说法 —— 那会让用户以为
/// 文件已经被动过了，而实际上一个字节都没动。
/// </summary>
public sealed class AwaitingTaskRow : ObservableObject
{
    private bool _isConfirming;
    private bool _isBusy;
    private string _decisionText = string.Empty;

    private string _typeText = "—";
    private string _sourceApplicationText = "—";
    private string _reasonText = string.Empty;
    private string _waitingSinceText = "—";
    private string _riskText = string.Empty;
    private string _assetCountText = string.Empty;
    private IReadOnlyList<AwaitingAssetLine> _assets = [];

    public AwaitingTaskRow(PlatformAwaitingTask task)
    {
        ArgumentNullException.ThrowIfNull(task);

        TaskId = task.TaskId;
        Update(task);
    }

    /// <summary>Platform 任务 ID（完整值，界面用它做 ToolTip）。</summary>
    public string TaskId { get; }

    /// <summary>
    /// 界面上显示的短 ID。
    ///
    /// 完整的任务 ID 是 36 个字符的 GUID，塞进 440 像素宽的面板里会把别的信息挤没；
    /// 但用户要拿去跟 Platform 日志对照时又需要完整值，所以短的显示、长的挂 ToolTip。
    /// </summary>
    public string TaskIdText => TaskId.Length <= 12 ? TaskId : TaskId[..8] + "…";

    /// <summary>操作类型（中文），例如「移动文件」。</summary>
    public string TypeText
    {
        get => _typeText;
        private set => SetProperty(ref _typeText, value);
    }

    /// <summary>是谁在请求（发起方应用 ID）。</summary>
    public string SourceApplicationText
    {
        get => _sourceApplicationText;
        private set => SetProperty(ref _sourceApplicationText, value);
    }

    /// <summary>为什么在等（来自授权闸门的人类可读说明）。</summary>
    public string ReasonText
    {
        get => _reasonText;
        private set => SetProperty(ref _reasonText, value);
    }

    /// <summary>从什么时候开始等的（本地时间）。</summary>
    public string WaitingSinceText
    {
        get => _waitingSinceText;
        private set => SetProperty(ref _waitingSinceText, value);
    }

    /// <summary>
    /// 风险说明 —— 说清「批准之后会发生什么」以及「现在什么都没发生」。
    ///
    /// ⚠️ 它不是一句套话：不同的操作风险不一样（移动会不会覆盖、是不是只读），
    ///    所以按操作类型分别写。界面必须原样显示它。
    /// </summary>
    public string RiskText
    {
        get => _riskText;
        private set => SetProperty(ref _riskText, value);
    }

    /// <summary>涉及几个文件，例如「涉及 2 个文件」。</summary>
    public string AssetCountText
    {
        get => _assetCountText;
        private set => SetProperty(ref _assetCountText, value);
    }

    /// <summary>逐文件的源 / 目标路径预览。</summary>
    public IReadOnlyList<AwaitingAssetLine> Assets
    {
        get => _assets;
        private set => SetProperty(ref _assets, value);
    }

    /// <summary>
    /// 用户点了「批准并执行」、正在看二次确认。
    ///
    /// ⭐ 它【默认是 false】—— 界面绝不会替用户预先勾好「批准」。
    ///    没有这一步，一次误点就等于把文件搬走了。
    /// </summary>
    public bool IsConfirming
    {
        get => _isConfirming;
        internal set
        {
            if (SetProperty(ref _isConfirming, value))
            {
                OnPropertyChanged(nameof(IsNotConfirming));
            }
        }
    }

    /// <summary>
    /// 「还没进入二次确认」。
    ///
    /// 单独开一个属性，是为了不在 XAML 里为一个取反引入自定义转换器 ——
    /// 转换器写错是【运行期】才报错的东西（绑定失败不会让编译失败），
    /// 而这里只是一次布尔取反，放在视图模型里能被测试直接断言。
    /// </summary>
    public bool IsNotConfirming => !_isConfirming;

    /// <summary>正在往返 Platform（批准 / 拒绝中）。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        internal set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanDecide));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>上一次决定的结果说明（失败原因、已执行的结果…）。</summary>
    public string DecisionText
    {
        get => _decisionText;
        internal set
        {
            if (SetProperty(ref _decisionText, value))
            {
                OnPropertyChanged(nameof(HasDecision));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>有没有决定结果要显示。</summary>
    public bool HasDecision => _decisionText.Length > 0;

    /// <summary>这一条现在还能不能被决定（正在往返时不能重复点）。</summary>
    public bool CanDecide => !_isBusy;

    /// <summary>
    /// 「执行状态」那一行。
    ///
    /// ⭐⭐ 用户做出决定【之前】这里说的必须是「等待你的决定」——
    ///     绝不能写成「已收到」「已完成」之类。这条任务在 Platform 上
    ///     处于 WaitingForUser，在用户点头之前 Cleaner 不会碰任何文件。
    /// </summary>
    public string StatusText
    {
        get
        {
            if (_isBusy)
            {
                return "正在处理…";
            }

            return _decisionText.Length > 0
                ? _decisionText
                : "等待你的决定（尚未执行任何文件操作）";
        }
    }

    /// <summary>用最新的 Platform 数据刷新展示字段（保留界面自己的中间状态）。</summary>
    internal void Update(PlatformAwaitingTask task)
    {
        ArgumentNullException.ThrowIfNull(task);

        TypeText = DescribeType(task.Type);
        SourceApplicationText = string.IsNullOrWhiteSpace(task.SourceApplicationId)
            ? "未知来源"
            : task.SourceApplicationId;

        ReasonText = string.IsNullOrWhiteSpace(task.WaitingReason)
            ? "该操作需要你确认后才会执行。"
            : task.WaitingReason;

        WaitingSinceText = task.WaitingSince.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        RiskText = DescribeRisk(task.Type);

        Assets = BuildAssetLines(task.Assets);

        AssetCountText = Assets.Count switch
        {
            0 => "没有可预览的文件（执行时会重新核对）",
            1 => "涉及 1 个文件",
            _ => $"涉及 {Assets.Count} 个文件",
        };
    }

    /// <summary>
    /// 把清单里的资产预览翻成展示行。
    ///
    /// ⚠️ 参数写成可空是有意的：清单文件是**用户可以手改的 JSON**，
    ///    一个 <c>"Assets": null</c> 就足以让「刷新」这一步抛 NRE。
    ///    而刷新是在「清单变化」的通知链上跑的 —— 在那里抛出去会把
    ///    接单循环一起拖垮，所以这里必须容得下 null。
    /// </summary>
    private static IReadOnlyList<AwaitingAssetLine> BuildAssetLines(
        IReadOnlyList<PlatformAwaitingAsset>? assets)
    {
        if (assets is null || assets.Count == 0)
        {
            return [];
        }

        var lines = new List<AwaitingAssetLine>(assets.Count);

        foreach (var asset in assets)
        {
            if (asset is null)
            {
                continue;
            }

            lines.Add(ToLine(asset));
        }

        return lines;
    }

    private static AwaitingAssetLine ToLine(PlatformAwaitingAsset asset)
    {
        var source = string.IsNullOrWhiteSpace(asset.SourcePath) ? "—" : asset.SourcePath!;
        var hasTarget = !string.IsNullOrWhiteSpace(asset.TargetPath);
        var target = hasTarget ? asset.TargetPath! : "—";
        var note = asset.Note ?? string.Empty;

        return new AwaitingAssetLine(source, target, hasTarget, note, note.Length > 0);
    }

    /// <summary>把 Platform 的任务类型翻成界面上的说法。</summary>
    private static string DescribeType(TaskType type) => type switch
    {
        TaskType.MoveAsset => "移动文件",
        TaskType.RenameAsset => "重命名文件",
        TaskType.RestoreAsset => "恢复文件",
        TaskType.OrganizeLibrary => "整理音效库",
        TaskType.HashAsset => "计算 Hash",
        TaskType.MetadataUpdate => "更新音频信息",
        _ => "外部请求的操作",
    };

    /// <summary>
    /// 按操作类型给出风险说明。
    ///
    /// ⚠️ 每一句都必须同时回答两件事：**批准之后会发生什么**、
    ///    以及**现在什么都没发生**。只写前者会让用户以为已经在跑了。
    /// </summary>
    private static string DescribeRisk(TaskType type) => type switch
    {
        TaskType.MoveAsset =>
            "批准后会把文件从源路径移动到目标路径（文件内容不变；目标位置已有文件时不会覆盖，会直接失败）。"
            + "在此之前不会移动任何文件。",

        TaskType.RenameAsset =>
            "批准后会重命名文件（文件内容不变；目标名字已被占用时会直接失败）。"
            + "在此之前不会改动任何文件。",

        TaskType.RestoreAsset =>
            "批准后会把文件恢复到原来的位置。在此之前不会改动任何文件。",

        TaskType.OrganizeLibrary =>
            "批准后会按外部应用的要求整理音效库里的文件位置。在此之前不会改动任何文件。",

        _ =>
            "这是一个会改动磁盘上文件的操作。批准之后才会执行；在此之前不会改动任何文件。",
    };
}

/// <summary>
/// 后台任务面板里「等待你授权」那一段的视图模型（Stage 6-C）。
///
/// ============================================================
/// 【它只做三件事】
/// ============================================================
///   1. 把 <see cref="IPlatformTaskCenter.AwaitingTasks"/> 投影成界面能直接绑的行；
///   2. 把「批准 / 拒绝」两个用户动作转发给 <see cref="IPlatformTaskCenter"/>；
///   3. 把结果**如实**显示出来（失败就说失败，不假装成功）。
///
/// 它【不执行任何文件操作】，也【不认识】文件移动 / 扫描 / 数据库。
/// 唯一一条能改动用户文件的路径是 <see cref="IPlatformTaskCenter.ApproveAsync"/>，
/// 而那条路径的闸门、前置校验、账本全都在 Core 里。
///
/// ============================================================
/// 【未接入 Platform 时它是什么样】
/// ============================================================
/// <c>center</c> 为 null ⇒ 一段都不显示（<see cref="ShowSection"/> 恒为 false）。
/// 界面因此不会在单机模式下凭空多出一块「连接中 / 已断开」之类的东西。
/// </summary>
public sealed class PlatformAuthorizationViewModel : ObservableObject, IDisposable
{
    private readonly IPlatformTaskCenter? _center;
    private readonly SynchronizationContext? _syncContext;
    private readonly ObservableCollection<AwaitingTaskRow> _tasks = [];

    private string _statusText = string.Empty;
    private bool _disposed;

    public PlatformAuthorizationViewModel(IPlatformTaskCenter? center)
    {
        _center = center;

        // ⚠️ 和 Progress<T> 一样的做法：清单变化可能在**后台线程**上通知
        //    （接单循环在它自己的任务里跑），而 ObservableCollection 只能被
        //    界面线程改动。所以这里抓住「构造时」的同步上下文，
        //    回调一律 Post 回去。
        //    测试线程 / 控制台没有同步上下文时是 null ⇒ 直接同步执行，
        //    这样纯视图模型测试不需要推消息循环。
        _syncContext = SynchronizationContext.Current;

        Tasks = new ReadOnlyObservableCollection<AwaitingTaskRow>(_tasks);

        if (_center is not null)
        {
            _center.AwaitingTasksChanged += OnAwaitingTasksChanged;
        }

        Refresh();
    }

    /// <summary>待授权任务（按等待时间升序，最老的排前面）。</summary>
    public ReadOnlyObservableCollection<AwaitingTaskRow> Tasks { get; }

    /// <summary>接入了 Platform 才会有这一段（未接入时界面完全不显示）。</summary>
    public bool IsAvailable => _center is not null;

    /// <summary>还有几条在等用户点头。顶栏入口的徽标用它。</summary>
    public int AwaitingCount => _tasks.Count;

    /// <summary>有没有待授权任务。</summary>
    public bool HasAwaitingTasks => _tasks.Count > 0;

    /// <summary>面板上那一句反馈（批准 / 拒绝的结果）。</summary>
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(HasStatus));
                OnPropertyChanged(nameof(ShowSection));
            }
        }
    }

    /// <summary>有没有反馈要显示。</summary>
    public bool HasStatus => _statusText.Length > 0;

    /// <summary>
    /// 这一段要不要显示。
    ///
    /// 规则：接入了 Platform，并且（有任务在等 **或** 刚做完一次决定还有反馈要看）。
    /// 没有任务的时候连标题都不出现 —— 主界面上不该多出一块常年空着的区域。
    /// </summary>
    public bool ShowSection => IsAvailable && (_tasks.Count > 0 || _statusText.Length > 0);

    /// <summary>
    /// 重新读一遍清单。
    ///
    /// ⚠️ 按 TaskId **复用**已有行对象：否则每次刷新都会把
    ///    「正在二次确认」「正在往返」这些界面状态抹掉，
    ///    表现是「点了批准，确认框一闪就没了」。
    /// </summary>
    public void Refresh()
    {
        if (_center is null)
        {
            return;
        }

        var entries = _center.AwaitingTasks;

        // 1. 已经不等的（被别处处理掉 / 被取消）—— 去掉。
        var alive = entries.Select(entry => entry.TaskId).ToHashSet(StringComparer.Ordinal);

        for (var index = _tasks.Count - 1; index >= 0; index--)
        {
            if (!alive.Contains(_tasks[index].TaskId))
            {
                _tasks.RemoveAt(index);
            }
        }

        // 2. 新增 / 原地更新，并保持与 Platform 一致的顺序。
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var existing = _tasks.FirstOrDefault(row =>
                string.Equals(row.TaskId, entry.TaskId, StringComparison.Ordinal));

            if (existing is null)
            {
                _tasks.Insert(Math.Min(index, _tasks.Count), new AwaitingTaskRow(entry));
                continue;
            }

            existing.Update(entry);

            var current = _tasks.IndexOf(existing);
            if (current != index)
            {
                _tasks.Move(current, index);
            }
        }

        RaiseListChanged();
    }

    /// <summary>
    /// 用户点了「批准并执行」—— 进入二次确认，**此时什么都不执行**。
    ///
    /// ⭐ 这是「禁止默认批准」这条要求的落点：批准永远需要用户再点一下。
    /// </summary>
    public void BeginApprove(AwaitingTaskRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (!_tasks.Contains(row) || !row.CanDecide)
        {
            return;
        }

        row.IsConfirming = true;
        StatusText = string.Empty;
    }

    /// <summary>用户在二次确认里点了「取消」—— 退出确认，**不改变任何状态**。</summary>
    public void CancelApprove(AwaitingTaskRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        row.IsConfirming = false;
    }

    /// <summary>
    /// 真正批准并执行。这是**唯一**一条「外部任务动了用户文件」的入口。
    ///
    /// ⚠️ 它不自己做任何文件操作 —— 全部转发给 Core 的任务循环，
    ///    由那边重新读任务、重新校验、走与轮询完全相同的执行链路。
    /// </summary>
    public async Task ApproveAsync(AwaitingTaskRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (_center is null || !_tasks.Contains(row) || !row.CanDecide)
        {
            return;
        }

        row.IsConfirming = false;
        row.IsBusy = true;
        row.DecisionText = "已批准，正在执行…";

        PlatformAuthorizationDecision decision;
        try
        {
            decision = await _center.ApproveAsync(row.TaskId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            decision = new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Failed,
                $"批准时发生异常：{ex.Message}");
        }

        ApplyDecision(row, decision);
    }

    /// <summary>
    /// 拒绝执行。会**如实回写** Platform 为 Cancelled，绝不动任何文件。
    /// </summary>
    public async Task RejectAsync(AwaitingTaskRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (_center is null || !_tasks.Contains(row) || !row.CanDecide)
        {
            return;
        }

        row.IsConfirming = false;
        row.IsBusy = true;
        row.DecisionText = "已拒绝，正在通知外部应用…";

        PlatformAuthorizationDecision decision;
        try
        {
            decision = await _center.RejectAsync(row.TaskId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            decision = new PlatformAuthorizationDecision(
                PlatformAuthorizationOutcome.Failed,
                $"拒绝时发生异常：{ex.Message}");
        }

        ApplyDecision(row, decision);
    }

    private void ApplyDecision(AwaitingTaskRow row, PlatformAuthorizationDecision decision)
    {
        row.IsBusy = false;
        row.DecisionText = decision.Message;

        // 清单是权威来源：处理掉的那条会从里面消失，刷新一下就没了。
        // 没能处理掉的（例如连不上 Platform）会留在清单里，用户可以重试。
        Refresh();

        StatusText = decision.Message;
    }

    private void OnAwaitingTasksChanged(object? sender, EventArgs e) => Post(Refresh);

    /// <summary>把动作切回界面线程（没有同步上下文时同步执行）。</summary>
    private void Post(Action action)
    {
        if (_disposed)
        {
            return;
        }

        var context = _syncContext;

        if (context is null || ReferenceEquals(context, SynchronizationContext.Current))
        {
            Invoke(action);
            return;
        }

        try
        {
            context.Post(_ => Invoke(action), null);
        }
        catch (Exception)
        {
            // 同步上下文已经关掉了（窗口正在销毁）—— 界面马上就不在了，
            // 这里没必要、也不能再抛出去。
        }
    }

    private void Invoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            // 刷新失败绝不能从事件处理器里抛出去 —— 那会顺着
            // 「清单变化 → 通知订阅者」这条链把接单循环一起拖垮。
            // 清单本身还在磁盘上，下次刷新会自己补上。
        }
    }

    private void RaiseListChanged()
    {
        OnPropertyChanged(nameof(AwaitingCount));
        OnPropertyChanged(nameof(HasAwaitingTasks));
        OnPropertyChanged(nameof(ShowSection));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_center is not null)
        {
            _center.AwaitingTasksChanged -= OnAwaitingTasksChanged;
        }
    }
}
