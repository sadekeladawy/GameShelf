namespace GameShelf.Core.Services.PlaytimeImport;

/// <summary>
/// Strictly read-only file copying helpers so GameShelf never locks or modifies
/// another application's VDF, SQLite, or LiteDB files.
/// </summary>
internal static class PlaytimeImportFileHelper
{
    private const int ErrorSharingViolation = unchecked((int)0x80070020);
    private const int ErrorLockViolation = unchecked((int)0x80070021);

    public static bool TryCopyToTempReadOnly(
        string sourcePath,
        string prefix,
        bool copySqliteSidecars,
        out string? tempCopyPath,
        out bool isSharingViolation,
        out Exception? error)
    {
        tempCopyPath = null;
        isSharingViolation = false;
        error = null;

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return false;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "GameShelf_Import");
        Directory.CreateDirectory(tempRoot);

        string ext = Path.GetExtension(sourcePath);
        string destPath = Path.Combine(tempRoot, $"{prefix}_{Guid.NewGuid():N}{ext}");

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    src.CopyTo(dst);
                }

                if (copySqliteSidecars)
                {
                    TryCopyOptionalSidecar(sourcePath + "-wal", destPath + "-wal");
                    TryCopyOptionalSidecar(sourcePath + "-shm", destPath + "-shm");
                }

                tempCopyPath = destPath;
                return true;
            }
            catch (IOException ioEx) when (ioEx.HResult == ErrorSharingViolation || ioEx.HResult == ErrorLockViolation)
            {
                isSharingViolation = true;
                error = ioEx;
                TryDeleteTempFile(destPath);
                if (attempt == 0)
                {
                    Thread.Sleep(150);
                }
            }
            catch (Exception ex)
            {
                error = ex;
                TryDeleteTempFile(destPath);
                return false;
            }
        }

        return false;
    }

    private static void TryCopyOptionalSidecar(string sourceSidecar, string destSidecar)
    {
        if (!File.Exists(sourceSidecar)) return;
        try
        {
            using var src = new FileStream(sourceSidecar, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(destSidecar, FileMode.Create, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
        }
        catch
        {
            TryDeleteSingle(destSidecar);
        }
    }

    public static void TryDeleteTempFile(string? tempPath)
    {
        if (string.IsNullOrWhiteSpace(tempPath)) return;
        TryDeleteSingle(tempPath);
        TryDeleteSingle(tempPath + "-wal");
        TryDeleteSingle(tempPath + "-shm");
        TryDeleteSingle(tempPath + "-log");
    }

    private static void TryDeleteSingle(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Temp cleanup is best-effort
        }
    }
}
