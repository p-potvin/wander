using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Wander.Core.Share;

namespace Wander.Network.Share
{
    /// <summary>The hub's routes, /share/v1. docs/PLAN-20261231-SHARE.md has the list and the reasons.</summary>
    public static class ShareEndpoints
    {
        /// <summary>
        /// Every request that changes something carries this header. A web page of another site can make a browser on the tailnet
        /// send plain requests here; it cannot add a header without asking first, and nothing here ever says yes to that.
        /// </summary>
        public const string OursHeader = "X-Wander";
        public const string OffsetHeader = "Upload-Offset";
        public const string DigestHeader = "Repr-Digest";

        private const string CallerKey = "Wander.Share.Caller";

        public static void MapShare(this WebApplication app)
        {
            app.Use(GuardAsync);
            var share = app.MapGroup("/share/v1");

            share.MapGet("/me", (HttpContext http) => Results.Json(new { device = Caller(http).Name, server = Caller(http).IsServer }));

            share.MapGet("/devices", async (TailnetDirectory directory, ShareEvents events, IOptions<ShareOptions> options, CancellationToken ct) =>
                Results.Json((await directory.DevicesAsync(ct)).OrderBy(d => d.Name, StringComparer.Ordinal).Select(d => new
                {
                    name = d.Name,
                    server = d.IsServer,
                    online = d.Online,
                    listening = events.IsListening(d.Name),
                    accepts = AcceptOf(options.Value, d.Name),
                })));

            share.MapPost("/offers", async (HttpContext http, OfferRequest request, TailnetDirectory directory, OfferStore store,
                IOptions<ShareOptions> options, CancellationToken ct) =>
            {
                var from = Caller(http);
                if (from.IsServer && !options.Value.ServersMaySend.Contains(from.Name, StringComparer.OrdinalIgnoreCase))
                    throw new ShareException(403, "server", $"{from.Name} is a server: it may receive, not send.");
                if (string.IsNullOrWhiteSpace(request.To)) throw new ShareException(400, "to", "Say which device it is for.");
                var to = await directory.FindAsync(request.To, ct)
                    ?? throw new ShareException(404, "device", "There is no device of that name on the tailnet.");
                var offer = store.Create(from.Name, request with { To = to.Name }, AcceptOf(options.Value, to.Name));
                return Results.Json(offer, ShareJson.Options, statusCode: StatusCodes.Status201Created);
            });

            share.MapGet("/offers", (HttpContext http, OfferStore store) => Results.Json(store.Of(Caller(http).Name), ShareJson.Options));

            share.MapGet("/offers/{id}", (HttpContext http, string id, OfferStore store) =>
                Results.Json(Theirs(http, store, id), ShareJson.Options));

            share.MapMethods("/offers/{id}/content", ["HEAD"], (HttpContext http, string id, OfferStore store) =>
            {
                var offer = SentBy(http, store, id);
                http.Response.Headers[OffsetHeader] = store.Received(offer.Id).ToString();
                http.Response.Headers["Upload-Complete"] = offer.State == OfferState.Uploading ? "?0" : "?1";
                http.Response.Headers.CacheControl = "no-store";
                return Results.NoContent();
            });

            share.MapPatch("/offers/{id}/content", async (HttpContext http, string id, OfferStore store) =>
            {
                var offer = SentBy(http, store, id);
                if (!long.TryParse(http.Request.Headers[OffsetHeader], out var offset) || offset < 0)
                    throw new ShareException(400, "offset", "A piece says where it starts.");
                // The size was agreed in the offer, and the store stops at it. Kestrel still ends a sender that went silent.
                if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
                var after = await store.AppendAsync(offer.Id, offset, http.Request.Body, ReadDigest(http.Request.Headers[DigestHeader]), http.RequestAborted);
                http.Response.Headers[OffsetHeader] = store.Received(offer.Id).ToString();
                return Results.Json(after, ShareJson.Options);
            });

            share.MapGet("/offers/{id}/content", async (HttpContext http, string id, bool? follow, OfferStore store) =>
            {
                var offer = SentTo(http, store, id);
                if (offer.Kind != OfferKind.File) throw new ShareException(404, "no-content", "This item has no file.");
                if (offer.NeedsYes) throw new ShareException(409, "needs-yes", "This item waits for a yes first.");
                if (follow == true && store.IsArriving(offer.Id))
                {
                    await FollowAsync(http, store, offer);
                    return Results.Empty;
                }
                if (offer.State != OfferState.Waiting) throw new ShareException(409, "not-ready", $"This item is {offer.State}.");
                http.Response.Headers.XContentTypeOptions = "nosniff";
                // Always a download, whatever the sender says it is: never a page shown under this address
                return Results.File(store.OpenContent(offer.Id), "application/octet-stream", offer.Name, enableRangeProcessing: true);
            });

            share.MapPost("/offers/{id}/accept", (HttpContext http, string id, OfferStore store) =>
                Results.Json(store.Accept(SentTo(http, store, id).Id), ShareJson.Options));

            share.MapPost("/offers/{id}/done", (HttpContext http, string id, OfferStore store) =>
            {
                var offer = SentTo(http, store, id);
                if (offer.State == OfferState.Delivered) return Results.Json(offer, ShareJson.Options);   // said twice after a cut
                if (offer.State != OfferState.Waiting || offer.NeedsYes) throw new ShareException(409, "not-ready", $"This item is {offer.State}.");
                return Results.Json(store.End(offer.Id, OfferState.Delivered), ShareJson.Options);
            });

            share.MapDelete("/offers/{id}", (HttpContext http, string id, OfferStore store) =>
            {
                var offer = Theirs(http, store, id);
                return Results.Json(store.End(offer.Id, offer.From == Caller(http).Name ? OfferState.Cancelled : OfferState.Refused), ShareJson.Options);
            });

            share.MapGet("/events", async (HttpContext http, ShareEvents events, IHostApplicationLifetime life) =>
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, life.ApplicationStopping);
                http.Response.ContentType = "text/event-stream";
                http.Response.Headers.CacheControl = "no-store";
                var channel = events.Listen(Caller(http).Name);
                try
                {
                    await http.Response.WriteAsync("retry: 3000\n\n", stop.Token);
                    await http.Response.Body.FlushAsync(stop.Token);
                    while (!stop.IsCancellationRequested)
                    {
                        using var beat = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                        beat.CancelAfter(TimeSpan.FromSeconds(15));
                        try
                        {
                            var offer = await channel.Reader.ReadAsync(beat.Token);
                            await http.Response.WriteAsync($"event: offer\ndata: {JsonSerializer.Serialize(offer, ShareJson.Options)}\n\n", stop.Token);
                        }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                        {
                            await http.Response.WriteAsync(": still here\n\n", stop.Token);   // both ends notice a cut
                        }
                        await http.Response.Body.FlushAsync(stop.Token);
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    events.Leave(channel);
                }
            });
        }

