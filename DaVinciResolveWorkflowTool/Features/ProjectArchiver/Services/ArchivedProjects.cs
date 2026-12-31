using System;
using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Text.Json;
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
                bool present = File.Exists(Path.Combine(entry.FullName, ArchiveResultFile.Name)) || Directory.Exists(Path.Combine(entry.FullName, ArchiveResultFile.Name));
                bool marker = File.Exists(Path.Combine(entry.FullName, ArchiveExecution.IncompleteMarker)) || Directory.Exists(Path.Combine(entry.FullName, ArchiveExecution.IncompleteMarker));
                if (!present && (entry.Name.StartsWith(".archive-", StringComparison.OrdinalIgnoreCase) || marker)) continue;
                StoredArchiveResult? report = null;
                bool incomplete = marker, dependencies = HasDependencyWarning(entry.FullName);
                string? resolveName = ReadResolveName(entry.FullName);
                string[] drps = [];
                if (present)
                {
                    try { report = ArchiveResultFile.Read(entry.FullName); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or System.Collections.Generic.KeyNotFoundException or NotSupportedException)
                    { incomplete = true; warnings++; }
                    try
                    {
                        var evidence = ArchiveResultFile.ValidateManifest(entry.FullName, token, report?.ManifestHash);
                        resolveName = string.Join(", ", evidence.Names); drps = evidence.Files; dependencies |= evidence.Dependencies;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or System.Collections.Generic.KeyNotFoundException or NotSupportedException or XmlException)
                    { incomplete = true; warnings++; }
                    incomplete |= report == null || !report.Completed || report.Progress.CompletedPercent != 100 || report.ManifestHash == null;
                }
                var details = report?.Details ?? [];
                if (drps.Length == 0)
                {
                    try { drps = ((DirectoryInfo)entry).EnumerateFiles().Where(f => f.Extension.Equals(".drp", StringComparison.OrdinalIgnoreCase) && (f.Attributes & FileAttributes.ReparsePoint) == 0).Select(f => f.FullName).ToArray(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings++; }
                }
                var name = entry.Name.StartsWith(".archive-", StringComparison.OrdinalIgnoreCase) && report != null ? report.Names : entry.Name;
                projects.Add(new ProjectArchiverDataModel(name, string.Join(", ", details.Select(d => d.Id)), [entry.FullName],
                    details.Sum(d => d.MediaCount), details.Sum(d => d.ExternalCount),
                    details.Length != 0 && details.All(d => d.Timelines.HasValue) ? details.Sum(d => d.Timelines) : null,
                    details.Length == 1 ? details[0].Modified : null)
                {
                    IsArchived = true, ArchivedResolveName = resolveName ?? report?.Names, HasUnverifiedDependencies = dependencies,
                    ArchiveReportPresent = present, ArchiveResultAvailable = report != null, ArchiveIncomplete = incomplete,
                    ProjectFileFolder = string.Join("\n", drps), Created = details.Length == 1 ? details[0].Created : null,
                    Resolutions = details.SelectMany(d => d.Resolutions).Distinct().ToArray(), Rates = details.SelectMany(d => d.Rates).Distinct().ToArray(),
                    MonitoringBits = details.Length != 0 && details.Select(d => d.MonitoringBits).Distinct().Count() == 1 ? details[0].MonitoringBits : null,
                    TimelinePaths = details.SelectMany(d => d.TimelinePaths).Distinct().ToArray(), MediaPoolPaths = details.SelectMany(d => d.MediaPoolPaths).Distinct().ToArray(),
                    TimelinePathsComplete = details.Length != 0 && details.All(d => d.TimelinePathsComplete), MediaPoolComplete = details.Length != 0 && details.All(d => d.MediaPoolComplete)
                });
            }
            return (projects.ToArray(), warnings);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return ([], 0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return ([], 1); }
    }

    private static bool HasDependencyWarning(string folder)
    {
        try
        {
            var path = Path.Combine(folder, ArchiveExecution.Manifest);
            if (!File.Exists(path)) return false;
            ProjectSnapshot.CheckPath(path);
            using var input = File.OpenRead(path);
            var buffer = new byte[8192];
            int read = input.Read(buffer);
            var json = new Utf8JsonReader(buffer.AsSpan(0, read), isFinalBlock: read == input.Length, state: default);
            while (json.Read())
            {
                if (json.TokenType != JsonTokenType.PropertyName || json.CurrentDepth != 1 || !json.ValueTextEquals("HasUnverifiedDependencies")) continue;
                return !json.Read() || json.TokenType != JsonTokenType.False;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { return true; }
        return false;
    }

    private static string? ReadResolveName(string folder)
    {
        try
        {
            var manifest = Path.Combine(folder, ArchiveExecution.Manifest);
            string? projectPath = null;
            if (File.Exists(manifest))
            {
                ProjectSnapshot.CheckPath(manifest);
                // ProjectFile is emitted before the potentially large checksum list.
                using var manifestInput = File.OpenRead(manifest);
                var buffer = new byte[8192];
                int read = manifestInput.Read(buffer);
                var json = new Utf8JsonReader(buffer.AsSpan(0, read), isFinalBlock: read == manifestInput.Length, state: default);
                while (json.Read())
                {
                    if (json.TokenType != JsonTokenType.PropertyName || json.CurrentDepth != 1 || !json.ValueTextEquals("ProjectFile")) continue;
                    if (!json.Read() || json.TokenType != JsonTokenType.String) break;
                    var name = json.GetString();
                    if (name != null && name == Path.GetFileName(name) && Path.GetExtension(name).Equals(".drp", StringComparison.OrdinalIgnoreCase))
                        projectPath = Path.Combine(folder, name);
                    break;
                }
            }
            if (projectPath == null)
            {
                var files = new DirectoryInfo(folder).EnumerateFiles()
                    .Where(f => f.Extension.Equals(".drp", StringComparison.OrdinalIgnoreCase)
                        && (f.Attributes & FileAttributes.ReparsePoint) == 0).Take(2).ToArray();
                if (files.Length != 1) return null;
                projectPath = files[0].FullName;
            }
            return ArchiveExecution.ReadDrpName(projectPath, verifyFull: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or JsonException or ArgumentException or NotSupportedException)
        { }
        return null;
    }
}
