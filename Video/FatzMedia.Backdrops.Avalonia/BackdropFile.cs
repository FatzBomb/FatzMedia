using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Media;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>
/// Reads and writes <c>.backdrop</c> files: a zip holding <c>backdrop.json</c> (name, speed, colours, numbers) and
/// <c>shader.sksl</c> (the shader). One file to copy, share or import; both parts are plain text inside.
/// </summary>
/// <remarks>
/// <para><c>backdrop.json</c>, format 1:</para>
/// <code>
/// {
///   "format": 1,
///   "name": "Blue stage curtain",
///   "speed": 1,
///   "maxDrawnWidth": 1280,
///   "colours": [ { "uniform": "deep", "label": "Shadows", "value": "#000310" } ],
///   "numbers": [ { "uniform": "pleats", "label": "Pleats", "value": 63, "min": 30, "max": 120 } ]
/// }
/// </code>
/// <para>Only <c>format</c> and <c>name</c> are required. A file of a newer format is refused, so an older program never
/// half-draws one; names it does not know are ignored.</para>
/// </remarks>
public static class BackdropFile
{
    /// <summary>The file extension, with its dot.</summary>
    public const string Extension = ".backdrop";

    /// <summary>The newest format this version reads and the one it writes.</summary>
    public const int Format = 1;

    const string SettingsEntry = "backdrop.json";
    const string ShaderEntry = "shader.sksl";

