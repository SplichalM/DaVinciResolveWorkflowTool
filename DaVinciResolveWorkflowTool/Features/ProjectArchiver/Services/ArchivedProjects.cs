using System;
using System.IO;
using System.Linq;
using System.Threading;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

public static class ArchivedProjects
{
    public static (ProjectArchiverDataModel[] Projects, int Warnings) Scan(string folder, CancellationToken token = default)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) return ([], 1);
        try
        {
            ProjectSnapshot.CheckPath(folder);
            int warnings = 0;
            var projects = new System.Collections.Generic.List<ProjectArchiverDataModel>();
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                if (token.IsCancellationRequested) return ([], 0);
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { warnings++; continue; }
                if (entry is not DirectoryInfo) continue;
                projects.Add(new ProjectArchiverDataModel(entry.Name, string.Empty, [entry.FullName], 0, 0, null, null)
                { IsArchived = true });
            }
            return (projects.ToArray(), warnings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return ([], 1); }
    }
}
