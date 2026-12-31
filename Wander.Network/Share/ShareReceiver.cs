using System.Text;
using Microsoft.Extensions.Options;
using Wander.Core.Services;
using Wander.Core.Share;

namespace Wander.Network.Share
{
    /// <summary>
    /// Picks up what is sent to this machine and puts it in the inbox. It arrives and no more: nothing is opened or run,
    /// nothing is overwritten.
    /// </summary>
    public class ShareReceiver(ShareClient hub, IOptions<ShareOptions> options, ActivityLog activity, ILogger<ShareReceiver> log) : BackgroundService
    {
        private const long KeepFree = 1L << 30;

        private readonly string _inbox = Path.GetFullPath(options.Value.Inbox);

        // Two lanes: a text must not wait behind a film
        private readonly SemaphoreSlim _small = new(0, 1), _big = new(0, 1);
        private readonly SemaphoreSlim _noting = new(1, 1);

        public TimeSpan LookAgain { get; init; } = TimeSpan.FromSeconds(30);

        private string Working => Path.Combine(_inbox, ".wander");
        private string TakenList => Path.Combine(Working, "taken.txt");

        protected override async Task ExecuteAsync(CancellationToken stop)
        {
            var folder = Directory.CreateDirectory(Working);
            if (OperatingSystem.IsWindows()) folder.Attributes |= FileAttributes.Hidden;
            await Task.WhenAll(ListenAsync(stop), PickUpAsync(_small, o => !IsBig(o), stop), PickUpAsync(_big, IsBig, stop));
        }

        private async Task ListenAsync(CancellationToken stop)
        {
            var wasThere = true;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await foreach (var offer in hub.EventsAsync(stop))
                    {
                        if (offer == null) { log.LogInformation("[Share] connected to the hub"); wasThere = true; }
                        if (offer is null or { IsOpen: true }) Wake();
                    }
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    if (wasThere) log.LogWarning("[Share] the hub is out of reach ({Reason}); trying again", e is ShareException ? e.Message : e.GetType().Name);
                    wasThere = false;
                }
                catch (OperationCanceledException) { return; }
                try { await Task.Delay(TimeSpan.FromSeconds(3), stop); }
                catch (OperationCanceledException) { return; }
            }
        }

        private void Wake()
        {
            foreach (var lane in new[] { _small, _big })
            {
                try { lane.Release(); }
                catch (SemaphoreFullException) { }   // already going to look
            }
        }

        private static bool IsBig(Offer offer) => offer is { Kind: OfferKind.File, Size: > 16 * 1024 * 1024 };

        private async Task PickUpAsync(SemaphoreSlim something, Func<Offer, bool> mine, CancellationToken stop)
        {
            try
            {
                while (true)
                {
                    await something.WaitAsync(stop);
                    while (!await RoundAsync(mine, stop)) await something.WaitAsync(LookAgain, stop);   // or sooner, for something new
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        /// <summary>Takes everything that waits for this machine. False when something is left to try again.</summary>
        public Task<bool> RoundAsync(CancellationToken stop) => RoundAsync(_ => true, stop);

        private async Task<bool> RoundAsync(Func<Offer, bool> mine, CancellationToken stop)
        {
            var clean = true;
            try
            {
                var me = await hub.MeAsync(stop);
                foreach (var offer in (await hub.OffersAsync(stop)).Where(o => o.To == me && !o.NeedsYes && mine(o)
                    && (o.State == OfferState.Waiting || o.State == OfferState.Uploading && IsBig(o))))
                {
                    try
                    {
                        await TakeAsync(offer, stop);
                    }
                    catch (ShareException e) when (e.Status is 404 or 410) { }   // withdrawn meanwhile
                    catch (ShareException e) when (e.Code == "not-ready") { }    // its sender stopped halfway: the hub says when it is complete
                    catch (Exception e) when (!stop.IsCancellationRequested)
                    {
                        clean = false;
                        log.LogWarning("[Share] {Id} not taken yet: {Reason}", offer.Id, e.Message);
                    }
                }
            }
            catch (Exception e) when (ShareClient.Passing(e, stop))
            {
                return false;
            }
            return clean;
        }

        private async Task<bool> WasTakenAsync(string id)
        {
            await _noting.WaitAsync(CancellationToken.None);
            try { return File.Exists(TakenList) && File.ReadLines(TakenList).Contains(id); }
            finally { _noting.Release(); }
        }

        private async Task TakeAsync(Offer offer, CancellationToken stop)
        {
            // Taken before, but the hub was not told: a cut between the two must not make a second copy
            if (await WasTakenAsync(offer.Id))
            {
                await hub.DoneAsync(offer.Id, stop);
                return;
            }

            var part = Path.Combine(Working, offer.Id + ".part");
            var name = SafeName.Clean(offer.Name);   // cleaned here too: the hub is another machine
            switch (offer.Kind)
            {
                case OfferKind.File:
                    var have = File.Exists(part) ? new FileInfo(part).Length : 0;
                    if (new DriveInfo(_inbox).AvailableFreeSpace - (offer.Size - have) < KeepFree) throw new IOException("the inbox's drive is too full");
                    await hub.DownloadAsync(offer, part, stop);
                    break;
                case OfferKind.Text:
                    name = $"Text from {offer.From} {offer.CreatedAt.ToLocalTime():yyyy-MM-dd HHmm}.txt";
                    await File.WriteAllTextAsync(part, offer.Data, new UTF8Encoding(false), stop);
                    break;
                case OfferKind.Link:
                    if (!Uri.TryCreate(offer.Data, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new IOException("not a web link");
                    name = SafeName.Clean($"Link from {offer.From} - {uri.Host}") + ".url";
                    await File.WriteAllTextAsync(part, $"[InternetShortcut]\r\nURL={uri.AbsoluteUri}\r\n", new UTF8Encoding(false), stop);
                    break;
                default:
                    return;   // a newer hub's kind: left for a newer receiver
            }

            // "Came from another computer": Windows checks programs with this mark before running them. It moves with the file.
            if (OperatingSystem.IsWindows()) await File.WriteAllTextAsync(part + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", stop);
            var target = SafeName.MoveInto(part, _inbox, name);
            await _noting.WaitAsync(CancellationToken.None);
            try { await File.AppendAllTextAsync(TakenList, offer.Id + "\n", CancellationToken.None); }
            finally { _noting.Release(); }
            activity.Add("share", $"{Path.GetFileName(target)} from {offer.From}");
            await hub.DoneAsync(offer.Id, stop);
            log.LogInformation("[Share] {Id} taken: {Kind}, {Size} bytes, from {From}", offer.Id, offer.Kind, offer.Size, offer.From);
        }
    }
}
