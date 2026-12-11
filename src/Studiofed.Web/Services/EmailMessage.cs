namespace Studiofed.Web.Services;

public sealed record EmailMessage(string To, string Subject, string BodyText);

