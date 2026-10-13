using System.Diagnostics;

namespace WENSoundCleaner.Core.Directories;

/// <summary>
/// 空文件夹扫描。
/// </summary>
public interface IEmptyFolderScanner
{
    /// <summary>递归扫描一个目录，找出其中的空文件夹。</summary>
    Task<EmptyFolderScanResult> ScanAsync(
        EmptyFolderScanRequest request,
        IProgress<EmptyFolderScanProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IEmptyFolderScanner"/> 的实现。
///
/// ============================================================
/// 【为什么用显式栈，而不是递归方法】
/// ============================================================
/// 目录层级理论上是有限的，但用户真实的音效库动辄十几层、几十万个目录。
/// 递归写法靠的是线程栈，深了会 StackOverflow —— 那是一个
/// 【进程直接消失、无法捕获、什么都来不及记】的崩溃。
/// 显式栈把深度换成堆内存，多少层都不会炸。
///
/// 而且显式栈天然支持「随时中断」：取消标志一看，循环就退出来了。
///
/// ============================================================
/// 【为什么是流式的】
/// ============================================================
/// 全程只用 <c>Directory.EnumerateFileSystemEntries</c>（惰性枚举），
/// 【绝不】调用 <c>GetDirectories(..., AllDirectories)</c> 之类
/// 一次性返回整棵树的方法 —— 那会瞬间吃光内存，而且期间无法取消。
///
/// 任一时刻内存里只有：待访问的目录路径栈 + 已发现的空文件夹列表。
///
/// ============================================================
/// 【一个目录要枚举几遍】
/// ============================================================
/// 每个目录只枚举【一遍】。一次枚举同时回答两个问题：
///   · 里面有任何东西吗？（决定它自己是不是空的）
///   · 有哪些子目录？（决定接下来要往栈里放什么）
///
/// ============================================================
/// 【⚠️ 重解析点（junction / symlink）必须挡住】
/// ============================================================
/// 目录联接可以指回自己的祖先，例如
///     H:\Library\Loop  →  H:\Library
/// 顺着它走就是无限循环，扫描永远不结束。
/// 所以遇到带 ReparsePoint 属性的目录：
///   · 它【算作内容】（父目录因此不是空的，这是对的）；
///   · 但【不进去】。
/// </summary>
public sealed class EmptyFolderScanner : IEmptyFolderScanner
{
    /// <summary>进度上报的最小间隔。</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>最多保留多少条「跳过原因」。防止一个坏盘造出几十万条记录。</summary>
    public int MaxSkippedRecords { get; set; } = 500;

    /// <inheritdoc />
    public Task<EmptyFolderScanResult> ScanAsync(
        EmptyFolderScanRequest request,
        IProgress<EmptyFolderScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 故意传 CancellationToken.None：取消由我们自己在循环里处理，
        // 这样调用方一定拿得到那份【部分结果】，而不是一个 Canceled 异常。
        // （和扫描 / Hash / 清理 / 撤销的做法完全一致。）
        return Task.Run(() => Scan(request, progress, cancellationToken), CancellationToken.None);
    }

    private EmptyFolderScanResult Scan(
        EmptyFolderScanRequest request,
        IProgress<EmptyFolderScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var root = PathHelper.Normalize(request.RootPath);

        var stopwatch = Stopwatch.StartNew();

        var empty = new List<EmptyFolder>();
        var skipped = new List<SkippedDirectory>();

        var scanned = 0;
        var skippedCount = 0;
        var lastReportUtc = DateTime.MinValue;

        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Build(cancelled: true);
            }

            var directory = pending.Pop();
            scanned++;

            try
            {
                var hasContent = false;
                List<string>? subDirectories = null;

                // 惰性枚举：拿到第一个元素就够了（判定「非空」），
                // 但为了知道有哪些子目录，还是要把这一层走完。
                // 注意枚举【不过滤属性】—— 隐藏文件也算内容。
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    hasContent = true;

                    if (!IsDirectory(entry))
                    {
                        continue;
                    }

                    // 重解析点算内容，但不进去（否则可能无限循环）。
                    if (FileSystemProbe.IsReparsePoint(entry))
                    {
                        continue;
                    }

                    (subDirectories ??= []).Add(entry);
                }

                if (!hasContent)
                {
                    // 真正的空文件夹：没有文件，也没有子目录。
                    // ⚠️ 根目录和盘符根目录【不列入】—— 见 EmptyFolderGuard。
                    if (!EmptyFolderGuard.IsProtected(directory, root))
                    {
                        empty.Add(new EmptyFolder(directory, PathHelper.LastSegment(directory)));
                    }
                }
                else if (subDirectories is not null)
                {
                    foreach (var child in subDirectories)
                    {
                        pending.Push(child);
                    }
                }
            }
            catch (Exception exception)
            {
                // 无权限 / 目录被占用 / 网络断开 / 路径非法 / 枚举中途失败 ——
                // 一律跳过这一个目录，记下来，继续扫别的。
                // 【绝不】让一个坏目录把整个任务炸掉。
                skippedCount++;

                if (skipped.Count < MaxSkippedRecords)
                {
                    skipped.Add(new SkippedDirectory(directory, FileSystemProbe.Describe(exception)));
                }
            }

            ReportProgress(directory, force: false);
        }

        return Build(cancelled: false);

        // ------------------------------------------------------------
        // 局部函数
        // ------------------------------------------------------------
        EmptyFolderScanResult Build(bool cancelled)
        {
            stopwatch.Stop();
            ReportProgress(null, force: true);

            return new EmptyFolderScanResult(
                Folders: empty,
                ScannedDirectories: scanned,
                SkippedDirectories: skippedCount,
                Skipped: skipped,
                Cancelled: cancelled,
                Elapsed: stopwatch.Elapsed);
        }

        void ReportProgress(string? current, bool force)
        {
            if (progress is null)
            {
                return;
            }

            if (!force)
            {
                var now = DateTime.UtcNow;
                if (now - lastReportUtc < ProgressInterval)
                {
                    return;
                }

                lastReportUtc = now;
            }

            progress.Report(new EmptyFolderScanProgress(
                ScannedDirectories: scanned,
                EmptyFolders: empty.Count,
                SkippedDirectories: skippedCount,
                CurrentDirectory: current));
        }
    }

    private static bool IsDirectory(string path) => FileSystemProbe.IsDirectory(path);
}
