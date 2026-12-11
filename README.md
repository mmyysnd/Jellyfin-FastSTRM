# Jellyfin-FastSTRM

<p align="center">
  <strong>⚡ 专为 Jellyfin 打造的 .strm 媒体秒开加速插件 | Instant Playback Plugin for Jellyfin STRM Streams</strong>
</p>

<p align="center">
  <strong>简体中文</strong> | <a href="README.en.md">English</a>
</p>

<p align="center">
  <a href="https://github.com/mmyysnd/Jellyfin-FastSTRM/releases"><img src="https://img.shields.io/github/v/release/mmyysnd/Jellyfin-FastSTRM?color=blue&label=Release" alt="Latest Release"></a>
  <a href="https://jellyfin.org/"><img src="https://img.shields.io/badge/Jellyfin-10.11%20%7C%2012.x-purple.svg" alt="Jellyfin Version"></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-9.0-blueviolet.svg" alt=".NET 9.0"></a>
  <a href="https://github.com/mmyysnd/Jellyfin-FastSTRM/releases"><img src="https://img.shields.io/github/downloads/mmyysnd/Jellyfin-FastSTRM/total?color=green" alt="Downloads"></a>
  <a href="https://github.com/mmyysnd/Jellyfin-FastSTRM/stargazers"><img src="https://img.shields.io/github/stars/mmyysnd/Jellyfin-FastSTRM?color=orange" alt="Stars"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/mmyysnd/Jellyfin-FastSTRM?label=License" alt="License"></a>
</p>

---

## 📖 项目简介 (Introduction)

**FastSTRM** 是一个专为 **Jellyfin** 媒体服务器设计的 `.strm` 文件播放加速插件。

通过在 Jellyfin 底层注入 `IMediaSourceManager` 拦截装饰器，配合**全库预探测**与**入库自动探测**机制，消除播放直链或网盘 STRM 媒体时由 `ffprobe` 远程网络探测引起的漫长等待，实现**毫秒级秒开起播**。

### 🎯 适用场景与解决的痛点
- **AList / OpenList / WebDAV 挂载**：解决 115网盘、阿里云盘、夸克网盘、天翼云、OneDrive 等挂载 STRM 播放转圈问题。
- **CloudDrive2 (CD2) / Rclone 挂载**：消除远程挂载直链每次起播耗时 3~15 秒的 `ffprobe` 网络探测。
- **避免探测超时与播放失败**：防止因远程网盘直链限速或响应慢导致的播放超时报错。
- **多端秒开**：无论 Web 网页端、电视 TV 端（Android TV / Apple TV）、手机端还是第三方客户端，均可享受秒开体验。

---

## ✨ 核心特性 (Key Features)

- ⚡ **毫秒级极速起播**：直接拦截播放源解析管线，已探测且链接未变更的 `.strm` 跳过远程 `ffprobe`，点击即播。
- 🛡️ **安全三路路由分流**：
  - **非 `.strm` 本地文件 / 非探测请求**：100% 原始透传，零副作用；
  - **已有完整流信息且 `.strm` 目标未变更**：校验 `RunTimeTicks`、`ShortcutPath` 与有效主媒体流后跳过探测（`allowMediaProbe = false`），秒开直连；
  - **未探测、流信息缺失或 `.strm` 内容已更新**：自动放行官方媒体探测并刷新数据库，避免播放旧链接或起播失败。
- 🔍 **纯流探测引擎 (Direct Probe Engine)**：
  - 优先直调 Jellyfin 内置 `ProbeProvider`，绕过 TMDB / TVDB / OMDb 等远端元数据与图片刮削，大幅提速并避免刮削源限流；
  - 支持 **增量探测 (Incremental)** 与 **全量探测 (Full)**，内置单条 60 秒超时保护，单链挂死自动跳过不阻塞整批任务。
- 🎬 **播放自动避让 & 入库防抖队列**：
  - 实时监听媒体库新入库事件，经 30 秒滑动防抖后进入去重串行队列自动探测，避开扫描刮削高峰；
  - 检测到任意客户端处于活跃播放状态时自动暂停后台探测，播放结束后自动恢复，不与前端观影抢占网盘连接。
- 📊 **可视化控制台面板**：内置 Jellyfin 管理员后台 UI，直观展示媒体统计、实时进度条、防限流配置及一键启停任务。
- 🌐 **RESTful API 接口**：支持外部自动化脚本查询状态及启停探测任务。

---

## 🛠️ 工作原理 (How It Works)

```text
[ 用户发起播放请求 ]
         │
         ▼
[ MediaSourceInterceptor (装饰器拦截) ]
         │
 ┌───────┴──────────────────────────────────┐
 │                                          │
 ▼ 是 .strm 文件 (allowMediaProbe=true)      ▼ 非 .strm / 非探测请求
校验 RunTimeTicks + 主媒体流 + .strm URL     100% 透传原生管线
 │
 ├──▶ 已有完整流信息且磁盘 URL 未变 ──▶ allowMediaProbe = false ──▶ 毫秒级秒开
 │
 └──▶ 首次播放 / 缺少流信息 / URL 已变 ──▶ allowMediaProbe = true  ──▶ 走原生探测并更新入库
```

---

## 📦 安装与部署 (Installation)

### 方式一：通过 Jellyfin 插件存储库安装（推荐）

支持在 Jellyfin 后台直接安装、更新，并正常展示插件详情与版本历史：

1. 登录 Jellyfin 管理员账号，进入 **控制台 -> 插件 -> 存储库** 选项卡。
2. 点击 **+** 添加存储库：
   - **存储库名称**：`FastSTRM`
   - **存储库 URL**：`https://raw.githubusercontent.com/mmyysnd/Jellyfin-FastSTRM/main/manifest.json`
