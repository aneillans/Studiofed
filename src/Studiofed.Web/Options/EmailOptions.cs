
namespace Studiofed.Web.Options;

public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public bool Enabled { get; set; }
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string? SmtpUsername { get; set; }
    public string? SmtpPassword { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public string? FromDisplayName { get; set; }
    public string PasswordResetBaseUrl { get; set; } = string.Empty;
    public bool NotifyAdminsOnRemoteReport { get; set; } = true;
    public string[] AdminRecipients { get; set; } = [];
}

