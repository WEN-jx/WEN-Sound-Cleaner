namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 后台任务之间的【操作闸门】：同一时刻只允许一个「会动文件、或者会大范围读写数据库」
/// 的任务在跑。
///
/// ============================================================
/// 【为什么必须有它，而且必须在 Core 层】
/// ============================================================
/// 界面上的按钮当然会互相禁用（扫描的时候「移动」是灰的）。但那【不是】保护：
///   · 按钮的可用性只是一次属性求值，从「求值通过」到「任务真的跑起来」
///     中间隔着一次 <c>Task.Run</c> 派发；
///   · 同一个程序可能有不止一个入口（托盘菜单、快捷键、以后的多窗口）；
///   · 最要紧的是：Core 是产品本身，界面只是可替换的外壳。
///     如果互斥只写在界面里，那么换一个宿主（命令行、测试、脚本）
///     这条规则就凭空消失了。
/// 所以闸门住在 Core，由 Core 的服务【自己】去取。
///
/// ============================================================
/// 【它到底防的是什么事故】
/// ============================================================
/// 扫描（<c>AudioScanService</c>）会：遍历磁盘 → 在临时表里记「见过」→
/// 按「数据库里有、这次没见过」把文件标成 MISSING。
/// 文件移动（<c>FileMoveService</c>）会：把文件搬到新位置 → 把旧记录标成 MISSING、
/// 在新位置建一条 ACTIVE 记录。
///
/// 两件事【同时】跑就会出现这样的交错：
///   1. 移动把源文件搬走了，还没来得及改数据库；
///   2. 扫描正好走到源文件那个目录，发现「磁盘上没有这个文件」；
///   3. 扫描把它标成 MISSING（没错），接着扫描结束；
///   4. 移动这才把新记录写进去。
/// 结果不一定坏，但只要交错顺序换一下（扫描在移动写完新记录【之后】才枚举那个目录，
/// 却没来得及看到新文件），就会出现「新记录刚建好就被标成 MISSING」——
/// 用户看到的是「我明明搬成功了，程序说文件丢了」。
///
/// 这类事故的共同点：**两个任务对「磁盘 + 数据库」这一对东西有相反的假设**。
/// 闸门就是让它们排队的。
///
/// ============================================================
/// 【为什么是「拿不到就走」，而不是「排队等」】
/// ============================================================
/// 扫描动辄几分钟。如果移动选择「等扫描跑完」，用户按一下按钮会石沉大海，
/// 既没有进度也没有反馈，只能以为程序死了。
/// 所以 <see cref="TryEnter"/> 是【非阻塞】的：拿不到就如实告诉用户
/// 「另一个任务正在进行中（正在扫描）」，一步都不走。
/// 这是刻意的选择 —— 宁可让用户看到一句明确的话，也不要让他对着一个没反应的界面猜。
///
/// ============================================================
/// 【它覆盖什么（R1 之后）】
/// ============================================================
/// V1.6 Step 2 时闸门只管【扫描 ↔ 文件操作】这一对。
/// V1.6 Step 3 R1 把范围扩到【所有会动文件、或者会大范围读写数据库的操作】：
///   · 扫描（<c>AudioScanService</c>，全库与局部共用一把）：<see cref="ScopeScan"/>；
///   · 文件移动（<c>FileMoveService</c>）：<see cref="ScopeFileMove"/>；
///   · 算 Hash（<c>AudioHashService</c>）：<see cref="ScopeHash"/>；
///   · 重复清理（<c>CleanupService</c>）：<see cref="ScopeCleanup"/>；
///   · 音效包合并（<c>MergeService</c>）：<see cref="ScopeMerge"/>；
///   · metadata 补读（<c>AudioMetadataBackfillService</c>）：<see cref="ScopeBackfill"/>；
///   · 空文件夹清理（<c>EmptyFolderCleanupService</c>）：<see cref="ScopeEmptyFolderCleanup"/>。
///
/// ⚠️ 仍然【不在】闸门范围内的是【只读】操作：查文件列表、算重复摘要、
///    聚合音效包关系、读库摘要…… 它们不改磁盘、不写库，放进闸门只会白白被阻塞
///    （R1 需求 §三.7 明确禁止扩大锁的范围去阻塞无关只读操作）。
///
/// ============================================================
/// 【工作流级互斥：为什么需要「可嵌套作用域」】
/// ============================================================
/// 文件移动的完整链路是
///     文件系统移动 → 数据库同步 → 局部扫描 → 音效包关系刷新（界面）。
/// 前两步由 <c>FileMoveService</c> 做（它自己取 <see cref="ScopeFileMove"/>），
/// 第三步由 <c>AudioScanService</c> 做（它自己取 <see cref="ScopeScan"/>）。
///
/// 如果不在外层再拿一把锁，两步之间就有一个【闸门空闲的窗口】——
/// 别的操作可能在这期间插进来，让移动后的复核扫描失败（结果退化成
/// 「未能确认」，不是数据损坏，但也不理想）。
///
/// 而闸门【不可重入】：外层若直接再套一层 <see cref="TryEnter"/>，
/// 里面那两个服务会当场拿不到锁、双双失败 —— 这正是 R1 需求 §三.2 明令禁止的做法。
///
/// 所以这里给出的【最小架构调整】是 <see cref="BeginNestedScope"/>：
/// 工作流开一个可嵌套作用域并拿走闸门，作用域【内部】的 TryEnter 变成嵌套获取。
/// 于是「工作流全程持闸、内部服务照常自保」同时成立，窗口被彻底关掉。
/// 没有引入任何新的锁类型 —— 仍然只有这一个 <see cref="SemaphoreSlim"/>。
///
/// ============================================================
/// 【为什么不是静态单例】
/// ============================================================
/// 静态单例会让【并行的单元测试】互相抢闸门：xUnit 默认并行跑不同的测试类，
/// 一个测试类握着闸门不放手，另一个测试类就会莫名其妙地失败，
/// 而且失败信息（「另一个任务正在进行中」）看起来和被测逻辑毫无关系。
/// 所以闸门是【注入】的：生产环境由 <c>AppServices</c> 造一个、发给所有需要它的服务；
/// 测试各造各的。
/// ⚠️ 代价是：谁忘了把它传进去，谁就【没有】互斥保护。
/// 所以需要保护的服务，构造参数【不要】给它默认值（详见 <c>FileMoveService</c>）。
/// </summary>
public sealed class OperationGate
{
    /// <summary>扫描任务的闸门名。用于给用户看的提示文字。</summary>
    public const string ScopeScan = "扫描";

