# 使用说明

## 运行前

- 运行环境：Windows 10/11 x64，需要 .NET 10 运行时（自包含发布则不需要）。
- 原生模块 `downcraft_native.dll` 与 exe 放在同一目录即可；没有它会自动用托管实现（功能不变，稍慢）。
- 默认目标目录：`%APPDATA%\.minecraft`（官方启动器的标准目录）。建议用 `-d` 显式指定你启动器使用的目录。

```powershell
# 构建后直接运行
src\DownCraft.Cli\bin\Release\net10.0\downcraft.exe --help
src\DownCraft.Gui\bin\Release\net10.0-windows\DownCraft.Gui.exe

# 或从源码运行
dotnet run --project src/DownCraft.Cli -- install 1.20.1 --no-assets
```

## 命令行 `downcraft`

### `downcraft install [版本] [选项]`

缺省版本时使用**最新正式版**。

| 选项 | 说明 |
| --- | --- |
| `-d, --dir <目录>` | 目标 `.minecraft` 目录 |
| `-l, --loader <类型>` | `vanilla`（默认）/ `fabric` / `quilt` / `forge` / `neoforge` |
| `--loader-version <v>` | 指定加载器版本；留空取最新稳定/推荐版（如 Forge 用 `47.4.28` 这种不带 MC 前缀的写法也可以） |
| `--channel <类型>` | 版本类型：`release`（默认）/ `snapshot` / `april-fools` / `legacy` / `all`，也接受中文「正式版 / 快照版 / 愚人节版 / 早期测试版 / 全部」。不写版本号时取该类型最新版 |
| `-j, --parallel <N>` | 并发下载数，默认 16（1–128） |
| `-s, --source <id,id>` | 下载源顺序，如 `bmclapi,mojang` |
| `--sources-file <path>` | 使用自定义 `sources.json` |
| `--priority` | 按配置优先级，而不是实测延迟排序 |
| `--no-probe` | 跳过开头的源测速 |
| `--no-assets` | 不下载资源文件（贴图/声音）。安装更快，但游戏内会缺资源 |
| `--no-profile` | 不写 `launcher_profiles.json` |
| `--no-java` / `--java-path <java.exe>` | 不自动下载 Java；指定已有 Java |
| `--no-installer` / `--extract-only` | 只放置 Forge/NeoForge 启动配置，不执行安装器 |
| `--profile-name <名称>` | 启动器里显示的条目名 |
| `--refresh` | 忽略本地元数据缓存 |
| `-v, --verbose` | 输出调试日志（含每个文件的源选择） |

旧的 `--snapshot`、`--all` 仍然兼容，分别等价于 `--channel snapshot`、`--channel all`。
显式指定版本号时，`--channel` 只用于提示：版本与类型不一致会打警告，但仍按指定版本安装。

示例：

```powershell
downcraft install                                   # 最新正式版，原版
downcraft install 1.20.1 -d "D:\Games\.minecraft"
downcraft install 1.20.1 --loader fabric
downcraft install 1.20.1 --loader forge --loader-version 47.4.28
downcraft install 1.21.1 --loader neoforge
downcraft install 1.20.1 --loader quilt --no-assets
downcraft install 1.21.4 -j 32 --source bmclapi,mojang
downcraft install --channel snapshot                    # 最新快照
downcraft install --channel april-fools --no-assets     # 最新愚人节版
downcraft install 15w14a --channel april-fools          # 指定版本
```

### `downcraft verify [版本] [选项]`

只读校验：按同样的选项重建文件清单，逐项检查大小与 SHA-1，**不下载**。
适合「文件搬过机器/被清理过」之后自检，或离线环境确认完整性。

```powershell
downcraft verify 1.20.1
downcraft verify 1.20.1 --loader fabric -d "D:\Games\.minecraft"
downcraft verify --channel snapshot                     # 校验该类型最新版
```

输出 `正常 N 个 / 缺失或损坏 M 个`；有缺失时退出码为 1。
不带版本号时，`--channel` 用于选择该类型的最新版（选项含义与 `install` 相同）。

### `downcraft list`

```powershell
downcraft list                 # 远程：默认列 20 个正式版
downcraft list --channel snapshot   # 只看快照版
downcraft list --channel april-fools
downcraft list --channel legacy -n 50
downcraft list --channel all -n 50  # 全部版本（等价于旧的 --all）
downcraft list -q 1.20         # 搜索
downcraft list --installed     # 本地：已安装的版本、类型、继承关系、jar 大小
```

