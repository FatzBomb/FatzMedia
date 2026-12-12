using System.Runtime.InteropServices;
using FatzMedia.Audio.Native;
using Xunit;

namespace FatzMedia.Audio.Tests;

/// <summary>The check that the native library has every function the binding calls (a stale library fails clearly, not with EntryPointNotFoundException).</summary>
public class NativeLoaderTests
{
    [Fact]
    public void TheLibraryNextToTheBinding_HasEveryFunction()
    {
        NativeLoader.EnsureInitialized();
        var handle = NativeLoader.LibraryHandle();
        Assert.NotEqual(0, handle);
        Assert.Empty(NativeLoader.MissingFunctions(handle));
    }

    [Fact]
    public void AnotherLibrary_ListsTheFunctionsItLacks()
    {
        // The test program itself has no fa_* functions: every declared one is reported, sorted, once.
        var missing = NativeLoader.MissingFunctions(NativeLibrary.GetMainProgramHandle());
        Assert.Contains("fa_version", missing);
        Assert.Contains("fa_stream_set_mpx", missing);
        Assert.Equal(missing.OrderBy(n => n, StringComparer.Ordinal), missing);
        Assert.Equal(missing.Count, missing.Distinct().Count());
    }
}
