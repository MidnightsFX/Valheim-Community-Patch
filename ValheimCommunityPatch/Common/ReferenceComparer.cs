using System.Collections.Generic;
using System.Runtime.CompilerServices;

#pragma warning disable IDE0130
namespace ValheimCommunityPatch {
#pragma warning restore IDE0130

    /// <summary>
    /// Compares keys by reference. For Unity objects this avoids their own equality, a native call on
    /// every probe, and ids, which Unity may reuse once an object is gone.
    /// </summary>
    internal sealed class ReferenceComparer : IEqualityComparer<object> {
        internal static readonly ReferenceComparer Instance = new ReferenceComparer();

        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
