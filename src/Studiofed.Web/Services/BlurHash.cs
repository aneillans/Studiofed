namespace Studiofed.Web.Services;

/// <summary>
/// BlurHash (https://blurha.sh): a short string describing a blurred version of an image, shown while the image
/// loads and in place of sensitive images until they're opened. Mastodon and Pixelfed send it with each attachment
/// as <c>blurhash</c>. This is the reference encoder, used with Mastodon's 4×4 components.
/// </summary>
public static class BlurHash
{
    public const int Components = 4;
    private const string Characters = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz#$%*+,-.:;=?@[]^_{|}~";

    /// <summary>Encodes packed 8-bit RGB pixels (<paramref name="width"/> × <paramref name="height"/>, row by row).</summary>
    public static string Encode(ReadOnlySpan<byte> rgb, int width, int height, int xComponents = Components, int yComponents = Components)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(xComponents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(xComponents, 9);
        ArgumentOutOfRangeException.ThrowIfLessThan(yComponents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(yComponents, 9);
        if (rgb.Length < width * height * 3)
        {
            throw new ArgumentException("Not enough pixel data for the size given.", nameof(rgb));
        }

        var linear = new double[width * height * 3];
        for (var i = 0; i < linear.Length; i++)
        {
            linear[i] = SrgbToLinear(rgb[i]);
        }

        var factors = new (double R, double G, double B)[xComponents * yComponents];
        for (var j = 0; j < yComponents; j++)
        {
            for (var i = 0; i < xComponents; i++)
            {
                var normalisation = i == 0 && j == 0 ? 1.0 : 2.0;
                double r = 0, g = 0, b = 0;
                for (var y = 0; y < height; y++)
                {
                    var cosY = Math.Cos(Math.PI * j * y / height);
                    for (var x = 0; x < width; x++)
                    {
                        var basis = normalisation * Math.Cos(Math.PI * i * x / width) * cosY;
                        var p = ((y * width) + x) * 3;
                        r += basis * linear[p];
                        g += basis * linear[p + 1];
                        b += basis * linear[p + 2];
                    }
                }

                var scale = 1.0 / (width * height);
                factors[(j * xComponents) + i] = (r * scale, g * scale, b * scale);
            }
        }

        var hash = new System.Text.StringBuilder(4 + (2 * factors.Length));
        Append(hash, xComponents - 1 + ((yComponents - 1) * 9), 1);

        double maximum;
        if (factors.Length > 1)
        {
            var actualMaximum = factors.Skip(1).Max(f => Math.Max(Math.Abs(f.R), Math.Max(Math.Abs(f.G), Math.Abs(f.B))));
            var quantisedMaximum = (int)Math.Max(0, Math.Min(82, Math.Floor((actualMaximum * 166) - 0.5)));
            maximum = (quantisedMaximum + 1) / 166.0;
            Append(hash, quantisedMaximum, 1);
        }
        else
        {
            maximum = 1;
            Append(hash, 0, 1);
        }

        var dc = factors[0];
        Append(hash, (LinearToSrgb(dc.R) << 16) + (LinearToSrgb(dc.G) << 8) + LinearToSrgb(dc.B), 4);
        foreach (var (r, g, b) in factors.Skip(1))
        {
            Append(hash, (QuantiseAc(r, maximum) * 19 * 19) + (QuantiseAc(g, maximum) * 19) + QuantiseAc(b, maximum), 2);
        }

        return hash.ToString();
    }

    private static int QuantiseAc(double value, double maximum)
        => (int)Math.Max(0, Math.Min(18, Math.Floor((SignPow(value / maximum, 0.5) * 9) + 9.5)));

    private static double SignPow(double value, double exponent) => Math.CopySign(Math.Pow(Math.Abs(value), exponent), value);

    private static double SrgbToLinear(byte value)
    {
        var v = value / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static int LinearToSrgb(double value)
    {
        var v = Math.Clamp(value, 0, 1);
        return v <= 0.0031308
            ? (int)Math.Truncate((v * 12.92 * 255) + 0.5)
            : (int)Math.Truncate((((1.055 * Math.Pow(v, 1 / 2.4)) - 0.055) * 255) + 0.5);
    }

    private static void Append(System.Text.StringBuilder hash, int value, int length)
    {
        for (var i = 1; i <= length; i++)
        {
            var digit = value / (int)Math.Pow(83, length - i) % 83;
            hash.Append(Characters[digit]);
        }
    }
}
