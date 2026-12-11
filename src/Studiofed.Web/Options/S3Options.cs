namespace Studiofed.Web.Options;

public sealed class S3Options
{
    public const string SectionName = "S3";

    public string Endpoint { get; set; } = "minio:9000";
    public string AccessKey { get; set; } = "studiofed";
    public string SecretKey { get; set; } = "studiofed-secret";
    public string Bucket { get; set; } = "images";
    public bool UseSsl { get; set; }
}
