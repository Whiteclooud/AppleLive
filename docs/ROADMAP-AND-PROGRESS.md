# AppleLive 开发路线图与当前进度

> 基线需求与架构约束见 `01a22b4f-8580-7aa3-a0ef-fcfabac214cd/`（保持原始基线只读不变，用于随时回溯核对）。本文档为持续维护的项目活文档，用于追踪各阶段完成度、真机实测结果与后续待办。

## 1. 阶段总览

| 阶段 | 目标与范围 | 状态 | 核心交付与说明 |
| --- | --- | --- | --- |
| P0 · 基础架构与原型闭环 | 仓库治理、MIT 许可、P0-A/B/C/D 接口与核心领域建模 | 进行中（工程落地完成，全量 USB 与 macOS P4 待真机签署） | Core / Infrastructure / Device / Presentation / Receiver.iOS 骨架完成 |
| P1 · 文件夹图库浏览 | 本地 SQLite 索引、时间轴、文件夹树、大图浏览与详情 | 已完成 | 原位只读扫描、游标分页（10 万项实测首屏 2ms） |
| P2 · 本地预览与媒体解码 | 时间轴虚拟化、缩略图缓存、实况/视频同步播放 | 已完成（阶段 A 升级引擎） | 已修复 QuickTime `tkhd` 旋转及独立 `.MOV` 封面问题 |
| **阶段 A · Avalonia UI 重构 + 核心依赖引擎管理** | 原地迁移至 Avalonia 11、风格 C（iOS 毛玻璃质感）+ 跟随系统主题、`libmpv`/`FFmpeg` 一键锁定安装与镜像管理 | **已完成（代码、42 项单测与实测通过，待体验调优）** | 已移除全仓库 WPF 耦合，完成 5 大视图与 `libmpv` 无遮挡渲染器 |
| P3 / 阶段 B · USB 原片全量备份与提速 | WPD 增量备份、二次去重验证、断线续传、WPD/AFC 性能评估 | 部分完成（已完成真机「试备前 20 组」实测） | 待测二次去重、全量枚举耗时与 AFC 加速评估 |
| P4 / 阶段 C · 原片恢复到 iPhone「照片」 | ZIP64 恢复包 + macOS Xcode 构建签名 `AppleLive.Receiver.iOS` + 真机 PhotoKit 写入与回执核验 | 代码就绪（待 macOS 真机部署实测） | Windows 端导出与回执核验单测通过 |
| P5 / 阶段 D · 发布准备 | 便携自包含打包、日志可复制诊断、依赖许可核对、发布检查表 | 待开始 | 目标做到免配置 `.NET 10` 运行时开箱即用 |

## 2. 已完成里程碑与真实设备验证记录

- **2026-12-04 · 核心工程骨架与自动化测试基线**
  - 完成 `AppleLive.Core`、`AppleLive.Infrastructure`、`AppleLive.Device.Windows`、`AppleLive.Presentation`、`AppleLive.App` 与 `AppleLive.Receiver.iOS`（SwiftUI + PhotoKit）全部源码。
  - SQLite WAL + 游标分页、原子组提交日志、启动崩溃恢复与 ZIP64 恢复包核验落地。
- **2026-12-05 ~ 2026-12-06 · iPhone 14 Pro 真机 USB 实测与媒体解码修复**
  - 完成真机 WPD 枚举与流式 SHA-256 校验，通过「试备前 20 组」将 39 个真实文件（含 19 组实况、`IMG_4616.MOV`/`IMG_4620.MOV` 独立视频、`IMG_4705.JPG`）无损增量备份至 `E:\lan_14pro\iPhone 原片\`。
  - 定位并修复两项真实样片问题：QuickTime `tkhd` 旋转矩阵（`90°`/`180°`）在播放时失效的问题，以及独立 `.MOV` 视频预览无封面帧的问题（`36/36` 自动化测试通过）。
- **2026-12-10 · 完成阶段 A（Avalonia UI + 核心依赖引擎管理）**
  - 原地将 `AppleLive.App` 迁移至 **Avalonia 11.3.23**，实现「风格 C · 暗调专业影像毛玻璃 + iOS 照片质感」，默认跟随系统主题并支持一键切换与持久化；全解决方案彻底移除 `<UseWPF>true</UseWPF>`。
  - 实现 `CoreEngineManager`（版本锁定、SHA-256 校验、`.7z`/`.zip` 安全解压、试运行校验、原子目录替换、自定义路径与 GitHub 国内加速镜像连通性测试），实测自动探测并复用本机 `LivePhotoConvert` 的 `FFmpeg` 与内置 `Magick.NET` HEIC 解码器。
  - 实现无 HWND 遮挡的 `LibMpvVideoView` 软件渲染帧控件（`bgr0 -> WriteableBitmap`）以及 42 项 Debug/Release 全通过自动化测试，并在 `E:\lan_14pro` 真实 `.HEIC`/`.MOV` 文件上完成无 WPF 解码验证。
  - 新增时间轴悬停自动播放实况（防抖静音循环）、左上角 `HDR` 徽标检测（HEIC Gain Map / Ultra HDR / Dolby Vision / HLG / PQ）、大图常驻基础信息栏与完整 EXIF 抽屉；修复 `libmpv` 一键安装时的 HTTP `Range` 断点续传、多镜像快速切换与 `.7z` LZMA2 字典上限（256 MiB），并初始化 Git 版本管理。

## 3. 已知技术权衡与后续待办

- **WPD 枚举速度（阶段 B 待评估）**：Apple WPD 驱动不支持批量属性接口，真机实测逐项读取约 `46 ms/项`（万张图枚举约 7–8 分钟）。后续将在阶段 B 结合真机全量备份数据评估「边枚举边备份 / 增量断点」或引入 Apple AFC / `libimobiledevice` 适配器。
- **iOS 接收器真机闭环（阶段 C 门禁）**：需在 macOS + Xcode 环境对 `src/AppleLive.Receiver.iOS` 签名安装至真机后，签署 `P0-C` 真机往返验收。
- **外部引擎许可边界**：`libmpv` 与 `FFmpeg` 不随 MIT 源码仓库分发，而是由用户在「依赖引擎」页面按需下载至 `%LocalAppData%\AppleLive\tools` 并校验锁定 SHA-256，或复用本机已有路径（如 `LivePhotoConvert` 目录内的 `ffmpeg.exe`）。
