FactoryGenerator is an IoC container that uses [Roslyn](https://github.com/dotnet/roslyn) to prepare a container for consumption at compile-time. Inspired by, but having little in common
with [Autofac](https://autofac.org/) beyond syntax choices.

## Features
- **Attribute-based Generation:** Simply decorate your code with attributes like ```[Inject]```,```[Singleton]```,```[Self]``` and more and your IoC container will be woven together.
- **Test-Overridability:** Need to swap out one injection for another to test something? Simply ```[Inject]``` a replacement inside your test project for a new container.
- **ASP.NET Core Integration:** Seamlessly integrate your source-generated container with the standard ASP.NET Core web pipeline.
- **Generic Service Maps:** Inject ```IMap<TKey, TResult>``` to resolve a registered closed generic service from a key value or type argument, without runtime type dictionaries.
- **Plugin Architecture:** Load AOT-compiled plugin assemblies at runtime and chain their containers together without reflection.
- **Containerless Worlds:** With **FactoryGenerator.Containerless**, resolve a closed-world application once, as straight-line construction code with no container at all.
- **Build-time Feature Switches:** Fix ```[Boolean]``` keys at build time with ```[assembly: FeatureSwitch("Key")]```, so trimming and AOT compilation drop the implementations they disable.
- **Plugin Architecture:** Chain generated containers without reflection. Native AOT apps can select plugins linked at publish time.
