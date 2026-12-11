using System.Text.Json;
using System.Text.Json.Nodes;

namespace Studiofed.Web.Telemetry;

/// <summary>
/// Checks an OTLP/JSON trace export from a browser and stamps it as the SPA's. Anyone can post one, so every
/// resource is given the configured service.name: a browser can't pass its spans off as the API's.
/// </summary>
public static class BrowserTraces
{
    /// <summary>The export with each resource's service.name set, or null when it isn't an OTLP/JSON trace export.</summary>
    public static string? Stamp(ReadOnlySpan<byte> json, string serviceName)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is not JsonObject export || export["resourceSpans"] is not JsonArray resourceSpans)
        {
            return null;
        }

        foreach (var item in resourceSpans)
        {
            if (item is not JsonObject resourceSpan)
            {
                return null;
            }

            if (resourceSpan["resource"] is not JsonObject resource)
            {
                resource = [];
                resourceSpan["resource"] = resource;
            }

            if (resource["attributes"] is not JsonArray attributes)
            {
                attributes = [];
                resource["attributes"] = attributes;
            }

            foreach (var named in attributes.Where(x => x is JsonObject a && a["key"]?.GetValueKind() == JsonValueKind.String
                         && (string?)a["key"] == "service.name").ToList())
            {
                attributes.Remove(named);
            }

            attributes.Add(new JsonObject
            {
                ["key"] = "service.name",
                ["value"] = new JsonObject { ["stringValue"] = serviceName }
            });
        }

        return export.ToJsonString();
    }
}
