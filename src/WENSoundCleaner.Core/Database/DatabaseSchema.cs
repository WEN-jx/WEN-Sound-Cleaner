namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 数据库结构定义（DDL）。
///
/// 所有语句都带 IF NOT EXISTS，因此可以重复执行而不会因为
/// 表或索引已经存在而报错。
///
/// 结构版本号记录在 SQLite 内置的 PRAGMA user_version 中，
/// 这样就不需要额外建一张版本表。
///
/// ============================================================
/// 【版本号必须【最后】才写，不能和建表语句混在一起】
/// ============================================================
/// 原来是「建表脚本末尾顺手 PRAGMA user_version = 1」。加了 v2 之后这个写法是错的：
///
///   CREATE TABLE IF NOT EXISTS 对【已经存在】的表是一个空操作 ——
///   它【不会】给老表补上新列。
///
/// 于是对一个 v1 的老库执行「建表脚本 + 顺手写版本号」，结果就是：
/// 表还是老样子（没有新列），版本号却已经是 2。
/// 数据库从此对外宣称自己是 v2，而实际上缺列 —— 而且【再也不会】被修，
/// 因为所有「该不该升级」的判断都会看到版本号已经是最新的。
///
/// 所以本文件把两件事拆开：
///   · <see cref="CreateSql"/>      —— 只建表建索引，不碰版本号；
///   · <see cref="ColumnAdditions"/> —— 给老表补列，逐列判断，可重复执行；
///   · <see cref="SetVersionSql"/>   —— 全部弄完之后才写版本号。
/// 由 <see cref="DatabaseService.Initialize"/> 按这个顺序执行。
///
/// 判断依据是「这一列在不在」而不是「版本号是多少」，所以即使上次升级
/// 在中途被打断（列加了一半、版本号还没写），下一次启动也会自己补齐。
/// </summary>
internal static class DatabaseSchema
{
    /// <summary>
    /// 当前结构版本。
    ///
    /// v1 → v2：给 Files 补 Bitrate、给 Operations 补 FileCount（见 <see cref="ColumnAdditions"/>）。
    /// v2 → v3：新增 FileAssetMap 表（生态接入：Cleaner 文件 ↔ Platform 资产身份映射）。
    ///          ⚠️ 纯【增表】，不改动 Files / Libraries / Operations 的任何列。
    /// </summary>
    public const int Version = 3;

