using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace FrontLine.Community;

public sealed record VerifiedFeed(long Id, string PayloadHash, DateTimeOffset ExpiresAt, JsonElement Content);

public sealed class FeedVerifier
{
    public const int MaxBytes = 65536;
    private static readonly byte[] Prefix = Encoding.ASCII.GetBytes("FrontLine/community/v1\0");
    private readonly Ed25519PublicKeyParameters ed;
    private readonly MLDsaPublicKeyParameters ml;
    // Supply only trusted keys embedded at build time; never keys downloaded with the feed.
    public FeedVerifier(string edKey, string mlKey)
    {
        ed = new Ed25519PublicKeyParameters(Decode(edKey, 32), 0);
        ml = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, Decode(mlKey, 1952));
    }
    public VerifiedFeed Verify(byte[] raw, DateTimeOffset now, long minimumId = 1, string? previousHash = null)
    {
        using var env = Parse(raw);
        var e = env.RootElement;
        Fields(e, "payload", "ed25519", "mldsa65");
        var p = Decode(e.GetProperty("payload").GetString()!);
        var es = Decode(e.GetProperty("ed25519").GetString()!, 64);
        var ms = Decode(e.GetProperty("mldsa65").GetString()!, 3309);
        var message = new byte[Prefix.Length + p.Length];
        Prefix.CopyTo(message, 0); p.CopyTo(message, Prefix.Length);
        var a = new Ed25519Signer(); a.Init(false, ed); a.BlockUpdate(message, 0, message.Length);
        Require(a.VerifySignature(es), "Invalid Ed25519 signature");
        var b = new MLDsaSigner(MLDsaParameters.ml_dsa_65, false); b.Init(false, ml); b.BlockUpdate(message, 0, message.Length);
        Require(b.VerifySignature(ms), "Invalid ML-DSA-65 signature");
        using var doc = Parse(p); var f = doc.RootElement;
        int schema = f.GetProperty("schema_version").GetInt32();
        if (schema == 2)
            Fields(f, "featured", "whats_next", "requests", "schema_version", "product", "channel", "feed_id", "issued_at", "expires_at", "translations");
        else
            Fields(f, "featured", "whats_next", "requests", "schema_version", "product", "channel", "feed_id", "issued_at", "expires_at");
        Require((schema == 1 || schema == 2) && f.GetProperty("product").GetString() == "FrontLine Lyrics" && f.GetProperty("channel").GetString() == "microsoft-store", "Invalid metadata");
        long id = f.GetProperty("feed_id").GetInt64();
        Require(id >= 1 && id <= 9007199254740991L && id >= minimumId, "Invalid or older feed ID");
        string hash = Convert.ToHexString(SHA256.HashData(p));
        Require(id != minimumId || previousHash == null || string.Equals(hash, previousHash, StringComparison.OrdinalIgnoreCase), "Different payload for previously accepted ID");
        var issued = Date(f.GetProperty("issued_at")); var expires = Date(f.GetProperty("expires_at"));
        Require(issued < expires && expires - issued <= TimeSpan.FromDays(30) && issued <= now.AddMinutes(5) && expires > now, "Invalid validity window");
        var featured = f.GetProperty("featured"); Fields(featured, "badge", "title", "text", "link", "link_label");
        Text(featured, "badge", 40); Text(featured, "title", 120); Text(featured, "text", 2000);
        Require(featured.GetProperty("link").GetString() == "" && featured.GetProperty("link_label").GetString() == "", "External links disabled");
        var next = f.GetProperty("whats_next"); Fields(next, "title", "text"); Text(next, "title", 120); Text(next, "text", 2000);
        var requests = f.GetProperty("requests"); Require(requests.ValueKind == JsonValueKind.Array && requests.GetArrayLength() <= 20, "Invalid requests");
        foreach (var r in requests.EnumerateArray()) { Fields(r, "title", "text", "status"); Text(r, "title", 120); Text(r, "text", 500); Require(r.GetProperty("status").GetString() is "resolved" or "planned" or "known", "Invalid request status"); }
        if (schema == 2)
        {
            var translations = f.GetProperty("translations"); Fields(translations, "pt", "es", "id");
            foreach (var language in translations.EnumerateObject())
            {
                Fields(language.Value, "featured", "whats_next");
                foreach (var column in language.Value.EnumerateObject())
                {
                    Fields(column.Value, "title", "text"); Text(column.Value, "title", 120); Text(column.Value, "text", 2000);
                }
            }
        }
        return new(id, hash, expires, f.Clone());
    }
    private static void Require(bool ok, string reason) { if (!ok) throw new InvalidDataException(reason); }
    private static JsonDocument Parse(byte[] raw) { Require(raw.Length > 0 && raw.Length <= MaxBytes, "Invalid file size"); return JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 12 }); }
    private static byte[] Decode(string s, int? length = null) { var bytes = Convert.FromBase64String(s); Require(Convert.ToBase64String(bytes) == s && (length == null || bytes.Length == length), "Invalid Base64"); return bytes; }
    private static void Fields(JsonElement obj, params string[] expected) { Require(obj.ValueKind == JsonValueKind.Object, "Expected object"); var remaining = new HashSet<string>(expected, StringComparer.Ordinal); foreach (var item in obj.EnumerateObject()) Require(remaining.Remove(item.Name), "Unexpected or duplicate property"); Require(remaining.Count == 0, "Missing property"); }
    private static DateTimeOffset Date(JsonElement e) => DateTimeOffset.ParseExact(e.GetString()!, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    private static int RuneCount(string s) { int count = 0; foreach (var rune in s.EnumerateRunes()) count++; return count; }
    private static void Text(JsonElement obj, string name, int max) { var s = obj.GetProperty(name).GetString(); Require(s != null && !string.IsNullOrWhiteSpace(s) && RuneCount(s) <= max && !s.Any(c => c < 32 && c != '\n' && c != '\t'), "Invalid text: " + name); }
}
