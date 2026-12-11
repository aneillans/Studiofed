using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public sealed class ExifMetadataReader(ILogger<ExifMetadataReader> logger) : IImageMetadataReader
{
    // EXIF text comes from the uploader's file; keep it to a sane display length.
    private const int MaxTextLength = 100;

    public PhotoExif Read(Stream image)
    {
        try
        {
            using var seekable = image.CanSeek ? null : new MemoryStream();
            if (seekable is not null)
            {
                image.CopyTo(seekable);
                seekable.Position = 0;
            }

            var directories = ImageMetadataReader.ReadMetadata(seekable ?? image);
            var camera = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            var settings = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();

            return new PhotoExif
            {
                CameraMake = Text(camera, ExifDirectoryBase.TagMake),
                CameraModel = Text(camera, ExifDirectoryBase.TagModel),
                Lens = Text(settings, ExifDirectoryBase.TagLensModel),
                FocalLengthMm = Positive(settings, ExifDirectoryBase.TagFocalLength),
                FNumber = Positive(settings, ExifDirectoryBase.TagFNumber),
                ExposureSeconds = Positive(settings, ExifDirectoryBase.TagExposureTime),
                Iso = settings is not null && settings.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var iso) && iso > 0 ? iso : null,
                TakenAt = settings is not null && settings.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var taken)
                    ? DateTime.SpecifyKind(taken, DateTimeKind.Unspecified)
                    : null
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unknown formats and malformed metadata both land here; neither should fail an upload.
            logger.LogDebug(ex, "Could not read EXIF metadata");
            return PhotoExif.Empty;
        }
    }

    private static string? Text(MetadataExtractor.Directory? directory, int tag)
    {
        var value = directory?.GetString(tag)?.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return string.IsNullOrEmpty(value) ? null : value.Length > MaxTextLength ? value[..MaxTextLength] : value;
    }

    private static double? Positive(MetadataExtractor.Directory? directory, int tag)
    {
        if (directory is null || !directory.TryGetRational(tag, out var rational) || rational.Denominator == 0)
        {
            return null;
        }

        var value = rational.ToDouble();
        return value > 0 && double.IsFinite(value) ? value : null;
    }
}
