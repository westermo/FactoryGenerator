using FactoryGenerator.Attributes;
using NativeAotPlugins.Contracts;

namespace NativeAotPlugins.GreetingPlugin;

[Inject]
public sealed class PluginGreeting(IGreetingContext context) : IGreeting
{
    public string GetMessage() => $"Hello from the plugin, {context.Audience}!";
}
