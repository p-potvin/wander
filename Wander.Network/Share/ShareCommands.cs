using System.Diagnostics;
using System.Net.Http;
using Wander.Core.Share;

namespace Wander.Network.Share
{
    /// <summary>What can be typed: send, devices, waiting, accept, refuse. Everything goes to the hub this machine is set up with.</summary>
    public static class ShareCommands
    {
        private const string Help = """
            send <file>... --to <device>      send files
            send --text "..." --to <device>   send a text
            send --link <address> --to <device>
            devices                           who can receive, and who is there now
            waiting                           what is on its way, to and from this machine
            accept <id> | refuse <id>         answer an item that asks, or take one back
            share                             run Share alone, without folder sync
            --hub <address>                   another hub than the one in the settings
            """;

        private static readonly string[] Names = ["send", "devices", "waiting", "accept", "refuse", "help"];

        public static bool Is(string[] args) => args.Length > 0 && Names.Contains(args[0]);

        public static async Task<int> RunAsync(string[] args)
        {
            string? to = null, text = null, link = null, hub = null;
            var rest = new List<string>();
            for (var i = 1; i < args.Length; i++)
            {
                string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs something after it.");
                try
                {
                    switch (args[i])
                    {
                        case "--to": to = Next(); break;
                        case "--text": text = Next(); break;
                        case "--link": link = Next(); break;
                        case "--hub": hub = Next(); break;
                        default: rest.Add(args[i]); break;
                    }
                }
                catch (ArgumentException e) { return Say(e.Message, 2); }
            }

            hub ??= ShareHost.ReadOptions(new ConfigurationBuilder().AddShareSettings([]).Build()).ResolvedHubUrl;
            using var client = new ShareClient(hub);
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            try
            {
                switch (args[0])
                {
                    case "devices":
                        foreach (var d in await client.DevicesAsync(stop.Token))
                            Console.WriteLine($"{d.Name,-28} {(d.Listening ? "receiving now" : d.Online ? "online" : "offline"),-14} {(d.Server ? "server " : "")}{(d.Accepts == "automatic" ? "" : d.Accepts)}");
                        return 0;
                    case "waiting":
                        foreach (var o in (await client.OffersAsync(stop.Token)).Where(o => o.IsOpen))
                            Console.WriteLine($"{o.Id}  {o.From} > {o.To}  {o.Name ?? o.Kind}  {Size(o.Size)}  {(o.NeedsYes ? "asks for a yes" : o.State)}");
                        return 0;
                    case "accept" when rest.Count == 1:
                        await client.AcceptAsync(rest[0], stop.Token);
                        return 0;
                    case "refuse" when rest.Count == 1:
                        await client.EndAsync(rest[0], stop.Token);
                        return 0;
                    case "send" when to != null && (rest.Count > 0 || text != null || link != null):
                        if (text != null) Told(await client.OfferAsync(new OfferRequest(OfferKind.Text, to, null, null, null, text), stop.Token));
                        if (link != null) Told(await client.OfferAsync(new OfferRequest(OfferKind.Link, to, null, null, null, link), stop.Token));
                        foreach (var path in rest) await SendAsync(client, path, to, stop.Token);
                        return 0;
                    default:
                        return Say(Help, args[0] == "help" ? 0 : 2);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return Say("Stopped. The same command goes on from here.", 130); }
            catch (ShareException e) { return Say(e.Message, 1); }
            catch (IOException e) { return Say(e.Message, 1); }
            catch (UnauthorizedAccessException e) { return Say(e.Message, 1); }
            catch (HttpRequestException) { return Say("The hub does not answer.", 1); }
            catch (OperationCanceledException) { return Say("The hub does not answer.", 1); }
        }

        private static async Task SendAsync(ShareClient client, string path, string to, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            var said = Stopwatch.StartNew();
            var first = -1L;
            var offer = await client.SendFileAsync(path, to, (done, all) =>
            {
                if (first < 0) first = done;
                if (Console.IsOutputRedirected || said.ElapsedMilliseconds < 200) return;
                said.Restart();
                Console.Write($"\r{Path.GetFileName(path)}  {done * 100 / Math.Max(1, all)} %  {Speed(done - first, clock)}   ");
            }, ct);
            if (!Console.IsOutputRedirected) Console.Write("\r");
            Told(offer, first > 0 ? $"went on from {Size(first)}, {Speed(offer.Size - first, clock)}" : Speed(offer.Size, clock));
        }

        private static void Told(Offer offer, string? how = null) =>
            Console.WriteLine($"{offer.Name ?? offer.Kind}  {(offer.Kind == OfferKind.File ? Size(offer.Size) + "  " : "")}{how}  > {offer.To}{(offer.NeedsYes ? ", which asks for a yes" : "")}");

        private static int Say(string message, int code)
        {
            (code == 0 ? Console.Out : Console.Error).WriteLine(message);
            return code;
        }

        private static string Speed(long bytes, Stopwatch clock) => $"{bytes / 1e6 / Math.Max(0.001, clock.Elapsed.TotalSeconds):0} MB/s";

        private static string Size(long bytes) => bytes switch
        {
            < 1000 => $"{bytes} B",
            < 1_000_000 => $"{bytes / 1e3:0} kB",
            < 1_000_000_000 => $"{bytes / 1e6:0.#} MB",
            _ => $"{bytes / 1e9:0.##} GB",
        };
    }
}
