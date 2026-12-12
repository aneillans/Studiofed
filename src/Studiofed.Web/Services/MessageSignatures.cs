using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Studiofed.Web.Services;

/// <summary>
/// Verifies RFC 9421 HTTP Message Signatures (Signature-Input and Signature headers) with an RFC 9530 Content-Digest.
/// Mastodon 4.7 and later sign a delivery this way when the older draft-cavage signature got a 400 or 401, and
/// Mastodon has verified them since 4.5. Only RSA keys are supported, as on Mastodon.
/// </summary>
public static class MessageSignatures
{
    /// <summary>One signature from the headers: the label both headers use, what it covers and how.</summary>
    public sealed record Entry(
        string Label,
        IReadOnlyList<string> Components,
        string Parameters,
        string? KeyId,
        long? Created,
        long? Expires,
        string? Algorithm,
        byte[] Signature);

    /// <summary>
    /// The signatures in a request, one per label present in both headers. Empty when either header doesn't parse.
    /// A component with parameters (;sf, ;key, ;req and the like) makes its signature unusable, so it's left out.
    /// </summary>
    public static IReadOnlyList<Entry> Parse(string signatureInput, string signature)
    {
        var inputs = StructuredFields.ParseDictionary(signatureInput);
        var values = StructuredFields.ParseDictionary(signature);
        if (inputs is null || values is null)
        {
            return [];
        }

        var entries = new List<Entry>();
        foreach (var (label, input) in inputs)
        {
            if (!input.IsInnerList
                || !values.TryGetValue(label, out var value)
                || value.IsInnerList
                || value.Item is not byte[] signatureBytes)
            {
                continue;
            }

            var components = new List<string>();
            var usable = true;
            foreach (var member in input.Members)
            {
                if (member.Item is not StructuredFields.SfString name || member.Parameters.Count > 0)
                {
                    usable = false;
                    break;
                }

                components.Add(name.Value);
            }

            if (!usable || components.Count != components.Distinct(StringComparer.Ordinal).Count())
            {
                continue;
            }

            entries.Add(new Entry(
                label,
                components,
                StructuredFields.SerializeInnerList(input),
                input.Parameter("keyid") is StructuredFields.SfString keyId ? keyId.Value : null,
                input.Parameter("created") as long?,
                input.Parameter("expires") as long?,
                input.Parameter("alg") is StructuredFields.SfString alg ? alg.Value : null,
                signatureBytes));
        }

        return entries;
    }

    /// <summary>
    /// The signature base (RFC 9421 section 2.5) for an entry, or null when a component it covers is unknown or
    /// absent. <paramref name="derived"/> gives a derived component's value (@method, @target-uri and so on) and
    /// <paramref name="header"/> a header's value by lowercase name; either returns null when there's none.
    /// </summary>
    public static string? SignatureBase(Entry entry, Func<string, string?> derived, Func<string, string?> header)
    {
        var lines = new StringBuilder();
        foreach (var name in entry.Components)
        {
            var value = name.StartsWith('@') ? derived(name) : header(name);
            if (value is null || name != name.ToLowerInvariant() || name == "@signature-params")
            {
                return null;
            }

            lines.Append('"').Append(name).Append("\": ").Append(value).Append('\n');
        }

        lines.Append("\"@signature-params\": ").Append(entry.Parameters);
        return lines.ToString();
    }

