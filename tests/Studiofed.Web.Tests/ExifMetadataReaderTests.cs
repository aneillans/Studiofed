using System.Text;
using NetVips;
using Studiofed.Web.Models;
using Studiofed.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Studiofed.Web.Tests;

// Builds JPEGs carrying a hand-written EXIF block, so the expected values are exact.
public sealed class ExifMetadataReaderTests
{
    private readonly ExifMetadataReader _reader = new(NullLogger<ExifMetadataReader>.Instance);

    [Fact]
    public void Read_ReturnsCameraSettings()
    {
        using var stream = new MemoryStream(JpegWithExif());

        var exif = _reader.Read(stream);

        Assert.Equal(new PhotoExif
        {
            CameraMake = "TestMake",
            CameraModel = "TestCam 9",
            Lens = "50mm f/1.8",
            FocalLengthMm = 50,
            FNumber = 5.6,
            ExposureSeconds = 1.0 / 250,
            Iso = 400,
            TakenAt = new DateTime(2026, 11, 29, 14, 3, 12)
        }, exif);
        Assert.Equal(DateTimeKind.Unspecified, exif.TakenAt!.Value.Kind);
    }

    [Fact]
    public void Read_HandlesStreamsThatCannotSeek()
    {
        using var stream = new ForwardOnlyStream(JpegWithExif());

        Assert.Equal("TestCam 9", _reader.Read(stream).CameraModel);
    }

    [Fact]
    public void Read_ReturnsEmpty_WithoutExif()
    {
        using var image = Image.Black(8, 8, bands: 3);
        using var stream = new MemoryStream(image.JpegsaveBuffer());

        Assert.Equal(PhotoExif.Empty, _reader.Read(stream));
    }

    [Fact]
    public void Read_ReturnsEmpty_ForNonImage()
    {
        using var stream = new MemoryStream("<svg onload=alert(1)>"u8.ToArray());

        Assert.Equal(PhotoExif.Empty, _reader.Read(stream));
    }

    [Fact]
    public void Read_IgnoresZeroAndBlankValues()
    {
        using var stream = new MemoryStream(JpegWithExif(make: "  ", fNumber: (0, 1), iso: 0));

        var exif = _reader.Read(stream);

        Assert.Null(exif.CameraMake);
        Assert.Null(exif.FNumber);
        Assert.Null(exif.Iso);
    }

    [Fact]
    public void HasValues_IsFalseOnlyForEmpty()
    {
        Assert.False(PhotoExif.Empty.HasValues());
        Assert.False(new PhotoExif().HasValues());
        Assert.True(new PhotoExif { Iso = 100 }.HasValues());
    }

    private static byte[] JpegWithExif(string make = "TestMake", (uint, uint)? fNumber = null, ushort iso = 400)
    {
        var (fNum, fDen) = fNumber ?? (28, 5);
        var tiff = Tiff(
            [Ascii(0x010F, make), Ascii(0x0110, "TestCam 9")],
            [
                Rational(0x829A, 1, 250),
                Rational(0x829D, fNum, fDen),
                Short(0x8827, iso),
                Ascii(0x9003, "2026:11:29 14:03:12"),
                Rational(0x920A, 50, 1),
                Ascii(0xA434, "50mm f/1.8")
            ]);

        using var image = Image.Black(8, 8, bands: 3);
        var jpeg = image.JpegsaveBuffer(keep: Enums.ForeignKeep.None);

        // APP1 segment: marker, big-endian length (covers itself, the Exif header and the TIFF block), payload.
        var length = 2 + 6 + tiff.Length;
        byte[] app1 = [0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. "Exif\0\0"u8, .. tiff];
        return [.. jpeg[..2], .. app1, .. jpeg[2..]];
    }

    private sealed record Entry(ushort Tag, ushort Type, uint Count, byte[] Value);

    private static Entry Ascii(ushort tag, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value + "\0");
        return new Entry(tag, 2, (uint)bytes.Length, bytes);
    }

    private static Entry Short(ushort tag, ushort value) => new(tag, 3, 1, BitConverter.GetBytes(value));

    private static Entry Long(ushort tag, uint value) => new(tag, 4, 1, BitConverter.GetBytes(value));

    private static Entry Rational(ushort tag, uint numerator, uint denominator)
        => new(tag, 5, 1, [.. BitConverter.GetBytes(numerator), .. BitConverter.GetBytes(denominator)]);

    // Little-endian TIFF: IFD0, then the EXIF sub-IFD it points to, then the values too big to sit in an entry.
    private static byte[] Tiff(List<Entry> ifd0, List<Entry> exif)
    {
        var ifd0Size = 2 + (12 * (ifd0.Count + 1)) + 4;
        var exifOffset = 8 + ifd0Size;
        var dataOffset = exifOffset + 2 + (12 * exif.Count) + 4;

        using var head = new MemoryStream();
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(head);
        writer.Write("II"u8);
        writer.Write((ushort)42);
        writer.Write(8u);

        void WriteIfd(IEnumerable<Entry> entries)
        {
            var sorted = entries.OrderBy(e => e.Tag).ToList();
            writer.Write((ushort)sorted.Count);
            foreach (var entry in sorted)
            {
                writer.Write(entry.Tag);
                writer.Write(entry.Type);
                writer.Write(entry.Count);
                if (entry.Value.Length <= 4)
                {
                    writer.Write(entry.Value);
                    writer.Write(new byte[4 - entry.Value.Length]);
                }
                else
                {
                    writer.Write((uint)(dataOffset + data.Length));
                    data.Write(entry.Value);
                    if (data.Length % 2 == 1)
                    {
                        data.WriteByte(0);
                    }
                }
            }

            writer.Write(0u);
        }

        WriteIfd(ifd0.Append(Long(0x8769, (uint)exifOffset)));
        WriteIfd(exif);
        writer.Write(data.ToArray());
        writer.Flush();
        return head.ToArray();
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        public override long Position { get => base.Position; set => throw new NotSupportedException(); }
    }
}
