namespace WENSoundCleaner.Core.Directories;

/// <summary>
/// 一个【空文件夹】。
///
/// ============================================================
/// 【定义（严格按需求）】
/// ============================================================
///   目录中没有任何文件
///   并且
///   没有任何子目录
///
/// 只要里面还有文件、或者还有子目录，就不是空文件夹。
/// ⚠️ 「只有隐藏文件」的目录【不算】空 —— 枚举时不去按属性过滤，
/// 否则会把用户特意藏的 .gitkeep / 素材说明误判成垃圾。
///
/// ============================================================
/// 【它是独立的清理对象】
/// ============================================================
/// 空文件夹和音频扫描、Hash、重复清理【完全无关】：
///   · 它不需要 Hash；
///   · 它不参与重复判断；
///   · 它有自己的扫描入口和自己的清理入口。
///
/// 这一点是刻意的：把两件事混在一起，用户就永远说不清
/// 「我点这一下到底会不会动我的音频文件」。
/// </summary>
/// <param name="FullPath">空文件夹的完整路径。</param>
/// <param name="Name">目录名（只用于显示）。</param>
public sealed record EmptyFolder(string FullPath, string Name);

/// <summary>
/// 空文件夹扫描的请求。
/// </summary>
/// <param name="RootPath">
/// 从哪个目录开始扫。会递归它下面的所有层级。
///
/// ⚠️ 这个目录本身【受保护】：即使它扫完是空的，也不会被列入结果
/// （见 <see cref="EmptyFolderGuard"/>）。
/// </param>
public sealed record EmptyFolderScanRequest(string RootPath);

/// <summary>
/// 扫描进度。界面上那两行字（已检查目录 / 发现空文件夹）就来自这里。
/// </summary>
/// <param name="ScannedDirectories">已经检查过的目录数。</param>
/// <param name="EmptyFolders">已经发现的空文件夹数。</param>
/// <param name="SkippedDirectories">因为没权限 / 打不开而跳过的目录数。</param>
/// <param name="CurrentDirectory">当前正在检查的目录（可能为 null）。</param>
public sealed record EmptyFolderScanProgress(
    int ScannedDirectories,
    int EmptyFolders,
    int SkippedDirectories,
    string? CurrentDirectory);

/// <summary>
/// 一个「跳过」的目录，以及为什么。
///
/// 需求明确要求：无权限 / 文件被占用 / 路径无法访问 / 网络断开 / 特殊目录，
/// 都【不能让整个扫描任务崩掉】，而是跳过它、记下来、继续扫。
/// 所以这些原因必须留下来给用户看 —— 悄悄少扫几个目录比报错更糟。
/// </summary>
/// <param name="FullPath">跳过的目录。</param>
/// <param name="Reason">为什么跳过（一句话，中文）。</param>
public sealed record SkippedDirectory(string FullPath, string Reason);

/// <summary>
/// 一次空文件夹扫描的结果。
/// </summary>
/// <param name="Folders">发现的空文件夹（已排除受保护的目录）。</param>
/// <param name="ScannedDirectories">一共检查了多少个目录。</param>
/// <param name="SkippedDirectories">跳过了多少个目录。</param>
/// <param name="Skipped">跳过的目录明细（给用户看的）。</param>
/// <param name="Cancelled">是不是被用户取消的。取消时 <paramref name="Folders"/> 是部分结果。</param>
/// <param name="Elapsed">耗时。</param>
public sealed record EmptyFolderScanResult(
    IReadOnlyList<EmptyFolder> Folders,
    int ScannedDirectories,
    int SkippedDirectories,
    IReadOnlyList<SkippedDirectory> Skipped,
    bool Cancelled,
    TimeSpan Elapsed)
{
    /// <summary>一个都没找到。</summary>
    public bool IsEmpty => Folders.Count == 0;
}