        /// <summary>Passes a file on while it arrives. What the receiver has already is skipped, as with any range.</summary>
        private static async Task FollowAsync(HttpContext http, OfferStore store, Offer offer)
        {
            var ranges = http.Request.GetTypedHeaders().Range?.Ranges;
            var from = ranges is { Count: 1 } ? ranges.First().From ?? 0 : 0;
            if (from > offer.Size) throw new ShareException(416, "range", "The file is not that long.");
            http.Response.StatusCode = from > 0 ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            if (from > 0) http.Response.Headers.ContentRange = $"bytes {from}-{offer.Size - 1}/{offer.Size}";
            http.Response.ContentType = "application/octet-stream";
            http.Response.ContentLength = offer.Size - from;
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await http.Response.StartAsync(http.RequestAborted);
            try
            {
                await store.FollowAsync(offer.Id, from, http.Response.Body, http.RequestAborted);
            }
            catch (Exception e) when (e is ShareException or IOException)
            {
                http.Abort();   // the headers are out: a connection cut short is how the receiver learns that no more comes
            }
        }

        public static string AcceptOf(ShareOptions options, string device) =>
            options.Devices.FirstOrDefault(d => d.Key.Equals(device, StringComparison.OrdinalIgnoreCase)).Value?.Trim().ToLowerInvariant() switch
            {
                null or "" or "automatic" => "automatic",
                "never" => "never",
                _ => "ask",   // a word nobody knows is not a yes
            };

