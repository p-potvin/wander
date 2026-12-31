using System.Security.Cryptography;
using System.Text;
using Wander.Core.Share;
using Xunit;

namespace Wander.Tests
{
    public class ShareStoreTests : IDisposable
    {
        private readonly TempDir _dir = new();
        private DateTime _now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        private long _free = 100L << 30;

        public void Dispose() => _dir.Dispose();

        private OfferStore Store(Action<ShareOptions>? change = null)
        {
            var options = new ShareOptions { Store = _dir.Path };
            change?.Invoke(options);
            return new OfferStore(options, () => _now, _ => _free);
        }

        private static OfferRequest AFile(long size, string name = "a.bin") => new("file", "laptop", name, size, null, null);
        private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
        private static Task<Offer> Add(OfferStore s, string id, long at, byte[] b, string? sha = null) => s.AppendAsync(id, at, new MemoryStream(b), sha, default);

        [Theory]
        [InlineData("photo.jpg", "photo.jpg")]
        [InlineData("../../Windows/evil.exe", "evil.exe")]
        [InlineData(@"C:\Users\x\evil.exe", "evil.exe")]
        [InlineData("a:b?.txt", "a_b_.txt")]
        [InlineData("name.txt:stream", "name.txt_stream")]
        [InlineData("trailing. . ", "trailing")]
        [InlineData("..", "file")]
        [InlineData("", "file")]
        [InlineData(null, "file")]
        [InlineData("CON", "_CON")]
        [InlineData("nul.txt", "_nul.txt")]
        [InlineData("com1.tar.gz", "_com1.tar.gz")]
        [InlineData("console.txt", "console.txt")]
        [InlineData("Desktop.ini", "_Desktop.ini")]
        [InlineData("photo\u202Egpj.exe", "photogpj.exe")]
        [InlineData("line\r\nbreak.txt", "linebreak.txt")]
        [InlineData("été 🎵.mp3", "été 🎵.mp3")]
        [InlineData(".gitignore", ".gitignore")]
        public void NamesAreMadeSafe(string? given, string expected) => Assert.Equal(expected, SafeName.Clean(given));

        [Fact]
        public void LongNamesKeepTheirExtension()
        {
            var clean = SafeName.Clean(new string('x', 500) + ".flac");
            Assert.True(clean.Length <= 180);
            Assert.EndsWith(".flac", clean);
        }

        [Fact]
        public async Task PiecesMustFollowEachOther()
        {
            var store = Store();
            var o = store.Create("pc", AFile(10), "automatic");
            Assert.Equal(OfferState.Uploading, (await Add(store, o.Id, 0, new byte[4])).State);
            var e = await Assert.ThrowsAsync<ShareException>(() => Add(store, o.Id, 0, new byte[4]));
            Assert.Equal((409, "offset", 4L), (e.Status, e.Code, e.Offset!.Value));
            e = await Assert.ThrowsAsync<ShareException>(() => Add(store, o.Id, 7, new byte[3]));
            Assert.Equal(4, e.Offset);
            Assert.Equal(OfferState.Waiting, (await Add(store, o.Id, 4, new byte[6])).State);
        }

        [Fact]
        public async Task ARestartGoesOnAndStillKnowsTheHashOfTheWhole()
        {
            var whole = RandomNumberGenerator.GetBytes(700_000);
            var first = Store();
            var o = first.Create("pc", AFile(whole.Length), "automatic");
            await Add(first, o.Id, 0, whole[..300_001]);

            var second = Store();
            Assert.Equal(300_001, second.Received(o.Id));
            var done = await Add(second, o.Id, 300_001, whole[300_001..], Sha(whole));
            Assert.Equal(OfferState.Waiting, done.State);
            Assert.Equal(Sha(whole), done.Sha256, ignoreCase: true);
            Assert.Equal(OfferState.Waiting, Store().Find(o.Id)!.State);
        }

        [Fact]
        public async Task ContentThatIsNotWhatWasSentNeverWaits()
        {
            var store = Store();
            var o = store.Create("pc", AFile(5), "automatic");
            var e = await Assert.ThrowsAsync<ShareException>(() => Add(store, o.Id, 0, new byte[5], Sha([1, 2, 3])));
            Assert.Equal("hash", e.Code);
            Assert.Equal(OfferState.Failed, store.Find(o.Id)!.State);
            Assert.Empty(Directory.GetFiles(_dir.Path, "*.part"));
        }

        [Fact]
        public async Task MoreThanAnnouncedIsRefused()
        {
            var store = Store();
            var o = store.Create("pc", AFile(3), "automatic");
            Assert.Equal(413, (await Assert.ThrowsAsync<ShareException>(() => Add(store, o.Id, 0, new byte[4]))).Status);
        }

