using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Wander.Core.Share;

namespace Wander.Network.Share
{
    public record ShareDevice(string Name, bool Server, bool Online, bool Listening, string Accepts);

    /// <summary>Talks to the hub: sends, and fetches what is waiting. Every transfer goes on from where it broke off.</summary>
    public sealed class ShareClient : IDisposable
    {
        private const int PieceBytes = 16 * 1024 * 1024;

        private readonly HttpClient _http;

        /// <summary>A connection on which nothing moved for this long is given up and tried again.</summary>
        public TimeSpan Stalled { get; init; } = TimeSpan.FromSeconds(20);

        /// <summary>How long a sender goes on trying while nothing gets through.</summary>
        public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(30);

        public ShareClient(string hubUrl, HttpMessageHandler? handler = null)
        {
            _http = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
            {
                BaseAddress = new Uri(hubUrl.TrimEnd('/') + "/share/v1/"),
                Timeout = Timeout.InfiniteTimeSpan,   // each call has its own limit below
            };
            _http.DefaultRequestHeaders.Add(ShareEndpoints.OursHeader, "1");
        }

        public void Dispose() => _http.Dispose();

        public Task<List<ShareDevice>> DevicesAsync(CancellationToken ct = default) => GetAsync<List<ShareDevice>>("devices", ct);
        public Task<List<Offer>> OffersAsync(CancellationToken ct = default) => GetAsync<List<Offer>>("offers", ct);
        public async Task<string> MeAsync(CancellationToken ct = default) => (await GetAsync<JsonElement>("me", ct)).GetProperty("device").GetString()!;

        public Task<Offer> OfferAsync(OfferRequest request, CancellationToken ct = default) =>
            AskAsync(() => new HttpRequestMessage(HttpMethod.Post, "offers") { Content = JsonContent.Create(request, options: ShareJson.Options) }, ct);
        public Task<Offer> AcceptAsync(string id, CancellationToken ct = default) => AskAsync(() => new(HttpMethod.Post, $"offers/{id}/accept"), ct);
        public Task<Offer> DoneAsync(string id, CancellationToken ct = default) => AskAsync(() => new(HttpMethod.Post, $"offers/{id}/done"), ct);
        public Task<Offer> EndAsync(string id, CancellationToken ct = default) => AskAsync(() => new(HttpMethod.Delete, $"offers/{id}"), ct);

        /// <summary>
        /// Sends a file. One that an earlier run left half sent (same device, name and size) goes on; if the file changed since,
        /// the hash of the whole says so and it starts over.
        /// </summary>
        public async Task<Offer> SendFileAsync(string path, string to, Action<long, long>? progress = null, CancellationToken ct = default)
        {
            // Nobody may write to it meanwhile: what is sent is one state of the file
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var name = Path.GetFileName(path);
            var me = await MeAsync(ct);
            var half = (await OffersAsync(ct)).LastOrDefault(o => o.State == OfferState.Uploading && o.From == me && o.Size == file.Length
                && o.To.Equals(to, StringComparison.OrdinalIgnoreCase) && o.Name == SafeName.Clean(name));

            for (var again = false; ; again = true)
            {
                var offer = again || half == null ? await OfferAsync(new OfferRequest(OfferKind.File, to, name, file.Length, null, null), ct) : half;
                if (offer.State != OfferState.Uploading) return offer;   // an empty file is complete as it is
                try
                {
                    return await UploadAsync(offer, file, progress, ct);
                }
                catch (ShareException e) when (e.Code is "hash" or "ended" && half != null && !again)
                {
                    // the half that was there is not this file, or it just expired
                }
            }
        }

