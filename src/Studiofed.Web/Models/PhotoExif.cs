namespace Studiofed.Web.Models;

/// <summary>
/// Camera settings read from an upload's EXIF block. Location (GPS) is never read. An instance with no values
/// means the file was checked and had none; a post whose <see cref="ImagePost.Exif"/> is null hasn't been checked yet.
/// </summary>
public sealed record PhotoExif
{
    public static readonly PhotoExif Empty = new();

    public string? CameraMake { get; init; }
    public string? CameraModel { get; init; }
    public string? Lens { get; init; }
    public double? FocalLengthMm { get; init; }
    public double? FNumber { get; init; }
    public double? ExposureSeconds { get; init; }
    public int? Iso { get; init; }

    /// <summary>When the shot was taken, in the camera's local time (EXIF records no time zone).</summary>
    public DateTime? TakenAt { get; init; }

    public bool HasValues() => this != Empty;
}
