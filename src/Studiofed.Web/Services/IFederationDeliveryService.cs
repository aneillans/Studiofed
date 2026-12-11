namespace Studiofed.Web.Services;

public interface IFederationDeliveryService
{
    Task<int> DeliverPendingAsync(CancellationToken cancellationToken = default);
}

