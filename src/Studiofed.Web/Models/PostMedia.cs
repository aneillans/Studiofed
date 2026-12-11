namespace Studiofed.Web.Models;

/// <summary>One image in a post. A post holds one or more, shown in <see cref="Position"/> order.</summary>
public sealed class PostMedia
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PostId { get; set; }

    /// <summary>0 for the first image (the cover shown in grids), then 1, 2…</summary>
    public int Position { get; set; }

    /// <summary>The stored original in object storage.</summary>
    public string ObjectKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? BlurHash { get; set; }
    public string? AltText { get; set; }

    /// <summary>A GIF or WebP with more than one frame. It also gets moving renditions, played on hover or tap.</summary>
    public bool Animated { get; set; }

    /// <summary>Camera settings from the upload; null until the file has been checked.</summary>
    public PhotoExif? Exif { get; set; }
}
