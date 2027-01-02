using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Studiofed.Web.Services;

public sealed class ActivityPubSignatureService : IActivityPubSignatureService
{
    public string SignRequest(string privateKeyPem, string method, string path, string host, string date, string digest, string keyId, string contentType = "application/activity+json")
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);

        var signatureBase = BuildSignatureBase(method, path, host, date, digest, contentType);
        var signatureBytes = rsa.SignData(Encoding.UTF8.GetBytes(signatureBase), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var signatureBase64 = Convert.ToBase64String(signatureBytes);

        var headers = "(request-target) host date digest content-type";
        return $"keyId=\"{keyId}\",algorithm=\"rsa-sha256\",headers=\"{headers}\",signature=\"{signatureBase64}\"";
    }

    /// <summary>Signs a GET (Mastodon's secure mode refuses unsigned fetches): (request-target), host and date.</summary>
    public string SignGet(string privateKeyPem, string path, string host, string date, string keyId)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);

        var signatureBase = $"(request-target): get {path}\nhost: {host.ToLowerInvariant()}\ndate: {date}";
        var signature = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(signatureBase), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return $"keyId=\"{keyId}\",algorithm=\"rsa-sha256\",headers=\"(request-target) host date\",signature=\"{signature}\"";
    }

    public bool VerifyRequest(string publicKeyPem, string method, string path, string host, string date, string digest, string signatureHeader, string contentType = "application/activity+json")
    {
        try
        {
            var parsed = ParseSignatureHeader(signatureHeader);
            if (!parsed.TryGetValue("signature", out var signatureBase64) || string.IsNullOrWhiteSpace(signatureBase64))
            {
                return false;
            }

            var signatureBytes = Convert.FromBase64String(signatureBase64);
            var signatureBase = BuildSignatureBase(method, path, host, date, digest, contentType);

            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);

            return rsa.VerifyData(Encoding.UTF8.GetBytes(signatureBase), signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            return false;
        }
    }

    public bool VerifySignedHeaders(string publicKeyPem, string method, string pathAndQuery, Func<string, string?> header, string signatureHeader)
    {
        try
        {
            var parsed = ParseSignatureHeader(signatureHeader);
            if (!parsed.TryGetValue("signature", out var signatureBase64) || string.IsNullOrWhiteSpace(signatureBase64))
            {
                return false;
            }

            // The draft spec's default when "headers" is missing is just the Date header.
            var names = (parsed.TryGetValue("headers", out var list) && !string.IsNullOrWhiteSpace(list) ? list : "date")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(n => n.ToLowerInvariant())
                .ToList();

            // A signature that doesn't cover the request line, or the body digest for a POST, proves little. One that
            // doesn't cover the date can be replayed forever under a fresh Date header, so that's required too.
            if (!names.Contains("(request-target)") || !names.Contains("date")
                || (method.Equals("POST", StringComparison.OrdinalIgnoreCase) && !names.Contains("digest")))
            {
                return false;
            }

            var lines = new List<string>(names.Count);
            foreach (var name in names)
            {
                var value = name == "(request-target)" ? $"{method.ToLowerInvariant()} {pathAndQuery}" : header(name);
                if (value is null)
                {
                    return false;
                }

                lines.Add($"{name}: {value}");
            }

            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            return rsa.VerifyData(Encoding.UTF8.GetBytes(string.Join('\n', lines)), Convert.FromBase64String(signatureBase64), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public string CalculateDigest(string body)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(body));
        return "SHA-256=" + Convert.ToBase64String(hashBytes);
    }

    public IDictionary<string, string> ParseSignatureHeader(string signatureHeader)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            return map;
        }

        var parts = signatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var idx = part.IndexOf('=');
            if (idx <= 0)
            {
                continue;
            }

            var key = part[..idx].Trim();
            var value = part[(idx + 1)..].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(key))
            {
                map[key] = value;
            }
        }

        return map;
    }

    private static string BuildSignatureBase(string method, string path, string host, string date, string digest, string contentType)
    {
        var lines = new StringBuilder();

        lines.AppendLine(CultureInfo.InvariantCulture, $"(request-target): {method.ToLowerInvariant()} {path}");
        lines.AppendLine(CultureInfo.InvariantCulture, $"host: {host.ToLowerInvariant()}");
        lines.AppendLine(CultureInfo.InvariantCulture, $"date: {date}");
        lines.AppendLine(CultureInfo.InvariantCulture, $"digest: {digest}");
        lines.Append(CultureInfo.InvariantCulture, $"content-type: {contentType}");

        return lines.ToString();
    }
}

