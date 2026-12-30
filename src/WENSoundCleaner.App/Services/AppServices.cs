using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Directories;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Metadata;
using WENSoundCleaner.Core.Packages;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Platform.Tasks;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Restore;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Core.Snapshot;
using WENSoundCleaner.Core.Workflows;

namespace WENSoundCleaner.App.Services;

/// <summary>
/// 应用的服务组合根（composition root）。
///
/// 全程序【只有这一个地方】知道「谁依赖谁、用哪个实现」。
/// 界面（MainWindow / MainViewModel）拿到的是接口，不知道底下是 SQLite、也不知道扫描怎么实现。
///
/// 这样做的意义：
///   · 以后要换界面，只要还从这里取服务，Core 一行都不用改；
///   · 测试时可以把任意一个服务替换成假的实现，不需要真的去扫磁盘。
/// </summary>
public sealed class AppServices
{
    private AppServices(
        AppPaths paths,
        DatabaseService database,
        IRecycleBinService recycleBin,
        IDirectoryRecycleBinService directoryRecycleBin,
        IRecycleBinLocator recycleBinLocator,
        PlatformIntegrationOptions? platformOptions)
    {
        Paths = paths;
        Database = database;

        // 任务进度快照（托盘 / 进度保护功能：关闭窗口不丢进度）。
        // 界面偏好设置和它放在一起 —— 两者都是「和数据目录同生共死的小文件」。
        Checkpoints = new JobCheckpointStore(paths.JobCheckpointFile);
        UiSettings = new UiSettingsStore(paths.UiSettingsFile);

        // Platform 接入的【用户配置】（默认关闭）。
        // ⚠️ 这里只是把「读/写那份 JSON」的能力准备好 —— 它本身不建任何 SDK 对象、
        //    不碰任何管道。要不要真的接入由构造参数 platformOptions 决定（见下）。
        PlatformSettings = new PlatformSettingsStore(paths.PlatformSettingsFile);

        // 音频库状态快照 + 启动变动检测（阶段 6）。
        // ⚠️ 它只【读】磁盘顶层条目名来做比较 —— 不扫描、不动文件、不改数据库。
        //    写快照只在「整库扫描完整确认」「正常退出」两个任务级时点发生。
        LibraryState = new LibraryStateStore(paths.LibraryStateFile);
        Changes = new LibraryChangeDetector();

        // ---------- 统一滚动文件日志（Logs\cleaner.log） ----------
        Logger = new FilePlatformLogger(paths.LogsDirectory);

        // ---------- 操作闸门（V1.6 Step 2 §十八；R1 扩大到全部会动文件/写库的操作） ----------
        // ⚠️ 全程序【只有一个】闸门实例，而且是【先造它、再拿它去建服务】。
        // 扫描 / 移动 / Hash / 清理 / 合并 / 补读 / 空文件夹清理必须抢同一把锁；
        // 各造一个等于完全没有保护，而且不会有任何报错 ——
        // 只是偶尔出现「我明明搬成功了，程序说文件丢了」。
        Operations = new OperationGate();

        // ---------- Platform 接入（可选，默认关闭） ----------
        // ⚠️ 默认 PlatformIntegrationOptions 是 Enabled = false，所以这一整段
        //    在「没接入」时【一个 SDK 对象都不创建】—— 单机运行与 V1.0.0 逐字节一致。
        //    启用时才会建网关，并把「事件出口」换成真实网关。
        //
        // ⚠️ 这里【只创建对象，不连接】：连接是 App 启动流程后面才做的事。
        //    这样「构造组合根」这一步永远不会因为 Platform 没装而变慢或失败。
        IPlatformEventSink events = NullPlatformEventSink.Instance;

        // 移动工作流的「占位引用」。
        // ⚠️ 它存在的唯一原因是【顺序】：网关必须先于扫描 / 移动服务存在
        //    （那些服务要拿它当事件出口），而处理器又需要工作流。
        //    用这个局部变量把「真正构造处理器」推迟到 StartTaskLoopAsync 那一刻，
        //    那时下面的 Workflow 已经赋值完成。
        //    万一真的在赋值前被调用，RequireWorkflow 会抛出**说清楚原因**的异常，
        //    而不是一个 NRE。
        FileMoveWorkflow? workflowForTasks = null;

        if (platformOptions is { Enabled: true })
        {
            Platform = new PlatformGateway(
                platformOptions,
                database,
                logger: Logger,
                new PlatformTaskWiring(
                    paths.PlatformTaskJournalFile,

                    // Stage 6-B：等待用户授权的清单。⚠️ 必须落盘 ——
                    // Platform 的 ListPendingTasks 看不到 WaitingForUser 的任务，
                    // 清单丢了它们就永远没人能处理。
                    paths.PlatformAwaitingFile,

                    // ⚠️ 默认：**拒绝**破坏性任务（移动 / 重命名 / 删除 / 恢复）。
                    //    它们会被推进 WaitingForUser，而不是被执行 ——
                    //    这是 Cleaner「绝不替用户动文件」这条铁律在接入层的落点。
                    //    用户可以在界面上逐个批准（Stage 6-C）。
                    new PlatformTaskAuthorization(),

                    // 处理器**惰性**构造：这个委托要到 StartTaskLoopAsync 那一刻才被调用。
                    eventSink =>
                    [
                        new HashAssetTaskHandler(database, eventSink, Operations),
                        new FileMoveTaskHandler(database, RequireWorkflow(workflowForTasks), renames: false),
                        new FileMoveTaskHandler(database, RequireWorkflow(workflowForTasks), renames: true),
                    ]));

            events = Platform;
        }

        Libraries = new LibraryService(database);
        Scanner = new AudioScanService(database, Checkpoints, Operations, events);
        Hasher = new AudioHashService(database, Operations, events);
        Files = new FileQueryService(database);

        // ---------- 文件记录的稳定身份（FileAssetMap） ----------
        // ⚠️ 它【不是】Platform 接入的附属品，所以【无条件】构造：
        //    「这条记录是谁」是 Cleaner 自己的数据，与「要不要连 Platform」无关。
        //    接入只决定「要不要把身份告诉 Platform」，不决定「要不要有身份」。
        //
        // ⚠️ 这也修掉了一个真实缺陷：以前只有在 Enabled = true 时才会构造它，
        //    而即便构造了也没有任何生产代码去建立映射行 ——
        //    于是 FileAssetMap 在所有机器上都是一张空表。
        AssetIdentities = new FileAssetMapStore(database);

        // 回收站实现是 Windows 专有的，所以留在界面层；
        // Core 只认识 IRecycleBinService / IDirectoryRecycleBinService 这两个接口。
        RecycleBin = recycleBin;
        DirectoryRecycleBin = directoryRecycleBin;
        Cleanup = new CleanupService(database, recycleBin, Operations, events);

        // 撤销（Stage 8）：定位器也是「知道 Windows 回收站长什么样」的东西，
        // 同样只把接口留给 Core。
        Restore = new RestoreService(database, new RecycleBinParser(), recycleBinLocator, new RestoreFileMover(), events, Operations);

        // 音效包（Stage 9）：包清单完全从 Files 表派生，没有新表、没有第二套目录索引。
        Packages = new PackageService(database);
        PackageCleanup = new PackageCleanupService(database, recycleBin, directoryRecycleBin, Operations);

        // 「音效包重复清理」（Stage 9.1）：把【已有的精确重复结果】按父文件夹
        // 聚合成包对。⚠️ 它不扫描磁盘、不重算 Hash —— 只走 SQL。
        // 旧的「A / B 各扫一个文件夹」模型已经删掉了：那种设计等于让用户
        // 先猜「哪两个目录可能重复」，而用户根本不知道自己要找什么。
        PackagePairs = new PackagePairService(database);

        // 空文件夹清理（Stage 9）：和音频扫描 / Hash / 重复判断【完全无关】的独立模块。
        EmptyFolders = new EmptyFolderScanner();
        EmptyFolderCleanup = new EmptyFolderCleanupService(database, directoryRecycleBin, Operations);

        // 合并音效包（Stage 9.2）：把源包里【独有的】文件复制进目标包。
        //
        // ⚠️ 它是纯【音效包级】操作：合并这一层没有「某一个同名文件留哪一份」
        //    这个概念（那是「精确重复」那一层的职责）。所以：
        //   · 同名但内容不同的文件一律【不动】—— 两边都不碰；
        //   · 合并成功后删源包，走的是既有的 IPackageCleanupService（整包回收站），
        //     而且必须「没有内容冲突」才允许删；
        //   · 复制用的是 File.Copy(overwrite: false) —— 目标位置已经有文件时
        //     复制【一定失败】，绝不覆盖。
        //   它因此【不需要】IRecycleBinService：本层从不删单个文件。
        Merge = new MergeService(database, new MergeFileCopier(), PackageCleanup, Operations);

        // 音频 metadata 补读（Stage 9.1）。
        // 它和「扫描」「算 Hash」是三件各管各的事：
        //   扫描 → 有哪些文件；算 Hash → 内容是否重复；补读 → 技术属性（只读文件头）。
        // ⚠️ 53.7 万个文件要跑 1~5 小时，所以【只在用户亲手点按钮时才跑】。
        MetadataBackfill = new AudioMetadataBackfillService(database, Operations);

        // 文件移动（V1.6 Step 2）：把【一个音频文件】从一个路径搬到另一个路径。
        //
        // ⚠️ 它和上面所有服务都不同的一点：它会【真的移动用户的文件】。
        //    所以它的规矩也最严：只搬同一个卷、绝不覆盖、绝不跨库、
        //    只在「文件系统移动成功 + 源/目标验证成功 + 数据库同步成功」
        //    三者齐全时才算成功，而且旧记录只标 MISSING、绝不删除。
        //    它拿到的是【和扫描同一个】闸门 —— 两者绝不能同时跑。
        Move = new FileMoveService(database, new FileSystemFileMover(), Operations);

        // 文件移动的完整链路（V1.6 Step 3）：搬完之后对【源 / 目标那两个父目录】
        // 做一次局部扫描，用「重新读一遍磁盘」来印证移动写下的那两条记录。
        //
        // ⚠️ R1：它【自己】拿走闸门，而且一拿就是整个工作流的生命周期 ——
        //    移动（Move 内部取 ScopeFileMove）和局部扫描（Scanner 内部取 ScopeScan）
        //    都会变成【嵌套获取】，不再有「移动已结束、扫描还没开始」的空窗期。
        //    所以「移动 → 复核扫描」自始至终独占一把锁。
        Workflow = new FileMoveWorkflow(
            Move,
            Scanner,
            Operations,
            events,
            AssetIdentities);

        // 工作流建好了 —— 现在把占位引用补上，任务处理器随时可以被构造。
        workflowForTasks = Workflow;
    }

