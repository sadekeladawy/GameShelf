using System.Diagnostics;
using System.Runtime.InteropServices;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

public sealed record ResolvedExecutableInfo(
    string ExecutablePath,
    string WorkingDirectory,
    string Title,
    string? Arguments);

public static class ShortcutResolver
{
    private static readonly HashSet<string> GenericExecutableMetaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bootstrap", "bootstrapper", "unreal engine", "unity", "game", "client",
        "shipping", "application", "launcher", "main", "start", "play", "win64"
    };

    /// <summary>
    /// Resolves an .exe or .lnk shortcut file into a clean executable path, working directory,
    /// optional shortcut arguments, and best-effort human game title (PE ProductName / FileDescription
    /// with fallback to parent folder name or executable stem).
    /// </summary>
    public static ResolvedExecutableInfo? ResolveFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        string resolvedPath = PathNormalizer.NormalizePath(filePath);
        string? resolvedWorkDir = null;
        string? resolvedArgs = null;
        string? shortcutDisplayName = null;

        if (resolvedPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            shortcutDisplayName = Path.GetFileNameWithoutExtension(resolvedPath);
            var (target, workDir, args) = ResolveLnkTarget(resolvedPath);
            if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
            {
                return null;
            }

            resolvedPath = PathNormalizer.NormalizePath(target);
            resolvedWorkDir = !string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir)
                ? PathNormalizer.NormalizePath(workDir)
                : null;
            resolvedArgs = string.IsNullOrWhiteSpace(args) ? null : args.Trim();
        }

        if (!resolvedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !resolvedPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) &&
            !resolvedPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var exeDir = Path.GetDirectoryName(resolvedPath) ?? string.Empty;
        var workingDir = resolvedWorkDir ?? exeDir;
        var title = InferTitleFromExecutable(resolvedPath, shortcutDisplayName);

        return new ResolvedExecutableInfo(resolvedPath, workingDir, title, resolvedArgs);
    }

    public static string InferTitleFromExecutable(string executablePath, string? shortcutName = null)
    {
        // 1. Try PE FileVersionInfo.ProductName and FileDescription first
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executablePath);
            if (IsUsefulTitle(info.ProductName))
            {
                return PathNormalizer.CleanDisplayTitle(info.ProductName);
            }

            if (IsUsefulTitle(info.FileDescription))
            {
                return PathNormalizer.CleanDisplayTitle(info.FileDescription);
            }
        }
        catch { }

        // 2. If added via a .lnk shortcut, its name is often the clean game name
        if (IsUsefulTitle(shortcutName))
        {
            return PathNormalizer.CleanDisplayTitle(shortcutName);
        }

        // 3. Fallback: parent folder name (walking up past Binaries/Win64/bin/x64)
        var dir = Path.GetDirectoryName(executablePath);
        for (int hop = 0; hop < 3 && !string.IsNullOrWhiteSpace(dir); hop++)
        {
            var leaf = Path.GetFileName(dir.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(leaf) && !IsGenericBinaryFolder(leaf))
            {
                return PathNormalizer.CleanDisplayTitle(leaf);
            }

            dir = Path.GetDirectoryName(dir);
        }

        // 4. Last fallback: executable file stem
        return PathNormalizer.CleanDisplayTitle(Path.GetFileNameWithoutExtension(executablePath));
    }

    private static (string? TargetPath, string? WorkingDirectory, string? Arguments) ResolveLnkTarget(string lnkPath)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return (null, null, null);

            shell = Activator.CreateInstance(shellType);
            if (shell is null) return (null, null, null);

            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                shell,
                [lnkPath]);

            if (shortcut is null) return (null, null, null);

            var scType = shortcut.GetType();
            var target = scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;
            var workDir = scType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;
            var args = scType.InvokeMember("Arguments", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;

            return (target, workDir, args);
        }
        catch
        {
            return (null, null, null);
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }

    private static bool IsUsefulTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length < 2) return false;
        if (GenericExecutableMetaNames.Contains(trimmed)) return false;
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static bool IsGenericBinaryFolder(string folderName) =>
        folderName.Equals("Binaries", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Win64", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Win32", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("x64", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("x86", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Release", StringComparison.OrdinalIgnoreCase) ||
        folderName.Equals("Content", StringComparison.OrdinalIgnoreCase);
}
