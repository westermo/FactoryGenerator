using FactoryGenerator.Attributes;
using NativeAotPlugins.Contracts;

namespace NativeAotPlugins.NativeGreetingPlugin;

[Inject]
public sealed class NativeGreeting(IGreetingContext context) : IGreeting
{
    public string GetMessage() => $"Hello from a native plugin DLL, {context.Audience}!";
}

// Deliberately not injected: the generated container takes it as a constructor argument.
internal sealed class HostGreetingContext(string audience) : IGreetingContext
{
    public string Audience { get; } = audience;
}