    /// <summary>
    /// 取工作流；为 null 时抛一个**说清楚原因**的异常（而不是让调用方撞上 NRE）。
    ///
    /// 它只会在「接入已启用、但接单循环早于工作流构造被启动」时触发 ——
    /// 按当前组合根的顺序这不可能发生；留着它是为了万一将来有人调整了顺序，
    /// 能立刻看到原因，而不是拿到一个空引用异常。
    /// </summary>
    private static FileMoveWorkflow RequireWorkflow(FileMoveWorkflow? workflow) =>
        workflow ?? throw new InvalidOperationException(
            "移动工作流尚未构造完成，任务处理器无法建立。"
            + "（组合根里的构造顺序被改动了？网关必须先于服务、工作流必须在接单循环之前建好。）");

    /// <summary>数据目录规划。</summary>
    public AppPaths Paths { get; }

    /// <summary>滚动文件日志（Logs\cleaner.log）。</summary>
    public FilePlatformLogger Logger { get; }

    /// <summary>数据库服务（引擎层，界面一般不直接用）。</summary>
    public DatabaseService Database { get; }

    /// <summary>
    /// 「未完成任务进度」快照的读写。
    ///
    /// 界面用它来判断「上次是不是有任务没做完」，并在退出时把现场保存下来。
    /// 真正的进度保存在数据库里，这个快照只是让程序下次启动时【知道】有这么回事。
    /// </summary>
    public JobCheckpointStore Checkpoints { get; }

