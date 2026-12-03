using WEN.Audio.Contracts;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// Cleaner 接入 WEN Audio Platform 1.0 的全部配置。
///
/// ============================================================
/// 【这些值从哪来】
/// ============================================================
/// 每一个都对应 Platform 冻结契约里的一个真实类型，不是本项目自己发明的：
///   · <see cref="ApplicationId"/> / <see cref="DisplayName"/> / <see cref="ApplicationKind"/>
///     → <c>ApplicationRegistration</c>（RegisterApplication 的参数）
///   · <see cref="ProtocolVersion"/> / <see cref="PipeName"/>
///     → <c>SdkOptions</c> 与 <c>CheckCompatibility</c>
///   · <see cref="DeclaredCapabilities"/>
///     → <c>Capability</c> 枚举 + <c>AuthorizationService.Requirements</c>
///
/// ============================================================
/// 【默认关闭】
/// ============================================================
/// <see cref="Enabled"/> 默认为 false。这是刻意的：
///   · Cleaner 首先是「能独立运行的专业工具」，接入 Platform 是附加能力；
///   · 关闭时 <see cref="PlatformGateway"/> 一个字节的网络/管道动作都不会做，
///     Cleaner 的行为与 V1.0.0 完全一致。
/// </summary>
public sealed record PlatformIntegrationOptions
{
    /// <summary>
    /// 稳定应用 ID。
    ///
    /// ⚠️ 这个字符串是 Cleaner 在 Platform 上的【身份】，一旦注册就不要再改：
    ///    任务派发（<c>targetApplicationId</c>）、事件来源（<c>sourceApplicationId</c>）、
    ///    幂等键都基于它。改名 = 在 Platform 眼里变成一个新应用。
    /// </summary>
    public const string DefaultApplicationId = "wen.sound-cleaner";

    /// <summary>展示名（仅供 Platform 侧 UI 与日志显示）。</summary>
    public const string DefaultDisplayName = "WEN Sound Cleaner";

    /// <summary>
    /// 协议管道名。
    ///
    /// 取自 Platform 的 <c>SdkOptions.PipeName</c> 默认值，两者必须一致 ——
    /// 不一致的后果是「连接超时」，而且不会给出任何有用的错误信息。
    /// </summary>
    public const string DefaultPipeName = @"WEN.Audio.Platform.v1";

    /// <summary>
    /// 客户端协议版本（<c>CheckCompatibility</c> 用）。
    ///
    /// 跟随 Platform 契约的当前版本，而不是写死 —— 写死意味着"平台升级了、Cleaner 还在报旧版本"，
    /// 而这种漂移不会报错，只会让新方法悄悄不可用（Library 就因此落后了两个版本）。
    /// </summary>
    public static string ProtocolVersion => ProtocolVersions.Current;

    /// <summary>是否启用接入。默认 false（灰度开关）。</summary>
    public bool Enabled { get; init; }

    /// <summary>应用 ID。</summary>
    public string ApplicationId { get; init; } = DefaultApplicationId;

    /// <summary>展示名。</summary>
    public string DisplayName { get; init; } = DefaultDisplayName;

    /// <summary>管道名。</summary>
    public string PipeName { get; init; } = DefaultPipeName;

    /// <summary>连接超时（毫秒）。</summary>
    public int ConnectTimeoutMs { get; init; } = 3000;

    /// <summary>断线后重连的基础退避（毫秒）；实际退避按 2 的幂增长并封顶。</summary>
    public int ReconnectBackoffMs { get; init; } = 1000;

    /// <summary>重连退避上限（毫秒）。</summary>
    public int ReconnectBackoffMaxMs { get; init; } = 30_000;

    /// <summary>任务轮询间隔（毫秒）。Platform 推荐「轮询 + 事件」双通道。</summary>
    public int TaskPollIntervalMs { get; init; } = 5000;

    /// <summary>待发布事件的本地队列容量。满了就丢弃（Platform 侧可游标补拉）。</summary>
    public int OutboundQueueCapacity { get; init; } = 4096;

    /// <summary>声明的能力。见 <see cref="DeclaredCapabilities"/>。</summary>
    public IReadOnlyList<Capability> Capabilities { get; init; } = DeclaredCapabilities;

    /// <summary>
    /// 可扩展能力声明（v1.1+）。与枚举 <see cref="Capabilities"/> 是两套，Platform 按"或"合并。
    /// </summary>
    public IReadOnlyList<CapabilityDeclaration> CapabilityDeclarations { get; init; } =
        DeclaredCapabilityDeclarations;

    /// <summary>Host 可执行文件路径（可选，用于自动拉起；默认不拉起）。</summary>
    public string? HostExecutablePath { get; init; }

    /// <summary>是否允许自动拉起 Host。默认 false —— Cleaner 不替用户决定要不要起一个后台服务。</summary>
    public bool AutoStartHost { get; init; }

    /// <summary>一个「完全不接入」的默认配置。</summary>
    public static PlatformIntegrationOptions Disabled { get; } = new();

    /// <summary>
    /// Cleaner 声明给 Platform 的能力集合。
    ///
    /// ============================================================
    /// 【为什么是这几个】
    /// ============================================================
    /// 依据是 <c>AuthorizationService.Requirements</c>（Platform 侧真实映射表），
    /// 以及 Cleaner 真实具备的功能（不是「希望具备」）：
    ///
    ///   Scan          —— 扫描音频库（AudioScanService）
    ///   Hash          —— 计算 SHA-256 内容指纹（AudioHashService）
    ///   Move          —— 移动文件（FileMoveService）
    ///   Rename        —— 重命名（UpdateAssetLocation 的授权之一）
    ///   Organize      —— 整理；同时也是 ReportOperation 报告 Delete 类操作时的授权
    ///   Restore       —— 从回收站恢复（RestoreService）
    ///   AssetManagement —— 创建/更新资产与版本（Cleaner 是资产的产生者）
    ///   Search        —— 查询资产（用于对账）
    ///
    /// ============================================================
    /// 【关于 Delete】
    /// ============================================================
    /// Platform 的 <c>Capability</c> 枚举里【没有】Delete，而 Cleaner 确实会
    /// 把文件送进回收站。这不构成协议缺口：<c>ReportOperation</c> 的授权列表是
    ///   [Organize, AssetManagement, Scan, Hash, Move, Rename, Restore]
    /// 且判定语义是 <c>allowed.Any(...)</c>（满足任意一个即可），
    /// 所以声明 Organize 就足以报告 Delete 类型的操作。
    /// ⇒ 不需要任何协议扩展。此观察已登记在 Stage 1 决策记录。
    /// </summary>
    /// <summary>
    /// 字符串能力声明。旧枚举里没有"读能力说明书"这一项，只能走这里。
    /// </summary>
    public static IReadOnlyList<CapabilityDeclaration> DeclaredCapabilityDeclarations { get; } =
    [
        new CapabilityDeclaration { Name = CapabilityNames.CapabilityRead },
    ];

    public static IReadOnlyList<Capability> DeclaredCapabilities { get; } =
    [
        Capability.Scan,
        Capability.Hash,
        Capability.Move,
        Capability.Rename,
        Capability.Organize,
        Capability.Restore,
        Capability.AssetManagement,
        Capability.Search,
    ];

    /// <summary>Cleaner 在 Platform 上的应用种类。</summary>
    public const ApplicationKind Kind = ApplicationKind.SoundCleaner;
}
