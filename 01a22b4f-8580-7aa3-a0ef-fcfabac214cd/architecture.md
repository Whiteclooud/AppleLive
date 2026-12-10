# 软件架构设计

## 1. 文档状态

需求基线：[需求规格](requirements.md) 1.0。产品约束不得因技术实现暂缺而悄悄降级。本文的技术选型分为「建议默认值」和「设备原型通过前不得锁定」，详见 [技术与产品决策](decisions.md)。

## 2. 系统上下文

| 外部参与者 | 与系统的边界 |
| --- | --- |
| Windows 用户 | 选择文件夹图库，浏览媒体，启动/查看备份与恢复任务 |
| iPhone / Apple USB 驱动 | 用户解锁并信任设备。桌面程序可读的媒体受设备、系统、驱动与 iCloud 原件本地化状态影响 |
| 选定的硬盘目录 | 原有文件可以由索引读取。新增备份在专用子目录下以普通媒体文件保存 |
| iOS 接收器与系统照片库 | 用户安装并授权 iOS 端接收器。接收器用 PhotoKit 写入单张照片、单个视频或成对实况 |
| Windows 用户数据目录 | 保存本机 SQLite 索引与大小受限的媒体预览缓存 |

桌面和设备均不需要建立服务器、公网端口或 NAS 操作系统。第一版默认仅本机使用，文件 USB 回传的能力在设备原型确认前保留抽象接口。

## 3. 系统结构

~~~mermaid
flowchart TD
    VIEW["WPF 相册、详情、大图、任务"] --> APP["桌面应用与任务协调"]
    APP --> DOMAIN["媒体领域模型、查询与验证"]
    APP --> LIBRARY["文件夹图库服务"]
    APP --> DEVICE["iPhone 读取接口"]
    APP --> IMPORT["导入与本地文件提交"]
    APP --> THUMB["元数据、缩略图和播放器"]
    APP --> BUNDLE["原片恢复包与结果轮询"]
    DOMAIN --> INDEX["本机 SQLite 索引"]
    LIBRARY --> ORIGINAL["用户指定工作目录"]
    IMPORT --> ORIGINAL
    THUMB --> ORIGINAL
    DEVICE --> IPHONE["Apple Mobile Device 驱动与相机胶卷"]
    BUNDLE --> SHARE["Apple 设备文件共享或验证后的传输方式"]
    SHARE --> RECEIVER["SwiftUI iOS 接收器"]
    RECEIVER --> PHOTOKIT["PhotoKit 写入系统「照片」"]
~~~

Windows 主进程包含界面、查询服务、扫描服务、导入/恢复队列、图片解码与视频播放器。核心逻辑使用接口与设备、播放器、文件系统和数据库实现解耦。iOS 接收器是单独签名与安装的客户端；不与 Windows 共享可执行代码。

UI 调用只返回有界分页结果或可取消任务，后台任务通过事件报告进度。图库索引和预览读取可并行，同一图库内最终文件移动及索引登记只使用一个写入协调者。

## 4. 建议解决方案结构

