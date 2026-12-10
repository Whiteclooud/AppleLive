using System.IO;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using Microsoft.Extensions.Logging;

namespace AppleLive.Infrastructure.Scanning;

public sealed class FileSystemLibraryScanner : ILibraryScanner
{
    private const int BatchSize = 250;

    private readonly ILibraryStore _store;
    private readonly IImageMetadataReader _metadataReader;
    private readonly IClock _clock;
    private readonly ILogger<FileSystemLibraryScanner> _logger;

    public FileSystemLibraryScanner(
        ILibraryStore store,
        IImageMetadataReader metadataReader,
        IClock clock,
        ILogger<FileSystemLibraryScanner> logger)
    {
        _store = store;
        _metadataReader = metadataReader;
        _clock = clock;
        _logger = logger;
    }

    public async Task ScanAsync(
        LibraryRecord library,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedRoot = Path.GetFullPath(library.RootPath);
        if (!Directory.Exists(normalizedRoot))
        {
            throw new DirectoryNotFoundException($"图库目录不存在或已离线：{normalizedRoot}");
        }

        var existingFiles = await _store.GetKnownFilesAsync(library.Id, cancellationToken).ConfigureAwait(false);
        var existingByRelPath = existingFiles.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);

        var seenRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingBatch = new List<(AssetRecord Asset, IReadOnlyList<AssetFileRecord> Files)>(BatchSize);

        var discoveredFiles = 0;
        var indexedAssets = 0;
        var skippedOrFailed = 0;

        foreach (var dirPath in EnumerateSafeDirectories(normalizedRoot, normalizedRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var folderRel = GetNormalizedRelativeFolder(normalizedRoot, dirPath);
            var folderCandidates = new List<PairingCandidateFile>();

            string[] filesInDir;
            try
            {
                filesInDir = Directory.GetFiles(dirPath);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.LogWarning(ex, "跳过无权限或不可读取目录: {Dir}", dirPath);
                continue;
            }

            foreach (var filePath in filesInDir)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var fileName = Path.GetFileName(filePath);
                if (!MediaTypeSniffer.IsCandidateExtension(fileName))
                {
                    continue;
                }

                if (IsReparsePointOutsideRoot(filePath, normalizedRoot, isDirectory: false))
                {
                    continue;
                }

                discoveredFiles++;
                var relPath = NormalizeRelativePath(Path.GetRelativePath(normalizedRoot, filePath));
                seenRelativePaths.Add(relPath);

                try
                {
                    var fileInfo = new FileInfo(filePath);
                    var header = ReadHeaderBytes(filePath, 64);
                    var sniffed = MediaTypeSniffer.Sniff(fileName, header);
                    if (!sniffed.IsSupportedMedia)
                    {
                        skippedOrFailed++;
                        continue;
                    }

                    var metadata = await _metadataReader.ReadMetadataAsync(filePath, sniffed, cancellationToken)
                        .ConfigureAwait(false);

                    folderCandidates.Add(new PairingCandidateFile(
                        Guid.NewGuid(),
                        folderRel,
                        fileName,
                        sniffed,
                        metadata,
                        fileInfo.Length,
                        new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero)));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    skippedOrFailed++;
                    _logger.LogWarning(ex, "扫描文件失败，已保留原文件并跳过: {Path}", relPath);
                }

                if (discoveredFiles % 20 == 0)
                {
                    progress?.Report(new ScanProgress(discoveredFiles, indexedAssets, skippedOrFailed, relPath, false));
                }
            }

            if (folderCandidates.Count == 0)
            {
                continue;
            }

            var grouped = LivePhotoPairingEngine.PairFolder(folderCandidates);
            var now = _clock.UtcNow;

            foreach (var group in grouped)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var primary = group.PrimaryFile;
                var primaryRel = CombineRelativePath(folderRel, primary.FileName);
                var resolvedTime = CaptureTimeResolver.Resolve(
                    primary.Metadata.CaptureTimeSource == CaptureTimeSource.ExifDateTimeOriginal ? primary.Metadata.CaptureTimeUtc : null,
                    primary.Metadata.CaptureTimeSource == CaptureTimeSource.QuickTimeCreationDate ? primary.Metadata.CaptureTimeUtc : null,
                    primary.ModifiedUtc,
                    primary.Metadata.CaptureOffsetMinutes);

                existingByRelPath.TryGetValue(primaryRel, out var existingPrimary);
                var assetId = existingPrimary?.AssetId ?? AssetId.New();