    /// <summary>
    /// 建表与建索引的完整脚本。
    ///
    /// ⚠️ 这里【不含】版本号写入，见类型注释。
    /// </summary>
    public static readonly string CreateSql = """
        -- ============================================================
        -- Libraries：音频库（用户选择的根文件夹）
        -- ============================================================
        CREATE TABLE IF NOT EXISTS Libraries (
            Id          INTEGER PRIMARY KEY AUTOINCREMENT,
            Name        TEXT    NOT NULL,
            RootPath    TEXT    NOT NULL COLLATE NOCASE,
            CreatedTime TEXT    NOT NULL,
            UpdatedTime TEXT    NOT NULL,
            CONSTRAINT CK_Libraries_Name_NotEmpty     CHECK (length(trim(Name))     > 0),
            CONSTRAINT CK_Libraries_RootPath_NotEmpty CHECK (length(trim(RootPath)) > 0)
        );

        -- 同一个根文件夹不允许重复添加为两个音频库
        CREATE UNIQUE INDEX IF NOT EXISTS UX_Libraries_RootPath
            ON Libraries (RootPath);

        -- ============================================================
        -- Files：音频文件记录
        -- ============================================================
        CREATE TABLE IF NOT EXISTS Files (
            Id           INTEGER PRIMARY KEY AUTOINCREMENT,
            LibraryId    INTEGER NOT NULL,
            FullPath     TEXT    NOT NULL COLLATE NOCASE,
            Filename     TEXT    NOT NULL,
            Extension    TEXT    NOT NULL,
            FileSize     INTEGER NOT NULL,
            ModifiedTime TEXT    NOT NULL,
            Duration     REAL        NULL,
            SampleRate   INTEGER     NULL,
            BitDepth     INTEGER     NULL,
            Channels     INTEGER     NULL,
            Format       TEXT        NULL,
            Bitrate      INTEGER     NULL,
            FileHash     TEXT        NULL,
            Status       TEXT    NOT NULL DEFAULT 'ACTIVE',
            CreatedTime  TEXT    NOT NULL,
            UpdatedTime  TEXT    NOT NULL,

            CONSTRAINT FK_Files_Libraries
                FOREIGN KEY (LibraryId) REFERENCES Libraries (Id) ON DELETE CASCADE,
            CONSTRAINT CK_Files_Status
                CHECK (Status IN ('ACTIVE', 'MISSING', 'UNREADABLE', 'DELETED')),
            CONSTRAINT CK_Files_FileSize
                CHECK (FileSize >= 0)
        );

        -- 同一个音频库内，同一个路径只能有一条记录
        CREATE UNIQUE INDEX IF NOT EXISTS UX_Files_LibraryId_FullPath
            ON Files (LibraryId, FullPath);

        CREATE INDEX IF NOT EXISTS IX_Files_LibraryId ON Files (LibraryId);
        CREATE INDEX IF NOT EXISTS IX_Files_FileHash  ON Files (FileHash);
        CREATE INDEX IF NOT EXISTS IX_Files_Status    ON Files (Status);

        -- ============================================================
        -- Operations：操作日志（一行 = 对一个文件的一次操作）
        -- ============================================================
        CREATE TABLE IF NOT EXISTS Operations (
            Id            INTEGER PRIMARY KEY AUTOINCREMENT,
            BatchId       TEXT    NOT NULL,
            OperationType TEXT    NOT NULL,
            OperatedTime  TEXT    NOT NULL,
            OriginalPath  TEXT        NULL,
            TargetPath    TEXT        NULL,
            FileStatus    TEXT        NULL,
            FileSize      INTEGER     NULL,
            FileCount     INTEGER     NULL,
            Note          TEXT        NULL,

            CONSTRAINT CK_Operations_BatchId_NotEmpty
                CHECK (length(trim(BatchId)) > 0),
            CONSTRAINT CK_Operations_Type_NotEmpty
                CHECK (length(trim(OperationType)) > 0),
            CONSTRAINT CK_Operations_FileSize
                CHECK (FileSize IS NULL OR FileSize >= 0)
        );

        CREATE INDEX IF NOT EXISTS IX_Operations_BatchId      ON Operations (BatchId);
        CREATE INDEX IF NOT EXISTS IX_Operations_OperatedTime ON Operations (OperatedTime);

        -- ============================================================
        -- FileAssetMap：Cleaner 文件记录 ↔ WEN Audio Platform 资产身份
        -- ============================================================
        -- 这张表【只】解决一个问题：让一个 Cleaner 文件记录拥有一个在 Platform
        -- 上稳定、路径无关的身份。
        --
        -- ⚠️ 为什么不能直接用 Files.Id 当资产身份：
        --    Files.Id 是自增主键，它的值取决于「什么时候插入的」。
        --    一旦用户删掉某个库再重新添加（或者把库迁到另一台机器重建），
        --    同一个物理文件的 Files.Id 就会变成另一个数字 —— 身份就丢了。
        --    而 Platform 的宪法第一条就是「资产身份不可丢失」。
        --    所以身份必须存在【另一张表】里，并且一次生成、永不改写。
        --
        -- ⚠️ 为什么是独立一张表而不是给 Files 加一列：
        --    施工单要求「只增列/增表/增索引；禁止修改 Files/Libraries/Operations
        --    现有列语义」。给 Files 加一列会改变这张核心表的结构，而这张表有
        --    537,953 行真实数据、被 7 个索引和全部查询依赖。独立表把风险
        --    限制在「多一张空表」这个范围内 —— 回退只需要 DROP 它。
        --
        -- ⚠️ 【刻意没有外键、更没有 ON DELETE CASCADE】（2026-12-03 修正）
        --    早先这里挂了 FK 到 Files 并级联删除，理由是"别留孤儿映射"。
        --    那个理由站不住：删掉一个音频库时 Files 会级联删除（见
        --    FK_Files_Libraries），若映射跟着消失，同一个目录再添加回来时
        --    会生成新的 asset_id —— Platform 侧看到的是"旧资产消失 + 新资产
        --    出现"，与「资产身份不可丢失」直接冲突。
        --    也不改成 RESTRICT：那会让删库直接因外键冲突失败，等于堵死删除。
        --    所以这里既无外键、也无级联。留下的是"指向已删除文件的映射行"，
        --    file_id 不复用（Files.Id 是自增值），因此不会串到别的文件上。
        --
        -- ============================================================
        -- ⭐⭐ 为什么是【两个】资产 ID 列（对 Platform 施工单 §1.1 的偏离）
        -- ============================================================
        -- Platform 施工单 §1.1 只设计了一个 asset_id 列，并写明「首次接入时为
        -- 每个 Files 行生成 UUIDv7」。但读 Platform 真实源码后确认：
        --
        --     PlatformServices.CreateAssetAsync(...)  { var asset = new Asset { AssetId = AssetId.New(), ... } }
        --     AssetDraft 里【没有】assetId 字段
        --
        -- 也就是说 Platform 上的资产身份【由 Platform 自己生成】，客户端无法指定。
        -- 而用户施工单第四节明确要求「必须严格区分：Cleaner 原有 File ID、
        -- Platform Asset ID、Content ID……」。
        --
        -- 所以拆成两列，各自表达一件不同的事：
        --   · asset_id          = Cleaner 侧的稳定身份。立即全量生成、永不改写、
        --                         与路径无关。它的作用是「身份不可丢失」这条
        --                         宪法要求，且不依赖 Platform 是否在线。
        --   · platform_asset_id = Platform 真正生成的那个 AssetId。只有在
        --                         CreateAsset 成功之后才有值，未接入时为 NULL。
        --
        -- 好处：53.7 万个文件不必为了「有个身份」而先做 53.7 万次 RPC；
        --       真正与 Platform 交互时（移动/删除/哈希完成）才按需创建，
        --       并把它回填到 platform_asset_id。两者一一对应，语义不混。
        CREATE TABLE IF NOT EXISTS FileAssetMap (
            -- Files.Id。一个 Cleaner 文件记录最多有一行映射。
            file_id            INTEGER PRIMARY KEY,

            -- Cleaner 侧稳定资产身份（UUIDv7 的 canonical 字符串，无前缀）。
            -- ⚠️ 一次生成、永不改写：文件移动 / 重命名 / 换目录都不改变它。
            asset_id           TEXT    NOT NULL,

            -- Platform 侧资产身份（Platform 的 CreateAsset 返回，UUIDv7）。
            -- 未在 Platform 上创建资产时为 NULL —— 这是【正常状态】，
            -- 不是错误：绝大多数文件永远不会变化，也就不需要 Platform 资产。
            platform_asset_id  TEXT        NULL,

            -- 内容身份，规范串 sha256:<64位小写hex>；未算哈希时为 NULL。
            -- 它是【内容】身份，和 asset_id（【实例】身份）是两件事：
            -- 两份内容完全相同的文件，content_id 相同，但 asset_id 必须不同。
            content_id         TEXT        NULL,

            -- 映射建立时间（yyyy-MM-dd HH:mm:ss.fff，与全库时间约定一致）。
            mapped_at          TEXT    NOT NULL,

            -- 【刻意不设 ON DELETE CASCADE】
            -- 删库时 Files 行会随 Libraries 级联删除，但资产身份映射必须独立存活：
            -- 身份丢失后，重新添加同一目录会生成新的 asset_id，Platform 侧看到的
            -- 是"旧资产消失 + 新资产出现"，与"资产身份不可丢失"直接冲突。
            -- 也不设 RESTRICT：那会让删库直接因外键冲突失败，等于把删除功能堵死。
            CONSTRAINT CK_FileAssetMap_AssetId_NotEmpty
                CHECK (length(trim(asset_id)) > 0)
        );

        -- 一个 Cleaner 稳定身份只能对应一个文件记录（1:1）。
        CREATE UNIQUE INDEX IF NOT EXISTS UX_FileAssetMap_AssetId
            ON FileAssetMap (asset_id);

        -- 一个 Platform 资产也只能对应一个文件记录（1:1）。
        -- 部分索引：只约束【已经有 Platform 资产】的那些行。
        CREATE UNIQUE INDEX IF NOT EXISTS UX_FileAssetMap_PlatformAssetId
            ON FileAssetMap (platform_asset_id)
            WHERE platform_asset_id IS NOT NULL;
        """;

