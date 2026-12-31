using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wander.Core.Services;
using Wander.Core.Share;
using Wander.Network.Services;
using Wander.Network.Share;
using Xunit;

namespace Wander.Tests
{
    /// <summary>
    /// A real hub on loopback, with a made-up tailnet. Devices are told apart as behind the front door: a request from this
    /// machine names the address it passes on.
    /// </summary>
    public class ShareHubTests : IAsyncLifetime
    {
        private const string Tailnet = """
            { "Self": { "DNSName": "main-pc.example.ts.net.", "TailscaleIPs": ["100.64.0.1"] },
              "Peer": {
                "a": { "DNSName": "laptop.example.ts.net.", "TailscaleIPs": ["100.64.0.2"], "Online": true },
                "b": { "DNSName": "phone.example.ts.net.", "TailscaleIPs": ["100.64.0.3", "fd7a::3"], "Online": false },
                "c": { "DNSName": "web-server.example.ts.net.", "TailscaleIPs": ["100.64.0.4"], "Tags": ["tag:server"], "Online": true },
                "d": { "DNSName": "backup.example.ts.net.", "TailscaleIPs": ["100.64.0.5"], "Tags": ["tag:server"], "Online": true },
                "e": { "DNSName": "guest.other.ts.net.", "TailscaleIPs": ["100.64.0.6"], "ShareeNode": true, "Online": true } } }
            """;

        private const string Pc = "100.64.0.1", Laptop = "100.64.0.2", Phone = "100.64.0.3", Server = "100.64.0.4", Backup = "100.64.0.5", Guest = "100.64.0.6";

        private sealed class FakeTailscale : TailscaleService
        {
            public override Task<string?> StatusJsonAsync(CancellationToken ct = default) => Task.FromResult<string?>(Tailnet);
        }

        /// <summary>Calls as a device, and breaks off what it is told to.</summary>
        private sealed class As(string? address) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
        {
            public Func<HttpRequestMessage, long?>? CutAfter;
            public Func<HttpRequestMessage, Task>? Before;
            public int Cuts;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (Before != null) await Before(request);
                if (address != null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", address);
                if (request.Content != null && CutAfter?.Invoke(request) is { } bytes)
                {
                    Cuts++;
                    request.Content = new Cut(request.Content, bytes);
                }
                return await base.SendAsync(request, ct);
            }

            private sealed class Cut(HttpContent whole, long after) : HttpContent
            {
                protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                {
                    var bytes = await whole.ReadAsByteArrayAsync();
                    await stream.WriteAsync(bytes.AsMemory(0, (int)Math.Min(after, bytes.Length)));
                    await stream.FlushAsync();
                    await Task.Delay(100);
                    throw new IOException("the cable was pulled");
                }
                protected override bool TryComputeLength(out long length) { length = whole.Headers.ContentLength ?? 0; return true; }
            }
        }

        private readonly TempDir _store = new(), _inbox = new(), _files = new();
        private readonly ShareOptions _options = new();
        private WebApplication _hub = null!;
        private string _url = null!;

        public async Task InitializeAsync()
        {
            _options.Hub = true;
            _options.Store = _store.Path;
            _options.MinFreeBytes = 0;
            _options.ServersMaySend = ["backup"];
            _options.Devices["phone"] = "ask";
            await StartAsync();
        }

        private async Task StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            _hub = ShareHost.BuildHub(builder, _options, services => services.Replace(ServiceDescriptor.Singleton<TailscaleService, FakeTailscale>()));
            await _hub.StartAsync();
            _url = _hub.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        }

        public async Task DisposeAsync()
        {
            await _hub.DisposeAsync();
            _store.Dispose(); _inbox.Dispose(); _files.Dispose();
        }

        private ShareClient Client(string? address, As? handler = null) => new(_url, handler ?? new As(address)) { Stalled = TimeSpan.FromSeconds(5) };

        private ShareReceiver Receiver(string address) => new(Client(address), Options.Create(new ShareOptions { Inbox = _inbox.Path }),
            new ActivityLog(), NullLogger<ShareReceiver>.Instance) { LookAgain = TimeSpan.FromMilliseconds(200) };

