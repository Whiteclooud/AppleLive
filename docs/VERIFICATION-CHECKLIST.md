# AppleLive 验收与硬件门禁清单

本文档严格区分 **已在本机通过自动化验证的项目** 与 **仍需真实 iPhone / Windows / macOS-Xcode 环境签署的硬件门禁项目**。完整阶段进度请参见 [ROADMAP-AND-PROGRESS.md](ROADMAP-AND-PROGRESS.md)。

## 1. 自动化验证范围（代码与集成测试）

- **2026-12-10 阶段 A 全量回归（Debug & Release 均为 0 警告 0 错误，42/42 全部通过）**：
  - `AppleLive.Core.Tests`（**24/24 通过**）：媒体嗅探、实况配对、时间优先级、去重、状态机、恢复清单、QuickTime `tkhd` 旋转/镜像矩阵、`MirrorUrlBuilder` 镜像前缀校验。
  - `AppleLive.Infrastructure.Tests`（**13/13 通过**）：SQLite 10 万项游标分页（首屏 `2 ms` / 次页 `0 ms`）、迁移回滚、只读扫描、崩溃组恢复、ZIP64 恢复包与回执核验、无 WPF 缩略图缓存，以及 `CoreEngineManager`（SHA-256 校验失败保留旧版、ZIP 原子替换、自定义路径持久化、内置 HEIC 解码检测）。
  - `AppleLive.Presentation.Tests`（**5/5 通过**）：时间轴分块与 Lightbox 封面/旋转复位、自动导入门禁、DI 全服务解析、主题偏好持久化与引擎扫描状态。

## 2. 真实样片与局部硬件实测记录（只读局部通过）

- **2026-12-06 · 真实 iPhone 14 Pro WPD 试备实测**：成功连接并从真机枚举、流式读取 40 个媒体候选（含实况照片与独立视频），SHA-256 校验一致，共保存 39 个原片文件至 `E:\lan_14pro\iPhone 原片\`。
- **2026-12-10 · 无 WPF 解码与本机引擎自动探测实测**：
  - `WicShellThumbnailService.DecodeFullImageAsync`（纯 Win32 Shell + SkiaSharp + Magick.NET）：成功解码 `IMG_4685.HEIC`（`1920×1440`）、`IMG_4617.HEIC`（`1440×1920`）、`IMG_4616.MOV`（`1440×1920`）、`IMG_4620.MOV`（`1080×1920`）。
  - `CoreEngineManager.ScanAllAsync()`：自动探测并复用本机 `D:\program\LivePhotoConvert\LivePhotoConvert-v4.1.0\current\tools\ffmpeg\ffmpeg.exe`（`ExternalReused`）、内置 `Magick.NET` HEIC 解码器（`Ready`）与 Windows WPD 驱动（`Ready`）。
  - Avalonia Release 可执行文件启动冒烟测试通过（进程正常驻留且可响应关闭）。

## 3. 仍需全量与真机环境最终签署的门禁项（未签署）

按照基线 `development-plan.md` 与 `decisions.md`，以下项目在完成全量与跨端实测前 **不宣称已完全签署**：

- [ ] **P0-A（真机 USB 全量与异常门禁）**：在局部 20 组试备通过基础上，进一步验证全量万级素材枚举、二次导入 100% 去重、iCloud 优化储存未下载样本提示、以及中途拔线续传，并评估 WPD 与 Apple AFC 的对比表现。
- [ ] **P0-B（真机样片 Avalonia + libmpv/FFmpeg 播放验收）**：在目标 Windows 11 机器上验证阶段 A 全新 Avalonia UI 下通过 `libmpv` 播放真实 iPhone HEVC 10-bit / HDR / 实况原声、自动旋转与缺失引擎时的友好引导。
- [ ] **P0-C（macOS Xcode 构建签名与 PhotoKit 往返）**：在 macOS + Xcode 环境编译签名 `src/AppleLive.Receiver.iOS` 并部署至真机；通过 Windows Apple Devices 文件共享传入 ZIP64 恢复包，确认 iPhone 系统「照片」中 Live Photo 呈现为单项且有原声，并将 `Receipts/<batchId>.receipt.json` 取回 Windows 完成核验。
