namespace Studiofed.Web.Options;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public int MinPasswordLength { get; set; } = 12;
    public bool ExposePasswordResetTokenInResponse { get; set; }
    public int SessionDays { get; set; } = 7;
    public int PasswordResetMinutes { get; set; } = 30;
}

