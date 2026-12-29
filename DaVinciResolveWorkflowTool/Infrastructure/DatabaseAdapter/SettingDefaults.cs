using System.Collections.Generic;

namespace DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;

internal static class SettingDefaults
{
    public const string ProjectFolder = "project_folder";
    public const string ResolveProjectFilesFolder = "resolve_project_files_folder";
    public const string ArchiveFolder = "archive_folder";

    public static IReadOnlyDictionary<string, string> All { get; } = new Dictionary<string, string>
    {
        [ProjectFolder] = string.Empty,
        [ResolveProjectFilesFolder] = string.Empty,
        [ArchiveFolder] = string.Empty
    };
}
