using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 音频库管理测试（含重叠音频库的嵌套判断）。
/// 全部使用临时数据库 + 临时目录。
/// </summary>
public class LibraryServiceTests
{
    // ============================================================
    // 1. 添加 Library 成功
    // ============================================================
    [Fact]
    public void AddLibrary_Succeeds()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var root = directory.CreateSubdirectory("SFX");

        var library = libraries.AddLibrary("音效库", root);

        Assert.True(library.Id > 0);
        Assert.Equal("音效库", library.Name);
        Assert.Equal(root, library.RootPath);

        var loaded = libraries.GetLibraries();
        Assert.Single(loaded);
        Assert.Equal(library.Id, loaded[0].Id);
    }

    [Fact]
    public void AddLibrary_UsesFolderNameWhenNameIsEmpty()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var root = directory.CreateSubdirectory("MySounds");

        var library = libraries.AddLibrary(string.Empty, root);

        Assert.Equal("MySounds", library.Name);
    }

    [Fact]
    public void AddLibrary_NormalizesTrailingSeparator()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var root = directory.CreateSubdirectory("SFX");

        var library = libraries.AddLibrary("音效库", root + Path.DirectorySeparatorChar);

        Assert.Equal(root, library.RootPath);
        Assert.False(library.RootPath.EndsWith(Path.DirectorySeparatorChar));
    }

    // ============================================================
    // 2. 重复 Library 被拒绝
    // ============================================================
    [Fact]
    public void AddLibrary_RejectsExactDuplicate()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var root = directory.CreateSubdirectory("SFX");

        libraries.AddLibrary("第一次", root);

        var exception = Assert.Throws<LibraryConflictException>(
            () => libraries.AddLibrary("第二次", root));

        Assert.Equal(LibraryConflictKind.Duplicate, exception.Conflict.Kind);
        Assert.Single(libraries.GetLibraries());
    }

    [Fact]
    public void AddLibrary_RejectsDuplicateIgnoringCaseAndTrailingSeparator()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var root = directory.CreateSubdirectory("SFX");

        libraries.AddLibrary("第一次", root);

        var upperCase = root.ToUpperInvariant() + Path.DirectorySeparatorChar;
        var exception = Assert.Throws<LibraryConflictException>(
            () => libraries.AddLibrary("第二次", upperCase));

        Assert.Equal(LibraryConflictKind.Duplicate, exception.Conflict.Kind);
    }

    // ============================================================
    // 3. 父目录 + 子目录 Library 被拒绝
    // ============================================================
    [Fact]
    public void AddLibrary_RejectsChildOfExistingLibrary()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var parent = directory.CreateSubdirectory("SFX");
        var child = directory.CreateSubdirectory(Path.Combine("SFX", "Guns"));

        libraries.AddLibrary("父目录", parent);

        var exception = Assert.Throws<LibraryConflictException>(
            () => libraries.AddLibrary("子目录", child));

        Assert.Equal(LibraryConflictKind.NewIsInsideExisting, exception.Conflict.Kind);
        Assert.Single(libraries.GetLibraries());
    }

    [Fact]
    public void AddLibrary_RejectsParentOfExistingLibrary()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var parent = directory.CreateSubdirectory("SFX");
        var child = directory.CreateSubdirectory(Path.Combine("SFX", "Guns"));

        libraries.AddLibrary("子目录", child);

        var exception = Assert.Throws<LibraryConflictException>(
            () => libraries.AddLibrary("父目录", parent));

        Assert.Equal(LibraryConflictKind.ExistingIsInsideNew, exception.Conflict.Kind);
        Assert.Single(libraries.GetLibraries());
    }

    [Fact]
    public void AddLibrary_RejectsDeeplyNestedChild()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var parent = directory.CreateSubdirectory("SFX");
        var deep = directory.CreateSubdirectory(Path.Combine("SFX", "A", "B", "C"));

        libraries.AddLibrary("父目录", parent);

        Assert.Throws<LibraryConflictException>(() => libraries.AddLibrary("深层子目录", deep));
    }

    // ============================================================
    // 4. E:\SFX 和 E:\SFX2 不被误判为嵌套
    // ============================================================
    [Fact]
    public void AddLibrary_AcceptsSiblingFolderWithSharedNamePrefix()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var sfx = directory.CreateSubdirectory("SFX");
        var sfx2 = directory.CreateSubdirectory("SFX2");

        libraries.AddLibrary("SFX", sfx);

        // 关键断言：SFX2 虽然以 "SFX" 开头，但不是 SFX 的子目录，添加前不应该报冲突
        Assert.Null(libraries.FindConflict(sfx2));

        var second = libraries.AddLibrary("SFX2", sfx2);

        Assert.True(second.Id > 0);
        Assert.Equal(2, libraries.GetLibraries().Count);
        Assert.Equal(sfx2, second.RootPath);
    }

    [Fact]
    public void AddLibrary_AcceptsSiblingFoldersWithOtherSharedPrefixes()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);

        libraries.AddLibrary("SFX", directory.CreateSubdirectory("SFX"));
        libraries.AddLibrary("SFX-old", directory.CreateSubdirectory("SFX-old"));
        libraries.AddLibrary("SFX_backup", directory.CreateSubdirectory("SFX_backup"));
        libraries.AddLibrary("SFXGuns", directory.CreateSubdirectory("SFXGuns"));

        Assert.Equal(4, libraries.GetLibraries().Count);
    }

    // ============================================================
    // 其他
    // ============================================================
    [Fact]
    public void AddLibrary_RejectsNonExistentFolder()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var missing = directory.Combine("NotThere");

        Assert.Throws<DirectoryNotFoundException>(
            () => libraries.AddLibrary("不存在", missing));
    }

    [Fact]
    public void AddLibrary_RejectsEmptyPath()
    {
        using var database = new TempDatabase();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);

        Assert.Throws<ArgumentException>(() => libraries.AddLibrary("空", "   "));
    }

    [Fact]
    public void Exists_ReturnsTrueOnlyForTheSameFolder()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var sfx = directory.CreateSubdirectory("SFX");
        var sfx2 = directory.CreateSubdirectory("SFX2");
        libraries.AddLibrary("SFX", sfx);

        Assert.True(libraries.Exists(sfx));
        Assert.True(libraries.Exists(sfx + Path.DirectorySeparatorChar));
        Assert.False(libraries.Exists(sfx2));
    }

    [Fact]
    public void FindConflict_ReturnsNullWhenNoConflict()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);

        Assert.Null(libraries.FindConflict(directory.CreateSubdirectory("SFX")));
    }

    [Fact]
    public void RemoveLibrary_DeletesLibraryAndItsFileRecordsOnly()
    {
        using var database = new TempDatabase();
        using var directory = new TempDirectory();
        database.Service.Initialize();

        var libraries = new LibraryService(database.Service);
        var root = directory.CreateSubdirectory("SFX");
        var library = libraries.AddLibrary("音效库", root);

        database.Service.AddFile(new FileModel
        {
            LibraryId = library.Id,
            FullPath = Path.Combine(root, "a.wav"),
            Filename = "a.wav",
            Extension = ".wav",
            FileSize = 10,
            ModifiedTime = DateTime.Now,
        });

        Assert.Single(database.Service.GetFilesByLibrary(library.Id));

        Assert.True(libraries.RemoveLibrary(library.Id));

        Assert.Empty(libraries.GetLibraries());
        Assert.Empty(database.Service.GetFilesByLibrary(library.Id));

        // 磁盘上的目录必须原封不动
        Assert.True(Directory.Exists(root));

        Assert.False(libraries.RemoveLibrary(library.Id));
    }
}