    /// <summary>Whether the signature verifies under the key. alg, when given, must suit an RSA key.</summary>
    public static bool Verify(string publicKeyPem, Entry entry, string signatureBase)
    {
        var padding = entry.Algorithm switch
        {
            null or "rsa-v1_5-sha256" => (Hash: HashAlgorithmName.SHA256, Padding: RSASignaturePadding.Pkcs1),
            "rsa-pss-sha512" => (Hash: HashAlgorithmName.SHA512, Padding: RSASignaturePadding.Pss),
            _ => default
        };
        if (padding.Padding is null)
        {
            return false;
        }

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            return rsa.VerifyData(Encoding.UTF8.GetBytes(signatureBase), entry.Signature, padding.Hash, padding.Padding);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a Content-Digest header (RFC 9530) has a sha-256 or sha-512 of exactly these bytes. Every supported
    /// digest listed must match, and at least one must be there.
    /// </summary>
    public static bool ContentDigestMatches(string contentDigest, byte[] body)
    {
        var digests = StructuredFields.ParseDictionary(contentDigest);
        if (digests is null)
        {
            return false;
        }

        var matched = false;
        foreach (var (algorithm, value) in digests)
        {
            byte[]? expected = algorithm switch
            {
                "sha-256" => SHA256.HashData(body),
                "sha-512" => SHA512.HashData(body),
                _ => null
            };
            if (expected is null)
            {
                continue;
            }

            if (value.IsInnerList || value.Item is not byte[] actual || !CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                return false;
            }

            matched = true;
        }

        return matched;
    }

    /// <summary>The time a Unix timestamp names, or null for one out of range.</summary>
    public static DateTimeOffset? Time(long? unixSeconds)
    {
        if (unixSeconds is not { } seconds)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>
/// The parts of RFC 8941 Structured Field Values that HTTP Message Signatures and Content-Digest use: dictionaries
/// whose members are items or inner lists, with parameters.
/// </summary>
public static class StructuredFields
{
    /// <summary>An sf-string, kept apart from a token so each serializes as it came.</summary>
    public sealed record SfString(string Value);

    /// <summary>An sf-token.</summary>
    public sealed record SfToken(string Value);

    /// <summary>A bare item (string, token, long, decimal, bool or byte[]) with its parameters, in order.</summary>
    public sealed record Member(object Item, IReadOnlyList<KeyValuePair<string, object>> Parameters);

    /// <summary>A dictionary value: an item, or an inner list of items. Parameters belong to the item or the list.</summary>
    public sealed record Value(bool IsInnerList, object? Item, IReadOnlyList<Member> Members, IReadOnlyList<KeyValuePair<string, object>> Parameters)
    {
        public object? Parameter(string key)
            => Parameters.LastOrDefault(p => p.Key == key) is { Key: not null } found ? found.Value : null;
    }

    /// <summary>The dictionary's members in order (a repeated key keeps its last value), or null when it doesn't parse.</summary>
    public static IReadOnlyList<KeyValuePair<string, Value>>? ParseDictionaryList(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var parser = new Parser(text);
        try
        {
            return parser.Dictionary();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The dictionary keyed by member name, or null when it doesn't parse.</summary>
    public static Dictionary<string, Value>? ParseDictionary(string? text)
    {
        var members = ParseDictionaryList(text);
        if (members is null)
        {
            return null;
        }

        var map = new Dictionary<string, Value>(StringComparer.Ordinal);
        foreach (var (key, value) in members)
        {
            map[key] = value;
        }

        return map;
    }

    /// <summary>An inner list with its parameters, serialized as RFC 8941 section 4.1.1.1 says.</summary>
    public static string SerializeInnerList(Value value)
    {
        var text = new StringBuilder("(");
        for (var i = 0; i < value.Members.Count; i++)
        {
            if (i > 0)
            {
                text.Append(' ');
            }

            text.Append(SerializeBareItem(value.Members[i].Item));
            AppendParameters(text, value.Members[i].Parameters);
        }

        text.Append(')');
        AppendParameters(text, value.Parameters);
        return text.ToString();
    }

    private static void AppendParameters(StringBuilder text, IReadOnlyList<KeyValuePair<string, object>> parameters)
    {
        foreach (var (key, item) in parameters)
        {
            text.Append(';').Append(key);
            if (item is not true)
            {
                text.Append('=').Append(SerializeBareItem(item));
            }
        }
    }

    private static string SerializeBareItem(object item) => item switch
    {
        SfString s => "\"" + s.Value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        SfToken t => t.Value,
        long l => l.ToString(CultureInfo.InvariantCulture),
        decimal d => d.ToString("0.0##", CultureInfo.InvariantCulture),
        bool b => b ? "?1" : "?0",
        byte[] bytes => ":" + Convert.ToBase64String(bytes) + ":",
        _ => throw new FormatException("Unknown item")
    };

    private sealed class Parser(string text)
    {
        private int _at;

        public List<KeyValuePair<string, Value>> Dictionary()
        {
            var members = new List<KeyValuePair<string, Value>>();
            SkipSpaces();
            while (_at < text.Length)
            {
                var key = Key();
                Value value;
                if (Peek() == '=')
                {
                    _at++;
                    value = Peek() == '(' ? InnerList() : ItemValue();
                }
                else
                {
                    value = new Value(false, true, [], Parameters());
                }

                members.RemoveAll(m => m.Key == key);
                members.Add(new(key, value));

                SkipOws();
                if (_at >= text.Length)
                {
                    return members;
                }

                Expect(',');
                SkipOws();
                if (_at >= text.Length)
                {
                    throw new FormatException("Trailing comma");
                }
            }

            return members;
        }

        private Value ItemValue()
        {
            var item = BareItem();
            return new Value(false, item, [], Parameters());
        }

        private Value InnerList()
        {
            Expect('(');
            var members = new List<Member>();
            while (true)
            {
                while (Peek() == ' ')
                {
                    _at++;
                }

                if (Peek() == ')')
                {
                    _at++;
                    return new Value(true, null, members, Parameters());
                }

                var item = BareItem();
                members.Add(new Member(item, Parameters()));
                if (Peek() is not (' ' or ')'))
                {
                    throw new FormatException("Bad inner list");
                }
            }
        }

        private List<KeyValuePair<string, object>> Parameters()
        {
            var parameters = new List<KeyValuePair<string, object>>();
            while (Peek() == ';')
            {
                _at++;
                while (Peek() == ' ')
                {
                    _at++;
                }

                var key = Key();
                object value = true;
                if (Peek() == '=')
                {
                    _at++;
                    value = BareItem();
                }

                parameters.RemoveAll(p => p.Key == key);
                parameters.Add(new(key, value));
            }

            return parameters;
        }

        private string Key()
        {
            var start = _at;
            if (!(Peek() is >= 'a' and <= 'z' or '*'))
            {
                throw new FormatException("Bad key");
            }

            while (Peek() is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.' or '*')
            {
                _at++;
            }

            return text[start.._at];
        }

        private object BareItem()
        {
            var c = Peek();
            if (c == '"')
            {
                return String();
            }

            if (c == ':')
            {
                return ByteSequence();
            }

            if (c == '?')
            {
                _at++;
                var b = Peek();
                _at++;
                return b switch { '1' => true, '0' => false, _ => throw new FormatException("Bad boolean") };
            }

            if (c is '-' or >= '0' and <= '9')
            {
                return Number();
            }

            if (c is '*' or >= 'a' and <= 'z' or >= 'A' and <= 'Z')
            {
                var start = _at++;
                while (_at < text.Length && (char.IsAsciiLetterOrDigit(text[_at]) || ":/!#$%&'*+-.^_`|~".Contains(text[_at])))
                {
                    _at++;
                }

                return new SfToken(text[start.._at]);
            }

            throw new FormatException("Bad item");
        }

        private SfString String()
        {
            Expect('"');
            var value = new StringBuilder();
            while (_at < text.Length)
            {
                var c = text[_at++];
                if (c == '\\')
                {
                    var next = _at < text.Length ? text[_at++] : '\0';
                    if (next is not ('"' or '\\'))
                    {
                        throw new FormatException("Bad escape");
                    }

                    value.Append(next);
                }
                else if (c == '"')
                {
                    return new SfString(value.ToString());
                }
                else if (c < 0x20 || c > 0x7e)
                {
                    throw new FormatException("Bad string character");
                }
                else
                {
                    value.Append(c);
                }
            }

            throw new FormatException("Unterminated string");
        }

        private byte[] ByteSequence()
        {
            Expect(':');
            var end = text.IndexOf(':', _at);
            if (end < 0)
            {
                throw new FormatException("Unterminated byte sequence");
            }

            var encoded = text[_at..end];
            _at = end + 1;
            return Convert.FromBase64String(encoded);
        }

        private object Number()
        {
            var start = _at;
            if (Peek() == '-')
            {
                _at++;
            }

            while (Peek() is >= '0' and <= '9' or '.')
            {
                _at++;
            }

            var raw = text[start.._at];
            if (raw.Contains('.'))
            {
                return decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)
                    ? d
                    : throw new FormatException("Bad decimal");
            }

            return raw.Length <= 16 && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)
                ? l
                : throw new FormatException("Bad integer");
        }

        private char Peek() => _at < text.Length ? text[_at] : '\0';

        private void Expect(char c)
        {
            if (Peek() != c)
            {
                throw new FormatException($"Expected {c}");
            }

            _at++;
        }

        private void SkipSpaces()
        {
            while (Peek() == ' ')
            {
                _at++;
            }
        }

        private void SkipOws()
        {
            while (Peek() is ' ' or '\t')
            {
                _at++;
            }
        }
    }
}
