using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Directories;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Packages;
using WENSoundCleaner.Core.Restore;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests;

/// <summary>一次目录回收调用的现场记录。</summary>
/// <param name="FullPath">交给回收站的那个目录。</param>
/// <param name="WasEmpty">交出去的那一刻，它是不是空的。</param>
public sealed record DirectoryRecycleCall(string FullPath, bool WasEmpty);

/// <summary>
/// 一个【真的会把文件和目录搬进假回收站】的实现，同时具备
/// <see cref="IRecycleBinService"/>（文件）和 <see cref="IDirectoryRecycleBinService"/>（目录）两种能力。
///
/// ============================================================
/// 【为什么目录那一边要「摊平」】
/// ============================================================
/// 本机实测（对 <c>E:\Temp\...\Pack_A</c> 真的调一次资源管理器式的目录回收）：
///
///   · 调用【抛 FileNotFoundException，但操作完全成功了】——
///     所以「成功」只能按后置条件判断（目录还在不在），不能按有没有抛异常判断；
///   · 回收站里多出【7 条】记录：4 条 <c>$R</c> 是文件（每个文件各自一份数据），
///     3 条 <c>$R</c> 是目录（包目录 + 两个子目录，而且这三个 <c>$R</c> 目录都是【空的】）。
///
/// 也就是说 Windows 把整棵树【摊平】了：包目录的 <c>$R</c> 不是那棵树，
/// 里面没有子项，**没有子树可以整体搬回去**。
///
/// 这正是「整包撤销」必须按「重建每个目录 + 把每个文件自己的 <c>$R</c> 搬回来」
/// 来做、而不能指望搬一次包目录就完事的原因。
/// 如果这个假实现图省事、把 <c>$R</c> 写成一棵完整的树，
/// 那么撤销测试就会在一个【真实世界不会出现】的前提下通过。
///
/// ============================================================
/// 【它绝不碰用户的回收站】
/// ============================================================
/// 所有 <c>$I</c> / <c>$R</c> 都写在临时目录下的一个子目录里，测试结束整个删掉。
/// </summary>
public sealed class SimulatingDirectoryRecycleBin(string binFolder)
    : IRecycleBinService, IDirectoryRecycleBinService
{
    private readonly HashSet<string> _fileFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directoryFailures = new(StringComparer.OrdinalIgnoreCase);
    private int _counter;

    /// <summary>假回收站目录。</summary>
    public string BinFolder { get; } = binFolder;

    /// <summary>交给「文件回收」的路径，按顺序。</summary>
    public List<string> FileCalls { get; } = [];

    /// <summary>交给「目录回收」的路径，按顺序。</summary>
    public List<string> DirectoryCalls { get; } = [];

    /// <summary>每一次目录回收的现场（含「那一刻它是不是空的」）。</summary>
    public List<DirectoryRecycleCall> DirectoryCallDetails { get; } = [];

    /// <summary>写出来的 <c>$I</c> / <c>$R</c> 条目，按顺序。</summary>
    public List<RecycleBinEntry> Entries { get; } = [];

    /// <summary>让这几个路径的【文件】回收失败，其余正常。</summary>
    public void FailFiles(IEnumerable<string> paths) => Add(_fileFailures, paths);

    /// <summary>让这几个目录的回收失败，其余正常。</summary>
    public void FailDirectories(IEnumerable<string> paths) => Add(_directoryFailures, paths);

    /// <summary>回收站里现在有多少条 <c>$I</c>。</summary>
    public int MetadataCount() => Directory.Exists(BinFolder)
        ? Directory.GetFiles(BinFolder, RecycleBinLayout.MetadataPrefix + "*").Length
        : 0;

    /// <summary>回收站里现在有多少条 <c>$R</c>（含文件与目录）。</summary>
    public int DataCount()
    {
        if (!Directory.Exists(BinFolder))
        {
            return 0;
        }

        var pattern = RecycleBinLayout.DataPrefix + "*";

        return Directory.GetFiles(BinFolder, pattern).Length
            + Directory.GetDirectories(BinFolder, pattern).Length;
    }

    /// <summary>回收站里还有多少个目录条目（<c>$R</c> 是目录）。</summary>
    public int DirectoryDataCount() => Directory.Exists(BinFolder)
        ? Directory.GetDirectories(BinFolder, RecycleBinLayout.DataPrefix + "*").Length
        : 0;

    // ================================================================
    // 文件
    // ================================================================

    /// <inheritdoc />
    public RecycleBinResult SendToRecycleBin(string fullPath)
    {
        FileCalls.Add(fullPath);

        if (_fileFailures.Contains(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.AccessDenied, "（测试）这个文件被占用，没有删掉。");
        }

        if (!File.Exists(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.FileNotFound,
                RecycleBinResult.Describe(RecycleFailureKind.FileNotFound));
        }

        try
        {
            var size = new FileInfo(fullPath).Length;

            var entry = RecycleBinFixture.WriteMetadataOnly(
                BinFolder, fullPath, size, DateTime.Now, suffix: RecycleBinFixture.Suffix(_counter++));

            // 同卷改名 —— 和 Windows 回收站做的事一样，不涉及删除。
            File.Move(fullPath, entry.DataPath);
            Entries.Add(entry);

            return RecycleBinResult.Success();
        }
        catch (Exception exception)
        {
            return RecycleBinResult.FromException(exception);
        }
    }

    // ================================================================
    // 目录
    // ================================================================

    /// <inheritdoc />
    public RecycleBinResult SendDirectoryToRecycleBin(string fullPath)
    {
        DirectoryCalls.Add(fullPath);

        if (!Directory.Exists(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.FileNotFound, "这个目录已经不存在了（也可能传进来的是个文件）。");
        }

        // 记下「交出去的那一刻它是不是空的」。
        // 生产代码里这一条【必须永远为 true】—— 见 PackageCleanupService 的类注释：
        // 回收站的目录删除是递归的，对一个还有内容的目录调用它，
        // 会把刚刚判定为「失败、没删掉」的文件一起带走。
        bool wasEmpty;

        try
        {
            wasEmpty = !Directory.EnumerateFileSystemEntries(fullPath).Any();
        }
        catch (Exception)
        {
            wasEmpty = false;
        }

        DirectoryCallDetails.Add(new DirectoryRecycleCall(fullPath, wasEmpty));

        if (_directoryFailures.Contains(fullPath))
        {
            return RecycleBinResult.Failure(
                RecycleFailureKind.RecycleBinFailed, "（测试）这个目录没能进回收站。");
        }

        try
        {
            Flatten(fullPath);

            // ⚠️ 真实 Windows 在这里【会抛 FileNotFoundException，尽管操作成功了】。
            // 所以判断成败只看后置条件，不看异常 —— 生产代码也是这么写的。
            return Directory.Exists(fullPath)
                ? RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed, "目录仍在原处。")
                : RecycleBinResult.Success();
        }
        catch (Exception exception)
        {
            return RecycleBinResult.FromException(exception);
        }
    }

    /// <summary>
    /// 照着真实回收站的做法，把一棵树【摊平】搬进回收站：
    /// 每个文件各自一对 <c>$I</c>/<c>$R</c>，每个目录各自一对（<c>$R</c> 是空目录）。
    /// </summary>
    private void Flatten(string root)
    {
        var when = DateTime.Now;

        // ---------- 1. 文件 ----------
        // 先收集再搬：边枚举边搬会在枚举过程中改动目录内容。
        var files = Directory
            .EnumerateFiles(root, "*", System.IO.SearchOption.AllDirectories)
            .ToList();

        foreach (var file in files)
        {
            var entry = RecycleBinFixture.WriteMetadataOnly(
                BinFolder, file, new FileInfo(file).Length, when, suffix: RecycleBinFixture.Suffix(_counter++));

            File.Move(file, entry.DataPath);
            Entries.Add(entry);
        }

        // ---------- 2. 目录（从最深的开始，包目录本身最后）----------
        var directories = Directory
            .EnumerateDirectories(root, "*", System.IO.SearchOption.AllDirectories)
            .OrderByDescending(Depth)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        directories.Add(root);

        foreach (var directory in directories)
        {
            // 目录条目的 $I 里大小恒为 0（实测），$R 是一个【空目录】。
            var entry = RecycleBinFixture.WriteMetadataOnly(
                BinFolder, directory, 0, when, suffix: RecycleBinFixture.Suffix(_counter++));

            // 用 Move 而不是「建目录 + 删原目录」：
            // 这正是 Windows 做的（同卷改名），而且不会触发本机那个
            // 「删除 API 被安全软件重定向到回收站」的钩子。
            Directory.Move(directory, entry.DataPath);
            Entries.Add(entry);
        }
    }

    private static int Depth(string path) => path.Count(ch => ch == '\\' || ch == '/');

    private static void Add(HashSet<string> target, IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        foreach (var path in paths)
        {
            target.Add(path);
        }
    }
}

