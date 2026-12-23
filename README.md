# UTSL-Manager

<p align="center">
  <strong>Windows x64 平台 UTSL 多服务器管理器 · 内置三世界地图工坊</strong>
</p>

<p align="center">
  团队：流光工作室　·　作者：<a href="https://github.com/Pigeon-X">Pigeon-X（流光-Pigeon-X）</a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-0.3.6-7957D5" alt="Version 0.3.6">
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4" alt=".NET 10">
  <img src="https://img.shields.io/badge/UI-Avalonia%2012.1-8A2BE2" alt="Avalonia 12.1">
  <img src="https://img.shields.io/badge/license-GPL--3.0-blue" alt="GPL-3.0">
</p>

<p align="center">
  <a href="#快速开始">快速开始</a> ·
  <a href="#功能使用">功能使用</a> ·
  <a href="#程序目录">程序目录</a> ·
  <a href="#本地构建">本地构建</a> ·
  <a href="https://github.com/CNS-Team/UTSL-Manager/issues">问题反馈</a>
</p>

> [!IMPORTANT]
> **运行功能全部由 C# 与 Windows API 驱动。**
> 服务器启停、控制台、插件版本选择、沙箱和地图生成均直接调用代码与 EXE，不依赖 BAT、CMD 或 PowerShell 脚本。仓库中的脚本仅用于开发构建、打包和验收，不进入运行包。

