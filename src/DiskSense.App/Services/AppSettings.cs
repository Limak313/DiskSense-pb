using System.IO;
using System.Text.Json;
using DiskSense.Core.Models;

namespace DiskSense.App.Services;

/// <summary>
/// GUI 设置（%LOCALAPPDATA%\DiskSense\settings.json）。文件缺失或损坏时用默认值。
/// 写入失败不抛给界面，由设置页展示原因。
/// </summary>
public sealed class AppSettings
{
    /// <summary>扫描成功后自动保存快照（默认开，CLI 侧不受此影响）。</summary>
    public bool AutoSnapshot { get; set; } = true;

    /// <summary>扫描时优先尝试增量重扫（需合格基底；CLI 用 --incremental 显式控制）。</summary>
    public bool IncrementalRescan { get; set; } = true;

    /// <summary>全量扫描时收集逐文件流水（增量基底资格要求；大目录内存峰值见 v2 设计 D1）。</summary>
    public bool CollectFileRecords { get; set; } = true;

    /// <summary>启动后在后台检查 GitHub 最新 Release（只提示，不下载）。</summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    private double _mtimeToleranceSeconds = ScanTuning.DefaultMtimeToleranceSeconds;

    /// <summary>
    /// 增量重扫的目录 mtime 容差（秒）。默认 0.05（50ms），允许 0.01–2.0，越界自动夹取；
    /// 设置页按毫秒输入，写坏值不会让增量失效。
    /// </summary>
    public double MtimeToleranceSeconds
    {
        get => _mtimeToleranceSeconds;
        set => _mtimeToleranceSeconds = ScanTuning.ClampMtimeTolerance(value);
    }

    /// <summary>设置文件路径；测试可用 DISKSENSE_SETTINGS 指向临时文件（生产默认 LOCALAPPDATA）。</summary>
    public static string FilePath => Environment.GetEnvironmentVariable("DISKSENSE_SETTINGS") is { Length: > 0 } custom
        ? custom
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DiskSense", "settings.json");

    /// <summary>最近一次 Load 遇到损坏文件时的说明；正常或文件缺失为 null。</summary>
    public static string? LastLoadWarning { get; private set; }

    private static AppSettings? _current;
    public static AppSettings Current => _current ??= Load();

    public static AppSettings Load()
    {
        LastLoadWarning = null;
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            LastLoadWarning = $"设置文件格式无效，已回落默认值（保存一次即可修复）：{ex.GetType().Name}";
            // 设置文件损坏：按默认值跑，功能不受影响
        }
        return new AppSettings();
    }

    /// <summary>写设置文件；失败返回 false 并给出原因（设置页展示）。</summary>
    public bool TrySave(out string? error)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"设置写入失败：{ex.Message}";
            return false;
        }
    }

    public void Save() => TrySave(out _);
}