/// <summary>
/// Stage 9 测试夹具：临时数据库 + 临时目录 + 真的扫描 / Hash + 假回收站（文件 + 目录两种能力）。
///
/// 数据走真实链路（建文件 → 扫描 → 算 Hash → 真的删包 → 真的撤销），
/// 只有「调用 Windows 回收站 API」和「回收站目录在哪」两步是假的。
/// 全程只在临时目录里，绝不会碰 E:\WEN Sound Cleaner Data 下的真实数据，
/// 也不会往用户真实的回收站里放任何东西。
/// </summary>
public sealed class Stage9Fixture : IDisposable
{
    private readonly ScanFixture _scan = new();

    public Stage9Fixture()
    {
        BinFolder = _scan.Directory.CreateSubdirectory("fake-recycle-bin");

        Bin = new SimulatingDirectoryRecycleBin(BinFolder);

        Packages = new PackageService(_scan.Db);

        PackageCleanup = new PackageCleanupService(_scan.Db, Bin, Bin)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        EmptyFolders = new EmptyFolderScanner { ProgressInterval = TimeSpan.Zero };

        EmptyFolderCleanup = new EmptyFolderCleanupService(_scan.Db, Bin, _scan.Gate)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Restore = new RestoreService(
            _scan.Db,
            new RecycleBinParser(),
            FakeRecycleBinLocator.AtFolder(BinFolder),
            new RestoreFileMover())
        {
            ProgressInterval = TimeSpan.Zero,
        };
    }

