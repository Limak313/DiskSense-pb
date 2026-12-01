using System.IO;

namespace DiskSense.Core.Rules;

/// <summary>
/// 目标路径通配符展开（逐段展开，支持中段通配如 Profiles\*\cache2）。
/// 仅展开目录；file 模式的单文件目标不使用通配符。
/// 注意：AttributesToSkip=0，隐藏/系统属性的目录同样参与匹配（与执行语义一致）。
/// </summary>
public static class TargetExpander
{
    public static IEnumerable<string> Expand(string path)
    {
        if (!path.Contains('*') && !path.Contains('?'))
        {
            yield return path;
            yield break;
        }

        var segments = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var current = new List<string>();
        int start;

        if (path.StartsWith(@"\\"))
        {
            // UNC：\\server\share 为根
            if (segments.Length < 2)
                yield break;
            current.Add(@"\\" + segments[0] + "\\" + segments[1]);
            start = 2;
        }
        else if (segments.Length > 0 && segments[0].EndsWith(':'))
        {
            current.Add(segments[0] + "\\");
            start = 1;
        }
        else
        {
            current.Add(Directory.GetCurrentDirectory());
            start = 0;
        }

        var opts = new EnumerationOptions
        {
            AttributesToSkip = 0,          // 通配匹配不跳过隐藏/系统目录
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };

        for (int i = start; i < segments.Length; i++)
        {
            var seg = segments[i];
            var next = new List<string>();
            foreach (var dir in current)
            {
                try
                {
                    if (seg.Contains('*') || seg.Contains('?'))
                        next.AddRange(Directory.GetDirectories(dir, seg, opts));
                    else
                        next.Add(Path.Combine(dir, seg));
                }
                catch
                {
                    // 无权限或已消失，忽略该分支
                }
            }
            current = next;
            if (current.Count == 0)
                yield break;
        }

        foreach (var dir in current)
            if (Directory.Exists(dir))
                yield return dir;
    }
}
