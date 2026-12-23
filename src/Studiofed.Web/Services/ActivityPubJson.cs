using System.Text.Json;
using System.Text.Json.Serialization;

namespace Studiofed.Web.Services;

/// <summary>
/// The JSON-LD context our ActivityPub documents carry, modelled on Mastodon's. C# can't name a property
/// "@context" (an anonymous type's @context serializes as "context"), so top-level documents are wrapped
/// with <see cref="Document"/>, which writes "@context" first and then the payload's own properties.
/// Objects embedded in an activity (a Create's object) aren't wrapped.
/// </summary>
public static class ActivityPubJson
{
    public const string ActivityStreams = "https://www.w3.org/ns/activitystreams";
    public const string PublicAudience = ActivityStreams + "#Public";

    public static readonly IReadOnlyList<object> Context =
    [
        ActivityStreams,
        "https://w3id.org/security/v1",
        new Dictionary<string, object>
        {
            ["toot"] = "http://joinmastodon.org/ns#",
            ["manuallyApprovesFollowers"] = "as:manuallyApprovesFollowers",
            ["sensitive"] = "as:sensitive",
            ["Hashtag"] = "as:Hashtag",
            ["Emoji"] = "toot:Emoji",
            ["discoverable"] = "toot:discoverable",
            ["blurhash"] = "toot:blurhash",
            ["suspended"] = "toot:suspended",
            // Account moves, as Mastodon writes them.
            ["movedTo"] = new Dictionary<string, string>
            {
                ["@id"] = "as:movedTo",
                ["@type"] = "@id"
            },
            ["alsoKnownAs"] = new Dictionary<string, string>
            {
                ["@id"] = "as:alsoKnownAs",
                ["@type"] = "@id"
            },
            // FEP-6757 licences, as Pixelfed writes them: a Note's license and an actor's preferred licence.
            ["license"] = new Dictionary<string, string>
            {
                ["@id"] = "http://purl.org/dc/terms/license",
                ["@type"] = "@id"
            },
            ["preferredLicense"] = new Dictionary<string, string>
            {
                ["@id"] = "https://w3id.org/fep/6757#preferredLicense",
                ["@type"] = "@id"
            },
            ["focalPoint"] = new Dictionary<string, string>
            {
                ["@container"] = "@list",
                ["@id"] = "toot:focalPoint"
            }
        }
    ];

    /// <summary>A top-level ActivityPub document: "@context" followed by <paramref name="payload"/>'s properties.</summary>
    public static ActivityPubDocument Document(object payload) => new(payload);
}

/// <summary>
/// Serializes the same way through JsonSerializer.Serialize (stored, signed deliveries) and MVC's JsonResult:
/// property names come from the payload as written, whatever naming policy the caller uses.
/// </summary>
[JsonConverter(typeof(ActivityPubDocumentConverter))]
public sealed class ActivityPubDocument(object payload)
{
    public object Payload { get; } = payload;
}

public sealed class ActivityPubDocumentConverter : JsonConverter<ActivityPubDocument>
{
    private static readonly JsonSerializerOptions Fixed = new();

    public override ActivityPubDocument Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException("ActivityPub documents are only written.");

    public override void Write(Utf8JsonWriter writer, ActivityPubDocument value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("@context");
        JsonSerializer.Serialize(writer, ActivityPubJson.Context, Fixed);

        using var body = JsonSerializer.SerializeToDocument(value.Payload, value.Payload.GetType(), Fixed);
        if (body.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("An ActivityPub document's payload must serialize to a JSON object.");
        }

        foreach (var property in body.RootElement.EnumerateObject())
        {
            // Optional fields left null (no public key yet, no next page) are left out, not sent as null.
            if (!property.NameEquals("@context") && property.Value.ValueKind != JsonValueKind.Null)
            {
                property.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
