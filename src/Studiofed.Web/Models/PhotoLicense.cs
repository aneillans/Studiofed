namespace Studiofed.Web.Models;

/// <summary>The licences a photo can carry: Pixelfed's set, so posts imported from it and posts sent to it agree.</summary>
public enum PhotoLicense
{
    AllRightsReserved,
    PublicDomainMark,
    Cc0,
    CcBy,
    CcBySa,
    CcByNc,
    CcByNcSa,
    CcByNd,
    CcByNcNd
}

/// <summary>
/// How a licence is named and identified. <paramref name="Code"/> is what the API takes and returns;
/// <paramref name="Uri"/> is its FEP-6757 identifier (the Note's <c>license</c>), written as Pixelfed writes it;
/// <paramref name="Label"/> is the short form a watermark uses.
/// </summary>
public sealed record PhotoLicenseInfo(PhotoLicense License, string Code, string Name, string Label, string Uri, string Url, int PixelfedId);

public static class PhotoLicenses
{
    public static readonly IReadOnlyList<PhotoLicenseInfo> All =
    [
        new(PhotoLicense.AllRightsReserved, "all-rights-reserved", "All Rights Reserved", "© All rights reserved", "https://rightsstatements.org/vocab/InC/1.0", "https://rightsstatements.org/vocab/InC/1.0/", 1),
        new(PhotoLicense.PublicDomainMark, "public-domain", "Public Domain Work", "Public domain", "https://creativecommons.org/publicdomain/mark/1.0", "https://creativecommons.org/publicdomain/mark/1.0/", 5),
        new(PhotoLicense.Cc0, "cc0", "Public Domain Dedication (CC0)", "CC0 1.0", "https://creativecommons.org/publicdomain/zero/1.0", "https://creativecommons.org/publicdomain/zero/1.0/", 6),
        new(PhotoLicense.CcBy, "cc-by", "Attribution", "CC BY 4.0", "https://creativecommons.org/licenses/by/4.0", "https://creativecommons.org/licenses/by/4.0/", 11),
        new(PhotoLicense.CcBySa, "cc-by-sa", "Attribution-ShareAlike", "CC BY-SA 4.0", "https://creativecommons.org/licenses/by-sa/4.0", "https://creativecommons.org/licenses/by-sa/4.0/", 12),
        new(PhotoLicense.CcByNc, "cc-by-nc", "Attribution-NonCommercial", "CC BY-NC 4.0", "https://creativecommons.org/licenses/by-nc/4.0", "https://creativecommons.org/licenses/by-nc/4.0/", 13),
        new(PhotoLicense.CcByNcSa, "cc-by-nc-sa", "Attribution-NonCommercial-ShareAlike", "CC BY-NC-SA 4.0", "https://creativecommons.org/licenses/by-nc-sa/4.0", "https://creativecommons.org/licenses/by-nc-sa/4.0/", 14),
        new(PhotoLicense.CcByNd, "cc-by-nd", "Attribution-NoDerivs", "CC BY-ND 4.0", "https://creativecommons.org/licenses/by-nd/4.0", "https://creativecommons.org/licenses/by-nd/4.0/", 15),
        new(PhotoLicense.CcByNcNd, "cc-by-nc-nd", "Attribution-NonCommercial-NoDerivs", "CC BY-NC-ND 4.0", "https://creativecommons.org/licenses/by-nc-nd/4.0", "https://creativecommons.org/licenses/by-nc-nd/4.0/", 16)
    ];

    public static PhotoLicenseInfo Info(this PhotoLicense license) => All.First(x => x.License == license);

    /// <summary>Parses an API code ("cc-by-nc"). Empty means none given.</summary>
    public static bool TryParse(string? code, out PhotoLicense? license)
    {
        license = null;
        if (string.IsNullOrWhiteSpace(code))
        {
            return true;
        }

        var match = All.FirstOrDefault(x => string.Equals(x.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
        license = match?.License;
        return match is not null;
    }

    /// <summary>
    /// Reads an ActivityPub object's <c>license</c>: a URI, a list of them (FEP-6757) or a link object. Trailing
    /// slashes and http/https differences are ignored. Null when absent or not one of ours.
    /// </summary>
    public static PhotoLicense? FromActivityPub(System.Text.Json.JsonElement obj)
    {
        if (!obj.TryGetProperty("license", out var value))
        {
            return null;
        }

        var candidates = value.ValueKind == System.Text.Json.JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
        foreach (var candidate in candidates)
        {
            var uri = candidate.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => candidate.GetString(),
                System.Text.Json.JsonValueKind.Object when candidate.TryGetProperty("href", out var href) && href.ValueKind == System.Text.Json.JsonValueKind.String => href.GetString(),
                System.Text.Json.JsonValueKind.Object when candidate.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String => id.GetString(),
                _ => null
            };
            if (FromUri(uri) is { } license)
            {
                return license;
            }
        }

        return null;
    }

    public static PhotoLicense? FromUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return null;
        }

        static string Normal(string value) => value.Trim().TrimEnd('/').Replace("http://", "https://", StringComparison.OrdinalIgnoreCase);
        var wanted = Normal(uri);
        return All.FirstOrDefault(x => string.Equals(Normal(x.Uri), wanted, StringComparison.OrdinalIgnoreCase))?.License;
    }

    /// <summary>Pixelfed's licence id (media.license, or a compose setting); null, 0 and unknown ids are All Rights Reserved, as there.</summary>
    public static PhotoLicense FromPixelfedId(long? id)
        => All.FirstOrDefault(x => x.PixelfedId == id)?.License ?? PhotoLicense.AllRightsReserved;
}