旧的 `--snapshot`、`--all` 仍可用。输出首两行分别是「清单总数 + 各类型计数」和「当前类型 + 数量」。

### `downcraft loaders [版本] --kind <fabric|forge|neoforge|quilt>`

列出某加载器可用于该游戏版本的所有版本（最新在前），并给出安装示例命令。

```powershell
downcraft loaders 1.20.1 --kind fabric
downcraft loaders 1.21.1 --kind neoforge
```

### `downcraft sources [list|test|enable|disable|export|path]`

```powershell
downcraft sources list           # 表格：ID、名称、区域、优先级、启用状态、最近延迟
downcraft sources test           # 重新测速
downcraft sources disable neoforge
downcraft sources export -o D:\mirror\sources.json
downcraft sources path           # 用户配置路径（不存在则用内置配置）
```

详见 [SOURCES.md](SOURCES.md)。

### `downcraft java`

```powershell
downcraft java                  # 检测本机可用的 Java（>=8）
downcraft java --detect         # 同上（显式写法）
downcraft java --list           # 列出 Mojang 提供的运行时组件与 Java 版本
downcraft java --install 21     # 下载 Java 21 到 <dir>/runtime（默认 %APPDATA%\.minecraft）
downcraft java --for 1.20.1     # 该版本需要 Java 17+，并给出本机推荐
downcraft java --for 26w14a     # 需要 Java 25+
```

### `downcraft launchers [--json]`

只读扫描本机常见启动器（官方启动器、PCL2、HMCL、PrismLauncher、MultiMC、ATLauncher、
Modrinth App、CurseForge、BakaXL）与它们使用的 `.minecraft` 目录。
**不会修改文件、不会联网、不会启动进程**。

```powershell
downcraft launchers           # 启动器列表、建议安装目录（[存在] / [将新建]）、启动器记录的 Java
downcraft launchers --json    # 机器可读输出，便于脚本使用
```

把建议目录直接传给安装命令即可：

```powershell
downcraft install 1.20.1 -d "<建议目录>"
```

### `downcraft doctor`

一次性检查：系统信息、原生模块、目标目录可写性、磁盘空间、各源延迟、已装 Java、启动器（只读扫描）、缓存位置。

## 图形界面

![界面](images/gui-progress.png)

- **游戏目录**：默认 `%APPDATA%\.minecraft`；如果该位置不可写（受安全策略限制），
  会自动改选一个可写目录。可随时「浏览…」更换；
  也可以点「检测启动器…（只读）」，在确认框（说明只读、不联网、不改文件）后列出建议目录，一键「使用此目录」。
- **版本类型**：**正式版**（默认）/ **快照版** / **愚人节版** / **早期测试版**；切换后下方版本列表与「共 N 个」计数同步变化。
- **Minecraft 版本**：下拉列表来自官方清单（按所选版本类型过滤），也可以直接输入（快照/旧版）。
- **加载器**：切到 Fabric/Quilt/Forge/NeoForge 时自动查询该游戏版本的可用加载器版本；
  留「最新（自动）」即用最新稳定版（Forge 走 recommended → latest）。
- **Java 运行时（自动补全）**：启动即检测并列出本机 Java（版本 + 来源/路径，来源含内置 runtime、`JAVA_HOME`、
  PATH、常见安装目录与注册表）；选择版本后显示「需要 Java X+」并自动选择最佳，也可「选择 java.exe…」手动指定；
  缺失时可勾选自动下载 Mojang 运行时（Forge/NeoForge 需要，原版安装不需要 Java）。
- **下载选项**：资源文件、`launcher_profiles.json`、自动下载 Java；并发数与下载源策略。
- **开始下载 / 安装**：实时显示阶段、字节进度、速度、当前文件；日志按级别着色。
- **取消**：立即中断；已下载文件保留，下次续传。
- **校验文件**：等价于 `downcraft verify`。

## 与启动器配合

安装完成后，打开你的启动器：

- **自动检测**：`downcraft launchers` 或 GUI 的「检测启动器…（只读）」会扫描官方启动器、PCL2、HMCL、
  PrismLauncher、MultiMC 等，给出可直接使用的 `.minecraft` 目录；用 `-d` 或「使用此目录」切换过去即可。
