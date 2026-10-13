# Stage 2 报告 — 数据库兼容与安全迁移

> 施工单第五节（数据与事件责任）、第四节（资产身份兼容）、第八节（施工顺序）。
> 交付物对应第十节第 ③ 项「数据库兼容和迁移报告」。

---

## 一、结论（先看这个）

| 问题 | 结论 |
|------|------|
| 迁移是**纯增表**还是**改表**？ | **纯增表**。`Files` / `Libraries` / `Operations` 三张表的结构、数据、索引**一个字节都没动**。 |
| 真实库现在是什么版本？ | **仍是 v2**（372,097,024 B / 3 表 / 7 索引 / 5·537,953·142）。**本次任务全程未在真实库上执行迁移**。 |
| 迁移在哪里验证过？ | 在**正式库的副本**上（`File.Copy` 到临时目录），全量 537,953 行。源库前后 SHA-256 一致。 |
| 回滚怎么做？ | `DROP TABLE FileAssetMap;` + `PRAGMA user_version = 2;`。核心数据零影响。 |

---

## 二、结构变化

```
user_version: 2 → 3
用户表：      3 → 4   （+ FileAssetMap）
索引：        7 → 9   （+ UX_FileAssetMap_AssetId、+ UX_FileAssetMap_PlatformAssetId）
```

### 2.1 新增表 `FileAssetMap`

```sql
CREATE TABLE IF NOT EXISTS FileAssetMap (
    file_id            INTEGER PRIMARY KEY,
    asset_id           TEXT    NOT NULL,     -- Cleaner 侧稳定身份
    platform_asset_id  TEXT        NULL,     -- Platform 生成的 AssetId
    content_id         TEXT        NULL,     -- sha256:<hex>
    mapped_at          TEXT    NOT NULL,
    CONSTRAINT FK_FileAssetMap_Files
        FOREIGN KEY (file_id) REFERENCES Files (Id) ON DELETE CASCADE,
    CONSTRAINT CK_FileAssetMap_AssetId_NotEmpty
        CHECK (length(trim(asset_id)) > 0)
);
CREATE UNIQUE INDEX IF NOT EXISTS UX_FileAssetMap_AssetId
    ON FileAssetMap (asset_id);
CREATE UNIQUE INDEX IF NOT EXISTS UX_FileAssetMap_PlatformAssetId
    ON FileAssetMap (platform_asset_id)
    WHERE platform_asset_id IS NOT NULL;
```

### 2.2 ⭐⭐ 为什么是**两列**身份，而不是一列

Platform 侧施工单 §1.1 建议的是**单列** `asset_id`。本实现**刻意偏离**，理由如下（读 Platform 真实源码后确认）：

`src/WEN.Audio.Protocol/PlatformServices.cs` 的 `CreateAssetAsync` 内部执行：

```csharp
AssetId = AssetId.New()      // ← Platform 自己生成
```

而 `AssetDraft` 契约里**没有** `assetId` 字段 —— 也就是说，**客户端无法指定 Platform 资产 ID**。

这与用户施工单第四节「必须严格区分 Cleaner File ID / Platform Asset ID」直接冲突：如果只有一列，那么在「本地已建身份、但还没在 Platform 上创建资产」这个**长期存在**的中间状态里，那一列存的到底是谁的 ID，就无法区分。

于是拆成两列：

| 列 | 谁生成 | 何时有值 | 语义 |
|----|--------|----------|------|
| `asset_id` | Cleaner 本地 | 建立映射时**立即**有值（全量 537,953 行） | 「这个文件是谁」——路径无关、永不改写 |
| `platform_asset_id` | Platform | 只有真的在 Platform 上 `CreateAsset` 成功后才回填 | Platform 眼中的资产 ID |

`platform_asset_id` 初始**全为空**（副本实测：0 行有值）—— 这是**正确**的，不是遗漏：本阶段不连真实 Platform，一个资产都不该被创建。

> 该偏离已在 `DatabaseSchema.cs` 与 `FileAssetMapStore.cs` 的注释中如实记录。

### 2.3 内容身份

`content_id` = `sha256:<64位小写hex>`，由 `Files.FileHash` 翻译而来。

⚠️ 它**不是**身份：两份内容完全相同的音频文件，`content_id` 相同，但**必须是两个不同的资产**（各自有自己的 `asset_id`）。这条在测试 `TwoCopiesOfSameContent_GetDistinctAssetIds_ButSameContentId` 里有断言。

---

## 三、迁移机制

沿用 Cleaner 既有的 `DatabaseSchema.Version` + `DatabaseService.Initialize()` 机制，**没有新造一套**。

⭐ 一个关键约束（V1 封板时已确立，本次未回退）：

```csharp
// DatabaseService.Initialize()
// PRAGMA user_version = N 只在【版本不同时】才执行
```

理由：无条件写 `user_version` 会改写 SQLite 第 1 页头部 3 个字节，并往回收站丢一堆 `.db-journal`（实测 18 条）。所以**启动对正式库零写入**这条性质，在 v3 之后依然成立。

### 3.1 幂等