| 位置 | 职责 | 初步实现 |
| --- | --- | --- |
| src/PhotoAlbum.App | Windows 启动、窗口、生命周期、注册与设置 | .NET 10 + WPF |
| src/PhotoAlbum.Presentation | 时间轴、文件夹视图、大图、图库筛选与任务视图模型 | WPF、MVVM Toolkit |
| src/PhotoAlbum.Core | Media、Asset、配对、时间解释、校验结果、任务状态和业务接口 | 纯 C#，不依赖 WPF 与原生 USB DLL |
| src/PhotoAlbum.Infrastructure | SQLite、NTFS/外接存储、扫描、解码、播放器、恢复包 | C#，Windows 专用实现由子命名空间隔离 |
| src/PhotoAlbum.Device.Windows | 连接发现、权限/信任状态、WPD 或 AFC 读取实现 | 独立 adapter/plugin。接口方案由设备原型确认 |
| src/PhotoAlbum.Receiver.iOS | 恢复包验证、导入进度与 PhotoKit 写入 | SwiftUI + PhotoKit，需要 macOS/Xcode 环境编译签名 |
| tests/PhotoAlbum.Core.Tests | 模型、配对、Hash、任务状态及导入计划测试 | .NET 测试框架待框架基线一起锁定 |
| tests/PhotoAlbum.Infrastructure.Tests | SQLite、目录提交、索引恢复与缓存测试 | 临时测试目录和模拟设备 |
| tests/PhotoAlbum.Device.Tests | 真机/设备适配与短样片集成测试 | 需要连接解锁的目标 iPhone |
| tests/PhotoAlbum.Restore.Tests | 清单、文件 SHA、恢复状态与去重判定 | 单元测试 + 真机 PhotoKit 验收 |

项目名暂定。目录名前缀及测试工具名应在创建解决方案和 NuGet 包之前与仓库名统一。

## 5. 技术基线

| 子系统 | 建议默认值 | 采用前的验证 |
| --- | --- | --- |
| Windows UI | .NET 10 LTS、WPF、MVVM Toolkit | .NET 版本兼容性、WPF 高分辨率与无障碍键盘导航 |
| 配置 | 微软依赖注入容器；用户设置保存在 LocalAppData | 配置写入必须原子且向前迁移 |
| 索引 | SQLite 数据库 + Microsoft.Data.Sqlite | SQLite 与文件根目录分开。单写者；了解 WAL 对网络文件系统的限制 |
| 文件访问 | .NET 按流复制，应用暂存及提交；不整体载入视频 | 原子重命名范围、磁盘断开、外置卷写入性能和文件系统大小限制 |
| USB 原片枚举 | Windows adapter，先验证 WPD 读流；不足时验证 Apple AFC / libimobiledevice | 真机列举 iPhone 上的 HEIC、MOV、Live Photo 成对关系、保留原字节、设备断线恢复。评估许可证与随软件打包的依赖 |
| 图像解码 | 将 HEIC/JPEG 样片跑通，封装到 IImageDecoder | Windows 原生编解码器在目标机器的覆盖率与许可。FFmpeg/libheif 用作已验证失败格式的回退时测试原方向、广色域/HDR、许可和包体积 |
| 视频播放 | 播放器 facade 同时处理视频帧、系统声音、暂停和切换取消 | 在 WPF 样机对比本机 Media Foundation 与 libVLC/受控 FFmpeg：MOV/HEVC、有声、逐帧同步、H.264、HDR 映射、硬解、黑帧、全屏和打包依赖许可 |
| iOS 恢复 | SwiftUI + PhotoKit PHAssetCreationRequest，用 photo 和 pairedVideo 表示 Live Photo | 真机对恢复出的 HEIC+MOV 写入系统图库和用户授权；记录 iOS 最低版本 |
| USB 恢复包传输 | 首选验证 Apple Devices Windows 文件共享的 iOS 接收器文档目录；局域网握手方案暂不实现 | 读写双向、单文件容量、长时间传输稳定性、原始 ZIP64 完整性及回执取回 |
| CI | Windows runner 跑桌面/Core；接收器和 iOS 模拟器验证需 macOS runner | 检查代码签名、Apple CI entitlement、依赖安装和发布许可 |

播放器与 iPhone 原片读取是首要实现风险，不能仅依照此表宣称支持。驱动、解码器与可再分发运行时须写入依赖清单并审阅实际许可证。

## 6. 工作目录和硬盘

示例是普通现有文件夹。目录名只是约定，可设置为实际目录，不能假设用户允许重命名其已有内容。

