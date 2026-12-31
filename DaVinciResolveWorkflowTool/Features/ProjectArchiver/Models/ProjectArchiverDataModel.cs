using System;
using System.Globalization;
using System.Linq;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

public sealed record ProjectArchiverDataModel(string Name, string Id, string[] Roots,
    int MediaCount, int ExternalCount, long? Timelines, DateTimeOffset? Modified) : System.ComponentModel.INotifyPropertyChanged
{
    public Avalonia.Media.Imaging.Bitmap[] Thumbnails { get; init; } = [];
    private int thumbnailIndex;
    public Avalonia.Media.Imaging.Bitmap? Thumbnail => Thumbnails.Length == 0 ? null : Thumbnails[thumbnailIndex];
    public int SelectedThumbnailIndex => thumbnailIndex;
    public void SelectThumbnail(double x, double width) => RestoreThumbnail(ThumbnailIndex(x, width, Thumbnails.Length));
    public void RestoreThumbnail(int index)
    {
        if (index < 0 || index >= Thumbnails.Length) index = 0;
        if (index == thumbnailIndex) return;
        thumbnailIndex = index;
        PropertyChanged?.Invoke(this, new(nameof(Thumbnail)));
    }
    public static int ThumbnailIndex(double x, double width, int count) =>
        width > 0 && double.IsFinite(x) && double.IsFinite(width) && count > 0
            ? (int)Math.Clamp(Math.Floor(x / width * count), 0, count - 1) : 0;
    public void DisposeThumbnails() { foreach (var bitmap in Thumbnails) bitmap.Dispose(); }

    public DateOnly? NameDate => Name.Length >= 10 &&
        DateOnly.TryParseExact(Name[..10], "yyyy_MM_dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    public bool IsArchived { get; init; }
    public bool HasUnverifiedDependencies { get; init; }
    public bool ArchiveReportPresent { get; init; }
    public bool ArchiveResultAvailable { get; init; }
    public bool ArchiveIncomplete { get; init; }
    public bool ExternalArchive => IsArchived && !ArchiveReportPresent;
    public bool ArchiveCardWarning => IsArchived ? ExternalArchive || ArchiveIncomplete || HasUnverifiedDependencies : HasUnverifiedDependencies;
    public string ArchiveDetailNotice => ExternalArchive ? "Not archived with Workflow Tool" :
        !ArchiveResultAvailable ? "Archive result is damaged or unavailable" : ArchiveIncomplete ? "Incomplete archive. Review Archive Result." : "";
    public bool ShowArchiveDetailNotice => IsArchived && ArchiveDetailNotice.Length != 0;
    public string? ArchivedResolveName { get; init; }
    public string? ResolveProjectName => IsArchived ? ArchivedResolveName : Name;
    public bool IsActive => !IsArchived;
    public bool Shared { get; init; }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private long? bytes;
    private bool measured;

    public bool DetailsActive
    {
        get;
        internal set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(DetailsActive)));
        }
    }

    public bool CanOpen => bytes.HasValue;
    public long? MeasuredBytes => bytes;
    public bool SizeMeasured => measured;

    public void SetSize(long? result)
    {
        bytes = result;
        measured = true;
        PropertyChanged?.Invoke(this, new(nameof(Size)));
        PropertyChanged?.Invoke(this, new(nameof(MeasuredBytes)));
        PropertyChanged?.Invoke(this, new(nameof(CanOpen)));
    }

    public string CardFolderLabel => IsArchived ? (ExternalArchive ? "External Archive" : ArchiveIncomplete ? "Incomplete Archive" : HasUnverifiedDependencies ? "Dependencies" : string.Empty) : HasUnverifiedDependencies ? "Dependencies" : Shared ? "Shared" : string.Empty;

    public string ProjectFileFolder { get; init; } = string.Empty;
    public string? OfflineCachePath { get; init; }
    public string? OfflineProxyPath { get; init; }
    public string? OfflineGalleryPath { get; init; }
    public string? OfflineOptimizedPath { get; init; }
    public string[] TimelinePaths { get; init; } = [];
    public bool TimelinePathsComplete { get; init; } = true;
    public bool IncompleteTimelinePaths => !TimelinePathsComplete;
    public string TimelinePathLabel => $"Unique timeline paths   {(TimelinePathsComplete ? MediaCount.ToString(CultureInfo.InvariantCulture) : "None")}";
    public string[] MediaPoolPaths { get; init; } = [];
    public string[] AllMediaPaths => TimelinePaths.Concat(MediaPoolPaths).Distinct(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    public int UniqueMediaCount => AllMediaPaths.Length;
    public string UniqueMediaPathLabel => $"Unique media paths   {(MediaPoolComplete ? UniqueMediaCount.ToString(CultureInfo.InvariantCulture) : "None")}";
    public string ExternalPathLabel => $"External paths   {(MediaPoolComplete ? ExternalCount.ToString(CultureInfo.InvariantCulture) : "None")}";
    public bool IncompleteMediaPaths => !MediaPoolComplete;
    public bool ExternalPathWarning => !MediaPoolComplete || HasExternalPaths;
    public bool MediaPoolComplete { get; init; }
    public long? ExternalBytes { get; private set; }
    public bool ExternalComplete { get; private set; }
    public void SetExternalSize(long bytes, bool complete)
    {
        ExternalBytes = bytes;
        ExternalComplete = complete;
        PropertyChanged?.Invoke(this, new(nameof(ExternalBytes)));
    }
    public bool HasExternalPaths => ExternalCount > 0;
    public string FolderLabel => (Roots.Length > 1 ? "Project Folder · Ambiguous" : "Project Folder")
        + (Shared ? " · Shared" : "");
    public string Size
    {
        get
        {
            if (Roots.Length != 1) return "Ambiguous";
            if (!measured) return "-- B";
            if (bytes == null) return "?? B";
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            double value = bytes.Value;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return $"{value:0.##} {units[unit]}";
        }
    }

    public string[] Resolutions { get; init; } = [];
    public string[] Rates { get; init; } = [];
    public string ResolutionLabel => Resolutions.Length switch
    {
        0 => "Resolution unavailable",
        1 => Resolutions[0],
        _ => "Mixed resolutions"
    };
    public string FpsLabel => Rates.Length switch
    {
        0 => "Frame rate unavailable",
        1 => $"{Rates[0]} fps",
        _ => "Mixed frame rates"
    };
    public string ResolutionDetail => Resolutions.Length == 0 ? ResolutionLabel : string.Join(", ", Resolutions);
    public string FpsDetail => Rates.Length == 0 ? FpsLabel : string.Join(" fps, ", Rates) + " fps";

    public string TimelineLabel => "Timelines   " + (Timelines?.ToString() ?? "Unavailable");
    public DateTime? Created { get; init; }
    public int? MonitoringBits { get; init; }
    public string CreatedLabel => "Created   " + (Created?.ToString("g") ?? "Unavailable");
    public string MonitoringLabel => MonitoringBits is int bits
        ? $"{bits} bit" : "Bit depth unavailable";
    public string ModifiedLabel => "Last modified   " + (Modified?.ToLocalTime().ToString("g") ?? "Unavailable");
}
