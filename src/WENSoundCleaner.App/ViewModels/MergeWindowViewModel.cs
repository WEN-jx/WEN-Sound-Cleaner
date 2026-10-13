using System.Collections.ObjectModel;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Merge;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 「合并音效包」窗口里的一条【内容冲突】。
///
/// ============================================================
/// 【⚠️ 这里没有「保留 A / 保留 B」—— 这是刻意的】
/// ============================================================
/// 本窗口属于【音效包级】：它回答的问题是
/// 「这两个音效包是什么关系、要不要并成一个」。
///
/// 「同名的两个文件留哪一份」是【文件级】的问题，它属于
/// 「精确重复」那一层 —— 那里才同时看得到 Hash、大小、路径、音频参数，
/// 也才有 <c>[保留 A] [保留 B]</c> 这样的按钮。
///
/// 所以本类型【只有只读的描述】，一个决定入口都没有。
/// 它在界面上的作用只有一个：让用户看见「还有 N 个文件
/// 在目标音效包里没有对应物」，从而明白为什么【不能】删源音效包。
/// </summary>
public sealed class MergeConflictRow
{
    /// <param name="entry">Core 给出的冲突条目（A / B 两侧齐全）。</param>
    public MergeConflictRow(DiffEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        Entry = entry;
    }

    /// <summary>Core 的冲突条目。</summary>
    public DiffEntry Entry { get; }

    /// <summary>文件名（两边同名，所以一个就够）。</summary>
    public string Filename => Entry.Filename;

    /// <summary>所在相对路径（冲突一定是同一条路径）。</summary>
    public string RelativePath => Entry.RelativePath;

    /// <summary>A 侧的完整描述（路径 / 大小 / 时长 / 采样率 / 位深 / Hash）。</summary>
    public string AText => Describe(Entry.A);

    /// <summary>B 侧的完整描述。</summary>
    public string BText => Describe(Entry.B);

    /// <summary>「两边同一条路径，但内容不同」。</summary>
    public string DifferenceText => Entry.HashKnown
        ? "两边同一条路径，但内容不同（Hash 不一样）。"
        : "有一边还没算过 Hash，无法确认内容是否相同。";

    /// <summary>
    /// 这一条会发生什么 —— 界面必须明说「两边都不会被动」，
    /// 否则用户会以为合并会替他挑一份。
    /// </summary>
    public string NoteText =>
        "合并不会动这两个文件中的任何一个：目标音效包里那一份保持原样，源音效包里的那一份也不会被复制过去。"
        + "要处理具体文件，请到「精确重复」页面。";

    private static string Describe(FileSideInfo? side)
    {
        if (side is null)
        {
            return "（这一侧没有这个文件）";
        }

        var attributes = side.Attributes;

        var lines = new List<string>(7)
        {
            $"路径：{side.RelativePath}",
            $"大小：{ViewModels.SizeText.Format(side.FileSize)}",
            $"时长：{Format(attributes.Duration, value => AudioAttributesText.FormatDuration(value))}",
            $"采样率：{Format(attributes.SampleRate, value => $"{value:N0} Hz")}",
            $"位深：{Format(attributes.BitDepth, value => $"{value} bit")}",
            $"声道：{Format(attributes.Channels, value => $"{value} ch")}",
            $"Hash：{Shorten(side.FileHash)}",
        };

        return string.Join("\n", lines);
    }

    private static string Format<T>(T? value, Func<T, string> format)
        where T : struct =>
        value is null ? AudioAttributesText.Unknown : format(value.Value);

    private static string Shorten(string? hash) => hash switch
    {
        null or "" => "未计算",
        { Length: <= 16 } => hash,
        _ => hash[..16] + "…",
    };
}

