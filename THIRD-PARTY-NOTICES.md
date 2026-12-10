# Third-Party Notices and Dependency Inventory

AppleLive is licensed under the MIT License (see `LICENSE`).
The following dependencies and optional user-installed engines are referenced by the project:

## NuGet Packages (Windows Desktop / Core / Tests)

| Package | Version | License | Notes |
| --- | --- | --- | --- |
| `Avalonia` | `11.3.23` | MIT | Cross-platform .NET UI framework |
| `Avalonia.Desktop` | `11.3.23` | MIT | Windows / desktop host integration for Avalonia |
| `Avalonia.Themes.Fluent` | `11.3.23` | MIT | Fluent theme resources & Light/Dark system theme tracking |
| `Avalonia.Fonts.Inter` | `11.3.23` | MIT | Bundled Inter UI font family |
| `Avalonia.Controls.DataGrid` | `11.3.13` | MIT | DataGrid control for import/restore job tables |
| `SkiaSharp` | `2.88.9` | MIT | 2D rendering, JPEG encoding, and still image decoding (aligned with Avalonia.Skia) |
| `Magick.NET-Q8-AnyCPU` | `15.1.2` | Apache-2.0 | Offline HEIC/HEIF/TIFF still image decoding fallback via ImageMagick/libheif |
| `SharpCompress` | `0.50.12` | MIT | `.7z` archive extraction for user-requested engine downloads |
| `CommunityToolkit.Mvvm` | `8.4.2` | MIT | MVVM source generators and observable commands |
| `MetadataExtractor` | `2.9.3` | Apache-2.0 | Read-only EXIF / QuickTime / XMP metadata parsing |
| `Microsoft.Data.Sqlite` | `10.0.15` | MIT | Local SQLite catalog storage (wraps SQLitePCLRaw) |
| `Microsoft.Extensions.DependencyInjection` | `10.0.15` | MIT | Dependency injection container |
| `Microsoft.Extensions.Logging` | `10.0.15` | MIT | Structured local logging abstractions |
| `Microsoft.Extensions.Logging.Console` | `10.0.15` | MIT | Console diagnostic logger |
| `Microsoft.NET.Test.Sdk` | `18.12.0` | MIT | Test host (test projects only, not distributed) |
| `xunit` | `2.9.3` | Apache-2.0 | Unit and integration test framework (test projects only) |
| `xunit.runner.visualstudio` | `4.0.1` | Apache-2.0 | Test adapter (test projects only) |

## Windows OS / Optional User-Installed External Engines

External media engines (`libmpv` and `FFmpeg`) are **not** bundled or redistributed inside the AppleLive MIT repository. They are optionally downloaded on demand by the user via the in-app Core Dependency Engine Manager into `%LocalAppData%\AppleLive\tools` with pinned SHA-256 verification, or detected from a user-specified / existing local path.

| Component | Purpose | Distribution / License Notes |
| --- | --- | --- |
| Windows Portable Devices (WPD) COM API | Enumerate and stream media from connected iPhone | Built into Windows 10/11; accessed via COM interop |
| Windows Shell `IShellItemImageFactory` | Fast native thumbnail and cover extraction | Built into Windows 10/11 |
| `libmpv` (`libmpv-2.dll`, shinchiro winbuild) | HEVC 10-bit / HDR tone-mapped playback & auto QuickTime rotation in Lightbox | GPL/LGPL external binary downloaded on demand by user or user-specified path |
| `FFmpeg` / `ffprobe` (BtbN win64-gpl) | High-resolution video cover extraction & media probing fallback | GPL external binary downloaded on demand by user or auto-reused from local tools |

## iOS Companion Receiver (`src/AppleLive.Receiver.iOS`)

| Package / Framework | Version / Constraint | License | Notes |
| --- | --- | --- | --- |
| Apple `SwiftUI`, `PhotoKit`, `CryptoKit` | iOS 16.0+ SDK | Apple SDK | Built and signed via Xcode on macOS |
| `ZIPFoundation` | `0.9.19`+ | MIT | Pure Swift ZIP64 extraction in Swift Package Manager |
