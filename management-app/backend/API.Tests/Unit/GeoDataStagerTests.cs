using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using API.Services.Xray;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Xray.Common.Geodata;

namespace API.Tests.Unit;

public sealed class GeoDataStagerTests
{
    [Fact]
    public void ReadsBothDatFormats()
    {
        using var site = new MemoryStream(GeoDataFixture.Site());
        using var ip = new MemoryStream(GeoDataFixture.Ip());
        Assert.Equal(new[] { "spike" }, GeoDataStager.ReadTags(site, true));
        Assert.Equal(new[] { "spike" }, GeoDataStager.ReadTags(ip, false));
    }

    [Theory]
    [InlineData("bad:tag")]
    [InlineData("bad@tag")]
    [InlineData("bad/tag")]
    public void RejectsInvalidTag(string code)
    {
        using var site = new MemoryStream(GeoDataFixture.Site(code: code));
        Assert.Throws<InvalidDataException>(() => GeoDataStager.ReadTags(site, true));
    }

    [Fact]
    public void RejectsDuplicateEmptyAndTruncatedEntries()
    {
        var duplicate = GeoSiteList.Parser.ParseFrom(GeoDataFixture.Site());
        duplicate.Entry.Add(duplicate.Entry[0].Clone());
        Assert.Throws<InvalidDataException>(() => GeoDataStager.ReadTags(new MemoryStream(duplicate.ToByteArray()), true));
        var empty = new GeoIPList { Entry = { new GeoIP { Code = "EMPTY" } } };
        Assert.Throws<InvalidDataException>(() => GeoDataStager.ReadTags(new MemoryStream(empty.ToByteArray()), false));
        var truncated = GeoDataFixture.Site()[..^1];
        Assert.ThrowsAny<IOException>(() => GeoDataStager.ReadTags(new MemoryStream(truncated), true));
    }

    [Fact]
    public async Task StagesVerifiedGenerationAndSkipsUnchangedSources()
    {
        var directory = Directory.CreateTempSubdirectory("geodata-test-");
        try
        {
            var catalog = Catalog(directory.FullName);
            using var handler = new SourceHandler();
            using var http = new HttpClient(handler);
            var stager = new GeoDataStager(catalog, http);
            await stager.StageAsync(CancellationToken.None);
            var (manifest, categories) = await catalog.ReadAsync("ready.json", CancellationToken.None);
            Assert.Equal(5, manifest.Files.Length);
            Assert.Equal(6, categories.Count);
            var ipCategory = categories["xtls:geoip-full:in-cn@ctcc"];
            Assert.Equal("in-cn@ctcc", ipCategory.Name);
            Assert.Equal("ext:routing/" + manifest.Files.Single(f => f.Logical == "geoip-full.dat").Physical + ":in-cn@ctcc",
                Assert.Single(ipCategory.Ips));
            var category = categories["chocolate4u:geosite:geolocation-!cn"];
            Assert.Equal("geolocation-!cn", category.Name);
            Assert.Equal("ext:routing/" + manifest.Files.Single(f => f.Logical == "geosite.dat").Physical + ":geolocation-!cn",
                Assert.Single(category.Domains));
            Assert.Equal(5, handler.DataDownloads);
            await stager.StageAsync(CancellationToken.None);
            Assert.Equal(5, handler.DataDownloads);
            File.Move(Path.Combine(directory.FullName, "ready.json"), Path.Combine(directory.FullName, "active.json"));
            await stager.StageAsync(CancellationToken.None);
            Assert.Equal(5, handler.DataDownloads);
            Assert.False(File.Exists(Path.Combine(directory.FullName, "ready.json")));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task BadChecksumDoesNotPublishCandidate()
    {
        var directory = Directory.CreateTempSubdirectory("geodata-test-");
        try
        {
            using var handler = new SourceHandler { BadChecksum = true };
            using var http = new HttpClient(handler);
            var stager = new GeoDataStager(Catalog(directory.FullName), http);
            await Assert.ThrowsAsync<InvalidDataException>(() => stager.StageAsync(CancellationToken.None));
            Assert.Empty(directory.EnumerateFileSystemInfos());
        }
        finally { directory.Delete(true); }
    }

    private static GeoDataCatalog Catalog(string directory) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Xray:GeoDataDir"] = directory }).Build());

    private sealed class SourceHandler : HttpMessageHandler
    {
        public bool BadChecksum { get; init; }
        public int DataDownloads { get; private set; }
        private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            byte[] data;
            if (path.EndsWith("/branches/release"))
                data = JsonSerializer.SerializeToUtf8Bytes(new { commit = new { sha = new string('a', 40) } });
            else if (path.EndsWith("/releases/latest"))
            {
                var ip = GeoDataFixture.Ip(code: "IN-CN@CTCC");
                data = JsonSerializer.SerializeToUtf8Bytes(new { tag_name = "fixture", assets = new[] { new { name = "geoip-full.dat", digest = "sha256:" + Hash(ip), size = ip.Length } } });
            }
            else
            {
                var file = Path.GetFileName(path).Replace(".sha256sum", "");
                data = file is "geosite.dat" or "security.dat" ? GeoDataFixture.Site(code: "GEOLOCATION-!CN") :
                    file == "geoip-full.dat" ? GeoDataFixture.Ip(code: "IN-CN@CTCC") : GeoDataFixture.Ip();
                if (path.EndsWith(".sha256sum"))
                    data = Encoding.ASCII.GetBytes((BadChecksum ? new string('0', 64) : Hash(data)) + "  " + file);
                else DataDownloads++;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }
}
