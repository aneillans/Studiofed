using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Studiofed.Web.Data;
using Studiofed.Web.Models;

namespace Studiofed.Web.Services;

/// <summary>
/// How the server presents itself: its name, its logo (null for the built-in mark), and the home page's intro
/// (<see cref="LandingModes"/>), and, as Mastodon's about page shows them, who to contact: a local account's username
/// and an email address.
/// </summary>
public sealed record BrandingView(
    string Name,
    string? LogoUrl,
    string Landing,
    string? IntroHeadline,
    string? IntroText,
    string? ContactUsername = null,
    string? ContactEmail = null);

/// <summary>
/// An admin's edit. A blank name puts back the default; a blank headline, text or contact is cleared. The contact
/// username must be a local account (a leading @ is fine).
/// </summary>
public sealed record BrandingEdit(
    string? Name,
    string? Landing,
    string? IntroHeadline,
    string? IntroText,
    string? ContactUsername = null,
    string? ContactEmail = null);

public static class LandingModes
{
    /// <summary>The built-in intro, feature points and sign-up box.</summary>
    public const string Default = "default";

    /// <summary>As the default, with the admin's own headline and text in the intro.</summary>
    public const string Custom = "custom";

    /// <summary>No intro, points or sign-up box: just the recent public photos.</summary>
    public const string Wall = "wall";

    public static bool IsKnown(string? mode) => mode is Default or Custom or Wall;
}

public static class BrandingLimits
{
    public const int MaxNameLength = 50;
    public const int MaxHeadlineLength = 200;
    public const int MaxTextLength = 2_000;
    public const int MaxEmailLength = 254;
}

/// <summary>
/// The server's branding, kept in <see cref="InstanceSetting"/> rows so every replica sees an admin's change at once.
/// Anything not set falls back to Studiofed's own.
/// </summary>
public sealed class Branding(AppDbContext db)
{
    public const string DefaultName = "Studiofed";

    private const string Prefix = "branding.";

    public async Task<BrandingView> GetAsync(CancellationToken cancellationToken = default)
    {
        var stored = await db.InstanceSettings.AsNoTracking()
            .Where(x => x.Key.StartsWith(Prefix))
            .ToDictionaryAsync(x => x.Key, x => x.Value, cancellationToken);
        string? Get(string key) => stored.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

        var logo = Get(InstanceSettingKeys.BrandingLogo);
        var landing = Get(InstanceSettingKeys.BrandingLanding);
        return new BrandingView(
            Get(InstanceSettingKeys.BrandingName) ?? DefaultName,
            logo is null ? null : LogoUrl(logo),
            LandingModes.IsKnown(landing) ? landing! : LandingModes.Default,
            Get(InstanceSettingKeys.BrandingIntroHeadline),
            Get(InstanceSettingKeys.BrandingIntroText),
            Get(InstanceSettingKeys.BrandingContactUsername),
            Get(InstanceSettingKeys.BrandingContactEmail));
    }

    public async Task<string> NameAsync(CancellationToken cancellationToken = default) => (await GetAsync(cancellationToken)).Name;

    public static string? Validate(BrandingEdit edit)
    {
        if (edit.Name?.Trim().Length > BrandingLimits.MaxNameLength)
        {
            return $"The name can be at most {BrandingLimits.MaxNameLength} characters.";
        }

        if (!LandingModes.IsKnown(edit.Landing))
        {
            return "The home page must be default, custom or wall.";
        }

        if (edit.IntroHeadline?.Trim().Length > BrandingLimits.MaxHeadlineLength)
        {
            return $"The headline can be at most {BrandingLimits.MaxHeadlineLength} characters.";
        }

        if (edit.IntroText?.Trim().Length > BrandingLimits.MaxTextLength)
        {
            return $"The intro text can be at most {BrandingLimits.MaxTextLength} characters.";
        }

        if (edit.ContactEmail?.Trim() is { Length: > 0 } email
            && (email.Length > BrandingLimits.MaxEmailLength || !MailAddress.TryCreate(email, out var address) || address.Address != email))
        {
            return "The contact email isn't a valid address.";
        }

        return edit.Landing == LandingModes.Custom && string.IsNullOrWhiteSpace(edit.IntroHeadline) && string.IsNullOrWhiteSpace(edit.IntroText)
            ? "A custom intro needs a headline or some text."
            : null;
    }

    /// <summary>Saves the name and home page. Returns an error, or the branding as now shown.</summary>
    public async Task<(BrandingView? Branding, string? Error)> SaveAsync(BrandingEdit edit, CancellationToken cancellationToken = default)
    {
        if (Validate(edit) is { } error)
        {
            return (null, error);
        }

        // Stored as the account spells it. Suspended and deleted accounts aren't found.
        string? contact = null;
        if (edit.ContactUsername?.Trim().TrimStart('@') is { Length: > 0 } wanted)
        {
            var lowered = wanted.ToLowerInvariant();
            contact = await db.LocalUsers.AsNoTracking()
                .Where(x => x.Username.ToLower() == lowered)
                .Select(x => x.Username)
                .FirstOrDefaultAsync(cancellationToken);
            if (contact is null)
            {
                return (null, $"There's no account here called @{wanted}.");
            }
        }

        await SetAsync(InstanceSettingKeys.BrandingName, edit.Name, cancellationToken);
        await SetAsync(InstanceSettingKeys.BrandingLanding, edit.Landing, cancellationToken);
        await SetAsync(InstanceSettingKeys.BrandingIntroHeadline, edit.IntroHeadline, cancellationToken);
        await SetAsync(InstanceSettingKeys.BrandingIntroText, edit.IntroText, cancellationToken);
        await SetAsync(InstanceSettingKeys.BrandingContactUsername, contact, cancellationToken);
        await SetAsync(InstanceSettingKeys.BrandingContactEmail, edit.ContactEmail, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return (await GetAsync(cancellationToken), null);
    }

    /// <summary>The stored logo's object key, or null when the server uses the built-in mark.</summary>
    public async Task<string?> LogoKeyAsync(CancellationToken cancellationToken = default)
        => await db.InstanceSettings.AsNoTracking()
            .Where(x => x.Key == InstanceSettingKeys.BrandingLogo)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken) is { Length: > 0 } key ? key : null;

    /// <summary>Points the logo at a stored object, or back to the built-in mark when null.</summary>
    public async Task SetLogoKeyAsync(string? objectKey, CancellationToken cancellationToken = default)
    {
        await SetAsync(InstanceSettingKeys.BrandingLogo, objectKey, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The logo's address. The key is new for each upload, so the address can be cached for good.</summary>
    public static string LogoUrl(string objectKey) => $"/api/instance/logo/{Uri.EscapeDataString(objectKey)}";

    // A blank value removes the row, so the default applies again.
    private async Task SetAsync(string key, string? value, CancellationToken cancellationToken)
    {
        value = value?.Trim();
        var row = await db.InstanceSettings.FirstOrDefaultAsync(x => x.Key == key, cancellationToken);
        if (string.IsNullOrEmpty(value))
        {
            if (row is not null)
            {
                db.InstanceSettings.Remove(row);
            }
        }
        else if (row is null)
        {
            db.InstanceSettings.Add(new InstanceSetting { Key = key, Value = value });
        }
        else
        {
            row.Value = value;
            row.UpdatedUtc = DateTimeOffset.UtcNow;
        }
    }
}