    /// <summary>
    /// 给【已经存在的老表】补列（v1 → v2）。
    ///
    /// SQLite 没有「ADD COLUMN IF NOT EXISTS」，所以每条语句能不能执行
    /// 由调用方先查 <c>PRAGMA table_info</c> 决定 —— 见
    /// <see cref="DatabaseService.Initialize"/>。
    ///
    /// ⚠️ ALTER TABLE ADD COLUMN 加出来的列在物理上排在【最后】，
    /// 而新建的库里它在 <see cref="CreateSql"/> 写的位置。
    /// 两种库的列顺序因此不同 —— 这没问题，因为所有查询都是显式列名
    /// （见 DatabaseService.FileColumns），从不依赖物理顺序。
    ///
    /// 两列都是可空的，所以加列是纯元数据操作：不重写任何已有行，
    /// 53 万行的库也是瞬间完成。
    /// </summary>
    public static readonly IReadOnlyList<ColumnAddition> ColumnAdditions =
    [
        new(
            Table: "Files",
            Column: "Bitrate",
            Sql: "ALTER TABLE Files ADD COLUMN Bitrate INTEGER NULL;"),

        new(
            Table: "Operations",
            Column: "FileCount",
            Sql: "ALTER TABLE Operations ADD COLUMN FileCount INTEGER NULL;"),
    ];

    /// <summary>把版本号写成当前版本。必须在建表和补列【都】做完之后执行。</summary>
    public static readonly string SetVersionSql = $"PRAGMA user_version = {Version};";
}

/// <summary>
/// 一条「给老表补一列」的升级步骤。
/// </summary>
/// <param name="Table">表名。只会是代码里写死的字面量，不含用户输入。</param>
/// <param name="Column">列名。同上。</param>
/// <param name="Sql">补列语句。</param>
internal sealed record ColumnAddition(string Table, string Column, string Sql);
