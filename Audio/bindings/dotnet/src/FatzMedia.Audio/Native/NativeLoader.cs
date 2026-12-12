using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FatzMedia.Audio.Native;

/// <summary>
/// Resolves the <c>fatzaudio</c> native library. The default .NET probing (which understands the
/// <c>runtimes/&lt;rid&gt;/native</c> layout of NuGet packages) runs first; if it fails the application
/// directory and the assembly directory are checked as well.
/// </summary>
static class NativeLoader
{
    static readonly object Gate = new();
    static volatile bool _loaded, _versionChecked;
    static string? _versionError;

    /// <summary>
    /// Sets up loading and, on first use, checks that the native library has this binding's
    /// major.minor version (before 1.0 a minor version may change the ABI, see CHANGELOG.md).
    /// Every entry point that calls into the library goes through here.
    /// </summary>
    /// <exception cref="InvalidOperationException">The native library is another major.minor version, or lacks
    /// functions this binding calls (an older build of the same version).</exception>
    public static void EnsureInitialized()
    {
        EnsureLoaded();
        if (!_versionChecked)
        {
            lock (Gate)
            {
                if (!_versionChecked)
                {
                    // A missing library throws DllNotFoundException here and is checked again next time.
                    var native = Unpack(NativeMethods.fa_version());
                    _versionError = VersionMismatch(native, BindingVersion) ?? MissingFunctionsError(native);
                    _versionChecked = true;
                }
            }
        }
        if (_versionError is not null) throw new InvalidOperationException(_versionError);
    }

    /// <summary>Sets up loading without the version check, for reporting the native version or an error text.</summary>
    public static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            NativeLibrary.SetDllImportResolver(typeof(NativeLoader).Assembly, Resolve);
            if (OperatingSystem.IsAndroid()) SetJavaVmFromRuntime();
            _loaded = true;
        }
    }

    /// <summary>The version this binding was built for: the assembly version, which comes from FA_VERSION_*.</summary>
    public static Version BindingVersion
    {
        get
        {
            var v = typeof(NativeLoader).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static Version Unpack(uint v) => new((int)(v >> 16), (int)((v >> 8) & 0xFF), (int)(v & 0xFF));

    /// <summary>Null when <paramref name="native"/> can be used with <paramref name="binding"/>, else the error text.</summary>
    internal static string? VersionMismatch(Version native, Version binding) =>
        native.Major == binding.Major && native.Minor == binding.Minor ? null
        : $"The native fatzaudio library is version {native}, but this FatzMedia.Audio package needs {binding.Major}.{binding.Minor}.x. Use the native library from the same package.";

    /// <summary>
    /// The error text when the loaded library lacks functions this binding calls, else null. The version number alone
    /// cannot catch this: a library built before a function was added has the same version, and the first call to
    /// that function would fail with a bare EntryPointNotFoundException.
    /// </summary>
    static string? MissingFunctionsError(Version native)
    {
        var handle = LibraryHandle();
        if (handle == 0) return null; // the version call just worked, so the library is loaded; nothing to compare on
        var missing = MissingFunctions(handle);
        if (missing.Count == 0) return null;
        var where = LoadedLibraryPath();
        return $"The native fatzaudio library{(where is null ? "" : $" ({where})")} is older than this FatzMedia.Audio {BindingVersion}: "
             + $"it has version {native} but lacks {missing.Count} function{(missing.Count == 1 ? "" : "s")} the package calls, "
             + $"such as {missing[0]}. Use the native library that comes in the same FatzMedia.Audio package "
             + "(or rebuild Audio from the same source) and remove any other copy of it from the app's output folder.";
    }

    /// <summary>The handle of the loaded native library (0 when it cannot be found), through the same resolver the calls use.</summary>
    internal static nint LibraryHandle() => Resolve("fatzaudio", typeof(NativeLoader).Assembly, null);

    /// <summary>The names of the <c>fa_*</c> functions declared in <see cref="NativeMethods"/> that the library at <paramref name="handle"/> does not export.</summary>
    internal static List<string> MissingFunctions(nint handle) => MissingFunctions(name => NativeLibrary.TryGetExport(handle, name, out _));

    /// <summary>The names of the declared <c>fa_*</c> functions for which <paramref name="exported"/> says no, sorted, each once.</summary>
    internal static List<string> MissingFunctions(Func<string, bool> exported)
    {
        var missing = new List<string>();
        foreach (var m in typeof(NativeMethods).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (m.Name.StartsWith("fa_", StringComparison.Ordinal) && !exported(m.Name) && !missing.Contains(m.Name))
                missing.Add(m.Name);
        }
        missing.Sort(StringComparer.Ordinal);
        return missing;
    }

    /// <summary>The file the library was loaded from, for error texts; null when it cannot be found (not every platform lists modules).</summary>
    static string? LoadedLibraryPath()
    {
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            foreach (System.Diagnostics.ProcessModule module in process.Modules)
                if (Path.GetFileName(module.FileName).Contains("fatzaudio", StringComparison.OrdinalIgnoreCase)) return module.FileName;
        }
        catch (Exception)
        {
            // Not allowed or not supported here: the text just leaves the path out.
        }
        return null;
    }

    /// <summary>
    /// HTTPS on Android runs on the app's Java VM. The native library finds it by itself from
    /// Android 12; for older versions this hands it over from .NET for Android's own runtime
    /// (looked up by reflection, so the binding needs no reference to Mono.Android).
    /// </summary>
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, "Java.Interop.JniRuntime", "Java.Interop")]
    static void SetJavaVmFromRuntime()
    {
        try
        {
            var runtimeType = Type.GetType("Java.Interop.JniRuntime, Java.Interop", throwOnError: false);
            var runtime = runtimeType?.GetProperty("CurrentRuntime", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var vm = runtime?.GetType().GetProperty("InvocationPointer", BindingFlags.Public | BindingFlags.Instance)?.GetValue(runtime);
            if (vm is nint p && p != 0) _ = NativeMethods.fa_android_set_java_vm(p);
        }
        catch (Exception)
        {
            // Not .NET for Android's runtime: the app can call AudioEngine.SetAndroidJavaVM.
        }
    }

    static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != "fatzaudio") return 0;

        if (NativeLibrary.TryLoad(name, assembly, searchPath, out var handle)) return handle;

        var file = OperatingSystem.IsWindows() ? "fatzaudio.dll"
                    : OperatingSystem.IsMacOS() ? "libfatzaudio.dylib"
                    : "libfatzaudio.so";

        foreach (var dir in CandidateDirectories(assembly))
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out handle)) return handle;
        }

        // .NET for iOS links the native framework into the app bundle (Frameworks/fatzaudio.framework).
        if (OperatingSystem.IsIOS() && NativeLibrary.TryLoad("@rpath/fatzaudio.framework/fatzaudio", out handle)) return handle;
        return 0; // let the runtime raise DllNotFoundException
    }

    static IEnumerable<string> CandidateDirectories(Assembly assembly)
    {
        var bases = new List<string> { AppContext.BaseDirectory };
        var asmDir = Path.GetDirectoryName(assembly.Location);
        if (!string.IsNullOrEmpty(asmDir)) bases.Add(asmDir);

        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            _ => "x64",
        };

        foreach (var b in bases)
        {
            yield return b;
            yield return Path.Combine(b, "runtimes", $"{os}-{arch}", "native");
        }
    }
}
