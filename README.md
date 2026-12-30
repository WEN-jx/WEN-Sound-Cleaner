# WEN Sound Cleaner

Windows 桌面端的**音效素材库管理与安全清理工具**。面向日常使用大型音效素材库（几十万个文件、多个库、多个外置硬盘）的音频工作者。

V1 只做一件事，但要求做对：**让用户安全地管理多个音频库，识别重复内容，理解清理结果，并且可以放心撤销错误操作。**

---

## 一、这个程序做什么

| 能力 | 说明 |
| --- | --- |
| 多音频库管理 | 可以同时管理多个库（本地盘 / 外置盘），每个库一个根目录 |
| 音频文件扫描 | 增量扫描，只重扫变化过的文件；支持暂停 / 继续 / 取消 |
| 精确重复检测 | 按 **SHA-256 内容指纹**判断，只认「字节完全一致」 |
| 音效包级重复检测 | 把重复结果按父文件夹（音效包）聚合，一眼看出哪两个包在打架 |
| 两个音频库之间比较 | 库 A ↔ 库 B 的 A/B 对比 |
| 音效包合并 | 把源包里**独有的**文件复制进目标包 |
| 文件夹移动与整理 | 单个文件移动到指定目录，搬完自动做**局部**同步 |
| 空文件夹清理 | 独立于音频扫描的目录级清理 |
| 清理结果展示 | 每次清理留下可追溯的批次记录 |
| 撤销与恢复 | 从回收站按批次恢复，**不依赖自建备份** |
| 启动时变化检测 | 下次启动时轻量比对「上次确认过的顶层结构」，只报告变化项 |
| 系统托盘 | 关闭窗口不退出程序，任务进度可恢复 |
| 单实例运行 | 第二次启动会把已有窗口叫到前台，而不是开第二个实例 |
| 多主题外观（v2.0） | 支持「跟随系统 / 黑夜工作室 / 明亮白天 / 石墨暖灰 / 午夜深蓝」免重启切换 |
| 智能整理重复包 | 先弹出整理方案预览，确认后合并独有音效并将重复包安全送入回收站 |

### 明确不做的事（V1 范围冻结）

- ❌ AI 音频识别 / 自动命名 / 自动分类
- ❌ 相似度搜索（只做**精确**重复）
- ❌ UCS 自动重命名体系
- ❌ 云端同步 / 在线数据库
- ❌ 自动重构用户音频库、自动删除「可能没价值」的内容
- ❌ 完整的 Soundminer 式素材管理平台

### 两条永不违反的规则

1. **绝不自动删除。** 任何删除都必须由用户明确确认，默认走 **Windows 回收站**，程序里**没有**永久删除这条路径。
2. **绝不替用户决定「保留哪一份」。** 程序可以算出哪些文件字节一致，但「留下哪个、删掉哪个」永远由用户勾选。

---

## 二、运行环境

| 项目 | 要求 |
| --- | --- |
| 操作系统 | Windows 10 / 11，**64 位** |
| 运行时 | **.NET 10 Desktop Runtime**（或使用自包含发布包，则无需预装） |
| 架构 | **x64**（程序已显式锁定 x64；音效库动辄上百 GB，32 位进程地址空间不够） |
| 磁盘 | 数据目录所在盘需要少量空间（数据库 + 日志 + 快照） |

程序**不需要**管理员权限，也不写注册表（除 Windows 自身为托盘 / 通知区域维护的部分）。

---

## 三、数据存放在哪里

程序严格遵循**代码与数据完全分离**：

```
E:\WEN Sound Cleaner Data\          ← 全部程序数据都在这里（支持环境变量 WEN_SOUND_CLEANER_DATA_ROOT 覆盖）
├── Database\
│   ├── wensoundcleaner.db          ← SQLite 数据库（4 张表：Libraries / Files / Operations / FileAssetMap）
│   ├── pending-task.json           ← 未完成任务检查点（用于「继续上次任务」）
│   ├── notifications.log           ← 最近 300 条消息记录
│   └── ui-settings.json            ← 界面偏好（关闭提示开关、外观主题）
├── Snapshot\
│   └── latest.snapshot.json        ← 启动变化检测用的状态快照（可以随时删除，会自动重建）
├── Logs\
│   └── cleaner.log                 ← 滚动运行与异常日志
├── Cache\
└── Backup\
```

⚠️ 删除 `E:\WEN Sound Cleaner Data\` **不会**动到你的任何音频文件，只会丢掉扫描结果和清理批次记录。

---

## 四、从源码构建

前置：**.NET SDK 10**（本机验证版本：SDK `10.0.401` / 运行时 `10.0.12`）。

### ⚠️ 构建前置条件：WEN Audio Platform 1.0 的源码

本项目的 `Core` 在**编译期**直接引用 WEN Audio Platform 1.0 的真实 SDK 源码工程
（`ProjectReference`，不是复制一份契约、也不是手编 DLL —— 这样协议一旦被改动，
Cleaner 会**立刻编译失败**，而不是运行时静默出错）。

Platform 是**独立仓库**，不在这棵源码树里。所以构建前必须让构建系统能找到它，
任选一种方式即可：

```text
a. 目录并排（推荐，零配置）：
     <父目录>\
       ├─ SoundCleaner\        ← 本仓库
       └─ WEN-Audio-Platform\  ← Platform 源码

b. 环境变量：   set WEN_AUDIO_PLATFORM_ROOT=<Platform 仓库根>

