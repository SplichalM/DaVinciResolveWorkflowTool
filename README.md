# DaVinci Resolve Workflow Tool

A desktop application for DaVinci Resolve workflows.

## Build and run

Install the .NET 10 SDK. Open `DaVinciResolveWorkflowTool.sln` in Visual Studio, set `DaVinciResolveWorkflowTool` as the startup project if necessary, and press F5. The desktop application can also be started with:

```sh
dotnet run --project DaVinciResolveWorkflowTool/DaVinciResolveWorkflowTool.csproj
```

Run the tests with `dotnet test DaVinciResolveWorkflowTool.sln`.

## Project Archiver

In Settings, select the Project Folder containing working folders and the local Resolve Projects directory containing Users. Open Project Archiver or click Refresh to scan saved projects. Resolve can remain closed. Folder opens a verified working directory in the native file manager. Restoring and project launch are not available yet.

The catalog reads temporary read-only snapshots of stable Project.db files under Users/*/Projects. Busy, linked, inaccessible or incompatible entries can be skipped. This relies on an undocumented schema and may miss unsaved changes. Only absolute timeline media paths contribute to matching and path counts. Cards use the Resolve project name for display, sorting and date prefixes. Details include the project ID, working folder candidates and sharing status. Resolution and FPS use only the observed 16-byte formats from sequences linked to timelines. Unknown values are ignored. Mixed values are listed in the details panel.

Folder size sums file lengths recursively in units of 1024. `-- B` means pending and `?? B` means incomplete. Ambiguous matches list all candidate folders without choosing one.

### Archive a project

When multiple Resolve projects share a working folder, Shared Project Settings offers Archive Together or Custom Selection independently of Copy/Move. A shared archive contains the common files once, a separate verified DRP for every selected project and a version 2 checksum manifest listing each export. A partial Move preserves the entire shared working folder and attempts only individually verified, isolated Resolve project removal. A full-group Move may remove the working folder only if no remaining project needs it and every source file has a verified archive copy. Otherwise the working folder is retained with a warning. A later archive of a remaining project is separate. Native deletion behavior has not been validated on live shared projects.

The catalog works offline, but executing an archive requires DaVinci Resolve Studio running with **External scripting using: Local** enabled in Preferences, and a supported 64-bit Python 3 installation. Open the corresponding Resolve project library and save/close any other open project. The tool detects standard scripting installations (including a Resolve installation on another Windows drive); custom locations can be configured through `DAVINCI_RESOLVE_PYTHON`, `RESOLVE_SCRIPT_API` and `RESOLVE_SCRIPT_LIB`.

Choose an active project with a single working folder, select the desired name and optional media, then press Archive Project. Copy retains the original; Move requires confirmation and an exclusive working folder. The selected Resolve project is saved and exported, files are copied without flattening the working folder, and external source media is copied into collision-safe subfolders. Multiple clips with identical basenames are relinked in their respective folders. The archive includes a relinked `project.drp` (or a collision-free alternate name, including the native still export) and a SHA-256 manifest. The exported project is reopened in a temporary Resolve project to verify its media and selected proxy links. The original Resolve entry and working files are only removed in Move mode after verification and a fresh check for shared or changed files. External originals, proxy media and optimized media are never removed. Move displays a warning when a configured proxy or optimized-media location is outside the working folder. Resolve removes the individual project only after its working media settings are safely isolated; the application never deletes shared or external cache directories. Temporary Resolve imports are removed individually only after verifying their identity, isolating their cache/gallery folders, and unlinking their proxy metadata. The empty transfer container is retained. If cleanup cannot be verified, the archive is retained and Move leaves the original intact; no bulk project-folder deletion is used.

If a transfer fails or is cancelled before verification, the original is retained, and any incomplete destination is marked and omitted from the normal archive catalog. Inspect such a folder before removing it manually. A verified archive can still retain the original if source cleanup cannot be performed safely. The projected size is an estimate; the actual transfer checks available disk space and required files again.

**Filesystem links:** on Windows, physical volume/file IDs and local canonical paths are verified in addition to lexical paths. Verified directory junctions/symbolic links and local folder shortcuts are expanded into ordinary archived files, with link and archive destination mappings in the manifest; linked source targets are never recursively removed. The original Windows shortcut itself is retained as a file, so a moved archive may require manually updating it to the recorded archive location. Real filesystem links are removed in Move only by their verified link handle (without following the target); hard-linked project files, unknown reparse points, whole-volume targets, cyclic/nested external links and ambiguous overlapping locations stop unsafe transfers. The active project size includes verified linked targets once; archive disk usage measures only actual archived files. Windows handle-based Move is validated here; Move on other operating systems is disabled until equivalent safe deletion has been validated.

Completed archives store the workflow report, project metadata, transfer results and verified checksum manifest in one `WorkflowTool_ArchiveResult.json`. The Resolve DRP remains a separate project export. During execution, the intermediate checksum manifest is retained until the unified result has been durably saved and verified; old two-file archives remain readable.

Optional generated media is copied according to the selected working folders. Resolve may reset cache/gallery working locations when a DRP is imported or regenerate caches when a new project ID is assigned.

**Additional dependencies:** verified single-file Fusion Loader inputs are copied (external paths under `External Media/Fusion`), relinked in the temporary project and verified after importing the exported DRP. Other exposed file inputs, linked audio, detected LUT files, exactly identified installed Windows font files with nonrestricted embedding and original Gallery still images are copied when their paths are verified; automatic relinking/installation is not established for all of them. The native DRP still export is checked for its still records and images; identified imported still images are copied into the archive Gallery before redirecting the working location, and the reopened DRP is exported and checked again. Fonts requiring installation/manual licensing checks, opaque third-party plugins, shared Power Bins, dynamic/multi-file Loaders and other unsupported dependencies may require manual setup or verification. The tool records detected unresolved dependencies and the source-to-archive relative paths of supplemental files in the checksum manifest and flags the archived card; Move retains every original if any selected project has such a warning. A flagged copy is not a fully verified portable archive. Resolve has no proven exhaustive API for arbitrary plugin assets, so absence of warnings is not a guarantee of compatibility with every effect or computer.

## Project structure

Views and ViewModels contain the Avalonia shell and screen bindings. Each feature keeps its models and services under Features. Settings uses the local database adapter under Infrastructure.
