namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>Folders for files a test writes: beside the test build (never the system's temp folder), deleted by the test.</summary>
static class Scratch
{
    public static DirectoryInfo Folder() =>
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N")));
}
