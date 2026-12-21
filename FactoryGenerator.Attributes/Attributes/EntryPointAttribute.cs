using System;

namespace FactoryGenerator.Attributes;

/// <summary>
/// Declares <typeparamref name="T"/> as the entry point of a closed-world, containerless application.
/// FactoryGenerator.Containerless generates <c>T.Resolve(...)</c>, which builds the whole object graph
/// behind <typeparamref name="T"/> once and returns a disposable root that owns it. For an interface, the root
/// implements <typeparamref name="T"/> by forwarding to the resolved instance; for a class, it holds the resolved
/// instance as <c>Value</c> and converts to <typeparamref name="T"/> implicitly.
/// </summary>
/// <typeparam name="T">The interface or class the application is resolved as.</typeparam>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class EntryPointAttribute<T> : Attribute;