        private async Task<Offer> UploadAsync(Offer offer, FileStream file, Action<long, long>? progress, CancellationToken ct)
        {
            var buffer = new byte[(int)Math.Min(PieceBytes, file.Length)];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long hashed = 0, offset = -1, furthest = 0;
            var held = (At: -1L, Length: 0);   // which piece the buffer holds
            var lastMoved = Stopwatch.StartNew();
            var wait = 0;

            while (true)
            {
                try
                {
                    if (offset < 0)
                    {
                        using var head = await SendAsync(() => new(HttpMethod.Head, $"offers/{offer.Id}/content"), HttpCompletionOption.ResponseHeadersRead, ct);
                        offset = Offset(head);
                        if (offset > furthest) { furthest = offset; lastMoved.Restart(); }   // a piece that broke off still got further
                        progress?.Invoke(offset, file.Length);
                    }

                    if (held.At < 0 || offset < held.At || offset > held.At + held.Length || (offset == held.At + held.Length && offset < file.Length))
                    {
                        // Hashing goes in order and once; what is sent again was hashed before
                        file.Position = Math.Min(hashed, offset);
                        while (file.Position < offset)
                        {
                            var skipped = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offset - file.Position)), ct);
                            if (file.Position > hashed) { hash.AppendData(buffer, 0, skipped); hashed = file.Position; }
                        }
                        var length = (int)Math.Min(buffer.Length, file.Length - offset);
                        await file.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
                        held = (offset, length);
                        var fresh = (int)(offset + length - hashed);
                        if (fresh > 0) { hash.AppendData(buffer, length - fresh, fresh); hashed = offset + length; }
                    }