                var asset = new AssetRecord(
                    assetId,
                    library.Id,
                    group.Kind,
                    group.Confidence,
                    resolvedTime.CaptureSortTimeUtc,
                    resolvedTime.CaptureOffsetMinutes,
                    resolvedTime.Source,
                    primary.Metadata.Width,
                    primary.Metadata.Height,
                    group.PairedVideoFile?.Metadata.DurationSeconds ?? primary.Metadata.DurationSeconds,
                    folderRel,
                    primary.FileName,
                    now);

                var filesList = new List<AssetFileRecord>
                {
                    BuildAssetFileRecord(library.Id, assetId, existingPrimary, primary, primaryRel,
                        group.Kind == AssetKind.Video ? FileRole.Video : FileRole.Photo)
                };

                if (group.PairedVideoFile is { } paired)
                {
                    var pairedRel = CombineRelativePath(folderRel, paired.FileName);
                    existingByRelPath.TryGetValue(pairedRel, out var existingPaired);
                    filesList.Add(BuildAssetFileRecord(library.Id, assetId, existingPaired, paired, pairedRel, FileRole.PairedVideo));
                }

                pendingBatch.Add((asset, filesList));
                indexedAssets++;

                if (pendingBatch.Count >= BatchSize)
                {
                    await _store.UpsertScannedAssetsAsync(library.Id, pendingBatch, cancellationToken).ConfigureAwait(false);
                    pendingBatch.Clear();
                    progress?.Report(new ScanProgress(discoveredFiles, indexedAssets, skippedOrFailed, primaryRel, false));
                }
            }
        }

        if (pendingBatch.Count > 0)
        {
            await _store.UpsertScannedAssetsAsync(library.Id, pendingBatch, cancellationToken).ConfigureAwait(false);
            pendingBatch.Clear();
        }

        await _store.RemoveMissingPathsNotInSetAsync(library.Id, seenRelativePaths, cancellationToken).ConfigureAwait(false);
        await _store.MarkLibraryScannedAsync(library.Id, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        progress?.Report(new ScanProgress(discoveredFiles, indexedAssets, skippedOrFailed, null, true));
    }

    private static AssetFileRecord BuildAssetFileRecord(
        LibraryId libraryId,
        AssetId assetId,
        KnownLibraryFileEntry? existing,
        PairingCandidateFile candidate,
        string relativePath,
        FileRole role)
    {
        var isImported = relativePath.StartsWith(
            ImportTargetPathPlanner.ManagedOriginalsRootFolder + "/",
            StringComparison.OrdinalIgnoreCase);

        // Preserve previously computed SHA-256 only when size matches
        var sha = existing is not null && existing.SizeBytes == candidate.SizeBytes
            ? existing.ContentSha256
            : null;

        return new AssetFileRecord(
            existing?.FileId ?? AssetFileId.New(),
            assetId,
            libraryId,
            role,
            relativePath,
            candidate.FileName,
            candidate.SizeBytes,
            candidate.ModifiedUtc,
            $"{candidate.SizeBytes}:{candidate.ModifiedUtc.UtcTicks}",
            sha,
            candidate.Metadata.AppleContentIdentifier,
            candidate.Sniffed.FormatName,
            isImported,
            candidate.Metadata.DecodeIssue);
    }

    private static IEnumerable<string> EnumerateSafeDirectories(string currentDir, string rootDir)
    {
        yield return currentDir;

        var stack = new Stack<string>();
        stack.Push(currentDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(dir);
            }
            catch
            {
                continue;
            }

            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (string.Equals(name, ImportTargetPathPlanner.ManagedMetadataFolder, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsReparsePointOutsideRoot(sub, rootDir, isDirectory: true))
                {
                    continue;
                }

                yield return sub;
                stack.Push(sub);
            }
        }
    }

    private static bool IsReparsePointOutsideRoot(string path, string rootDir, bool isDirectory)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if (!attrs.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            FileSystemInfo? target = isDirectory
                ? new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)
                : new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true);

            if (target is null)
            {
                return true;
            }

            var resolved = Path.GetFullPath(target.FullName);
            var normalizedRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return !resolved.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private static byte[] ReadHeaderBytes(string filePath, int count)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var len = (int)Math.Min(count, fs.Length);
        var buf = new byte[len];
        var read = fs.Read(buf, 0, len);
        return read == len ? buf : buf[..read];
    }

    private static string GetNormalizedRelativeFolder(string rootDir, string currentDir)
    {
        var rel = Path.GetRelativePath(rootDir, currentDir);
        if (rel == "." || string.IsNullOrWhiteSpace(rel))
        {
            return string.Empty;
        }
        return NormalizeRelativePath(rel);
    }

    private static string CombineRelativePath(string folderRel, string fileName) =>
        string.IsNullOrEmpty(folderRel) ? fileName : $"{folderRel}/{fileName}";

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').Trim('/');
}
