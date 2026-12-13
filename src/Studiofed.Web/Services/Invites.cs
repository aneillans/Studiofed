using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Studiofed.Web.Data;
using Studiofed.Web.Models;
using Studiofed.Web.Options;

namespace Studiofed.Web.Services;

public sealed record InviteView(
    Guid Id,
    string Code,
    string Url,
    string? Comment,
    int? MaxUses,
    int Uses,
    DateTimeOffset? ExpiresUtc,
    bool AutoFollow,
    bool Usable,
    DateTimeOffset CreatedUtc);

public sealed record NewInvite(int? MaxUses, int? ExpiresInMinutes, bool AutoFollow, string? Comment);

/// <summary>Invite links, made by users when <see cref="RegistrationOptions.Invites"/> allows (Mastodon's invites).</summary>
public sealed class Invites(AppDbContext db, IOptions<RegistrationOptions> options, PublicUrls urls)
{
    // Mastodon's alphabet: letters and digits without the ones easily mistaken for each other (0 1 I l O).
    private const string CodeCharacters = "abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 8;

    public static bool MayInvite(InvitePolicy policy, LocalUser user) => policy switch
    {
        InvitePolicy.Everyone => true,
        InvitePolicy.Admins => user.Role == UserRole.Admin,
        _ => false
    };

    public bool MayInvite(AuthUser user) => options.Value.Invites switch
    {
        InvitePolicy.Everyone => true,
        InvitePolicy.Admins => user.IsAdmin,
        _ => false
    };

    /// <summary>The user's invites, newest first.</summary>
    public async Task<IReadOnlyList<InviteView>> ListAsync(HttpRequest request, Guid userId, CancellationToken cancellationToken = default)
    {
        var rows = await db.Invites.AsNoTracking().Where(x => x.CreatedById == userId).OrderByDescending(x => x.CreatedUtc).ToListAsync(cancellationToken);
        return rows.Select(x => View(request, x)).ToList();
    }

    /// <summary>Makes an invite. Returns it, or the reason it can't be made.</summary>
    public async Task<(InviteView? Invite, string? Error)> CreateAsync(HttpRequest request, AuthUser user, NewInvite form, CancellationToken cancellationToken = default)
    {
        if (!MayInvite(user))
        {
            return (null, "You can't make invites here.");
        }

        if (form.MaxUses is { } uses && !SignUpLimits.InviteMaxUses.Contains(uses))
        {
            return (null, $"maxUses must be one of {string.Join(", ", SignUpLimits.InviteMaxUses)}, or left out for no limit.");
        }

        if (form.ExpiresInMinutes is { } minutes && !SignUpLimits.InviteExpiryMinutes.Contains(minutes))
        {
            return (null, $"expiresInMinutes must be one of {string.Join(", ", SignUpLimits.InviteExpiryMinutes)}, or left out for never.");
        }

        var comment = string.IsNullOrWhiteSpace(form.Comment) ? null : form.Comment.Trim();
        if (comment?.Length > SignUpLimits.MaxInviteCommentLength)
        {
            return (null, $"Keep the note under {SignUpLimits.MaxInviteCommentLength} characters.");
        }

        var invite = new Invite
        {
            Code = await NewCodeAsync(cancellationToken),
            CreatedById = user.Id,
            Comment = comment,
            MaxUses = form.MaxUses,
            ExpiresUtc = form.ExpiresInMinutes is { } m ? DateTimeOffset.UtcNow.AddMinutes(m) : null,
            AutoFollow = form.AutoFollow
        };
        db.Invites.Add(invite);
        await db.SaveChangesAsync(cancellationToken);
        return (View(request, invite), null);
    }

    /// <summary>Stops one of the user's invites working (Mastodon's "expire"). False when it isn't theirs.</summary>
    public async Task<bool> ExpireAsync(Guid userId, Guid id, CancellationToken cancellationToken = default)
    {
        var invite = await db.Invites.FirstOrDefaultAsync(x => x.Id == id && x.CreatedById == userId, cancellationToken);
        if (invite is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (invite.ExpiresUtc is null || invite.ExpiresUtc > now)
        {
            invite.ExpiresUtc = now;
            await db.SaveChangesAsync(cancellationToken);
        }

        return true;
    }

    private InviteView View(HttpRequest request, Invite x) => new(
        x.Id,
        x.Code,
        urls.Absolute(request, $"/invite/{x.Code}"),
        x.Comment,
        x.MaxUses,
        x.Uses,
        x.ExpiresUtc,
        x.AutoFollow,
        x.IsUsable(DateTimeOffset.UtcNow),
        x.CreatedUtc);

    private async Task<string> NewCodeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var code = RandomNumberGenerator.GetString(CodeCharacters, CodeLength);
            if (!await db.Invites.AnyAsync(x => x.Code == code, cancellationToken))
            {
                return code;
            }
        }
    }
}
