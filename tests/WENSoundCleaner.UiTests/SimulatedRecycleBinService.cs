using System.IO;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Restore;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 一个【真的会把文件搬进一个假回收站目录】的回收站实现。
///
/// ============================================================
/// 【为什么撤销流程测试非要它不可】
/// ============================================================
/// <see cref="FakeRecycleBinService"/> 什么都不做、只报成功。
/// 用它跑「执行清理 → 恢复文件」，第二个文件永远恢复不了 ——
/// 因为原路径上的文件根本没被搬走，撤销时一定会撞上「目标已存在」。
/// 那样测出来的不是「恢复流程」，而是「绝不覆盖」那一条。
///
/// 这里改成真的做一遍 Windows 回收站做的事：
///   1. 写一个符合真实布局的 $I（原始路径 + 大小 + 删除时间）；
///   2. 把原文件搬到 $R（同卷改名，和系统行为一致，不涉及删除）；
///   3. 返回成功。
///
/// $I 的字节由 <see cref="RecycleBinFixture.BuildMetadata"/> 生成 ——
/// 那份实现是被本机真实 dump 逐字节钉死的，不是随手编的格式。
/// 于是「Stage 7 清理 → Stage 8 撤销」可以在临时目录里完整跑通：
/// 清理用真实的 CleanupService，撤销用真实的 RestoreService，
/// 只有「调用 Windows 回收站 API」这一步是假的。
///
/// ============================================================
/// 【它绝不碰用户的回收站】
/// ============================================================
/// 所有 $I / $R 都写在临时目录下的一个子目录里，
/// 那个目录测试结束就整个删掉。
/// </summary>
internal sealed class SimulatedRecycleBinService : FakeRecycleBinService
{
    private readonly string _binFolder;
    private int _counter;

    /// <param name="binFolder">假回收站目录（会被创建）。必须在临时目录下。</param>
    public SimulatedRecycleBinService(string binFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binFolder);

        _binFolder = binFolder;
    }

    /// <summary>假回收站目录里现在有多少个 $I。</summary>
    public int MetadataCount() => Directory.Exists(_binFolder)
        ? Directory.GetFiles(_binFolder, "$I*").Length
        : 0;

    /// <summary>假回收站目录里现在有多少个 $R。</summary>
    public int DataCount() => Directory.Exists(_binFolder)
        ? Directory.GetFiles(_binFolder, "$R*").Length
        : 0;

    /// <inheritdoc />
    public override RecycleBinResult SendToRecycleBin(string fullPath)
    {
        // 调用记录照样留在基类里 —— Stage 7 那些断言不用改。
        Calls.Add(fullPath);

        try
        {
            if (!File.Exists(fullPath))
            {
                return RecycleBinResult.Failure(RecycleFailureKind.FileNotFound, "文件不存在");
            }

            var when = DateTime.Now;
            var size = new FileInfo(fullPath).Length;

            var entry = RecycleBinFixture.WriteMetadataOnly(
                _binFolder,
                fullPath,
                size,
                when,
                suffix: RecycleBinFixture.Suffix(_counter++));

            File.Move(fullPath, entry.DataPath);

            return RecycleBinResult.Success();
        }
        catch (Exception exception)
        {
            return RecycleBinResult.FromException(exception);
        }
    }
}

/// <summary>
/// 把「回收站目录在哪」固定成一个已知的假目录。
///
/// 真实实现 <see cref="RecycleBinLayout"/> 会根据原始路径算出盘符、
/// 再拼上当前用户 SID。测试里没有真的回收站，所以这里直接返回那个假目录。
///
/// 注意：它只替换「目录在哪」这一步。
/// 「$I → 原始路径 → 对应的 $R」这一整套解析与配对逻辑用的仍然是真实实现。
/// </summary>
internal sealed class FixedRecycleBinLocator(string binFolder) : IRecycleBinLocator
{
    private readonly string _binFolder = binFolder;

    /// <inheritdoc />
    public string? TryGetRecycleBinFolder(string originalPath) => _binFolder;
}
