using System.Net;
using System.Text.Json;
using Wander.Network.Services;

namespace Wander.Network.Share
{
    /// <summary>A device of the tailnet. <paramref name="IsServer"/>: it carries a tag, so it is nobody's own device.</summary>
    public record TailnetDevice(string Name, string DnsName, bool IsServer, bool Online, IReadOnlyList<IPAddress> Addresses, bool IsSelf);

    /// <summary>
    /// Which devices exist and which one is calling, by the names of the tailnet's admin console. The account is of no use
    /// here: one person's phone, laptop and television are all on the same one.
    /// </summary>
    public class TailnetDirectory(TailscaleService tailscale)
    {
        private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(2);

        private readonly SemaphoreSlim _asking = new(1, 1);
        private IReadOnlyList<TailnetDevice> _devices = [];
        private DateTime _askedAt = DateTime.MinValue;

        public async Task<IReadOnlyList<TailnetDevice>> DevicesAsync(CancellationToken ct = default) => await ReadAsync(Fresh, ct);

        public async Task<TailnetDevice?> SelfAsync(CancellationToken ct = default) => (await ReadAsync(Fresh, ct)).FirstOrDefault(d => d.IsSelf);

        public async Task<TailnetDevice?> FindAsync(string name, CancellationToken ct = default) =>
            (await ReadAsync(Fresh, ct)).FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        public async Task<TailnetDevice?> WhoIsAsync(IPAddress address, CancellationToken ct = default)
        {
            var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            return (await ReadAsync(Fresh, ct)).FirstOrDefault(d => d.Addresses.Contains(ip))
                ?? (await ReadAsync(AskAgain, ct)).FirstOrDefault(d => d.Addresses.Contains(ip));   // one that just joined
        }

        private async Task<IReadOnlyList<TailnetDevice>> ReadAsync(TimeSpan maxAge, CancellationToken ct)
        {
            if (DateTime.UtcNow - _askedAt < maxAge) return _devices;
            await _asking.WaitAsync(ct);
            try
            {
                if (DateTime.UtcNow - _askedAt < maxAge) return _devices;
                // No answer (Tailscale restarting): the last list stays, and is asked for again soon
                var devices = Parse(await tailscale.StatusJsonAsync(ct));
                if (devices.Count > 0) _devices = devices;
                _askedAt = devices.Count > 0 ? DateTime.UtcNow : DateTime.UtcNow - Fresh + AskAgain;
                return _devices;
            }
            finally
            {
                _asking.Release();
            }
        }

        public static IReadOnlyList<TailnetDevice> Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return [];
            try
            {
                using var doc = JsonDocument.Parse(json);
                var found = new List<TailnetDevice>();
                if (doc.RootElement.TryGetProperty("Self", out var self)) Add(found, self, true);
                if (doc.RootElement.TryGetProperty("Peer", out var peers) && peers.ValueKind == JsonValueKind.Object)
                    foreach (var peer in peers.EnumerateObject()) Add(found, peer.Value, false);
                return found;
            }
            catch (JsonException)
            {
                return [];
            }
        }

        private static void Add(List<TailnetDevice> found, JsonElement node, bool self)
        {
            // A node of somebody else's tailnet that a machine was shared with
            if (node.TryGetProperty("ShareeNode", out var sharee) && sharee.ValueKind == JsonValueKind.True) return;
            var dns = node.TryGetProperty("DNSName", out var d) ? (d.GetString() ?? "").TrimEnd('.').ToLowerInvariant() : "";
            var name = dns.Split('.')[0];
            if (name.Length == 0) return;
            var addresses = new List<IPAddress>();
            if (node.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array)
                foreach (var ip in ips.EnumerateArray())
                    if (IPAddress.TryParse(ip.GetString(), out var address)) addresses.Add(address);
            var tagged = node.TryGetProperty("Tags", out var tags) && tags.ValueKind == JsonValueKind.Array && tags.GetArrayLength() > 0;
            var online = self || node.TryGetProperty("Online", out var o) && o.ValueKind == JsonValueKind.True;
            found.Add(new TailnetDevice(name, dns, tagged, online, addresses, self));
        }
    }
}
