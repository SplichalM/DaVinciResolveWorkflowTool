# DaVinci Resolve Workflow Tool

A desktop application for DaVinci Resolve workflows.

## Build and run

Install the .NET 10 SDK. Open `DaVinciResolveWorkflowTool.sln` in Visual Studio, set `DaVinciResolveWorkflowTool` as the startup project if necessary, and press F5. The desktop application can also be started with:

```sh
dotnet run --project DaVinciResolveWorkflowTool/DaVinciResolveWorkflowTool.csproj
```

Run the tests with `dotnet test DaVinciResolveWorkflowTool.sln`.

## Project Archiver preview

In Settings, select the Project Folder containing working folders and the local Resolve Projects directory containing Users. Open Project Archiver or click Refresh to scan saved projects. Resolve can remain closed. Folder opens a verified working directory in the native file manager. Archiving and project launch are unavailable.

The catalog reads temporary read-only snapshots of stable Project.db files under Users/*/Projects. Busy, linked, inaccessible or incompatible entries can be skipped. This relies on an undocumented schema and may miss unsaved changes. Only absolute timeline media paths contribute to matching and path counts. Cards use the working folder name for display, sorting and date prefixes. Ambiguous matches fall back to the Resolve name. Details retain the Resolve name and project ID. Resolution and FPS use only the observed 16-byte formats from sequences linked to timelines. Unknown values are ignored. Mixed values are listed in the details panel.

Folder size sums file lengths recursively in units of 1024. `-- B` means pending and `?? B` means incomplete. Ambiguous matches list all candidate folders without choosing one.

## Project structure

Views and ViewModels contain the Avalonia shell and screen bindings. Each feature keeps its models and services under Features. Settings uses the local database adapter under Infrastructure.
