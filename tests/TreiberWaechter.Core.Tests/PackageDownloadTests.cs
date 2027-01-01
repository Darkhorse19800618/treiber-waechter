using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using TreiberWaechter.Core;

namespace TreiberWaechter.Core.Tests;

public sealed class PackageDownloadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tw-laden").FullName;
    private readonly byte[] _package = RandomNumberGenerator.GetBytes(300_000);
    private readonly Server _server;
    private readonly HttpClient _http;
    private string Target => Path.Combine(_dir, "paket.cab");
    private string Hash => Convert.ToHexStringLower(SHA256.HashData(_package));

    public PackageDownloadTests()
    {
        PackageDownload.RetryDelay = TimeSpan.Zero;
        _server = new Server(_package);
        _http = new HttpClient(_server);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Task<string> Fetch(string? hash = null) => PackageDownload.FetchAsync(_http, "https://download.example/paket.cab", Target, hash ?? Hash, CancellationToken.None);

    [Fact]
    public async Task Continues_after_a_broken_connection()
    {
        _server.BreakAfter.Enqueue(100_000);
        Assert.Equal(_package, File.ReadAllBytes(await Fetch()));
        Assert.Equal([0L, 100_000L], _server.Starts);
    }

    [Fact]
    public async Task Keeps_the_part_for_the_next_check_when_the_connection_stays_broken()
    {
        for (var i = 0; i < 4; i++) _server.BreakAfter.Enqueue(50_000);
        await Assert.ThrowsAnyAsync<IOException>(() => Fetch());
        Assert.Equal(_package, File.ReadAllBytes(await Fetch()));
        Assert.Equal(200_000, _server.Starts[^1]);
    }

    [Fact]
    public async Task Complete_part_needs_no_second_download()
    {
        File.WriteAllBytes($"{Target}.{Hash[..8]}.teil", _package);
        Assert.Equal(_package, File.ReadAllBytes(await Fetch()));
    }

    [Fact]
    public async Task Changed_package_is_rejected_and_deleted()
    {
        await Assert.ThrowsAsync<PackageRejectedException>(() => Fetch(new string('a', 64)));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Redirect_is_refused_without_retry()
    {
        _server.Redirect = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Fetch());
        Assert.Single(_server.Starts);
    }

    private sealed class Server(byte[] data) : HttpMessageHandler
    {
        public Queue<int> BreakAfter { get; } = [];
        public List<long> Starts { get; } = [];
        public bool Redirect { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var from = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            Starts.Add(from);
            if (Redirect) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect));
            if (from >= data.Length)
            {
                var full = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                full.Content.Headers.ContentRange = new ContentRangeHeaderValue(data.Length);
                return Task.FromResult(full);
            }
            var content = new StreamContent(new Breaking(data[from..], BreakAfter.TryDequeue(out var n) ? n : int.MaxValue));
            if (from > 0) content.Headers.ContentRange = new ContentRangeHeaderValue(from, data.Length - 1, data.Length);
            return Task.FromResult(new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class Breaking(byte[] data, int limit) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position >= limit) throw new IOException("Verbindung abgerissen");
            return base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, limit - Position)], ct);
        }
    }
}

public sealed class PrinterAndSignatureTests
{
    [Theory]
    [InlineData("IP_192.168.1.5", "Standard TCP/IP Port", "HP Universal Printing PCL 6", true)]
    [InlineData("WSD-1234", null, "Microsoft IPP Class Driver", true)]
    [InlineData("CNBJNP_0011", null, "Canon TS5300 series", true)]
    [InlineData("USB001", "USB Monitor", "Brother HL-L2350DW", false)]
    [InlineData("PORTPROMPT:", "Local Port", "Microsoft Print To PDF", false)]
    [InlineData("nul:", null, "Send to Microsoft OneNote 16 Driver", false)]
    [InlineData("SHRFAX:", "Microsoft Shared Fax Monitor", "Microsoft Shared Fax Driver", false)]
    [InlineData("TS003", null, "Remote Desktop Easy Print", false)]
    [InlineData(null, null, "HP", false)]
    [InlineData("Kopierraum", "Standard TCP/IP Port", "Kyocera TASKalfa", true)]
    [InlineData("BRW1C98C12A3B4C", null, "Brother HL-L2350DW", true)]
    [InlineData("192.168.178.30", null, "Kyocera", true)]
    // Am 01.01.2027 auf einem echten PC als Netzwerkdrucker angezeigt: Programme, die PDF oder Bilder schreiben.
    [InlineData("PDF-XChange5", "PDF-XChange5", "PDF-XChange Standard", false)]
    [InlineData("PaperPort", "PaperPort Port Monitor", "PaperPort Image Printer", false)]
    public void Network_printers_are_told_from_local_and_virtual_ones(string? port, string? monitor, string driver, bool expected) =>
        Assert.Equal(expected, NetworkPrinters.IsNetworkPrinter(port, monitor, driver));

    [Theory]
    [InlineData("0.0.0.0", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("10.0.1.0", "10.0.1.0")]
    public void A_printer_driver_without_version_shows_none(string? version, string? expected) =>
        Assert.Equal(expected, NetworkPrinters.CleanVersion(version));

    [Theory]
    [InlineData(0x800B0100u, true)]
    [InlineData(0x800B0109u, true)]
    [InlineData(0xE000022Fu, true)]
    [InlineData(0xE0000247u, true)]
    // Am 01.01.2027 auf Windows 11 gemessen: fremder Herausgeber, INF oder Treiberdatei nachträglich verändert.
    [InlineData(0xE0000242u, true)]
    [InlineData(0xE000024Bu, true)]
    [InlineData(259u, false)]
    [InlineData(2u, false)]
    public void Signature_errors_are_recognised(uint code, bool expected) => Assert.Equal(expected, DriverSignatureErrors.IsSignatureError(unchecked((int)code)));
}
