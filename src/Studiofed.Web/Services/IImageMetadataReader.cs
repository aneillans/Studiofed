using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

public interface IImageMetadataReader
{
    /// <summary>Camera settings from the image's EXIF block; <see cref="PhotoExif.Empty"/> when there are none or the data can't be read.</summary>
    PhotoExif Read(Stream image);
}