    /// <summary>界面偏好设置（例如「关闭窗口的提示不再显示」）。</summary>
    public UiSettingsStore UiSettings { get; }

    /// <summary>
    /// Platform 接入的用户配置（是否接入、管道名）。
    ///
    /// ⚠️ 它默认是「不接入」。用户改了这个文件之后需要【重启程序】才生效 ——
    ///    因为「接入 / 不接入」决定了组合根里要不要构造网关，
    ///    而组合根在进程启动时就定下来了（见 <see cref="CreateDefault()"/>）。
    /// </summary>
    public PlatformSettingsStore PlatformSettings { get; }

    /// <summary>
    /// 「音频库状态快照」的读写（阶段 6）。
    ///
    /// 它在两个时点被写入：一次**完整确认**的整库扫描结束之后、程序正常退出之前。
    /// 读取只在启动时发生一次，用来做轻量变动检测。
    /// </summary>
    public LibraryStateStore LibraryState { get; }

    /// <summary>
    /// 启动时的音效库变动检测（阶段 6）。
    ///
    /// ⚠️ 它**只报告、不行动**：不会自动扫描，更不会碰任何文件。
    /// 检测到变化之后要不要扫、要不要清理，永远由用户决定。
    /// </summary>
    public LibraryChangeDetector Changes { get; }