/// <summary>合并结果里的一行（给结果面板用）。</summary>
/// <param name="SourcePath">源文件完整路径。</param>
/// <param name="TargetPath">目标位置完整路径。</param>
/// <param name="OutcomeText">「已复制」「已跳过」「失败」……</param>
/// <param name="SizeText">文件大小。</param>
/// <param name="Note">备注（失败原因等）。</param>
public sealed record MergeResultRow(
    string SourcePath,
    string TargetPath,
    string OutcomeText,
    string SizeText,
    string Note);

/// <summary>
/// 「合并音效包」窗口的视图模型 —— 纯【音效包级】。
///
/// ============================================================
/// 【它自己不做任何决定，也不碰任何文件】
/// ============================================================
/// 复制、删除源包，全部由 Core 的 <see cref="IMergeService"/> 执行。
/// 本类只做两件事：把计划摆出来、把执行结果读回来。
///
/// ============================================================
/// 【⚠️ 这个窗口里没有任何文件级的选择】
/// ============================================================
/// 没有「保留 A / 保留 B / 两个都保留」，也没有「保留哪一份具体文件」——
/// 那是「精确重复」那一层的事（见 <see cref="MergeConflictRow"/>）。
/// 这里能选的只有【方向】（A → B 还是 B → A）和
/// 【要不要删掉整个源音效包】。
///
/// ============================================================
/// 【默认值一律是「不动东西」】
/// ============================================================
///   · 方向默认由调用方决定（用户点进来之前就已经选了，这里不猜）；
///   · 「合并完成后删除源音效包」默认【不勾】（需求 §六）；
///   · 有内容冲突时，那个勾选框【不可用】—— 因为目标包还没有完整
///     包含源包的内容，删源包会连那些文件一起丢掉。
/// </summary>
public sealed class MergeWindowViewModel : ObservableObject
{
    private readonly IMergeService _merge;

    private MergeDirection _direction;
    private MergePlan _plan = MergePlan.Empty;
    private bool _isBusy;
    private bool _isPlanning;
    private bool _isFinished;
    private bool _deleteSourceAfterMerge;
    private string _statusText = "正在算合并计划…";
    private string _progressText = string.Empty;
    private string _resultSummaryText = string.Empty;

    /// <summary>冲突列表是按哪个方向造出来的（null = 还没造过）。</summary>
    private MergeDirection? _conflictsBuiltFor;

    /// <param name="merge">合并服务（Core）。</param>
    /// <param name="packagePathA">A 包目录。</param>
    /// <param name="packagePathB">B 包目录。</param>
    /// <param name="direction">用户选的合并方向。</param>
    public MergeWindowViewModel(
        IMergeService merge,
        string packagePathA,
        string packagePathB,
        MergeDirection direction)
    {
        ArgumentNullException.ThrowIfNull(merge);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathB);

