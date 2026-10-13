using System.IO;
using WENSoundCleaner.Core.Audio;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Core.Files;

/// <summary>
/// 把一个音频文件从一个路径安全地搬到另一个路径。
///
/// ============================================================
/// 【它解决的是 V1.6 里最要命的一个问题：数据库会「记得」一个不存在的位置】
/// ============================================================
/// 用户在资源管理器里把 <c>H:\SFX\A\kick.wav</c> 拖到 <c>H:\SFX\B\</c>，
/// 数据库对此一无所知：旧路径那条记录仍然是 ACTIVE，新路径什么都没有。
/// 下一次扫描会把它标成 MISSING（看着像「文件丢了」），
/// 而新位置那个文件在库里根本不存在 —— 于是它不参与去重、不参与包对比、
/// 界面上也看不到。用户明明什么都没删。
///
/// 本服务把这件事做对，靠的是三条不变的顺序：
///   <b>先在文件系统上真的搬 → 再验证磁盘上的事实 → 最后才同步数据库。</b>
/// 绝不反过来（需求 §二：文件系统是真实状态，数据库是状态记录）。
///
/// ============================================================
/// 【⭐ 最要紧的一条：移动【不改变文件内容】，所以绝不能丢 Hash】
/// ============================================================
/// 数据库里那条记录带着 <c>FileHash</c>（内容指纹）和时长 / 采样率 / 位深等
/// metadata。搬家只是换了个路径，这些东西【一个都没变】。
///
/// 所以新记录必须【继承】它们，而不是走扫描那条 INSERT 路径
/// （扫描的 INSERT 把 Hash 和 metadata 全写成 NULL，因为它压根没读过文件内容）。
/// 这里用的是 <c>UpsertMergedFile</c> —— 全项目唯一一条「沿用源 Hash + Attributes」
/// 的写库路径。
///
/// ⚠️ 丢 Hash 的后果远比「少一个数字」严重：
/// 包对比那边，<c>HashKnown == false</c> 的文件会被判成【内容冲突】
/// 而不是【相同】（见 <c>FolderComparison.Build</c>）。于是一次搬家会让
/// 两个本来「完全相同」的包凭空多出一堆「内容冲突」，
/// 而冲突会阻断「目标包是否已包含源包」的判定 —— 合并功能直接不可用。
///
/// ============================================================
/// 【为什么不用「局部扫描」来同步数据库】
/// ============================================================
/// 扫描的写库路径 <c>ScanWorkspace</c> 有一个刻意的设计：文件变了就
/// <c>FileHash = NULL</c>，新文件直接 INSERT 成没有 Hash 的记录。
/// 那对「发现外部变化」是对的（内容可能真的变了，旧 Hash 不再可信），
/// 但对「我刚搬完一个文件」是错的 —— 内容没变，Hash 仍然有效。
/// 所以移动的主通道是【本服务】，局部扫描只负责事后校正（需求 §三 / §十四）。
///
/// ============================================================
/// 【它绝不做什么】
/// ============================================================
///   · 绝不覆盖：目标位置已经有东西就拒绝（底层 <c>File.Move</c> 两参数重载，
///     语言层面就没有覆盖的能力）；
///   · 绝不跨卷（需求 §七）；
///   · 绝不删除旧记录：旧记录只是被标成 <c>MISSING</c>（需求 §九）；
///   · 绝不重算 Hash（需求 §八 / §十 / §十七）；
///   · 绝不在数据库同步失败时反向把文件搬回去（需求 §十二 / §十三）；
///   · 绝不做撤销（需求 §十九：Move Undo 明确不做）；
///   · 绝不在移动一个文件的时候去扫整个库、重算全表 Hash、
///     或者跑一次 <c>GROUP BY FileHash</c>（需求 §二十四）。
/// </summary>
public interface IFileMoveService
{
    /// <summary>
    /// 算一份移动计划。<b>纯只读</b>：不碰文件、不写数据库。
    ///
    /// 可以随便反复调用 —— 界面要在用户点按钮之前就把结论显示出来。
    /// </summary>
    FileMovePlan BuildPlan(FileMoveRequest request);

