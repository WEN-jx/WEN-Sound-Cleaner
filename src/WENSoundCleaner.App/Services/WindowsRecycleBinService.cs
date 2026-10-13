// 【必须显式写】本项目开了 UseWPF，隐式 using 集合会变：
// System.IO 不再自动导入（换成了一堆 System.Windows.*）。
// 这一点在 MEMORY.md 里记过，别删。
using System.IO;
using Microsoft.VisualBasic.FileIO;
using WENSoundCleaner.Core.Cleanup;

namespace WENSoundCleaner.App.Services;

/// <summary>
/// 真正把文件送进 Windows 回收站的实现。
///
/// ============================================================
/// 【为什么这个实现放在界面层，而不是 Core】
/// ============================================================
/// Core 是 net10.0（与操作系统无关的）类库，而回收站是 Windows 专有的。
/// 把平台相关的实现放在这里，Core 只需要认识 <see cref="IRecycleBinService"/>
/// 这个接口 —— 测试里换成假的实现，一个真实文件都不会被动到。
///
/// ============================================================
/// 【整个项目里唯一会「动」用户文件的地方】
/// ============================================================
/// 想确认本程序不会永久删除任何东西，只需要看这个文件：
///   · 没有 File.Delete、FileInfo.Delete、Directory.Delete；
///   · 没有不带 FOF_ALLOWUNDO 的 shell 调用；
///   · 唯一的删除动作是 <c>RecycleOption.SendToRecycleBin</c>。
///
/// ============================================================
/// 【实测结论：这个 API 会在【成功】之后抛异常】
/// ============================================================
/// 这一点非常反直觉，是实测出来的（.NET 10 / Windows 11）：
///
///   FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin)
///
///   对一个正常文件调用 → 文件确实出现在 C:\$Recycle.Bin\&lt;SID&gt;\$R&lt;随机名&gt;
///   （逐字节比对过内容），但函数同时抛出
///   <c>FileNotFoundException: Unable to find the specified file.</c>。
///
/// 原因在 BCL 的实现里：它调用 SHFileOperation 之后，
///   若 fAnyOperationsAborted 为真 → 抛 OperationCanceledException；
///   否则若返回码不为 0    → 把返回码翻译成异常抛出来。
/// 而这个老 API 在操作已经成功的情况下，也会不可靠地返回非 0 / 置 abort 标志。
///
/// 所以：【异常绝不能当作失败判据】。
/// 否则每一次成功的回收都会被记成「失败：文件不存在」，
/// 数据库里那一行也就永远停在 ACTIVE —— 比不报错还糟。
///
/// 本实现的做法是看【后置条件】：
///   调用之后文件是否已经不在原路径上了？
///     不在了 → 成功（文件确实进了回收站）
///     还在   → 失败（把捕获到的异常翻译成原因）
/// 实测这个判据在两个方向上都成立：
///   被独占占用的文件 → 抛 IOException，文件确实还在原处 → 判定为失败（正确）
///   正常文件         → 抛 FileNotFoundException，文件确实不见了 → 判定为成功（正确）
///
/// ============================================================
/// 【两个必须堵死的前置检查】
/// ============================================================
/// 1. <c>Environment.UserInteractive == false</c> 时必须拒绝执行。
///    BCL 的代码是：
///      If (showUI &lt;&gt; NoUI) AndAlso Environment.UserInteractive Then ShellDelete(...)
///      IO.File.Delete(fileFullPath)   ' ← 非交互式会话会走到这里
///    也就是说在服务 / 非交互式会话里，即使传了 SendToRecycleBin，
///    它也会【永久删除】。这直接违反本项目的铁律，所以宁可报失败也不调用。
///
/// 2. 网络位置（UNC 路径 \\server\share\...，或映射的网络驱动器）必须拒绝执行。
///    那些位置没有回收站，FOF_ALLOWUNDO 会被忽略 → 同样是永久删除。
///
/// ============================================================
/// 【已知的残余风险（Stage 7 未处理，如实记录）】
/// ============================================================
/// Windows 允许按卷设置「不要将文件移动到回收站」（BitBucket\Volume\{GUID}\NukeOnDelete）。
/// 该策略生效时，shell 会直接永久删除。本实现【没有】读取这个策略，
/// 因为读它需要按卷 GUID 查注册表，属于过度设计。
/// 在有该策略的机器上，回收站删除会被系统降级 —— 这是平台行为，
/// 不是本程序绕过回收站。这一点已记录在 Stage 7 报告里。
/// </summary>
public sealed class WindowsRecycleBinService : IRecycleBinService, IDirectoryRecycleBinService
{
    /// <inheritdoc />
    public RecycleBinResult SendToRecycleBin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return RecycleBinResult.Failure(RecycleFailureKind.InvalidPath, "路径为空。");
        }

        // ---------- 前置检查 1、2：环境层面根本不能走回收站 ----------
        if (TryRejectEnvironment(fullPath) is { } rejected)
        {
            return rejected;
        }

        // ---------- 前置检查 3：文件必须真的在 ----------
        // 顺带也把「传进来的是目录」挡掉了：目录走 File.Exists 一律为 false。
        if (!File.Exists(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.FileNotFound,
                RecycleBinResult.Describe(RecycleFailureKind.FileNotFound));
        }

        // ---------- 真正的动作 ----------
        Exception? thrown = null;

        try
        {
            FileSystem.DeleteFile(
                fullPath,
                UIOption.OnlyErrorDialogs,
                RecycleOption.SendToRecycleBin);
        }
        catch (Exception exception)
        {
            // 先记下来，但【不】据此判定失败 —— 见类注释里的实测结论。
            thrown = exception;
        }

        // ---------- 以后置条件为准 ----------
        if (!File.Exists(fullPath))
        {
            // 文件已经不在原路径上了。在 Environment.UserInteractive 为真、
            // 且走的是 FOF_ALLOWUNDO 的 shell 删除的前提下，它只能进了回收站。
            return RecycleBinResult.Success();
        }

        return thrown is null
            ? RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed, "回收站操作失败，文件仍在原处。")
            : RecycleBinResult.FromException(thrown);
    }

    /// <summary>
    /// 判断路径是不是网络位置。
    ///
    /// UNC 路径（\\server\share\...）直接命中；
    /// 映射成盘符的网络驱动器靠 <see cref="DriveType.Network"/> 认出来。
    /// </summary>
    private static bool IsNetworkLocation(string fullPath)
    {
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception)
        {
            // 连驱动器类型都问不出来（盘符不存在等），
            // 那就交给后面的 File.Exists 去如实报告「文件不存在」。
            return false;
        }
    }

    // ================================================================
    // 目录（Stage 9）
    // ================================================================

    /// <summary>
    /// 把一整个目录（连同内容）送进回收站。
    ///
    /// ============================================================
    /// 【实测：这个 API 也会在【成功】之后抛异常】
    /// ============================================================
    /// 和 <c>DeleteFile</c> 一样，对一个正常的文件夹调用
    /// <c>FileSystem.DeleteDirectory(..., SendToRecycleBin)</c>
    /// 会真的把整个文件夹（含子树）放进回收站，同时抛出
    /// <c>FileNotFoundException: Unable to find the specified file.</c>。
    ///
    /// 所以判据同样只能是【后置条件】：调用之后那个目录还在不在原路径上。
    /// 实测两个方向都成立：
    ///   正常目录   → 抛 FileNotFoundException，目录确实不见了 → 成功（正确）
    ///   被占用的目录 → 抛 IOException，目录确实还在原处     → 失败（正确）
    ///
    /// ============================================================
    /// 【实测：Windows 把目录「摊平」放进回收站】
    /// ============================================================
    /// 对一个 1 包 + 1 子目录 + 1 空子目录 + 4 个文件的文件夹调用本方法，
    /// 回收站里新增 7 条 $I：
    ///   · 4 条 $R 是【文件】（每个文件各占一份真实数据，都在回收站根目录下）；
    ///   · 3 条 $R 是【目录】，而且【都是空的】。
    ///
    /// 也就是说包目录那条 $I 的 $R 里【没有】整棵子树 —— 子树的每一份数据
    /// 都在它自己那一条 $I/$R 里。这条实测结论是 Stage 9 撤销能成立的前提：
    /// 恢复整包靠的是把每个文件的 $R 搬回去 + 重建每一个目录，
    /// 而不是「把包目录的 $R 搬回来」（那样只会搬回一个空壳）。
    ///
    /// 详细的逐条 dump 见 <c>.workbuddy-ai/stage9-report.md</c>。
    /// </summary>
    /// <inheritdoc />
    public RecycleBinResult SendDirectoryToRecycleBin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return RecycleBinResult.Failure(RecycleFailureKind.InvalidPath, "路径为空。");
        }

        // 前置检查 1、2 和文件那条完全一致 —— 非交互式会话 / 网络位置
        // 会被 BCL 降级成永久删除，这里同样必须拒绝。
        if (TryRejectEnvironment(fullPath) is { } rejected)
        {
            return rejected;
        }

        // 前置检查 3：目录必须真的在。
        // 用 Directory.Exists 而不是 File.Exists —— 它顺带也挡住了
        // 「传进来的是个文件」：文件走 Directory.Exists 一律为 false，
        // 于是这里直接拒绝，绝不会对一个文件调 DeleteDirectory。
        if (!Directory.Exists(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.FileNotFound,
                "这个目录已经不存在了（也可能传进来的是个文件）。");
        }

        Exception? thrown = null;

        try
        {
            FileSystem.DeleteDirectory(
                fullPath,
                UIOption.OnlyErrorDialogs,
                RecycleOption.SendToRecycleBin);
        }
        catch (Exception exception)
        {
            // 和文件那条一样：先记下来，但【不】据此判定失败。
            thrown = exception;
        }

        // ---------- 以后置条件为准 ----------
        if (!Directory.Exists(fullPath))
        {
            return RecycleBinResult.Success();
        }

        return thrown is null
            ? RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed, "回收站操作失败，目录仍在原处。")
            : RecycleBinResult.FromException(thrown);
    }

    /// <summary>
    /// 环境层面的两个前置检查，文件和目录共用。
    ///
    /// 返回非 null 表示【必须拒绝执行】，返回值就是给调用方的失败结果；
    /// 返回 null 表示可以继续。
    ///
    /// 抽成一个方法是为了让「文件和目录走的是同一套安全检查」这件事
    /// 在代码结构上成立 —— 分成两处写，迟早会有一处漏掉某条。
    /// </summary>
    private static RecycleBinResult? TryRejectEnvironment(string fullPath)
    {
        // ---------- 前置检查 1：非交互式会话会被 BCL 降级成永久删除 ----------
        if (!Environment.UserInteractive)
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.RecycleBinFailed,
                "当前进程不是交互式会话，发送到回收站会被系统降级为永久删除，已拒绝执行。");
        }

        // ---------- 前置检查 2：网络位置没有回收站 ----------
        if (IsNetworkLocation(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.RecycleBinFailed,
                "网络位置没有回收站，发送到回收站会被系统降级为永久删除，已拒绝执行。");
        }

        return null;
    }
}
