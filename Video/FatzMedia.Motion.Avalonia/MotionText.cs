using System.Text.Json;
using System.Text.Json.Nodes;

namespace FatzMedia.Motion.Avalonia;

/// <summary>
/// Puts the caller's words into a Lottie animation's text layers before it is loaded, so one animation file
/// can show different text on every play (a game's category names, a team or singer name).
/// </summary>
/// <remarks>
/// <para>Two ways to aim a swap, both by key:</para>
/// <list type="bullet">
/// <item><description><b>Layer name.</b> A text layer whose name (<c>nm</c>) equals the key shows the value instead of
/// its own text.</description></item>
/// <item><description><b>Placeholder.</b> Any text that contains <c>{key}</c> has it replaced by the value, so
/// "Round {Round}" becomes "Round 3".</description></item>
/// </list>
/// <para>Keys match exactly (case-sensitive). A new line in a value becomes a Lottie line break. Text layers in
/// precompositions (<c>assets</c>) are covered too. Text drawn from glyph shapes stored in the file (<c>chars</c>)
/// can only show letters the file contains; text drawn from fonts can show any.</para>
/// </remarks>
public static class MotionText
{
    const int TextLayerType = 5;

    /// <summary>Returns the animation JSON with the swaps applied, or the same string when there is nothing to swap.</summary>
    /// <param name="json">The Lottie JSON.</param>
    /// <param name="swaps">The words to put in, by layer name or placeholder key; null or empty changes nothing.</param>
    /// <exception cref="InvalidDataException">The JSON could not be read.</exception>
    public static string Apply(string json, IReadOnlyDictionary<string, string>? swaps)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (swaps is null || swaps.Count == 0)
            return json;

        var root = Parse(json);
        return Apply(root, swaps) ? root.ToJsonString() : json;
    }

    /// <summary>Applies the swaps to a parsed animation in place; true when any text changed.</summary>
    internal static bool Apply(JsonObject root, IReadOnlyDictionary<string, string> swaps)
    {
        var changed = ApplyToLayers(root["layers"] as JsonArray, swaps);
        if (root["assets"] is JsonArray assets)
        {
            foreach (var asset in assets.OfType<JsonObject>())
                changed |= ApplyToLayers(asset["layers"] as JsonArray, swaps);
        }

        return changed;
    }

    /// <summary>The names of the animation's text layers and the placeholder keys in their text, in file order.</summary>
    /// <remarks>For tools and test players: shows what a file can take as swaps.</remarks>
    /// <exception cref="InvalidDataException">The JSON could not be read.</exception>
    public static IReadOnlyList<string> FindKeys(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return FindKeys(Parse(json));
    }

    internal static IReadOnlyList<string> FindKeys(JsonObject root)
    {
        var keys = new List<string>();
        Collect(root["layers"] as JsonArray, keys);
        if (root["assets"] is JsonArray assets)
        {
            foreach (var asset in assets.OfType<JsonObject>())
                Collect(asset["layers"] as JsonArray, keys);
        }

        return keys;
    }

    /// <summary>Reads "key=value" pairs separated by semicolons or new lines (the test players' swap box).</summary>
    /// <remarks>Blank parts and parts without "=" are skipped; a later key replaces an earlier one.</remarks>
    public static Dictionary<string, string> ParsePairs(string? text)
    {
        var swaps = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
            return swaps;

        foreach (var part in text.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
                continue;
            var key = part[..equals].Trim();
            if (key.Length > 0)
                swaps[key] = part[(equals + 1)..].Trim();
        }

        return swaps;
    }

    internal static JsonObject Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException("A Lottie animation is a JSON object; this file holds something else.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The animation is not valid JSON: {ex.Message}", ex);
        }
    }

    static bool ApplyToLayers(JsonArray? layers, IReadOnlyDictionary<string, string> swaps)
    {
        if (layers is null)
            return false;

        var changed = false;
        foreach (var layer in layers.OfType<JsonObject>())
        {
            if (!IsTextLayer(layer))
                continue;

            var name = layer["nm"]?.GetValueKind() == JsonValueKind.String ? layer["nm"]!.GetValue<string>() : null;
            var whole = name is not null && swaps.TryGetValue(name, out var value) ? ToLottieText(value) : null;
            foreach (var document in TextDocuments(layer))
            {
                var text = document["t"]?.GetValueKind() == JsonValueKind.String ? document["t"]!.GetValue<string>() : null;
                var updated = whole ?? (text is null ? null : ReplacePlaceholders(text, swaps));
                if (updated is not null && updated != text)
                {
                    document["t"] = updated;
                    changed = true;
                }
            }
        }

        return changed;
    }

    static void Collect(JsonArray? layers, List<string> keys)
    {
        if (layers is null)
            return;

        foreach (var layer in layers.OfType<JsonObject>())
        {
            if (!IsTextLayer(layer))
                continue;
            if (layer["nm"]?.GetValueKind() == JsonValueKind.String)
                AddOnce(keys, layer["nm"]!.GetValue<string>());
            foreach (var document in TextDocuments(layer))
            {
                if (document["t"]?.GetValueKind() != JsonValueKind.String)
                    continue;
                var text = document["t"]!.GetValue<string>();
                var start = text.IndexOf('{', StringComparison.Ordinal);
                while (start >= 0)
                {
                    var end = text.IndexOf('}', start + 1);
                    if (end < 0)
                        break;
                    if (end > start + 1)
                        AddOnce(keys, "{" + text[(start + 1)..end] + "}");
                    start = text.IndexOf('{', end + 1);
                }
            }
        }
    }

    static void AddOnce(List<string> keys, string key)
    {
        if (!keys.Contains(key, StringComparer.Ordinal))
            keys.Add(key);
    }

    static bool IsTextLayer(JsonObject layer) =>
        layer["ty"] is JsonValue type && type.TryGetValue<int>(out var kind) && kind == TextLayerType;

    // A text layer's text: t.d.k[*].s (one text document per keyframe; most files have one).
    static IEnumerable<JsonObject> TextDocuments(JsonObject layer)
    {
        // Pattern checks, not ?[] indexing: indexing a JSON value that is not an object throws.
        if (layer["t"] is not JsonObject textData || textData["d"] is not JsonObject documentData
            || documentData["k"] is not JsonArray keyframes)
            yield break;
        foreach (var keyframe in keyframes.OfType<JsonObject>())
        {
            if (keyframe["s"] is JsonObject document)
                yield return document;
        }
    }

    // One pass over the original text: a value that itself contains "{key}" is put in as it is, not swapped again.
    static string ReplacePlaceholders(string text, IReadOnlyDictionary<string, string> swaps)
    {
        if (!text.Contains('{', StringComparison.Ordinal))
            return text;

        var result = new System.Text.StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            var start = text.IndexOf('{', index);
            var end = start < 0 ? -1 : text.IndexOf('}', start + 1);
            if (end < 0)
                break;
            // The nearest '{' before the '}' opens the placeholder.
            start = text.LastIndexOf('{', end - 1, end - start);
            result.Append(text, index, start - index);
            if (swaps.TryGetValue(text[(start + 1)..end], out var value))
                result.Append(ToLottieText(value));
            else
                result.Append(text, start, end - start + 1);
            index = end + 1;
        }

        result.Append(text, index, text.Length - index);
        return result.ToString();
    }

    // Lottie breaks lines with a carriage return.
    static string ToLottieText(string value) => value.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');
}
