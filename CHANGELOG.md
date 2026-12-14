# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [3.2.1] - 2026-12-14

### 🐛 Fixed (Bug 修复)
- **修复多版本点播刷新备用 `.strm` 触发完整刮削、阻塞主版本与反复读盘问题**：
  - 备用 `.strm` 换链刷新改为复用 `ProbeService` 直调内置 `ProbeProvider` 通道（通过延迟委托注入避免 DI 循环依赖），完全绕过远端元数据刮削与图片刷新。
  - 多条换链备用版本改为并行刷新并增加 15 秒超时保护与 `ffprobe` 子进程精准回收，同时对单条异常做隔离（并补齐 Jellyfin 10.11.0 `GetPathProtocol` 空路径守卫），确保失效或挂起的备用版本不会拖死正常主版本起播。
  - 备用 `.strm` 换链检测增加文件修改时间（`mtime`）剪枝，未修改的备用文件不再在每次点播时打开读盘；主版本保持实时精确校验。
- **修复指向 `.iso` 光盘镜像的 `.strm` 重复无效探测与统计异常**：
  - 统一识别 `.strm` 目标中的 `.iso` 链接（兼容 URL 路径、查询参数、百分号编码与本地/UNC 路径）。
  - 控制台统计基于内存字段排除 `.iso` `.strm`，不再永久计为“缺少流信息”；增量探测、全量探测与入库自动探测跳过未换链的 `.iso` `.strm`，避免反复 60 秒超时阻塞。
  - 起播与后台任务命中 `.iso` `.strm` 换链（含首次同步、`.iso -> 新 .iso` 及 `.mkv -> .iso`）时，仅清理旧内嵌流并本地同步 `ShortcutPath` 与 `DateModified` 后跳过 `ffprobe`；若从 `.iso` 换链为普通视频则正常放行探测。

---

## [3.2.0] - 2026-12-11

### ✨ Changed
- 精简代码结构，清理冗余逻辑并优化细节实现。

---

## [3.1.4] - 2026-12-11

### ✨ Improved (性能优化)
- **消除大库控制台统计 N+1 查库与全量读盘瓶颈**：`GET /FastStrm/Summary` 改为基于内存字段快速统计，0 次逐条流表查询、0 次全库读盘，大媒体库与 NAS 挂载盘下打开配置页秒出统计；增量预探测筛选增加文件修改时间（`mtime`）剪枝，避免对未改动 `.strm` 文件重复打开读盘。单条起播拦截仍保持实时精确校验，准确性不降级。

### 🐛 Fixed (边界问题修复)
- **防止探测中途换链导致旧结果覆盖新片源**：后台直调探测写库前再次校验本地 `.strm` 目标地址，若探测期间文件已换链，自动丢弃旧结果并清理残余内嵌流，避免覆盖新片源信息。
- **修复通过主条目播放多版本时，备用 `.strm` 换链仍返回旧地址**：在起播拦截阶段同步检查多版本中已变更的备用 `.strm`，仅对目标实际变更的备用版本触发刷新，未变更版本保持秒开。
- **修复同时入库的本地/合并备用 `.strm` 版本可能漏掉自动预探**：入库自动探测经防抖后自动发现并补齐同组未探测的备用 `.strm` 版本进入串行队列（兼容 Jellyfin 10.11 与 12.4）。

---

## [3.1.3] - 2026-12-11

### 🐛 Fixed (Bug 修复)

- 扫库、播放刷新或后台预探测发现 `.strm` 目标变更时，清除原地址的内嵌流缓存。新地址探测失败后可重试。
- 手动停止或达到 60 秒超时时，只终止当前后台任务启动的 `ffprobe`。探测同一地址的独立播放请求可继续完成。
- 修复 Jellyfin 12.4 多版本 `.strm` 漏计、漏探。控制台按条目 ID 统计本地自动合并和手动合并的电影、剧集版本，全量和增量预探测分别将流信息写入对应条目。

旧版已保存地址与流信息错配的条目，可在升级后通过一次全量预探测重建流信息。

---

## [3.1.2] - 2026-12-11

### 🐛 Fixed (Bug 修复)

- 按插件清单声明的最低 ABI `10.11.0.0` 编译，修复 Jellyfin 10.11.0 无法加载插件的问题。
- 增量预探测和控制台统计统一校验主媒体流和 STRM 目标。磁盘链接与库内链接不一致，或条目仅残留分辨率但缺少视频流时，会纳入增量探测。
- 修复自动探测入队时的防抖竞态。Jellyfin 停机期间拒绝启动新的手动预探测，已取消的任务直接跳过本次探测。

