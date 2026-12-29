using System;
using System.Globalization;
using System.IO;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

public sealed record ProjectArchiverDataModel(string Name, string Id, string[] Roots,
    int MediaCount, int ExternalCount, long? Timelines, DateTimeOffset? Modified) : System.ComponentModel.INotifyPropertyChanged
{
    public string DisplayName => Roots.Length == 1 ? Path.GetFileName(Roots[0]) : Name;

    public DateOnly? NameDate => DisplayName.Length >= 10 &&
        DateOnly.TryParseExact(DisplayName[..10], "yyyy_MM_dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    public bool Shared { get; init; }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private long? bytes;
    private bool measured;

    public bool CanOpen => bytes.HasValue;

    public void SetSize(long? result)
    {
        bytes = result;
        measured = true;
        PropertyChanged?.Invoke(this, new(nameof(Size)));
        PropertyChanged?.Invoke(this, new(nameof(CanOpen)));
    }

    public string CardFolderLabel => Shared ? "Shared" : string.Empty;

    public string FolderLabel => (Roots.Length > 1 ? "Ambiguous folders" : "Working folder")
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
    public string ResolutionDetail => "Resolution · " + Format(Resolutions);
    public string FpsDetail => "FPS · " + Format(Rates);

    private static string Format(string[] values) =>
        values.Length == 0 ? "Unavailable" : string.Join(", ", values);

    public string TimelineLabel => "Timelines   " + (Timelines?.ToString() ?? "Unavailable");
    public string DateLabel => "Date in name   " + (NameDate?.ToString("yyyy-MM-dd") ?? "Unavailable");
    public string ModifiedLabel => "Modified   " + (Modified?.ToLocalTime().ToString("g") ?? "Unavailable");
}
