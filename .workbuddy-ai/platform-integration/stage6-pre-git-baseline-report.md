# WEN Sound Cleaner — Stage 6-PRE 独立 Git 版本管理基线报告

> 工单：《WEN Sound Cleaner — Stage 6-PRE 独立 Git 版本管理基线建立施工单》
> 施工时间：2026-10-13 20:31–20:35
> 施工范围：**仅 WEN Sound Cleaner**。未触碰 WEN Sound Library / WEN Audio Bus / WEN Audio Platform 1.0。
> 结论：**✅ 基线建立成功**。仓库独立、工作区干净、真实数据库 SHA-256 前后一致、原有文件零删除零修改（除追加 `.gitignore`）。

---

## 1. Git 仓库路径

```
E:\WorkBuddy Ai\SoundCleaner\.git
```

- `git rev-parse --show-toplevel` → `E:/WorkBuddy Ai/SoundCleaner`（**仓库根 = 项目根**）
- **未初始化到上级目录**：`E:\WorkBuddy Ai\` 下无 `.git`
- **施工前审计确认**：项目内 `find -maxdepth 4 -name .git` **无任何命中**；`find` 亦未发现 `.gitattributes` / `.gitmodules` / `*.gitconfig`。唯一版本管理配置是既有的 `.gitignore`。
- 施工前**无 `.git` 历史** ⇒ 不存在「已存在仓库需停止」的情形，可安全初始化。

## 2. 基线提交 ID

| 项 | 值 |
|----|-----|
| **完整 SHA-1** | `5b4d8534eaf251fffbd36dbc8595b619527aa191` |
| 短 SHA | `5b4d853` |
| 提交信息 | `chore: establish WEN Sound Cleaner version control baseline` |
| 作者 | `WEN-jx <1346038875@qq.com>`（取自机器全局 Git 配置） |
| 提交时间 | `Tue Oct 13 20:34:46 2026 +0800` |
| 树对象 | `d5dec8a4dadcd3b9a868a871ec1a665b3f019c3b` |
| 文件数 | **363** |

**最终提交历史**（`git log --oneline`）：

```
d395547 docs: consolidate project memory (add git baseline + stage6 findings, trim narrative)
f24773f docs: record Stage 6-PRE git baseline in project memory
b30329e docs: add Stage 6-PRE version control baseline report
5b4d853 chore: establish WEN Sound Cleaner version control baseline   ← ⭐ 基线提交
```

**说明**：`5b4d853` 是工单 §五.5 指定的**基线提交**，**未被 amend、未被修改**。其后 3 次提交依次为「基线报告入库」「项目记忆更新」「项目记忆压缩」——都是**基线之后**的真实改动，**不构成对历史的伪造**。基线提交之后每次修改 `.workbuddy-ai/` 内容都会产生新提交，这是把项目记忆纳入版本控制后的**正常行为**。

## 3. 当前分支

```
main
```

- 由 `git init -b main` 显式指定。机器级 `init.defaultBranch` 未设置，故显式声明以避免落入 `master` 的隐式默认。

## 4. 纳入版本控制的文件数量

**363 个文件**（`git ls-files | wc -l` = 363；`git ls-tree -r --name-only HEAD | wc -l` = 363，两者一致）。

| 顶层 | 文件数 | 内容 |
|------|--------|------|
| `src/` | 191 | 全部 C# 源码 + csproj（**不含** bin/obj） |
| `tests/` | 84 | Core 测试 + UI 测试源码（**不含** bin/obj） |
| `.workbuddy-ai/` | 72 | 见下方细分 |
| `tools/` | 10 | Benchmarks 工具源码（**不含** bin/obj） |
| `docs/` | 2 | `用户使用说明.md`、`已知问题与限制.md` |
| 根目录 | 4 | `README.md`、`WENSoundCleaner.slnx`、`NuGet.config`、`.gitignore` |
| **合计** | **363** | 总体积 **约 5.01 MB** |

`.workbuddy-ai/` 的 72 个文件细分（**按工单要求分类判断，未整目录忽略**）：

| 子路径 | 文件数 | 处理理由 |
|--------|--------|----------|
| `.workbuddy-ai/*.md`（根级） | 33 | 各阶段审计/施工/封板报告（含 `v1-final-seal-report.md`、`gotchas.md`、`stage-constraints.md`）→ **有长期价值，纳入** |
| `.workbuddy-ai/*.txt`（根级） | 10 | `benchmark-*.txt` 基准数据 + `merge-behavior-probe-*` → **历史证据，纳入** |
| `.workbuddy-ai/memory/` | 11 | 项目长期记忆与每日日志 → **核心资产，纳入** |
| `.workbuddy-ai/platform-integration/` | 7 | Platform 接入 Stage 0–6 报告 → **纳入** |
| `.workbuddy-ai/tools/` | 11 | 只读校验脚本（`check-real-db.py`、`clean-recycle-test-artifacts.py` 等）→ **纳入** |

## 5. 排除的文件数量及原因

**仓库内文件总数（不含 `.git`）= 2,445；纳入 363；排除 2,082。**

| 类别 | 文件数 | 排除原因 |
|------|--------|----------|
| `src/` 下 bin + obj | 1,359 | 构建中间产物，可由 `dotnet build` 重新生成 |
| `tests/` 下 bin + obj | 560 | 同上 |
| `tools/` 下 bin + obj | 111 | 同上 |
| `.workbuddy-ai/tmp/` | 40 | 临时/取证产物（含 26 MB `list-C.txt`）—— **归属未定，文件保留在磁盘，仅不入库** |
| `dist/` | 12 | `dotnet publish` 输出（.dll/.exe/.pdb，4.15 MB）—— 大型构建产物 |
| **合计** | **2,082** | |

**明确的「零纳入」项**（逐项验证）：

| 项 | 验证结果 |
|----|----------|
| 用户真实音效库数据库 | **不在仓库内**（位于 `E:\WEN Sound Cleaner Data\`，项目根之外）；`git ls-files` 中 `*.db` 命中 **0** |
| 测试数据库 | 库内无 `*.db` / `*.db-journal` / `*.db-wal` / `*.sqlite*` |
| 二进制产物 | `git ls-files` 中 `*.exe` / `*.dll` / `*.pdb` 命中 **0** |
| 密钥 / 敏感信息 | 全库扫描 `password\|secret\|api_key\|token\|connectionstring` → **0 命中**；`NuGet.config` 仅指向公共 `nuget.org` |
| 其它三个项目 | `git ls-files` 无 `2026-10-12-21-01-52` / `WEN-Audio-Platform` 路径（`Library*` 命中项均为 Cleaner 自身的 `Libraries/` 源码） |

**排除规则验证**（`git check-ignore -v`）：

```
.gitignore:494:dist/                 → dist/framework-dependent/WENSoundCleaner.App.exe
.gitignore:501:.workbuddy-ai/tmp/    → .workbuddy-ai/tmp/list-C.txt
.gitignore:33:[Bb]in/                → src/WENSoundCleaner.App/bin
```

## 6. `.gitignore` 内容

**处理方式**：项目根**已存在** `.gitignore`（8,496 字节，482 行，标准 `dotnet new gitignore` 模板，日期 2026-09-29）。按工单 §三.4「不得覆盖已有文件」，**未覆盖、未删改原有 482 行**，仅在其末尾**追加**项目专属规则。

追加部分（`.gitignore` 第 484 行起）全文：

```gitignore
# ============================================================
# WEN Sound Cleaner — 项目专属排除规则
# ============================================================
# 追加于「Stage 6-PRE 版本控制基线建立」施工。
# ⚠️ 以上 482 行为标准 `dotnet new gitignore` 模板，【一行未改动】；
#    以下为本项目按实际目录结构补充的规则。

# ---------- 构建产物 ----------
# dist/ 是 `dotnet publish` 的输出（.dll/.exe/.pdb，约 4.2 MB），
# 可由源代码重新生成，属于「大型无关构建产物」，不纳入版本控制。
dist/

# ---------- .workbuddy-ai 临时与取证产物 ----------
# ⚠️ 归属未定（见 .workbuddy-ai/memory/2026-10-13.md 的记录）：
#    包含 26 MB 的 list-C.txt 等 09-29/09-30 取证产物。
#    按施工单 §四「无法判断归属的先保留并报告，不要擅自处理」——
#    【文件保留在磁盘上，只是不纳入版本控制】。
.workbuddy-ai/tmp/

# ---------- 测试临时产物 ----------
# 测试一律使用 TempDatabase / TempDirectory（临时目录），
# 这里只是兜底：万一有测试产物落回仓库，也不要进版本控制。
*.test.db
*.test.db-journal
*.test.db-wal
*_test.db
TempDatabase/
TempDirectory/
```

**原有 482 行模板已覆盖的项目**（无需重复）：`[Bb]in/`、`[Oo]bj/`、`*.pdb`、`*.log`、`*.tmp`、`.vs/`、`*.user`、`.env`、`*.pfx`、`.DS_Store`、`Thumbs.db` 等。

## 7. 数据库及用户数据保护验证结果

| 项 | 施工前 | 施工后 | 判定 |
|----|--------|--------|------|
| 真实库路径 | `E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db` | 同 | — |
| 文件大小 | `372,097,024 B` | `372,097,024 B` | ✅ 一致 |
| **SHA-256** | `675ebc9bd8ab07bcf0701cefe5cee4131c4a98ec624e39e4ac1cf30915c9f17e` | `675ebc9bd8ab07bcf0701cefe5cee4131c4a98ec624e39e4ac1cf30915c9f17e` | ✅ **MATCH = True** |
| `ui-settings.json` | 42 B，2026-10-02 01:26 | 42 B，2026-10-02 01:26 | ✅ 未被改动 |
| 运行进程 | 无 `WENSoundCleaner` / 无 `dotnet` | 无 | ✅ 未结束任何进程 |

- 数据库位于**项目根之外**（`E:\WEN Sound Cleaner Data\`），结构上不可能被纳入本仓库。
- **未删除任何文件**：`.workbuddy-ai/tmp/` 的 40 个文件（含 26 MB `list-C.txt`）**原样保留在磁盘**，仅排除出版本控制。
- **未移动任何用户文件、未清理回收站、未修改用户配置**。

## 8. 工作区状态

```
$ git status --porcelain
（无输出）

变更条数: 0
```

- **工作区干净**（含报告入库提交后复核）。
- 提交内容可读取性验证：`git cat-file -p HEAD` 正常返回 tree/author/committer/message；`git ls-tree -r --name-only HEAD` 返回 363 个文件。

## 9. 发现的遗留问题

### Q1 ⭐⭐ 跨仓库依赖：Core 引用了仓库外的 Platform 源码

`src/WENSoundCleaner.Core/WENSoundCleaner.Core.csproj:38`：

```xml
<ProjectReference Include="..\..\..\2026-10-12-21-01-52\WEN-Audio-Platform\src\WEN.Audio.SDK\WEN.Audio.SDK.csproj" />
```

- 该路径**指向仓库之外**（`E:\WorkBuddy Ai\2026-10-12-21-01-52\WEN-Audio-Platform\`）。
- Git **只记录路径字符串，不会纳入该文件** ⇒ 当前仓库**自身完整**，但**全新克隆后无法编译**（缺 Platform SDK）。
- 建议（**未实施，留待用户决策**）：后续或改为 NuGet 包引用、或把 SDK 以 submodule/子目录方式纳入、或在 README 中明确声明外部前置条件。**本阶段未擅自改动**。

### Q2 `core.autocrlf = true`（机器级配置）

- 生效值来自机器级 Git 配置（Git for Windows 默认），**非本项目设置，未修改**。
- 提交时产生若干 `LF will be replaced by CRLF the next time Git touches it` 警告（无害）。
- ⚠️ 潜在影响：将来若在其他平台克隆，行尾会被改写并可能产生「整文件差异」。若需要确定性，可考虑增加 `.gitattributes`（如 `* text=auto eol=crlf`）。**本阶段未实施**。

### Q3 报告与记忆文件自身入库

- 本报告与 `.workbuddy-ai/memory/` 的更新都在基线提交之后生成。为使「工作区干净」这一验收项成立，**各追加了一次提交**（见 §2 提交历史）。
- **基线提交本身未被 amend、未被修改**，不存在伪造历史。
- ⚠️ 副作用：因为 `.workbuddy-ai/memory/` 已纳入版本控制，**今后每次写项目记忆都会产生一次新提交**。这是设计后果（工单要求「`.workbuddy-ai/` 的正式记忆与报告不能整个目录忽略」），不是缺陷。

### Q4 `.workbuddy-ai/tmp/` 归属未定（沿用既有结论）

- 40 个文件 / 25.7 MB，含 `list-C.txt`（26 MB，2026-09-29 取证产物）。
- 按工单 §四「无法判断是否属于用户数据的先保留并报告」⇒ **保留在磁盘，仅排除出版本控制**，等用户决定。

### Q5 未纳入版本控制的其它内容

- `dist/`（12 文件 / 4.15 MB）：若用户希望把 V1.0.0 发布产物一并留档，可解除 `dist/` 忽略后单独提交。**本阶段按「大型构建产物」排除**。

---

## 验收对照表

| 工单 §六 验收项 | 结果 |
|-----------------|------|
| Git 仓库位于 Cleaner 根目录 | ✅ `E:/WorkBuddy Ai/SoundCleaner/.git` |
| 独立仓库，不包含其它项目 | ✅ 无 `2026-10-12-21-01-52` / Library / AudioBus 路径 |
| 初始提交成功 | ✅ `5b4d8534eaf251fffbd36dbc8595b619527aa191` |
| 用户数据未进入版本控制 | ✅ `*.db` / `*.exe` / `*.dll` / `*.pdb` 命中 0；无密钥 |
| 原有源代码没有被修改 | ✅ 仅追加 `.gitignore`；源码零改动 |
| 原有数据库 SHA-256 前后一致 | ✅ `675ebc9b…f17e`，MATCH = True |
| 用户配置没有被修改 | ✅ `ui-settings.json` 未变 |
| 原有文件没有被删除 | ✅ 零删除 |
| 工作区干净 | ✅ `git status --porcelain` 无输出 |
| 能明确列出基线提交 ID | ✅ `5b4d8534eaf251fffbd36dbc8595b619527aa191` |

**⛔ Stage 6-PRE 完成，未进入 Stage 6 正式编码。等待用户审阅与下一步授权。**
