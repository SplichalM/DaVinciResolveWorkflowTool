using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal sealed record ArchivedProjectDetails(string Id, string Name, DateTime? Created, DateTimeOffset? Modified,
    long? Timelines, int MediaCount, int ExternalCount, string[] Resolutions, string[] Rates, int? MonitoringBits,
    string[] TimelinePaths, string[] MediaPoolPaths, bool TimelinePathsComplete, bool MediaPoolComplete)
{
    internal static ArchivedProjectDetails From(ProjectArchiverDataModel p) => new(p.Id, p.Name, p.Created, p.Modified,
        p.Timelines, p.MediaCount, p.ExternalCount, p.Resolutions, p.Rates, p.MonitoringBits,
        p.TimelinePaths, p.MediaPoolPaths, p.TimelinePathsComplete, p.MediaPoolComplete);
}
internal sealed record StoredArchiveResult(ArchiveRunProgress Progress, bool Completed, string? Outcome,
    string Source, string Names, ArchivedProjectDetails[] Details, byte[]? Bytes, string RunId, string? ManifestHash,
    int SchemaVersion, JsonElement? EmbeddedManifest);

internal static class ArchiveResultFile
{
    internal const string Name = "WorkflowTool_ArchiveResult.json";
    internal const string Tool = "DaVinciResolveWorkflowTool";
    internal static StoredArchiveResult Read(string folder, bool includeBytes = false)
    {
        ArchiveFileTransfer.Check(folder);
        var path = Path.Combine(folder, Name);
        ArchiveFileTransfer.Check(path);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 256L * 1024 * 1024) throw new IOException("Archive result exceeds the readable size limit.");
        byte[]? bytes = null;
        if (includeBytes) { bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes); stream.Position = 0; }
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var schema = root.GetProperty("schemaVersion").GetInt32();
        if (root.GetProperty("archiveTool").GetString() != Tool || schema is not (1 or 2))
            throw new IOException("Unrecognized archive result format.");
        JsonElement? embedded = schema == 2 && root.TryGetProperty("archiveManifest", out var manifest) && manifest.ValueKind == JsonValueKind.Object
            ? manifest.Clone() : null;
        var steps = root.GetProperty("steps").Deserialize<ArchiveStepProgress[]>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (steps == null || steps.Length == 0 || steps.Any(s => s == null) || steps.Select(s => s.Key).Distinct().Count() != steps.Length ||
            steps.Any(s => string.IsNullOrEmpty(s.Key) || s.Current < 0 || s.Target < 0 || s.Current > s.Target ||
                s.State is not ("Complete" or "Skipped" or "Warning" or "Failed" or "Unverified" or "Incomplete" or "Pending" or "Running")))
            throw new IOException("Archive result contains invalid steps.");
        var progress = new ArchiveRunProgress(steps);
        if (progress.CompletedPercent != root.GetProperty("completedPercent").GetInt32() ||
            100 - progress.CompletedPercent != root.GetProperty("incompletePercent").GetInt32()) throw new IOException("Archive result counters do not match.");
        var runs = root.GetProperty("run");
        if (runs.ValueKind != JsonValueKind.Array || runs.GetArrayLength() != 1) throw new IOException("Archive result has no unique run.");
        var run = runs[0];
        var request = run.GetProperty("request");
        string source = "Unknown", names = Path.GetFileName(folder);
        if (request.ValueKind == JsonValueKind.Object && request.TryGetProperty("Projects", out var projects) && projects.ValueKind == JsonValueKind.Array)
        {
            names = string.Join(", ", projects.EnumerateArray().Select(p => p.GetProperty("Name").GetString()));
            source = string.Join(", ", projects.EnumerateArray().SelectMany(p => p.GetProperty("Roots").EnumerateArray().Select(r => r.GetString())).Distinct());
        }
        var details = root.TryGetProperty("catalogProjects", out var data) ? data.Deserialize<ArchivedProjectDetails[]>() ?? [] : [];
        if (details.Any(d => d == null || d.Resolutions == null || d.Rates == null || d.TimelinePaths == null || d.MediaPoolPaths == null || d.MediaCount < 0 || d.ExternalCount < 0))
            throw new IOException("Invalid archive project metadata.");
        string? manifestHash = null;
        foreach (var receipt in root.GetProperty("checksumVerifications").EnumerateArray())
        {
            if (receipt.GetProperty("stage").GetString() != "Publish" || !receipt.GetProperty("verified").GetBoolean()) continue;
            var receiptPath = receipt.GetProperty("path").GetString()?.Replace('\\', '/');
            if (receiptPath == null || !receiptPath.EndsWith("/" + ArchiveExecution.Manifest, StringComparison.OrdinalIgnoreCase)) continue;
            var actual = receipt.GetProperty("actualSha256").GetString();
            if (actual != null && actual.Length == 64 && actual.All(Uri.IsHexDigit) && actual == receipt.GetProperty("expectedSha256").GetString()) manifestHash = actual;
        }
        return new(progress, root.GetProperty("archiveCompleted").GetBoolean(), root.GetProperty("outcome").GetString(), source, names, details, bytes,
            run.GetProperty("id").GetString() ?? throw new IOException("Archive result run identity is missing."), manifestHash, schema, embedded);
    }

    private static string Inside(string folder, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathFullyQualified(relative)) throw new IOException("Invalid archive manifest path.");
        var full = Path.GetFullPath(Path.Combine(folder, relative));
        if (!ArchiveFileTransfer.Inside(folder, full) || ArchiveFileTransfer.Paths.Equals(folder, full)) throw new IOException("Archive manifest path escapes the package.");
        ArchiveFileTransfer.Check(full);
        return full;
    }

    // Catalog refresh checks manifest structure, lengths, all referenced paths and actual DRP hashes.
    // Media contents are not repeatedly read in full during catalog refresh.
    internal static (string[] Names, string[] Files, bool Dependencies) ValidateManifest(string folder, CancellationToken token, StoredArchiveResult? report)
    {
        if (report?.SchemaVersion == 2)
        {
            var embedded = report.EmbeddedManifest ?? throw new IOException("Embedded archive manifest is unavailable.");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(embedded.GetRawText())));
            if (report.ManifestHash == null || hash != report.ManifestHash)
                throw new IOException("Embedded archive manifest differs from the verified checksum.");
            return ValidateManifestContents(folder, token, embedded);
        }
        // Older packages still use the separate manifest; never rewrite them on read.
        var manifest = Path.Combine(folder, ArchiveExecution.Manifest);
        ArchiveFileTransfer.Check(manifest);
        if (report?.ManifestHash is string expectedManifestHash && ArchiveFileTransfer.Hash(manifest, token) != expectedManifestHash)
            throw new IOException("Archive manifest differs from the original verified report.");
        using var stream = File.OpenRead(manifest);
        using var doc = JsonDocument.Parse(stream);
        return ValidateManifestContents(folder, token, doc.RootElement);
    }

    private static (string[] Names, string[] Files, bool Dependencies) ValidateManifestContents(string folder, CancellationToken token, JsonElement root)
    {
        if (root.GetProperty("Version").GetInt32() is not (1 or 2)) throw new IOException("Unsupported archive manifest.");
        var files = new Dictionary<string, string>(ArchiveFileTransfer.Paths);
        foreach (var e in root.GetProperty("Files").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var path = Inside(folder, e.GetProperty("Path").GetString() ?? "");
            var hash = e.GetProperty("SHA256").GetString() ?? "";
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit) || !files.TryAdd(path, hash) || !File.Exists(path) ||
                new FileInfo(path).Length != e.GetProperty("Length").GetInt64()) throw new IOException("Missing or changed archived file: " + path);
        }
        foreach (var e in root.GetProperty("Directories").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(Inside(folder, e.GetString() ?? ""))) throw new IOException("Missing archive directory.");
        }
        var projects = root.TryGetProperty("Projects", out var list) ? list.EnumerateArray().ToArray() : [root];
        if (projects.Length == 0) throw new IOException("No exported project in archive manifest.");
        var names = new List<string>(); var drps = new List<string>();
        foreach (var project in projects)
        {
            token.ThrowIfCancellationRequested();
            var path = Inside(folder, project.GetProperty("ProjectFile").GetString() ?? "");
            if (!Path.GetExtension(path).Equals(".drp", StringComparison.OrdinalIgnoreCase) || drps.Contains(path, ArchiveFileTransfer.Paths) ||
                !files.TryGetValue(path, out var checksum) || ArchiveFileTransfer.Hash(path, token) != checksum)
                throw new IOException("Missing or changed exported Resolve project.");
            names.Add(ArchiveExecution.ReadDrpName(path)); drps.Add(path);
        }
        return (names.ToArray(), drps.ToArray(), root.TryGetProperty("HasUnverifiedDependencies", out var warning) && warning.GetBoolean());
    }
}