    /// <summary>音频库管理。</summary>
    public ILibraryService Libraries { get; }

    /// <summary>扫描服务。</summary>
    public IScanService Scanner { get; }

    /// <summary>Hash 计算服务。</summary>
    public IHashService Hasher { get; }

    /// <summary>文件查询服务（分页）。</summary>
    public IFileQueryService Files { get; }

    /// <summary>
    /// 文件记录的稳定身份（<c>FileAssetMap</c>）：谁是谁，与路径无关。
    ///
    /// ⚠️ 它在「未接入 Platform」时同样存在、同样会被写入。
    ///    身份是 Cleaner 自己的资产记录，不是 Platform 的附属品 ——
    ///    没有它，一次搬家就会让 Platform 看到一个资产消失、另一个凭空出现。
    /// </summary>
    public FileAssetMapStore AssetIdentities { get; }

    /// <summary>把文件发送到 Windows 回收站的能力（生产实现）。</summary>
    public IRecycleBinService RecycleBin { get; }

    /// <summary>
    /// 把【目录】发送到 Windows 回收站的能力。
    ///
    /// 和 <see cref="RecycleBin"/> 是同一个类实现的（<c>WindowsRecycleBinService</c>），
    /// 所以「本程序唯一会动用户文件的地方」依然是那一个文件。
    /// </summary>
    public IDirectoryRecycleBinService DirectoryRecycleBin { get; }

    /// <summary>已确认的重复文件清理（发送到回收站）。</summary>
    public ICleanupService Cleanup { get; }

    /// <summary>把回收站里的文件恢复到原处（Stage 8 撤销）。</summary>
    public IRestoreService Restore { get; }

    /// <summary>音效包查询（Stage 9）：包清单从 Files 表派生，没有新表。</summary>
    public IPackageService Packages { get; }

    /// <summary>音效包的【文件夹级】删除（Stage 9）：删的是整个包目录。</summary>
    public IPackageCleanupService PackageCleanup { get; }

    /// <summary>
    /// 「音效包重复清理」的数据来源（Stage 9.1）。
    ///
    /// 它回答两个问题：哪些音效包之间有重复关系、某两个包具体哪些文件重复。
    /// ⚠️ 数据全部来自【精确重复】已经算好的 Hash —— 本服务既不扫磁盘也不重算 Hash。
    /// </summary>
    public IPackagePairService PackagePairs { get; }

    /// <summary>空文件夹扫描（Stage 9）：和音频完全无关的独立模块。</summary>
    public IEmptyFolderScanner EmptyFolders { get; }

