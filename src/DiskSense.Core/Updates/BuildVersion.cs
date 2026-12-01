using System.Reflection;

namespace DiskSense.Core.Updates;

public static class BuildVersion
{
    private static readonly Assembly CoreAssembly = typeof(BuildVersion).Assembly;
    private static readonly string[] VersionParts = (CoreAssembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? CoreAssembly.GetName().Version?.ToString(3) ?? "0.0.0").Split('+', 2);

    public static string ReleaseVersion { get; } = VersionParts[0];

    public static string? LocalBuildId { get; } = VersionParts is [_, var metadata]
        && metadata.StartsWith("local.", StringComparison.Ordinal) ? metadata["local.".Length..] : null;
}
