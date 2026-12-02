using System;
using System.Threading.Tasks;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

namespace FrontLine.Community;

// One instance, called from the UI dispatcher. Only verified bytes reach the view.
internal sealed class CommunityService : IDisposable
{
    internal const string FeedUrl = "https://juliocax.github.io/FrontLine-Lyrics-Desktop/community/feed.signed.json";
    private readonly FeedVerifier verifier = new(TrustedKeys.Ed25519, TrustedKeys.MlDsa65);
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string path;
    private long floor = TrustedKeys.MinimumFeedId;
    private string? hash;
    private bool blocked;
    private byte[]? cached;
    internal VerifiedFeed? Current { get; private set; }
    internal CommunityService(string directory)
    {
        path = Path.Combine(directory, "community-state.json");
        try
        {
            if (!File.Exists(path)) return;
            using var input = File.OpenRead(path);
            if (input.Length > 100000) throw new InvalidDataException();
            var state = JsonSerializer.Deserialize<CacheState>(input) ?? throw new InvalidDataException();
            if (state.Id < TrustedKeys.MinimumFeedId || state.Hash?.Length != 64 || state.Raw == null || state.Raw.Length > FeedVerifier.MaxBytes) throw new InvalidDataException();
            var old = verifier.Verify(state.Raw, state.AcceptedAt, state.Id, state.Hash);
            if (old.Id != state.Id || old.PayloadHash != state.Hash) throw new InvalidDataException();
            floor = state.Id; hash = state.Hash; cached = state.Raw;
            Revalidate();
        }
        catch { blocked = true; Current = null; }
    }
    internal void Revalidate()
    {
        try { Current = cached == null ? null : verifier.Verify(cached, DateTimeOffset.UtcNow, floor, hash); }
        catch { Current = null; }
    }
    internal async Task RefreshAsync(CancellationToken cancellation)
    {
        if (blocked) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var response = await http.GetAsync(FeedUrl, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK) return;
        if (response.Content.Headers.ContentLength > FeedVerifier.MaxBytes) return;
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        while (true)
        {
            int n = await stream.ReadAsync(chunk.AsMemory(), token);
            if (n == 0) break;
            if (buffer.Length + n > FeedVerifier.MaxBytes) return;
            buffer.Write(chunk, 0, n);
        }
        byte[] raw = buffer.ToArray();
        var now = DateTimeOffset.UtcNow;
        var verified = await Task.Run(() => verifier.Verify(raw, now, floor, hash), token);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new CacheState(verified.Id, verified.PayloadHash, raw, now));
                file.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        floor = verified.Id; hash = verified.PayloadHash; cached = raw; Current = verified;
    }
    public void Dispose() => http.Dispose();
    private sealed record CacheState(long Id, string Hash, byte[] Raw, DateTimeOffset AcceptedAt);
}
