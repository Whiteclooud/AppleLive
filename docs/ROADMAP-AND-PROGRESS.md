# AppleLive 开发路线图与当前进度

> 基线需求与架构约束见 `01a22b4f-8580-7aa3-a0ef-fcfabac214cd/`（保持原始基线只读不变，用于随时回溯核对）。本文档为持续维护的项目活文档，用于追踪各阶段完成度、真机实测结果与后续待办。

## 1. 阶段总览

| 阶段 | 目标与范围 | 状态 | 核心交付与说明 |
| --- | --- | --- | --- |
| P0 · 基础架构与原型闭环 | 仓库治理、MIT 许可、P0-A/B/C/D 接口与核心领域建模 | 进行中（P0-B 已签署通过，待完成 P0-A 全量 USB 与 P0-C macOS 真机签署） | Core / Infrastructure / Device / Presentation / Receiver.iOS 骨架完成 |
| P1 · 文件夹图库浏览 | 本地 SQLite 索引、时间轴、文件夹树、大图浏览与详情 | 已完成 | 原位只读扫描、游标分页（10 万项实测首屏 2ms） |
| P2 · 本地预览与媒体解码 | 时间轴虚拟化、缩略图缓存、实况/视频同步播放 | 已完成（阶段 A 升级引擎） | 已修复 QuickTime `tkhd` 旋转、独立 `.MOV` 封面与 HDR 色调映射 |
| **阶段 A · Avalonia UI 重构 + 核心依赖引擎管理** | 原地迁移至 Avalonia 11、风格 C（iOS 毛玻璃质感）+ 跟随系统主题、`libmpv`/`FFmpeg` 一键锁定安装与镜像管理 | **已完成并验收通过（61/61 单测 + P0-B 真机实测通过）** | 已完成 5 大视图、`libmpv` 一键安装、悬停实况、HDR 标识、基础信息栏、后台三缓冲 + `idle=yes` 暖实例秒切与 GitHub 同步 |
| **P3 / 阶段 B · USB 原片全量备份与提速** | WPD 增量备份、二次去重验证、断线续传、WPD/AFC 性能评估 | **进行中（下一步重点，已完成真机「试备前 20 组」实测）** | 待测二次去重、全量枚举耗时、「边枚举边备份」优化与 AFC 加速评估 |
| P4 / 阶段 C · 原片恢复到 iPhone「照片」 | ZIP64 恢复包 + macOS Xcode 构建签名 `AppleLive.Receiver.iOS` + 真机 PhotoKit 写入与回执核验 | 代码就绪（待 macOS 真机部署实测） | Windows 端导出与回执核验单测通过 |
| P5 / 阶段 D · 发布准备 | 便携自包含打包、日志可复制诊断、依赖许可核对、发布检查表 | 待开始 | 目标做到免配置 `.NET 10` 运行时开箱即用 |

## 2. 已完成里程碑与真实设备验证记录

- **2026-12-04 · 核心工程骨架与自动化测试基线**
  - 完成 `AppleLive.Core`、`AppleLive.Infrastructure`、`AppleLive.Device.Windows`、`AppleLive.Presentation`、`AppleLive.App` 与 `AppleLive.Receiver.iOS`（SwiftUI + PhotoKit）全部源码。
  - SQLite WAL + 游标分页、原子组提交日志、启动崩溃恢复与 ZIP64 恢复包核验落地。
