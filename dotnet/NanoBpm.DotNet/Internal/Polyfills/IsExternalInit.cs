#if !NET5_0_OR_GREATER

// Polyfill for C# 9 init-only properties and records on .NET Standard 2.0.
// The compiler requires this type to exist for 'init' accessors.

using System.ComponentModel;

namespace System.Runtime.CompilerServices
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    internal static class IsExternalInit { }
}

#endif
