using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Wander.Core.Share
{
    /// <summary>
    /// The hub's offers and their content: one folder, one "id.json" for each offer and one "id.part" for a file's content
    /// until it is delivered. It outlives a restart or a power cut: what counts as received is what is on the disk, and the
    /// whole is checked against the sender's hash before anyone gets it.
    /// </summary>
    public class OfferStore
    {
        private static readonly TimeSpan KeepEnded = TimeSpan.FromDays(7);

        private sealed class Entry
        {
            public required Offer Offer;
            public readonly SemaphoreSlim Writing = new(1, 1);
            public IncrementalHash? Hash;
            public long Hashed;

            /// <summary>How much is written and may be read, and when that last grew.</summary>
            public long Ready;
            public DateTime GrewAt;
        }

        private readonly ShareOptions _options;
        private readonly string _folder;
        private readonly Func<DateTime> _now;
        private readonly Func<string, long> _freeBytes;
        private readonly object _lock = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        /// <summary>An offer is new or its state changed.</summary>
        public event Action<Offer>? Changed;

        public OfferStore(ShareOptions options, Func<DateTime>? now = null, Func<string, long>? freeBytes = null)
        {
            if (string.IsNullOrWhiteSpace(options.Store))
                throw new InvalidOperationException("Wander:Share:Store is not set: the hub needs a folder for what is waiting.");
            _options = options;
            _folder = Path.GetFullPath(options.Store);
            _now = now ?? (() => DateTime.UtcNow);
            _freeBytes = freeBytes ?? (folder => new DriveInfo(folder).AvailableFreeSpace);
            Directory.CreateDirectory(_folder);
            Load();
        }

        public Offer Create(string from, OfferRequest request, string accept)
        {
            var kind = request.Kind ?? OfferKind.File;
            var now = _now();
            var offer = new Offer
            {
                Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                Kind = kind,
                From = from,
                To = request.To!,
                NeedsYes = accept == "ask",
                CreatedAt = now,
                ExpiresAt = now.AddDays(_options.KeepDays),
            };

            if (accept == "never") throw new ShareException(403, "refused", $"{offer.To} takes nothing.");

            switch (kind)
            {
                case OfferKind.File:
                    if (request.Size is not >= 0) throw new ShareException(400, "size", "A file needs its size.");
                    if (request.Size > _options.MaxFileBytes)
                        throw new ShareException(413, "too-big", $"A file can be {Gb(_options.MaxFileBytes)} at most. Send a link instead.");
                    offer = offer with { Name = SafeName.Clean(request.Name), Size = request.Size.Value, Type = Short(request.Type) };
                    break;
                case OfferKind.Text:
                    offer = offer with { Data = Data(request), State = OfferState.Waiting };
                    break;
                case OfferKind.Link:
                    // Only web addresses: a file: or javascript: link has no business coming from another device
                    if (!Uri.TryCreate(Data(request).Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                        throw new ShareException(400, "link", "Only http and https links can be sent.");
                    offer = offer with { Data = uri.AbsoluteUri, State = OfferState.Waiting };
                    break;
                default:
                    throw new ShareException(400, "kind", $"\"{Short(kind)}\" cannot be sent yet.");
            }

            lock (_lock)
            {
                if (kind == OfferKind.File)
                {
                    long promised = 0, arrived = 0;
                    foreach (var e in _entries.Values.Where(e => e.Offer.IsOpen && e.Offer.Kind == OfferKind.File))
                    {
                        promised += e.Offer.Size;
                        arrived += Length(e.Offer.Id);
                    }
                    if (promised + offer.Size > _options.MaxWaitingBytes)
                        throw new ShareException(507, "full", $"Too much is waiting already ({Gb(promised)} of {Gb(_options.MaxWaitingBytes)}).");
                    if (_freeBytes(_folder) - (promised - arrived) - offer.Size < _options.MinFreeBytes)
                        throw new ShareException(507, "disk", "The drive that keeps waiting items is too full.");
                    using (File.Create(ContentPath(offer.Id))) { }
                    if (offer.Size == 0) offer = offer with { State = OfferState.Waiting, Sha256 = Hex(SHA256.HashData(ReadOnlySpan<byte>.Empty)) };
                }
                _entries[offer.Id] = new Entry { Offer = offer, GrewAt = now };
                Save(offer);
            }
            Changed?.Invoke(offer);
            return offer;
        }

        public Offer? Find(string id)
        {
            lock (_lock) return _entries.TryGetValue(id, out var e) ? e.Offer : null;
        }

        /// <summary>Everything a device sent or is sent, oldest first.</summary>
        public IReadOnlyList<Offer> Of(string device)
        {
            lock (_lock)
                return _entries.Values.Select(e => e.Offer).Where(o => o.From == device || o.To == device).OrderBy(o => o.CreatedAt).ToList();
        }

        /// <summary>How much of a file has arrived.</summary>
        public long Received(string id) => Length(id);

        /// <summary>
        /// Adds a piece. It must start where the last one ended; the piece that completes the file carries the hash of the whole
        /// (<paramref name="wholeSha256"/>). A piece that breaks off keeps what arrived of it.
        /// </summary>
        public async Task<Offer> AppendAsync(string id, long offset, Stream piece, string? wholeSha256, CancellationToken ct)
        {
            var entry = Open(id);
            if (!await entry.Writing.WaitAsync(0, ct))
                throw new ShareException(423, "busy", "Another piece of this file is still arriving.");
            try
            {
                var offer = Open(id).Offer;   // it may have ended while the piece was on its way
                if (offer.Kind != OfferKind.File || offer.State != OfferState.Uploading)
                    throw new ShareException(409, "complete", "This item takes no more content.") { Offset = Length(id) };
                var goesOn = !IsArriving(id);

                await using (var file = new FileStream(ContentPath(id), FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 0, FileOptions.Asynchronous))
                {
                    if (file.Length != offset)
                        throw new ShareException(409, "offset", "The piece does not start where the last one ended.") { Offset = file.Length };
                    await HashUpToAsync(entry, file, offset, ct);
                    Volatile.Write(ref entry.Ready, offset);
                    entry.GrewAt = _now();
                    if (goesOn) Changed?.Invoke(offer);   // after a pause the receiver has stopped looking
                    await CopyAsync(entry, file, piece, offer.Size, ct);
                    if (file.Length < offer.Size) return offer;
                    file.Flush(flushToDisk: true);
                }

                var hash = Hex(entry.Hash!.GetHashAndReset());
                entry.Hashed = 0;
                if (wholeSha256 != null && !hash.Equals(wholeSha256, StringComparison.OrdinalIgnoreCase))
                {
                    End(id, OfferState.Failed);
                    throw new ShareException(422, "hash", "What arrived is not what was sent.");
                }
                return Set(id, o => o with { State = OfferState.Waiting, Sha256 = hash });
            }
            finally
            {
                if (!entry.Offer.IsOpen) DeleteContent(id);
                entry.Writing.Release();
            }
        }

        public FileStream OpenContent(string id) =>
            new(ContentPath(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.Asynchronous);

        /// <summary>A file that is still arriving, and has grown lately, can be passed on meanwhile.</summary>
        public bool IsArriving(string id)
        {
            lock (_lock)
                return _entries.TryGetValue(id, out var e) && e.Offer.State == OfferState.Uploading && _now() - e.GrewAt < TimeSpan.FromSeconds(10);
        }

        /// <summary>
        /// Copies a file from <paramref name="offset"/> on while it arrives, to its last byte. The receiver checks the whole once the
        /// hub has: until then nothing says that these bytes are what was sent. Throws when the item ends before that.
        /// </summary>
        public async Task FollowAsync(string id, long offset, Stream to, CancellationToken ct)
        {
            var entry = Open(id);
            await using var file = OpenContent(id);
            file.Position = offset;
            var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                while (file.Position < entry.Offer.Size)
                {
                    var ready = entry.Offer.State == OfferState.Waiting ? entry.Offer.Size : Volatile.Read(ref entry.Ready);
                    var some = (int)Math.Min(buffer.Length, ready - file.Position);
                    if (some <= 0)
                    {
                        Open(id);   // cancelled or refused meanwhile: this throws
                        await Task.Delay(20, ct);
                        continue;
                    }
                    var read = await file.ReadAsync(buffer.AsMemory(0, some), ct);
                    if (read == 0) throw new IOException("The content is shorter than it was.");
                    await to.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>The receiver said yes to an offer that asks.</summary>
        public Offer Accept(string id)
        {
            Open(id);
            return Set(id, o => o with { NeedsYes = false });
        }

        /// <summary>Delivered, refused or cancelled: its content goes at once.</summary>
        public Offer End(string id, string state)
        {
            var ended = Set(id, o => o with { State = state, EndedAt = _now(), Data = null });
            DeleteContent(id);   // one still being written goes when its writer notices
            return ended;
        }

        /// <summary>Ends what nobody picked up in time and forgets what ended a week ago.</summary>
        public void CleanUp()
        {
            var now = _now();
            List<Offer> offers;
            lock (_lock) offers = _entries.Values.Select(e => e.Offer).ToList();
            foreach (var offer in offers)
            {
                if (offer.IsOpen && offer.ExpiresAt <= now) End(offer.Id, OfferState.Expired);
                else if (!offer.IsOpen && offer.EndedAt is { } ended && ended + KeepEnded <= now)
                {
                    lock (_lock) _entries.Remove(offer.Id);
                    File.Delete(OfferPath(offer.Id));
                    DeleteContent(offer.Id);
                }
                else if (!offer.IsOpen) DeleteContent(offer.Id);   // it was being read when it ended
            }
        }

        private async Task CopyAsync(Entry entry, FileStream file, Stream piece, long size, CancellationToken ct)
        {
            file.Position = file.Length;
            var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                int read;
                while ((read = await piece.ReadAsync(buffer, ct)) > 0)
                {
                    if (file.Position + read > size) throw new ShareException(413, "size", "More arrived than was announced.");
                    // Not cancelled halfway: a piece of a write would leave the file and its hash apart
                    await file.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None);
                    entry.Hash!.AppendData(buffer, 0, read);
                    entry.Hashed += read;
                    entry.GrewAt = _now();
                    Volatile.Write(ref entry.Ready, file.Position);
                    if (!entry.Offer.IsOpen) throw new ShareException(410, "ended", "This item was cancelled or refused.");
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>After a restart the hash of what is already there is worked out again, from the disk.</summary>
        private static async Task HashUpToAsync(Entry entry, FileStream file, long length, CancellationToken ct)
        {
            if (entry.Hash != null && entry.Hashed == length) return;
            entry.Hash?.Dispose();
            entry.Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            entry.Hashed = 0;
            file.Position = 0;
            var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                int read;
                while ((read = await file.ReadAsync(buffer, ct)) > 0)
                {
                    entry.Hash.AppendData(buffer, 0, read);
                    entry.Hashed += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private Entry Open(string id)
        {
            lock (_lock)
            {
                if (!_entries.TryGetValue(id, out var entry)) throw new ShareException(404, "unknown", "There is no such item.");
                if (!entry.Offer.IsOpen) throw new ShareException(410, "ended", $"This item is {entry.Offer.State}.");
                return entry;
            }
        }

        private Offer Set(string id, Func<Offer, Offer> change)
        {
            Offer offer;
            lock (_lock)
            {
                var entry = Open(id);
                entry.Offer = offer = change(entry.Offer);
                Save(offer);
            }
            Changed?.Invoke(offer);
            return offer;
        }

        private void Load()
        {
            foreach (var path in Directory.EnumerateFiles(_folder, "*.json"))
            {
                try
                {
                    var offer = JsonSerializer.Deserialize<Offer>(File.ReadAllBytes(path), ShareJson.Options);
                    if (offer == null || Path.GetFileNameWithoutExtension(path) != offer.Id) continue;
                    if (offer.IsOpen && offer.Kind == OfferKind.File && !File.Exists(ContentPath(offer.Id)))
                        offer = offer with { State = OfferState.Failed, EndedAt = _now() };
                    _entries[offer.Id] = new Entry { Offer = offer };
                }
                catch (JsonException)
                {
                    // cut short by a power failure: the sender sees it is gone and sends again
                }
            }
            foreach (var path in Directory.EnumerateFiles(_folder, "*.part"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (id.Length == 32 && id.All(char.IsAsciiHexDigitLower) && Find(id) is not { IsOpen: true }) DeleteContent(id);
            }
        }

        private void Save(Offer offer)
        {
            var path = OfferPath(offer.Id);
            using (var file = new FileStream(path + ".new", FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, offer, ShareJson.Options);
                file.Flush(flushToDisk: true);
            }
            File.Move(path + ".new", path, overwrite: true);
        }

        private void DeleteContent(string id)
        {
            try { File.Delete(ContentPath(id)); }
            catch (IOException) { /* still being written or read: CleanUp takes it */ }
            catch (UnauthorizedAccessException) { }
        }

        private long Length(string id)
        {
            var info = new FileInfo(ContentPath(id));
            return info.Exists ? info.Length : 0;
        }

        private string Data(OfferRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Data)) throw new ShareException(400, "empty", "There is nothing in it.");
            if (Encoding.UTF8.GetByteCount(request.Data) > _options.MaxTextBytes)
                throw new ShareException(413, "too-big", "That text is too long. Send it as a file.");
            return request.Data;
        }

        private string OfferPath(string id) => Path.Combine(_folder, id + ".json");
        private string ContentPath(string id) => Path.Combine(_folder, id + ".part");
        private static string? Short(string? s) => s is { Length: > 100 } ? s[..100] : s;
        private static string Hex(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();
        private static string Gb(long bytes) => $"{bytes / (double)(1L << 30):0.#} GB";
    }
}
