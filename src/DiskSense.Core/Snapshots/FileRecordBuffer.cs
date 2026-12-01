using DiskSense.Core.Models;

namespace DiskSense.Core.Snapshots;

/// <summary>
/// 内存文件流水缓冲（CLI --ledger 与 GUI 自动保存共用）。
/// Emit 被多个工作线程并发调用，内部加锁；
/// 大目录的内存峰值 ≈ 文件数 × ~100B（v2 设计 D1 已接受，GUI 可用 CollectFileRecords 关闭）。
/// </summary>
public sealed class FileRecordBuffer : IFileRecordSink
{
    private readonly object _lock = new();
    private readonly List<FileRecord> _records;

    public FileRecordBuffer(List<FileRecord> records) => _records = records;

    public void Emit(in FileRecord record)
    {
        lock (_lock) _records.Add(record);
    }
}
