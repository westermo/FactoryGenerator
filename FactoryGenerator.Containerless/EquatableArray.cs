using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace FactoryGenerator.Containerless
{
    /// <summary>An <see cref="ImmutableArray{T}"/> with value equality, so it can key incremental pipeline caching.</summary>
    internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T> where T : IEquatable<T>
    {
        private readonly ImmutableArray<T> m_items;

        public EquatableArray(ImmutableArray<T> items)
        {
            m_items = items;
        }

        private ImmutableArray<T> Items => m_items.IsDefault ? ImmutableArray<T>.Empty : m_items;

        public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);
        public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);
        public override int GetHashCode() => Items.Aggregate(Items.Length, (hash, item) => (hash * 397) ^ item.GetHashCode());

        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