c. 命令行：     dotnet build WENSoundCleaner.slnx -p:WenAudioPlatformRoot=<Platform 仓库根>

d. 本机覆盖文件：复制 platform-dependency.local.props.example 为
   platform-dependency.local.props 并填写路径（该文件不进版本控制）
```

解析规则在仓库根 `Directory.Build.props`。
找不到时构建会报 `WENPLATFORM001`（工程文件缺失时是 `WENPLATFORM002`），
并直接列出上面四条做法 —— 而不是丢一句「找不到 xxx.csproj」。

> 运行期**没有**这个依赖：Platform（Host）不在时全部接入功能静默降级，
> 单机功能与 V1.0.0 完全一致。
> 详细调查与方案见 `.workbuddy-ai/platform-integration/stage6-e-cross-repo-dependency.md`。

> **关于身份映射**：`FileAssetMap`（「这个文件是谁」，与路径无关）**不依赖**是否接入
> Platform —— 扫描发现新文件时当场建立，程序启动时在后台补齐历史记录
> （只写这一张表，绝不动 `Files`）。改名 / 移动之后身份不变，详见
> `docs/已知问题与限制.md` 第七节。

### 构建命令

```bash
# 构建全部项目（应当 0 警告 0 错误）
dotnet build WENSoundCleaner.slnx -c Release

# 跑测试
dotnet test tests/WENSoundCleaner.Tests/WENSoundCleaner.Tests.csproj -c Release      # Core
dotnet test tests/WENSoundCleaner.UiTests/WENSoundCleaner.UiTests.csproj -c Release  # 界面

# 运行程序
dotnet run --project src/WENSoundCleaner.App/WENSoundCleaner.App.csproj -c Release
```

> ⚠️ 本机 `dotnet` 不在 `PATH` 上，需要写完整路径 `"C:/Program Files/dotnet/dotnet.exe"`。
> ⚠️ 跑构建 / 测试前建议先 `export TEMP='E:\Temp'; export TMP='E:\Temp'`，避免系统临时目录被大量测试文件塞满。

### 发布

```bash
# 方式一：依赖已安装的 .NET 10 Desktop Runtime（体积小）
dotnet publish src/WENSoundCleaner.App/WENSoundCleaner.App.csproj \
  -c Release -r win-x64 --self-contained false -o dist/framework-dependent

# 方式二：自包含（体积大，但目标机器无需预装任何运行时）
dotnet publish src/WENSoundCleaner.App/WENSoundCleaner.App.csproj \
  -c Release -r win-x64 --self-contained true -o dist/self-contained
```

产物里的可执行文件是 `WENSoundCleaner.App.exe`。

> 项目**刻意不设置** `<RuntimeIdentifier>`：那会把日常构建的输出目录也变成 RID 专属子目录，并让测试项目被迫跟着带 RID。发布时才用命令行指定。

---

## 五、项目结构

```
src/WENSoundCleaner.Core/         产品核心（扫描 / 哈希 / 重复 / 清理 / 恢复 / 快照）
                                  ⚠️ 这一层【绝不】出现任何 UI 类型
src/WENSoundCleaner.App/          WPF 界面外壳（视图模型 + 窗口 + 托盘 + 单实例）
tests/WENSoundCleaner.Tests/      Core 的单元 / 集成测试
tests/WENSoundCleaner.UiTests/    真的 Show() 窗口的界面测试
tools/WENSoundCleaner.Benchmarks/ 30 万行规模的性能验证（手动运行）
docs/                             用户使用说明、已知问题
```

**分层规则**：`Core` 是产品核心，`App` 是可替换外壳。界面外壳只做「事件转发 + 弹窗 + 系统调用」三件事，业务判断一律在 Core。

---

## 六、测试

| 套件 | 数量 | 说明 |
| --- | --- | --- |
| Core（`WENSoundCleaner.Tests`） | **825** | 单元 + 集成；含 `NoPermanentDeleteTests` 源码铁律守卫 |
| 界面（`WENSoundCleaner.UiTests`） | **240** | 真的创建窗口、跑完整布局、挂全部绑定 |

界面测试之所以必须存在：XAML 的绑定路径、事件处理器名字、资源引用全是**运行期才解析的字符串**，编译期一律不报错。只跑 Core 测试完全可能全绿而程序一启动就崩。

所有测试都使用临时目录和临时数据库，**绝不触碰真实数据库和真实音效库**。

### 性能验证（手动）

```bash
dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --rows 300000
dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode duplicate --rows 300000
dotnet run -c Release --project tools/WENSoundCleaner.Benchmarks -- --mode stage7   # 假回收站，不动磁盘
```

---

## 七、关于版本与变更记录

本目录包含 `.git` 版本控制（日常迭代请先确认工作区状态）。版本号写在两个地方，改的时候必须同时改：
- `src/WENSoundCleaner.Core/AppInfo.cs` 的 `Version`（当前 `2.0.0`，界面状态栏显示的就是它）
- `src/WENSoundCleaner.App/WENSoundCleaner.App.csproj` 的 `<Version>` / `<AssemblyVersion>` / `<FileVersion>` / `<InformationalVersion>`（写入 exe 文件属性）

---

## 八、更多文档

- [`docs/用户使用说明.md`](docs/用户使用说明.md) —— 一步一步怎么用
- [`docs/已知问题与限制.md`](docs/已知问题与限制.md) —— 已知问题、可接受的限制、V2 规划