> [!NOTE]
> 本仓库公开维护管理器源码，不包含游戏引擎二进制、私人插件、服务器配置、世界或玩家数据库。
> 界面设计参考 [PGame-TSManager](https://github.com/CNS-Team/PGame-TSManager)；地图工坊由独立仓库 [UTSL-MapStudio](https://github.com/CNS-Team/UTSL-MapStudio) 维护。

## 项目简介

UTSL-Manager 用一个暗色桌面窗口管理多套 UTSL 服务器，集中查看控制台、维护插件版本，并在同一窗口生成三世界地图。界面与后台分离，服务器加载和日志处理不占用界面线程。

| 仓库内容 | 说明 |
| --- | --- |
| 公开源码 | 管理器、Host 后台、共享运行库、测试与文档 |
| 地图工坊 | 内置 UTSL-MapStudio 2.2.0，使用官方 OTAPI.Upcoming 3.3.18，支持 Terraria 1.4.6.2、世界格式 329 和 38 项种子特性 |
| 构建方式 | 本地构建与打包；CI 仅验证公开源码和编译 |
| 数据边界 | 世界、账号、数据库、日志、私人配置和令牌不进入 Git |

## 主要功能

| 功能 | 说明 |
| --- | --- |
| 多服管理 | 一个窗口管理多个 UTSL 服务端，按 `0. / 1. / 2.` 编号排序 |
| 顺序启动 | 前一服全部世界就绪后再启动下一服，失败暂停队列 |
| 保存与停止 | 验证各世界保存结果，再停止所属进程；支持单服、重启和全部停止 |
| 世界控制台 | `1 / 2 / 3` 切换世界，或同时显示三个；中文、ANSI 色彩、独立指令输入 |
| 总插件库 | 集中维护插件，为每服选择核心与插件的精确版本 |
| 独立沙箱 | 启动前校验并复用每服独立运行目录，配置和玩家数据持久保存 |
| 地图工坊 | 实时地图预览、特殊种子、连续母图与独立三世界，附接缝地图长图 |
| 后台运行 | 关闭界面仍可保留服务器，再打开可连接原后台 |

## 运行核心与源码版本

管理器的 Terraria 1.4.6.2 适配对应以下两个 Pigeon-X 子模块。点击项目名查看该版本的上游代码。

- [UnifierTSL](https://github.com/Pigeon-X/UnifierTSL/tree/50c7a8d4e8a361b36954e3a2692cb97afecc1ef7) 位于 [external/UnifierTSL](external/UnifierTSL)，负责多世界运行和子服加载。该提交包含 1.4.6.2 标签之后的 TShockAPI 和 ManagedLauncherShutdown 修复。
- [OTAPI.UnifiedServerProcess](https://github.com/Pigeon-X/OTAPI.UnifiedServerProcess/tree/a0eaa1c723af55eadcc8ee82c749a60ef0b72881) 位于 [external/OTAPI.UnifiedServerProcess](external/OTAPI.UnifiedServerProcess)，提供与上述版本配套的 OTAPI。

已有源码目录执行 `git submodule update --init --recursive`。打包时核对两个提交，并将版本和提交写入安装清单的 `runtimeSources`。服务器仍使用管理器内已导入的核心组合。同步源码不会覆盖运行中的 DLL、世界或配置。

## 快速开始

1. **打开管理器**：运行根目录 `UTSL-Manager.exe`。首次启动名册为空，不会自动启动服务器。
2. **添加服务端**：点击「复制导入服务端包」，选择已停止的完整 UTSL 包；也可「登记现有目录」原地管理。
3. **核对配置**：在「启动设置 → 原生配置」检查游戏端口、世界列表和 REST。不同服务器必须使用不同端口。
4. **选择运行方式**：直接启动原包，或按下文在「总插件库」配置独立沙箱。
5. **启动服务器**：点击「启动」或「全部启动」，等待状态栏确认各世界就绪，再连接游戏。

复制导入保留原目录；登记现有目录仅保存引用。已在外部运行的进程显示为 `EXTERNAL`，管理器不会接管或停止它。

## 功能使用

### 启动、停止与控制台

- **全部启动**：按左侧编号依次启动；每服配置的世界全部就绪后，才启动下一服。自动启动默认关闭，可在「启动设置」开启。
- **停止 / 重启**：先逐世界保存，确认 `World saved` 后发送一次 `/off`；20 秒后若宿主残留，核对 PID、路径与创建时间，仅结束该单进程。保存失败会保留进程并提示。
- **全部停止**：先取消待启动队列，再逐服保存、停止。
- **发送指令**：选中左侧服务器，通过 `1 / 2 / 3` 选择世界，在对应控制台输入；「显示三个」可并排操作，不会广播指令。
- **关闭窗口**：只关闭界面。退出游戏服务器请使用停止按钮，不要直接结束 Host。

世界就绪检查需要 `config/config.json` 中的 `launcher.autoStartServers`，以及 `config/TShockAPI/config.json` 中有效的本机 REST 端口与令牌。三世界独立控制台需要配套 UTSL 的本地世界接口；接口未接入时显示宿主启动输出。

### 总插件库与沙箱

1. 停止目标服，打开「总插件库」并选择服务器。
2. 从该服收录核心和插件，或添加新的插件版本。
3. 选择核心版本、插件及版本，开启「独立运行沙箱」并保存。
4. 启动服务器。新版校验当前版和上一版，核对代码、插件、依赖及数据目录映射。不变时复用当前版，变更时保留上一版。

### 运行中更新插件

将可信 DLL 放入或覆盖管理器根目录 `Plugins` 下的同名文件，等复制完成后点击「扫描目录」。左侧高亮目标版本，选择「新增到此服」「更新此服」或「检查更新 · 所有已启用服」，核对各服结果再确认。扫描只收录版本，不会自动安装或停服。

「重载此服插件」按当前运行版本重新初始化。「回退此服上版」仅针对所选服最近成功切换的上版。仅暂存时原选版保持不变，手动安排维护。沙箱、版本库和归档内的 DLL 不可直接覆盖。详见 [共享运行机制](docs/SHARED-RUNTIME.md)。

### 地图工坊

打开「地图工坊」→ 设置名称、尺寸、难度、种子与生成方式 → 点击「开始生成」。下方实时查看全景，可缩放、拖动及显示接缝标记。

- **连续母图**：先生成完整母图，再分割为西、中、东三个世界。
- **独立标准三世界**分别生成常规世界，再处理接缝边界。
- **独立生态大陆**保留各图的陆地生态，只在大陆两端保留海洋。
- **独立三种子 · 边境互通**保留三张原图的海洋和出生位置。第一行填写中图种子，展开行填写西、东两图的名称和种子。点击「苍穹传说预设」可载入十周年、双邪恶、天顶三图。跨图由 EdgeStitch 处理。
- **种子与环境**：在「种子特性合集」选择特殊种子，在「基础环境补全」查看并选择需要的内容。
- **输出结果**：从地图文件夹打开新批次；只使用包含 `COMPLETE.json` 的成功批次。生成不会自动覆盖运行服地图。边界传送需要另行配置对应插件。

## 程序目录

```text
UTSL-Manager/
├─ UTSL-Manager.exe          主程序
├─ Plugins/                 总插件库，可见目录只放 DLL
├─ 服务器配置/
│  ├─ 地图/                 集中地图及工坊生成批次
│  ├─ 0.<服务器名>/         配置、数据、日志
│  └─ 1.<服务器名>/
├─ 备份/                    配置和数据备份
└─ 依赖/                    程序、引擎、运行时和管理器数据
   ├─ ManagerData/          名册、版本清单、诊断及按服持久目录
   ├─ Sandboxes/
   │  ├─ <服务器目录名>/
   │  │  ├─ 运行环境/       当前代程序、依赖、插件及兼容路径
   │  │  └─ 服数据/         指向该服持久目录的联接
   │  └─ .manager-slots/    按服务器 ID 保管上一版及事务
   └─ Runtime/              .NET 运行时
```

在启动设置里点「常用配置」可打开配置、地图、日志、备份，停服后可改监听端口和入服方式。修改监听端口时会同步管理器预检端口，其他端口保留。已启用集中地图时，启动前检查地图名称、文件和端口冲突。工坊使用官方 [OTAPI.Upcoming 3.3.18](https://www.nuget.org/packages/OTAPI.Upcoming/3.3.18) 离线制图。

新包通过 `依赖/layout-v3.json` 识别。旧版继续使用原路径。升级前备份并关闭自启动，停服后退出界面和后台。用新版 Manager.RuntimeTools 对原目录执行 `simple-copy <新包目录>`。保留原安装作为回滚副本，新包就位后对最终路径执行 `simple-prepare`。先检查两服地图和各服插件，再启动。请勿复制旧沙箱、旧索引或手动覆盖插件库。

`UTSL-Manager.exe` 负责界面，`UTSL-Manager.Host.exe` 负责后台管理，每服 `UnifierTSL.exe` 负责实际游戏。三个世界属于同一 UTSL 进程；沙箱是运行目录隔离，不是针对恶意插件的权限隔离。

### 0.3.6 世界切换

- 更新 UnifierTSL 引用与模块指纹。切图时等待原生活动区块通知再同步休眠区块内的实体。
- 保留 0.3.5 所用的模块组合，支持回退。插件归档索引完整但目录缺失时，按已校验的目录名恢复目录，仍逐个校验 DLL。

### 0.3.5 双服账号服务

- 更新 UnifierTSL 引用，登记通过真实模块加载测试的 TShockAPI 与 CustomPlayer 组合，保留旧版回退。
- 启用双服账号服务前，先备份并在离线副本迁移 PGameAPI 配置。TShockAPI 负责登录、会话和 SSC，账号服务未就绪时拒绝新连接。

### 0.3.4 旧版 Core 目录兼容

旧布局中，若本服原有的 Core 目录缺失，管理器会在停服准备时核对当前版、上一版及真实联接。仅在原路径与清单一致且没有另一份目标时重建空目录。此操作不能恢复已删除的文件。若已有同名文件、联接指向异常或两处数据冲突，管理器会保留现场并停止启动。

### 0.3.3 沙箱与发布包

新版目录（layout-v3）下，命名沙箱仅在该服停稳后整理。已有的扁平沙箱在下一次准备时核验归属、当前代和上一代，整体迁入“运行环境”。启停识别同时覆盖新旧路径。程序换版只轮换运行环境。旧版 run-* 保留原迁移流程。

“服数据”直接连到本服持久目录，删除其中的文件会影响原件。启用共享地图后，统一在“服务器配置/地图”管理世界。“运行环境”中的 world、Worlds、lib/Saves/Worlds 供兼容使用，均指向同一位置。不要递归复制或清理这些联接。发现未知文件、指向错误或残留 grouping 事务时停止整理，保留现场。

发布包仅支持 Windows x64。复制运行时资源时保留 win、win-x64，跳过原生调试符号。地图工坊仍用官方 OTAPI。应用依赖和游戏沙箱依赖分开管理。升级前停服并退出管理器，备份原程序、世界、持久目录和运行索引。请使用新版完整应用目录，覆盖复制会留下旧平台文件。回退到扁平版之前先恢复配套沙箱和索引。

## 本地构建

**环境**：Windows 10 1809+ / Windows 11、.NET 10 SDK；执行开发脚本需 PowerShell 7。运行管理器、后台、新引擎和地图工坊只需系统 .NET 10 Desktop Runtime x64。旧引擎回退时需恢复相应运行库。

```powershell
git clone --recurse-submodules https://github.com/CNS-Team/UTSL-Manager.git
cd UTSL-Manager
./scripts/Build.ps1
```

三个子模块都跟踪各自的 `main`，构建以管理器记录的具体提交为准。更新现有源码后运行 `git submodule update --init --recursive`。打包会核对 [UnifierTSL](https://github.com/Pigeon-X/UnifierTSL)、[OTAPI](https://github.com/Pigeon-X/OTAPI.UnifiedServerProcess) 和 [地图工坊](https://github.com/CNS-Team/UTSL-MapStudio) 的检出提交，并校验工坊种子清单与 OTAPI 文件摘要。可在包内 `依赖/App/package-manifest.json` 查阅 `runtimeSources`、`mapSource` 和 `mapEngine`。

完整地图包还需准备符合 [MapStudio 依赖清单](external/MapStudio/docs/DEPENDENCIES.md) 的本地合法输入，再打包到**不存在的新目录**：

```powershell
./scripts/Package.ps1 -Destination <新程序目录> -MapDependencyRoot <地图依赖根目录>
```

运行包无需 PowerShell 或 SDK；需要相应 .NET 运行时。开发脚本只参与本地构建和验收，CI 只检查公开源码与构建，不发布私人服务端数据。

## 常见问题

| 现象 | 处理方式 |
| --- | --- |
| 启动队列等待或失败 | 核对端口、REST 配置、世界名称及服务器日志；HTTP 200 的「世界不存在」不算就绪 |
| 显示 `EXTERNAL` | 原进程由管理器外启动，先通过原方式正常停止，再从管理器启动 |
| 远程桌面显示异常 | 使用 `UTSL-Manager.exe --software-rendering`；检查 `依赖/ManagerData/ui-startup.jsonl` |
| 插件更新未生效 | 确认目标服选择了新版本，并在停止后重新启动 |

反馈问题请附管理器版本、操作步骤和脱敏日志。服务器状态正常不等于玩家进服、准入与跨世界传送已通过测试。

---

源码采用 **GPL-3.0**。第三方归属见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