        private string AFile(int size, out byte[] content, string name = "film.mkv")
        {
            content = RandomNumberGenerator.GetBytes(size);
            var path = Path.Combine(_files.Path, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        private string[] Inbox() => Directory.GetFiles(_inbox.Path).Select(f => Path.GetFileName(f)!).Order().ToArray();

        private static async Task Until(Func<bool> true_, string what)
        {
            for (var i = 0; i < 400; i++) { if (true_()) return; await Task.Delay(25); }
            Assert.Fail("Never happened: " + what);
        }

        [Fact]
        public async Task AFileWaitsForADeviceThatIsAwayAndThenArrives()
        {
            using var pc = Client(null);
            var sent = await pc.SendFileAsync(AFile(40_000_000, out var content), "Laptop");
            Assert.Equal(("main-pc", "laptop", OfferState.Waiting), (sent.From, sent.To, sent.State));

            var receiver = Receiver(Laptop);   // switched on only now
            await receiver.StartAsync(default);
            await Until(() => Inbox().Length == 1, "the file in the inbox");
            await Until(() => Directory.GetFiles(_store.Path, "*.part").Length == 0, "the hub letting go of its copy");
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(_inbox.Path, "film.mkv")));

            await pc.SendFileAsync(AFile(1000, out _), "laptop");   // while it listens
            await Until(() => Inbox().Length == 2, "the second one, told by the hub");
            Assert.Equal(["film (2).mkv", "film.mkv"], Inbox());
            await receiver.StopAsync(default);
            if (OperatingSystem.IsWindows())
                Assert.Contains("ZoneId=3", File.ReadAllText(Path.Combine(_inbox.Path, "film.mkv:Zone.Identifier")));
        }

