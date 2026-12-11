namespace Studiofed.Web.Services;

public interface IAdminRecipientResolver
{
    Task<IReadOnlyList<string>> GetAdminRecipientsAsync(CancellationToken cancellationToken = default);
}

