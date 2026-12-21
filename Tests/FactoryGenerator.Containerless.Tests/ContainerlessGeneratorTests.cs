using Shouldly;

namespace FactoryGenerator.Containerless.Tests;

public class ContainerlessGeneratorTests
{
    [Test]
    public void ObjectEntryPointDiagnosticExplainsObjectIsNotSupported()
    {
        var (runResult, _) = Harness.Run("""
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<object>]
            """);

        runResult.Results[0].Exception.ShouldBeNull();
        var diagnostic = runResult.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("FG006");
        diagnostic.GetMessage().ShouldContain("class other than object");
    }

    [Test]
    public void ResolveSharesSingletonsGivesEachConsumerItsOwnTransientAndDisposesInReverseOrder()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Entries { get; } = new();
            }

            public interface IApp
            {
                string Describe();
                int Count { get; set; }
                event EventHandler? Changed;
                T Echo<T>(T value) where T : class;
                bool TryGet(out string text);
            }

            public interface IClock;

            public interface IHelper
            {
                IClock Clock { get; }
            }

            [Inject, Singleton]
            public sealed class Clock : IClock, IDisposable
            {
                public void Dispose() => Log.Entries.Add("Clock");
            }

            [Inject]
            public sealed class Helper(IClock clock) : IHelper, IDisposable
            {
                public IClock Clock => clock;
                public void Dispose() => Log.Entries.Add("Helper");
            }

            [Inject]
            public sealed class App(IHelper first, IHelper second, IClock clock) : IApp, IAsyncDisposable
            {
                public string Describe() => $"{ReferenceEquals(first, second)}|{ReferenceEquals(first.Clock, clock)}|{ReferenceEquals(second.Clock, clock)}";
                public int Count { get; set; }
                public event EventHandler? Changed;
                public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
                public T Echo<T>(T value) where T : class => value;
                public bool TryGet(out string text)
                {
                    text = "ok";
                    return true;
                }

                public ValueTask DisposeAsync()
                {
                    Log.Entries.Add("App");
                    return default;
                }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var root = IApp.Resolve();
                    root.Count = 3;
                    var raised = 0;
                    root.Changed += (_, _) => raised++;
                    ((App)root.Value).Raise();
                    root.TryGet(out var text);
                    var description = $"{root.Describe()}|{root.Count}|{raised}|{root.Echo("echo")}|{text}|{root.Value is App}";
                    root.Dispose();
                    root.Dispose();
                    return description + "|" + string.Join(",", Log.Entries);
                }
            }
            """);

        assembly.Probe().ShouldBe("False|True|True|3|1|echo|ok|True|App,Helper,Helper,Clock");
    }

    [Test]
    public void RuntimeKeysSelectImplementationsAndOnlyWhatIsNeededIsConstructed()
    {
        var assembly = Harness.Load("""
            using System.Collections.Generic;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Built { get; } = new();
            }

            public interface IApp
            {
                string Name { get; }
            }

            public interface IStore
            {
                string Name { get; }
            }

            public interface IExpensive;

            [Inject, Singleton]
            public sealed class Expensive : IExpensive
            {
                public Expensive() => Log.Built.Add("Expensive");
            }

            [Inject]
            public sealed class MemoryStore : IStore
            {
                public string Name => "Memory";
            }

            [Inject, Boolean("UseDisk")]
            public sealed class DiskStore(IExpensive expensive) : IStore
            {
                public string Name => "Disk";
            }

            [Inject]
            public sealed class App(IStore store) : IApp
            {
                public string Name => store.Name;
            }

            public static class Probe
            {
                public static string Run(bool useDisk)
                {
                    Log.Built.Clear();
                    using var root = IApp.Resolve(useDisk);
                    return root.Name + ":" + string.Join(",", Log.Built);
                }
            }
            """);

        assembly.Probe(false).ShouldBe("Memory:");
        assembly.Probe(true).ShouldBe("Disk:Expensive");
    }

    [Test]
    public void CollectionsAreFixedArraysThatLeaveOutTheirCompositeAndHonourKeys()
    {
        var assembly = Harness.Load("""
            using System.Collections.Generic;
            using System.Linq;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp
            {
                string Run();
            }

            public interface IHandler
            {
                string Handle();
            }

            [Inject, Singleton]
            public sealed class First : IHandler
            {
                public string Handle() => "First";
            }

            [Inject]
            public sealed class Second : IHandler
            {
                public string Handle() => "Second";
            }

            [Inject, Boolean("Extra")]
            public sealed class Extra : IHandler
            {
                public string Handle() => "Extra";
            }

            [Inject, Self]
            public sealed class Composite(IEnumerable<IHandler> handlers) : IHandler
            {
                public IHandler[] Handlers { get; } = handlers.ToArray();
                public string Handle() => string.Join("+", Handlers.Select(handler => handler.Handle()).Order());
            }

            [Inject]
            public sealed class App(Composite composite, IHandler[] all, List<IHandler> list) : IApp
            {
                public string Run()
                {
                    var names = string.Join(",", all.Select(handler => handler.GetType().Name).Order());
                    var sharedFirst = ReferenceEquals(composite.Handlers.OfType<First>().Single(), all.OfType<First>().Single());
                    return $"{composite.Handle()}|{names}|{list.Count}|{sharedFirst}";
                }
            }

            public static class Probe
            {
                public static string Run(bool extra)
                {
                    using var root = IApp.Resolve(extra);
                    return root.Run();
                }
            }
            """);

        assembly.Probe(false).ShouldBe("First+Second|Composite,First,Second|3|True");
        assembly.Probe(true).ShouldBe("Extra+First+Second|Composite,Extra,First,Second|4|True");
    }

    [Test]
    public void ExternalValuesBecomeResolveParametersAndFactoryMembersAreUsed()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public sealed class Settings(string name)
            {
                public string Name => name;
            }

            public interface IGreeter
            {
                string Greet();
            }

            public interface IApp
            {
                string Run();
            }

            public sealed class Greeter(string name) : IGreeter
            {
                public string Greet() => "Hello " + name;
            }

            [Inject, Self, Singleton]
            public sealed class GreeterFactory(Settings settings)
            {
                [Inject]
                public IGreeter Create() => new Greeter(settings.Name);
            }

            [Inject]
            public sealed class App(IGreeter greeter) : IApp
            {
                public string Run() => greeter.Greet();
            }

            public static class Probe
            {
                public static string Run()
                {
                    using var root = IApp.Resolve(new Settings("World"));
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("Hello World");
    }

    [Test]
    public void OverridesReplaceAServiceForEveryConsumerAndSkipWhatOnlyItNeeded()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Built { get; } = new();
                public static List<string> Disposed { get; } = new();
            }

            public interface IApp
            {
                string Describe();
            }

            public interface IStore
            {
                string Name { get; }
            }

            public interface IClock;
            public interface IAudit;
            public interface IReporter;

            [Inject, Singleton]
            public sealed class Clock : IClock
            {
                public Clock() => Log.Built.Add("Clock");
            }

            [Inject]
            public sealed class Audit : IAudit
            {
                public Audit() => Log.Built.Add("Audit");
            }

            [Inject]
            public sealed class Store : IStore, IDisposable
            {
                public Store(IClock clock, IAudit audit) => Log.Built.Add("Store");
                public string Name => "Real";
                public void Dispose() => Log.Disposed.Add("Store");
            }

            public sealed class FakeStore : IStore, IDisposable
            {
                public string Name => "Fake";
                public void Dispose() => Log.Disposed.Add("Fake");
            }

            [Inject]
            public sealed class Reporter(IClock clock) : IReporter;

            [Inject]
            public sealed class App(IStore store, IReporter reporter, IStore again) : IApp
            {
                public string Describe() => $"{store.Name}|{ReferenceEquals(store, again)}";
            }

            public static class Probe
            {
                public static string Run(bool overrideStore)
                {
                    Log.Built.Clear();
                    Log.Disposed.Clear();
                    var root = IApp.Resolve(overrideStore ? new RootForIApp.Overrides { Store = new FakeStore() } : null);
                    var description = root.Describe();
                    root.Dispose();
                    return $"{description}:{string.Join(",", Log.Built)}:{string.Join(",", Log.Disposed)}";
                }
            }
            """);

        assembly.Probe(false).ShouldBe("Real|False:Clock,Audit,Store,Audit,Store:Store,Store");
        assembly.Probe(true).ShouldBe("Fake|True:Clock:");
    }

    [Test]
    public void FuncBuildsPerCallForTheCallerAndLazyBuildsOnceForTheWorld()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Built { get; } = new();
                public static List<string> Disposed { get; } = new();
            }

            public interface IApp
            {
                string Run();
            }

            public interface IWidget
            {
                int Id { get; }
            }

            public interface IClock;
            public interface IExpensive;

            [Inject, Singleton]
            public sealed class Clock : IClock
            {
                public Clock() => Log.Built.Add("Clock");
            }

            [Inject]
            public sealed class Widget : IWidget, IDisposable
            {
                private static int s_next;

                public Widget(IClock clock)
                {
                    Id = ++s_next;
                    Log.Built.Add("Widget");
                }

                public int Id { get; }
                public void Dispose() => Log.Disposed.Add("Widget" + Id);
            }

            [Inject, Singleton]
            public sealed class Expensive : IExpensive, IDisposable
            {
                public Expensive(IClock clock) => Log.Built.Add("Expensive");
                public void Dispose() => Log.Disposed.Add("Expensive");
            }

            [Inject]
            public sealed class App(IClock clock, Func<IWidget> widgets, Lazy<IExpensive> expensive, Lazy<IExpensive> sameExpensive, Lazy<IWidget> lazyWidget) : IApp
            {
                public string Run()
                {
                    var before = string.Join(",", Log.Built);
                    var first = widgets();
                    var second = widgets();
                    var shared = ReferenceEquals(expensive.Value, sameExpensive.Value);
                    _ = lazyWidget.Value;
                    _ = lazyWidget.Value;
                    return $"{before}|{first.Id != second.Id}|{shared}|{string.Join(",", Log.Built)}";
                }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var root = IApp.Resolve();
                    var result = root.Run();
                    root.Dispose();
                    return result + "|" + string.Join(",", Log.Disposed);
                }
            }
            """);

        assembly.Probe().ShouldBe("Clock|True|True|Clock,Widget,Widget,Expensive,Widget|Widget3,Expensive");
    }

    [Test]
    public void FeatureSwitchKeysAreReadFromAppContextInsteadOfResolveParameters()
    {
        const string source = """
            using System;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]
            [assembly: FeatureSwitch("Containerless.Tests.UseDisk")]

            namespace Sample;

            public interface IApp
            {
                string Name { get; }
            }

            public interface IStore
            {
                string Name { get; }
            }

            [Inject]
            public sealed class MemoryStore : IStore
            {
                public string Name => "Memory";
            }

            [Inject, Boolean("Containerless.Tests.UseDisk")]
            public sealed class DiskStore : IStore
            {
                public string Name => "Disk";
            }

            [Inject]
            public sealed class App(IStore store) : IApp
            {
                public string Name => store.Name;
            }

            public static class Probe
            {
                public static string Run(bool useDisk)
                {
                    AppContext.SetSwitch("Containerless.Tests.UseDisk", useDisk);
                    using var root = IApp.Resolve();
                    return root.Name;
                }
            }
            """;

        Harness.GeneratedSource(source).ShouldContain("""FeatureSwitchDefinition("Containerless.Tests.UseDisk")""");
        var assembly = Harness.Load(source);
        assembly.Probe(false).ShouldBe("Memory");
        assembly.Probe(true).ShouldBe("Disk");
    }

    [Test]
    public void MembersClashingWithTheRootAreImplementedExplicitly()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface INamed
            {
                string Name { get; }
            }

            public interface IApp : INamed
            {
                string Value { get; }
                new int Name { get; }
            }

            [Inject]
            public sealed class App : IApp
            {
                public string Value => "inner";
                public int Name => 42;
                string INamed.Name => "named";
            }

            public static class Probe
            {
                public static string Run()
                {
                    using var root = IApp.Resolve();
                    IApp app = root;
                    INamed named = root;
                    return $"{root.Value is App}|{app.Value}|{root.Name}|{named.Name}";
                }
            }
            """);

        assembly.Probe().ShouldBe("True|inner|42|named");
    }

    [Test]
    public void FuncWithArgumentsPassesThemToTheImplementationAndResolvesTheRest()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp
            {
                string Run();
            }

            public interface IClock
            {
                string Now { get; }
            }

            public interface ITheme
            {
                string Name { get; }
            }

            public interface IGreeter
            {
                string Greet();
            }

            public interface IWidget
            {
                int Id { get; }
            }

            [Inject, Singleton]
            public sealed class Clock : IClock
            {
                public string Now => "noon";
            }

            [Inject]
            public sealed class DefaultTheme : ITheme
            {
                public string Name => "default";
            }

            [Inject]
            public sealed class Greeter(string name, IClock clock, ITheme theme, string greeting) : IGreeter
            {
                public string Greet() => $"{greeting} {name} at {clock.Now} ({theme.Name})";
            }

            [Inject, Boolean("Loud")]
            public sealed class LoudGreeter(string name, string greeting, ITheme theme) : IGreeter
            {
                public string Greet() => $"{greeting.ToUpperInvariant()} {name.ToUpperInvariant()} ({theme.Name})";
            }

            [Inject]
            public sealed class Widget(int id, IClock clock) : IWidget
            {
                public int Id => id;
            }

            [Inject]
            public sealed class App(Func<string, string, IGreeter> greeters, Func<int, IWidget> widgets) : IApp
            {
                public string Run()
                {
                    var first = widgets(1);
                    var second = widgets(2);
                    return $"{greeters("Ada", "Hello").Greet()}|{greeters("Bob", "Hi").Greet()}|{first.Id},{second.Id}";
                }
            }

            public static class Probe
            {
                public static string Run(bool loud)
                {
                    using var root = IApp.Resolve(loud);
                    return root.Run();
                }
            }
            """);

        assembly.Probe(false).ShouldBe("Hello Ada at noon (default)|Hi Bob at noon (default)|1,2");
        assembly.Probe(true).ShouldBe("HELLO ADA (default)|HI BOB (default)|1,2");
    }

    [Test]
    public void FuncArgumentsShadowServicesOfTheSameType()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp
            {
                string Run();
            }

            public interface ITheme
            {
                string Name { get; }
            }

            public interface IPanel
            {
                string Theme { get; }
            }

            [Inject]
            public sealed class DefaultTheme : ITheme
            {
                public string Name => "default";
            }

            public sealed class CustomTheme(string name) : ITheme
            {
                public string Name => name;
            }

            [Inject]
            public sealed class Panel(ITheme theme) : IPanel
            {
                public string Theme => theme.Name;
            }

            [Inject]
            public sealed class App(Func<ITheme, IPanel> panels, IPanel panel) : IApp
            {
                public string Run() => $"{panels(new CustomTheme("custom")).Theme}|{panel.Theme}";
            }

            public static class Probe
            {
                public static string Run()
                {
                    using var root = IApp.Resolve();
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("custom|default");
    }

    [Test]
    public void ClassEntryPointsAreHeldByTheRootWhichConvertsToThemAndDisposesTheWorld()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.App>]
            [assembly: EntryPoint<Sample.Application>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Entries { get; } = new();
            }

            public abstract class Application
            {
                public string Name { get; set; } = "application";
            }

            public interface IClock;

            [Inject, Singleton]
            public sealed class Clock : IClock, IDisposable
            {
                public void Dispose() => Log.Entries.Add("Clock");
            }

            [Inject, Self, As<Application>]
            public sealed class App(IClock clock) : Application, IDisposable
            {
                public IClock Clock => clock;
                public void Dispose() => Log.Entries.Add("App");
            }

            public static class Probe
            {
                public static string Run()
                {
                    string description;
                    using (var root = App.Resolve())
                    {
                        App app = root;
                        description = $"{ReferenceEquals(app, root.Value)}|{app.Name}|{app.Clock is Clock}";
                    }

                    using (var root = Application.Resolve())
                        description += $"|{root.Value is App}";

                    return description + "|" + string.Join(",", Log.Entries);
                }
            }
            """);

        assembly.Probe().ShouldBe("True|application|True|True|App,Clock,App,Clock");
    }

    [Test]
    public void GenericServiceMapsAreSharedByTheWorldAndResolveEntriesOnEveryLookup()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp
            {
                string Run();
            }

            public interface IKey;
            public interface IHandler
            {
                string Name { get; }
            }

            public interface IHandler<T> : IHandler where T : IKey;
            public sealed class Alpha : IKey;
            public sealed class Beta : IKey;
            public sealed class Gamma : IKey;
            public sealed class Unmapped : IKey;

            [Inject]
            public sealed class AlphaHandler : IHandler<Alpha>
            {
                public string Name => "alpha";
            }

            [Inject, Singleton]
            public sealed class BetaHandler : IHandler<Beta>
            {
                public string Name => "beta";
            }

            [Inject, Boolean("UseGamma")]
            public sealed class GammaHandler : IHandler<Gamma>
            {
                public string Name => "gamma";
            }

            public sealed class FakeAlpha : IHandler<Alpha>
            {
                public string Name => "fake";
            }

            public interface IRouter
            {
                IMap<IKey, IHandler> Map { get; }
                IHandler<Beta> Beta { get; }
            }

            [Inject]
            public sealed class Router(IMap<IKey, IHandler> map, IHandler<Beta> beta) : IRouter
            {
                public IMap<IKey, IHandler> Map => map;
                public IHandler<Beta> Beta => beta;
            }

            [Inject]
            public sealed class App(IRouter router, IMap<IKey, IHandler> map, Lazy<IMap<IKey, object>> objects) : IApp
            {
                public string Run() => string.Join("|",
                    ReferenceEquals(router.Map, map),
                    ReferenceEquals(map.Get(new Alpha()), map.Get<Alpha>()),
                    ReferenceEquals(map.Get(new Beta()), map.Get<Beta>()) && ReferenceEquals(map.Get<Beta>(), router.Beta),
                    map.Get<Alpha>().Name,
                    map.GetOrDefault(new Gamma())?.Name ?? "null",
                    map.GetOrDefault<Unmapped>()?.Name ?? "null",
                    Throws(() => map.Get(new Unmapped())),
                    Throws(() => map.Get<Gamma>()),
                    ((IHandler)objects.Value.Get(new Beta())).Name);

                private static string Throws(Func<IHandler> lookup)
                {
                    try
                    {
                        return lookup().Name;
                    }
                    catch (InvalidOperationException)
                    {
                        return "throws";
                    }
                }
            }

            public static class Probe
            {
                public static string Run(bool useGamma, bool overrideAlpha)
                {
                    using var root = IApp.Resolve(useGamma, overrideAlpha ? new() { Handler_Alpha = new FakeAlpha() } : null);
                    return root.Run();
                }
            }
            """);

        assembly.Probe(false, false).ShouldBe("True|False|True|alpha|null|null|throws|throws|beta");
        assembly.Probe(true, false).ShouldBe("True|False|True|alpha|gamma|null|throws|gamma|beta");
        assembly.Probe(false, true).ShouldBe("True|True|True|fake|null|null|throws|throws|beta");
    }

    [Test]
    public void MapOnlySingletonsAreLazyWorldOwnedAndTransientsAreCallerOwned()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Built { get; } = new();
                public static List<string> Disposed { get; } = new();
            }

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler { }
            public interface IHandler<T> : IHandler where T : IKey;
            public sealed class Alpha : IKey;
            public sealed class Beta : IKey;

            [Inject, Singleton]
            public sealed class AlphaHandler : IHandler<Alpha>, IDisposable
            {
                public AlphaHandler() => Log.Built.Add("alpha");
                public void Dispose() => Log.Disposed.Add("alpha");
            }

            [Inject]
            public sealed class BetaHandler : IHandler<Beta>, IDisposable
            {
                public BetaHandler() => Log.Built.Add("beta");
                public void Dispose() => Log.Disposed.Add("beta");
            }

            [Inject]
            public sealed class App(IMap<IKey, IHandler> map, Func<IMap<IKey, IHandler>> mapFactory) : IApp
            {
                public string Run()
                {
                    var before = string.Join(",", Log.Built);
                    var sameMap = ReferenceEquals(map, mapFactory());
                    var firstAlpha = map.Get<Alpha>();
                    var secondAlpha = map.Get<Alpha>();
                    var firstBeta = (IDisposable)map.Get<Beta>();
                    var secondBeta = (IDisposable)map.Get<Beta>();
                    var afterLookups = string.Join(",", Log.Built);
                    firstBeta.Dispose();
                    secondBeta.Dispose();
                    return $"{before}|{afterLookups}|{sameMap}|{ReferenceEquals(firstAlpha, secondAlpha)}";
                }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var root = IApp.Resolve();
                    var result = root.Run();
                    var beforeRootDisposal = string.Join(",", Log.Disposed);
                    root.Dispose();
                    return $"{result}|{beforeRootDisposal}|{string.Join(",", Log.Disposed)}";
                }
            }
            """);

        assembly.Probe().ShouldBe("|alpha,beta,beta|True|True|beta,beta|beta,beta,alpha");
    }

    [Test]
    public void MapSingletonOverrideDoesNotConstructTheOverriddenImplementation()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Entries { get; } = new();
            }

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler { string Name { get; } }
            public interface IHandler<T> : IHandler where T : IKey;
            public sealed class Beta : IKey;

            [Inject]
            public sealed class Bomb
            {
                public Bomb() => throw new InvalidOperationException("The overridden dependency was constructed.");
            }

            [Inject, Singleton]
            public sealed class BetaHandler(Bomb bomb) : IHandler<Beta>, IDisposable
            {
                public string Name => "real";
                public void Dispose() => Log.Entries.Add("real disposed");
            }

            public sealed class FakeBeta : IHandler<Beta>
            {
                public string Name => "fake";
                public void Dispose() => Log.Entries.Add("fake disposed");
            }

            [Inject]
            public sealed class App(IHandler<Beta> beta, IMap<IKey, IHandler> map) : IApp
            {
                public string Run() =>
                    $"{beta.Name}|{map.Get<Beta>().Name}|{map.Get<Beta>().Name}|{string.Join(",", Log.Entries)}";
            }

            public static class Probe
            {
                public static string Run()
                {
                    var root = IApp.Resolve(new() { Handler_Beta = new FakeBeta() });
                    var result = root.Run();
                    root.Dispose();
                    return $"{result}|{string.Join(",", Log.Entries)}";
                }
            }
            """);

        assembly.Probe().ShouldBe("fake|fake|fake||");
    }

    [Test]
    public void MapAvailabilityTracksFeatureSwitchChangesOnEveryLookup()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]
            [assembly: FeatureSwitch("Containerless.Tests.MapFeature")]

            namespace Sample;

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler<T> where T : IKey { string Name { get; } }
            public sealed class Alpha : IKey;

            [Inject, Boolean("Containerless.Tests.MapFeature")]
            public sealed class AlphaHandler : IHandler<Alpha>
            {
                public string Name => "alpha";
            }

            [Inject]
            public sealed class App(IMap<IKey, object> map) : IApp
            {
                public string Run()
                {
                    var disabled = map.GetOrDefault<Alpha>() is null;
                    AppContext.SetSwitch("Containerless.Tests.MapFeature", true);
                    var enabled = map.GetOrDefault<Alpha>() is not null;
                    AppContext.SetSwitch("Containerless.Tests.MapFeature", false);
                    var disabledAgain = map.GetOrDefault<Alpha>() is null;
                    return $"{disabled}|{enabled}|{disabledAgain}";
                }
            }

            public static class Probe
            {
                public static string Run()
                {
                    AppContext.SetSwitch("Containerless.Tests.MapFeature", false);
                    using var root = IApp.Resolve();
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("True|True|True");
    }

    [Test]
    public void GatedMapEntryCanBeResolvedThroughAnOverrideWhileItsKeyIsFalse()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler<T> where T : IKey { string Name { get; } }
            public sealed class Alpha : IKey;

            [Inject, Boolean("UseAlpha")]
            public sealed class AlphaHandler : IHandler<Alpha>
            {
                public string Name => throw new InvalidOperationException("The gated implementation was constructed.");
            }

            public sealed class FakeAlpha : IHandler<Alpha>
            {
                public string Name => "fake";
            }

            [Inject]
            public sealed class App(IMap<IKey, object> map) : IApp
            {
                public string Run() => map.GetOrDefault<Alpha>() is IHandler<Alpha> handler ? handler.Name : "null";
            }

            public static class Probe
            {
                public static string Run()
                {
                    using var root = IApp.Resolve(false, new() { Handler_Alpha = new FakeAlpha() });
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("fake");
    }

    [Test]
    public void GenericMapsUseQualifiedTypesAndUniqueGeneratedNames()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace A.B
            {
                public interface IKey;
                public sealed class Key : IKey;
            }

            namespace A_B
            {
                public interface IKey;
                public sealed class Key : IKey;
            }

            namespace Sample
            {
                public sealed class FactoryGenerator;

                public interface IApp
                {
                    string Run();
                }

                public interface IHandler
                {
                    string Name { get; }
                }

                public interface IHandler<T> : IHandler;

                [Inject]
                public sealed class NestedHandler : IHandler<A.B.Key>
                {
                    public string Name => "nested";
                }

                [Inject]
                public sealed class UnderscoredHandler : IHandler<A_B.Key>
                {
                    public string Name => "underscored";
                }

                [Inject]
                public sealed class ArrayHandler : IHandler<int[]>
                {
                    public string Name => "array";
                }

                [Inject]
                public sealed class IntHandler : IHandler<int>
                {
                    public string Name => "int";
                }

                [Inject]
                public sealed class MapHandler : IHandler<global::FactoryGenerator.IMap<int, object>>
                {
                    public string Name => "map";
                }

                [Inject]
                public sealed class NativeIntHandler : IHandler<nint>
                {
                    public string Name => "native";
                }

                [Inject]
                public sealed class App(
                    global::FactoryGenerator.IMap<A.B.IKey, IHandler> nested,
                    global::FactoryGenerator.IMap<A_B.IKey, IHandler> underscored,
                    global::FactoryGenerator.IMap<object, IHandler> all,
                    global::FactoryGenerator.IMap<global::FactoryGenerator.IMap<int, object>, IHandler> maps,
                    global::FactoryGenerator.IMap<int, object> integers,
                    global::FactoryGenerator.IMap<nint, dynamic> native) : IApp
                {
                    public string Run() => string.Join("|",
                        nested.Get(new A.B.Key()).Name,
                        underscored.Get(new A_B.Key()).Name,
                        all.Get(new A.B.Key()).Name,
                        all.Get(new A_B.Key()).Name,
                        all.Get(new int[] { 1 }).Name,
                        maps.Get<global::FactoryGenerator.IMap<int, object>>().Name,
                        ((IHandler)integers.Get<int>()).Name,
                        native.Get<nint>().Name);
                }

                public static class Probe
                {
                    public static string Run()
                    {
                        using var root = IApp.Resolve();
                        return root.Run();
                    }
                }
            }
            """);

        assembly.Probe().ShouldBe("nested|underscored|nested|underscored|array|map|int|native");
    }

    [Test]
    public void MapImplementationsDoNotShadowUserMapTypesWhenEarlierMapIsUnavailable()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace A.B
            {
                public interface IKey;
                public sealed class Key : IKey;
            }

            namespace A_B
            {
                public interface IKey;
                public sealed class Key : IKey;
            }

            namespace Sample
            {
                public interface IApp { string Run(); }
                public interface IHandler { string Name { get; } }
                public interface IHandler<T> : IHandler;

                [Inject]
                public sealed class FirstHandler : IHandler<A.B.Key>
                {
                    public string Name => "first";
                }

                [Inject]
                public sealed class SecondHandler : IHandler<A_B.Key>
                {
                    public string Name => "second";
                }

                [Inject, Boolean("UseAlternate")]
                public sealed class Alternate(global::FactoryGenerator.IMap<A.B.IKey, IHandler> map) : IApp
                {
                    public string Run() => map.Get(new A.B.Key()).Name;
                }

                [Inject]
                public sealed class Map0(global::FactoryGenerator.IMap<A_B.IKey, IHandler> map) : IApp
                {
                    public string Run() => map.Get(new A_B.Key()).Name;
                }

                public sealed class FactoryGenerator;

                public static class Probe
                {
                    public static string Run()
                    {
                        using var root = IApp.Resolve(false);
                        return root.Run();
                    }
                }
            }
            """);

        assembly.Probe().ShouldBe("second");
    }

    [Test]
    public void MapFactoryConstructsSharedDependenciesAfterAnOverriddenConsumerIsSkipped()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Built { get; } = new();
                public static List<string> Disposed { get; } = new();
            }

            public interface IApp { string Run(); }
            public interface IConsumer;
            public interface IClock { string Name { get; } }
            public interface IKey;
            public interface IHandler { string Name { get; } }
            public interface IHandler<T> : IHandler where T : IKey;
            public sealed class Key : IKey;

            [Inject, Singleton]
            public sealed class Clock : IClock, IDisposable
            {
                public string Name => "clock";
                public Clock() => Log.Built.Add("Clock");
                public void Dispose() => Log.Disposed.Add("Clock");
            }

            [Inject]
            public sealed class Consumer(IClock clock) : IConsumer;

            public sealed class FakeConsumer : IConsumer;

            [Inject]
            public sealed class Handler : IHandler<Key>
            {
                private readonly IClock m_clock;

                public Handler(IClock clock)
                {
                    m_clock = clock;
                    Log.Built.Add("Handler");
                }

                public string Name => m_clock.Name;
            }

            [Inject]
            public sealed class App(IConsumer consumer, IMap<IKey, IHandler> map) : IApp
            {
                public string Run() => map.Get<Key>().Name;
            }

            public static class Probe
            {
                public static string Run()
                {
                    var root = IApp.Resolve(overrides: new() { Consumer = new FakeConsumer() });
                    var beforeLookup = string.Join(",", Log.Built);
                    var result = root.Run();
                    var beforeDisposal = string.Join(",", Log.Disposed);
                    root.Dispose();
                    return $"{beforeLookup}|{result}|{string.Join(",", Log.Built)}|{beforeDisposal}|{string.Join(",", Log.Disposed)}";
                }
            }
            """);

        assembly.Probe().ShouldBe("|clock|Clock,Handler||Clock");
    }

    [Test]
    public void SharedMapServiceBranchesFollowFeatureSwitchChanges()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]
            [assembly: FeatureSwitch("Containerless.Tests.SharedMapBranch")]

            namespace Sample;

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler { string Name { get; } }
            public interface IHandler<T> : IHandler where T : IKey;
            public sealed class Key : IKey;

            [Inject, Singleton]
            public sealed class FallbackHandler : IHandler<Key>
            {
                public string Name => "fallback";
            }

            [Inject, Singleton, Boolean("Containerless.Tests.SharedMapBranch")]
            public sealed class SwitchHandler : IHandler<Key>
            {
                public string Name => "switch";
            }

            [Inject]
            public sealed class App(IHandler<Key> direct, IMap<IKey, IHandler> map) : IApp
            {
                public string Run()
                {
                    AppContext.SetSwitch("Containerless.Tests.SharedMapBranch", true);
                    var enabled = map.Get<Key>().Name;
                    AppContext.SetSwitch("Containerless.Tests.SharedMapBranch", false);
                    var disabled = map.Get<Key>().Name;
                    return $"{direct.Name}|{enabled}|{disabled}";
                }
            }

            public static class Probe
            {
                public static string Run()
                {
                    AppContext.SetSwitch("Containerless.Tests.SharedMapBranch", false);
                    using var root = IApp.Resolve();
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("fallback|switch|fallback");
    }

    [Test]
    public void DeferredFactoryDependenciesDoNotInheritTheAppFeatureSwitch()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]
            [assembly: FeatureSwitch("Containerless.Tests.DeferredApp")]

            namespace Sample;

            public interface IApp { string Run(); }
            public interface IWidget { string Name { get; } }

            [Inject]
            public sealed class Widget : IWidget
            {
                public string Name => "widget";
            }

            [Inject, Boolean("Containerless.Tests.DeferredApp")]
            public sealed class App(Func<IWidget> widgets) : IApp
            {
                public string Run()
                {
                    AppContext.SetSwitch("Containerless.Tests.DeferredApp", false);
                    return widgets().Name;
                }
            }

            public static class Probe
            {
                public static string Run()
                {
                    AppContext.SetSwitch("Containerless.Tests.DeferredApp", true);
                    using var root = IApp.Resolve();
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("widget");
    }

    [Test]
    public void DynamicMapEntriesUseRuntimeObjectTypesAndEscapedDynamicTypesRemainQualified()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Escaped
            {
                public sealed class @dynamic;
            }

            namespace Sample
            {
                public interface IApp { string Run(); }
                public interface IHandler { string Name { get; } }
                public interface IHandler<T> : IHandler;

                [Inject]
                public sealed class DynamicHandler : IHandler<object>
                {
                    public string Name => "dynamic";
                }

                [Inject, Self]
                public sealed class DynamicHandlerFactory
                {
                    [Inject]
                    public IHandler<dynamic> Create() => new DynamicHandler();
                }

                [Inject]
                public sealed class EscapedDynamicHandler : IHandler<Escaped.@dynamic>
                {
                    public string Name => "escaped";
                }

                [Inject]
                public sealed class App(IMap<dynamic, IHandler> map) : IApp
                {
                    public string Run() => $"{map.Get<dynamic>().Name}|{map.Get<Escaped.@dynamic>().Name}";
                }

                public static class Probe
                {
                    public static string Run()
                    {
                        using var root = IApp.Resolve();
                        return root.Run();
                    }
                }
            }
            """);

        assembly.Probe().ShouldBe("dynamic|escaped");
    }

    [Test]
    public void GlobalGenericEntryPointIsQualifiedWithoutRewrappingItsAlias()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<IApp<int>>]

            public interface IApp<T> { string Run(); }

            [Inject]
            public sealed class App : IApp<int>
            {
                public string Run() => "ok";
            }

            namespace Sample
            {
                public static class Probe
                {
                    public static string Run()
                    {
                        using var root = global::IApp<int>.Resolve();
                        return root.Run();
                    }
                }
            }
            """);

        assembly.Probe().ShouldBe("ok");
    }

    [Test]
    public void MapHelpersDoNotConflictWithEntryPointForwarders()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp { string Map0(); }
            public interface IKey;
            public interface IHandler { string Name { get; } }
            public interface IHandler<T> : IHandler;
            public sealed class Key : IKey;

            [Inject]
            public sealed class Handler : IHandler<Key>
            {
                public string Name => "handler";
            }

            [Inject]
            public sealed class App(IMap<IKey, IHandler> map) : IApp
            {
                public string Map0() => map.Get<Key>().Name;
            }

            public static class Probe
            {
                public static string Run()
                {
                    using var root = IApp.Resolve();
                    return root.Map0();
                }
            }
            """);

        assembly.Probe().ShouldBe("handler");
    }

    [Test]
    public void GlobalUserMapTypeIsNotConfusedWithGeneratedMapHelpers()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<IApp>]

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler { string Name { get; } }
            public interface IHandler<T> : IHandler;
            public sealed class Key : IKey;

            [Inject]
            public sealed class Handler : IHandler<Key>
            {
                public string Name => "handler";
            }

            [Inject]
            public sealed class Map0(IMap<IKey, IHandler> map) : IApp
            {
                public string Run() => map.Get<Key>().Name;
            }

            namespace Sample
            {
                public static class Probe
                {
                    public static string Run()
                    {
                        using var root = global::IApp.Resolve();
                        return root.Run();
                    }
                }
            }
            """);

        assembly.Probe().ShouldBe("handler");
    }

    [Test]
    public void NestedMapsReserveDistinctGeneratedHelperNames()
    {
        var assembly = Harness.Load("""
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler { string Name { get; } }
            public interface IHandler<T> : IHandler where T : IKey;
            public interface ISecondaryKey;
            public interface ISecondaryHandler { string Name { get; } }
            public interface ISecondaryHandler<T> : ISecondaryHandler where T : ISecondaryKey;
            public sealed class Key : IKey;
            public sealed class SecondaryKey : ISecondaryKey;

            [Inject]
            public sealed class SecondaryHandler : ISecondaryHandler<SecondaryKey>
            {
                public string Name => "nested";
            }

            [Inject]
            public sealed class Handler(IMap<ISecondaryKey, ISecondaryHandler> nested) : IHandler<Key>
            {
                public string Name => nested.Get<SecondaryKey>().Name;
            }

            [Inject]
            public sealed class App(IMap<IKey, IHandler> map) : IApp
            {
                public string Run() => map.Get<Key>().Name;
            }

            public static class Probe
            {
                public static string Run()
                {
                    using var root = IApp.Resolve();
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("nested");
    }

    [Test]
    public void ExplicitLazyAndFuncMapRegistrationsTakePrecedenceOverInferredMaps()
    {
        var assembly = Harness.Load("""
            using System;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public interface IApp { string Run(); }
            public interface IKey;
            public interface IHandler { string Name { get; } }
            public interface IHandler<T> : IHandler where T : IKey;
            public sealed class Key : IKey;

            [Inject]
            public sealed class GeneratedHandler : IHandler<Key>
            {
                public string Name => "generated";
            }

            public sealed class ExplicitHandler : IHandler
            {
                public string Name => "explicit";
            }

            public sealed class ExplicitMap : IMap<IKey, IHandler>
            {
                public IHandler Get(IKey key) => new ExplicitHandler();
                public IHandler? GetOrDefault(IKey key) => new ExplicitHandler();
                public IHandler Get<T>() where T : IKey => new ExplicitHandler();
                public IHandler? GetOrDefault<T>() where T : IKey => new ExplicitHandler();
            }

            [Inject, Self]
            public sealed class Registrations
            {
                [Inject]
                public Lazy<IMap<IKey, IHandler>> CreateLazy() => new(() => new ExplicitMap());

                [Inject]
                public Func<IMap<IKey, IHandler>> CreateFactory() => () => new ExplicitMap();
            }

            [Inject]
            public sealed class App(
                IMap<IKey, IHandler> map,
                Lazy<IMap<IKey, IHandler>> lazyMap,
                Func<IMap<IKey, IHandler>> mapFactory) : IApp
            {
                public string Run() => $"{map.Get<Key>().Name}|{lazyMap.Value.Get<Key>().Name}|{mapFactory().Get<Key>().Name}";
            }

            public static class Probe
            {
                public static string Run()
                {
                    using var root = IApp.Resolve();
                    return root.Run();
                }
            }
            """);

        assembly.Probe().ShouldBe("generated|explicit|explicit");
    }

    [Test]
    public void SharedDisposableSingletonIsDisposedAfterItsEagerConsumer()
    {
        var assembly = Harness.Load("""
            using System;
            using System.Collections.Generic;
            using FactoryGenerator;
            using FactoryGenerator.Attributes;

            [assembly: EntryPoint<Sample.IApp>]

            namespace Sample;

            public static class Log
            {
                public static List<string> Disposed { get; } = new();
            }

            public interface IApp { void Run(); }
            public interface IClock;
            public interface IConsumer;
            public interface IKey;
            public interface IHandler;
            public interface IHandler<T> : IHandler where T : IKey;
            public sealed class Key : IKey;

            [Inject, Singleton]
            public sealed class Clock : IClock, IDisposable
            {
                public void Dispose() => Log.Disposed.Add("Clock");
            }

            [Inject]
            public sealed class Consumer(IClock clock) : IConsumer, IDisposable
            {
                public void Dispose() => Log.Disposed.Add("Consumer");
            }

            [Inject]
            public sealed class Handler(IClock clock) : IHandler<Key>;

            [Inject]
            public sealed class App(IConsumer consumer, IMap<IKey, IHandler> map) : IApp
            {
                public void Run() => map.Get<Key>();
            }

            public static class Probe
            {
                public static string Run()
                {
                    var root = IApp.Resolve();
                    root.Run();
                    root.Dispose();
                    return string.Join(",", Log.Disposed);
                }
            }
            """);

        assembly.Probe().ShouldBe("Consumer,Clock");
    }

    [Test]
    [Arguments("CycleThroughServices")]
    [Arguments("CycleThroughCollection")]
    [Arguments("EntryPointIsAStruct")]
    [Arguments("ClassEntryPointNotInjectedAsItself")]
    [Arguments("EntryPointWithoutImplementation")]
    [Arguments("ContainerDependency")]
    [Arguments("UnusedFuncArgument")]
    [Arguments("UnusedFuncArgumentInKeyedImplementation")]
    [Arguments("FuncArgumentsForSingleton")]
    [Arguments("AmbiguousMap")]
    [Arguments("CycleThroughMap")]
    public void InvalidWorldsAreReportedAtCompileTime(string scenario)
    {
        var (body, expected) = scenario switch
        {
            "CycleThroughServices" => ("""
                [assembly: EntryPoint<Sample.IA>]
                namespace Sample;
                public interface IA;
                public interface IB;
                [Inject] public sealed class A(IB b) : IA;
                [Inject] public sealed class B(IA a) : IB;
                """, "FG003"),
            "CycleThroughCollection" => ("""
                using System.Collections.Generic;
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                public interface IHandler;
                [Inject] public sealed class App(IEnumerable<IHandler> handlers) : IApp;
                [Inject] public sealed class Handler(IApp app) : IHandler;
                """, "FG003"),
            "EntryPointIsAStruct" => ("""
                [assembly: EntryPoint<Sample.App>]
                namespace Sample;
                [Inject, Self] public struct App;
                """, "FG006"),
            "ClassEntryPointNotInjectedAsItself" => ("""
                [assembly: EntryPoint<Sample.App>]
                namespace Sample;
                public interface IApp;
                [Inject] public sealed class App : IApp;
                """, "FG007"),
            "EntryPointWithoutImplementation" => ("""
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                """, "FG007"),
            "ContainerDependency" => ("""
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                [Inject] public sealed class App(FactoryGenerator.IContainer container) : IApp;
                """, "FG009"),
            "UnusedFuncArgument" => ("""
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                public interface IWidget;
                [Inject] public sealed class Widget(string name) : IWidget;
                [Inject] public sealed class App(System.Func<string, int, IWidget> widgets) : IApp;
                """, "FG010"),
            "UnusedFuncArgumentInKeyedImplementation" => ("""
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                public interface IWidget;
                [Inject] public sealed class Widget(string name) : IWidget;
                [Inject, Boolean("Plain")] public sealed class PlainWidget : IWidget;
                [Inject] public sealed class App(System.Func<string, IWidget> widgets) : IApp;
                """, "FG010"),
            "FuncArgumentsForSingleton" => ("""
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                public interface IWidget;
                [Inject, Singleton] public sealed class Widget(string name) : IWidget;
                [Inject] public sealed class App(System.Func<string, IWidget> widgets) : IApp;
                """, "FG010"),
            "AmbiguousMap" => ("""
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                public interface IKey;
                public interface IBase;
                public interface IFirst<T> : IBase where T : IKey;
                public interface ISecond<T> : IBase where T : IKey;
                public sealed class Alpha : IKey;
                [Inject] public sealed class First : IFirst<Alpha>;
                [Inject] public sealed class Second : ISecond<Alpha>;
                [Inject] public sealed class App(FactoryGenerator.IMap<IKey, IBase> map) : IApp;
                """, "FG005"),
            "CycleThroughMap" => ("""
                [assembly: EntryPoint<Sample.IApp>]
                namespace Sample;
                public interface IApp;
                public interface IKey;
                public interface IHandler<T> where T : IKey;
                public sealed class Alpha : IKey;
                [Inject] public sealed class AlphaHandler(FactoryGenerator.IMap<IKey, object> map) : IHandler<Alpha>;
                [Inject] public sealed class App(FactoryGenerator.IMap<IKey, object> map) : IApp;
                """, "FG003"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        Harness.DiagnosticIds("using FactoryGenerator.Attributes;\n" + body).ShouldBe([expected]);
    }
}
