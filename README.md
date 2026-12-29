# DaVinci Resolve Workflow Tool

A desktop application for DaVinci Resolve workflows. Version 0.1.0 currently contains an empty application shell and shared design resources.

## Build and run

Install the .NET 10 SDK. Open `DaVinciResolveWorkflowTool.sln` in Visual Studio, set `DaVinciResolveWorkflowTool` as the startup project if necessary, and press F5. The desktop application can also be started with:

```sh
dotnet run --project DaVinciResolveWorkflowTool/DaVinciResolveWorkflowTool.csproj
```

Run the tests with `dotnet test DaVinciResolveWorkflowTool.sln`. The shell currently has three empty views and performs no Resolve, database, or file operations.

## Project structure

The existing `Views` and `ViewModels` directories contain the application shell and its three empty screens. `Features/ProjectStarter`, `Features/ProjectArchiver`, and `Features/Settings` reserve separate `Models` and `Services` directories for each feature. `Models` is reserved for data shared between features.

`Infrastructure/FileService`, `Infrastructure/DatabaseAdapter`, and `Infrastructure/ResolveAdapter` reserve locations for shared integrations. These directories contain documentation only; no file, database, or Resolve behavior is implemented.