### 已知问题

- 库扫描或探测失败若先更新了 STRM 链接，起播仍可能沿用此前的流信息。
- 停止后台探测时，探测同一链接的前台请求也可能被中断。

---

## [3.1.1] - 2026-12-11

### ✨ Improved (探测引擎增强)
- **直调内置 `ProbeProvider` 绕过远端元数据刮削**：
  - 后台预探测与入库自动探测优先直接调用 Jellyfin 内置 `ProbeProvider.FetchAsync`，完全跳过 TMDB / TVDB / OMDb 等远端刮削器和图片刷新，显著提升探测速度并避免触发元数据接口限流（不可用时自动回退至 `RefreshMetadata`）。
  - 改为按次构建新鲜的 `DirectoryService` 实例，避免复用的单例缓存导致 `.strm` 修改时间与新增外挂字幕无法及时生效。
- **播放时自动避让暂停后台探测**：
  - 注入 `ISessionManager` 监测活跃播放会话，在有客户端正在播放时自动暂停后台批量/入库探测，播放结束后自动恢复，避免与前端播放抢占网盘/直链并发连接；恢复后会重新校验条目状态，已通过播放探测的条目自动跳过。
- **入库自动探测轻量滑动防抖**：
  - 监听 `ItemAdded` 后引入 30 秒滑动防抖窗口，待媒体库批量扫描与元数据刮削稳定后再顺次探测，减少与扫描任务的数据库与锁竞争。

### 🐛 Fixed (Bug 修复)
- **修复单条探测无超时导致的永久阻塞及超时/停止后 `ffprobe` 进程连接残留**：为单条 `ffprobe` 探测增加 60 秒超时保护；并在超时或手动停止时先精准终止本次探测的 `ffprobe` 子进程再取消任务，解决 Jellyfin 10.11 / 12.0–12.4 内核取消探测时不回收子进程与 HTTP 连接的问题。
- **完善 `.strm` 秒开跳过判定与内容变更检测**：
  - 拦截跳过 `ffprobe` 前同步校验 `ShortcutPath` 非空、数据库存在有效主媒体流（视频/音频），防止异常记录误跳导致起播失败。
  - 轻量比对本地 `.strm` 文件首条有效 URL 与 `ShortcutPath`，磁盘内容变更后自动放行官方探测以刷新链接与流信息；当 `allowMediaProbe == false` 时直接透传免去多余查询。
- **修复后台队列持有过期 `BaseItem` 引用及并发细节**：
  - 自动探测队列与批量任务改为仅存 `Guid`，探测前实时通过 `GetItemById` 拉取最新状态，避免脏数据覆盖、重复探测或误探已删除条目；统一过滤 `MediaType.Video` 与虚拟条目。
  - 修复 `ExecuteSerializedProbeAsync` 先等冷却再校验是否需要探测的空等问题；将 `StartProbe` 的全库查询移出 `_lock` 锁外；完善 `Dispose` 生命周期与 `_probeGate` 释放保护。
- **修复 DI 装饰器链式兼容问题**：`PluginServiceRegistrator` 改为 `LastOrDefault` 以兼容多插件同时装饰 `IMediaSourceManager`，并仅在拥有底层实例所有权时执行释放。
- **修复控制台页面轮询泄漏与重复查库**：`configPage.js` 增加 `isViewActive` 生命周期守卫，杜绝离开页面后异步回调重启定时器；修复空闲态打开页面重复请求两次 `Summary` 及轮询出错未停止的问题。

---

## [3.1.0] - 2026-12-03

### ✨ Added & Improved
- **新增 Jellyfin 插件存储库支持 (`manifest.json`)**：
  - 在仓库根目录提供标准 `manifest.json` 清单，并更新 GitHub Actions 发版流程自动维护版本历史与 MD5 校验。
  - 支持在 Jellyfin **控制台 -> 插件 -> 存储库** 中添加 `https://raw.githubusercontent.com/mmyysnd/Jellyfin-FastSTRM/main/manifest.json` 一键安装、检查更新及展示完整开发者与版本信息，消除手动安装详情页报错提示（#1）。
- **新增探测间隔与批次冷却配置（防网盘风控限流）**：
  - 在配置模型与控制台界面新增 **单文件探测间隔 (毫秒)**（`ProbeIntervalMs`）、**批次冷却数量 (个)**（`ProbeBatchSize`）与 **批次冷却时长 (秒)**（`ProbeBatchPauseSeconds`），避免批量探测触发 115 / 网盘限流（#2）。