    /// <summary>空文件夹清理（Stage 9）：把选中的空目录送进回收站。</summary>
    public IEmptyFolderCleanupService EmptyFolderCleanup { get; }

    /// <summary>
    /// 合并音效包（Stage 9.2）—— 纯【音效包级】操作。
    ///
    /// 它做的事只有一件：把源包里【独有的】文件复制进目标包，然后
    /// （在用户明确要求、逐个核对通过、而且没有内容冲突的前提下）把源包送进回收站。
    /// ⚠️ 绝不覆盖目标位置已有的文件；同名的冲突文件两边都不碰；
    /// 绝不在核对没通过或有冲突时删源包。
    /// </summary>
    public IMergeService Merge { get; }

    /// <summary>
    /// 音频 metadata 补读（Stage 9.1）：给已有文件补上时长 / 采样率 / 位深 / 声道 / 格式 / 比特率。
    ///
    /// ⚠️ 它【不重算 Hash】。真实库实测：只读文件头约 6.5~34 毫秒/文件，
    /// 而读完整文件算 SHA-256 差几个数量级 —— 53.7 万个文件上这就是「一小时」和「一整天」。
    /// </summary>
    public IMetadataBackfillService MetadataBackfill { get; }

    /// <summary>
    /// 操作闸门（V1.6 Step 2 §十八）：同一时刻只允许一个「会动文件 / 会大范围读写数据库」
    /// 的任务在跑。扫描和文件移动共用这一个实例。
    /// </summary>
    public OperationGate Operations { get; }

    /// <summary>
    /// 文件移动（V1.6 Step 2）：把一个音频文件从一个路径搬到另一个路径。
    ///
    /// ⚠️ 它是本程序里【第二个】会动用户文件的东西（第一个是回收站实现）。
    /// 但它搬完之后文件仍然在磁盘上、内容一个字节没变，所以它【不】走回收站，
    /// 也【不】参与撤销 —— 它只在自己的那个库内、同一个卷上、且目标不存在时动手。
    /// </summary>
    public IFileMoveService Move { get; }

    /// <summary>
    /// 一次「安全文件移动」的完整链路（V1.6 Step 3）。
    ///
    /// ============================================================
    /// 【它比 Move 多了什么】
    /// ============================================================
    /// <see cref="Move"/> 只做到「文件到了新位置 + 数据库同步了」。
    /// 本服务在它之后补上第 7 步：对【源父目录 + 目标父目录】做一次局部扫描 ——
    /// 这是唯一一个「重新读一遍磁盘」来印证那两条记录的动作。
    /// 两个父目录之外一个字节都不碰，也绝不触发全库 Hash / 全表聚合。
    ///
    /// ⚠️ 界面应该走这一个，而不是直接走 <see cref="Move"/>：
    ///    少了那一步复核，一次「搬成功了但磁盘上其实不太对」的移动
    ///    在界面上看起来会和一次完全正常的移动一模一样。
    /// </summary>
    public FileMoveWorkflow Workflow { get; }

    /// <summary>
    /// WEN Audio Platform 接入网关。
    ///
    /// ⚠️ 【未启用时为 null】—— 这不是「还没连上」，而是「按配置不接入」。
    ///    默认配置（<see cref="PlatformIntegrationOptions.Enabled"/> = false）下
    ///    它就是 null，界面不应该据此显示任何「连接中 / 断开」之类的状态。
    ///
    /// ⚠️ 即便不为 null，也【只是对象已创建】，连接要等 App 启动流程显式调用
    ///    <see cref="IPlatformGateway.TryConnectAsync"/>。连不上不影响 Cleaner 单机运行。
    /// </summary>
    public IPlatformGateway? Platform { get; }

