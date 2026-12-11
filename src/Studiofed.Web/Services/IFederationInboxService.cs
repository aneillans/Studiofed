namespace Studiofed.Web.Services;

public interface IFederationInboxService
{
    Task ProcessInboundAsync(string username, string payloadJson, CancellationToken cancellationToken = default);
}