        [Fact]
        public async Task AnUploadThatBreaksOffGoesOnFromThere()
        {
            var cable = new As(null);
            var pieces = 0;
            cable.CutAfter = r => r.Method == HttpMethod.Patch && ++pieces is 2 or 3 ? 5_000_000 : null;
            using var pc = Client(null, cable);
            var starts = new List<long>();
            var last = -1L;
            var sent = await pc.SendFileAsync(AFile(40_000_000, out var content), "laptop", (at, _) => { if (at < last || last < 0) starts.Add(at); last = at; });
            Assert.Equal(2, cable.Cuts);
            Assert.Equal(OfferState.Waiting, sent.State);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(content)), sent.Sha256, ignoreCase: true);
            Assert.All(starts.Skip(1), at => Assert.True(at >= 16 * 1024 * 1024, $"started again from {at}"));
        }

        [Fact]
        public async Task ASenderThatWasStoppedGoesOnTheNextTime()
        {
            var path = AFile(40_000_000, out var content);
            using (var stop = new CancellationTokenSource())
            using (var pc = Client(null))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pc.SendFileAsync(path, "laptop", (at, _) => { if (at > 20_000_000) stop.Cancel(); }, stop.Token));
            var from = -1L;
            using var again = Client(null);
            var sent = await again.SendFileAsync(path, "laptop", (at, _) => { if (from < 0) from = at; });
            Assert.True(from >= 16 * 1024 * 1024, $"went on from {from}");
            Assert.Equal(Convert.ToHexString(SHA256.HashData(content)), sent.Sha256, ignoreCase: true);
            Assert.Single(await again.OffersAsync());
        }

        [Fact]
        public async Task AHalfOfAFileThatChangedSinceIsNotUsed()
        {
            var path = AFile(40_000_000, out _);
            using (var stop = new CancellationTokenSource())
            using (var pc = Client(null))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pc.SendFileAsync(path, "laptop", (at, _) => { if (at > 20_000_000) stop.Cancel(); }, stop.Token));
            AFile(40_000_000, out var changed);
            using var again = Client(null);
            var sent = await again.SendFileAsync(path, "laptop");
            Assert.Equal(OfferState.Waiting, sent.State);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(changed)), sent.Sha256, ignoreCase: true);
        }

        [Fact]
        public async Task ADownloadGoesOnAndADamagedHalfIsFetchedAgain()
        {
            using var pc = Client(null);
            using var laptop = Client(Laptop);
            var sent = await pc.SendFileAsync(AFile(3_000_000, out var content), "laptop");
            var part = Path.Combine(_files.Path, "x.part");
            File.WriteAllBytes(part, content[..1_234_567]);
            await laptop.DownloadAsync(sent, part, default);
            Assert.Equal(content, File.ReadAllBytes(part));

            File.WriteAllBytes(part, new byte[1_234_567]);
            await Assert.ThrowsAsync<IOException>(() => laptop.DownloadAsync(sent, part, default));
            Assert.False(File.Exists(part));
            await laptop.DownloadAsync(sent, part, default);
            Assert.Equal(content, File.ReadAllBytes(part));
        }

        /// <summary>Lets a file up to a point, and the rest only once told.</summary>
        private As HeldAt(long bytes, Task go)
        {
            var seen = 0L;
            return new As(null) { Before = async r => { if (r.Method == HttpMethod.Patch) { if (seen >= bytes) await go; seen += r.Content!.Headers.ContentLength!.Value; } } };
        }

        [Fact]
        public async Task AFileIsPassedOnWhileItArrivesAndATextDoesNotWaitBehindIt()
        {
            var go = new TaskCompletionSource();
            using var pc = Client(null, HeldAt(20_000_000, go.Task));
            using var other = Client(null);
            var receiver = Receiver(Laptop);
            await receiver.StartAsync(default);
            var sending = pc.SendFileAsync(AFile(60_000_000, out var content), "laptop");
            long Half() => Directory.GetFiles(Path.Combine(_inbox.Path, ".wander"), "*.part").Sum(f => new FileInfo(f).Length);
            await Until(() => Half() >= 20_000_000, "the first half at the receiver");
            Assert.False(sending.IsCompleted);
            Assert.Empty(Inbox());
            await other.OfferAsync(new("text", "laptop", null, null, null, "meanwhile"));
            await Until(() => Inbox().Length == 1, "the text, before the film");
            go.SetResult();
            await sending;
            await Until(() => Inbox().Contains("film.mkv"), "the whole film");
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(_inbox.Path, "film.mkv")));
            await receiver.StopAsync(default);
        }

        [Fact]
        public async Task AFileCancelledWhileItIsPassedOnNeverReachesTheInbox()
        {
            var go = new TaskCompletionSource();
            using var pc = Client(null, HeldAt(20_000_000, go.Task));
            using var other = Client(null);
            using var laptop = Client(Laptop);
            var sending = pc.SendFileAsync(AFile(60_000_000, out _), "laptop");
            await Until(() => Directory.GetFiles(_store.Path, "*.part").Sum(f => new FileInfo(f).Length) >= 20_000_000, "half of it at the hub");
            var offer = (await laptop.OffersAsync()).Single();
            var fetching = laptop.DownloadAsync(offer, Path.Combine(_files.Path, "x.part"), default);
            await Task.Delay(200);
            await other.EndAsync(offer.Id);
            await Assert.ThrowsAnyAsync<Exception>(() => fetching);
            go.SetResult();
            Assert.Equal("ended", (await Assert.ThrowsAsync<ShareException>(() => sending)).Code);
            await Until(() => Directory.GetFiles(_store.Path, "*.part").Length == 0, "the hub letting go of it");
        }

        [Fact]
        public async Task WhatWaitsOutlivesARestartOfTheHub()
        {
            using (var pc = Client(null)) await pc.SendFileAsync(AFile(1_000_000, out _), "laptop");
            await _hub.DisposeAsync();
            await StartAsync();
            Assert.True(await Receiver2(Laptop).RoundAsync(default));
            Assert.Equal(["film.mkv"], Inbox());
        }

        private ShareReceiver Receiver2(string address)
        {
            Directory.CreateDirectory(Path.Combine(_inbox.Path, ".wander"));   // what starting it does
            return Receiver(address);
        }

        [Fact]
        public async Task TakenButNotSaidIsNotTakenTwice()
        {
            using var pc = Client(null);
            var sent = await pc.OfferAsync(new("text", "laptop", null, null, null, "hello"));
            var receiver = Receiver2(Laptop);
            File.WriteAllText(Path.Combine(_inbox.Path, ".wander", "taken.txt"), sent.Id + "\n");
            Assert.True(await receiver.RoundAsync(default));
            Assert.Empty(Inbox());
            Assert.Equal(OfferState.Delivered, (await pc.OffersAsync()).Single().State);
        }

        [Fact]
        public async Task TextsAndLinksArriveAsFilesThatOpenNothingByThemselves()
        {
            using var pc = Client(null);
            await pc.OfferAsync(new("text", "laptop", null, null, null, "héllo"));
            await pc.OfferAsync(new("link", "laptop", null, null, null, "https://example.com/a?b=c"));
            Assert.True(await Receiver2(Laptop).RoundAsync(default));
            Assert.Equal(2, Inbox().Length);
            Assert.Equal("héllo", File.ReadAllText(Directory.GetFiles(_inbox.Path, "Text from main-pc*.txt").Single()));
            Assert.Contains("URL=https://example.com/a?b=c", File.ReadAllText(Path.Combine(_inbox.Path, "Link from main-pc - example.com.url")));
        }

        [Fact]
        public async Task AnEmptyFileArrivesToo()
        {
            using var pc = Client(null);
            Assert.Equal(OfferState.Waiting, (await pc.SendFileAsync(AFile(0, out _, "empty.txt"), "laptop")).State);
            Assert.True(await Receiver2(Laptop).RoundAsync(default));
            Assert.Equal(["empty.txt"], Inbox());
        }

        [Fact]
        public async Task ServersReceiveButDoNotSendUnlessNamed()
        {
            var text = new OfferRequest("text", "laptop", null, null, null, "hi");
            using var server = Client(Server);
            using var backup = Client(Backup);
            using var pc = Client(null);
            Assert.Equal("server", (await Assert.ThrowsAsync<ShareException>(() => server.OfferAsync(text))).Code);
            Assert.Equal("backup", (await backup.OfferAsync(text)).From);
            await pc.OfferAsync(text with { To = "web-server" });
            Assert.Equal("main-pc", (await server.OffersAsync()).Single().From);
        }

        [Theory]
        [InlineData(Guest)]
        [InlineData("100.64.0.99")]
        [InlineData("8.8.8.8")]
        [InlineData("nonsense")]
        public async Task StrangersAreRefused(string address)
        {
            using var stranger = Client(address);
            Assert.Equal((403, "stranger"), await Refusal(() => stranger.DevicesAsync()));
        }

        [Fact]
        public async Task OnlyTheTwoOfThemSeeAnItemAndEachDoesItsPart()
        {
            using var pc = Client(null);
            using var laptop = Client(Laptop);
            using var phone = Client(Phone);
            var sent = await pc.SendFileAsync(AFile(10, out _), "laptop");
            var part = Path.Combine(_files.Path, "x.part");
            Assert.Empty(await phone.OffersAsync());
            Assert.Equal((404, "unknown"), await Refusal(() => phone.EndAsync(sent.Id)));
            Assert.Equal((404, "unknown"), await Refusal(() => phone.DownloadAsync(sent, part, default)));
            Assert.Equal((403, "not-yours"), await Refusal(() => pc.DoneAsync(sent.Id)));
            Assert.Equal((403, "not-yours"), await Refusal(() => pc.DownloadAsync(sent, part, default)));
            Assert.Equal(OfferState.Refused, (await laptop.EndAsync(sent.Id)).State);
            Assert.Empty(Directory.GetFiles(_store.Path, "*.part"));
        }

        [Fact]
        public async Task ADeviceSetToAskGetsNothingBeforeItSaysYes()
        {
            using var pc = Client(null);
            using var phone = Client(Phone);
            var sent = await pc.SendFileAsync(AFile(10, out _), "phone");
            Assert.True(sent.NeedsYes);
            Assert.True(await Receiver2(Phone).RoundAsync(default));
            Assert.Empty(Inbox());
            Assert.Equal((409, "needs-yes"), await Refusal(() => phone.DownloadAsync(sent, Path.Combine(_files.Path, "x.part"), default)));
            Assert.Equal((403, "not-yours"), await Refusal(() => pc.AcceptAsync(sent.Id)));
            await phone.AcceptAsync(sent.Id);
            Assert.True(await Receiver2(Phone).RoundAsync(default));
            Assert.Single(Inbox());
        }

        [Fact]
        public async Task AnotherWebSiteCannotUseABrowserOfTheTailnet()
        {
            using var http = new HttpClient();
            var body = new OfferRequest("text", "laptop", null, null, null, "hi");
            // A plain request, as a page of another site can send it: no header of ours
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(_url + "/share/v1/offers", body)).StatusCode);
            // It cannot get leave to add the header
            var ask = new HttpRequestMessage(HttpMethod.Options, _url + "/share/v1/offers");
            ask.Headers.Add("Origin", "https://evil.example");
            ask.Headers.Add("Access-Control-Request-Method", "POST");
            ask.Headers.Add("Access-Control-Request-Headers", "x-wander");
            Assert.DoesNotContain((await http.SendAsync(ask)).Headers, h => h.Key.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));
            // Its own name pointed at this machine
            var rebound = new HttpRequestMessage(HttpMethod.Get, _url + "/share/v1/offers");
            rebound.Headers.Host = "evil.example";
            Assert.Equal(421, (int)(await http.SendAsync(rebound)).StatusCode);
        }

        [Fact]
        public async Task UnknownDevicesAndKindsAreSaidSo()
        {
            using var pc = Client(null);
            Assert.Equal((404, "device"), await Refusal(() => pc.OfferAsync(new("text", "nobody", null, null, null, "x"))));
            Assert.Equal((400, "kind"), await Refusal(() => pc.OfferAsync(new("app", "laptop", null, null, null, "x"))));
            Assert.Equal((400, "size"), await Refusal(() => pc.OfferAsync(new("file", "laptop", "a", null, null, null))));
            var devices = await pc.DevicesAsync();
            Assert.Equal(["backup", "laptop", "main-pc", "phone", "web-server"], devices.Select(d => d.Name));
            Assert.Equal("ask", devices.Single(d => d.Name == "phone").Accepts);
        }

        private static async Task<(int, string)> Refusal(Func<Task> call)
        {
            var e = await Assert.ThrowsAsync<ShareException>(call);
            return (e.Status, e.Code);
        }
    }
}
