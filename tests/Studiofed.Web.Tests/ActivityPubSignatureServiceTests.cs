using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class ActivityPubSignatureServiceTests
{
    [Fact]
    public void CalculateDigest_ReturnsSha256Digest()
    {
        var service = new ActivityPubSignatureService();

        var digest = service.CalculateDigest("{\"test\":\"data\"}");

        Assert.StartsWith("SHA-256=", digest);
        Assert.NotEmpty(digest);
    }

    [Fact]
    public void SignRequest_ReturnsSignatureHeaderPayload()
    {
        var service = new ActivityPubSignatureService();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);

        var privateKeyPem = "-----BEGIN PRIVATE KEY-----\n"
            + Convert.ToBase64String(rsa.ExportPkcs8PrivateKey(), 0, rsa.ExportPkcs8PrivateKey().Length, Base64FormattingOptions.InsertLineBreaks)
            + "\n-----END PRIVATE KEY-----";

        var publicKeyPem = "-----BEGIN PUBLIC KEY-----\n"
            + Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo(), 0, rsa.ExportSubjectPublicKeyInfo().Length, Base64FormattingOptions.InsertLineBreaks)
            + "\n-----END PUBLIC KEY-----";

        var digest = service.CalculateDigest("{}");
        var signature = service.SignRequest(privateKeyPem, "POST", "/inbox", "remote.example", "Tue, 07 Jul 2026 00:00:00 GMT", digest, "https://example.com/users/alice#main-key", "application/activity+json; charset=utf-8");

        Assert.Contains("rsa-sha256", signature);
        Assert.Contains("signature=", signature);

        var valid = service.VerifyRequest(
            publicKeyPem,
            "POST",
            "/inbox",
            "remote.example",
            "Tue, 07 Jul 2026 00:00:00 GMT",
            digest,
            signature,
            "application/activity+json; charset=utf-8");

        Assert.True(valid);
    }
}

