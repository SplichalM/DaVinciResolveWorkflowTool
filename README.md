# DaVinci Resolve Workflow Tool

A desktop application for DaVinci Resolve workflows. Version 0.1.0 currently contains an empty application shell and shared design resources.

## Build and run

Install the .NET 10 SDK. Open `DaVinciResolveWorkflowTool.sln` in Visual Studio, set `DaVinciResolveWorkflowTool` as the startup project if necessary, and press F5. The desktop application can also be started with:

```sh
dotnet run --project DaVinciResolveWorkflowTool/DaVinciResolveWorkflowTool.csproj
```

Run the tests with `dotnet test DaVinciResolveWorkflowTool.sln`. The shell currently has three empty views and performs no Resolve, database, or file operations.
