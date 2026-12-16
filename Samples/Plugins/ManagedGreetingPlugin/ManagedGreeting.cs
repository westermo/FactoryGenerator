using FactoryGenerator.Attributes;
using Plugins.Contracts;

namespace Plugins.ManagedGreetingPlugin;

[Inject]
public sealed class ManagedGreeting(IGreetingContext context) : IGreeting
{
    public string GetMessage() => $"Hello from a managed plugin DLL, {context.Audience}!";
}