    /// <summary>
    /// 执行移动。
    ///
    /// 执行的是【传进来的这份计划】，而且执行前会把每一条前置条件
    /// 按当下的磁盘与数据库状态【重新校验一遍】——
    /// 绝不拿用户点按钮那一刻的快照去动文件。
    ///
    /// 不抛异常：所有结局都在返回值里。
    /// </summary>
    Task<FileMoveResult> ExecuteAsync(
        FileMovePlan plan,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IFileMoveService" />
public sealed class FileMoveService : IFileMoveService
{
    private readonly DatabaseService _database;
    private readonly IFileMover _mover;
    private readonly OperationGate _gate;

    /// <summary>
    /// 建立移动服务。
    /// </summary>
    /// <param name="database">数据库服务。</param>
    /// <param name="mover">真正搬东西的实现（测试里可以注入一个「一定失败」的）。</param>
    /// <param name="gate">
    /// 操作闸门。
    ///
    /// ⚠️ 这个参数【刻意不给默认值】：一旦有默认值，调用方就会在不知情的情况下
    /// 拿到一个【只属于它自己】的闸门，互斥保护形同虚设，而且不会有任何报错。
    /// 生产环境必须传入 <c>AppServices</c> 里那一个共享实例。
    /// </param>
    public FileMoveService(DatabaseService database, IFileMover mover, OperationGate gate)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(mover);
        ArgumentNullException.ThrowIfNull(gate);

        _database = database;
        _mover = mover;
        _gate = gate;
    }

    // ================================================================
    // 第一阶段：算计划（只读）
    // ================================================================

    /// <inheritdoc />
    public FileMovePlan BuildPlan(FileMoveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ---------- 1 / 2. 两个路径都必须能被规范化成绝对路径 ----------
        // Normalize 会解析 . 和 ..，所以 "H:\SFX\..\..\Windows\a.wav" 会被还原成
        // "H:\Windows\a.wav" —— 后面「在不在库里」的判断拿到的就是还原后的路径，
        // 靠 ".." 逃逸出去这条路在这里就断了（复用 Step 1 的同一套能力）。
        var sourcePath = TryNormalize(request.SourceFullPath);

        if (sourcePath is null)
        {
            return Blocked(request, request.SourceFullPath, request.TargetFullPath,
                FileMoveBlockReason.InvalidSourcePath);
        }

        var targetPath = TryNormalize(request.TargetFullPath);

        if (targetPath is null)
        {
            return Blocked(request, sourcePath, request.TargetFullPath,
                FileMoveBlockReason.InvalidTargetPath);
        }

        // ---------- 3. 目标不能就是源 ----------
        // ⚠️ 这一条同时也是「大小写只差一点的重命名」的拦路虎（NTFS 不区分大小写，
        // H:\SFX\A.wav 和 H:\SFX\a.wav 是同一个文件）。那种情况下后面
        // 「目标不存在」也会拦下来，所以行为是一致的：拒绝，不会误搬。
        if (PathHelper.AreSame(sourcePath, targetPath))
        {
            return Blocked(request, sourcePath, targetPath, FileMoveBlockReason.TargetIsSource);
        }

        // ---------- 4. 源和目标必须在同一个卷上 ----------
        // ⚠️ 这一条排在很前面，虽然需求 §四 的流程把它列在最后。
        // 理由是它【只靠路径就能判】，而且它是本版本一条硬性的能力边界：
        // 跨卷的 File.Move 底层是「复制 + 删原件」，需要两倍空间、不再原子、
        // 中途失败会留下半份文件。先把它判掉，用户拿到的就是那句最根本的原因
        // （「当前版本不支持跨磁盘移动。」），而不是一条拐了几个弯的别的原因。
        // 底层实现（FileSystemFileMover）里还有同样的一道，双保险。
        if (!PathHelper.SameVolume(sourcePath, targetPath))
        {
            return Blocked(request, sourcePath, targetPath, FileMoveBlockReason.CrossVolume);
        }

        // ---------- 5. 源记录必须在 ----------
        var source = _database.GetFileByPath(request.LibraryId, sourcePath);

        if (source is null)
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.SourceNotInDatabase);
        }