~~~text
D:\家庭相册\
├─ 旧相册\                  ← 已有用户文件，原位扫描
├─ 旅行\                    ← 已有用户目录，原样保留
├─ iPhone 原片\             ← 应用新增，按导入年份及素材组织
│  └─ 2026\11\30-163720_素材ID\
│     ├─ IMG_6590.HEIC
│     └─ IMG_6590.MOV
└─ .local-photo-library\     ← 首次导入时创建的应用管理目录
   ├─ library.json            ← 图库 UUID 和格式版本标记
   ├─ staging\                ← 单文件导入、恢复包暂存
   └─ transactions\           ← 需要重启恢复的组提交清单

%LocalAppData%\LocalPhotoAlbum\libraries\<library-id>\
├─ catalog.sqlite             ← 重建出的相对路径索引、应用相册、任务记录
└─ cache\                     ← 有容量上限的封面、缩略图、预览
~~~

- 用户选中只读目录时仍可浏览。首次打开不得因注册图库而写入。若持久化图库标记必要，仅在用户授予读写并开始导入前确认写入。索引以根相对路径定位文件，不要求更改文件内拍摄标签。
- 第一次选择图库只在当前用户 LocalAppData 记录访问路径和索引。首次导入获用户确认后，再创建目标根内的 .local-photo-library 及原片子目录，不预先创建或重命名其他内容。
- 工作目录中的媒体不隐式归入程序所有。已有文件以只读索引方式加入图库。导入副本落在 iPhone 原片专属子目录。应用只管理自己的子目录及显式创建的图库标记、暂存。
- 暂存文件与目标媒体位于同一卷，确保跨文件夹重命名尽可能保持本地卷原子操作。提交前校验文件大小及 SHA-256。完整实况的两个原片作为一个逻辑组进入目录。逻辑组通过组级提交清单协调文件系统和 SQLite 之间无法共用事务的问题。
- 每个素材使用无覆盖的目标文件名。发生重名时检查已索引 hash 和磁盘目标，生成唯一名或继续排队。不得按名称覆盖或重命名用户原有媒体。
- 缓存优先存到 Windows 用户目录，可以在设置移动或清理。用户删缓存不会动源媒体。SQLite 不设在网络共享或图库根目录；数据库失效时仍可由实际文件重建基础图库。
- 若格式、单文件大小、卷权限或剩余空间不满足复制条件，导入 UI 明确说明故障素材、现有目录限制及解决路径。不会提示初始化整块硬盘。
- 同一外接图库重新映射盘符后，通过根标记 UUID 或用户重新选择匹配图库。根卷离线时显示缓存；原片直读、导入和恢复暂停。

## 7. 媒体模型和 SQLite

SQLite schema 使用版本迁移和事务写入。下列数据表为逻辑结构草案，具体列类型与索引在实现前按查询计划和已验证的目录提交协议补齐。

| 逻辑实体 | 关键字段/约束 |
| --- | --- |
| Library | UUID、根路径历史、根相对目录、索引版本、离线状态 |
| Asset | UUID、kind (Still/Video/LivePhoto/Unpaired)、capture-time UTC 与 offset/status、宽高、视频时长、索引更新时间 |
| AssetFile | UUID、asset UUID、resource role、相对路径、大小、更新时间、文件身份、媒体识别资料、内容哈希状态、是否由应用导入 |
| Device | 可用设备 identifier、首次信任/发现时间、媒体枚举 provider id。可变 device ID 不能独立证明文件相同 |
| SourceItem | device UUID、源项目/资源标识、关联 AssetFile、源文件名、大小、源日期与访问结果 |
| ImportJob / ImportItem | 任务批次、目标图库、逐项和逐资源状态、staging ID、校验结果、提交清单、失败类别 |
| RestoreJob / RestoreItem | 稳定批次 ID、素材 UUID、目标接收器、打包/已送达/已写入/待核对状态、设备端回执 |
| Album / AlbumAsset (可选扩展) | 经产品决策确认后，以用户图库相册名称、排序与素材引用支持用户相册。收藏用独立 junction table 或素材标记 |
| ScanCheckpoint | 目录扫描版本、枚举游标、已观察文件时间戳、重扫需求 |