        _merge = merge;
        PackagePathA = packagePathA;
        PackagePathB = packagePathB;
        _direction = direction;
    }

    /// <summary>A 包目录。</summary>
    public string PackagePathA { get; }

    /// <summary>B 包目录。</summary>
    public string PackagePathB { get; }

    /// <summary>当前的合并方向。</summary>
    public MergeDirection Direction => _direction;

    /// <summary>「A → B」/「B → A」。</summary>
    public string DirectionText => _direction == MergeDirection.AtoB ? "A → B" : "B → A";

    /// <summary>当前方向是 A → B（方向单选按钮绑它）。</summary>
    public bool IsAtoB => _direction == MergeDirection.AtoB;

    /// <summary>当前方向是 B → A。</summary>
    public bool IsBtoA => _direction == MergeDirection.BtoA;

    /// <summary>源包目录。</summary>
    public string SourcePackagePath =>
        _direction == MergeDirection.AtoB ? PackagePathA : PackagePathB;

    /// <summary>目标包目录。</summary>
    public string TargetPackagePath =>
        _direction == MergeDirection.AtoB ? PackagePathB : PackagePathA;

    /// <summary>源包名。</summary>
    public string SourceName => PathHelper.LastSegment(SourcePackagePath);

    /// <summary>目标包名。</summary>
    public string TargetName => PathHelper.LastSegment(TargetPackagePath);

    /// <summary>「准备执行：A → B」。</summary>
    public string TitleText => $"准备执行：{DirectionText}";

    /// <summary>「源音效包（A）：Pack_A1」。</summary>
    public string SourceText =>
        $"源音效包（{(_direction == MergeDirection.AtoB ? "A" : "B")}）：{SourceName}　{SourcePackagePath}";

    /// <summary>「目标音效包（B）：Pack_B1 —— 最终以它为准」。</summary>
    public string TargetText =>
        $"目标音效包（{(_direction == MergeDirection.AtoB ? "B" : "A")}）：{TargetName}　{TargetPackagePath}"
        + "　—— 合并后以它为准";

    /// <summary>当前的合并计划（预览上的每一个数字都来自它）。</summary>
    public MergePlan Plan
    {
        get => _plan;
        private set
        {
            _plan = value;
            OnPropertyChanged(nameof(Plan));
            OnPropertyChanged(nameof(WillCopyText));
            OnPropertyChanged(nameof(WillSkipText));
            OnPropertyChanged(nameof(ConflictText));
            OnPropertyChanged(nameof(TargetOnlyText));
            OnPropertyChanged(nameof(CanExecute));
            OnPropertyChanged(nameof(HasNothingToDo));
            OnPropertyChanged(nameof(CanDeleteSource));
            OnPropertyChanged(nameof(CanChangeDeleteSource));
            OnPropertyChanged(nameof(DeleteSourceNoteText));
        }
    }

    /// <summary>「将复制：28 个文件（56 KB）」。</summary>
    public string WillCopyText =>
        $"将复制：{_plan.CopyCount:N0} 个文件（{ViewModels.SizeText.Format(_plan.CopyBytes)}）";

    /// <summary>「将跳过：96 个文件（内容已经在目标音效包里，不需要重复复制）」。</summary>
    public string WillSkipText =>
        $"将跳过：{_plan.IdenticalCount:N0} 个文件（内容已经在目标音效包里，不需要重复复制）";

    /// <summary>「内容冲突：3 个文件（同名但内容不同，两边都不会被动）」。</summary>
    public string ConflictText => _plan.ConflictCount > 0
        ? $"内容冲突：{_plan.ConflictCount:N0} 个文件（同名但内容不同，合并不会动它们）"
        : "内容冲突：0 个文件";

    /// <summary>「目标包独有（不需要动）：87 个文件」。</summary>
    public string TargetOnlyText => $"目标包独有（不需要动）：{_plan.TargetOnlyCount:N0} 个文件";

    /// <summary>计划里一个文件都不需要复制。</summary>
    public bool HasNothingToDo => _plan.HasNothingToCopy;

    /// <summary>冲突列表（只读：没有任何决定入口）。</summary>
    public ObservableCollection<MergeConflictRow> Conflicts { get; } = [];

    /// <summary>有内容冲突需要用户知情。</summary>
    public bool HasConflicts => Conflicts.Count > 0;

    /// <summary>
    /// 冲突那一段的说明。
    ///
    /// ⚠️ 它不说「请选择保留哪一个」—— 本层没有那个选择。
    /// 它只解释两件事：合并会怎么对待这些文件、以及为什么不能删源包。
    /// </summary>
    public string ConflictNoteText => _plan.ConflictCount > 0
        ? $"这 {_plan.ConflictCount:N0} 个同名但内容不同的文件，在目标音效包里没有对应物"
          + "（目标包那个位置上放的是别的内容）。合并不会动它们 —— 两边都保持原样。"
          + $"所以合并之后目标音效包仍然没有包含源音效包的全部内容，不能删除源音效包「{SourceName}」。"
        : string.Empty;

    /// <summary>
    /// 「合并完成后删除源音效包中的重复文件」。
    ///
    /// ⚠️ 默认【不勾】（需求 §六）。合并本身已经完成了用户想做的事；
    /// 删源是另一件事，必须由他单独决定。而且它走的是既有的整包回收站流程 ——
    /// 不是永久删除，随时可以从「撤销」里拿回来。
    ///
    /// ⚠️ 有内容冲突时这个开关【按不下去】：目标包还没有完整包含源包的内容，
    /// 删源包会连那些只在源包里存在的版本一起丢掉。
    /// </summary>
    public bool DeleteSourceAfterMerge
    {
        get => _deleteSourceAfterMerge;
        set
        {
            // 冲突存在时不许打开 —— 界面上那个框本来就是灰的，
            // 这里再挡一次是为了让「勾上」这件事在逻辑上也不可能发生。
            var effective = value && CanDeleteSource;

            if (!SetProperty(ref _deleteSourceAfterMerge, effective))
            {
                return;
            }

            OnPropertyChanged(nameof(DeleteSourceNoteText));

            // ⚠️ 计划里也带着这个开关，而 ExecuteAsync 读的是
            // 【计划里】那一份 —— 只改属性不更新计划的话，
            // 「我勾了要删源包」这件事会在执行时静默丢掉。
            //
            // 这里用 with 只换这一个字段：预览上的每一个数字（将复制 / 将跳过 /
            // 冲突数）都还是用户刚刚看到的那一份，不会因为勾一个框就变。
            Plan = _plan with { DeleteSourceAfterMerge = effective };
        }
    }

    /// <summary>结构性判据：目标包是否已经包含源包的全部内容。</summary>
    public bool CanDeleteSource => _plan.CanDeleteSource;

    /// <summary>勾选框旁边那句话 —— 必须说清「删的是整个源包、走回收站」。</summary>
    public string DeleteSourceNoteText
    {
        get
        {
            if (_plan.ConflictCount > 0)
            {
                return $"⚠️ 有 {_plan.ConflictCount:N0} 个同名但内容不同的文件 —— "
                    + "目标音效包里没有它们的对应物，删掉源音效包会连这些内容一起丢掉。"
                    + "所以这里不能勾选。要处理这些具体文件，请到「精确重复」页面。";
            }

            return DeleteSourceAfterMerge
                ? $"合并成功并逐个核对之后，会把源音效包「{SourceName}」整个移入 Windows 回收站（可以从「撤销」里恢复）。"
                : $"源音效包「{SourceName}」会原样保留在磁盘上。";
        }
    }

    /// <summary>正在算计划。</summary>
    public bool IsPlanning
    {
        get => _isPlanning;
        private set
        {
            if (SetProperty(ref _isPlanning, value))
            {
                OnPropertyChanged(nameof(CanExecute));
            }
        }
    }

    /// <summary>正在执行合并。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanExecute));
                OnPropertyChanged(nameof(CanChangeDirection));
                OnPropertyChanged(nameof(CanChangeDeleteSource));
            }
        }
    }

    /// <summary>合并已经执行完了（界面切到结果面板）。</summary>
    public bool IsFinished
    {
        get => _isFinished;
        private set
        {
            if (SetProperty(ref _isFinished, value))
            {
                OnPropertyChanged(nameof(IsPlanningPhase));
            }
        }
    }

    /// <summary>还在「预览 + 决定」这个阶段。</summary>
    public bool IsPlanningPhase => !IsFinished;

    /// <summary>执行期间不允许改方向（方向决定源和目标，改了就前后不一致）。</summary>
    public bool CanChangeDirection => !IsBusy && !IsFinished;

    /// <summary>执行期间、以及有内容冲突时，不允许改「是否删除源包」。</summary>
    public bool CanChangeDeleteSource => !IsBusy && !IsFinished && CanDeleteSource;

    /// <summary>
    /// 可以开始合并。
    ///
    /// ⚠️ 只有「没选包 / 正在忙 / 已经做完」才拦。
    /// 有内容冲突【不拦】—— 冲突的文件本来就不会被碰，
    /// 该复制的那部分照样应该复制过去（需求 §八 第 3 条：
    /// 同名但内容不同只做标记，不自动删除、也不阻止合并）。
    /// </summary>
    public bool CanExecute =>
        !IsBusy && !IsPlanning && !IsFinished && _plan.CanExecute;

    /// <summary>状态文字。</summary>
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>进度文字。</summary>
    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    /// <summary>执行结果的一句话总结。</summary>
    public string ResultSummaryText
    {
        get => _resultSummaryText;
        private set => SetProperty(ref _resultSummaryText, value);
    }

    /// <summary>执行结果的逐条明细。</summary>
    public ObservableCollection<MergeResultRow> ResultItems { get; } = [];

    /// <summary>
    /// 换一个方向并重算计划（需求 §四：先选 A → B 还是 B → A）。
    /// </summary>
    public async Task SetDirectionAsync(MergeDirection direction)
    {
        if (!CanChangeDirection || direction == _direction)
        {
            return;
        }

        _direction = direction;

        OnPropertyChanged(nameof(Direction));
        OnPropertyChanged(nameof(DirectionText));
        OnPropertyChanged(nameof(IsAtoB));
        OnPropertyChanged(nameof(IsBtoA));
        OnPropertyChanged(nameof(TitleText));
        OnPropertyChanged(nameof(SourceText));
        OnPropertyChanged(nameof(TargetText));
        OnPropertyChanged(nameof(DeleteSourceNoteText));

        await ReloadPlanAsync();
    }

    /// <summary>第一次打开窗口时算计划。</summary>
    public Task LoadAsync() => ReloadPlanAsync();

    /// <summary>
    /// 按当前方向重算计划。
    ///
    /// ⚠️ 除了方向，这里【没有任何用户输入】需要传给 Core ——
    /// 本层没有文件级的选择（见 <see cref="MergeConflictRow"/>）。
    /// </summary>
    public async Task ReloadPlanAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsPlanning = true;
        StatusText = "正在算合并计划…";

        try
        {
            var request = new MergeRequest(
                PackagePathA,
                PackagePathB,
                _direction,
                DeleteSourceAfterMerge);

            var plan = await _merge.BuildPlanAsync(request);

            Plan = plan;

            // 新计划里如果出现了内容冲突，那个勾选框必须自己弹回去 ——
            // 「目标包还没有完整包含源包」这个事实不能让一个旧勾选绕过。
            if (_deleteSourceAfterMerge && !plan.CanDeleteSource)
            {
                _deleteSourceAfterMerge = false;

                OnPropertyChanged(nameof(DeleteSourceAfterMerge));
                OnPropertyChanged(nameof(DeleteSourceNoteText));

                Plan = plan with { DeleteSourceAfterMerge = false };
            }

            RebuildConflicts(plan);

            OnPropertyChanged(nameof(HasConflicts));
            OnPropertyChanged(nameof(ConflictNoteText));
            OnPropertyChanged(nameof(DeleteSourceNoteText));

            StatusText = plan.HasNothingToCopy
                ? "这两个音效包之间没有任何需要复制的文件。"
                : "计划已经算好。确认上面的内容之后按「开始合并」。";
        }
        catch (Exception exception)
        {
            StatusText = $"算合并计划失败：{exception.Message}";
        }
        finally
        {
            IsPlanning = false;
        }
    }

    /// <summary>
    /// 真正执行合并。
    ///
    /// ⚠️ 执行的是【当前这一份计划】。Core 会在每一条真正动手之前
    /// 按当下的磁盘和数据库状态再校验一遍，所以这里不需要（也不应该）
    /// 自己再挡一次 —— 那只会让两边慢慢长歪。
    /// </summary>
    public async Task ExecuteAsync()
    {
        if (!CanExecute)
        {
            return;
        }

        IsBusy = true;
        ProgressText = "正在合并…";
        StatusText = "正在合并…";

        var progress = new Progress<MergeProgress>(OnProgress);

        try
        {
            var result = await _merge.ExecuteAsync(_plan, progress);

            ApplyResult(result);
        }
        catch (Exception exception)
        {
            // Core 说好了不抛异常，所以走到这里说明是更外层的问题（例如数据库）。
            // 无论哪一种，都必须明确告诉用户「有没有东西被删掉」。
            StatusText = $"合并失败：{exception.Message}　—— 没有删除源音效包。";
            ProgressText = string.Empty;
            IsFinished = true;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnProgress(MergeProgress progress)
    {
        ProgressText =
            $"已处理 {progress.Processed:N0} / {progress.Total:N0} · 已复制 {progress.Copied:N0}"
            + (progress.Skipped > 0 ? $" · 跳过 {progress.Skipped:N0}" : string.Empty)
            + (progress.Failed > 0 ? $" · 失败 {progress.Failed:N0}" : string.Empty);
    }

    private void ApplyResult(MergeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        ResultItems.Clear();

        foreach (var item in result.Items)
        {
            ResultItems.Add(new MergeResultRow(
                SourcePath: item.SourcePath,
                TargetPath: item.TargetPath,
                OutcomeText: Describe(item.Outcome),
                SizeText: ViewModels.SizeText.Format(item.FileSize),
                Note: item.Note));
        }

        var parts = new List<string>
        {
            result.Cancelled ? "合并被取消。" : "合并结束。",
            $"已复制 {result.CopiedCount:N0} 个文件（{ViewModels.SizeText.Format(result.CopiedBytes)}）",
            $"已跳过 {result.SkippedCount:N0} 个",
        };

        if (result.FailedCount > 0)
        {
            parts.Add($"失败 {result.FailedCount:N0} 个");
        }

        if (result.RegisteredFileCount > 0)
        {
            parts.Add($"已登记 {result.RegisteredFileCount:N0} 个到数据库（不用重新扫描）");
        }

        ResultSummaryText = string.Join(" · ", parts);

        // ---------- 源包到底删没删，必须说清楚 ----------
        StatusText = result.SourceDeleted
            ? $"源音效包「{SourceName}」已移入 Windows 回收站（可以从「撤销」里恢复）。"
            : result.SourceDeletionNote.Length > 0
                ? result.SourceDeletionNote
                : $"源音效包「{SourceName}」原样保留。";

        ProgressText = string.Empty;
        IsFinished = true;
    }

    private static string Describe(MergeOutcome outcome) => outcome switch
    {
        MergeOutcome.Copied => "已复制",
        MergeOutcome.Skipped => "已跳过",
        _ => "失败",
    };

    /// <summary>
    /// 用计划里的冲突重建冲突列表。
    ///
    /// ============================================================
    /// 【为什么只在「第一次」和「换方向」时才重建】
    /// ============================================================
    /// 冲突的集合只取决于方向。列表里的行是【只读】的（没有任何状态），
    /// 所以内容不变时重建纯属浪费，还会让用户的滚动位置跳回顶部。
    ///
    /// 换方向时必须重建：A / B 的对应关系反了，两侧的描述也跟着反。
    /// </summary>
    private void RebuildConflicts(MergePlan plan)
    {
        if (_conflictsBuiltFor == plan.Direction)
        {
            return;
        }

        Conflicts.Clear();

        var aIsSource = plan.Direction == MergeDirection.AtoB;

        foreach (var item in plan.Items)
        {
            if (item.Reason != MergeItemReason.Conflict)
            {
                continue;
            }

            // ⚠️ 用 A / B 的视角造这一行，而不是源 / 目标的视角 ——
            // 界面上一律用 A、B 说话。
            var entry = new DiffEntry(
                DiffCategory.Conflict,
                aIsSource ? item.Source : item.ExistingTarget,
                aIsSource ? item.ExistingTarget : item.Source);

            Conflicts.Add(new MergeConflictRow(entry));
        }

        _conflictsBuiltFor = plan.Direction;
    }
}
