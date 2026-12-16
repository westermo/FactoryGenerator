using System;

namespace FactoryGenerator.Attributes;

/// <summary>
/// Declares <typeparamref name="T"/> as the entry point of a closed-world, containerless application.
/// FactoryGenerator.Containerless generates <c>T.Resolve(...)</c>, which builds the whole object graph
/// behind <typeparamref name="T"/> once and returns a disposable root that implements <typeparamref name="T"/>.
/// </summary>
/// <typeparam name="T">The interface the application is resolved as.</typeparam>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class EntryPointAttribute<T> : Attribute;
