using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

internal sealed class IdCardLayer
{
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "text";
    public string Text { get; set; } = "";
    public string Color { get; set; } = "#102C4D";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double FontSize { get; set; } = 18;
    public bool Bold { get; set; }
    public bool Center { get; set; }
    public bool Hidden { get; set; }
    public bool Locked { get; set; }
    public byte[]? Artwork { get; set; }
}

internal sealed class IdCardTemplate
{
    internal const int MaxLayers = 40;
    internal const int MaxArtworkBytes = 3 * 1024 * 1024;
    internal const int MaxTemplateBytes = 20 * 1024 * 1024;

    internal static readonly string[] Kinds =
        ["text", "art", "background", "shape", "photo", "signature", "name", "number", "program", "year", "school", "return"];

    [JsonRequired] public int Version { get; set; } = 1;
    [JsonRequired] public bool Portrait { get; set; } = true;
    [JsonRequired] public List<IdCardLayer> Front { get; set; } = [];
    [JsonRequired] public List<IdCardLayer> Back { get; set; } = [];

    internal void Validate()
    {
        if (Version != 1 || Front is null || Back is null ||
            Front.Count > MaxLayers || Back.Count > MaxLayers)
            throw new InvalidDataException("Invalid card template.");

        var width = Portrait ? 270 : 428;
        var height = Portrait ? 428 : 270;
        foreach (var layer in Front.Concat(Back))
        {
            if (layer is null || !Kinds.Contains(layer.Kind) ||
                layer.Title is null || layer.Title.Length > 48 ||
                layer.Text is null || layer.Text.Length > 240 ||
                layer.Color is null || layer.Color.Length != 7 || layer.Color[0] != '#' ||
                !layer.Color.Skip(1).All(char.IsAsciiHexDigit) ||
                !Valid(layer.X, 0, width) || !Valid(layer.Y, 0, height) ||
                !Valid(layer.Width, 12, width) || !Valid(layer.Height, 12, height) ||
                layer.X + layer.Width > width + 0.001 || layer.Y + layer.Height > height + 0.001 ||
                !Valid(layer.FontSize, 8, 72) ||
                (layer.Artwork is not null &&
                 (layer.Kind is not ("art" or "background") || layer.Artwork.Length is 0 or > MaxArtworkBytes)))
                throw new InvalidDataException("Invalid layer.");
        }
    }

    private static bool Valid(double value, double min, double max) =>
        double.IsFinite(value) && value >= min && value <= max;

    internal static IdCardTemplate Starter() => new()
    {
        Front =
        [
            Layer("shape", "Header band", 0, 0, 270, 86, color: "#102C4D", locked: true),
            Layer("school", "School name", 16, 10, 238, 47, 17, "#FFFFFF", true, true),
            Layer("text", "Card title", 15, 60, 240, 21, 12, "#F9D482", true, true, text: "STUDENT IDENTIFICATION"),
            Layer("photo", "Student photo", 59, 106, 152, 161),
            Layer("number", "Student number", 17, 274, 236, 23, 15, bold: true, center: true),
            Layer("signature", "Student signature", 77, 299, 116, 30),
            Layer("name", "Student name", 14, 334, 242, 40, 18, bold: true, center: true),
            Layer("program", "Program or grade", 16, 377, 238, 24, 14, center: true),
            Layer("year", "School year", 16, 403, 238, 22, 12, center: true),
        ],
        Back =
        [
            Layer("shape", "Header band", 0, 0, 270, 82, color: "#102C4D", locked: true),
            Layer("school", "School name", 16, 16, 238, 49, 17, "#FFFFFF", true, true),
            Layer("text", "Return heading", 18, 103, 234, 25, 17, bold: true, text: "IF FOUND"),
            Layer("return", "Return information", 18, 139, 234, 136, 15),
        ],
    };

    private static IdCardLayer Layer(string kind, string title, double x, double y, double width, double height,
        double font = 18, string color = "#102C4D", bool bold = false, bool center = false, bool locked = false, string text = "") =>
        new() { Kind = kind, Title = title, X = x, Y = y, Width = width, Height = height,
            FontSize = font, Color = color, Bold = bold, Center = center, Locked = locked, Text = text };
}

[JsonSerializable(typeof(IdCardTemplate))]
internal partial class IdCardTemplateJson : JsonSerializerContext { }