                    var from = (int)(offset - held.At);
                    var last = held.At + held.Length == file.Length;
                    using var moving = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    moving.CancelAfter(Stalled);
                    var start = offset;
                    using var request = new HttpRequestMessage(HttpMethod.Patch, $"offers/{offer.Id}/content")
                    {
                        Content = new MovingContent(buffer.AsMemory(from, held.Length - from), sent =>
                        {
                            moving.CancelAfter(Stalled);
                            progress?.Invoke(start + sent, file.Length);
                        }),
                    };
                    request.Headers.Add(ShareEndpoints.OffsetHeader, offset.ToString());
                    if (last) request.Headers.Add(ShareEndpoints.DigestHeader, $"sha-256=:{Convert.ToBase64String(hash.GetCurrentHash())}:");
                    using var answer = await _http.SendAsync(request, moving.Token);
                    await ThrowIfRefusedAsync(answer, ct);
                    var after = (await answer.Content.ReadFromJsonAsync<Offer>(ShareJson.Options, ct))!;
                    if (after.State != OfferState.Uploading) return after;
                    var arrived = Offset(answer);
                    if (arrived > offset) { furthest = arrived; lastMoved.Restart(); wait = 0; }
                    offset = arrived;
                }
                catch (Exception e) when (Passing(e, ct))
                {
                    if (lastMoved.Elapsed > GiveUpAfter) throw;
                    wait = Math.Min(Math.Max(1, wait * 2), 15);
                    await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                    offset = -1;   // ask how far it got
                }
                catch (ShareException e) when (e.Code == "complete")
                {
                    // The last answer was lost on the way: the hub had it all
                    var now = await GetAsync<Offer>($"offers/{offer.Id}", ct);
                    if (now.State is OfferState.Waiting or OfferState.Delivered) return now;
                    throw;
                }
            }
        }

        /// <summary>
        /// Fetches a file into <paramref name="part"/>, going on from what is there, and checks it. One try. A file that is still on
        /// its way to the hub is fetched as it arrives there.
        /// </summary>
        public async Task DownloadAsync(Offer offer, string part, CancellationToken ct)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous))
            {
                if (file.Length > offer.Size) file.SetLength(0);
                var buffer = new byte[256 * 1024];
                int read;
                while ((read = await file.ReadAsync(buffer, ct)) > 0) hash.AppendData(buffer, 0, read);

                if (file.Length < offer.Size)
                {
                    using var moving = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    moving.CancelAfter(Stalled);
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"offers/{offer.Id}/content?follow=true");
                    if (file.Length > 0) request.Headers.Range = new RangeHeaderValue(file.Length, null);
                    using var answer = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, moving.Token);
                    await ThrowIfRefusedAsync(answer, ct);
                    if (file.Length > 0 && answer.Content.Headers.ContentRange?.From != file.Length)
                        throw new IOException("The hub did not go on from where the download stopped.");
                    await using var body = await answer.Content.ReadAsStreamAsync(moving.Token);
                    while ((read = await body.ReadAsync(buffer, moving.Token)) > 0)
                    {
                        moving.CancelAfter(Stalled);
                        await file.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None);
                        hash.AppendData(buffer, 0, read);
                    }
                    if (file.Length != offer.Size) throw new IOException("The download broke off.");
                }
                file.Flush(flushToDisk: true);
            }
            for (var tries = 0; offer.State == OfferState.Uploading; tries++)
            {
                // The last byte is here before the hub has checked the whole
                if (tries > 0) await Task.Delay(50, ct);
                offer = await GetAsync<Offer>($"offers/{offer.Id}", ct);
                if (tries == 400) throw new IOException("The hub has not finished with the file.");
            }
            if (offer.State != OfferState.Waiting) throw new ShareException(410, "ended", $"This item is {offer.State}.");
            if (Convert.ToHexString(hash.GetHashAndReset()).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase)) return;
            File.Delete(part);
            throw new IOException("What arrived is not what was sent; it is fetched again.");
        }

        /// <summary>What the hub says while it lasts; ends when the connection does. Yields null once it is connected.</summary>
        public async IAsyncEnumerable<Offer?> EventsAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            using var silent = CancellationTokenSource.CreateLinkedTokenSource(ct);
            silent.CancelAfter(TimeSpan.FromSeconds(45));   // the hub says something every 15
            using var answer = await _http.GetAsync("events", HttpCompletionOption.ResponseHeadersRead, silent.Token);
            await ThrowIfRefusedAsync(answer, ct);
            using var reader = new StreamReader(await answer.Content.ReadAsStreamAsync(silent.Token));
            yield return null;
            while (await reader.ReadLineAsync(silent.Token) is { } line)
            {
                silent.CancelAfter(TimeSpan.FromSeconds(45));
                if (line.StartsWith("data: ", StringComparison.Ordinal)) yield return JsonSerializer.Deserialize<Offer>(line[6..], ShareJson.Options);
            }
        }

        /// <summary>Trouble on the way that goes by: a cut, a restart, a hub still busy with the piece that broke off.</summary>
        public static bool Passing(Exception e, CancellationToken ct) => !ct.IsCancellationRequested && e switch
        {
            ShareException s => s.Status is 409 && s.Code == "offset" || s.Status is 408 or 423 or 500 or 502 or 503 or 504,
            HttpRequestException or IOException or OperationCanceledException => true,
            _ => false,
        };

        private async Task<T> GetAsync<T>(string path, CancellationToken ct)
        {
            using var answer = await SendAsync(() => new(HttpMethod.Get, path), HttpCompletionOption.ResponseContentRead, ct);
            return (await answer.Content.ReadFromJsonAsync<T>(ShareJson.Options, ct))!;
        }

        private async Task<Offer> AskAsync(Func<HttpRequestMessage> request, CancellationToken ct)
        {
            using var answer = await SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            return (await answer.Content.ReadFromJsonAsync<Offer>(ShareJson.Options, ct))!;
        }

        private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, HttpCompletionOption option, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Stalled);
            using var request = make();
            var answer = await _http.SendAsync(request, option, limit.Token);
            try { await ThrowIfRefusedAsync(answer, limit.Token); }
            catch { answer.Dispose(); throw; }
            return answer;
        }

        private static long Offset(HttpResponseMessage answer) =>
            answer.Headers.TryGetValues(ShareEndpoints.OffsetHeader, out var v) && long.TryParse(v.First(), out var n) ? n
                : throw new IOException("The hub did not say how much it has.");

        private static async Task ThrowIfRefusedAsync(HttpResponseMessage answer, CancellationToken ct)
        {
            if (answer.IsSuccessStatusCode) return;
            string? code = null, message = null;
            try
            {
                var said = await answer.Content.ReadFromJsonAsync<JsonElement>(ct);
                if (said.ValueKind == JsonValueKind.Object)
                {
                    code = said.TryGetProperty("error", out var c) ? c.GetString() : null;
                    message = said.TryGetProperty("message", out var m) ? m.GetString() : null;
                }
            }
            catch (JsonException) { }
            throw new ShareException((int)answer.StatusCode, code ?? "http", message ?? $"The hub answered {(int)answer.StatusCode}.");
        }

        /// <summary>A piece that says how far it is, so that slow and stopped can be told apart.</summary>
        private sealed class MovingContent(ReadOnlyMemory<byte> piece, Action<long> moved) : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, default);

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
            {
                const int step = 256 * 1024;
                for (var at = 0; at < piece.Length; at += step)
                {
                    var length = Math.Min(step, piece.Length - at);
                    await stream.WriteAsync(piece.Slice(at, length), ct);
                    moved(at + length);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = piece.Length;
                return true;
            }
        }
    }
}
