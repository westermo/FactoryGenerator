using FactoryGenerator.Attributes;
using Plugins.Contracts;

namespace Plugins.GreetingPlugin;

[Inject]
public sealed class PluginGreeting(IGreetingContext context) : IGreeting
{
    public string GetMessage() => $"Hello from the plugin, {context.Audience}!";
}
