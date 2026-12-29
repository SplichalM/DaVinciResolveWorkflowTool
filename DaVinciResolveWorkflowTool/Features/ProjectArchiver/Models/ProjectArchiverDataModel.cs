using System;
using System.Globalization;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

public sealed record ProjectArchiverDataModel(string Name, string Id, string[] Roots,
    int MediaCount, int ExternalCount, long? Timelines, DateTimeOffset? Modified) : System.ComponentModel.INotifyPropertyChanged
{
    public DateOnly? NameDate => Name.Length >= 10 &&
        DateOnly.TryParseExact(Name[..10], "yyyy_MM_dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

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

    public void SetSize(long? result)
    {
        bytes = result;
        measured = true;
        PropertyChanged?.Invoke(this, new(nameof(Size)));
        PropertyChanged?.Invoke(this, new(nameof(CanOpen)));
    }

    public string CardFolderLabel => Shared ? "Shared" : string.Empty;

    public string ProjectFileFolder { get; init; } = string.Empty;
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
        ? $"{bits} bit · Video Monitoring" : "Video Monitoring bit depth unavailable";
    public string ModifiedLabel => "Last modified   " + (Modified?.ToLocalTime().ToString("g") ?? "Unavailable");
}
