using System.IO.Compression;
using System.Text;
using Avalonia.Media;

namespace FatzMedia.Backdrops.Avalonia.Tests;

/// <summary>Reading and writing <c>.backdrop</c> files.</summary>
public sealed class BackdropFileTests
{
    static readonly Backdrop Full = new()
    {
        Name = "Blue stage curtain",
        Shader = Shaders.Split,
        Speed = 0.75,
        MaxDrawnWidth = 1280,
        Colours = [new BackdropColour("left", "Shadows", Color.FromRgb(0, 3, 15)), new BackdropColour("right", "Shine", Color.FromRgb(168, 224, 255))],
        Numbers = [new BackdropNumber("pleats", "Pleats", 63, 30, 120)],
    };

    [Fact]
    public void WriteThenRead_GivesTheSameBackdrop()
    {
        using var stream = new MemoryStream();
        BackdropFile.Write(Full, stream);
        stream.Position = 0;

        Assert.Equal(Full, BackdropFile.Read(stream));
    }

    [Fact]
    public void SaveThenLoad_GivesTheSameBackdrop_AndLeavesNoPartFile()
    {
        var folder = Scratch.Folder();
        try
        {
            var path = Path.Combine(folder.FullName, "curtain" + BackdropFile.Extension);
            BackdropFile.Save(Full, path);
            BackdropFile.Save(Full with { Speed = 2 }, path);

            Assert.Equal(Full with { Speed = 2 }, BackdropFile.Load(path));
            Assert.Equal([path], Directory.GetFiles(folder.FullName));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheFile_IsAZipOfTwoTextParts()
    {
        using var stream = new MemoryStream();
        BackdropFile.Write(Full, stream);
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        Assert.Equal(["backdrop.json", "shader.sksl"], zip.Entries.Select(e => e.FullName).Order());
        using var reader = new StreamReader(zip.GetEntry("backdrop.json")!.Open());
        var json = reader.ReadToEnd();
        Assert.Contains("\"value\": \"#00030F\"", json, StringComparison.Ordinal);
        Assert.Contains("\"maxDrawnWidth\": 1280", json, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyFormatAndName_AreRequired()
    {
        var backdrop = BackdropFile.Parse("""{ "format": 1, "name": "Plain" }""", Shaders.Timed);

        Assert.Equal("Plain", backdrop.Name);
        Assert.Equal(1, backdrop.Speed);
        Assert.Equal(0, backdrop.MaxDrawnWidth);
        Assert.Empty(backdrop.Colours);
        Assert.Empty(backdrop.Numbers);
    }

    [Fact]
    public void ALabel_DefaultsToTheUniform_AndANumberIsKeptInItsRange()
    {
        var backdrop = BackdropFile.Parse(
            """{ "format": 1, "name": "N", "colours": [ { "uniform": "tint", "value": "#FF8000" } ], "numbers": [ { "uniform": "level", "value": 9, "min": 0, "max": 1 } ] }""",
            Shaders.Level);

        Assert.Equal(new BackdropColour("tint", "tint", Color.FromRgb(255, 128, 0)), backdrop.Colours[0]);
        Assert.Equal(1, backdrop.Numbers[0].Value);
    }

    [Theory]
    [InlineData("""{ "format": 2, "name": "Future" }""", "newer program")]
    [InlineData("""{ "name": "No format" }""", "'format'")]
    [InlineData("""{ "format": 1 }""", "'name'")]
    [InlineData("""{ "format": 1, "name": "N", "speed": -1 }""", "speed")]
    [InlineData("""{ "format": 1, "name": "N", "colours": [ { "uniform": "tint", "value": "not a colour" } ] }""", "not a colour")]
    [InlineData("""{ "format": 1, "name": "N", "numbers": [ { "uniform": "level", "value": 1, "min": 2, "max": 0 } ] }""", "range")]
    [InlineData("""{ "format": "one", "name": "N" }""", "damaged")]
    [InlineData("""{ "format": 1, "name": "N", "colours": "red" }""", "not a list")]
    [InlineData("not json", "damaged")]
    public void DamagedSettings_AreRefusedWithAReason(string json, string reason)
    {
        var error = Assert.Throws<InvalidDataException>(() => BackdropFile.Parse(json, Shaders.Solid));

        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatIsNotABackdrop_IsRefused()
    {
        using var notZip = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        Assert.Contains("not a zip", Assert.Throws<InvalidDataException>(() => BackdropFile.Read(notZip)).Message, StringComparison.Ordinal);

        using var otherZip = new MemoryStream();
        using (var zip = new ZipArchive(otherZip, ZipArchiveMode.Create, leaveOpen: true))
            zip.CreateEntry("readme.txt");
        otherZip.Position = 0;
        Assert.Contains("backdrop.json", Assert.Throws<InvalidDataException>(() => BackdropFile.Read(otherZip)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AHugePart_IsRefused()
    {
        using var stream = new MemoryStream();
        BackdropFile.Write(Full with { Shader = new string(' ', (1024 * 1024) + 1) }, stream);
        stream.Position = 0;

        Assert.Contains("too large", Assert.Throws<InvalidDataException>(() => BackdropFile.Read(stream)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Backdrops\Curtain.backdrop", true)]
    [InlineData("curtain.BACKDROP", true)]
    [InlineData("curtain.mp4", false)]
    [InlineData("backdrop", false)]
    [InlineData(null, false)]
    public void IsBackdrop_GoesByTheExtension(string? path, bool expected) => Assert.Equal(expected, BackdropFile.IsBackdrop(path));

    [Fact]
    public void WithColourAndWithNumber_ChangeOneValue()
    {
        var changed = Full.WithColour("right", Colors.Red).WithNumber("pleats", 500);

        Assert.Equal(Colors.Red, changed.Colours[1].Value);
        Assert.Equal(Full.Colours[0], changed.Colours[0]);
        Assert.Equal(120, changed.Numbers[0].Value);
        Assert.NotEqual(Full, changed);
        Assert.Equal(Full, Full with { Colours = [.. Full.Colours] });
    }
}
