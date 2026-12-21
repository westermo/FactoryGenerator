using System;
using System.IO;
using System.Linq;
using FactoryGenerator;
using FactoryGenerator.Attributes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace FactoryGenerator.Tests;

public class GeneratorBehaviorTests
{
    [Test]
    public void GenericServiceMapsResolveByValueAndTypeWithoutLosingScope()
    {
        var assemblyName = "GenericMap" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator;
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;

namespace {{assemblyName}}
{
public interface IKey;
public interface IBase;
public interface IHandler<T> : IBase where T : IKey;
public sealed class Alpha : IKey;
public sealed class Beta : IKey;
public sealed class Unmapped : IKey;

[Inject, Scoped]
public sealed class AlphaHandler : IHandler<Alpha>;

[Inject, Singleton]
public sealed class BetaHandler : IHandler<Beta>;

[Inject, Self]
public sealed class Consumer(IMap<IKey, IBase> map)
{
    public IMap<IKey, IBase> Map { get; } = map;
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer")!;
        var consumerType = assembly.GetType($"{assemblyName}.Consumer")!;
        var mapType = typeof(IMap<,>).MakeGenericType(
            assembly.GetType($"{assemblyName}.IKey")!,
            assembly.GetType($"{assemblyName}.IBase")!);
        var getByValue = mapType.GetMethods().Single(method => method.Name == "Get" && !method.IsGenericMethod);
        var getOrDefaultByValue = mapType.GetMethods().Single(method => method.Name == "GetOrDefault" && !method.IsGenericMethod);
        var getByType = mapType.GetMethods().Single(method => method.Name == "Get" && method.IsGenericMethod);
        var getOrDefaultByType = mapType.GetMethods().Single(method => method.Name == "GetOrDefault" && method.IsGenericMethod);

        using var container = (IContainer)Activator.CreateInstance(containerType)!;
        var consumer = container.Resolve(consumerType);
        var map = consumerType.GetProperty("Map")!.GetValue(consumer)!;
        var alpha = Activator.CreateInstance(assembly.GetType($"{assemblyName}.Alpha")!)!;
        var beta = Activator.CreateInstance(assembly.GetType($"{assemblyName}.Beta")!)!;
        var unmapped = Activator.CreateInstance(assembly.GetType($"{assemblyName}.Unmapped")!)!;

        var alphaByValue = getByValue.Invoke(map, [alpha])!;
        getOrDefaultByValue.Invoke(map, [alpha]).ShouldBeSameAs(alphaByValue);
        getByType.MakeGenericMethod(alpha.GetType()).Invoke(map, null).ShouldBeSameAs(alphaByValue);
        getOrDefaultByType.MakeGenericMethod(unmapped.GetType()).Invoke(map, null).ShouldBeNull();
        getOrDefaultByValue.Invoke(map, [unmapped]).ShouldBeNull();
        Should.Throw<System.Reflection.TargetInvocationException>(() => getByValue.Invoke(map, [unmapped]))
            .InnerException.ShouldBeOfType<InvalidOperationException>();
        getByValue.Invoke(map, [beta]).ShouldBeOfType(assembly.GetType($"{assemblyName}.BetaHandler")!);
        container.Resolve(mapType).ShouldBeSameAs(map);
        consumerType.GetProperty("Map")!.GetValue(container.Resolve(consumerType)).ShouldBeSameAs(map);

        var scope = container.BeginLifetimeScope();
        try
        {
            var scopedConsumer = scope.Resolve(consumerType);
            var scopedMap = consumerType.GetProperty("Map")!.GetValue(scopedConsumer)!;
            scopedMap.ShouldNotBeSameAs(map);
            scope.Resolve(mapType).ShouldBeSameAs(scopedMap);
            var scopedAlpha = getByValue.Invoke(scopedMap, [alpha]);
            scopedAlpha.ShouldNotBeSameAs(alphaByValue);
            getByValue.Invoke(scopedMap, [alpha]).ShouldBeSameAs(scopedAlpha);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Test]
    public void GenericServiceMapsReportAmbiguousFamilies()
    {
        const string source = """
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace Sample
{
public interface IKey;
public interface IBase;
public interface IFirst<T> : IBase where T : IKey;
public interface ISecond<T> : IBase where T : IKey;
public sealed class Alpha : IKey;

[Inject]
public sealed class FirstHandler : IFirst<Alpha>;

[Inject]
public sealed class SecondHandler : ISecond<Alpha>;

[Inject, Self]
public sealed class Consumer(IMap<IKey, IBase> map);
}
""";

        var (runResult, _) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        var diagnostic = runResult.Results[0].Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("FG005");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain("Cannot infer which generic service family");
    }

    [Test]
    public void GenericServiceMapsReportAmbiguityWhenRequestedThroughLazy()
    {
        const string source = """
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace Sample
{
public interface IKey;
public interface IBase;
public interface IFirst<T> : IBase where T : IKey;
public interface ISecond<T> : IBase where T : IKey;
public sealed class Alpha : IKey;

[Inject] public sealed class FirstHandler : IFirst<Alpha>;
[Inject] public sealed class SecondHandler : ISecond<Alpha>;
[Inject, Self] public sealed class Consumer(System.Lazy<IMap<IKey, IBase>> map);
}
""";
        var (runResult, _) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldHaveSingleItem().Id.ShouldBe("FG005");
    }

    [Test]
    public void GenericServiceMapsDoNotInferTargetsOfExplicitlyRegisteredLazyServices()
    {
        const string source = """
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace Sample
{
public interface IKey;
public interface IBase;
public interface IFirst<T> : IBase where T : IKey;
public interface ISecond<T> : IBase where T : IKey;
public sealed class Alpha : IKey;

[Inject] public sealed class FirstHandler : IFirst<Alpha>;
[Inject] public sealed class SecondHandler : ISecond<Alpha>;

[Inject, Self]
public sealed class Registrations
{
    [Inject]
    public System.Lazy<IMap<IKey, IBase>> CreateMap() => new(() => null!);
}

[Inject, Self] public sealed class Consumer(System.Lazy<IMap<IKey, IBase>> map);
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();
    }

    [Test]
    public void GenericServiceMapsIgnoreFuncArgumentsBoundToAmbiguousMapParameters()
    {
        const string source = """
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace Sample
{
public interface IKey;
public interface IBase;
public interface IFirst<T> : IBase where T : IKey;
public interface ISecond<T> : IBase where T : IKey;
public interface IWidget;
public sealed class Alpha : IKey;

[Inject] public sealed class FirstHandler : IFirst<Alpha>;
[Inject] public sealed class SecondHandler : ISecond<Alpha>;
[Inject] public sealed class Widget(string name, IMap<IKey, IBase> map) : IWidget;
[Inject, Self] public sealed class App(System.Func<string, IMap<IKey, IBase>, IWidget> widgets);
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();
    }

    [Test]
    public void GenericServiceMapsIgnoreAmbiguityInUnselectedConstructors()
    {
        const string source = """
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace Sample
{
public interface IKey;
public interface IBase;
public interface IFirst<T> : IBase where T : IKey;
public interface ISecond<T> : IBase where T : IKey;
public sealed class Alpha : IKey;

[Inject]
public sealed class FirstHandler : IFirst<Alpha>;

[Inject]
public sealed class SecondHandler : ISecond<Alpha>;

[Inject, Self]
public sealed class Consumer
{
    public Consumer(IMap<IKey, IBase> map) { }
    public Consumer() { }
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();
    }

    [Test]
    public void GenericServiceMapsSupportInheritedFamiliesAndBooleanGates()
    {
        var assemblyName = "GenericMapStatic" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator;
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;

namespace {{assemblyName}}
{
public interface IKey;
public interface IBase;
public interface IHandlerBase<T> : IBase where T : IKey;
public interface IHandler<T> : IHandlerBase<T> where T : IKey;
public sealed class Alpha : IKey;
public sealed class Beta : IKey;

[Inject, InheritInterfaces]
public sealed class AlphaHandler : IHandler<Alpha>;

[Inject, Boolean("betaEnabled")]
public sealed class BetaHandler : IHandler<Beta>;

[Inject, Self]
public sealed class Consumer(IMap<IKey, object> map)
{
    public IMap<IKey, object> Map { get; } = map;
}

public static class Probe
{
    public static string Container(bool betaEnabled) => Describe(new DependencyInjectionContainer(betaEnabled).Resolve<Consumer>().Map);

    private static string Describe(IMap<IKey, object> map) =>
        string.Join(",", Name(map.GetOrDefault(new Alpha())), Name(map.GetOrDefault(new Beta())), Name(map.GetOrDefault<Beta>()));

    private static string Name(object? value) => value?.GetType().Name ?? "null";
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Container")!.Invoke(null, [false]).ShouldBe("AlphaHandler,null,null");
        probe.GetMethod("Container")!.Invoke(null, [true]).ShouldBe("AlphaHandler,BetaHandler,BetaHandler");
    }

    [Test]
    public void GenericServiceMapsSupportKeysThatAreNotValidConstraints()
    {
        var assemblyName = "GenericMapKeys" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace {{assemblyName}}
{
public interface IBase;
public interface IHandler<T> : IBase;
public sealed class Alpha;

[Inject]
public sealed class AlphaHandler : IHandler<Alpha>;

[Inject]
public sealed class IntHandler : IHandler<int>;

[Inject]
public sealed class StringHandler : IHandler<string>;

[Inject, Self]
public sealed class Consumer(IMap<object, IBase> objects, IMap<int, IBase> ints, IMap<string, IBase> strings)
{
    public string Describe() =>
        string.Join(",", Name(objects.Get(new Alpha())), Name(objects.Get(1)), Name(objects.GetOrDefault<string>()), Name(objects.GetOrDefault(1.0)),
                    Name(ints.Get<int>()), Name(strings.Get("text")));

    private static string Name(object? value) => value?.GetType().Name ?? "null";
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning
                                 && diagnostic.Id.StartsWith("CS86", StringComparison.Ordinal)
                                 && diagnostic.Location.SourceTree?.FilePath.Contains("Map", StringComparison.Ordinal) == true)
            .Select(diagnostic => diagnostic.ToString())
            .ToArray()
            .ShouldBeEmpty();

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        using var container = (IContainer)Activator.CreateInstance(assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer")!)!;
        var consumerType = assembly.GetType($"{assemblyName}.Consumer")!;
        consumerType.GetMethod("Describe")!.Invoke(container.Resolve(consumerType), null)
            .ShouldBe("AlphaHandler,IntHandler,StringHandler,null,IntHandler,StringHandler");
    }

    [Test]
    public void GenericServiceMapsFallBackAcrossChainedContainers()
    {
        var hostAssemblyName = "GenericMapHost" + Guid.NewGuid().ToString("N");
        var pluginAssemblyName = "GenericMapPlugin" + Guid.NewGuid().ToString("N");
        var hostSource = $$"""
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace {{hostAssemblyName}}
{
public interface IKey;
public interface IBase;
public interface IHandler<T> : IBase where T : IKey;
public sealed class Alpha : IKey;
public sealed class Beta : IKey;
public sealed class Gamma : IKey;

[Inject]
public sealed class AlphaHandler : IHandler<Alpha>;

[Inject, Self]
public sealed class HostConsumer(IMap<IKey, IBase> map)
{
    public IMap<IKey, IBase> Map { get; } = map;
}
}
""";
        var pluginSource = $$"""
using FactoryGenerator;
using FactoryGenerator.Attributes;
using {{hostAssemblyName}};

namespace {{pluginAssemblyName}}
{
[Inject]
public sealed class BetaHandler : IHandler<Beta>;

[Inject, Self]
public sealed class PluginConsumer(IMap<IKey, IBase> map)
{
    public IMap<IKey, IBase> Map { get; } = map;
}

public static class Probe
{
    public static string Describe()
    {
        var host = new {{hostAssemblyName}}.Generated.DependencyInjectionContainer();
        var plugin = new {{pluginAssemblyName}}.Generated.DependencyInjectionContainer(host);
        var hostMap = host.Resolve<HostConsumer>().Map;
        var pluginMap = plugin.Resolve<PluginConsumer>().Map;
        return string.Join(",",
            Name(hostMap.GetOrDefault(new Beta())),
            Name(hostMap.GetOrDefault<Beta>()),
            Name(hostMap.GetOrDefault(new Gamma())),
            Name(pluginMap.GetOrDefault(new Alpha())),
            Name(pluginMap.GetOrDefault<Gamma>()));
    }

    private static string Name(object? value) => value?.GetType().Name ?? "null";
}
}
""";

        var (hostRun, hostOutput) = RunGenerator(CreateCompilation(hostAssemblyName, hostSource));
        hostRun.Results[0].Diagnostics.ShouldBeEmpty();
        var (hostReference, hostImage) = EmitReference((CSharpCompilation) hostOutput);
        var (pluginRun, pluginOutput) = RunGenerator(CreateCompilation(pluginAssemblyName, pluginSource, hostReference));
        pluginRun.Results[0].Diagnostics.ShouldBeEmpty();
        pluginOutput.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var context = new System.Runtime.Loader.AssemblyLoadContext(pluginAssemblyName, isCollectible: true);
        try
        {
            var hostAssembly = context.LoadFromStream(new MemoryStream(hostImage));
            context.Resolving += (_, name) => name.Name == hostAssemblyName ? hostAssembly : null;
            var pluginAssembly = context.LoadFromStream(new MemoryStream(EmitAssembly(pluginOutput)));

            pluginAssembly.GetType($"{pluginAssemblyName}.Probe")!.GetMethod("Describe")!.Invoke(null, null)
                .ShouldBe("BetaHandler,BetaHandler,null,AlphaHandler,null");
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public void ExplicitMapRegistrationTakesPrecedenceOverInference()
    {
        const string source = """
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace Sample
{
public interface IKey;
public interface IBase;
public interface IFirst<T> : IBase where T : IKey;
public interface ISecond<T> : IBase where T : IKey;
public sealed class Alpha : IKey;

[Inject]
public sealed class FirstHandler : IFirst<Alpha>;

[Inject]
public sealed class SecondHandler : ISecond<Alpha>;

[Inject, Self]
public sealed class ExplicitMap : IMap<IKey, IBase>
{
    public IBase Get(IKey key) => new FirstHandler();
    public IBase? GetOrDefault(IKey key) => new FirstHandler();
    public IBase Get<T>() where T : IKey => new FirstHandler();
    public IBase? GetOrDefault<T>() where T : IKey => new FirstHandler();
}

[Inject, Self]
public sealed class Consumer(IMap<IKey, IBase> map);
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();
    }

    [Test]
    public void UnregisteredTypedLoggersRemainDistinctExternalConstructorDependencies()
    {
        const string source = """
using FactoryGenerator.Attributes;
using Microsoft.Extensions.Logging;

namespace Sample
{
[Inject, Self]
public sealed class Worker(ILogger<Worker> workerLogger);

[Inject, Self]
public sealed class OtherWorker(ILogger<OtherWorker> otherLogger);
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var constructor = runResult.Results[0].GeneratedSources
            .Single(result => result.HintName == "FactoryGenerator.DependencyInjectionContainer/Constructor.g.cs")
            .SourceText.ToString();
        constructor.ShouldContain("Microsoft.Extensions.Logging.ILogger<Sample.Worker> workerLogger");
        constructor.ShouldContain("Microsoft.Extensions.Logging.ILogger<Sample.OtherWorker> otherLogger");
    }

    [Test]
    public void ClosedTypedLoggerFactoriesSupportContainersAndScopes()
    {
        var assemblyName = "TypedLogging" + Guid.NewGuid().ToString("N");
        var source = $$"""
using System;
using FactoryGenerator.Attributes;
using Microsoft.Extensions.Logging;
using {{assemblyName}}.Generated;

namespace {{assemblyName}}
{
[Inject, Self]
public sealed class Worker(ILogger<Worker> logger)
{
    public ILogger<Worker> Logger { get; } = logger;
    public void Run() => Logger.LogInformation("working");
}

[Inject, Self]
public sealed class OtherWorker(ILogger<OtherWorker> logger)
{
    public ILogger<OtherWorker> Logger { get; } = logger;
    public void Run() => Logger.LogInformation("other");
}

[Inject, Self]
public sealed class LoggingRegistrations
{
    [Inject, Singleton, ExceptAs<ILogger>]
    public ILogger<Worker> WorkerLogger(ILoggerFactory loggerFactory)
        => loggerFactory.CreateLogger<Worker>();

    [Inject, Singleton, ExceptAs<ILogger>]
    public ILogger<OtherWorker> OtherLogger(ILoggerFactory loggerFactory)
        => loggerFactory.CreateLogger<OtherWorker>();
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer")!;
        var workerType = assembly.GetType($"{assemblyName}.Worker")!;
        var otherWorkerType = assembly.GetType($"{assemblyName}.OtherWorker")!;
        var factory = new RecordingLoggerFactory();

        containerType.GetConstructors()
            .ShouldContain(ctor => ctor.GetParameters().Length == 1
                && ctor.GetParameters()[0].ParameterType == typeof(ILoggerFactory));

        using (var container = (IContainer)Activator.CreateInstance(containerType, factory)!)
        {
            container.Resolve<ILoggerFactory>().ShouldBeSameAs(factory);
            container.IsRegistered(typeof(ILogger<>).MakeGenericType(workerType)).ShouldBeTrue();
            container.IsRegistered(typeof(ILogger<>).MakeGenericType(otherWorkerType)).ShouldBeTrue();
            container.IsRegistered<Microsoft.Extensions.Logging.ILogger>().ShouldBeFalse();

            var worker = container.Resolve(workerType);
            var otherWorker = container.Resolve(otherWorkerType);
            var logger = workerType.GetProperty("Logger")!.GetValue(worker);
            logger.ShouldBeOfType(typeof(Logger<>).MakeGenericType(workerType));
            logger.ShouldBeSameAs(workerType.GetProperty("Logger")!.GetValue(container.Resolve(workerType)));
            otherWorkerType.GetProperty("Logger")!.GetValue(otherWorker)
                .ShouldBeOfType(typeof(Logger<>).MakeGenericType(otherWorkerType));
            workerType.GetMethod("Run")!.Invoke(worker, null);
            otherWorkerType.GetMethod("Run")!.Invoke(otherWorker, null);

            using var scope = container.BeginLifetimeScope();
            workerType.GetProperty("Logger")!.GetValue(scope.Resolve(workerType)).ShouldBeSameAs(logger);
            factory.Categories.ShouldBe([
                $"{assemblyName}.Worker", $"{assemblyName}.OtherWorker"
            ]);
        }

        factory.DisposeCount.ShouldBe(0);
    }

    [Test]
    public void GenericFactoriesSpecializeTypedLoggerRegistrationsForClosedConstructorDependencies()
    {
        var assemblyName = "GenericTypedLogging" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using Microsoft.Extensions.Logging;
using {{assemblyName}}.Generated;

namespace {{assemblyName}}
{
[Inject, Self]
public sealed class Worker(ILogger<Worker> logger)
{
    public ILogger<Worker> Logger { get; } = logger;
}

[Inject, Self]
public sealed class OtherWorker(ILogger<OtherWorker> logger)
{
    public ILogger<OtherWorker> Logger { get; } = logger;
}

[Inject, Self]
public sealed class LoggingRegistrations
{
    [Inject, Singleton, ExceptAs<ILogger>]
    public ILogger<TCategory> CreateLogger<TCategory>(ILoggerFactory loggerFactory)
        => loggerFactory.CreateLogger<TCategory>();
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer")!;
        var workerType = assembly.GetType($"{assemblyName}.Worker")!;
        var otherWorkerType = assembly.GetType($"{assemblyName}.OtherWorker")!;
        var factory = new RecordingLoggerFactory();

        using (var container = (IContainer)Activator.CreateInstance(containerType, factory)!)
        {
            container.IsRegistered(typeof(ILogger<>).MakeGenericType(workerType)).ShouldBeTrue();
            container.IsRegistered(typeof(ILogger<>).MakeGenericType(otherWorkerType)).ShouldBeTrue();
            container.IsRegistered<Microsoft.Extensions.Logging.ILogger>().ShouldBeFalse();

            var worker = container.Resolve(workerType);
            var logger = workerType.GetProperty("Logger")!.GetValue(worker);
            logger.ShouldBeOfType(typeof(Logger<>).MakeGenericType(workerType));
            logger.ShouldBeSameAs(workerType.GetProperty("Logger")!.GetValue(container.Resolve(workerType)));

            var otherWorker = container.Resolve(otherWorkerType);
            otherWorkerType.GetProperty("Logger")!.GetValue(otherWorker)
                .ShouldBeOfType(typeof(Logger<>).MakeGenericType(otherWorkerType));

            factory.Categories.ShouldBe([
                $"{assemblyName}.Worker", $"{assemblyName}.OtherWorker"
            ]);
        }

        factory.DisposeCount.ShouldBe(0);
    }

    [Test]
    public void GenericFactoryMethodsCloseFromConstructorDependenciesAndHonorConstraints()
    {
        var assemblyName = "GenericFactory" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;

namespace {{assemblyName}}
{
public interface IDependency
{
}

[Inject, Singleton, Self]
public sealed class Dependency : IDependency
{
}

public interface ITypedInterface<T>
{
    IDependency Dependency { get; }
}

public sealed class TypedImplementation<T>(IDependency dependency) : ITypedInterface<T>
{
    public IDependency Dependency { get; } = dependency;
}

public sealed class Alpha
{
}

public sealed class Beta
{
}

[Inject, Self]
public sealed class GenericFactory
{
    [Inject, Singleton]
    public ITypedInterface<T> TypedFactoryMethod<T>(IDependency dependency)
        where T : class, new()
        => new TypedImplementation<T>(dependency);
}

[Inject, Self]
public sealed class Consumer(ITypedInterface<Alpha> alpha, ITypedInterface<Beta> beta)
{
    public ITypedInterface<Alpha> Alpha { get; } = alpha;
    public ITypedInterface<Beta> Beta { get; } = beta;
}

[Inject, Self]
public sealed class StringConsumer(ITypedInterface<string> typed)
{
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var generated = string.Join(
            Environment.NewLine,
            runResult.Results[0].GeneratedSources.Select(result => result.SourceText.ToString()));
        generated.ShouldContain("TypedFactoryMethod<" + assemblyName + ".Alpha>");
        generated.ShouldContain("TypedFactoryMethod<" + assemblyName + ".Beta>");
        generated.ShouldContain(assemblyName + ".ITypedInterface<string> typed");

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer")!;
        var consumerType = assembly.GetType($"{assemblyName}.Consumer")!;
        var dependencyType = assembly.GetType($"{assemblyName}.Dependency")!;
        var typedInterfaceType = assembly.GetType($"{assemblyName}.ITypedInterface`1")!;
        var typedStringType = typedInterfaceType.MakeGenericType(typeof(string));
        var typedStringImplementationType = assembly.GetType($"{assemblyName}.TypedImplementation`1")!
            .MakeGenericType(typeof(string));
        var typedString = Activator.CreateInstance(
            typedStringImplementationType,
            Activator.CreateInstance(dependencyType))!;
        var containerConstructor = containerType.GetConstructors()
            .Single(constructor => constructor.GetParameters().Any(parameter => parameter.ParameterType == typedStringType));
        using var container = (IContainer)containerConstructor.Invoke([typedString]);

        var dependency = container.Resolve(assembly.GetType($"{assemblyName}.IDependency")!);
        var consumer = container.Resolve(consumerType);
        var alpha = consumerType.GetProperty("Alpha")!.GetValue(consumer)!;
        var beta = consumerType.GetProperty("Beta")!.GetValue(consumer)!;
        alpha.GetType().GetProperty("Dependency")!.GetValue(alpha).ShouldBeSameAs(dependency);
        beta.GetType().GetProperty("Dependency")!.GetValue(beta).ShouldBeSameAs(dependency);
        alpha.ShouldBeSameAs(consumerType.GetProperty("Alpha")!.GetValue(container.Resolve(consumerType)));
        beta.ShouldBeSameAs(consumerType.GetProperty("Beta")!.GetValue(container.Resolve(consumerType)));
        alpha.ShouldNotBeSameAs(beta);
    }

    [Test]
    public void OnlyIContainerParametersReceiveTheContainerItself()
    {
        var assemblyName = "ContainerParameter" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator;
using FactoryGenerator.Attributes;

namespace {{assemblyName}}
{
public interface IContainerFactory
{
}

public sealed class ContainerFactory : IContainerFactory
{
}

[Inject, Self]
public sealed class Service
{
    public Service(IContainerFactory factory, IContainer container)
    {
        Factory = factory;
        Container = container;
    }

    public IContainerFactory Factory { get; }
    public IContainer Container { get; }
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer")!;
        var factoryType = assembly.GetType($"{assemblyName}.IContainerFactory")!;
        var serviceType = assembly.GetType($"{assemblyName}.Service")!;
        var factory = Activator.CreateInstance(assembly.GetType($"{assemblyName}.ContainerFactory")!)!;
        var constructor = containerType.GetConstructors()
            .Single(candidate => candidate.GetParameters().Any(parameter => parameter.ParameterType == factoryType));
        using var container = (IContainer)constructor.Invoke([factory]);

        var service = container.Resolve(serviceType);
        serviceType.GetProperty("Factory")!.GetValue(service).ShouldBeSameAs(factory);
        serviceType.GetProperty("Container")!.GetValue(service).ShouldBeSameAs(container);
    }


    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        public System.Collections.Generic.List<string> Categories { get; } = [];
        public int DisposeCount { get; private set; }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName)
        {
            Categories.Add(categoryName);
            return Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        }

        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() => DisposeCount++;
    }

    [Test]
    public void GeneratorRejectsMultipleExternalValuesOfSameType()
    {
        const string source = """
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IService
                              {
                              }

                              public class ExternalValue
                              {
                              }

                              [Inject]
                              public class FirstConsumer : IService
                              {
                                  public FirstConsumer(ExternalValue first)
                                  {
                                  }
                              }

                              [Inject, Self]
                              public class SecondConsumer
                              {
                                  public SecondConsumer(ExternalValue second)
                                  {
                                  }
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, _) = RunGenerator(compilation);
        runResult.Results.Length.ShouldBe(1);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        var diagnostic = generatorResult.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("FG004");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain("Multiple externally provided values of the same type");
        diagnostic.GetMessage().ShouldContain("Sample.ExternalValue");
    }

    [Test]
    public void GeneratorPicksUpClassesViaAttributeAppliedToImplementedInterface()
    {
        // [Inject] is declared on the interface, not the implementing class. FindMethods must
        // still discover ImplicitlyInjected by checking type.AllInterfaces for attributes, not just
        // the type's own attributes — pins down this (previously untested) discovery path so it
        // can't silently regress in a future refactor of the type-scanning pipeline.
        const string source = """
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              [Inject]
                              public interface IMarker
                              {
                              }

                              public class ImplicitlyInjected : IMarker
                              {
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, outputCompilation) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();

        var generatedSource = string.Join(Environment.NewLine, generatorResult.GeneratedSources.Select(sourceResult => sourceResult.SourceText.ToString()));
        generatedSource.ShouldContain("ImplicitlyInjected");
    }

    [Test]
    public void GeneratorSupportsIdenticallyNamedContainerParametersAcrossDifferentInjections()
    {
        // Two unrelated injections both take an IContainer-typed external constructor parameter
        // with the exact same identifier name ("lifeTimeScope"). Both end up as
        // declarations[parameter.Name] = "..." in GenerateCode; since that's a Dictionary, the
        // second assignment must just overwrite the first (same key) rather than producing two
        // separate AddSource calls for the same hint name — pins down that this legitimate,
        // realistic naming collision within a single generator run doesn't throw.
        const string source = """
                              using FactoryGenerator;
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IServiceA
                              {
                              }

                              public interface IServiceB
                              {
                              }

                              [Inject]
                              public class ServiceA : IServiceA
                              {
                                  public ServiceA(IContainer lifeTimeScope)
                                  {
                                  }
                              }

                              [Inject]
                              public class ServiceB : IServiceB
                              {
                                  public ServiceB(IContainer lifeTimeScope)
                                  {
                                  }
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, outputCompilation) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();
    }

    [Test]
    public void GeneratorSupportsExternalParameterNamesDifferingOnlyByCase()
    {
        // Real-world reproduction: two unrelated injections each take an IContainer-typed external
        // constructor parameter whose names differ ONLY by case ("lifeTimeScope" vs "lifetimeScope").
        // Roslyn's SourceProductionContext.AddSource compares hint names with
        // StringComparer.OrdinalIgnoreCase, but GenerateCode's `declarations` dictionary used the
        // default (ordinal, case-SENSITIVE) comparer — so both names survived as separate dictionary
        // entries (correctly, since they're both valid, distinct C# identifiers) but then crashed
        // the whole generator with "hintName ... must be unique within a generator" as soon as BOTH
        // tried to become separate generated files. Pins down the fix: colliding declarations must
        // be merged into a single generated file instead.
        const string source = """
                              using FactoryGenerator;
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IServiceA
                              {
                              }

                              public interface IServiceB
                              {
                              }

                              [Inject]
                              public class ServiceA : IServiceA
                              {
                                  public ServiceA(IContainer lifeTimeScope)
                                  {
                                  }
                              }

                              [Inject]
                              public class ServiceB : IServiceB
                              {
                                  public ServiceB(IContainer lifetimeScope)
                                  {
                                  }
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, outputCompilation) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();

        var generatedSource = string.Join(Environment.NewLine, generatorResult.GeneratedSources.Select(sourceResult => sourceResult.SourceText.ToString()));
        generatedSource.ShouldContain("IContainer lifeTimeScope => this;");
        generatedSource.ShouldContain("IContainer lifetimeScope => this;");
    }

    [Test]
    public void GeneratorSupportsBooleanKeysThatAreNotIdentifiers()
    {
        const string source = """
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IService
                              {
                              }

                              [Inject, Boolean("feature-flag")]
                              public class EnabledService : IService
                              {
                              }

                              [Inject]
                              public class FallbackService : IService
                              {
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, outputCompilation) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();

        var generatedSource = string.Join(Environment.NewLine, generatorResult.GeneratedSources.Select(sourceResult => sourceResult.SourceText.ToString()));
        generatedSource.ShouldContain("\"feature-flag\"");
        generatedSource.ShouldNotContain("bool feature-flag");
        generatedSource.ShouldContain("bool boolean_feature_flag");
    }

    [Test]
    public void BooleanOnlyImplementationsThrowInsteadOfResolvingNull()
    {
        var assemblyName = "BooleanOnly" + Guid.NewGuid().ToString("N");
        var source = $$"""
                       using FactoryGenerator.Attributes;

                       namespace {{assemblyName}}
                       {
                       public interface IService
                       {
                       }

                       [Inject, Boolean("enabled")]
                       public class EnabledService : IService
                       {
                       }
                       }
                       """;

        var compilation = CreateCompilation(assemblyName, source);
        var (runResult, outputCompilation) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();

        var expectedMessage = $"Cannot resolve {assemblyName}.IService without a matching implementation";
        var declarations = generatorResult.GeneratedSources
                                          .Single(sourceResult => sourceResult.HintName == "FactoryGenerator.DependencyInjectionContainer/Declarations.g.cs")
                                          .SourceText
                                          .ToString();
        declarations.ShouldContain(expectedMessage);
        declarations.ShouldNotContain("null!");

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer");
        var serviceType = assembly.GetType($"{assemblyName}.IService");

        containerType.ShouldNotBeNull();
        serviceType.ShouldNotBeNull();

        var container = (IContainer) Activator.CreateInstance(containerType!, [false])!;
        var exception = Should.Throw<InvalidOperationException>(() => container.Resolve(serviceType!));
        exception.Message.ShouldContain(expectedMessage);
    }

    [Test]
    public void GeneratorDetectsCyclesThroughInjectedMethods()
    {
        const string source = """
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IResult
                              {
                              }

                              public class Result : IResult
                              {
                              }

                              public interface IFactory
                              {
                                  [Inject]
                                  IResult Create();
                              }

                              [Inject]
                              public class Factory : IFactory
                              {
                                  public Factory(IResult result)
                                  {
                                  }

                                  public IResult Create() => new Result();
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, _) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        var diagnostic = generatorResult.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("FG003");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain("Cyclic Dependency Detected");
        diagnostic.GetMessage().ShouldContain("Sample.IResult");
        diagnostic.GetMessage().ShouldContain("Sample.IFactory");
    }

    [Test]
    public void GeneratorDetectsCyclesThroughInjectedProperties()
    {
        const string source = """
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IResult
                              {
                              }

                              public class Result : IResult
                              {
                              }

                              public interface IFactory
                              {
                                  [Inject]
                                  IResult Value { get; }
                              }

                              [Inject]
                              public class Factory : IFactory
                              {
                                  public Factory(IResult result)
                                  {
                                  }

                                  public IResult Value => new Result();
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, _) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        var diagnostic = generatorResult.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("FG003");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain("Cyclic Dependency Detected");
        diagnostic.GetMessage().ShouldContain("Sample.IResult");
        diagnostic.GetMessage().ShouldContain("Sample.IFactory");
    }

    [Test]
    public void InjectedMethodsSurfaceExternalParametersAndHonorOptionalAndParamsArguments()
    {
        var assemblyName = "InjectedMethod" + Guid.NewGuid().ToString("N");
        var source = $$"""
                       using FactoryGenerator.Attributes;

                       namespace {{assemblyName}}
                       {
                       public sealed class ExternalInput
                       {
                           public ExternalInput(string name)
                           {
                               Name = name;
                           }

                           public string Name { get; }
                       }

                       public interface IPart
                       {
                       }

                       [Inject]
                       public class PartOne : IPart
                       {
                       }

                       [Inject]
                       public class PartTwo : IPart
                       {
                       }

                       public interface IResult
                       {
                       }

                       public sealed class Result : IResult
                       {
                           public Result(string summary, int partCount)
                           {
                               Summary = summary;
                               PartCount = partCount;
                           }

                           public string Summary { get; }
                           public int PartCount { get; }
                       }

                       public interface IFactory
                       {
                           [Inject]
                           IResult Create(ExternalInput input, string label = "default", params IPart[] parts);
                       }

                       [Inject]
                       public class Factory : IFactory
                       {
                           public IResult Create(ExternalInput input, string label = "default", params IPart[] parts)
                           {
                               return new Result(input.Name + ":" + label, parts.Length);
                           }
                       }
                       }
                       """;

        var compilation = CreateCompilation(assemblyName, source);
        var (runResult, outputCompilation) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer");
        var externalType = assembly.GetType($"{assemblyName}.ExternalInput");
        var serviceType = assembly.GetType($"{assemblyName}.IResult");

        containerType.ShouldNotBeNull();
        externalType.ShouldNotBeNull();
        serviceType.ShouldNotBeNull();

        var constructor = containerType!.GetConstructors()
                                        .Single(ctor =>
                                        {
                                            var parameters = ctor.GetParameters();
                                            return parameters.Length == 1 && parameters[0].ParameterType == externalType;
                                        });

        var external = Activator.CreateInstance(externalType!, "runtime");
        var container = (IContainer) constructor.Invoke([external!]);
        var resolved = container.Resolve(serviceType!);

        resolved.GetType().GetProperty("Summary")!.GetValue(resolved).ShouldBe("runtime:default");
        resolved.GetType().GetProperty("PartCount")!.GetValue(resolved).ShouldBe(2);
    }

    [Test]
    public void InjectedConstructorsHonorOptionalAndParamsArguments()
    {
        var assemblyName = "InjectedConstructor" + Guid.NewGuid().ToString("N");
        var source = $$"""
                       using FactoryGenerator.Attributes;

                       namespace {{assemblyName}}
                       {
                       public interface IPart
                       {
                       }

                       [Inject]
                       public class PartOne : IPart
                       {
                       }

                       [Inject]
                       public class PartTwo : IPart
                       {
                       }

                       [Inject, Self]
                       public sealed class Consumer
                       {
                           public Consumer(string label = "default", params IPart[] parts)
                           {
                               Summary = label;
                               PartCount = parts.Length;
                           }

                           public string Summary { get; }
                           public int PartCount { get; }
                       }
                       }
                       """;

        var compilation = CreateCompilation(assemblyName, source);
        var (runResult, outputCompilation) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();

        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType($"{assemblyName}.Generated.DependencyInjectionContainer");
        var consumerType = assembly.GetType($"{assemblyName}.Consumer");

        containerType.ShouldNotBeNull();
        consumerType.ShouldNotBeNull();

        var container = (IContainer) Activator.CreateInstance(containerType!)!;
        var resolved = container.Resolve(consumerType!);

        resolved.GetType().GetProperty("Summary")!.GetValue(resolved).ShouldBe("default");
        resolved.GetType().GetProperty("PartCount")!.GetValue(resolved).ShouldBe(2);
    }

    [Test]
    public void AssemblyPriorityCanOverrideProjectGraphPrecedence()
    {
        var baseAssemblyName = "PriorityBase" + Guid.NewGuid().ToString("N");
        var derivedAssemblyName = "PriorityDerived" + Guid.NewGuid().ToString("N");

        var baseSource = $$"""
                           using FactoryGenerator.Attributes;

                           [assembly: InjectionPriority(9)]

                           namespace {{baseAssemblyName}}
                           {
                           public interface IService
                           {
                           }

                           [Inject]
                           public class BaseService : IService
                           {
                           }
                           }
                           """;

        var derivedSource = $$"""
                              using FactoryGenerator.Attributes;
                              using {{baseAssemblyName}};

                              namespace {{derivedAssemblyName}}
                              {
                              [Inject]
                              public class DerivedService : IService
                              {
                              }
                              }
                              """;

        var baseCompilation = CreateCompilation(baseAssemblyName, baseSource);
        var (baseReference, _) = EmitReference(baseCompilation);
        var derivedCompilation = CreateCompilation(derivedAssemblyName, derivedSource, baseReference);

        var (runResult, outputCompilation) = RunGenerator(derivedCompilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        outputCompilation.GetDiagnostics()
                         .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                         .ToArray()
                         .ShouldBeEmpty();

        var serviceMemberName = baseAssemblyName + "_IService()";
        var prioritizedImplementationMemberName = baseAssemblyName + "_BaseService()";
        var nonPrioritizedImplementationMemberName = derivedAssemblyName + "_DerivedService()";
        var generatedSource = string.Join(Environment.NewLine, generatorResult.GeneratedSources.Select(sourceResult => sourceResult.SourceText.ToString()));
        generatedSource.ShouldContain($"internal {baseAssemblyName}.IService {serviceMemberName} => {prioritizedImplementationMemberName};");
        generatedSource.ShouldNotContain($"internal {baseAssemblyName}.IService {serviceMemberName} => {nonPrioritizedImplementationMemberName};");
    }

    [Test]
    public void GeneratorReportsDiagnosticWhenInjectedMemberHasNoSource()
    {
        const string source = """
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IResult
                              {
                              }

                              public interface IFactory
                              {
                                  [Inject]
                                  IResult Create();
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var (runResult, _) = RunGenerator(compilation);
        var generatorResult = runResult.Results[0];

        generatorResult.Exception.ShouldBeNull();
        var diagnostic = generatorResult.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("FG001");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain("Sample.IFactory");
    }

    [Test]
    public void FeatureSwitchKeysAreReadFromAppContextInsteadOfConstructorParameters()
    {
        const string source = """
                              using FactoryGenerator.Attributes;

                              [assembly: FeatureSwitch("GeneratorBehaviorTests.UseDisk")]

                              namespace Sample
                              {
                              public interface IStore
                              {
                              }

                              [Inject]
                              public class MemoryStore : IStore
                              {
                              }

                              [Inject, Boolean("GeneratorBehaviorTests.UseDisk")]
                              public class DiskStore : IStore
                              {
                              }
                              }
                              """;

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        var assembly = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation));
        var containerType = assembly.GetType("GeneratorBehaviorTests.Generated.DependencyInjectionContainer")!;
        var storeType = assembly.GetType("Sample.IStore")!;
        containerType.GetConstructor(Type.EmptyTypes).ShouldNotBeNull();

        AppContext.SetSwitch("GeneratorBehaviorTests.UseDisk", true);
        using (var container = (IContainer)Activator.CreateInstance(containerType)!)
        {
            container.Resolve(storeType).GetType().Name.ShouldBe("DiskStore");
            container.GetBoolean("GeneratorBehaviorTests.UseDisk").ShouldBeTrue();
        }

        AppContext.SetSwitch("GeneratorBehaviorTests.UseDisk", false);
        using (var container = (IContainer)Activator.CreateInstance(containerType)!)
            container.Resolve(storeType).GetType().Name.ShouldBe("MemoryStore");
    }

    [Test]
    public void GeneratorDoesNotRegenerateForUnrelatedEdits()
    {
        const string source = """
                              using FactoryGenerator.Attributes;

                              namespace Sample
                              {
                              public interface IService
                              {
                              }

                              [Inject]
                              public class Service : IService
                              {
                              }
                              }
                              """;

        var compilation = CreateCompilation(source);
        var parseOptions = (CSharpParseOptions) compilation.SyntaxTrees.First().Options;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new global::FactoryGenerator.FactoryGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation);
        driver.GetRunResult().Results[0].Exception.ShouldBeNull();

        var edited = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("namespace Sample { internal class Unrelated { } }", parseOptions));
        driver = driver.RunGenerators(edited);
        var result = driver.GetRunResult().Results[0];

        result.Exception.ShouldBeNull();
        result.TrackedSteps.ShouldContainKey("Analysis");
        result.TrackedSteps["Analysis"]
              .SelectMany(step => step.Outputs)
              .ShouldAllBe(output => output.Reason == IncrementalStepRunReason.Cached || output.Reason == IncrementalStepRunReason.Unchanged);
        result.TrackedOutputSteps
              .SelectMany(pair => pair.Value)
              .SelectMany(step => step.Outputs)
              .ShouldAllBe(output => output.Reason == IncrementalStepRunReason.Cached || output.Reason == IncrementalStepRunReason.Unchanged);
    }

    [Test]
    public void FuncAndLazyDeferResolutionThroughTheContainer()
    {
        var assemblyName = "Deferral" + Guid.NewGuid().ToString("N");
        var source = $$"""
using System;
using System.Collections.Generic;
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;

namespace {{assemblyName}}
{
public interface IClock;
public interface IWidget { int Id { get; } }
public interface IExpensive;
public interface IParent { IChild Child(); }
public interface IChild;

public static class Log
{
    public static List<string> Built { get; } = new();
}

[Inject, Singleton]
public sealed class Clock : IClock
{
    public Clock() => Log.Built.Add("Clock");
}

[Inject]
public sealed class Widget : IWidget
{
    private static int s_next;
    public Widget(IClock clock) { Id = ++s_next; Log.Built.Add("Widget"); }
    public int Id { get; }
}

[Inject]
public sealed class Expensive : IExpensive
{
    public Expensive() => Log.Built.Add("Expensive");
}

// Deferral breaks the cycle Parent -> Child -> Parent.
[Inject]
public sealed class Parent(Func<IChild> children) : IParent
{
    public IChild Child() => children();
}

[Inject]
public sealed class Child(IParent parent) : IChild;

[Inject, Self]
public sealed class App(Func<IWidget> widgets, Lazy<IExpensive> expensive, Func<IClock> clocks, IParent parent)
{
    public string Run()
    {
        var before = string.Join(",", Log.Built);
        var first = widgets();
        var second = widgets();
        var sameExpensive = ReferenceEquals(expensive.Value, expensive.Value);
        var sameClock = ReferenceEquals(clocks(), clocks());
        return $"{before}|{first.Id != second.Id}|{sameExpensive}|{sameClock}|{parent.Child() is Child}|{string.Join(",", Log.Built)}";
    }
}

public static class Probe
{
    public static string Run() => new DependencyInjectionContainer().Resolve<App>().Run();
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("|True|True|True|True|Clock,Widget,Widget,Expensive");
    }

    [Test]
    public void FuncArgumentsArePassedToTheImplementationAndTheRestIsResolved()
    {
        var assemblyName = "FuncArguments" + Guid.NewGuid().ToString("N");
        var source = $$"""
using System;
using System.Collections.Generic;
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;

namespace {{assemblyName}}
{
public interface IClock { string Now { get; } }
public interface ITheme { string Name { get; } }
public interface IGreeter { string Greet(); }
public interface IPanel { string Theme { get; } }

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

public sealed class CustomTheme(string name) : ITheme
{
    public string Name => name;
}

[Inject]
public sealed class Greeter(string name, IClock clock, string greeting) : IGreeter, IDisposable
{
    public static int Disposed;
    public string Greet() => $"{greeting} {name} at {clock.Now}";
    public void Dispose() => Disposed++;
}

[Inject, Boolean("Loud")]
public sealed class LoudGreeter(string name, string greeting) : IGreeter
{
    public string Greet() => $"{greeting.ToUpperInvariant()} {name.ToUpperInvariant()}";
}

// Both the Func and the container can construct it: the argument shadows the registered ITheme.
[Inject]
public sealed class Panel(ITheme theme) : IPanel
{
    public string Theme => theme.Name;
}

[Inject, Self]
public sealed class App(Func<string, string, IGreeter> greeters, Func<ITheme, IPanel> panels, IPanel panel)
{
    public List<IGreeter> Created { get; } = new();
    public string Run()
    {
        Created.Add(greeters("Ada", "Hello"));
        Created.Add(greeters("Bob", "Hi"));
        return $"{Created[0].Greet()}|{Created[1].Greet()}|{panels(new CustomTheme("custom")).Theme}|{panel.Theme}";
    }
}

public static class Probe
{
    public static string Run(bool loud)
    {
        var container = new DependencyInjectionContainer(loud);
        var app = container.Resolve<App>();
        var result = app.Run();
        string direct;
        try
        {
            container.Resolve<IGreeter>();
            direct = "resolved";
        }
        catch (InvalidOperationException)
        {
            direct = "throws";
        }

        GC.Collect();
        container.Dispose();
        GC.KeepAlive(app);
        return $"{result}|{direct}|{Greeter.Disposed}";
    }
}
}
""";

        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray()
            .ShouldBeEmpty();

        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, [false]).ShouldBe("Hello Ada at noon|Hi Bob at noon|custom|default|throws|2");
        probe.GetMethod("Run")!.Invoke(null, [true]).ShouldBe("HELLO ADA|HI BOB|custom|default|throws|2");
    }

    [Test]
    [Arguments("public sealed class Widget(string name) : IWidget;", "System.Func<string, int, IWidget>")]
    [Arguments("public sealed class Widget(string name) : IWidget; [Inject, Boolean(\"Plain\")] public sealed class PlainWidget : IWidget;", "System.Func<string, IWidget>")]
    [Arguments("[Singleton] public sealed class Widget(string name) : IWidget;", "System.Func<string, IWidget>")]
    public void InvalidFuncArgumentsAreReported(string widget, string func)
    {
        var source = $$"""
using FactoryGenerator.Attributes;

namespace Sample
{
public interface IWidget;
[Inject] {{widget}}
[Inject] public sealed class App({{func}} widgets);
}
""";

        var (runResult, _) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldHaveSingleItem().Id.ShouldBe("FG010");
    }

    [Test]
    public void FuncArgumentBindingPreservesNullableValueTypes()
    {
        const string source = """
using FactoryGenerator.Attributes;
namespace Sample
{
public interface IWidget;
[Inject] public sealed class Widget(int value) : IWidget;
[Inject, Self] public sealed class App(System.Func<int?, IWidget> widgets);
}
""";
        var (runResult, _) = RunGenerator(CreateCompilation(source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldHaveSingleItem().Id.ShouldBe("FG010");
    }

    [Test]
    public void ParameterizedFuncSelectsAConstructorThatConsumesItsArguments()
    {
        var assemblyName = "FuncOverload" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IWidget { string Name { get; } }
[Inject]
public sealed class Widget : IWidget
{
    public Widget() => Name = "parameterless";
    public Widget(string name) => Name = name;
    public string Name { get; }
}
[Inject, Self]
public sealed class App(System.Func<string, IWidget> widgets)
{
    public string Run() => widgets("selected").Name;
}
public static class Probe
{
    public static string Run() => new DependencyInjectionContainer().Resolve<App>().Run();
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("selected");
    }

    [Test]
    public void RemainingSameTypeParametersStayExternalToFuncArguments()
    {
        var assemblyName = "FuncPartialBinding" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IWidget { string Describe(); }
[Inject]
public sealed class Widget(string name, string greeting) : IWidget
{
    public string Describe() => greeting + " " + name;
}
[Inject, Self]
public sealed class App(System.Func<string, IWidget> widgets) { public string Run() => widgets("Ada").Describe(); }
public static class Probe
{
    public static string Run() => new DependencyInjectionContainer("Hello").Resolve<App>().Run();
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("Hello Ada");
    }

    [Test]
    public void FuncArgumentsCanShadowGeneratedLocalsAndMemberNames()
    {
        var assemblyName = "FuncNameCollisions" + Guid.NewGuid().ToString("N");
        var source = $$"""
using System;
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IWidget { string Name { get; } }
public interface IKeyedWidget { string Name { get; } }
public sealed class ExternalName(string value) { public string Value { get; } = value; }
[Inject]
public sealed class Widget : IWidget
{
    public Widget(string name, ExternalName Func_string_{{assemblyName}}_IWidget) => Name = name + Func_string_{{assemblyName}}_IWidget.Value;
    public Widget(int id, Guid __argument0) => Name = id.ToString() + __argument0.ToString("N");
    public string Name { get; }
}
[Inject, Boolean("__argument0")]
public sealed class KeyedWidget(int id, Guid __argument0) : IKeyedWidget { public string Name { get; } = id.ToString() + __argument0.ToString("N"); }
[Inject, Self]
public sealed class App(System.Func<string, IWidget> named, System.Func<int, IKeyedWidget> numbered)
{
    public string Run() => named("name").Name + "|" + numbered(7).Name;
}
public static class Probe
{
    public static string Run()
    {
        var externalId = Guid.NewGuid();
        var container = new DependencyInjectionContainer(__argument0_1: true, __argument0: externalId, Func_string_{{assemblyName}}_IWidget: new ExternalName("extra"));
        return container.Resolve<App>().Run() + "|" + externalId.ToString("N");
    }
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        var result = (string)probe.GetMethod("Run")!.Invoke(null, [])!;
        var parts = result.Split('|');
        parts.Length.ShouldBe(3);
        parts[0].ShouldBe("nameextra");
        parts[1].ShouldBe("7" + parts[2]);
        parts[2].ShouldNotBeEmpty();
    }

    [Test]
    public void BooleanParameterKeepsNameWhenServiceConstructorUsesSameName()
    {
        var assemblyName = "BooleanParameterName" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IClock { string Name { get; } }
[Inject] public sealed class DefaultClock : IClock { public string Name => "default"; }
[Inject, Boolean("clock")] public sealed class AlternateClock : IClock { public string Name => "alternate"; }
[Inject, Self] public sealed class App(IClock clock) { public string Name => clock.Name; }
public static class Probe
{
    public static string Run() => new DependencyInjectionContainer(clock: true).Resolve<App>().Name;
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("alternate");
    }

    [Test]
    public void GenericFactoriesAndMapsAreResolvedThroughDeferredWrappers()
    {
        var assemblyName = "DeferredGeneric" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator;
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IStore<T> { string Name { get; } }
public sealed class Marker;
[Inject, Self]
public sealed class Registrations
{
    [Inject]
    public IStore<T> Create<T>() => new Store<T>();
}
public sealed class Store<T> : IStore<T> { public string Name => typeof(T).Name; }
public interface IKey;
public sealed class Key : IKey;
public interface IHandler<T> { string Name { get; } }
[Inject] public sealed class Handler : IHandler<Key> { public string Name => "map"; }
[Inject, Self]
public sealed class App(System.Func<IStore<Marker>> store, System.Lazy<IMap<IKey, object>> map)
{
    public string Run() => store().Name + "|" + map.Value.GetOrDefault(new Key())?.GetType().Name;
}
public static class Probe
{
    public static string Run() => new DependencyInjectionContainer().Resolve<App>().Run();
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("Marker|Handler");
    }

    [Test]
    public void DeferredReferenceNullableResultsResolveRegisteredServices()
    {
        var assemblyName = "DeferredNullable" + Guid.NewGuid().ToString("N");
        var source = $$"""
#nullable enable
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IWidget { string Name { get; } }
[Inject] public sealed class Widget : IWidget { public string Name => "widget"; }
[Inject, Self]
public sealed class App(System.Func<IWidget?> func, System.Lazy<IWidget?> lazy)
{
    public string Run() => func()!.Name + "|" + lazy.Value!.Name;
}
public static class Probe
{
    public static string Run() => new DependencyInjectionContainer().Resolve<App>().Run();
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("widget|widget");
    }

    [Test]
    public void DeferredGenericFactoryKeepsExplicitWrapperRegistrations()
    {
        var assemblyName = "DeferredExplicitWrapper" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IStore<T> { string Name { get; } }
public sealed class Marker;
public sealed class Store<T>(string name) : IStore<T> { public string Name { get; } = name; }
[Inject, Self]
public sealed class Registrations
{
    [Inject]
    public System.Lazy<IStore<T>> Create<T>() => new(() => new Store<T>("explicit"));
}
[Inject, Self]
public sealed class App(System.Lazy<IStore<Marker>> store)
{
    public string Run() => store.Value.Name;
}
public static class Probe
{
    public static string Run() => new DependencyInjectionContainer().Resolve<App>().Run();
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("explicit");
    }

    [Test]
    public void ParameterizedFactoryMethodResultsAreTrackedByRuntimeDisposalType()
    {
        var assemblyName = "DeferredMethod" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
public interface IWidget { string Name { get; } }
public interface IFactory
{
    [Inject] IWidget Create(string name);
}
public sealed class Widget(string name) : IWidget, System.IDisposable
{
    public static int Disposed;
    public string Name { get; } = name;
    public void Dispose() => Disposed++;
}
[Inject] public sealed class Factory : IFactory { public IWidget Create(string name) => new Widget(name); }
[Inject, Self] public sealed class App(System.Func<string, IWidget> widgets) { public IWidget Create() => widgets("item"); }
public static class Probe
{
    public static string Run()
    {
        var container = new DependencyInjectionContainer();
        var app = container.Resolve<App>();
        var widget = app.Create();
        var name = widget.Name;
        System.GC.Collect();
        container.Dispose();
        System.GC.KeepAlive(widget);
        System.GC.KeepAlive(app);
        return name + "|" + Widget.Disposed;
    }
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("item|1");
    }

    [Test]
    public void ParameterizedFuncDependenciesAreExcludedFromEagerCycleValidation()
    {
        var assemblyName = "FuncCycle" + Guid.NewGuid().ToString("N");
        var source = $$"""
using FactoryGenerator.Attributes;
using {{assemblyName}}.Generated;
namespace {{assemblyName}}
{
[Inject, Self]
public sealed class Node(string name, Node? parent)
{
    public string Name { get; } = name;
    public Node? Parent { get; } = parent;
}
[Inject, Self]
public sealed class App(System.Func<string, Node?, Node> nodes) { public Node Create() => nodes("child", null); }
public static class Probe
{
    public static string Run() => new DependencyInjectionContainer().Resolve<App>().Create().Name;
}
}
""";
        var (runResult, outputCompilation) = RunGenerator(CreateCompilation(assemblyName, source));
        runResult.Results[0].Exception.ShouldBeNull();
        runResult.Results[0].Diagnostics.ShouldBeEmpty();
        outputCompilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var probe = System.Reflection.Assembly.Load(EmitAssembly(outputCompilation)).GetType($"{assemblyName}.Probe")!;
        probe.GetMethod("Run")!.Invoke(null, []).ShouldBe("child");
    }

    private static CSharpCompilation CreateCompilation(string assemblyName, string source, params MetadataReference[] additionalReferences)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var excludedAssemblies = new[]
        {
            "Benchmarks",
            "FactoryGenerator",
            "FactoryGenerator.Attributes",
            "FactoryGenerator.Extensions.AspNetCore",
            "FactoryGenerator.Extensions.AspNetCore.Tests",
            "FactoryGenerator.Tests",
            "Inherited",
            "Inheritor",
            "TestWebApp"
        };
        var references = ((string?) AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
                         .Split(Path.PathSeparator)
                         .Where(path => !excludedAssemblies.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal))
                         .Select(path => (MetadataReference) MetadataReference.CreateFromFile(path))
                         .ToList();

        references.Add(MetadataReference.CreateFromFile(typeof(InjectAttribute).Assembly.Location));
        references.AddRange(additionalReferences);

        return CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static CSharpCompilation CreateCompilation(string source)
    {
        return CreateCompilation("GeneratorBehaviorTests", source);
    }

    private static (GeneratorDriverRunResult RunResult, Compilation OutputCompilation) RunGenerator(CSharpCompilation compilation)
    {
        var parseOptions = (CSharpParseOptions) compilation.SyntaxTrees.First().Options;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new global::FactoryGenerator.FactoryGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);
        return (driver.GetRunResult(), outputCompilation);
    }

    private static (MetadataReference Reference, byte[] Image) EmitReference(CSharpCompilation compilation)
    {
        var image = EmitAssembly(compilation);
        return (MetadataReference.CreateFromImage(image), image);
    }

    private static byte[] EmitAssembly(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        result.Success.ShouldBeTrue(string.Join(Environment.NewLine, result.Diagnostics));
        return stream.ToArray();
    }
}