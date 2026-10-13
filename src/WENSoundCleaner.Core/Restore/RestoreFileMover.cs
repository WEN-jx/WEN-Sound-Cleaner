using System.IO;

namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// <see cref="IRestoreFileMover"/> 的真实实现：把 $R 搬回原来的位置。
///
/// ============================================================
/// 【为什么用 File.Move，而不是 shell 的「还原」】
/// ============================================================
/// 按项目要求，先研究了「让 Windows 自己去还原」这条路，结论是【不可用】，
/// 依据是实测而不是推测（详见 Stage 8 报告）：
///
///   1. 把回收站条目拿到手之后调用它的「还原」动词
///      （<c>Shell.Application</c> → <c>Namespace(10)</c> → <c>InvokeVerb</c>），
///      函数【2 毫秒就返回了】，什么都没做：
///      原文件没回来、$I 和 $R 都还在、消息泵一条消息都没收到。
///      也就是说它既不做事也不报错，调用方无从判断成败。
///   2. 那个动词的名字是【本地化】的（中文系统上是「还原(&E)」），
///      不是一个稳定的英文标识，按名字调用天然不可靠。
///   3. 回收站命名空间是【跨卷合并】的：本机实测 Count = 116,723，
///      按名字扫一遍要几十秒；唯一便宜的定位方式是 ParseName($R 完整路径)，
///      而那要求我们【已经知道 $R 的路径】—— 也就是必须先解析 $I。
///   4. 它拿不到我们要的东西：<c>System.Recycle.DeletedFrom</c> 只给出
///      【原始文件夹】，不是完整路径。原始路径仍然只能从 $I 里读。
///   5. 最要紧的一条：目标位置已经有同名文件时，shell 会弹一个模态对话框
///      （替换 / 跳过 / 保留两者），而 InvokeVerb 没有任何参数可以关掉它。
///      本项目第一条安全规则是「绝不覆盖用户的文件」，
///      而这个方式既不能保证不覆盖，也不能在无人值守时保证不卡死。
///
/// 所以这里自己搬，并且把「不覆盖」变成【语言层面就做不到覆盖】：
///
///     File.Move(source, destination)
///
/// 这个两参数重载在目标已存在时【必定失败】（抛 IOException），
/// 没有 overwrite 开关可传。也就是说：即使上面的预检查被绕过，
/// 底层也不可能覆盖掉用户的文件。这是刻意的选择 ——
/// 绝不使用 <c>File.Move(src, dst, overwrite: true)</c>。
///
/// ============================================================
/// 【目录用 Directory.Move，理由完全一样】
/// ============================================================
/// Stage 9 之后这里也会搬目录（删除整个音效包 / 清理空文件夹之后撤销）。
/// 用的是 <c>Directory.Move(src, dst)</c>：目标已存在时同样必定失败，
/// 同样没有 overwrite 重载。而且因为 $R 和原始路径一定在同一个卷上，
/// 它落到底层也是一次 MoveFile —— 原子、瞬间、不需要两倍空间。
///
/// 到底走哪一条，是按 <c>dataPath</c> 在磁盘上的【真实类型】决定的，
/// 不是按调用方说的。要搬的就是磁盘上那个东西。
///
/// ============================================================
/// 【为什么这里是 rename 而不是「复制一份再删掉」】
/// ============================================================
/// $R 和原始路径【一定在同一个卷上】：回收站是按卷存在的，
/// E: 上的 $I 只可能记录 E: 上的原始路径（解析器已经强制校验了这一点）。
/// 所以 File.Move 落到底层就是一次 MoveFile —— 原子、瞬间完成、
/// 不需要两倍空间，中途断电也不会留下半份文件。
///
/// ============================================================
/// 【父目录不存在怎么办】
/// ============================================================
/// 本阶段允许补建缺失的父目录（用户可能已经把原来的文件夹删了），
/// 但必须【如实记下来】——<see cref="RestoreMoveResult.CreatedDirectory"/>。
/// 除此之外不做任何目录操作：绝不删除、绝不清理空目录。
/// </summary>
public sealed class RestoreFileMover : IRestoreFileMover
{
    /// <inheritdoc />
    public RestoreMoveResult Move(string dataPath, string originalPath)
    {
        if (string.IsNullOrWhiteSpace(dataPath) || string.IsNullOrWhiteSpace(originalPath))
        {
            return RestoreMoveResult.Failure(
                RestoreMoveFailureKind.InvalidPath, RestoreMoveResult.Describe(RestoreMoveFailureKind.InvalidPath));
        }

        if (!Path.IsPathFullyQualified(dataPath) || !Path.IsPathFullyQualified(originalPath))
        {
            return RestoreMoveResult.Failure(
                RestoreMoveFailureKind.InvalidPath, RestoreMoveResult.Describe(RestoreMoveFailureKind.InvalidPath));
        }

        // ---------- 1. 目标位置绝不能已经有东西 ----------
        // 文件、目录都算占用。这一条是本阶段第一条安全规则，
        // 所以它排在最前面，而且不区分「是不是同一个文件」——
        // 程序没有资格替用户判断「这两个是一样的，覆盖掉没关系」。
        if (File.Exists(originalPath) || Directory.Exists(originalPath))
        {
            return RestoreMoveResult.Failure(
                RestoreMoveFailureKind.DestinationExists,
                RestoreMoveResult.Describe(RestoreMoveFailureKind.DestinationExists));
        }

        // ---------- 2. 回收站里的数据必须真的在 ----------
        // 【文件或目录都算】。Stage 9 之后这里不再只认文件：
        // 删除整个音效包 / 清理空文件夹时，目录也会进回收站，
        // 撤销时就要把那个目录搬回来。
        var dataIsDirectory = Directory.Exists(dataPath);
        var dataIsFile = File.Exists(dataPath);

        if (!dataIsDirectory && !dataIsFile)
        {
            return RestoreMoveResult.Failure(
                RestoreMoveFailureKind.SourceMissing,
                RestoreMoveResult.Describe(RestoreMoveFailureKind.SourceMissing));
        }

        // ---------- 3. 必要时补建父目录 ----------
        var createdDirectory = false;

        try
        {
            var parent = Path.GetDirectoryName(originalPath);

            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                Directory.CreateDirectory(parent);
                createdDirectory = true;
            }
        }
        catch (Exception exception)
        {
            return RestoreMoveResult.FromException(exception, createdDirectory);
        }

