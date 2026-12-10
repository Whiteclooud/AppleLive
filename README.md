# AppleLive — 本地照片与 Apple Live Photo 备份管理工具

MIT Licensed. 本项目基于 [01a22b4f-8580-7aa3-a0ef-fcfabac214cd](01a22b4f-8580-7aa3-a0ef-fcfabac214cd/README.md) 的需求规格与架构设计基线实现，包含 Windows 10/11 (.NET 10 + WPF) 桌面相册端与 iOS (SwiftUI + PhotoKit) 恢复接收器源码。

## 核心特性

- **已有目录原位作为图库**：打开任意已有照片目录即可浏览时间轴与真实文件夹树，不格式化硬盘、不迁移或修改原有文件字节、不在开启时写入目录。
- **Apple Live Photo 完整识别**：按 `Apple Content Identifier` 与文件名/拍摄时间证据配对图片与配对 `MOV` 视频，时间轴仅展示一项，大图支持视频与原声播放，多候选冲突保守分离。
- **增量 USB 原片备份与事务恢复**：通过 `IPhoneMediaSource`（Windows Portable Devices COM 适配器）逐块流式读取并计算 SHA-256，同卷 `.local-photo-library/staging` + `transactions` 组级提交清单，断线/崩溃重启可恢复，Live Photo 成对提交，重复运行自动按字节与哈希去重。
- **原片恢复至 iPhone「照片」与本地导出**：生成无重编码 ZIP64 恢复包与 `manifest.json`，配合 `src/AppleLive.Receiver.iOS`（PhotoKit `.photo` + `.pairedVideo` 单素材写入）并返回可核验回执；支持普通本地文件夹导出。
- **离线与大库支持**：SQLite 索引与限额缩略图缓存存于 `%LocalAppData%\AppleLive`，支持 100,000+ 素材游标分页与 WPF 虚拟化滚动，外置盘离线可浏览缓存。

## 解决方案结构

- `src/AppleLive.Core` — 领域模型、嗅探、拍摄时间解析、Live Photo 配对、去重、状态机、清单校验与端口接口（纯 C# `net10.0`）
- `src/AppleLive.Infrastructure` — LocalAppData SQLite 索引与版本迁移备份回滚、只读扫描、WIC/Shell 缩略图缓存、事务型导入引擎、ZIP64 恢复打包与回执核验
- `src/AppleLive.Device.Windows` — WPD COM (`IPortableDeviceManager`/`IPortableDevice`/`IStream`) 适配器与用于测试/离线模拟的 `SimulatedPhoneMediaSource`
- `src/AppleLive.Presentation` — MVVM 视图模型（时间轴分页分块、文件夹树、大图与音视频控制、任务中心、设置）
- `src/AppleLive.App` — .NET 10 WPF 桌面应用（`MediaElement` 同步音画、虚拟化时间轴、键盘导航）
- `src/AppleLive.Receiver.iOS` — SwiftUI + PhotoKit + CryptoKit + ZIPFoundation iOS 接收器源码（需 macOS/Xcode 构建签名）
- `tests/` — Core 单元测试、Infrastructure 集成与 10 万项查询基准测试、Presentation ViewModel 与 DI 测试

## 构建与测试（Windows）

```powershell
dotnet restore AppleLive.sln
dotnet build AppleLive.sln --no-restore
dotnet test AppleLive.sln --no-build --verbosity normal
dotnet run --project src/AppleLive.App/AppleLive.App.csproj
```

更多设备实测门禁与验收记录请见 [docs/VERIFICATION-CHECKLIST.md](docs/VERIFICATION-CHECKLIST.md)。