- **2026-12-05 ~ 2026-12-06 · iPhone 14 Pro 真机 USB 实测与媒体解码修复**
  - 完成真机 WPD 枚举与流式 SHA-256 校验，通过「试备前 20 组」将 39 个真实文件（含 19 组实况、`IMG_4616.MOV`/`IMG_4620.MOV` 独立视频、`IMG_4705.JPG`）无损增量备份至 `E:\lan_14pro\iPhone 原片\`。
  - 定位并修复两项真实样片问题：QuickTime `tkhd` 旋转矩阵（`90°`/`180°`）在播放时失效的问题，以及独立 `.MOV` 视频预览无封面帧的问题（`36/36` 自动化测试通过）。
- **2026-12-10 · 完成阶段 A（Avalonia UI 重构 + 核心依赖引擎管理）**
  - 原地将 `AppleLive.App` 迁移至 **Avalonia 11.3.23**，实现「风格 C · 暗调专业影像毛玻璃 + iOS 照片质感」，默认跟随系统主题并支持一键切换与持久化；全解决方案彻底移除 `<UseWPF>true</UseWPF>`。
  - 实现 `CoreEngineManager`（版本锁定、SHA-256 校验、`.7z`/`.zip` 安全解压、试运行校验、原子目录替换、自定义路径与 GitHub 国内加速镜像连通性测试），实测自动探测并复用本机 `LivePhotoConvert` 的 `FFmpeg` 与内置 `Magick.NET` HEIC 解码器。
  - 实现无 HWND 遮挡的 `LibMpvVideoView` 软件渲染帧控件，并在 `E:\lan_14pro` 真实 `.HEIC`/`.MOV` 文件上完成无 WPF 解码验证。
- **2026-12-10 ~ 2026-12-11 · 阶段 A 真机验收通过与播放器深度优化**
  - **体验增强**：新增时间轴鼠标悬停自动播放实况（防抖静音循环）、左上角 `HDR` 徽标检测（HEIC Gain Map / Ultra HDR / Dolby Vision / HLG / PQ）、大图常驻基础信息栏与完整 EXIF 抽屉。
  - **一键安装稳定性修复**：优化 `CoreEngineManager` 默认加速镜像为 `gh-proxy.com`，实现 HTTP `Range` 断点续传、首包未响应自动快速切换备用节点，并将可信归档解压的 `SharpCompress` LZMA2/LZMA 字典上限提升至 256 MiB；实测 13 秒完成 `libmpv` 30.7 MB 下载、SHA-256 校验、`.7z` 解压与 `API 2.7` 试运行。
  - **播放画质与帧率优化**：修复 `"bgra"` Alpha 通道导致的叠加过曝、通过 `VideoRenderGeometry` 修复 QuickTime 旋转对齐与舞台遮挡、为 HDR 10-bit 视频自动挂载 `zscale + hable` 色调映射；将 `libmpv` 渲染全面迁至后台线程 + `MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME = 0` + 三缓冲无锁交换，并升级为 `idle=yes` 常驻暖实例复用（30 fps 实况帧间隔中位数 `33.3 ms`、4K 60 fps HDR 稳态 `59.8 fps` / `16.6 ms`、热切首帧 `1.6 ms`），用户本机实机验收通过（**`P0-B` 已签署**）。
  - **工程与版本基线**：Debug & Release 双配置构建 **0 警告 0 错误**、**`61/61` 单元测试全部通过**，已初始化本地 Git 仓库并同步至 `https://github.com/Whiteclooud/AppleLive.git`。

## 3. 下一步开发计划（阶段 B → 阶段 C → 阶段 D）

### 阶段 B · USB 原片全量备份闭环与提速（当前推荐下一步 · 对应门禁 `P0-A`）
1. **二次去重与断点续传真机实测**：再次连接 iPhone 14 Pro 验证已有备份组 100% 自动跳过，测试中途手动暂停/取消与 USB 拔线后的启动崩溃恢复及续传完整性。
2. **iCloud 优化储存与特殊资产边界处理**：验证手机端仅保留云端占位（未下载原片）场景，确保界面明确提示不可读取原因且绝不写入错误完成状态。
3. **全量万级素材枚举性能与传输链路评估**：实测当前 WPD 逐项枚举在更大规模相册下的真实耗时，优化为「边枚举边分批入队导出 / 增量游标」以缩短等待感知，并评估是否引入 Apple AFC / `libimobiledevice` 高速读取适配器作为 WPD 之外的可选加速后端。

### 阶段 C · 原片恢复到 iPhone「照片」真机闭环（对应门禁 `P0-C`）
1. **iOS 接收器真机构建与部署**：在 macOS + Xcode 环境编译签名 `src/AppleLive.Receiver.iOS` 并安装至 iPhone 14 Pro。
2. **往返恢复与回执核验实测**：从 Windows 选定实况照片 / 独立视频 / 普通照片生成 ZIP64 恢复包，经 Apple Devices 文件共享导入接收器；核验 iPhone「照片」中实况呈现出单条可动有声 Live Photo，取回 `<batchId>.receipt.json` 在 Windows 任务页完成状态核对。

### 阶段 D · 发布准备与大库压测（对应阶段 `P5`）
1. **免运行时自包含打包**：验证 `dotnet publish` 便携包（不依赖目标机器预装 `.NET 10` 运行时），核对 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) 与用户侧下载/许可指引。
2. **10 万项冷盘基线与故障可复制诊断**：记录基准机 10 万项样本冷热加载、内存峰值与缩略图命中数据，完善「复制脱敏诊断摘要」与设置页完整操作说明。

## 4. 已知技术权衡与边界约束

- **WPD 枚举速度**：Apple WPD 驱动不支持批量属性接口，真机实测逐项读取约 `46 ms/项`（万张图枚举约 7–8 分钟），将在阶段 B 重点优化枚举-备份流水线与评估 AFC 适配器。
- **外部引擎许可边界**：`libmpv` 与 `FFmpeg` 不随 MIT 源码仓库分发，仅由用户在「依赖引擎」页面按需下载至 `%LocalAppData%\AppleLive\tools` 并严格校验锁定 SHA-256，或复用本机已有路径（如 `LivePhotoConvert` 目录内的 `ffmpeg.exe`）。