Asset 和 AssetFile 分开，以正确表示一张实况有两个文件。恢复列表和显示只按 Asset 去重。Album 是产品决策确认后的可选扩展。原片文件身份、内容哈希、大小和时间是互补依据；单一身份或文件名不能证明文件内容未改变。Content Identifier 相同可以证明配对关系，但不能推断照片或 MOV 字节相同。

素材配对按证据强度处理。明确的苹果标识与元数据优先，文件名主干/目录/时间用于候选确认。标识冲突、多个 MOV 候选或信息不足时保持普通文件并把配对置信状态记入索引，不能把潜在不同素材静默合并。

拍摄时间按可追溯来源保存。优先可信的原始 EXIF / QuickTime DateTimeOriginal / creationdate，带时区信息时保存原时区，缺少则使用文件时间并标为估算。显示值根据 Windows 用户本地时区格式化，不静默修改原文件标签。

## 8. 主要流程

### 8.1 注册和浏览

1. 文件夹选择器由用户指定现有目录。
2. 检查权限、文件系统特性、卷在线状态和设备可用性，展示已有目录不需迁移。
3. 创建本机图库索引记录，索引写入 LocalAppData。
4. 使用有界分页和可见范围逐步枚举，现有文件全部原位读取。
5. 可见素材先呈现已缓存的封面，否则在后台生成缩略图。一次只显示用户请求范围内的数据。
6. 用户可以切换时间轴、文件夹和媒体筛选，双击项目进入大图。收藏/手动相册等可选能力由产品决策确认后扩展。

### 8.2 iPhone → 本地文件夹

1. **发现。** Windows adapter 发现 USB iPhone。用户解锁、信任电脑并选择目标图库。若驱动未安装、设备未信任或设备资源不可枚举，显示不同且可执行的错误提示。
2. **建立计划。** 枚举可读媒体与属性，快速比对来源键、大小与修改时间。未知或重置后的设备源用内容验证作为重复判断依据。
3. **复制一项。** 从设备流分段写入目标卷暂存文件，同时计算 SHA-256。写入后验证资源确已结束、大小及 provider 能验证的属性。源文件整个过程只读。
4. **关联成素材。** 如适用，依据 Apple 配对元数据及文件关系组合图片/MOV。缺失侧保留已有成员并标记配对待核对，不能冒充完整实况。
5. **提交。** 持久记录组清单后，把资源从同卷 staging 提交到无覆盖路径，更新 SQLite 中的分组及哈希。应用启动时先检查提交记录、暂存和最终文件，验证后恢复索引或重试。
6. **完成。** UI 对每个素材显示导入完成、重复跳过、等待另一项、失败重试等状态。手机拔线不撤销已经验证成功的已提交项。
7. **自动运行。** 用户单独开启自动增量设置后，在应用启动/设备接入时检查可信设备。使用同样的计划与任务流程，不做后台云同步，不修改手机媒体。

照片以流式、不可变副本保存。若需要在图库中整理排序，使用索引与相册引用，不能通过移动已有照片实现相册变化。

### 8.3 本地文件夹 → iPhone「照片」

1. PC 按所选 Asset 生成含批次 UUID、每项 UUID、文件角色、原文件名/扩展名、可用拍摄元数据及 SHA-256 的版本化 manifest。
2. 使用 ZIP64 打包原始 JPEG/HEIC、MOV、MP4。manifest 记录格式版本。仅支持的文件类别可被送入目标 iOS API。操作期间不改写源媒体。
3. Windows Apple Devices 文件共享将批次恢复包送到 iOS receiver 的文档目录。接收器返回完成报告的链路也必须原型验证。传输失败保留导出包，不丢弃任务及源媒体。
4. iOS receiver 验证清单、大小与 SHA-256，并请求用户授权访问 Photos。照片与普通视频使用 PhotoKit 原生资源类型写入。Live Photo 在同一个 asset creation change 中添加原片和配对视频资源。
5. Receiver 持久保存批次及 item id 的写入状态。仅在 PhotoKit change 返回成功后记为成功，并为每个写入项返回已确认状态。
6. PC 端轮询/导入结果清单，按 item ID 对应 RestoreItem。断线后再次交换结果前按 receiver 侧 idempotency key 读已有结果。没有回执只标为待核对。