    /// <summary>文件移动的闸门名。</summary>
    public const string ScopeFileMove = "移动文件";

    /// <summary>算 Hash 的闸门名（R1：V1.6 Step 3 之后纳入统一互斥）。</summary>
    public const string ScopeHash = "算 Hash";

    /// <summary>重复清理的闸门名（R1）。</summary>
    public const string ScopeCleanup = "清理重复文件";

    /// <summary>音效包合并的闸门名（R1）。</summary>
    public const string ScopeMerge = "合并音效包";

    /// <summary>metadata 补读的闸门名（R1）。</summary>
    public const string ScopeBackfill = "补读音频信息";

    /// <summary>空文件夹清理的闸门名（R1）。</summary>
    public const string ScopeEmptyFolderCleanup = "清理空文件夹";

    /// <summary>整包清理的闸门名。</summary>
    public const string ScopePackageCleanup = "清理音效包";

    /// <summary>从回收站恢复文件的闸门名。</summary>
    public const string ScopeRestore = "恢复文件";

    /// <summary>一键智能归并清理的闸门名。</summary>
    public const string ScopeConsolidation = "一键智能归并";

    /// <summary>
    /// 补齐文件身份映射的闸门名。
    ///
    /// 它是一次【写库】维护动作（给还没有身份的记录补建映射行），
    /// 和扫描一样会大范围碰 Files / FileAssetMap 两张表，所以必须排在闸门里 ——
    /// 否则它可能正好在扫描提交中途插进去，让两边都撞上「database is locked」。
    /// </summary>
    public const string ScopeAssetIdentity = "补齐文件身份";

    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>
    /// 本异步流是否处在「可嵌套作用域」里（由 <see cref="BeginNestedScope"/> 开启）。
    ///
    /// 它存在的唯一理由是：一个【工作流】要在自己的整个生命周期里独占闸门，
    /// 而它内部还要调用那些【自己也会取闸门】的服务
    /// （<c>FileMoveService</c> 取 ScopeFileMove、<c>AudioScanService</c> 取 ScopeScan）。
    /// 闸门本身【不可重入】，所以必须有一种办法把「这是我自己人」和
    /// 「这是另一个任务」区分开 —— 见 <see cref="TryEnter"/>。
    /// </summary>
    private readonly AsyncLocal<object?> _nestedToken = new();

    /// <summary>当前持有者。普通独立调用为 null；可嵌套作用域内为那个作用域的令牌。</summary>
    private object? _owner;

    private string? _current;

    /// <summary>闸门被获取的层数：最外层获取置 1，嵌套获取逐层 +1，释放到 0 才真正放行。</summary>
    private int _depth;

    /// <summary>此刻是否有任务握着闸门。</summary>
    public bool IsBusy => _semaphore.CurrentCount == 0;

    /// <summary>
    /// 此刻握着闸门的那个任务叫什么（没有则为 null）。
    ///
    /// 只用于拼给用户看的提示（「另一个任务正在进行中（正在扫描）」），
    /// 不参与任何判断 —— 所以读到一个瞬时值也没关系，用 <see cref="Volatile"/> 保可见性即可。
    /// </summary>
    public string? CurrentOperation => Volatile.Read(ref _current);