    /// <summary>The most text either part may hold: far above any real backdrop, so a damaged or hostile file cannot fill memory.</summary>
    const int MaxPartLength = 1024 * 1024;

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Whether a path names a backdrop file (by its extension), so a player can hand it to a <see cref="BackdropView"/>.</summary>
    /// <param name="path">A file path or name.</param>
    /// <returns>True for a <c>.backdrop</c> file.</returns>
    public static bool IsBackdrop(string? path) =>
        path is not null && string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads a backdrop file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The backdrop.</returns>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="InvalidDataException">The file is not a backdrop, is damaged, or is of a newer format.</exception>
    public static Backdrop Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    /// <summary>Reads a backdrop file on a background thread.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Stops waiting (the read itself is short).</param>
    /// <returns>The backdrop.</returns>
    public static Task<Backdrop> LoadAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => Load(path), cancellationToken);

    /// <summary>Reads a backdrop from a stream holding a <c>.backdrop</c> file.</summary>
    /// <param name="stream">The file's bytes.</param>
    /// <returns>The backdrop.</returns>
    /// <exception cref="InvalidDataException">The stream is not a backdrop, is damaged, or is of a newer format.</exception>
    public static Backdrop Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("This is not a backdrop file (it is not a zip).", ex);
        }

        using (zip)
            return Parse(ReadEntry(zip, SettingsEntry), ReadEntry(zip, ShaderEntry));
    }

    /// <summary>Makes a backdrop from its two parts, the settings (<c>backdrop.json</c>) and the shader.</summary>
    /// <param name="settingsJson">The settings, as in a file's <c>backdrop.json</c>.</param>
    /// <param name="shader">The shader's source.</param>
    /// <returns>The backdrop.</returns>
    /// <exception cref="InvalidDataException">The settings are damaged or of a newer format.</exception>
    public static Backdrop Parse(string settingsJson, string shader)
    {
        ArgumentNullException.ThrowIfNull(settingsJson);
        ArgumentNullException.ThrowIfNull(shader);
        JsonObject settings;
        try
        {
            settings = JsonNode.Parse(settingsJson) as JsonObject ?? throw new InvalidDataException("The backdrop's settings are not a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The backdrop's settings are damaged: " + ex.Message, ex);
        }

        try
        {
            var format = Required(settings, "format").GetValue<int>();
            if (format > Format)
                throw new InvalidDataException($"This backdrop was made by a newer program (format {format}); this one reads up to format {Format}.");
            if (format < 1)
                throw new InvalidDataException($"The backdrop's format ({format}) is not valid.");

            var speed = settings["speed"]?.GetValue<double>() ?? 1;
            if (!double.IsFinite(speed) || speed < 0)
                throw new InvalidDataException("The backdrop's speed must be 0 or more.");
            var maxDrawnWidth = settings["maxDrawnWidth"]?.GetValue<int>() ?? 0;
            if (maxDrawnWidth < 0)
                throw new InvalidDataException("The backdrop's maxDrawnWidth must be 0 or more.");

            return new Backdrop
            {
                Name = Required(settings, "name").GetValue<string>(),
                Shader = shader,
                Speed = speed,
                MaxDrawnWidth = maxDrawnWidth,
                Colours = [.. Items(settings, "colours").Select(ReadColour)],
                Numbers = [.. Items(settings, "numbers").Select(ReadNumber)],
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            // A value of the wrong kind (text where a number belongs).
            throw new InvalidDataException("The backdrop's settings are damaged: " + ex.Message, ex);
        }
    }

    /// <summary>Writes a backdrop file, replacing any file there.</summary>
    /// <param name="backdrop">The backdrop.</param>
    /// <param name="path">The file.</param>
    public static void Save(Backdrop backdrop, string path)
    {
        ArgumentNullException.ThrowIfNull(backdrop);
        // Written beside it first, so a failed write never leaves half a file in its place.
        var temporary = path + ".saving";
        try
        {
            using (var stream = File.Create(temporary))
                Write(backdrop, stream);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    /// <summary>Writes a backdrop as a <c>.backdrop</c> file into a stream.</summary>
    /// <param name="backdrop">The backdrop.</param>
    /// <param name="stream">Where the file's bytes go.</param>
    public static void Write(Backdrop backdrop, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(backdrop);
        ArgumentNullException.ThrowIfNull(stream);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        WriteEntry(zip, SettingsEntry, Settings(backdrop));
        WriteEntry(zip, ShaderEntry, backdrop.Shader);
    }

    /// <summary>The settings part of a backdrop (<c>backdrop.json</c>), as written into a file.</summary>
    /// <param name="backdrop">The backdrop.</param>
    /// <returns>The settings as indented JSON.</returns>
    public static string Settings(Backdrop backdrop)
    {
        ArgumentNullException.ThrowIfNull(backdrop);
        var settings = new JsonObject
        {
            ["format"] = Format,
            ["name"] = backdrop.Name,
            ["speed"] = backdrop.Speed,
        };
        if (backdrop.MaxDrawnWidth > 0)
            settings["maxDrawnWidth"] = backdrop.MaxDrawnWidth;
        settings["colours"] = new JsonArray([.. backdrop.Colours.Select(c => (JsonNode)new JsonObject
        {
            ["uniform"] = c.Uniform,
            ["label"] = c.Label,
            ["value"] = Hex(c.Value),
        })]);
        settings["numbers"] = new JsonArray([.. backdrop.Numbers.Select(n => (JsonNode)new JsonObject
        {
            ["uniform"] = n.Uniform,
            ["label"] = n.Label,
            ["value"] = n.Value,
            ["min"] = n.Minimum,
            ["max"] = n.Maximum,
        })]);
        return settings.ToJsonString(Indented);
    }

    static BackdropColour ReadColour(JsonObject item)
    {
        var uniform = Required(item, "uniform").GetValue<string>();
        var text = Required(item, "value").GetValue<string>();
        if (!Color.TryParse(text, out var value))
            throw new InvalidDataException($"The backdrop's colour '{uniform}' is not a colour ('{text}'); write it as #RRGGBB.");
        return new BackdropColour(uniform, item["label"]?.GetValue<string>() ?? uniform, Color.FromRgb(value.R, value.G, value.B));
    }

    static BackdropNumber ReadNumber(JsonObject item)
    {
        var uniform = Required(item, "uniform").GetValue<string>();
        var value = Required(item, "value").GetValue<double>();
        var minimum = item["min"]?.GetValue<double>() ?? Math.Min(0, value);
        var maximum = item["max"]?.GetValue<double>() ?? Math.Max(1, value);
        if (!double.IsFinite(value) || !double.IsFinite(minimum) || !double.IsFinite(maximum) || minimum > maximum)
            throw new InvalidDataException($"The backdrop's number '{uniform}' has a range that is not valid.");
        return new BackdropNumber(uniform, item["label"]?.GetValue<string>() ?? uniform, Math.Clamp(value, minimum, maximum), minimum, maximum);
    }

    static IEnumerable<JsonObject> Items(JsonObject settings, string name) =>
        settings[name] switch
        {
            null => [],
            JsonArray array => array.Select(item => item as JsonObject ?? throw new InvalidDataException($"The backdrop's {name} list holds something that is not an object.")),
            _ => throw new InvalidDataException($"The backdrop's {name} are not a list."),
        };

    static JsonNode Required(JsonObject item, string name) =>
        item[name] ?? throw new InvalidDataException($"The backdrop's settings have no '{name}'.");

    static string Hex(Color colour) => string.Create(CultureInfo.InvariantCulture, $"#{colour.R:X2}{colour.G:X2}{colour.B:X2}");

    static string ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"This is not a backdrop file (it has no {name}).");
        if (entry.Length > MaxPartLength)
            throw new InvalidDataException($"This backdrop's {name} is too large to be a backdrop.");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var buffer = new char[MaxPartLength + 1];
        var length = reader.ReadBlock(buffer, 0, buffer.Length);
        if (length > MaxPartLength)
            throw new InvalidDataException($"This backdrop's {name} is too large to be a backdrop.");
        return new string(buffer, 0, length);
    }

    static void WriteEntry(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(text);
    }
}
