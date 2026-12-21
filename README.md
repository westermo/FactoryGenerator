[![Nuget (Generator)](https://img.shields.io/nuget/v/FactoryGenerator?style=flat-square)](https://www.nuget.org/packages/FactoryGenerator/)
[![Nuget (Attributes)](https://img.shields.io/nuget/v/FactoryGenerator.Attributes?style=flat-square)](https://www.nuget.org/packages/FactoryGenerator.Attributes/)
[![Nuget (Containerless)](https://img.shields.io/nuget/v/FactoryGenerator.Containerless?style=flat-square)](https://www.nuget.org/packages/FactoryGenerator.Containerless/)
[![Nuget (AspNetCore)](https://img.shields.io/nuget/v/FactoryGenerator.Extensions.AspNetCore?style=flat-square)](https://www.nuget.org/packages/FactoryGenerator.Extensions.AspNetCore/)
[![Build](https://img.shields.io/github/actions/workflow/status/westermo/FactoryGenerator/build.yml?branch=main&style=flat-square)](https://github.com/westermo/FactoryGenerator/actions)
[![License](https://img.shields.io/github/license/westermo/FactoryGenerator?style=flat-square)](https://github.com/westermo/FactoryGenerator/blob/develop/LICENSE)

FactoryGenerator is an IoC container that uses [Roslyn](https://github.com/dotnet/roslyn) to prepare a container for consumption at compile-time. Inspired by, but having little in common
with [Autofac](https://autofac.org/) beyond syntax choices.

## Features

- **Attribute-based Generation:** Simply decorate your code with attributes like ```[Inject]```,```[Singleton]```,```[Self]``` and more and your IoC container will be woven together.
- **Test-Overridability:** Need to swap out one injection for another to test something? Simply ```[Inject]``` a replacement inside your test project for a new container.
- **Plugin Architecture:** Chain generated containers without reflection. JIT hosts can load plugin assemblies at runtime, and Native AOT apps can select plugins linked at publish time.
- **Containerless Worlds:** Resolve a closed-world application once, as straight-line construction code with no container at all, for maximal JIT and AOT friendliness.
- **Build-time Feature Switches:** Fix `[Boolean]` keys at build time so trimming and AOT compilation drop the implementations they disable.

## Documentation

### Usage

FactoryGenerator consists of four seperate Nuget packages. **FactoryGenerator**, **FactoryGenerator.Containerless**, **FactoryGenerator.Attributes**, and **FactoryGenerator.Extensions.AspNetCore**.

**FactoryGenerator:**

References this package to your top-level project, or whichever project will act as the place to "Weave together" your IoC container. If your code fits in a singular project, then just add this nuget
package to that. Typically these would be your "Console/WPF Application" and the likes, and not your classlibs.

**FactoryGenerator.Containerless:**

An alternative to **FactoryGenerator** for closed-world applications: instead of a container, it generates code that builds your whole application once. See [Containerless Worlds](#containerless-worlds).

**FactoryGenerator.Attributes:**

Reference this package from projects which add things to the IoC container via the ```[Inject]``` attribute, since it is the package that contains said attributes.

**FactoryGenerator.Extensions.AspNetCore:**

Reference this package from your ASP.NET Core web application to integrate the source-generated container into the standard web pipeline.

For an example regarding which projects are best server by which package, see the following:

```mermaid
  graph TD;
      App-->Dependency-A;
      App-->Dependency-B;
      Dependency-B-->Dependency-C;
      Dependency-A-->Dependency-C;
```

In the above graph, the reccomended action would be to add a reference to **FactoryGenerator.Attributes** to _Dependency C_ as that will in turn allow _Dependency A_ and _Dependency B_ to reference
the attributes therein. Additionally, a reference to **FactoryGenerator** is best added to _App_, which is where the IoC container will become available and be considered "Complete".

### Getting Started

In order to start using FactoryGenerator on a new (single .csproj) project, start by adding the nuget packages by, for example, using the dotnet CLI in your project directory:
`dotnet add package FactoryGenerator`
`dotnet add package FactoryGenerator.Attributes`

Afterwards, create an interface or two somewhere within your project, such as the following:
```csharp
namespace MyProject.Interfaces;
public inteface IWorldGreeter
{
  void SayHi();
}
public interface IGreetingProvider
{
  string Greeting { get; }
}
```
These are the contracts that we are interested in resolving from our container. 

Next, lets create some implementations, and inject them:
```csharp
using System;
using MyProject.Interfaces;
using FactoryGenerator.Attributes;

namespace MyProject.Implementations;
[Inject]
public class WorldGreeter(IGreetingProvider provider) : IWorldGreeter
{
  void SayHi() => Console.WriteLine(provider.Greeting);
}
[Inject, Singleton]
public class GreetingProvider : IGreetingProvider
{
  string Greeting { get; } = "Hello, World!"
}
```
There, now we have some functions and properties that can run, so, what's next?
Let's consider the entry point `Main` as the place where we want to use our generated container. Let's create it there and make it say hi!.
```csharp
namespace MyProject;
public class Program
{
  public static void Main()
  {
    //Create an instance of our compile-time container.
    var container = new Generated.DependencyInjectionContainer();
    //Get an instance of our greeter, in this case it will resolve to a new instance of WorldGreeter that uses a singleton instance of GreetingProvider as its' dependency.
    var greeter = container.Resolve<IWorldGreeter>();
    //Call the method the interface provides, will print "Hello, World!"
    greeter.SayHi();
  }
}
```
Of note is perhaps `Generated.DependencyInjectionContainer`, this is the Compile-time created implementation of our IoC container, it implements the interface `FactoryGenerator.IContainer`.

Generated containers also implement `IAsyncDisposable`. If you are working with an `ILifetimeScope` or `IContainer` reference, `await scope.DisposeAsync()` is the preferred path, but a synchronous `Dispose()` will also block until async-only services finish disposing.

### Attributes

| Attribute                 |                                                                  Description                                                                          |     Requires |
|:--------------------------|:-----------------------------------------------------------------------------------------------------------------------------------------------------:|-------------:|
| ```Inject```              |                           Adds any interface directly listed by the type or Method-return-type to the IoC container                                   |              |
| ```As<T>```               |      Explicitly inject the type which holds this attribute as the type specified, <br/>in addition to its directly implemented interfaces             | ```Inject``` |
| ```ExceptAs<T>```         |                                    Do not inject the type which holds this attribute as the type specified                                            | ```Inject``` |
| ```InheritInterfaces```   |                                              Also includes any interfaces that the type inherits                                                      | ```Inject``` |
| ```Self```                |                                                     Also include the type itself directly.                                                            | ```Inject``` |
| ```Singleton```           |      Ensures that this type will be resolved exactly once,<br/>and any subsequent resolves of the same type will return the same instance             | ```Inject``` |
| ```Scoped```              |      Ensures that this type will be resolved once per created scope, if you do not use IContainer.BeginLifetimeScope(), this behaves like a singleton | ```Inject``` |
| ```Boolean(string key)``` | Creates a Runtime switch to decide whether this type should be the one that gets resolved<br/>(or the best fitting fallback option, otherwise)        | ```Inject``` |

`InjectionPriority(int)`, `FeatureSwitch(string key)` and `EntryPoint<T>` are **assembly-level** attributes rather than injection attributes; see [Build-time Feature Switches](#build-time-feature-switches) and [Containerless Worlds](#containerless-worlds).

If every implementation of a service is guarded by `[Boolean(...)]` and no ungated fallback exists, resolving that service throws `InvalidOperationException` when none of the booleans select an implementation.

### Overriding

Overriding Injections, i.e if in the graph above _Dependency C_ injected an ```ISomething``` instance and that specific implementation of ```ISomething``` will not work for anything that uses _Dependency B_, then _Dependency B_ can substitute that injection by providing it's own injection of ```ISomething```. This overriding generally follows the project dependency tree, so if _Project A_ depends on _Project B_ which depends on _Project C_, A can override both B and C, but B cannot override A.

**Note**
Overriding Injections will not work if you resolve an ```IEnumerable<ISomething>```, as that will net your a collection of all ```ISomething``` that have been injected.

If you need to override the normal project-graph precedence, you can assign an assembly-level priority:

```csharp
using FactoryGenerator.Attributes;

[assembly: InjectionPriority(9)]
```

Higher priority values win over lower ones, and assemblies default to priority `0`. If two assemblies have the same priority, FactoryGenerator falls back to the normal dependency graph ordering, where the current project overrides its references and direct references override deeper transitive ones. Assemblies in the same graph tier are then ordered deterministically by assembly name.

This assembly-level `InjectionPriority` only affects **which implementation wins during generated service resolution** when multiple assemblies provide the same service. It does **not** control plugin/container chaining order in `ContainerRegistry`.

### Build-time Feature Switches

A `[Boolean]` key is normally a runtime input: a constructor parameter of the generated container. Declaring it a feature switch instead makes its value come from the `AppContext` switch of the same name:

```csharp
[assembly: FeatureSwitch("MyApp.UseDiskStore")]

[Inject, Boolean("MyApp.UseDiskStore")]
public class DiskStore : IStore { }
```

The generated switch property carries `[FeatureSwitchDefinition]`, so a trimmed or AOT-compiled application can fix the value at build time, and the trimmer removes the construction of every implementation that value disables:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="MyApp.UseDiskStore" Value="false" Trim="true" />
</ItemGroup>
```

Without trimming, the switch is read at runtime, e.g. from `runtimeconfig.json` or `AppContext.SetSwitch`.

### Unprovided Values

What happens if there are some constructor values needed by certain injected implementations, such as command line arguments, that cannot be known at compile time? 
Well, consider the following 
```csharp
using FactoryGenerator.Attributes;

namespace Somewhere;
[Inject]
public class SomeClass(CommandLineOptions options, IInjectedInterface injected, IAnotherInjectedInterface another) : ISomeInterface
{
  /*...Methods and such...*/
}
```
Here, `CommandLineOptions` is a class created by an imaginary `Main` method at the start of the program, and not an option for compile-time injection.
Thus, if you were to have an injected class like this, you would find that the `new Generated.DependencyInjectionContainer()` looks a little different.

Specifically, the constructor for `DependencyInjectionContainer` will now look something like this:
```csharp
public DependencyInjectionContainer(CommandLineOptions options)
{
  /*...Generated Code...*/
}
```
And will thus require the user to provide the value at container-creation time.

### Deferred Resolution
Any registered service `T` can also be requested as `Func<T>`, which resolves `T` from the container on every call, or as `Lazy<T>`, which resolves it once on first use. Lifetimes are unchanged: a `[Singleton]` is still shared, and anything disposable the container builds is still disposed with it. Because nothing is resolved until it is invoked, a `Func<T>`/`Lazy<T>` also breaks what would otherwise be a dependency cycle.

To pass values the container cannot (or should not) supply, request `Func<TArg1, ..., T>`:
```csharp
[Inject]
public class Greeter(string name, IClock clock) : IGreeter;

[Inject]
public class Lobby(Func<string, IGreeter> greeters)
{
  public void Welcome(string guest) => greeters(guest).Greet();
}
```
Each argument goes to the parameter of its type of `T`'s implementation (arguments of the same type fill those parameters in declaration order), shadowing any service of that type; everything else is resolved from the container as usual, and the arguments are not passed on to the implementation's own dependencies. Every implementation `T` can select through its `[Boolean]` keys must use every argument and must not be a `[Singleton]`/`[Scoped]`, else error `FG010` is reported. An implementation that can only be built with the arguments does not add them to the container's constructor; resolving it directly throws an `InvalidOperationException` instead.

### Injecting Methods
FactoryGenerator is not limited to only allowing for the injection of classes. Consider the following:
```csharp
using FactoryGenerator.Attributes;

namespace Somewhere;
public interface IResultType;
public interface IProvider
{
  [Inject, Singleton]
  IResultType Method();
}
[Inject]
public class Provider : IProvider
{
  public IResultType Method() => /*Implementation Code*/
}
```
With this code, it is now possible to do `container.Resolve<IResultType>()`, which will effectively return the result of `new Provider().Method()`, although, since `Method` is `[Inject]`ed as a `[Singleton]`, the result will be cached and the same instance will be returned at every call to `Resolve` as well as shared between all Injected implementations that require a `IResultType`.

Injected method parameters follow the same rules as constructor parameters: unresolved external values are surfaced on the generated container constructor, optional parameters keep their declared defaults, and `params` collections are supplied from the container when possible.

### Typed Microsoft.Extensions.Logging loggers

`ILogger<TCategory>` can be supplied without Microsoft DI or Generic Host. Reference
`Microsoft.Extensions.Logging.Abstractions` from the project declaring the registrations
and reuse the application's existing `ILoggerFactory`:

```csharp
using FactoryGenerator.Attributes;
using Microsoft.Extensions.Logging;

[Inject, Self]
public sealed class Worker(ILogger<Worker> logger)
{
    public void Run() => logger.LogInformation("Working");
}

[Inject, Self]
public sealed class LoggingRegistrations
{
    [Inject, Singleton, ExceptAs<ILogger>]
    public ILogger<TCategory> CreateLogger<TCategory>(ILoggerFactory loggerFactory)
        => loggerFactory.CreateLogger<TCategory>();
}
```

In the composition root, pass the existing factory to
`new Generated.DependencyInjectionContainer(loggerFactory)` (alongside any other
generated constructor arguments), then call `container.Resolve<Worker>()`.
The generated resolution chain calls the registration method and passes its result
to `Worker`. `[Singleton]` caches the typed logger, including across lifetime scopes.
`[ExceptAs<ILogger>]` prevents each typed registration from also registering its
inherited, non-generic `ILogger` interface. The caller retains ownership of an
externally supplied factory and must keep it alive until logging consumers are finished.
No provider configuration or telemetry adapter change is needed.

Generic `[Inject]` factory methods are specialized for closed service types found
in injected constructors or injected method parameters. For example, an
`ILogger<TCategory>` factory is generated separately for `ILogger<Worker>` and
`ILogger<OtherWorker>`, and its explicit type argument is emitted at the call site.
The same feature works for arbitrary generic services and resolves the factory
method's dependencies through the container.

Generic factory type parameters must be inferable from the method's return type, and
the factory method must be declared on a non-generic containing type. Generic
constraints are checked before specialization; a closed type that does not satisfy
them remains unresolved and follows the normal external-parameter behavior. An
explicit registration for a closed service takes precedence over a generic factory.
Specialization is compile-time and dependency-driven; it does not add arbitrary
runtime `Resolve(Type)` handling for closed types absent from injected dependencies.

### Generic Service Maps

Inject `FactoryGenerator.IMap<TKey, TResult>` (included in the
`FactoryGenerator.Attributes` package) to look up a closed generic service by the type
argument used to register it. The generator infers the generic service family from the
registered single-argument generic interfaces whose type argument converts to `TKey`
and whose closed interface converts to `TResult`, following C# conversion rules
(so `object` and covariant results work):

```csharp
using FactoryGenerator;
using FactoryGenerator.Attributes;

public interface IDevice;
public interface IHandler;
public interface IDeviceHandler<T> : IHandler where T : IDevice;

[Inject, Scoped]
public sealed class Router(IMap<IDevice, IHandler> handlers)
{
    public IHandler For(IDevice device) => handlers.Get(device);
    public IHandler? For<TDevice>() where TDevice : IDevice => handlers.GetOrDefault<TDevice>();
}
```

- `Get(key)` matches the key's exact runtime type; `Get<T>()` matches the exact type
  argument. `Get` throws `InvalidOperationException` when no mapping exists, while
  `GetOrDefault` returns `null`. This includes services whose implementations are all
  `[Boolean]`-gated while none of their booleans are set.
- Each container and lifetime scope creates its map once, and resolves mapped services
  through itself, so `[Singleton]`, `[Scoped]`, overrides and `[Boolean]` selection
  behave as they do for `Resolve`.
- Keys a container cannot map are looked up in the other generated containers of its
  chain (both base and inheriting containers), so plugins can contribute mappings.
- An explicit `[Inject]` implementation of the requested `IMap<TKey, TResult>` takes
  precedence. When one matching family derives from another (for example via
  `[InheritInterfaces]`), the most derived family is used. If unrelated families still
  match, the map is not generated, and error `FG005` is reported if a selected
  constructor or method needs it.
- Generation is dependency-driven: an injected constructor or method must request the
  map.
- Maps also work in [containerless worlds](#containerless-worlds), where one map is
  shared by the world and resolves its mapped services on every lookup.

### ASP.NET Core Integration
For web applications, you can integrate FactoryGenerator with the standard `IServiceProvider`.

1. **Install the extension package**:
`dotnet add package FactoryGenerator.Extensions.AspNetCore`

2. **Setup in `Program.cs`**:
```csharp
var builder = WebApplication.CreateBuilder(args);

// Standard ASP.NET DI
builder.Services.AddSingleton<IDateService, DateService>();

var app = builder.Build();

// 1. Convert standard DI to an adapter for FactoryGenerator
var adapter = app.Services.ToContainer();

// 2. Create the generated container using the adapter as its base
// This allows FactoryGenerator to resolve framework services (IConfiguration, etc.)
var container = new MyProject.Generated.DependencyInjectionContainer(adapter);

// 3. Register the FactoryGenerator middleware
// This will replace HttpContext.RequestServices with a scoped FactoryGenerator provider
app.UseFactoryGenerator(container);

app.MapGet("/", ([FromServices] IWelcomeService welcome) => 
    Results.Text(welcome.GetWelcomeMessage()));

app.Run();
```

This integration allows you to inject standard framework services (like `IConfiguration` or `ILogger`) into your `[Inject]`ed classes, and ensures that `[Scoped]` services are correctly disposed of at the end of each HTTP request.

If a request-scoped FactoryGenerator service only implements `IAsyncDisposable`, the middleware disposes it asynchronously at the end of the request.

### Containerless Worlds

**FactoryGenerator.Containerless** takes the opposite approach to a container: the application is a closed world, resolved exactly once at startup. Declare the interface or class your application is resolved as, and the generator writes the code that builds everything behind it, in dependency order, with no dictionaries, no lookups and no runtime registration:

```csharp
using FactoryGenerator.Attributes;

[assembly: EntryPoint<IApplication>]

// Runtime [Boolean] keys first, then values the world cannot construct itself.
using var app = IApplication.Resolve(true, settings);
app.Run();
```

`IApplication.Resolve(...)` builds the world and returns a root that implements `IApplication` by forwarding to the resolved instance (also available as `.Value`), so it can be used and passed around as the interface itself. Disposing the root disposes everything the world constructed, in reverse construction order. It requires C# 14.

The entry point can also be a class, such as an application class that has to derive from a UI framework's base class. A class cannot be implemented by forwarding, so its root holds the resolved instance as `.Value` instead and converts to the class implicitly; keep the root to dispose the world:

```csharp
using System;
using FactoryGenerator.Attributes;

[assembly: EntryPoint<App>]

using var root = App.Resolve();
App app = root; // the same instance as root.Value

[Inject]
public sealed class App(Func<MainWindow> mainWindow) : Application { /* ... */ }
```

The class must be injected as itself: a class is injected as itself when it declares no interfaces of its own, or when it is marked `[Self]`. A base class can be the entry point when an implementation is injected `[As<TBase>]`.

In a world resolved once:

- **Sharing:** a `[Singleton]` is one instance shared by everything that uses it; any other implementation is constructed once for each consumer. `[Scoped]` means the same as `[Singleton]`.
- **Inputs:** runtime `[Boolean]` keys and values the world cannot construct itself become parameters of `Resolve`. Only what the keys select is constructed. Feature switches are read from `AppContext` instead.
- **Overrides:** any service can be replaced through the optional `Overrides` parameter, e.g. `IApplication.Resolve(overrides: new() { Clock = fakeClock })`. Every consumer gets the replacement, whatever only the replaced implementation needed is not constructed, and the root does not dispose replacements.
- **Collections:** `IEnumerable<T>`, `T[]`, `List<T>`, `ImmutableArray<T>` and `ReadOnlySpan<T>` are fixed arrays of every implementation. An implementation that consumes the collection of its own service (a composite) is left out of it.
- **Deferral:** construction is eager. Request `Func<T>` to construct a new `T` on every call, owned by the caller, or `Lazy<T>` to construct it once on first use, owned by the world. A singleton only used through deferred requests is itself constructed lazily.
- **Func arguments:** request `Func<TArg1, ..., T>` to pass values the world cannot (or should not) supply on every call, e.g. `Func<string, IGreeter>` for `Greeter(string name, IClock clock)`. Each argument goes to the parameter of its type of `T`'s implementation (arguments of the same type fill those parameters in declaration order), shadowing any service of that type; everything else is resolved as usual. Every implementation `T` can select must use every argument and must not be a `[Singleton]`/`[Scoped]`, else error `FG010` is reported. Arguments are not passed on to the implementation's own dependencies.
- **Maps:** an [`IMap<TKey, TResult>`](#generic-service-maps) is one instance shared by the whole world. Every lookup resolves the mapped service like a `Func<T>` call: a `[Singleton]`/`[Scoped]` implementation is the world's single instance, and any other implementation is constructed anew on each lookup, owned by the caller. Overrides and runtime keys apply to the mapped services; a service whose implementations are all key-gated maps to `null` while none of its keys are set and it is not overridden. There is no chain to fall back to, so keys the world cannot map return `null` from `GetOrDefault` and throw from `Get`.
- **Closed world:** cycles (including through a map), missing implementations of the entry point, inaccessible implementations, ambiguous maps (`FG005`) and the container itself (`IContainer`) are compile-time errors. Deferral does not break cycles.

### Plugin / AOT Container Loading
FactoryGenerator supports a plugin architecture where multiple assemblies each generate their own container, and these containers are chained together at runtime.

For Native AOT, see the [plugin samples](Samples/Plugins/README.md). It shows plugins linked into the native executable at publish time, as well as a plugin published as a separate Native AOT shared library and loaded from a folder. For comparison, it also includes a JIT host that loads managed plugin DLLs from a folder. Native AOT does not support loading additional managed assemblies with `Assembly.LoadFrom`; the dynamic loading example below is for JIT-based applications only.

Every assembly that uses the FactoryGenerator source generator automatically gets a ```ContainerEntryPoint``` class with a ```[ModuleInitializer]``` that registers a container factory in the global ```ContainerRegistry```. The chaining model looks like this:

```
BaseContainer → Plugin1Container(base) → Plugin2Container(plugin1) → ... → FinalContainer
```

Each plugin container wraps the previous one. Resolution walks up the chain, so a plugin can override types from the base, and the final (outermost) container sees everything.

Consider a host application with two plugin assemblies:

```mermaid
  graph TD;
      Host-->PluginA;
      Host-->PluginB;
      PluginA-->SharedLib;
      PluginB-->SharedLib;
```

Here, _SharedLib_ references **FactoryGenerator.Attributes** and defines shared interfaces, while _PluginA_ and _PluginB_ each reference **FactoryGenerator** (the source generator) and provide their own ```[Inject]```ed implementations. The _Host_ creates the base container and loads the plugins.

A plugin assembly needs nothing special beyond the usual ```[Inject]``` attribute:
```csharp
using FactoryGenerator.Attributes;
using SharedLib;

namespace PluginA;
[Inject]
public class PluginAService : IPluginService
{
  public string Name => "Plugin A";
}
```
The source generator handles the rest. A ```ContainerEntryPoint``` with a ```[ModuleInitializer]``` is emitted automatically, registering _PluginA_'s container factory on assembly load.

In the host application, loading plugins and building the chain looks like this:
```csharp
using System.Reflection;
using System.Runtime.CompilerServices;
using FactoryGenerator;

namespace Host;
public class Program
{
  public static void Main(string[] args)
  {
    //Create the base container from the host assembly.
    var baseContainer = new Host.Generated.DependencyInjectionContainer();

    //Load and initialize each plugin so its generated factory is registered.
    foreach (var path in new[] { "plugins/PluginA.dll", "plugins/PluginB.dll" })
    {
      var assembly = Assembly.LoadFrom(path);
      RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
    }

    //Build the chained container (ordered by registration priority, then load order).
    var container = ContainerRegistry.BuildChain(baseContainer);

    //Resolve from the final container — sees all host + plugin registrations.
    var services = container.Resolve<IEnumerable<IPluginService>>();
    foreach (var service in services)
    {
      Console.WriteLine(service.Name);
    }
  }
}
```

If you need precise control over which plugins are chained and in what order, you can pass an explicit list of assembly names:
```csharp
var container = ContainerRegistry.BuildChain(baseContainer, new[]
{
  "PluginA",
  "PluginB"
});
```
Plugins are chained in the specified order. An ```InvalidOperationException``` is thrown if a named assembly hasn't been loaded yet.

Alternatively, plugins can be registered with a priority for automatic ordering. Lower priority values are applied first (closer to the base):
```csharp
ContainerRegistry.Register("MyPlugin", ContainerEntryPoint.Create, priority: 10);
```

This `ContainerRegistry` priority is separate from `[assembly: InjectionPriority(...)]`: it only determines **where a plugin container is inserted in the runtime chain**, not which competing implementation inside a generated container wins for a service.

**Note**
Container registration and chaining do not require reflection. Each generated ```ContainerEntryPoint.Create``` directly instantiates the concrete generated container without ```Activator.CreateInstance``` or type scanning.