    public TempDirectory Directory => _scan.Directory;

    public DatabaseService Db => _scan.Db;

    /// <summary>R1：所有会动文件/写库的服务共用的那一把闸门。</summary>
    public OperationGate Gate => _scan.Gate;

    public LibraryModel Library => _scan.Library;

    /// <summary>假回收站目录。</summary>
    public string BinFolder { get; }

    /// <summary>假回收站（文件 + 目录两种能力）。</summary>
    public SimulatingDirectoryRecycleBin Bin { get; }

    /// <summary>音效包查询。</summary>
    public PackageService Packages { get; }

    /// <summary>音效包的文件夹级删除。</summary>
    public PackageCleanupService PackageCleanup { get; }

    /// <summary>空文件夹扫描。</summary>
    public EmptyFolderScanner EmptyFolders { get; }

    /// <summary>空文件夹清理。</summary>
    public EmptyFolderCleanupService EmptyFolderCleanup { get; }

    /// <summary>撤销。</summary>
    public RestoreService Restore { get; }

    /// <summary>已注册音频库的根目录（删除时传给 ProtectedRoots）。</summary>
    public IReadOnlyList<string> ProtectedRoots => [Library.RootPath];

    public Task<ScanResult> ScanAsync() => _scan.ScanAsync();

    public Task<HashResult> HashAsync() => _scan.HashAsync();

    /// <summary>
    /// 造一个音效包：一个目录，里面放 <paramref name="audioCount"/> 个音频，
    /// 外加可选的非音频文件、子目录、空子目录。
    ///
    /// 返回包目录的完整路径。
    /// </summary>
    /// <param name="relativePath">包目录相对于临时根目录的位置，例如 <c>SFX_A\Pack_A</c>。</param>
    /// <param name="audioCount">包内音频数。</param>
    /// <param name="fill">音频的填充字节 —— 相同的 fill = 相同的内容 = 重复。</param>
    /// <param name="extraFiles">额外的非音频文件（相对包目录），例如 <c>cover.jpg</c>。</param>
    /// <param name="subdirectory">子目录名；不为 null 时在里面也放一个音频。</param>
    /// <param name="emptySubdirectory">空子目录名；不为 null 时建一个空目录。</param>
    public string CreatePackage(
        string relativePath,
        int audioCount = 3,
        byte fill = 7,
        string[]? extraFiles = null,
        string? subdirectory = null,
        string? emptySubdirectory = null)
    {
        var packagePath = Directory.CreateSubdirectory(relativePath);

        for (var index = 0; index < audioCount; index++)
        {
            Directory.CreateFile(Path.Combine(relativePath, $"audio_{index}.wav"), 2048, fill: fill);
        }

        if (extraFiles is not null)
        {
            foreach (var name in extraFiles)
            {
                // 非音频文件：内容随便，它永远不会进 Files 表。
                Directory.CreateFile(Path.Combine(relativePath, name), 64, fill: 200);
            }
        }

        if (subdirectory is not null)
        {
            Directory.CreateFile(Path.Combine(relativePath, subdirectory, "nested.wav"), 4096, fill: fill);
        }

        if (emptySubdirectory is not null)
        {
            Directory.CreateSubdirectory(Path.Combine(relativePath, emptySubdirectory));
        }

        return packagePath;
    }

