using System.Security.Cryptography;
using System.Text;

namespace Studiofed.Web.Models;

/// <summary>Which bottom corner (or the middle) a watermark's text sits in.</summary>
public enum WatermarkPosition
{
    BottomRight,
    BottomLeft,
    BottomCenter
}

/// <summary>
/// How a watermark is drawn: a translucent strip across the whole bottom edge, a small translucent box behind the
/// text only, or the text alone with a soft shadow.
/// </summary>
public enum WatermarkStyle
{
    Strip,
    Box,
    Shadow
}

/// <summary>The text's height relative to the image width: about 1.3%, 1.8% or 2.5%.</summary>
public enum WatermarkSize
{
    Small,
    Medium,
    Large
}

/// <summary>The API's names for watermark settings (kebab-case, as licence codes are).</summary>
public static class WatermarkOptions
{
    public static readonly IReadOnlyDictionary<string, WatermarkPosition> Positions = new Dictionary<string, WatermarkPosition>(StringComparer.OrdinalIgnoreCase)
    {
        ["bottom-right"] = WatermarkPosition.BottomRight,
        ["bottom-left"] = WatermarkPosition.BottomLeft,
        ["bottom-center"] = WatermarkPosition.BottomCenter
    };

    public static readonly IReadOnlyDictionary<string, WatermarkStyle> Styles = new Dictionary<string, WatermarkStyle>(StringComparer.OrdinalIgnoreCase)
    {
        ["strip"] = WatermarkStyle.Strip,
        ["box"] = WatermarkStyle.Box,
        ["shadow"] = WatermarkStyle.Shadow
    };

    public static readonly IReadOnlyDictionary<string, WatermarkSize> Sizes = new Dictionary<string, WatermarkSize>(StringComparer.OrdinalIgnoreCase)
    {
        ["small"] = WatermarkSize.Small,
        ["medium"] = WatermarkSize.Medium,
        ["large"] = WatermarkSize.Large
    };

    public static string Code<T>(IReadOnlyDictionary<string, T> names, T value) where T : struct, Enum
        => names.First(x => EqualityComparer<T>.Default.Equals(x.Value, value)).Key;
}

/// <summary>
/// What's drawn on a post's images and how. Renditions are stored under <see cref="Tag"/>, so any change (text,
/// position, style or size) means new renditions and new image URLs.
/// </summary>
public sealed record Watermark(
    string Text,
    WatermarkPosition Position = WatermarkPosition.BottomRight,
    WatermarkStyle Style = WatermarkStyle.Strip,
    WatermarkSize Size = WatermarkSize.Medium)
{
    /// <summary>
    /// A short, URL-safe tag: part of rendition keys and of image URLs (?v=). The default look hashes the text
    /// alone, so renditions made before placement was configurable keep their tag.
    /// </summary>
    public string Tag
    {
        get
        {
            var isDefault = Position == WatermarkPosition.BottomRight && Style == WatermarkStyle.Strip && Size == WatermarkSize.Medium;
            var source = isDefault ? Text : $"{Text}\n{Position}/{Style}/{Size}";
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..10];
        }
    }
}