- **HMCL / PCL2**：直接把「游戏目录」指向本工具的目标目录，版本列表里就会出现
  `1.20.1`、`fabric-loader-0.20.1-1.20.1`、`1.20.1-forge-47.4.28` 等条目。
- **PrismLauncher / MultiMC**：检测结果里的实例目录需要在启动器内重新导入（「添加实例 → 导入」），
  或把它们实例的 `.minecraft` 指向同一目录。
- **官方启动器**：本工具会写入 `launcher_profiles.json`，重启启动器即可在版本下拉框看到。

> 启动器选择哪个版本取决于它自己的逻辑；加载器版本的 `inheritsFrom` 指向原版，
> 所以原版文件必须一起装（本工具总是先装原版再装加载器）。

## 环境变量

| 变量 | 作用 |
| --- | --- |
| `DOWNCRAFT_NO_PROGRESS=1` | 命令行不渲染单行进度（适合 CI/日志） |
| `DOWNCRAFT_GUI_LOG=<path>` | 指定 GUI 崩溃日志路径 |
| `HTTP_PROXY` / `HTTPS_PROXY` | 标准代理变量，`HttpClient` 会自动使用 |

## 退出码

| 码 | 含义 |
| --- | --- |
| 0 | 成功 |
| 1 | 失败（下载/校验/安装错误，细节已打印） |
| 2 | 用法错误（未知命令、参数不对） |
| 130 | 用户中断（Ctrl+C） |

## 常见问题

**「版本清单中没有 “xxx”」**
版本号拼写不对，或该版本已被移除。先 `downcraft list -q <片段>` 确认。

**检测不到启动器**
只识别常见启动器（官方启动器、PCL2、HMCL、PrismLauncher、MultiMC、ATLauncher、Modrinth App、
CurseForge、BakaXL）；便携版或自定义数据目录可能不在默认位置。直接用 `-d` 指定目录即可，
`downcraft launchers --json` 可查看完整扫描结果。

**检测不到 Java / Java 版本不够**
`downcraft java` 会扫描内置 runtime、`JAVA_HOME`、PATH、常见安装目录与注册表；
`downcraft java --for <版本>` 可查看该版本的要求与本机推荐。
Forge/NeoForge 缺 Java 时默认自动下载 Mojang 运行时，也可以 `downcraft java --install 21` 预先装好，
或用 `--java-path` 指定现有 `java.exe`。

**Forge/NeoForge 安装器失败**
先看日志末尾的安装器输出（本工具会把最后 8–12 行原样贴出来）。常见原因：

- 无法访问 Forge/NeoForge 官方 Maven：已内置「预置依赖 + BMCLAPI」策略，
  若仍失败，检查 `downcraft sources test`，或手动指定 `--java-path` 别的 Java 重试；
- 没有 Java：默认会尝试自动下载 Mojang 运行时；如果之前用 `--no-java` 关掉了，去掉该参数即可，
  也可以先 `downcraft java --install 21` 准备好再装；
- 安全软件拦截写入：换一个可写目录（`-d`），或把工具目录加入白名单。

**「无法在 … 创建目录」**
目标目录只读/无权限/被安全软件拦截。换目录，或给当前用户写权限。

**某些文件一直 403 / 下载很慢**
`downcraft doctor` 看各源延迟；用 `--source` 指定更快的源；或 `downcraft sources disable <慢源>`。
BMCLAPI 偶尔对个别 Maven 路径返回 403（上游镜像拒绝），会自动回退官方源。

**资源文件太大 / 只想先能进游戏**
`--no-assets`。之后想补资源，去掉该参数再跑一次即可（已下载部分会跳过）。

**能装 OptiFine / LiteLoader 吗？**
不自带。OptiFine 需要它自己的安装器；LiteLoader 已过时。可先用本工具装原版，
再用对应安装器补丁。Forge/NeoForge/Fabric/Quilt 四种加载器已内置。

**会封号吗？**
不会。本工具只下载公开的客户端文件，不接触账号、不修改客户端逻辑，也不需要登录。

**能装多个版本到同一目录吗？**
可以，`versions/` 下每个版本独立目录，`libraries`/`assets` 共享去重。
示例：`downcraft install 1.20.1 --loader fabric` 与 `downcraft install 1.20.1 --loader forge`
可以装在同一个 `.minecraft`。
