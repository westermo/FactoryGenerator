using FactoryGenerator.Attributes;
using Plugins.Contracts;

namespace Plugins.HostServices;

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
