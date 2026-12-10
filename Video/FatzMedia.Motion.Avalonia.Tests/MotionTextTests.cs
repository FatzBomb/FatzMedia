using System.Text.Json.Nodes;

namespace FatzMedia.Motion.Avalonia.Tests;

public sealed class MotionTextTests
{
    // Two text layers ("Title" with a placeholder, "Name" with plain text) and a precomposition with one more.
    const string Json = """
        {
          "v": "5.7.4", "fr": 30, "ip": 0, "op": 30, "w": 100, "h": 100,
          "assets": [
            { "id": "comp", "layers": [
              { "ty": 5, "nm": "Inner", "t": { "d": { "k": [ { "s": { "t": "Inner {Round}" }, "t": 0 } ] } } }
            ] },
            { "id": "image", "p": "picture.png", "u": "" }
          ],
          "layers": [
            { "ty": 5, "nm": "Title", "t": { "d": { "k": [ { "s": { "t": "Round {Round}: {Topic}" }, "t": 0 }, { "s": { "t": "Again {Round}" }, "t": 10 } ] } } },
            { "ty": 5, "nm": "Name", "t": { "d": { "k": [ { "s": { "t": "Somebody" }, "t": 0 } ] } } },
            { "ty": 4, "nm": "Round", "shapes": [] }
          ]
        }
        """;

    [Fact]
    public void NoSwaps_ReturnTheSameText()
    {
        Assert.Same(Json, MotionText.Apply(Json, null));
        Assert.Same(Json, MotionText.Apply(Json, new Dictionary<string, string>()));
    }

    [Fact]
    public void Placeholders_AreReplacedInEveryKeyframeAndPrecomposition()
    {
        var result = Texts(MotionText.Apply(Json, new Dictionary<string, string> { ["Round"] = "3", ["Topic"] = "Movies" }));

        Assert.Equal(["Inner 3", "Round 3: Movies", "Again 3", "Somebody"], result);
    }

    [Fact]
    public void ALayerName_ReplacesTheWholeText()
    {
        var result = Texts(MotionText.Apply(Json, new Dictionary<string, string> { ["Name"] = "Team Awesome" }));

        Assert.Equal(["Inner {Round}", "Round {Round}: {Topic}", "Again {Round}", "Team Awesome"], result);
    }

    [Fact]
    public void OnlyTextLayersChange()
    {
        // "Round" is also a shape layer's name: shape layers have no text and are left alone.
        var result = JsonNode.Parse(MotionText.Apply(Json, new Dictionary<string, string> { ["Round"] = "3" }))!;

        Assert.Equal(4, result["layers"]![2]!["ty"]!.GetValue<int>());
        Assert.Null(result["layers"]![2]!["t"]);
    }

    [Fact]
    public void NewLines_BecomeLottieLineBreaks()
    {
        var result = Texts(MotionText.Apply(Json, new Dictionary<string, string> { ["Name"] = "Two\nlines\r\nhere" }));

        Assert.Equal("Two\rlines\rhere", result[^1]);
    }

    [Fact]
    public void UnknownKeys_ChangeNothing()
    {
        Assert.Same(Json, MotionText.Apply(Json, new Dictionary<string, string> { ["Missing"] = "x" }));
    }

    [Fact]
    public void FindKeys_ListsTextLayerNamesAndPlaceholders()
    {
        Assert.Equal(["Title", "{Round}", "{Topic}", "Name", "Inner"], MotionText.FindKeys(Json));
    }

    [Fact]
    public void ParsePairs_ReadsTheTestPlayersBox()
    {
        var swaps = MotionText.ParsePairs(" Cat1 = Movies ; Cat2=Music\nbroken; =x; Cat1=Film; Note=a=b ");

        Assert.Equal(3, swaps.Count);
        Assert.Equal("Film", swaps["Cat1"]);
        Assert.Equal("Music", swaps["Cat2"]);
        Assert.Equal("a=b", swaps["Note"]);
        Assert.Empty(MotionText.ParsePairs("  "));
    }

    [Fact]
    public void NotJson_IsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() => MotionText.Apply("not json", new Dictionary<string, string> { ["a"] = "b" }));
        Assert.Throws<InvalidDataException>(() => MotionText.FindKeys("[1, 2]"));
    }

    [Fact]
    public void TheSamples_OfferTheirKeys()
    {
        var panels = MotionText.FindKeys(File.ReadAllText(Samples.CategoryPanels));
        for (var n = 1; n <= 6; n++)
        {
            Assert.Contains($"Cat{n}", panels);
            Assert.Contains($"{{Cat{n}}}", panels);
        }

        Assert.Contains("{Team}", MotionText.FindKeys(File.ReadAllText(Samples.CorrectBurst)));
    }

    // Every text in file order: precomposition layers first (assets come before layers in the file), then the layers.
    static List<string> Texts(string json)
    {
        var root = JsonNode.Parse(json)!;
        var layers = root["assets"]!.AsArray().SelectMany(asset => asset!["layers"]?.AsArray() ?? [])
            .Concat(root["layers"]!.AsArray());
        return [.. layers
            .Where(layer => layer!["ty"]!.GetValue<int>() == 5)
            .SelectMany(layer => layer!["t"]!["d"]!["k"]!.AsArray())
            .Select(keyframe => keyframe!["s"]!["t"]!.GetValue<string>())];
    }
}