    /// <summary>
    /// 按默认数据目录（E:\WEN Sound Cleaner Data）建立服务，
    /// 并**按用户配置**决定要不要接入 WEN Audio Platform。
    ///
    /// ============================================================
    /// 【这是生产启动唯一的服务入口】
    /// ============================================================
    /// 它会读一次 <c>Database\platform-settings.json</c>：
    ///   · 文件不存在 / 内容损坏 / <c>enabled</c> 不为 true
    ///     → 走**完全不接入**的路径，行为与 V1.0.0 逐字节一致
    ///       （连一个 SDK 对象、一条管道都不会建）；
    ///   · 明确写着 <c>enabled: true</c>
    ///     → 走接入路径，**构造**网关 —— 但**仍然不连接**。
    ///       连接是 App 启动流程后面显式做的一步（见 <c>App.StartPlatformConnection</c>）。
    ///
    /// ⚠️ 读配置这件事不碰数据库、不建任何目录之外的东西 —— 一次小的文件读取而已；
    ///    读失败也只会得到「不接入」，绝不让启动失败。
    /// </summary>
    public static AppServices CreateDefault()
        => CreateFromSettings(
            AppPaths.Default,
            new WindowsRecycleBinService(),
            new RecycleBinLayout(CurrentUserSid()),
            directoryRecycleBin: null,
            journalMode: "wal");

    /// <summary>
    /// 按指定数据目录建立服务，并**按该目录下的用户配置**决定要不要接入 Platform。
    ///
    /// ⚠️ 单独抽出来，是为了让「配置 → 要不要接入」这条判断能在测试里被断言 ——
    ///    <see cref="CreateDefault()"/> 走的是真实数据目录，测试碰不得。
    ///    生产的 <see cref="CreateDefault()"/> 与它**逻辑完全相同**，只是路径不同。
    ///
    /// <paramref name="paths"/> 指向的目录里若没有 <c>platform-settings.json</c>
    /// （或文件损坏），结果就是「不接入」。
    /// </summary>
    public static AppServices CreateFromSettings(
        AppPaths paths,
        IRecycleBinService recycleBin,
        IRecycleBinLocator recycleBinLocator,
        IDirectoryRecycleBinService? directoryRecycleBin = null,
        string? journalMode = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var settings = new PlatformSettingsStore(paths.PlatformSettingsFile).Load();

        return CreateWithPlatform(
            paths,
            recycleBin,
            recycleBinLocator,
            directoryRecycleBin,
            settings.ToOptions(),
            journalMode);
    }

    /// <summary>
    /// 按指定数据目录建立服务，使用真正的 Windows 回收站实现。
    /// </summary>
    public static AppServices Create(AppPaths paths) => Create(paths, new WindowsRecycleBinService());

    /// <summary>
    /// 按指定数据目录建立服务，并指定回收站实现。
    ///
    /// 之所以把回收站实现做成可注入的：它是全程序唯一会动用户文件的地方。
    /// 测试里换成假的实现，跑完磁盘上一个文件都不会少 ——
    /// 包括「真的把主窗口开起来走一遍」的那种测试。
    ///
    /// <paramref name="journalMode"/> 同样只给测试用（默认 null ⇒ 完全沿用 SQLite 默认行为），
    /// 说明见 <see cref="DatabaseService"/> 的构造函数。
    /// </summary>
    public static AppServices Create(
        AppPaths paths,
        IRecycleBinService recycleBin,
        string? journalMode = null) =>
        Create(paths, recycleBin, new RecycleBinLayout(CurrentUserSid()), journalMode);

    /// <summary>
    /// 完整版本：回收站实现和回收站定位都能注入。
    ///
    /// 定位器单独可注入是必须的：它要把「这个文件属于哪个卷的回收站」算出来，
    /// 而算错的后果是「去另一个盘的回收站里找一个不存在的条目」——
    /// 那会静默地把一个本来能恢复的文件报成「无法恢复」。
    /// 所以它必须能在测试里被替换成「一个已知的假回收站目录」。
    /// </summary>
    public static AppServices Create(
        AppPaths paths,
        IRecycleBinService recycleBin,
        IRecycleBinLocator recycleBinLocator,
        string? journalMode = null) =>
        Create(paths, recycleBin, recycleBinLocator, directoryRecycleBin: null, journalMode);