    /// <summary>
    /// 试着取得闸门。<b>不等待</b>：已经被别的任务拿走时立刻返回 null。
    ///
    /// 拿到之后【必须】释放 —— 用 <c>using</c> 包起来，见 <see cref="OperationGateLease"/>。
    /// </summary>
    /// <param name="scope">
    /// 这次操作的名字，会出现在提示文字里。请用本类的常量
    /// （<see cref="ScopeScan"/> / <see cref="ScopeFileMove"/> / <see cref="ScopeHash"/> /
    /// <see cref="ScopeCleanup"/> / <see cref="ScopeMerge"/> / <see cref="ScopeBackfill"/> /
    /// <see cref="ScopeEmptyFolderCleanup"/>），不要现编字符串。
    /// </param>
    /// <remarks>
    /// 【可嵌套】：如果本调用处在 <see cref="BeginNestedScope"/> 开启的作用域里、
    /// 而且那把闸门【就是这个作用域拿走的】，那么这次获取会被当成
    /// 【嵌套获取】直接成功（不碰信号量、不改变提示文字）。
    /// 这正是「工作流全程持闸、内部服务照常取闸」能同时成立的原因。
    ///
    /// ⚠️ 作用域【之外】的调用永远拿不到这种优待：它要么拿到信号量，
    ///    要么老老实实返回 null。所以「另一个任务正在进行中」这条判断
    ///    对所有非工作流内部的调用依然有效。
    /// </remarks>
    public OperationGateLease? TryEnter(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        var token = _nestedToken.Value;

        // 同一个嵌套作用域已经握着闸门 ⇒ 嵌套获取，直接成功。
        if (token is not null && ReferenceEquals(Volatile.Read(ref _owner), token))
        {
            Interlocked.Increment(ref _depth);
            return new OperationGateLease(this);
        }

        if (!_semaphore.Wait(0))
        {
            return null;
        }

        Volatile.Write(ref _current, scope);
        Volatile.Write(ref _owner, token);
        Volatile.Write(ref _depth, 1);
        return new OperationGateLease(this);
    }

    /// <summary>
    /// 开始一段【可嵌套的操作作用域】。
    ///
    /// 在这段作用域里（含它 await 出去的所有调用），
    /// <see cref="TryEnter"/> 会把自己人当成嵌套获取。用法（见 <c>FileMoveWorkflow</c>）：
    ///
    /// <code>
    /// using var nested = _gate.BeginNestedScope();
    /// using var lease = _gate.TryEnter(OperationGate.ScopeFileMove);
    /// // …这里调用 FileMoveService / AudioScanService，它们自己取的闸门都会变成嵌套获取…
    /// </code>
    ///
    /// ⚠️ 作用域【本身不占闸门】—— 真正占闸门的是随后那次 <see cref="TryEnter"/>。
    ///    所以「作用域开着但闸门被别的任务拿走」时，TryEnter 依然如实返回 null。
    /// </remarks>
    public IDisposable BeginNestedScope()
    {
        _nestedToken.Value = new object();
        return new NestedScope(this);
    }

    /// <summary>
    /// 释放闸门。只有 <see cref="OperationGateLease"/> 会调它。
    ///
    /// ⚠️ 先把名字清掉再放行：反过来的话，下一个任务可能已经写好自己的名字，
    /// 却被我们这一句覆盖成 null，提示文字就会莫名其妙地少一截。
    ///
    /// ⚠️ 只有在【层数归零】时才真正放行：嵌套获取的那些凭证先释放时，
    ///    闸门必须继续由本作用域持有。
    /// </summary>
    internal void Release()
    {
        if (Interlocked.Decrement(ref _depth) > 0)
        {
            return;
        }

        Volatile.Write(ref _current, null);
        Volatile.Write(ref _owner, null);
        _semaphore.Release();
    }

    /// <summary><see cref="BeginNestedScope"/> 的凭证：离开作用域时把令牌清掉。</summary>
    private sealed class NestedScope : IDisposable
    {
        private OperationGate? _gate;

        internal NestedScope(OperationGate gate) => _gate = gate;

        public void Dispose()
        {
            var gate = Interlocked.Exchange(ref _gate, null);

            if (gate is not null)
            {
                gate._nestedToken.Value = null;
            }
        }
    }
}

/// <summary>
/// 「闸门已经拿到手」的凭证。用 <c>using</c> 包住它，离开作用域自动放行。
///
/// 重复 <see cref="Dispose"/> 是安全的（第二次什么都不做）——
/// 因为「万一有两条路径都释放」这种事一旦发生，多释放一次会把
/// <see cref="SemaphoreSlim"/> 的计数顶到 2，闸门就永久失效了，而且不报错。
/// </summary>
public sealed class OperationGateLease : IDisposable
{
    private OperationGate? _gate;

    internal OperationGateLease(OperationGate gate) => _gate = gate;

    /// <inheritdoc />
    public void Dispose()
    {
        // Interlocked.Exchange 保证「只有一个线程能把它从非 null 换成 null」，
        // 因此 Release 最多被调用一次。
        var gate = Interlocked.Exchange(ref _gate, null);
        gate?.Release();
    }
}
