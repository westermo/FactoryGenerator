using System;
using System.Collections.Immutable;
using System.Linq;

namespace FactoryGenerator
{
    internal enum CollectionKind { None, Enumerable, Array, List, ImmutableArray, ReadOnlySpan }

    internal sealed class InjectionData : IEquatable<InjectionData>
    {
        public string TypeFullName { get; }
        public string TypeMemberName { get; }
        public string AssemblyName { get; }
        public int AssemblyPriority { get; }
        public ImmutableArray<string> InterfaceFullNames { get; }
        public ImmutableArray<string> InterfaceMemberNames { get; }  // parallel to InterfaceFullNames, without "()"
        public bool Singleton { get; }
        public bool Scoped { get; }
        public bool Disposable { get; }
        public bool AsyncDisposable { get; }
        /// <summary>True when the implementation (and any lambda source type) is accessible from other assemblies.</summary>
        public bool IsPublic { get; }
        /// <summary>The <c>[Boolean]</c> key gating this injection, or null when it is unconditional.</summary>
        public string? BooleanKey { get; }
        public ImmutableArray<ConstructorData> Constructors { get; }
        public LambdaData? Lambda { get; }

        /// <summary>The generated member that resolves this injection, e.g. <c>Sample_Service()</c>.</summary>
        public string Name => TypeMemberName + (Lambda?.MemberName ?? string.Empty) + "()";
        public string LazyFieldName => "m_" + TypeMemberName + (Lambda?.MemberName ?? string.Empty);

        public InjectionData(
            string typeFullName, string typeMemberName, string assemblyName, int assemblyPriority,
            ImmutableArray<string> interfaceFullNames, ImmutableArray<string> interfaceMemberNames,
            bool singleton, bool scoped, bool disposable, bool asyncDisposable, bool isPublic,
            string? booleanKey,
            ImmutableArray<ConstructorData> constructors, LambdaData? lambda)
        {
            TypeFullName = typeFullName;
            TypeMemberName = typeMemberName;
            AssemblyName = assemblyName;
            AssemblyPriority = assemblyPriority;
            InterfaceFullNames = interfaceFullNames;
            InterfaceMemberNames = interfaceMemberNames;
            Singleton = singleton;
            Scoped = scoped;
            Disposable = disposable;
            AsyncDisposable = asyncDisposable;
            IsPublic = isPublic;
            BooleanKey = booleanKey;
            Constructors = constructors;
            Lambda = lambda;
        }

        public bool Equals(InjectionData? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return TypeFullName == other.TypeFullName
                && TypeMemberName == other.TypeMemberName
                && AssemblyName == other.AssemblyName
                && AssemblyPriority == other.AssemblyPriority
                && InterfaceFullNames.SequenceEqual(other.InterfaceFullNames)
                && InterfaceMemberNames.SequenceEqual(other.InterfaceMemberNames)
                && Singleton == other.Singleton
                && Scoped == other.Scoped
                && Disposable == other.Disposable
                && AsyncDisposable == other.AsyncDisposable
                && IsPublic == other.IsPublic
                && BooleanKey == other.BooleanKey
                && Constructors.SequenceEqual(other.Constructors)
                && Equals(Lambda, other.Lambda);
        }

        public override bool Equals(object? obj) => obj is InjectionData other && Equals(other);
        public override int GetHashCode() => TypeFullName.GetHashCode();
    }

    internal sealed class ConstructorData : IEquatable<ConstructorData>
    {
        public ImmutableArray<ParameterData> Parameters { get; }

        public ConstructorData(ImmutableArray<ParameterData> parameters)
        {
            Parameters = parameters;
        }

        public bool Equals(ConstructorData? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return Parameters.SequenceEqual(other.Parameters);
        }

        public override bool Equals(object? obj) => obj is ConstructorData other && Equals(other);
        public override int GetHashCode() => Parameters.Length;
    }

    internal sealed class ParameterData : IEquatable<ParameterData>
    {
        private readonly string m_lookupTypeName;

        public string TypeFullName { get; }
        public string TypeMemberName { get; }
        public bool HasExplicitDefault { get; }
        public bool IsParams { get; }
        public string Name { get; }                      // parameter.Name
        public CollectionKind CollectionKind { get; }
        public string? CollectionElementFullName { get; }
        public string? CollectionElementMemberName { get; }
        public bool IsNullable { get; }
        public bool IsNullableValueType { get; }

        public bool IsCollection => CollectionKind != CollectionKind.None;

        /// <summary>The service type to look up for this parameter, removing only reference-type nullable annotations.</summary>
        public string LookupTypeName => m_lookupTypeName;

        public ParameterData(
            string typeFullName, string typeMemberName,
            bool hasExplicitDefault, bool isParams, string name,
            CollectionKind collectionKind, string? collectionElementFullName, string? collectionElementMemberName,
            bool isNullable, bool isNullableValueType, string? lookupTypeName = null)
        {
            TypeFullName = typeFullName;
            TypeMemberName = typeMemberName;
            m_lookupTypeName = lookupTypeName ?? (isNullable && !isNullableValueType ? typeFullName.TrimEnd('?') : typeFullName);
            HasExplicitDefault = hasExplicitDefault;
            IsParams = isParams;
            Name = name;
            CollectionKind = collectionKind;
            CollectionElementFullName = collectionElementFullName;
            CollectionElementMemberName = collectionElementMemberName;
            IsNullable = isNullable;
            IsNullableValueType = isNullableValueType;
        }

