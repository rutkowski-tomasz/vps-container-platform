using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Adjutant.Server;

/// <summary>Decides what counts as a secret, and hides it in everything that more people can read than wrote it.</summary>
public static partial class Redaction
{
    public const string Mask = "•••";

    [GeneratedRegex("(?i)(secret|password|passwd|token|private|api_?key|access_?key|credential|_dsn$|database_url$|_key$)")]
    private static partial Regex SecretName();
    /// <summary>scheme://user:password@host</summary>
    [GeneratedRegex(@"(?i)([a-z][a-z0-9+.-]*://[^/\s:@]*:)([^/\s@$]+)(?=@)")]
    private static partial Regex UrlPassword();
    /// <summary>NAME=value, NAME: value and "NAME": "value", for names that sound like secrets.</summary>
    [GeneratedRegex(@"(?im)([\w.-]*(?:secret|password|passwd|token|private|api_?key|access_?key|credential|_dsn|database_url|_key)[\w.-]*[""']?[ \t]*[:=][ \t]*)([""']?)([^\s""'$][^\r\n""']*)")]
    private static partial Regex Assignment();

    /// <summary>Our own access tokens, wherever they show up.</summary>
    [GeneratedRegex("adj_[0-9a-f]{40,}")]
    private static partial Regex OwnToken();

    /// <summary>The end of token/chat, and of nothing else: for other addresses the end is the secret.</summary>
    [GeneratedRegex("/(-?[0-9]+|@[A-Za-z0-9_]+)$")]
    private static partial Regex Chat();

    public static bool IsSecret(string name, string value) => (SecretName().IsMatch(name) || UrlPassword().IsMatch(value)) && !IsReference(value);

    /// <summary>${{db.URL}} points at a secret but holds none.</summary>
    private static bool IsReference(string value) => value.StartsWith("${{", StringComparison.Ordinal);

    /// <summary>Free text such as a compose file or an error message.</summary>
    public static string Scrub(string text) => Assignment().Replace(UrlPassword().Replace(OwnToken().Replace(text, "adj_" + Mask), "$1" + Mask), "$1$2" + Mask);

    /// <summary>The arguments of a call as they may appear on an approval card.</summary>
    public static string Arguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return "{}";
        var root = JsonNode.Parse(args.GetRawText());
        Hide(root);
        return root!.ToJsonString(J.Wire.Options);
    }

    /// <summary>Where alerts would go, without what it takes to write there: whoever allows it should know who will read them.</summary>
    private static string Destination(string s)
    {
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Host.Length == 0) return Chat().Match(s) is { Success: true } m ? Mask + m.Value : Mask;
        if (u.Scheme is not ("smtp" or "smtps")) return $"{u.Scheme}://{u.Authority}/{Mask}";
        try { return $"email to {string.Join(", ", MailRoute.Parse(s).To)} through {u.Host}"; } catch (Refusal) { return Mask; }
    }

    private static void Hide(JsonNode? n)
    {
        if (n is JsonArray a)
        {
            for (var i = 0; i < a.Count; i++) if (a[i]?.GetValueKind() == JsonValueKind.String) a[i] = Scrub(a[i]!.GetValue<string>()); else Hide(a[i]);
            return;
        }
        if (n is not JsonObject o) return;
        foreach (var (k, v) in o.ToList())
        {
            if (v is null) continue;
            if (v.GetValueKind() != JsonValueKind.String) { Hide(v); continue; }
            var s = v.GetValue<string>();
            if (s.Length == 0) continue; // empty means "remove it", which is no secret and has to be seen
            o[k] = k == "target" ? Destination(s) : k is "value" or "password" or "secretKey" or "basicAuth" || IsSecret(k, s) ? Mask : Scrub(s);
        }
    }
}
