# AppleLive 验收与硬件门禁清单

本文档严格区分 **已在本机通过自动化验证的项目**、**已签署通过的真机样片验收** 与 **仍需真实 iPhone / Windows / macOS-Xcode 环境签署的硬件门禁项目**。完整阶段进度请参见 [ROADMAP-AND-PROGRESS.md](ROADMAP-AND-PROGRESS.md)。

## 1. 自动化验证范围（代码与集成测试）

- **2026-12-11 全量回归（Debug & Release 均为 0 警告 0 错误，61/61 全部通过）**：
  - `AppleLive.Core.Tests`（**40/40 通过**）：媒体嗅探、实况配对、时间优先级、去重、状态机、恢复清单、QuickTime `tkhd` 旋转/镜像矩阵、`MediaBadgeInspector` HDR 探测、`MirrorUrlBuilder` 主备镜像回退链路、`VideoRenderGeometry` 旋转视口几何计算。
  - `AppleLive.Infrastructure.Tests`（**15/15 通过**）：SQLite 10 万项游标分页（首屏 `2 ms` / 次页 `0 ms`）、迁移回滚、只读扫描、崩溃组恢复、ZIP64 恢复包与回执核验、无 WPF 缩略图缓存，以及 `CoreEngineManager`（SHA-256 校验失败保留旧版、HTTP `Range` 断流续传、主镜像快速回退、ZIP 原子替换、自定义路径持久化、内置 HEIC 解码检测）。
  - `AppleLive.Presentation.Tests`（**6/6 通过**）：时间轴分块与 Lightbox 封面/基础信息/HDR 徽标/旋转复位、自动导入门禁、DI 全服务解析、主题偏好持久化与引擎扫描状态。

## 2. 真实样片与局部硬件实测记录

- **2026-12-06 · 真实 iPhone 14 Pro WPD 试备实测**：成功连接并从真机枚举、流式读取 40 个媒体候选（含实况照片与独立视频），SHA-256 校验一致，共保存 39 个原片文件至 `E:\lan_14pro\iPhone 原片\`。
- **2026-12-10 · 无 WPF 解码与本机引擎自动探测实测**：
  - `WicShellThumbnailService.DecodeFullImageAsync`（纯 Win32 Shell + SkiaSharp + Magick.NET）：成功解码 `IMG_4685.HEIC`（`1920×1440`）、`IMG_4617.HEIC`（`1440×1920`）、`IMG_4616.MOV`（`1440×1920`）、`IMG_4620.MOV`（`1080×1920`）。
  - `CoreEngineManager.ScanAllAsync()`：自动探测并复用本机 `D:\program\LivePhotoConvert\LivePhotoConvert-v4.1.0\current\tools\ffmpeg\ffmpeg.exe`（`ExternalReused`）、内置 `Magick.NET` HEIC 解码器（`Ready`）与 Windows WPD 驱动（`Ready`）。
- **2026-12-10 ~ 2026-12-11 · 阶段 A & `P0-B` 真机样片与 `libmpv` 端到端实测**：
  - **`libmpv` 一键安装端到端实测**：13 秒完成 `30.7 MB` 锁定归档（`20261210-git-afd3864`）下载 → SHA-256 校验 → `.7z` 解压（LZMA2 256 MiB 字典）→ 原生 DLL 加载试运行（`API 2.7`）→ 状态切换为 `Ready`。
  - **实况与 HDR 播放实测**：实测 `IMG_4660.MOV` / `IMG_4652.MOV`（30 fps 实况，帧间隔中位数 `33.3 ms`，单帧后台渲染 `1.7–1.9 ms`）、`IMG_4671.MOV`（竖屏旋转对齐与 `bgra` 正常混合）及 `IMG_4620.MOV`（4K 60fps 10-bit PQ HDR + `zscale/hable` 色调映射，稳态 `59.8 fps` / 间隔 `16.6 ms`）；升级 `idle=yes` 暖实例复用后热切首帧渲染降至 `1.6 ms`。用户本机运行 Release 版本完成画质、旋转、HDR 色彩、信息展示与流畅度验收。

## 3. 硬件与跨端门禁签署状态

按照基线 `development-plan.md` 与 `decisions.md`，以下为当前各门禁签署状态：

- [ ] **P0-A（真机 USB 全量与异常门禁 · 阶段 B 待签署）**：在局部 20 组试备通过基础上，进一步验证全量万级素材枚举、二次导入 100% 去重、iCloud 优化储存未下载样本提示、中途暂停/拔线续传，并评估 WPD 流水线优化与 Apple AFC 的对比表现。
- [x] **P0-B（真机样片 Avalonia + libmpv/FFmpeg 播放验收 · 2026-12-11 已签署通过）**：已完成目标 Windows 11 机器 Avalonia UI 下 `libmpv` 一键锁定安装与真实 iPhone HEIC/JPEG/MOV、实况悬停/大图有声播放、QuickTime 自动旋转及 HDR 10-bit 色调映射验收。
- [ ] **P0-C（macOS Xcode 构建签名与 PhotoKit 往返 · 阶段 C 待签署）**：在 macOS + Xcode 环境编译签名 `src/AppleLive.Receiver.iOS` 并部署至真机；通过 Windows Apple Devices 文件共享传入 ZIP64 恢复包，确认 iPhone 系统「照片」中 Live Photo 呈现为单项且有原声，并将 `Receipts/<batchId>.receipt.json` 取回 Windows 完成核验。