        /// <summary>Works out who is calling, refuses strangers and other sites, and turns refusals into answers.</summary>
        private static async Task GuardAsync(HttpContext http, RequestDelegate next)
        {
            try
            {
                var directory = http.RequestServices.GetRequiredService<TailnetDirectory>();
                var options = http.RequestServices.GetRequiredService<IOptions<ShareOptions>>().Value;
                var caller = await WhoIsCallingAsync(http, directory)
                    ?? throw new ShareException(403, "stranger", "This address is not a device of the tailnet.");
                if (!await IsOurNameAsync(http.Request.Host.Host, directory, options))
                    throw new ShareException(421, "name", "Not served under this name.");
                if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && http.Request.Headers[OursHeader].Count == 0)
                    throw new ShareException(400, "header", $"The {OursHeader} header is missing.");
                http.Items[CallerKey] = caller;
                await next(http);
            }
            catch (ShareException e) when (!http.Response.HasStarted)
            {
                if (e.Offset is { } offset) http.Response.Headers[OffsetHeader] = offset.ToString();
                http.Response.StatusCode = e.Status;
                await http.Response.WriteAsJsonAsync(new { error = e.Code, message = e.Message, offset = e.Offset });
            }
            catch (Exception) when (http.RequestAborted.IsCancellationRequested) { }   // the caller left; what arrived is kept
        }

        /// <summary>
        /// The connection's own address. X-Forwarded-For counts only from this machine, where the front door runs: from anywhere
        /// else it would let a device pass for another.
        /// </summary>
        private static async Task<TailnetDevice?> WhoIsCallingAsync(HttpContext http, TailnetDirectory directory)
        {
            var address = http.Connection.RemoteIpAddress;
            if (address == null) return null;
            if (!IPAddress.IsLoopback(address)) return await directory.WhoIsAsync(address, http.RequestAborted);
            var forwarded = http.Request.Headers["X-Forwarded-For"];
            if (forwarded.Count == 0) return await directory.SelfAsync(http.RequestAborted);
            var last = forwarded[^1]!.Split(',')[^1].Trim();
            return IPAddress.TryParse(last, out var real) ? await directory.WhoIsAsync(real, http.RequestAborted) : null;
        }

        /// <summary>A site that points its own name at this machine (DNS rebinding) would otherwise be let in by the browser.</summary>
        private static async Task<bool> IsOurNameAsync(string host, TailnetDirectory directory, ShareOptions options)
        {
            if (host == "localhost" || options.Names.Contains(host, StringComparer.OrdinalIgnoreCase)) return true;
            var self = await directory.SelfAsync();
            if (IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return IPAddress.IsLoopback(ip) || self?.Addresses.Contains(ip) == true;
            return self != null && (host.Equals(self.Name, StringComparison.OrdinalIgnoreCase) || host.TrimEnd('.').Equals(self.DnsName, StringComparison.OrdinalIgnoreCase));
        }

        private static TailnetDevice Caller(HttpContext http) => (TailnetDevice)http.Items[CallerKey]!;

        /// <summary>An item somebody else sends or gets does not exist as far as the caller is told.</summary>
        private static Offer Theirs(HttpContext http, OfferStore store, string id)
        {
            var me = Caller(http).Name;
            return store.Find(id) is { } offer && (offer.From == me || offer.To == me) ? offer : throw new ShareException(404, "unknown", "There is no such item.");
        }

        private static Offer SentBy(HttpContext http, OfferStore store, string id) =>
            Theirs(http, store, id) is var offer && offer.From == Caller(http).Name ? offer : throw new ShareException(403, "not-yours", "Only the sender can do that.");

        private static Offer SentTo(HttpContext http, OfferStore store, string id) =>
            Theirs(http, store, id) is var offer && offer.To == Caller(http).Name ? offer : throw new ShareException(403, "not-yours", "Only the receiver can do that.");

        /// <summary>"sha-256=:base64:" (RFC 9530) as hex; null when it is not given.</summary>
        private static string? ReadDigest(string? header)
        {
            if (string.IsNullOrWhiteSpace(header)) return null;
            const string start = "sha-256=:";
            var value = header.Trim();
            var bytes = new byte[32];
            if (value.StartsWith(start, StringComparison.OrdinalIgnoreCase) && value.EndsWith(':')
                && Convert.TryFromBase64String(value[start.Length..^1], bytes, out var n) && n == 32) return Convert.ToHexString(bytes);
            throw new ShareException(400, "digest", "The hash of the file is not readable.");
        }
    }
}
