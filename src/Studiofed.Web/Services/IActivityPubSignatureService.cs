namespace Studiofed.Web.Services;

/// <summary>
/// Signs outbound ActivityPub requests with HTTP Message Signatures (RFC 8017).
/// https://www.w3.org/TR/httpbis-message-signatures/
/// </summary>
public interface IActivityPubSignatureService
{
    /// <summary>
    /// Signs an outbound request and returns the Signature header value.
    /// </summary>
    string SignRequest(string privateKeyPem, string method, string path, string host, string date, string digest, string keyId, string contentType = "application/activity+json");
    string SignGet(string privateKeyPem, string path, string host, string date, string keyId);

    /// <summary>
    /// Verifies a Signature header against the headers it lists, in the order it lists them (servers differ:
    /// Mastodon signs "(request-target) host date digest content-type", others fewer or in another order).
    /// <paramref name="header"/> returns a request header's value by lowercase name, or null.
    /// </summary>
    bool VerifySignedHeaders(string publicKeyPem, string method, string pathAndQuery, Func<string, string?> header, string signatureHeader);

    /// <summary>
    /// Verifies an inbound request signature.
    /// </summary>
    bool VerifyRequest(string publicKeyPem, string method, string path, string host, string date, string digest, string signatureHeader, string contentType = "application/activity+json");

    /// <summary>
    /// Parses a Signature header value into key/value fields.
    /// </summary>
    IDictionary<string, string> ParseSignatureHeader(string signatureHeader);

    /// <summary>
    /// Calculates the SHA-256 digest of a message body.
    /// </summary>
    string CalculateDigest(string body);
}