        public bool Equals(ParameterData? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return TypeFullName == other.TypeFullName
                && TypeMemberName == other.TypeMemberName
                && HasExplicitDefault == other.HasExplicitDefault
                && IsParams == other.IsParams
                && Name == other.Name
                && CollectionKind == other.CollectionKind
                && CollectionElementFullName == other.CollectionElementFullName
                && CollectionElementMemberName == other.CollectionElementMemberName
                && IsNullable == other.IsNullable
                && IsNullableValueType == other.IsNullableValueType;
        }

        public override bool Equals(object? obj) => obj is ParameterData other && Equals(other);
        public override int GetHashCode() => TypeFullName.GetHashCode();
    }

    internal sealed class LambdaData : IEquatable<LambdaData>
    {
        public bool IsMethod { get; }
        public string ContainingTypeFullName { get; }
        public string ContainingTypeMemberName { get; }
        public string MemberName { get; }                // method or property name
        public ImmutableArray<ParameterData> MethodParameters { get; }  // empty for property
        public ImmutableArray<string> GenericTypeArguments { get; }

        public LambdaData(
            bool isMethod, string containingTypeFullName, string containingTypeMemberName,
            string memberName, ImmutableArray<ParameterData> methodParameters,
            ImmutableArray<string> genericTypeArguments)
        {
            IsMethod = isMethod;
            ContainingTypeFullName = containingTypeFullName;
            ContainingTypeMemberName = containingTypeMemberName;
            MemberName = memberName;
            MethodParameters = methodParameters;
            GenericTypeArguments = genericTypeArguments;
        }

        public bool Equals(LambdaData? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return IsMethod == other.IsMethod
                && ContainingTypeFullName == other.ContainingTypeFullName
                && ContainingTypeMemberName == other.ContainingTypeMemberName
                && MemberName == other.MemberName
                && MethodParameters.SequenceEqual(other.MethodParameters)
                && GenericTypeArguments.SequenceEqual(other.GenericTypeArguments);
        }

        public override bool Equals(object? obj) => obj is LambdaData other && Equals(other);
        public override int GetHashCode() => ContainingTypeFullName.GetHashCode();
    }

    /// <summary>
    /// A requested <c>IMap&lt;TKey, TResult&gt;</c> and the closed generic services it maps to.
    /// An ambiguous map is not generated; it only produces a diagnostic if a selected constructor needs it.
    /// </summary>
    internal sealed class MapData : IEquatable<MapData>
    {
        public string ServiceTypeFullName { get; }
        public string MemberName { get; }
        public string KeyTypeFullName { get; }
        public string ResultTypeFullName { get; }
        public ImmutableArray<MapEntry> Entries { get; }
        public ImmutableArray<string> AmbiguousFamilies { get; }

        public bool IsAmbiguous => !AmbiguousFamilies.IsEmpty;

        public MapData(
            string serviceTypeFullName, string memberName, string keyTypeFullName, string resultTypeFullName,
            ImmutableArray<MapEntry> entries, ImmutableArray<string> ambiguousFamilies)
        {
            ServiceTypeFullName = serviceTypeFullName;
            MemberName = memberName;
            KeyTypeFullName = keyTypeFullName;
            ResultTypeFullName = resultTypeFullName;
            Entries = entries;
            AmbiguousFamilies = ambiguousFamilies;
        }

        public bool Equals(MapData? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return ServiceTypeFullName == other.ServiceTypeFullName
                && MemberName == other.MemberName
                && KeyTypeFullName == other.KeyTypeFullName
                && ResultTypeFullName == other.ResultTypeFullName
                && Entries.SequenceEqual(other.Entries)
                && AmbiguousFamilies.SequenceEqual(other.AmbiguousFamilies);
        }

        public override bool Equals(object? obj) => obj is MapData other && Equals(other);
        public override int GetHashCode() => ServiceTypeFullName.GetHashCode();
    }

    /// <summary>One key of a <see cref="MapData"/>: the key type and the closed service registered for it.</summary>
    internal sealed class MapEntry : IEquatable<MapEntry>
    {
        public string KeyTypeFullName { get; }
        public string KeyMemberName { get; }
        public string ServiceTypeFullName { get; }

        public MapEntry(string keyTypeFullName, string keyMemberName, string serviceTypeFullName)
        {
            KeyTypeFullName = keyTypeFullName;
            KeyMemberName = keyMemberName;
            ServiceTypeFullName = serviceTypeFullName;
        }

        public bool Equals(MapEntry? other) =>
            other is not null
            && KeyTypeFullName == other.KeyTypeFullName
            && KeyMemberName == other.KeyMemberName
            && ServiceTypeFullName == other.ServiceTypeFullName;

        public override bool Equals(object? obj) => obj is MapEntry other && Equals(other);
        public override int GetHashCode() => KeyTypeFullName.GetHashCode();
    }
}
