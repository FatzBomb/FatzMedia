using System.Globalization;
using FatzMedia.Audio;

const string Usage = "usage: PlayFile <audio file> [--balance -1..1] [--mpx off|left|right] [--vocal 0..1] [--bass hz]";

if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
{
    Console.Error.WriteLine(Usage);
    return 1;
}

// Optional karaoke audio: stereo balance, which channel of a multiplex (MPX) track is heard, vocal removal.
float? balance = null, vocal = null, bass = null;
MpxMode? mpx = null;
for (var i = 1; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length || !TryParseOption(args[i], args[i + 1]))
    {
        Console.Error.WriteLine(Usage);
        return 1;
    }
}

try
{
    using var engine = AudioEngine.Create();
    using var output = engine.OpenOutput();           // system default device
    using var song = engine.OpenFile(args[0]);

    var info = song.Info;
    Console.WriteLine($"{info.Codec} / {info.Container}, {info.Format.SampleRate} Hz, {info.Format.Channels} ch, duration {info.Duration}");

    if (balance is { } b) song.Pan = b;                // -1 left side only, 1 right side only, 0 both as they are
    if (mpx is { } m) song.Mpx = m;                    // which channel of the file plays on both speakers
    if (vocal is { } v) song.VocalRemoval = v;         // 0 off .. 1 strongest
    if (bass is { } hz) song.VocalRemovalBassHz = hz;  // bass below this stays (default 150)

    var ended = new ManualResetEventSlim();
    song.Ended += (_, _) => ended.Set();               // raised on a native thread

    song.PlayOn(output);

    // The event is the primary signal; polling State covers builds without event support.
    while (!ended.Wait(250) && song.State != StreamState.Ended)
        Console.Write($"\r{song.Position:mm\\:ss\\.f} / {info.Duration:mm\\:ss\\.f}   ");

    Console.WriteLine("\nDone.");
    return 0;
}
catch (AudioException ex)
{
    Console.Error.WriteLine($"FatzMedia.Audio error {ex.ErrorCode}: {ex.Message}");
    return 2;
}

bool TryParseOption(string name, string value)
{
    switch (name)
    {
        case "--balance" when TryNumber(value, -1, 1, out var number):
            balance = number;
            return true;
        case "--vocal" when TryNumber(value, 0, 1, out var number):
            vocal = number;
            return true;
        case "--bass" when TryNumber(value, 0, 2000, out var number):
            bass = number;
            return true;
        case "--mpx":
            mpx = value.ToLowerInvariant() switch
            {
                "off" => MpxMode.Off,
                "left" => MpxMode.LeftToBoth,
                "right" => MpxMode.RightToBoth,
                _ => null,
            };
            return mpx is not null;
        default:
            return false;
    }
}

static bool TryNumber(string text, float min, float max, out float number) =>
    float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && number >= min && number <= max;