        // ---------- 4. 真正的动作 ----------
        // 全项目唯一一处「把用户的东西搬到某个地方」。
        //
        // 两种搬法，按 $R 的【真实类型】选，不靠调用方告诉我们：
        //   · 文件 → File.Move（两参数重载：目标已存在时必定失败，不存在覆盖的可能）
        //   · 目录 → Directory.Move（目标已存在时同样失败）
        //
        // ⚠️ 这里刻意按磁盘上的事实分支，而不是按「记录说它是目录」分支。
        // 万一记录和回收站里的东西对不上，那也应该以磁盘为准 ——
        // 因为要搬的就是磁盘上那个东西。
        try
        {
            if (dataIsDirectory)
            {
                // 目录的 $R 是 Windows 建的一个【空目录】（实测：整棵树被摊平了，
                // 子项各自有自己的 $I/$R，见 Stage 9 报告）。
                // 所以这里搬回去的就是那个目录本身，它的内容由它自己的子项负责。
                Directory.Move(dataPath, originalPath);
            }
            else
            {
                File.Move(dataPath, originalPath);
            }
        }
        catch (Exception exception)
        {
            return RestoreMoveResult.FromException(exception, createdDirectory);
        }

        // ---------- 5. 以后置条件为准 ----------
        // 和清理那一边同样的道理：不能只看有没有抛异常。
        // 东西到底在不在目标位置，是唯一算数的判据。
        var arrived = dataIsDirectory
            ? Directory.Exists(originalPath)
            : File.Exists(originalPath);

        if (!arrived)
        {
            return RestoreMoveResult.Failure(
                RestoreMoveFailureKind.Unknown, "移动之后目标位置仍然没有这个东西。", createdDirectory);
        }

        return RestoreMoveResult.Success(createdDirectory);
    }
}