- `CREATE TABLE IF NOT EXISTS` + `CREATE UNIQUE INDEX IF NOT EXISTS`；
- 回填用 `INSERT OR IGNORE`，已存在的映射**绝不覆盖**；
- 于是「重跑一遍」永远安全，最多白跑一些已完成的批次。

### 3.2 可中断

53.7 万行的批量建立可能中途被打断（关机、取消）：

- 读是「按主键顺序推进」（`GetFilesForAssetMapping(afterFileId, limit)`），**不依赖任何游标文件**；
- 每批 5000 行一个 `BeginBatch()` 事务（5000 行/事务 vs 5000 个事务，在 SQLite 上差几十倍）；
- 中断后重跑，已建立的会被 `OR IGNORE` 跳过。

---

## 四、正式库副本实测（`--mode assetmap`）

`tools/WENSoundCleaner.Benchmarks` 的 `--mode assetmap`：
把正式库 `File.Copy` 到临时目录，**全部迁移与验证都在副本上**，源库全程只被读一次（用于前后哈希复核）。

### 4.1 迁移前后

| 项 | 迁移前 | 迁移后 | 判定 |
|----|--------|--------|------|
| `Files` 行数 | 537,953 | 537,953 | ✅ 不变 |
| `Libraries` 行数 | 5 | 5 | ✅ 不变 |
| `Operations` 行数 | 142 | 142 | ✅ 不变 |
| `user_version` | 2 | 3 | ✅ 按设计前进 |
| 用户表数 | 3 | 4 | ✅ 纯增 |
| 索引数 | 7 | 9 | ✅ 纯增 |
| 抽样逐条比对（67 条） | — | — | ✅ 完全一致 |

**迁移耗时：765 毫秒**（`Initialize` 触发 v2 → v3）。

### 4.2 身份映射建立

| 项 | 值 |
|----|-----|
| `FileAssetMap` 覆盖 | 537,953 / 537,953（100%） |
| `asset_id` 全库唯一 | ✅ 537,953 / 537,953 |
| `asset_id` 均为合法 UUIDv7 | ✅ 非法 0 条 |
| `content_id` 与 `FileHash` 对齐 | 不一致 0 条；378,268 / 378,268 |
| `platform_asset_id` 初始有值行数 | **0**（正确：本阶段不连真实 Platform） |
| 回填耗时 / 吞吐 | **5.61 秒 / 95,813 行/秒** |
| 幂等复跑新增 | **0**（跳过 537,953） |
| 建立映射后 `Files` 抽样 | ✅ 仍然逐条一致 |

### 4.3 外键级联

`ON DELETE CASCADE` 实测生效（连接串 `Foreign Keys = true`）：
删除测试用的 15,744 条 `Files` 行后，对应 `FileAssetMap` 行**同步归零**，无孤儿映射。

### 4.4 ⭐ 源库未被改动

| 项 | 值 |
|----|-----|
| 源库路径 | `E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db` |
| 大小（前后） | 372,097,024 B（不变） |
| SHA-256（前后） | `675ebc9b…f17e`（**完全一致**） |
| 只读复核 | `check-real-db.py` → `user_version=2`、3 表、7 索引、5·537,953·142 ✅ |

---

## 五、回滚说明

### 5.1 如果只是「不想接入了」

把 `PlatformIntegrationOptions.Enabled` 保持 `false`（**默认值**）即可。

⚠️ 但要注意：`user_version` 已经变成 3。Cleaner 的 `Initialize()` 只做「向前补齐」，
**不会**因为版本更高而报错或回退。所以：

- **推荐**：保持 v3、保留 `FileAssetMap` 表（它不影响任何既有功能），只是不启用接入。
- 如果一定要回到字节级 v2 结构：

```sql
DROP TABLE IF EXISTS FileAssetMap;
PRAGMA user_version = 2;
```

这两条是**安全的**：`FileAssetMap` 是**纯派生表**，`Files` / `Libraries` / `Operations` 不引用它。
删掉它最多丢失「身份映射」这一份派生数据 —— 重新回填即可重建（5.6 秒 / 53.7 万行）。

### 5.2 如果迁移过程中断电

`CREATE TABLE` 与 `CREATE INDEX` 都在事务里，SQLite 保证原子性：
要么全有、要么全无。最坏情况是「表建了一半」——不会发生。

若 `user_version` 已是 3 但表不在（理论上的静默状态），`Initialize()` 的
「版本与结构不一致就补齐」逻辑会自愈（`SchemaMigrationTests` 里有专门伪造这个状态的测试）。

### 5.3 无 Git 条件下的回退

本仓库**没有 `.git`**，所以回退能力只能靠**文件级备份**，不得伪造提交记录或版本标签。
本次任务全程未修改任何既有生产数据文件，回退范围仅限源码文件。

---

## 六、本阶段**未**做的事（不得标为通过）

- ❌ 未在**真实库**上执行迁移 —— 迁移只在副本上验证。真实库当前仍是 v2。
- ❌ 未在真实 Platform 上创建任何资产（`platform_asset_id` 全空）。
- ❌ 未验证「53.7 万行在生产环境的实际迁移耗时」以外的场景（如迁移中取消）。
- ⚠️ 真实库首次启用接入时会执行一次 v2→v3 迁移，预计秒级；这一路径的**真实环境实测**留待启用当天。
