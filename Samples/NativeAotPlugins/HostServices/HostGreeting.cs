using FactoryGenerator.Attributes;
using NativeAotPlugins.Contracts;

namespace NativeAotPlugins.HostServices;

[Inject, Singleton]
public sealed class GreetingContext : IGreetingContext
{
    public string Audience => "FactoryGenerator";
}

[Inject]
public sealed class HostGreeting(IGreetingContext context) : IGreeting
{
    public string GetMessage() => $"Hello from the host, {context.Audience}!";
}
