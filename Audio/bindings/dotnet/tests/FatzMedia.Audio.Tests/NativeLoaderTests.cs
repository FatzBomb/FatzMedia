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
    public void ALibraryWithoutTheFunctions_ListsThem()
    {
        // Nothing exported: every declared function is reported, sorted, once.
        var missing = NativeLoader.MissingFunctions(_ => false);
        Assert.Contains("fa_version", missing);
        Assert.Contains("fa_stream_set_mpx", missing);
        Assert.Equal(missing.OrderBy(n => n, StringComparer.Ordinal), missing);
        Assert.Equal(missing.Count, missing.Distinct().Count());
    }

    [Fact]
    public void AnOlderLibrary_ListsOnlyTheFunctionItLacks()
    {
        // A library built before fa_stream_set_mpx existed: everything else is there.
        Assert.Equal(["fa_stream_set_mpx"], NativeLoader.MissingFunctions(name => name != "fa_stream_set_mpx"));
    }
}
