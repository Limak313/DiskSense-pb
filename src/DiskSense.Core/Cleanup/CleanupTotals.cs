using DiskSense.Core.Rules;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Cleanup;

/// <summary>按实际执行的动作汇总成功处理的逻辑字节数。</summary>
public sealed class CleanupTotals
{
    public long RecycledBytes { get; private set; }
    public long PermanentlyDeletedBytes { get; private set; }
    public bool RecycleBinEmptied { get; private set; }

    public void Add(RuleAction action, CleanupReport report)
    {
        switch (action)
        {
            case RuleAction.Recycle:
                RecycledBytes += report.BytesDeleted;
                break;
            case RuleAction.Permanent:
                PermanentlyDeletedBytes += report.BytesDeleted;
                break;
            case RuleAction.EmptyRecycleBin:
                RecycleBinEmptied |= report.OkCount > 0;
                break;
        }
    }

    public string Describe()
        => $"已移入回收站 {SizeFormat.Human(RecycledBytes)}，已永久删除文件 {SizeFormat.Human(PermanentlyDeletedBytes)}" +
           (RecycleBinEmptied ? "，已清空回收站" : "");
}