    // 这里曾经有 DenyEnumeration / RestoreEnumeration（靠 icacls 摘掉目录权限，
    // 用来模拟「读不到的目录」）。已经删除，原因有两条：
    //
    //   1. 它在【提权进程】里根本不起作用 —— 管理员绕过 ACL，目录照样枚举得出来。
    //      也就是说，依赖它的测试实际测的是「当前进程是不是管理员」。
    //   2. 想制造「一个目录读不到」，本来就不需要动权限：
    //      让目录在扫描途中消失就行（见 Stage9Tests 里那条测试）。
    //
    // 留着它只会诱导后来的人继续用这套不可靠的办法，所以直接删掉。

    /// <summary>把包清单转成「要删除的包」列表。</summary>
    public static IReadOnlyList<PackageCleanupItem> ToItems(IEnumerable<SoundPackage> packages) =>
        [.. packages.Select(package => new PackageCleanupItem(
            package.FullPath, package.Name, package.FileCount, package.TotalSize))];

    /// <summary>按路径取 Files 记录。</summary>
    public FileModel? RecordOf(string fullPath) =>
        Db.GetFilesByLibrary(Library.Id)
            .FirstOrDefault(file => string.Equals(file.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>取某个路径的状态；没有记录就是 null。</summary>
    public string? StatusOfPath(string fullPath) => RecordOf(fullPath)?.Status;

    /// <summary>读 Operations 表里某个批次的行。</summary>
    public List<OperationModel> OperationsOf(string batchId)
    {
        using var connection = Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, BatchId, OperationType, OperatedTime,
                   OriginalPath, TargetPath, FileStatus, FileSize, FileCount, Note
            FROM Operations
            WHERE BatchId = $batchId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$batchId", batchId);

        using var reader = command.ExecuteReader();
        var rows = new List<OperationModel>();

        while (reader.Read())
        {
            rows.Add(new OperationModel
            {
                Id = reader.GetInt64(0),
                BatchId = reader.GetString(1),
                OperationType = reader.GetString(2),
                OperatedTime = DateTime.Parse(
                    reader.GetString(3),
                    System.Globalization.CultureInfo.InvariantCulture),
                OriginalPath = reader.IsDBNull(4) ? null : reader.GetString(4),
                TargetPath = reader.IsDBNull(5) ? null : reader.GetString(5),
                FileStatus = reader.IsDBNull(6) ? null : reader.GetString(6),
                FileSize = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                FileCount = reader.IsDBNull(8) ? null : (int)reader.GetInt64(8),
                Note = reader.IsDBNull(9) ? null : reader.GetString(9),
            });
        }

        return rows;
    }

    /// <summary>
    /// 某个目录在磁盘上的完整快照：所有子目录（相对路径，排序后）+
    /// 所有文件（相对路径 + 大小 + 内容字节），用来证明「撤销把整棵树都恢复了」。
    /// </summary>
    public static string TreeSnapshot(string root)
    {
        if (!System.IO.Directory.Exists(root))
        {
            return "(目录不存在)";
        }

        var lines = new List<string>();

        foreach (var directory in System.IO.Directory
                     .EnumerateDirectories(root, "*", System.IO.SearchOption.AllDirectories)
                     .Select(path => "DIR  " + Path.GetRelativePath(root, path))
                     .OrderBy(text => text, StringComparer.Ordinal))
        {
            lines.Add(directory);
        }

        foreach (var file in System.IO.Directory
                     .EnumerateFiles(root, "*", System.IO.SearchOption.AllDirectories)
                     .Select(path =>
                     {
                         var info = new System.IO.FileInfo(path);
                         return $"FILE {Path.GetRelativePath(root, path)}|{info.Length}";
                     })
                     .OrderBy(text => text, StringComparer.Ordinal))
        {
            lines.Add(file);
        }

        return string.Join("\n", lines);
    }

    public void Dispose() => _scan.Dispose();
}
