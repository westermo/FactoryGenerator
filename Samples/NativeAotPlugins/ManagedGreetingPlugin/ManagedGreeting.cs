using FactoryGenerator.Attributes;
using NativeAotPlugins.Contracts;

namespace NativeAotPlugins.ManagedGreetingPlugin;

[Inject]
public sealed class ManagedGreeting(IGreetingContext context) : IGreeting
{
    public string GetMessage() => $"Hello from a managed plugin DLL, {context.Audience}!";
}