解包时只允许写入清单引用的已验证资源类型。拒绝绝对路径、父目录跳转、符号链接和清单外项目，设置单项及批次的最大大小，不允许清单名称访问收件目录以外的路径。

若 Apple Devices 没有可靠的双向文件共享和回执路径，优先调整传包方式，不改变 PhotoKit 写入、原片字节和 Live Photo 作为单个 Photos 项目的验收目标。普通文件夹导出是独立备用动作，其完成不表示手机已导入。

## 9. 图库 UI 与大库浏览

可查看 [相册交互原型](album-preview.html)。该原型只用于沟通布局和浏览动线，示例图片及动效不是真实实况媒体或播放器实现。

- **窗口。** 左侧媒体导航、中央照片时间轴、窗口顶部显示当前工作目录和任务入口。新任务进度不会遮挡主图库。
- **时间轴。** 日期导航和网格化内容保持简单。照片与竖向视频依原始比例显示，网格缩略图适度裁切并保留画面焦点。实况只用一个格子，显示实况标记或视频时长。
- **文件夹。** 按现有子目录建树。目录与导入副本可由用户通过资源管理器打开。若后续实现手动相册，须将相册和物理文件夹明确区分。
- **大图。** 中间媒体为主要区域，边缘上一项/下一项，底部相邻缩略图条。详情抽屉显示文件与配对状态。Esc 返回原位置，左右方向键切换当前筛选结果。
- **声音。** 实况和视频在网格保持静止。用户主动在大图播放时听到原声。显示播放器静音状态和音量，防止音轨存在却无声播放。
- **媒体访问。** 预览从磁盘/缓存流式取数据。只为可见项和少量相邻项进行解码。切换项目、取消导航和窗口关闭时停止对应解码资源。
- **友好错误。** 未安装的 HEVC 扩展、无权限、原片缺失、外置盘离线和容器受损显示不同状态与建议。失败视频仍然显示静态缩略图。

## 10. 性能和可靠性策略

### 10.1 图库滚动

- 分页查询使用 stable cursor：CaptureSortTime 和 AssetId 组合，不使用大偏移 OFFSET 扫描。
- 网格使用虚拟化容器，释放屏外 UI 绑定，但持久保存素材选择和滚动 anchor。
- 解码并发、原生播放器和缩略图队列有明确上限。可见屏优先，其后是相邻页面和缓存。
- 缩略图缓存键包含源文件身份、大小、修改时间或内容摘要，加 decoder profile version。缓存必须设置有效容量上限。
- 测量首次索引、冷缓存/热缓存首屏、滚动时内存/CPU、HEVC 首帧延迟和后台任务期间 UI 响应时间。

### 10.2 IO 与断线

- 使用文件流和可复用固定大小块缓存，禁止全视频读入内存。
- 文件暂存与目标位于同一卷，尽可能使用原子同卷 rename。
- import staging、最终目录和 SQLite 分别持久记录提交阶段。恢复读取实际文件而不是相信旧临时状态。
- 手机、工作目录、应用退出引起的取消同等处理：停止未完成复制、关闭流、保留可复用检查点、不把部分项目显示为已完成。
- 开始新一批前预检剩余空间。单个分组空间不足停止提交新组，已完成组保持可用并提供失败项重试。

### 10.3 数据保护和隐私

