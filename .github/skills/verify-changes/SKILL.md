---
name: verify-changes
description: Reproduce the FactoryGenerator CI gate locally (Release build, all tests, Native AOT and managed plugin sample smoke tests, optional pack) before declaring a change done. Use after changing generators, runtime packages, generated code shape, or samples.
---

# Verifying a change like CI does

CI (`.github/workflows/build.yml`) runs on `ubuntu-latest` with the .NET 10 SDK. Run the steps relevant to the change from the repository root.

## 1. Build and test (always)

```powershell
dotnet build FactoryGenerator.sln -c Release
dotnet test --no-build -c Release --solution FactoryGenerator.sln
```

The build should produce **0 warnings**. Analyzer warnings such as `RS2000`/`RS1xxx` in the generator projects mean a diagnostic or analyzer rule was broken.

## 2. Plugin smoke tests (generated container code, `FactoryGenerator.Attributes`, or `Samples/` changes)

These check that generated code still works under Native AOT, and that containers chain across assemblies. Native AOT needs the platform prerequisites
(on Windows, the Visual Studio C++ build tools). Use the RID for your machine (`win-x64`, `linux-x64`, `osx-arm64`, ...).

PowerShell:

```powershell
$out = "$env:TEMP\fg-smoke\native"
dotnet publish Samples/Plugins/NativeAotHost/NativeAotHost.csproj -c Release -r win-x64 -o $out
dotnet publish Samples/Plugins/NativeGreetingPlugin/NativeGreetingPlugin.csproj -c Release -r win-x64 -o "$out\plugins"
& "$out\NativeAotPlugins.exe"                            # Hello from the host, FactoryGenerator!
& "$out\NativeAotPlugins.exe" --plugin                   # Hello from the plugin, FactoryGenerator!
& "$out\NativeAotPlugins.exe" --plugin-dir "$out\plugins" # Hello from a native plugin DLL, FactoryGenerator!

$managed = "$env:TEMP\fg-smoke\managed"
dotnet publish Samples/Plugins/ManagedHost/ManagedHost.csproj -c Release -o $managed
dotnet publish Samples/Plugins/ManagedGreetingPlugin/ManagedGreetingPlugin.csproj -c Release -o "$managed\plugins"
dotnet "$managed\ManagedPlugins.dll" --plugin-dir "$managed\plugins"   # Hello from a managed plugin DLL, FactoryGenerator!
```

On Linux/macOS, use the `sh` script in the `build.yml` "Smoke test" steps verbatim. Each output must match the comment exactly. Delete the temp output folder afterwards.

## 3. Pack (csproj, packaging, or `Directory.Build.props` changes)

```powershell
foreach ($p in 'FactoryGenerator/FactoryGenerator.csproj', 'FactoryGenerator.Containerless/FactoryGenerator.Containerless.csproj',
               'FactoryGenerator.Attributes/FactoryGenerator.Attributes.csproj', 'FactoryGenerator.Extensions.AspNetCore/FactoryGenerator.Extensions.AspNetCore.csproj') {
    dotnet pack $p -c Release -o "$env:TEMP\fg-nuget"
}
```

`EnablePackageValidation` is on, so API-breaking changes to the packages fail here. The generator packages must contain the DLL under `analyzers/dotnet/cs`.

## 4. Docs

If user-visible behavior changed, check that `README.md`, `README_NUGET.md`, and `Samples/Plugins/README.md` still describe it correctly.
