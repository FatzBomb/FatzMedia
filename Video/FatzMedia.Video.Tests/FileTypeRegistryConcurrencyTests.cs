using System.Collections.Concurrent;
using FatzMedia.Video.Core.Configuration;
using FatzMedia.Video.Core.Files;

namespace FatzMedia.Video.Tests;

/// <summary>
/// The extension sets are process-wide: one player's engine or FFmpeg registers its extensions while another player is
/// built or looks one up.
/// </summary>
[Collection("File type registry")]
public sealed class FileTypeRegistryConcurrencyTests
{
    [Fact]
    public async Task PlayersBuiltAndSwitched_WhileFileTypesAreRegistered_AllSucceed()
    {
        using var done = new CancellationTokenSource();
        var token = done.Token;
        var registering = Task.Run(() =>
        {
            for (var i = 0; !token.IsCancellationRequested; i++)
            {
                var extension = $".fbrace{i % 50}";
                if (!FileTypes.Add(FileTypes.Video, extension))
                    _ = FileTypes.Remove(FileTypes.Video, extension);
                if (!FileTypes.Add(FileTypes.Audio, extension))
                    _ = FileTypes.Remove(FileTypes.Audio, extension);
            }
        });
        var failures = new ConcurrentQueue<string>();
        try
        {
            for (var i = 0; i < 100; i++)
            {
                try
                {
                    using var player = new PlayerCore(new PlayerModeSwitchTests.SwitchTestPlatformFactory(), MediaPlayerConfiguration.Auto, []);
                    player.MediaDiagnostic += (_, e) =>
                    {
                        if (e.Level == MediaDiagnosticLevel.Error)
                            failures.Enqueue(e.Message);
                    };
                    foreach (var mode in new[] { MediaPlayerMode.Background, MediaPlayerMode.Audio, MediaPlayerMode.Full })
                    {
                        if (!await player.SetModeAsync(mode))
                            failures.Enqueue($"The switch to {mode} returned false.");
                    }

                    await player.FlushControlOperationsAsync();
                }
                catch (InvalidOperationException ex)
                {
                    failures.Enqueue($"Building a player: {ex.Message}");
                }
            }
        }
        finally
        {
            await done.CancelAsync();
            await registering;
            for (var i = 0; i < 50; i++)
            {
                _ = FileTypes.Remove(FileTypes.Video, $".fbrace{i}");
                _ = FileTypes.Remove(FileTypes.Audio, $".fbrace{i}");
            }
        }

        Assert.True(failures.IsEmpty, $"{failures.Count} failures, such as: {string.Join(" | ", failures.Distinct().Take(4))}");
    }
}
