# AppleLive iOS Companion Receiver

`AppleLiveReceiver` is the companion iOS client responsible for validating ZIP64 restore bundles from Windows and writing original photos, videos, and paired **Apple Live Photos** into the iOS system **Photos** library via PhotoKit.

## Requirements (Hardware / Build Gate P0-C)

- macOS with Xcode 15+
- iOS 16.0+ physical iPhone (Simulator does not support USB Apple Devices File Sharing or full Live Photo playback verification)
- Apple Developer account for device signing

## Setup & Build in Xcode

1. Open `src/AppleLive.Receiver.iOS/Package.swift` or create an Xcode iOS App target including all files in `Sources/` and `Info.plist`.
2. Add SPM dependency `https://github.com/weichsel/ZIPFoundation` (`0.9.19+`, MIT License).
3. Ensure `Info.plist` retains:
   - `UIFileSharingEnabled = YES`
   - `LSSupportsOpeningDocumentsInPlace = YES`
   - `NSPhotoLibraryAddUsageDescription`
   - `NSPhotoLibraryUsageDescription`
4. Sign and deploy to the target iPhone.

## End-to-End Restore Workflow

1. In Windows **AppleLive**, select assets and click **打包恢复到 iPhone** to create `AppleLive_Restore_*.zip`.
2. Open **Apple Devices** on Windows, select your iPhone → **Files**, and copy the `.zip` into `AppleLive 接收器`.
3. Open **AppleLive 接收器** on iPhone, tap **导入到照片**, and grant Photos access when prompted.
4. Confirm Live Photos appear as single playable items with audio in iOS **Photos**.
5. Copy `Documents/Receipts/<batchId>.receipt.json` back to Windows via Apple Devices and click **导入手机回执 (.json)** in AppleLive to reconcile every item's verified status.
