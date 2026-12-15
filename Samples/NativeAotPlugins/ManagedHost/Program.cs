using System.Reflection;
using System.Runtime.CompilerServices;
using FactoryGenerator;
using HostServices.Generated;
using NativeAotPlugins.Contracts;

using var baseContainer = new DependencyInjectionContainer();
switch (args)
{
    case []:
        Console.WriteLine(baseContainer.Resolve<IGreeting>().GetMessage());
        return 0;

    case ["--plugin-dir", var directory]:
    {
        if (!Directory.Exists(directory))
        {
            Console.Error.WriteLine($"Plugin directory '{directory}' does not exist.");
            return 1;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.Ordinal))
        {
            var assembly = Assembly.LoadFrom(Path.GetFullPath(path));
            // Module initializers run on first access to the module, not on load; run it now so the
            // plugin's generated ContainerEntryPoint registers itself.
            RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        }

        var hostAssembly = baseContainer.AssemblyName;
        var plugins = ContainerRegistry.RegisteredAssemblies.Where(name => name != hostAssembly).ToList();
        if (plugins.Count == 0)
        {
            Console.Error.WriteLine($"No FactoryGenerator plugins found in '{directory}'.");
            return 1;
        }

        using var container = ContainerRegistry.BuildChain(baseContainer, plugins);
        Console.WriteLine(container.Resolve<IGreeting>().GetMessage());
        return 0;
    }

    default:
        Console.Error.WriteLine("Usage: ManagedPlugins [--plugin-dir <directory>]");
        return 2;
}
