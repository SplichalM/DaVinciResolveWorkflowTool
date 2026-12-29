using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DaVinciResolveWorkflowTool.Features.Settings.Services;

namespace DaVinciResolveWorkflowTool.ViewModels;

public sealed class SettingsViewModel(SettingsService? service = null) : INotifyPropertyChanged
{
    public string ProjectFolder
    {
        get;
        set => SetFolder(ref field, value, static (settings, path) => settings.ProjectFolder = path);
    } = service?.ProjectFolder ?? string.Empty;

    public string ResolveProjectFilesFolder
    {
        get;
        set => SetFolder(ref field, value, static (settings, path) => settings.ResolveProjectFilesFolder = path);
    } = service?.ResolveProjectFilesFolder ?? string.Empty;

    public string ArchiveFolder
    {
        get;
        set => SetFolder(ref field, value, static (settings, path) => settings.ArchiveFolder = path);
    } = service?.ArchiveFolder ?? string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetFolder(ref string folder, string? value, Action<SettingsService, string> save,
        [CallerMemberName] string? name = null)
    {
        value ??= string.Empty;
        if (folder == value) return;
        if (service != null) save(service, value);

        folder = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