- 普通原片浏览和备份全部离线完成。
- 不含联网服务依赖的运作路径。若以后增加检查更新或网络传输，单独记录产品、网络和权限决策。
- 不做负向同步。手机和 PC 端删除不反向传播。
- 阻止扫描遍历目录外的 junction/symlink，不覆盖任何已有目的文件。
- 数据库丢失只影响索引和额外图册信息；可重新扫描已选目录重建基础图库。

## 11. 许可证和依赖治理

- 新建独立 Git 仓库。项目如采用 MIT，保留 AppleLivePhotoConvert 的版权声明，并向代码复用相关文件保留 MIT License 及 NOTICES。只复用经核实可提取的功能实现，不继承其工程、应用名称或任务范围。
- PicHarbor 使用 GPL-3.0，只作为独立实现的行为参考。未经另行许可/分发决策，不复制其源代码或非同许可资源。
- FFmpeg 编码配置、libVLC、AFC、编解码插件和原生运行时按实际包的子许可证分别复核。不要仅凭上游仓库首页许可证假定所有预编译 DLL 同一许可。
- Release 工件带开源声明、使用的工具及重新分发依赖的 licenses。生成代码清单与构建环境锁文件。

## 12. 关键接口草案

实际类定义以实现过程中 Core 测试验证为准。接口用于固定跨系统边界，不作为先行堆砌的抽象。

~~~csharp
public interface IPhoneMediaSource
{
    Task<DeviceStatus> GetStatusAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<DeviceMediaCandidate> EnumerateAsync(
        CancellationToken cancellationToken);
    Task<Stream> OpenReadAsync(
        DeviceResourceId resource,
        CancellationToken cancellationToken);
}

public interface ILibraryStore
{
    Task<IReadOnlyList<AssetSummary>> QueryAsync(
        AssetQuery query,
        CancellationToken cancellationToken);
    Task<LibraryStatus> GetStatusAsync(CancellationToken cancellationToken);
}

public interface IImportCoordinator
{
    Task<ImportJobId> StartAsync(
        ImportRequest request,
        IProgress<ImportProgress> progress,
        CancellationToken cancellationToken);
}

public interface IMediaPreview
{
    Task<PreviewSession> OpenAsync(
        AssetId asset,
        PreviewTarget target,
        CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}
~~~

对流的释放责任、任务持久化、预览声音开关与 restore 接口结果等契约需先用目标平台原型验证。业务逻辑不依赖特定的 iPhone USB DTO 或图形控件类型。

## 13. 架构验收清单

- 用户选择的是单独的目录路径。桌面程序和安装器无磁盘初始化 API、无隐藏全盘服务。
- 工作目录的已有原片可直接读取、查看和复制；原始 SHA 验证证明未修改。
- HEIC+MOV 在 100,000 项大库下成为一个 Live Photo 条目。
- Windows 视频和 Live Photo 预览输出同步画面和声音，切换时停止前一播放器。
- 设备读取器识别真实可读取媒体范围与 iCloud 缺失范围。
- 同一组导入可在任意成员提交前后、进程重启及崩溃注入测试后正确恢复。
- iOS Photos 中实况是一个 asset、可由系统播放、原声可听，PC 端有匹配到 item 的真实写入回执。

## 14. 技术参考

- [PhotoKit 创建 Photos 素材](https://developer.apple.com/documentation/photos/phassetcreationrequest)
- [PhotoKit Live Photo 配对视频资源](https://developer.apple.com/documentation/photos/phassetresourcetype/pairedvideo)
- [Apple Devices for Windows 文件共享](https://support.apple.com/zh-cn/guide/devices-windows/mchl4bd77d3a/windows)
- [Apple 从 iPhone 或 iPad 传输照片](https://support.apple.com/zh-cn/120267)
- [Windows Portable Devices 读取媒体资源流](https://learn.microsoft.com/en-us/windows/win32/api/portabledeviceapi/nf-portabledeviceapi-iportabledeviceresources-getstream)
- [SQLite WAL 文件系统要求](https://www.sqlite.org/wal.html)
