namespace FatzMedia.Video.Linux.Tests;

/// <summary>
/// A test that needs the FatzAudio native library and the FFmpeg libraries. Where they are not there it is reported as
/// skipped, never as passed. A job that has them sets <c>FATZMEDIA_REQUIRE_NATIVE_TESTS=1</c>: the test then runs and
/// fails (see <see cref="FatzAudioDeckNativeTests"/>) when they turn out to be missing, so nothing skips there unseen.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NativeDeckFactAttribute : FactAttribute
{
    public const string RequireVariable = "FATZMEDIA_REQUIRE_NATIVE_TESTS";

    public NativeDeckFactAttribute()
    {
        if (Required)
            return;
        if (!FatzAudioNativeGroup.CanRun)
            Skip = "The FatzAudio native library is not here.";
        else if (FatzAudioVideoAudioNativeTests.FfmpegDirectory() is null)
            Skip = "The FFmpeg libraries are not here (FATZBOMB_FFMPEG_DIR / FATZBOMB_LINUX_FFMPEG_DIR).";
    }

    /// <summary>True in a job that must not skip these tests.</summary>
    public static bool Required => Environment.GetEnvironmentVariable(RequireVariable) == "1";
}