        [Fact]
        public void LimitsAreTenGigabytesAFileAndFiftyInAll()
        {
            var store = Store();
            Assert.Equal(413, Assert.Throws<ShareException>(() => store.Create("pc", AFile((10L << 30) + 1), "automatic")).Status);
            for (var i = 0; i < 5; i++) store.Create("pc", AFile(10L << 30), "automatic");
            Assert.Equal("full", Assert.Throws<ShareException>(() => store.Create("pc", AFile(1), "automatic")).Code);
        }

        [Fact]
        public void WhatIsPromisedCountsAgainstTheFreeSpace()
        {
            _free = 35L << 30;
            var store = Store();
            store.Create("pc", AFile(10L << 30), "automatic");   // 25 left, 20 must stay
            Assert.Equal("disk", Assert.Throws<ShareException>(() => store.Create("pc", AFile(6L << 30), "automatic")).Code);
            store.Create("pc", AFile(4L << 30), "automatic");
        }

        [Theory]
        [InlineData("file:///C:/Windows")]
        [InlineData("javascript:alert(1)")]
        [InlineData("not a link")]
        [InlineData("")]
        public void OnlyWebLinks(string link) =>
            Assert.Equal(400, Assert.Throws<ShareException>(() => Store().Create("pc", new("link", "laptop", null, null, null, link), "automatic")).Status);

        [Fact]
        public void ItemsExpireAndAreForgottenLater()
        {
            var store = Store();
            var o = store.Create("pc", AFile(5), "automatic");
            _now = _now.AddDays(7);
            store.CleanUp();
            Assert.Equal(OfferState.Expired, store.Find(o.Id)!.State);
            Assert.Empty(Directory.GetFiles(_dir.Path, "*.part"));
            _now = _now.AddDays(7);
            store.CleanUp();
            Assert.Null(store.Find(o.Id));
            Assert.Empty(Directory.GetFiles(_dir.Path));
        }

        [Fact]
        public void ATextIsForgottenOnceDelivered()
        {
            var store = Store();
            var o = store.Create("pc", new("text", "laptop", null, null, null, "a secret"), "automatic");
            store.End(o.Id, OfferState.Delivered);
            Assert.Null(store.Find(o.Id)!.Data);
            Assert.DoesNotContain("secret", File.ReadAllText(Directory.GetFiles(_dir.Path, "*.json").Single()));
        }

        [Fact]
        public async Task CancellingStopsAPieceThatIsStillArriving()
        {
            var store = Store();
            var o = store.Create("pc", AFile(1000), "automatic");
            var slow = new System.IO.Pipelines.Pipe();
            var adding = store.AppendAsync(o.Id, 0, slow.Reader.AsStream(), null, default);
            await slow.Writer.WriteAsync(new byte[100]);
            while (store.Received(o.Id) < 100) await Task.Delay(5);
            Assert.Equal(423, (await Assert.ThrowsAsync<ShareException>(() => Add(store, o.Id, 100, new byte[1]))).Status);
            store.End(o.Id, OfferState.Cancelled);
            await slow.Writer.WriteAsync(new byte[100]);
            Assert.Equal("ended", (await Assert.ThrowsAsync<ShareException>(() => adding)).Code);
            Assert.Empty(Directory.GetFiles(_dir.Path, "*.part"));
        }

        [Fact]
        public void AnOfferCutShortByAPowerFailureIsPassedOver()
        {
            var id = new string('a', 32);
            File.WriteAllText(Path.Combine(_dir.Path, id + ".json"), "{\"id\":\"aa");
            File.WriteAllBytes(Path.Combine(_dir.Path, id + ".part"), new byte[9]);
            File.WriteAllText(Path.Combine(_dir.Path, "someone-elses.part"), "kept");
            Assert.Null(Store().Find(id));
            Assert.Equal("someone-elses.part", Path.GetFileName(Directory.GetFiles(_dir.Path, "*.part").Single()));
        }

        [Fact]
        public void NothingIsOverwrittenInTheInbox()
        {
            string Put(string text)
            {
                var part = Path.Combine(_dir.Path, "p.part");
                File.WriteAllText(part, text);
                return Path.GetFileName(SafeName.MoveInto(part, _dir.Path, "a.txt"));
            }
            Assert.Equal(["a.txt", "a (2).txt", "a (3).txt"], [Put("1"), Put("2"), Put("3")]);
            Assert.Equal("1", File.ReadAllText(Path.Combine(_dir.Path, "a.txt"), Encoding.UTF8));
        }
    }
}