        // ---------- 6. 源记录必须是 ACTIVE ----------
        // DELETED / MISSING / UNREADABLE 的文件不该被「搬家」：
        // 前两种它根本不在原位置，第三种说明上次读它有麻烦。
        // 与其猜，不如让用户先扫一遍把它变成 ACTIVE。
        if (!string.Equals(source.Status, FileStatuses.Active, StringComparison.Ordinal))
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.SourceNotActive, detail: source.Status, source: source);
        }

        // ---------- 7. 磁盘上的源文件必须和数据库说的一致 ----------
        var onDisk = InspectSource(sourcePath, source);

        if (onDisk is { } blocked)
        {
            return Blocked(request, sourcePath, targetPath, blocked, source: source);
        }

        // ---------- 8. 目标位置绝不能已经有东西 ----------
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.TargetExists, source: source);
        }

        // ---------- 9. 目标必须落在一个【已注册的音频库】里面 ----------
        var targetLibrary = _database.FindLibraryContaining(targetPath);

        if (targetLibrary is null)
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.TargetNotInAnyLibrary, source: source);
        }

        // ---------- 10. 而且必须是【同一个】库 ----------
        if (targetLibrary.Id != request.LibraryId)
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.TargetInDifferentLibrary,
                detail: targetLibrary.Name,
                source: source,
                targetLibrary: targetLibrary);
        }

        // ---------- 11. 再用 Step 1 那套范围校验确认一次 ----------
        // FindLibraryContaining 已经答过「在不在库里」，这里再走一次
        // ScanScope.Resolve 是刻意的重复：它保证「目标所在的目录」是通过
        // 和局部扫描【完全同一套】规则判出来的（同一个 Normalize、
        // 同一个 IsSameOrDescendantOf、同一句拒绝文案），
        // 而不是在这里又长出一套「在不在库里」的判断。
        var targetDirectory = Path.GetDirectoryName(targetPath);

        if (string.IsNullOrEmpty(targetDirectory))
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.InvalidTargetPath, source: source);
        }

        var scope = ScanScope.Resolve(new[] { targetDirectory }, targetLibrary.RootPath);

        if (!scope.IsValid)
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.TargetNotInAnyLibrary,
                detail: scope.ErrorMessage,
                source: source,
                targetLibrary: targetLibrary);
        }

        // ---------- 12. 目标扩展名必须是本程序支持的音频格式 ----------
        // ⚠️ 这一条是【本 Step 主动加的】，需求 §六 的清单里没有。
        // 加它的理由：数据库里那条记录的 Extension 是从文件名推出来的，
        // 而扫描只枚举受支持的扩展名。把 kick.wav 改成 kick.wav.bak，
        // 文件明明还在磁盘上，下一次扫描却看不到它 —— 于是那条 ACTIVE 记录
        // 会被 MarkMissing 标成 MISSING。用户会看到「我的文件丢了」，
        // 而它其实就躺在原地。这是数据完整性问题，不是偏好问题，所以拦下来。
        var targetExtension = Path.GetExtension(targetPath);

        if (!AudioFileExtensions.IsSupportedExtension(targetExtension))
        {
            return Blocked(request, sourcePath, targetPath,
                FileMoveBlockReason.TargetExtensionNotSupported,
                detail: string.IsNullOrEmpty(targetExtension) ? "（没有扩展名）" : targetExtension,
                source: source,
                targetLibrary: targetLibrary);
        }

        return FileMovePlan.Ready(request.LibraryId, sourcePath, targetPath, source, targetLibrary);
    }

    // ================================================================
    // 第二阶段：执行（写）
    // ================================================================

    /// <inheritdoc />
    public Task<FileMoveResult> ExecuteAsync(
        FileMovePlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // 一次移动就是一次 rename，耗时在毫秒级，但它仍然是【会动用户文件】的事，
        // 所以照样放到线程池上跑，绝不在界面线程上碰磁盘。
        //
        // 传 CancellationToken.None：取消由我们自己在这段代码的开头判断。
        // 传进去的话，一个「刚好在开跑的一瞬间被取消」的任务会被直接标记成 Canceled，
        // 连一句「什么都没做」的结果都拿不到。
        return Task.Run(() => Execute(plan, cancellationToken), CancellationToken.None);
    }

    private FileMoveResult Execute(FileMovePlan plan, CancellationToken cancellationToken)
    {
        // ---------- 0. 计划本身就不允许执行 ----------
        if (!plan.CanExecute)
        {
            return FileMoveResult.Rejected(
                plan,
                plan.BlockReason,
                plan.BlockMessage ?? FileMoveMessages.Describe(plan.BlockReason));
        }

        // ---------- 1. 取消 ----------
        // ⚠️ 只在这里判一次。真正的 File.Move 一旦开始就不能被取消，
        // 也不该被取消：它是原子的，中途「取消」只会让调用方对
        // 「文件到底在哪」产生怀疑。
        if (cancellationToken.IsCancellationRequested)
        {
            return FileMoveResult.Rejected(
                plan, FileMoveBlockReason.None, "操作已取消，磁盘和数据库都没有被改动。");
        }

        // ---------- 2. 取操作闸门（需求 §十八：Core 层的互斥保护） ----------
        // 拿不到就【一步都不走】。绝不排队等 —— 见 OperationGate 上的长注释。
        using var lease = _gate.TryEnter(OperationGate.ScopeFileMove);

        if (lease is null)
        {
            return FileMoveResult.Rejected(
                plan,
                FileMoveBlockReason.None,
                $"另一个任务正在进行中（{_gate.CurrentOperation}），本次移动没有开始，"
                + "磁盘和数据库都没有被改动。");
        }

        // ---------- 3. 重新校验（防「计划是旧的」） ----------
        // 从用户看到计划到点下按钮可能过了几分钟。这一段里的每一条判断
        // 都必须在【动手之前】用当下的状态重做一遍。
        FileMoveResult? recheck;

        try
        {
            recheck = Recheck(plan);
        }
        catch (Exception exception)
        {
            // 本方法的承诺是「不抛异常，所有结局都在返回值里」。
            // 重新校验时数据库出错 ⇒ 我们【拒绝动手】，而且什么都没改过。
            return FileMoveResult.Failed(
                plan, $"重新校验源文件时出错（{exception.GetType().Name}：{exception.Message}），已拒绝移动。");
        }

        if (recheck is not null)
        {
            return recheck;
        }

        // ---------- 4. 真正的动作 ----------
        FileMoveAttempt attempt;

        try
        {
            attempt = _mover.Move(plan.SourcePath, plan.TargetPath);
        }
        catch (Exception exception)
        {
            // 接口约定实现不抛异常；真抛了也按「没搬成」处理。
            // ⚠️ 这里【不】再去看磁盘：抛异常时我们对「文件到底在哪」没有把握，
            //    而按失败处理是唯一安全的假设 —— 数据库保持原样，
            //    后面一次扫描会把磁盘上的真实情况对上。
            return FileMoveResult.Failed(
                plan, $"移动时出错（{exception.GetType().Name}：{exception.Message}），数据库没有被改动。");
        }

        if (!attempt.Succeeded)
        {
            // 失败顺序 A：文件系统没搬成 ⇒ 数据库一个字节都不写。
            return FileMoveResult.Failed(plan, attempt.Message);
        }

        // ---------- 5. 后置条件（失败顺序 B：搬了，但结果不符合预期） ----------
        if (File.Exists(plan.SourcePath) || !File.Exists(plan.TargetPath))
        {
            return FileMoveResult.Failed(
                plan,
                "移动之后的结果与预期不符（源文件仍然存在，或目标位置没有文件）。"
                + "已停止同步数据库，请重新扫描校正。");
        }

        // ---------- 6. 数据库同步（失败顺序 C） ----------
        return SyncDatabase(plan, attempt.CreatedDirectory);
    }

    /// <summary>
    /// 动手之前把 <see cref="FileMovePlan"/> 里的每一条判断重做一遍。
    ///
    /// 返回 null 表示「一切照旧，可以动手」。
    ///
    /// ⚠️ 这里【只信磁盘和数据库当下的事实】，绝不因为「计划里说可以」
    /// 就放行。计划是一份快照，快照会过期。
    /// </summary>
    private FileMoveResult? Recheck(FileMovePlan plan)
    {
        var record = _database.GetFileByPath(plan.LibraryId, plan.SourcePath);

        if (record is null)
        {
            return FileMoveResult.Failed(
                plan, "源文件的数据库记录已经不在了（可能被别的操作改动过），已拒绝移动。");
        }

        if (!string.Equals(record.Status, FileStatuses.Active, StringComparison.Ordinal))
        {
            return FileMoveResult.Failed(
                plan, $"源文件的记录状态已经变成 {record.Status}，已拒绝移动。");
        }

        // 记录本身有没有在「算计划」之后被动过
        if (record.FileSize != plan.Source!.FileSize || record.ModifiedTime != plan.Source.ModifiedTime)
        {
            return FileMoveResult.Failed(plan, FileMoveMessages.SourceChanged);
        }

        var blocked = InspectSource(plan.SourcePath, record);

        if (blocked is { } reason)
        {
            return FileMoveResult.Failed(plan, FileMoveMessages.Describe(reason));
        }

        if (File.Exists(plan.TargetPath) || Directory.Exists(plan.TargetPath))
        {
            return FileMoveResult.Failed(plan, FileMoveMessages.TargetExists);
        }

        return null;
    }

    /// <summary>
    /// 把「文件已经在磁盘上搬好了」这件事同步进数据库。
    ///
    /// ============================================================
    /// 【三步的顺序是刻意的，而且【不】做成一个事务】
    /// ============================================================
    ///   ① 目标位置 upsert 一条记录（沿用源记录的 Hash + metadata）；
    ///   ② 旧记录标成 MISSING（不删）；
    ///   ③ 写一条 MOVE_FILE 操作日志。
    ///
    /// 为什么不用 <c>BeginBatch</c> 包成一个事务：<c>EndBatch</c> 是
    /// 【无条件提交】的（异常时也提交），包起来并不会得到原子性，
    /// 只会让人误以为有。而这三条语句各自都很便宜，逐条写反而更诚实。
    ///
    /// 顺序的好处是：不管在第几步失败，数据库都【朝着正确的方向】偏了一点点，
    /// 而不是偏到一个自相矛盾的状态：
    ///   · ① 就失败 → 什么都没写；旧记录仍是 ACTIVE 但磁盘上没有它，
    ///     下一次扫描会把它标成 MISSING（正确）；
    ///   · ② 就失败 → 目标记录已经对了，旧记录多挂一会儿，同样由扫描纠正；
    ///   · ③ 就失败 → 两条文件记录都已经是对的，只少一条日志。
    /// </summary>
    private FileMoveResult SyncDatabase(FileMovePlan plan, bool createdDirectory)
    {
        // ---------- 新记录的大小与修改时间：直接沿用【源记录】，绝不重新读磁盘 ----------
        // ============================================================
        // ⚠️⚠️ 这是实测踩出来的坑，不是洁癖。原来的写法是
        //      `new FileInfo(plan.TargetPath).LastWriteTime`，看着天经地义
        //      （「数据库是状态记录，当然要去问文件系统当下的事实」），
        //      但它会让「搬一次家就把这个文件的内容指纹弄丢」，而且一声不响。
        //
        // 实测（真实文件系统，E: 卷）：刚做完 File.Move 的那一瞬间，
        // 文件系统返回的 LastWriteTime 【不是这个文件真实的值】——
        // 它会返回「当前时刻」，比真实值晚约 1 秒，几毫秒之后才稳定下来。
        //
        //   移动前 磁盘 17:54:09.630 / 库 17:54:09.630   ← 一致
        //   移动后 磁盘 17:54:09.630 / 库 17:54:10.630   ← 库多了一秒！
        //
        // 注意：同卷 rename 本身【是】保留时间戳的 ——
        // 单独测「写文件 → 等 1.5 秒 → File.Move」，前后都是同一个值。
        // 只有「紧接着 rename 立刻读」才会读到错的值。所以这不是 File.Move 的错，
        // 而是「读得太早」的错。
        //
        // 后果：数据库里存了一个比磁盘晚 1 秒的修改时间。下一次局部扫描
        // （需求 §十四：移动之后只扫两侧的直接父目录）会发现
        // 「磁盘上的修改时间 ≠ 数据库里的」，于是判定「这个文件变了」→
        // UpdateChanged → FileHash = NULL。**一次搬家，内容指纹就没了。**
        // 而丢 Hash 的后果远不止少一个数字：包对比里 HashKnown == false 的文件
        // 会被判成「内容冲突」而不是「相同」，合并功能直接不可用（见本类顶部说明）。
        //
        // ============================================================
        // 【正确做法：沿用源记录的值】
        // ============================================================
        //   ① 移动不改变文件内容，同卷 rename 也不改变文件的时间戳；
        //   ② 动手之前 Recheck 刚刚校验过「磁盘上的大小 + 修改时间 == 源记录」；
        //   ③ 所以源记录里的这两个值【就是】磁盘上的真实值 ——
        //      已经确认过了，不需要、也不应该再去问一次。
        //
        // 这样写出来的新记录和源记录逐位相同，下一次扫描必定判定为「没变」。
        // ⚠️ 判据从「重新读磁盘」换成「沿用已验证的源记录」，是为了让
        //    「数据库记录的状态」和「磁盘的真实状态」保持一致 ——
        //    两者本来就是同一个值，重新读一次只会引入上面那个读取时机问题。
        var source = plan.Source!;
        var targetSize = source.FileSize;
        var targetModified = source.ModifiedTime;
        var batchId = BatchId.New();

        // ---------- ① 目标位置：沿用源记录的 Hash 与 metadata ----------
        long targetId;

        try
        {
            targetId = _database.UpsertMergedFile(
                libraryId: plan.LibraryId,
                fullPath: plan.TargetPath,
                filename: Path.GetFileName(plan.TargetPath),
                fileSize: targetSize,
                modifiedTime: targetModified,
                fileHash: source.FileHash,
                attributes: AttributesOf(source));
        }
        catch (Exception exception)
        {
            return FileMoveResult.NotSynced(plan, targetSize, DescribeFailure("登记目标位置的记录", exception));
        }

        // ---------- ② 旧记录 → MISSING（【绝不删除】） ----------
        try
        {
            _database.UpdateFileStatus(source.Id, FileStatuses.Missing);
        }
        catch (Exception exception)
        {
            return FileMoveResult.NotSynced(plan, targetSize, DescribeFailure("把旧记录标成 MISSING", exception));
        }

        // ---------- ③ 操作日志 ----------
        // FileStatus 写 ACTIVE：这条日志说的是「操作完成后这个文件是什么状态」，
        // 而移动完之后它在磁盘上好好的、在数据库里也是 ACTIVE 的。
        // （和回收站那几条写 DELETED 是同一个语义，只是结果不同。）
        try
        {
            _database.AddOperation(new OperationModel
            {
                BatchId = batchId,
                OperationType = OperationTypes.MoveFile,
                OperatedTime = DateTime.Now,
                OriginalPath = plan.SourcePath,
                TargetPath = plan.TargetPath,
                FileStatus = FileStatuses.Active,
                FileSize = targetSize,
            });
        }
        catch (Exception exception)
        {
            return FileMoveResult.NotSynced(plan, targetSize, DescribeFailure("写操作日志", exception));
        }

        return FileMoveResult.Moved(plan, targetId, batchId, targetSize, createdDirectory);
    }

    // ================================================================
    // 移动之后该扫哪几个目录（需求 §十四 / §十五）
    // ================================================================

    /// <summary>
    /// 移动完之后，为了校正数据库【最小】需要确认哪几个目录。
    ///
    /// ============================================================
    /// 【为什么是「源和目标的直接父目录」这两个】
    /// ============================================================
    /// 搬一个文件，磁盘上发生变化的只有两件事：源目录少了一个文件、
    /// 目标目录多了一个文件。别的地方一个字节都没动 ——
    /// 所以别的地方的数据库状态不可能因为这次移动而变旧。
    ///
    /// 这就是「最小范围」的含义：扫这两个目录就足够，而且必须只扫这两个。
    /// ⚠️ 不许扫整个 H:、不许扫整个音频库、更不许扫别的库
    /// （需求 §十五）——那等于为了搬一个 4 KB 的文件去遍历 53 万个文件。
    ///
    /// ⚠️ 同一个目录里的重命名（A\kick.wav → A\kick2.wav）两个父目录是同一个，
    /// 这时只返回一个 —— 扫两遍同一个目录纯粹是浪费。
    ///
    /// ⚠️ 返回的是【目录】而不是文件路径：扫描是按目录出发的
    /// （<c>ScanScope</c> 接受的是目录），把一个文件路径当扫描起点会让
    /// <c>Directory.EnumerateFiles</c> 直接报错。
    /// </summary>
    /// <param name="sourcePath">移动前的路径。</param>
    /// <param name="targetPath">移动后的路径。</param>
    public static IReadOnlyList<string> SuggestedScanRoots(string sourcePath, string targetPath)
    {
        var roots = new List<string>(2);

        foreach (var path in new[] { sourcePath, targetPath })
        {
            string? parent;

            try
            {
                parent = Path.GetDirectoryName(PathHelper.Normalize(path));
            }
            catch (Exception)
            {
                continue;
            }

            if (string.IsNullOrEmpty(parent))
            {
                continue;
            }

            if (!roots.Any(existing => PathHelper.AreSame(existing, parent)))
            {
                roots.Add(parent);
            }
        }

        return roots;
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>规范化；失败返回 null（绝不抛给调用方）。</summary>
    private static string? TryNormalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return PathHelper.Normalize(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 看磁盘上的源文件是不是还和记录里说的一样。
    ///
    /// 返回 null 表示「一致」；否则返回该拒绝的原因。
    ///
    /// ⚠️ 判据是【大小 + 修改时间】，两个都要对。
    /// 只比大小会漏掉「换了同样大小的另一个文件」；
    /// 只比时间会漏掉「同一次写入里改了内容」。
    /// 这和增量扫描用的是同一对判据 —— 数据库里存的修改时间已经截断到毫秒，
    /// 所以这里也必须用 <see cref="SqliteTime.TruncateToMilliseconds"/> 对齐，
    /// 否则每次比较都会差那么一点点（NTFS 的精度是 100 纳秒）。
    /// </summary>
    private static FileMoveBlockReason? InspectSource(string sourcePath, FileModel record)
    {
        FileInfo info;

        try
        {
            info = new FileInfo(sourcePath);

            if (!info.Exists)
            {
                return FileMoveBlockReason.SourceMissingOnDisk;
            }
        }
        catch (Exception)
        {
            return FileMoveBlockReason.SourceMissingOnDisk;
        }

        var modified = SqliteTime.TruncateToMilliseconds(info.LastWriteTime);

        if (info.Length != record.FileSize || modified != record.ModifiedTime)
        {
            return FileMoveBlockReason.SourceChanged;
        }

        return null;
    }

    private static FileMovePlan Blocked(
        FileMoveRequest request,
        string sourcePath,
        string targetPath,
        FileMoveBlockReason reason,
        string? detail = null,
        FileModel? source = null,
        LibraryModel? targetLibrary = null) =>
        FileMovePlan.Blocked(
            request.LibraryId,
            sourcePath,
            targetPath,
            reason,
            FileMoveMessages.Describe(reason, detail),
            source,
            targetLibrary);

    /// <summary>把源记录的六个技术属性原样取出来（一个都不重新算）。</summary>
    private static AudioAttributes AttributesOf(FileModel file) => new(
        file.Duration,
        file.SampleRate,
        file.BitDepth,
        file.Channels,
        file.Format,
        file.Bitrate);

    private static string DescribeFailure(string what, Exception exception) =>
        $"{what}时出错（{exception.GetType().Name}：{exception.Message}）。";
}