3. 保存后切换到 **目录** 选项卡，搜索并点击安装 **FastSTRM**。
4. **重启 Jellyfin 服务** 即可激活插件。

---

### 方式二：手动下载 Release 安装

1. 前往 [Releases 页面](https://github.com/mmyysnd/Jellyfin-FastSTRM/releases) 下载最新的 `FastSTRM.zip`（内含 `FastSTRM.dll` 与 `meta.json`）或 `FastSTRM.dll`。
2. 在 Jellyfin 插件目录中新建 `FastSTRM` 文件夹，并将解压后的文件（包含 `FastSTRM.dll` 和 `meta.json`）放入其中：

| 运行环境 | 常见插件路径 (Plugin Path) |
| :--- | :--- |
| **Docker (官方 / LSIO / 各种 NAS)** | `<配置映射路径>/plugins/FastSTRM/FastSTRM.dll` 或 `/config/plugins/FastSTRM/FastSTRM.dll` |
| **Linux (Debian/Ubuntu/CentOS)** | `/var/lib/jellyfin/plugins/FastSTRM/FastSTRM.dll` |
| **Windows 服务版 (默认安装)** | `C:\ProgramData\Jellyfin\Server\plugins\FastSTRM\FastSTRM.dll` |
| **Windows 便携版 / 用户模式** | `%LOCALAPPDATA%\jellyfin\plugins\FastSTRM\FastSTRM.dll` |

3. **重启 Jellyfin 服务**。
4. 登录 Jellyfin 管理员账号，进入 **控制台 -> 插件**，即可看到 **FastSTRM** 已激活（若同时添加了方式一中的存储库 URL，手动安装的插件也可正常获取更新与详情）。

> **从 v2.x 升级提醒**：由于 v3.0.0 起变更了插件 GUID，升级前请先**彻底停止 Jellyfin 服务**，删除旧版 `FastSTRM` 插件目录后再放入新版文件并重启，以免残留旧目录引起版本冲突或状态卡在 `Restart`。

---

### 方式三：从源码编译构建

系统需安装 [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)。

```bash
# 1. 克隆代码仓库
git clone https://github.com/mmyysnd/Jellyfin-FastSTRM.git
cd Jellyfin-FastSTRM

# 2. 编译发布版本
dotnet build -c Release
```

编译完成后，产物位于 `bin/Release/net9.0/FastSTRM.dll`，将其复制到上述插件目录即可。

---

## 🖥️ 控制台使用指南 (Usage Guide)

进入 Jellyfin 管理控制台，在左侧导航栏的 **插件** 列表中点击 **FastSTRM**：

1. **媒体库统计仪表盘**：
   - `.strm 媒体数量`：当前媒体库中全部 STRM 视频总数。
   - `已有流信息`：已完成探测、支持毫秒级秒开的视频数。
   - `缺少流信息`：尚未获取流信息的视频数。
2. **执行预探测**：
   - **增量探测**：仅探测“缺少流信息”的视频，速度极快。
   - **全量探测**：扫描全库所有 STRM 视频并刷新流信息。
   - 点击 **启动预探测** 后可实时查看进度百分比与当前处理文件名，可随时点击 **停止**。
3. **Strm 入库自动探测**：
   - 勾选 **Strm入库自动探测** 并点击 **保存**。当媒体库扫描到新加入的 STRM 文件时，插件将在入库静默 30 秒防抖后按队列串行自动完成探测，无需手动操作；有用户正在播放时会自动暂停避让。
4. **探测间隔与批次冷却（防网盘限流）**：
   - `单文件探测间隔 (毫秒)`：每次探测完成后的等待时间，建议 115 / 网盘等易触发风控限流的用户设置为 `1000 ~ 3000`。
   - `批次冷却数量 (个)` / `批次冷却时长 (秒)`：每连续探测指定数量的文件后额外暂停指定秒数，配合单文件间隔控制请求节奏（`0` 表示关闭）。

---

## 🔌 API 接口 (REST API Reference)

FastSTRM 提供了标准 RESTful API（需管理员权限 Token 或已登录会话）：

| 请求方式 | 路径 | 描述 |
| :--- | :--- | :--- |
| `GET` | `/FastStrm/Summary` | 获取媒体库 STRM 统计概览（总数/已探测/未探测） |
| `POST` | `/FastStrm/Probe/Start?mode=Incremental` | 启动预探测任务（参数 `Incremental` 或 `Full`） |
| `POST` | `/FastStrm/Probe/Stop` | 停止当前正在运行的预探测任务 |
| `GET` | `/FastStrm/Probe/Status` | 查询当前预探测任务状态、进度及当前处理文件名 |

---

## 🌐 English Overview

**FastSTRM** is a Jellyfin plugin designed to eliminate playback start delay for `.strm` files (such as AList, OpenList, WebDAV, CloudDrive, or remote cloud storage streams).

- **Zero-Delay Playback**: Intercepts `IMediaSourceManager` to skip remote `ffprobe` calls when stream info is already available.
- **Serialized Background Prober**: Supports full/incremental batch probing, queued auto-probing on newly added `.strm` media, and configurable per-item/batch rate-limiting.
- **Plugin Repository URL**: `https://raw.githubusercontent.com/mmyysnd/Jellyfin-FastSTRM/main/manifest.json`
- **Compatibility**: Supports Jellyfin 10.11+ and 12.x (built on .NET 9.0).
- 📖 **[Full English Documentation](README.en.md)**
