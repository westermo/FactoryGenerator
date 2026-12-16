namespace Plugins.Contracts;

public interface IGreeting
{
    string GetMessage();
}

public interface IGreetingContext
{
    string Audience { get; }
}