- **入库自动探测队列串行化与并发安全修复**：
  - 将 `ItemAdded` 事件的后台自动探测重构为去重串行队列，并与手动预探测共享限流闸门，杜绝批量导入剧集时的并发探测风暴。
  - 修复 `Stopping` 状态下重入启动预探测的竞态隐患，支持停止时立即中断间隔/冷却等待；新增 `Probe/Start` 接口 `mode` 参数校验与原子状态快照。
- **修复核心拦截日志级别与前端异常反馈**：
  - `MediaSourceInterceptor` 初始化及 `.strm` 起播探测拦截（跳过或首次放行 `ffprobe`）日志调整为 `Information` 级别，确保在 Jellyfin 默认日志中可见（#3）。
  - 完善控制台配置页 JS 请求 `.catch` 异常处理与错误提示。

---

## [3.0.0] - 2026-08-27

### 🚀 Major Architectural Rewrite & Features (重大重构与全新特性)

- **核心播放拦截管线重构 (IMediaSourceManager Decorator)**:
  - 彻底摒弃旧版侵入式的 HTTP ActionFilter / PlaybackInfoFilter 机制，改为在 Jellyfin 依赖注入容器中以装饰器模式包装 `IMediaSourceManager`。
  - 实现高效智能的三路分流策略：
    1. **非 `.strm` 文件**：100% 原始透传，不产生任何副作用；
    2. **已有流信息的 `.strm` 文件**（`RunTimeTicks > 0`）：直接禁用 `allowMediaProbe`，跳过远程 `ffprobe` 网络探测，真正实现秒开起播；
    3. **缺少流信息的 `.strm` 文件**（首次入库或未探测）：放行官方媒体探测，保证流信息正确写入数据库并维持兼容性。
  - 除核心拦截点 `GetPlaybackMediaSources` 外，其余所有接口方法均 100% 委托底层原生实现，保证稳定性。

- **新增后台预探测服务 (`ProbeService`)**:
  - 新增 `ProbeService` 作为 Hosted Singleton 运行在 Jellyfin 生命周期中。
  - 支持全媒体库 `.strm` 文件的后台异步探测：
    - **增量探测 (Incremental)**：仅扫描并探测数据库中缺失流信息的 `.strm` 媒体；
    - **全量探测 (Full)**：对全库所有 `.strm` 媒体执行元数据与流信息深度刷新。
  - 支持 **入库自动探测 (Auto-Probe on Item Added)**：监听 `ILibraryManager.ItemAdded` 事件，当新 `.strm` 文件入库时自动在后台触发媒体探测，无需用户手动干预。
  - 提供探测任务的取消与中断控制机制（支持优雅停止与异常跳过）。

- **全新控制台 Web 管理面板 (Admin Dashboard)**:
  - 新增专用的 Jellyfin 控制台插件配置页面（`configPage.html` & `configPage.js`）。
  - **媒体统计仪表盘**：实时展示 `.strm 媒体总数`、`已有流信息数` 以及 `缺少流信息数`。
  - **任务控制中心**：支持一键选择“增量探测”或“全量探测”模式并启动/停止任务。
  - **实时进度监控**：可视化进度条与状态显示（空闲、运行中、停止中），精确显示当前正在探测的媒体名称与索引百分比。
  - **自动化选项配置**：支持在界面中一键开启/关闭“Strm 入库自动探测”功能。

- **新增 RESTful 管理 API (`FastStrmController`)**:
  - 提供需管理员权限 (`RequiresElevation`) 的 API 接口：
    - `GET /FastStrm/Summary`: 获取媒体库 `.strm` 统计概览。
    - `POST /FastStrm/Probe/Start?mode={Incremental|Full}`: 启动预探测任务。
    - `POST /FastStrm/Probe/Stop`: 停止当前预探测任务。
    - `GET /FastStrm/Probe/Status`: 查询当前探测进度及状态。

- **规范化打包与清单支持**:
  - 新增 `meta.json` 与 `build.yaml` 清单文件，支持发布至自定义 Jellyfin 插件源仓库。
  - 升级适配 **.NET 9.0** 与 **Jellyfin 10.11+**。

---

## [2.0.0] - 2026-08-20

### Added
- 引入 `FastStrmPlaybackInfoFilter` 尝试在播放请求阶段拦截并修改媒体源信息。
- 完善针对直链流媒体播放探测超时的基础处理。

### Changed
- 重构部分服务注册逻辑。

---

## [1.0.0] - 2026-08-10

### Added
- 初始版本发布。
- 提供基础的 `.strm` 播放探测拦截原型，尝试消除 Web 端起播等待延迟。
