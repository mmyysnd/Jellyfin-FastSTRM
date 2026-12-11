# Jellyfin-FastSTRM

<p align="center">
  <strong>⚡ Instant Playback Plugin for Jellyfin STRM Streams | Eliminate remote ffprobe start-up delay</strong>
</p>

<p align="center">
  <a href="README.md">简体中文</a> | <strong>English</strong>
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

## 📖 Introduction

**FastSTRM** is a Jellyfin server plugin designed to eliminate playback startup delays for `.strm` files.

By wrapping Jellyfin's `IMediaSourceManager` with a clean DI decorator and providing a background **Pre-Probe Engine** plus **Serialized Auto-Probing**, FastSTRM skips redundant remote `ffprobe` probing when stream duration/info is already recorded in the database—delivering near-instant playback for remote/cloud-backed STRM streams.

### 🎯 Use Cases
- **AList / OpenList / WebDAV / CloudDrive2 / Rclone STRM**: Eliminates the 3–15 second `ffprobe` network wait on every playback start.
- **Avoid Probe Timeouts & Rate Limits**: Prevents playback failures caused by upstream cloud-drive rate limits or slow 302 redirects, with built-in per-item intervals and batch cooldowns for background probing.
- **Works Across All Clients**: Web, Android TV, Apple TV, mobile apps, and third-party Jellyfin clients benefit transparently without client modifications.

---

## ✨ Key Features

- ⚡ **Instant `.strm` Playback**: Intercepts `GetPlaybackMediaSources` and sets `allowMediaProbe = false` when valid stream info, `ShortcutPath`, and an unchanged local `.strm` target URL are confirmed.
- 🛡️ **Safe Three-Way Routing**:
  - **Non-`.strm` local media or `allowMediaProbe = false`**: 100% untouched passthrough;
  - **Already probed `.strm` (unchanged URL)**: Skips `ffprobe` for instant start;
  - **Unprobed `.strm` or changed `.strm` URL**: Falls back cleanly to native probing to refresh `ShortcutPath` and stream metadata.
- 🔍 **Direct Pre-Probe Engine**:
  - Invokes Jellyfin's built-in `ProbeProvider` directly to bypass remote metadata/image fetchers (TMDb/TVDb/OMDb), speeding up batch probes and avoiding scraper rate limits (with automatic fallback to `RefreshMetadata`);
  - Supports **Incremental** and **Full** modes with per-item 60s timeout protection so hung remote links never stall the queue.
- 🎬 **Playback-Aware Pause & Debounced Auto-Probe**:
  - Listens to `ILibraryManager.ItemAdded` with a 30s sliding debounce window before queuing items into a deduplicated single-worker channel;
  - Automatically pauses background probing while any client session is actively playing, resuming once playback stops;
  - Supports configurable **per-item interval (ms)**, **batch cooldown count**, and **batch pause duration (s)** shared across manual and automatic probing.
- 📊 **Dashboard Management UI & REST API**: Real-time `.strm` statistics, progress bar, start/stop controls, and admin REST endpoints.

---

## 🛠️ How It Works

```text
[ Playback Request ]
         │
         ▼
[ MediaSourceInterceptor (IMediaSourceManager Decorator) ]
         │
 ┌───────┴─────────────────────────────────────────┐
 │                                                 │
 ▼ .strm file (allowMediaProbe=true)               ▼ Non-.strm / non-probe call
Verify RunTimeTicks + MediaStreams + .strm URL     100% native passthrough
 │
 ├──▶ Valid streams & unchanged URL ──▶ allowMediaProbe = false ──▶ 🚀 Instant Start
 │
 └──▶ First play / missing streams / URL changed ──▶ allowMediaProbe = true ──▶ 📡 Native probe & save
```

---

## 📦 Installation

### Option 1: Install via Jellyfin Plugin Repository (Recommended)

1. Open Jellyfin **Dashboard -> Plugins -> Repositories**.
2. Click **+** to add a repository:
   - **Repository Name**: `FastSTRM`
   - **Repository URL**: `https://raw.githubusercontent.com/mmyysnd/Jellyfin-FastSTRM/main/manifest.json`
3. Go to the **Catalog** tab, find **FastSTRM**, and click **Install**.
4. **Restart Jellyfin** to activate the plugin.

### Option 2: Manual Installation from Releases

1. Download `FastSTRM.zip` (recommended, includes `FastSTRM.dll` and `meta.json`) from the [Releases page](https://github.com/mmyysnd/Jellyfin-FastSTRM/releases).
2. Extract into a `FastSTRM` folder inside your Jellyfin plugins directory (e.g. `/config/plugins/FastSTRM/` or `/var/lib/jellyfin/plugins/FastSTRM/`).
3. Restart Jellyfin.

> **Upgrading from v2.x**: Because the plugin GUID changed in `v3.0.0`, stop Jellyfin and remove any old `FastSTRM` plugin folder before installing `v3.x`.

### Option 3: Build from Source

Requires [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (built binaries target `net9.0` and run on both Jellyfin `10.11.x` and `.NET 10`-based `12.x`).

```bash
git clone https://github.com/mmyysnd/Jellyfin-FastSTRM.git
cd Jellyfin-FastSTRM
dotnet build -c Release
```

---

## 🖥️ Dashboard Usage

Open **Dashboard -> Plugins -> FastSTRM**:

1. **Summary Panel**: Displays total `.strm` videos, probed count, and unprobed count.
2. **Pre-Probe Controls**: Choose **Incremental** or **Full** mode and start/stop background probing with live progress.
3. **Auto-Probe & Rate Limiting**:
   - **Enable Auto-Probe (`EnableAutoProbe`)**: Automatically queues newly added `.strm` items sequentially after a 30s debounce window, pausing automatically whenever active playback is detected;
   - **Per-Item Interval (`ProbeIntervalMs`)**: Delay in milliseconds after each probe (`0` = disabled);
   - **Batch Cooldown (`ProbeBatchSize` / `ProbeBatchPauseSeconds`)**: Pause N seconds after every M probes to avoid upstream API throttling.

---

## 🔌 REST API Reference

Admin authorization (`RequiresElevation`) is required for all endpoints:

| Method | Path | Description |
| :--- | :--- | :--- |
| `GET` | `/FastStrm/Summary` | Get total / probed / unprobed `.strm` counts |
| `POST` | `/FastStrm/Probe/Start?mode=Incremental` | Start pre-probe task (`Incremental` or `Full`) |
| `POST` | `/FastStrm/Probe/Stop` | Stop the active pre-probe task |
| `GET` | `/FastStrm/Probe/Status` | Query task state, processed count, total, and current item |

---

## 📄 License

Licensed under the [MIT License](LICENSE).
