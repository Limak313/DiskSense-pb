using DiskSense.Core.Utils;

namespace DiskSense.Core.Scanning;

/// <summary>扫描输入允许用 C: 指定卷根。快照中保存的路径必须已经是绝对路径。</summary>
public static class ScanRoot
{
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var display = PathEx.ToDisplayPath(path);
        if (display.Length >= 2 && char.IsAsciiLetter(display[0]) && display[1] == ':')
        {
            if (display.Length == 2)
                display += '\\';
            else if (!Path.IsPathFullyQualified(display))
                throw new ArgumentException($"请使用卷根或绝对路径：{path}", nameof(path));
        }

        var full = Path.GetFullPath(display);
        var volume = Path.GetPathRoot(full)!;
        if (full.Length >= 2 && full[1] == ':')
            full = char.ToUpperInvariant(full[0]) + full[1..];
        return full.Length == volume.Length
            ? Path.EndsInDirectorySeparator(full) ? full : full + '\\'
            : Path.TrimEndingDirectorySeparator(full);
    }

    internal static string? StoredPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(PathEx.ToDisplayPath(path)))
            return null;
        try
        {
            return Normalize(path);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
