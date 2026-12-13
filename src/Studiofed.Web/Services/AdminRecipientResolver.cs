using Studiofed.Web.Models;
using Studiofed.Web.Data;
using Studiofed.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Studiofed.Web.Services;

public sealed class AdminRecipientResolver(
    AppDbContext dbContext,
    IOptions<EmailOptions> emailOptions) : IAdminRecipientResolver
{
    public async Task<IReadOnlyList<string>> GetAdminRecipientsAsync(CancellationToken cancellationToken = default)
    {
        var configured = emailOptions.Value.AdminRecipients
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToArray();

        var adminEmails = await dbContext.LocalUsers
            .AsNoTracking()
            .Where(x => x.Role != UserRole.User && x.Email != null)
            .Select(x => x.Email!)
            .ToListAsync(cancellationToken);

        return configured
            .Concat(adminEmails)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

