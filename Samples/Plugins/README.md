# Plugin samples

These .NET 10 console apps show how to add plugins to a host that uses FactoryGenerator. Most of the sample covers a Native AOT host, [`NativeAotHost`](NativeAotHost/Program.cs). For comparison, a [regular JIT host](#comparison-managed-plugins-with-a-jit-host) that loads managed plugin DLLs is covered at the end.

The Native AOT host supports two ways to add plugins:

| Mode | Plugin | How it is delivered |
|---|---|---|
| _(no arguments)_ | none | Host-only greeting. |
| `--plugin` | [`GreetingPlugin`](GreetingPlugin/PluginGreeting.cs) | Linked into the host executable at publish time. Its generated container is chained onto the host's with `ContainerRegistry.BuildChain`. |
| `--plugin-dir <dir>` | [`NativeGreetingPlugin`](NativeGreetingPlugin/NativeGreeting.cs) | Published as its own Native AOT shared library (`.dll`/`.so`/`.dylib`) and loaded from a folder with `NativeLibrary.Load`. |

## Why a native library instead of a managed DLL?

A Native AOT executable has no JIT, so it cannot load additional managed assemblies (`Assembly.LoadFrom` throws `PlatformNotSupportedException`). This is a Native AOT limitation, not a FactoryGenerator one: generated containers use no reflection, and with a JIT-based host the regular `Assembly.LoadFrom` approach in the [main README](../../README.md#plugin--aot-container-loading) works.

A plugin that is loaded after publish must therefore be native code. Publishing a .NET library with `<NativeLib>Shared</NativeLib>` produces a native library that carries its own runtime and GC. As a result:

- Managed objects and types cannot cross the boundary. The plugin's `IGreeting`, and its copy of FactoryGenerator's `IContainer`, are different types from the host's even though they come from the same source. Containers cannot be chained across the boundary.
- The plugin uses FactoryGenerator internally. Its generated container receives host data, here the audience from the host's `IGreetingContext`, as a constructor argument. The plugin exposes a C ABI ([`fg_plugin_greet`](NativeGreetingPlugin/Exports.cs)) with `[UnmanagedCallersOnly]`.
- The host wraps each export in a small adapter ([`NativePlugin`](NativeAotHost/NativePlugin.cs)) that calls it through a function pointer.
- Native AOT libraries cannot be unloaded, and each one includes its own copy of the runtime.

## Publish and run

Install the [.NET 10 SDK and the Native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites) for your platform. From the repository root, publish for the OS and architecture you're building on. For example, on Windows x64:

```powershell
$out = ".\artifacts\native-aot-plugins"
dotnet publish .\Samples\Plugins\NativeAotHost\NativeAotHost.csproj -c Release -r win-x64 -o $out
dotnet publish .\Samples\Plugins\NativeGreetingPlugin\NativeGreetingPlugin.csproj -c Release -r win-x64 -o "$out\plugins"

& "$out\NativeAotPlugins.exe"
& "$out\NativeAotPlugins.exe" --plugin
& "$out\NativeAotPlugins.exe" --plugin-dir "$out\plugins"
```

Or on Linux x64:

```sh
out=artifacts/native-aot-plugins
dotnet publish Samples/Plugins/NativeAotHost/NativeAotHost.csproj -c Release -r linux-x64 -o "$out"
dotnet publish Samples/Plugins/NativeGreetingPlugin/NativeGreetingPlugin.csproj -c Release -r linux-x64 -o "$out/plugins"

"$out/NativeAotPlugins"
"$out/NativeAotPlugins" --plugin
"$out/NativeAotPlugins" --plugin-dir "$out/plugins"
```

The three runs print, respectively:

```text
Hello from the host, FactoryGenerator!
Hello from the plugin, FactoryGenerator!
Hello from a native plugin DLL, FactoryGenerator!
```

The native plugin can be rebuilt and redeployed without republishing the host, as long as it keeps exporting `fg_plugin_greet`.

## Comparison: managed plugins with a JIT host

[`ManagedHost`](ManagedHost/Program.cs) is a regular framework-dependent host, without Native AOT, built from the same `HostServices` container. It loads managed plugin DLLs from a folder with `Assembly.LoadFrom`, runs each assembly's module initializer so its generated `ContainerEntryPoint` registers, and then chains the plugin containers onto the host container with `ContainerRegistry.BuildChain`.

Because host and plugin share one runtime, they also share the `Contracts` and `FactoryGenerator.Attributes` types. [`ManagedGreetingPlugin`](ManagedGreetingPlugin/ManagedGreeting.cs) can therefore override `IGreeting` and get `IGreetingContext` directly from the host container, just like the linked `GreetingPlugin`, with no C ABI in between. Its project references the shared assemblies with `Private="false"` and `ExcludeAssets="runtime"`, so the plugin folder contains only the plugin DLL and the host's loaded copies are used.

```powershell
$out = ".\artifacts\managed-plugins"
dotnet publish .\Samples\Plugins\ManagedHost\ManagedHost.csproj -c Release -o $out
dotnet publish .\Samples\Plugins\ManagedGreetingPlugin\ManagedGreetingPlugin.csproj -c Release -o "$out\plugins"

dotnet "$out\ManagedPlugins.dll"                             # Hello from the host, FactoryGenerator!
dotnet "$out\ManagedPlugins.dll" --plugin-dir "$out\plugins" # Hello from a managed plugin DLL, FactoryGenerator!
```

| | Linked plugin (AOT) | Native plugin DLL (AOT) | Managed plugin DLL (JIT) |
|---|---|---|---|
| Added without republishing the host | No | Yes | Yes |
| Shares types and containers with the host | Yes | No, C ABI only | Yes |
| Chained with `ContainerRegistry.BuildChain` | Yes | No | Yes |
| Host startup and size | Native AOT | Native AOT, plus a runtime per plugin | Requires the .NET runtime and JIT |
| Can be unloaded | No | No | With a collectible `AssemblyLoadContext` |

## Projects

- [`Contracts`](Contracts/GreetingContracts.cs) defines `IGreeting` and `IGreetingContext`.
- [`HostServices`](HostServices/HostGreeting.cs) generates the base container with a default `IGreeting` and a singleton `IGreetingContext`.
- [`GreetingPlugin`](GreetingPlugin/PluginGreeting.cs) generates a separate container that overrides `IGreeting` and receives `IGreetingContext` from the base container, without referencing `HostServices`.
- [`NativeGreetingPlugin`](NativeGreetingPlugin/Exports.cs) is a standalone Native AOT shared library with its own generated container.
- [`NativeAotHost`](NativeAotHost/Program.cs) is the Native AOT composition root. It references `HostServices` and `GreetingPlugin` but not `NativeGreetingPlugin`.
- [`ManagedGreetingPlugin`](ManagedGreetingPlugin/ManagedGreeting.cs) is a regular managed plugin DLL, loaded by `ManagedHost`.
- [`ManagedHost`](ManagedHost/Program.cs) is the JIT composition root for comparison. It references only `HostServices`.
