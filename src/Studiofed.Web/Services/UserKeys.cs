using System.Security.Cryptography;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// The RSA key pair every account signs its federation traffic with. Other servers fetch the public half
/// from the account's actor document to check those signatures.
/// </summary>
public static class UserKeys
{
    // 2048 bits, as Mastodon uses: strong enough, and cheap to sign every delivery with.
    public static (string PublicKeyPem, string PrivateKeyPem) Generate()
    {
        using var rsa = RSA.Create(2048);
        return (rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>Gives <paramref name="user"/> a key pair if it has none. Returns whether it did.</summary>
    public static bool EnsureFor(LocalUser user)
    {
        if (!string.IsNullOrWhiteSpace(user.PrivateKeyPem) && !string.IsNullOrWhiteSpace(user.PublicKeyPem))
        {
            return false;
        }

        (user.PublicKeyPem, user.PrivateKeyPem) = Generate();
        return true;
    }
}
