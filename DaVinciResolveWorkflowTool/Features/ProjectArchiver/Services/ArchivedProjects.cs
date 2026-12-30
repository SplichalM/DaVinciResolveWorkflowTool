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
                if (entry is not DirectoryInfo || entry.Name.StartsWith(".archive-", StringComparison.OrdinalIgnoreCase) ||
                    File.Exists(Path.Combine(entry.FullName, ArchiveExecution.IncompleteMarker))) continue;
                projects.Add(new ProjectArchiverDataModel(entry.Name, string.Empty, [entry.FullName], 0, 0, null, null)
                { IsArchived = true, ArchivedResolveName = ReadResolveName(entry.FullName), HasUnverifiedDependencies = HasDependencyWarning(entry.FullName) });
            }
            return (projects.ToArray(), warnings);
        }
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
            ProjectSnapshot.CheckPath(projectPath);
            using var archive = ZipFile.OpenRead(projectPath);
            var project = archive.GetEntry("project.xml");
            if (project == null) return null;
            using var input = project.Open();
            using var xml = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 8 * 1024 * 1024
            });
            if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != "SM_Project") return null;
            while (xml.Read())
            {
                if (xml.Depth == 1 && xml.NodeType == XmlNodeType.Element && xml.LocalName == "ProjectName")
                {
                    var name = xml.ReadElementContentAsString().Trim();
                    return name.Length > 0 ? name : null;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or JsonException or ArgumentException or NotSupportedException)
        { }
        return null;
    }
}
