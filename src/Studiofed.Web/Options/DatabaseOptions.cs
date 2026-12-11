namespace Studiofed.Web.Options;

/// <summary>Database settings beyond the connection string (ConnectionStrings:Postgres).</summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>
    /// Whether the server applies pending migrations when it starts (the default). Replicas starting together take
    /// turns through a Postgres advisory lock, so this is safe with any number of them. Turn it off to run the
    /// <c>migrate</c> command yourself before rolling out, such as from a Kubernetes Job.
    /// </summary>
    public bool MigrateOnStartup { get; set; } = true;
}