    /// <summary>
    /// 最完整版本：目录回收能力也能单独注入。
    ///
    /// ============================================================
    /// 【directoryRecycleBin 为 null 时的行为】
    /// ============================================================
    /// 依次尝试：
    ///   1. 用显式传进来的那个；
    ///   2. 如果 <paramref name="recycleBin"/> 自己就实现了目录回收
    ///      （生产的 <c>WindowsRecycleBinService</c> 就是），直接用它 ——
    ///      这样生产环境不需要任何额外配置；
    ///   3. 否则用 <see cref="RefusingDirectoryRecycleBin"/>：一切都【明确失败】，
    ///      一个目录都不会被删。
    ///
    /// 第 3 条是刻意的：测试里注入的假回收站通常只实现文件那一个接口，
    /// 如果此时让依赖变成 null，Core 的服务就得处处判空 ——
    /// 而漏判的后果可能是静默地什么都没删却报告成功。
    /// 宁可让默认行为是「明确拒绝」，也不要让它是一个可能漏掉的分支。
    ///
    /// <paramref name="journalMode"/> 见 <see cref="DatabaseService"/> 的构造函数：
    /// 默认 null 表示不干预，生产行为完全不变；测试传 <c>"memory"</c>。
    /// </summary>
    public static AppServices Create(
        AppPaths paths,
        IRecycleBinService recycleBin,
        IRecycleBinLocator recycleBinLocator,
        IDirectoryRecycleBinService? directoryRecycleBin,
        string? journalMode = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(recycleBin);
        ArgumentNullException.ThrowIfNull(recycleBinLocator);

        paths.EnsureDirectoriesCreated();

        var database = new DatabaseService(paths.DatabaseFile, journalMode);
        database.Initialize();

        var directories = directoryRecycleBin
            ?? recycleBin as IDirectoryRecycleBinService
            ?? new RefusingDirectoryRecycleBin();

        return new AppServices(paths, database, recycleBin, directories, recycleBinLocator, platformOptions: null);
    }

    /// <summary>
    /// 建立服务，并【显式启用】WEN Audio Platform 接入。
    ///
    /// ⚠️ 单独开一个工厂方法，而不是给上面那些重载加一个可选参数：
    ///    可选参数会让 <c>Create(paths, recycleBin, null)</c> 这种调用在
    ///    「journalMode」和「platformOptions」之间产生歧义，编译期报错。
    ///    接入是一个【显式决定】，用显式的入口表达它最清楚。
    ///
    /// <paramref name="platformOptions"/> 的 <c>Enabled</c> 为 false 时，
    /// 行为与不传完全一致（不会创建任何 Platform 对象）。
    /// </summary>
    public static AppServices CreateWithPlatform(
        AppPaths paths,
        IRecycleBinService recycleBin,
        IRecycleBinLocator recycleBinLocator,
        IDirectoryRecycleBinService? directoryRecycleBin,
        PlatformIntegrationOptions platformOptions,
        string? journalMode = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(recycleBin);
        ArgumentNullException.ThrowIfNull(recycleBinLocator);
        ArgumentNullException.ThrowIfNull(platformOptions);

        paths.EnsureDirectoriesCreated();

        var database = new DatabaseService(paths.DatabaseFile, journalMode);
        database.Initialize();

        var directories = directoryRecycleBin
            ?? recycleBin as IDirectoryRecycleBinService
            ?? new RefusingDirectoryRecycleBin();

        return new AppServices(paths, database, recycleBin, directories, recycleBinLocator, platformOptions);
    }

    /// <summary>
    /// 当前用户的 SID。
    ///
    /// ============================================================
    /// 【绝对不许写死】
    /// ============================================================
    /// 回收站目录是 <c>&lt;盘符&gt;:\$Recycle.Bin\&lt;SID&gt;</c>。
    /// 写死一个 SID，在别人的机器上就会去翻【别人】的回收站 ——
    /// 轻则找不到文件，重则把别人的文件恢复到自己机器上。
    ///
    /// 取不到 SID（理论上不会发生）时返回空串：<see cref="RecycleBinLayout"/>
    /// 会拒绝空 SID，于是所有撤销请求都会被判为「不支持的位置」——
    /// 宁可什么都不做，也不要猜一个 SID 出来。
    /// </summary>
    private static string CurrentUserSid()
    {
        try
        {
            return System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}
