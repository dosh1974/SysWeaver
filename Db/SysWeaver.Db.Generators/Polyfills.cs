using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// Enables init accessors / records on netstandard2.0
    /// </summary>
    static class IsExternalInit
    {
    }
}

namespace SysWeaver.Db.Generators
{
    /// <summary>
    /// An immutable array with value equality (incremental generator models must be equatable)
    /// </summary>
    readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T> where T : IEquatable<T>
    {
        public EquatableArray(ImmutableArray<T> items)
        {
            Items = items.IsDefault ? ImmutableArray<T>.Empty : items;
        }

        public EquatableArray(IEnumerable<T> items)
        {
            Items = items == null ? ImmutableArray<T>.Empty : ImmutableArray.CreateRange(items);
        }

        readonly ImmutableArray<T> Items;

        public int Count => Items.IsDefault ? 0 : Items.Length;

        public T this[int index] => Items[index];

        public bool Equals(EquatableArray<T> other)
        {
            var a = Items.IsDefault ? ImmutableArray<T>.Empty : Items;
            var b = other.Items.IsDefault ? ImmutableArray<T>.Empty : other.Items;
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; ++i)
            {
                var x = a[i];
                var y = b[i];
                if (x == null ? y != null : !x.Equals(y))
                    return false;
            }
            return true;
        }

        public override bool Equals(Object obj) => obj is EquatableArray<T> o && Equals(o);

        public override int GetHashCode()
        {
            if (Items.IsDefault)
                return 0;
            int h = 17;
            foreach (var x in Items)
                h = unchecked(h * 31 + (x == null ? 0 : x.GetHashCode()));
            return h;
        }

        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)(Items.IsDefault ? ImmutableArray<T>.Empty : Items)).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
