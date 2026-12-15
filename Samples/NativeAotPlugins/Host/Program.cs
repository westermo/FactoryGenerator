using FactoryGenerator;
using HostServices.Generated;
using NativeAotPlugins.Contracts;
using NativeAotPlugins.Host;
using PluginEntryPoint = GreetingPlugin.Generated.ContainerEntryPoint;

using var baseContainer = new DependencyInjectionContainer();
switch (args)
{
    case []:
        Console.WriteLine(baseContainer.Resolve<IGreeting>().GetMessage());
        return 0;

    case ["--plugin"]:
    {
        using var container = ContainerRegistry.BuildChain(baseContainer, [PluginEntryPoint.AssemblyName]);
        Console.WriteLine(container.Resolve<IGreeting>().GetMessage());
        return 0;
    }

    case ["--plugin-dir", var directory]:
    {
        if (!Directory.Exists(directory))
        {
            Console.Error.WriteLine($"Plugin directory '{directory}' does not exist.");
            return 1;
        }

        var plugins = NativePlugin.LoadAll(directory);
        if (plugins.Count == 0)
        {
            Console.Error.WriteLine($"No native plugins found in '{directory}'.");
            return 1;
        }

        var audience = baseContainer.Resolve<IGreetingContext>().Audience;
        foreach (var plugin in plugins)
            Console.WriteLine(plugin.Greet(audience));
        return 0;
    }

    default:
        Console.Error.WriteLine("Usage: NativeAotPlugins [--plugin | --plugin-dir <directory>]");
        return 2;
}
