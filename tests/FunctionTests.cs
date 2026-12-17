using System.IO.Compression;
using System.Text;
using System.Text.Json;
using IvyPdf.Layout.Lambda;
using Xunit;

namespace IvyPdf.Layout.Lambda.Tests;

public sealed class FunctionTests
{
    private static readonly byte[] Pdf = "%PDF-1.7\nexample"u8.ToArray();

    private static MemoryStream Event(byte[]? pdf = null, string method = "POST", string contentType = "application/pdf",
        string? body = null, bool binary = true, string? encoding = null, string accept = "text/markdown")
        => new(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "2.0", requestContext = new { http = new { method } },
            headers = new Dictionary<string, string> { ["Content-Type"] = contentType, ["Content-Encoding"] = encoding ?? "", ["Accept"] = accept },
            body = body ?? Convert.ToBase64String(pdf ?? Pdf), isBase64Encoded = binary
        }));

    private static async Task<JsonDocument> Invoke(Function function, Stream input)
    {
        using var result = await function.FunctionHandler(input);
        return await JsonDocument.ParseAsync(result);
    }

    private static Function Fake(string markdown = "# Résumé\n\n| A | B |\n| --- | --- |\n| 1 | 2 |\n")
        => new(async (stream, cancellationToken) =>
        {
            Assert.Equal(Pdf, await RequestLimits.ReadAsync(stream, RequestLimits.PdfBytes, cancellationToken));
            return markdown;
        });

    [Fact]
    public async Task JsonPreviewReturnsBlocksAndMarkdownWithoutRunningPlainConversion()
    {
        var function = new Function((_, _) => throw new Exception("Plain conversion must not run"),
            (_, _) => Task.FromResult(new DemoDocument("# Example", new[]
            {
                new DemoPage(1, new[] { new DemoBlock("p1-b0", "Heading", 10, 20, 100, 40, "# Example", false) })
            }, new DemoTimings(1, 2, 3))));
        using var response = await Invoke(function, Event(accept: "application/json"));
        var root = response.RootElement;
        Assert.Equal(200, root.GetProperty("statusCode").GetInt32());
        Assert.Equal("application/json; charset=utf-8", root.GetProperty("headers").GetProperty("content-type").GetString());
        using var bytes = new MemoryStream(Convert.FromBase64String(root.GetProperty("body").GetString()!));
        using var gzip = new GZipStream(bytes, CompressionMode.Decompress);
        using var preview = await JsonDocument.ParseAsync(gzip);
        Assert.Equal("# Example", preview.RootElement.GetProperty("markdown").GetString());
        Assert.Equal(10, preview.RootElement.GetProperty("pages")[0].GetProperty("blocks")[0].GetProperty("left").GetSingle());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ActualPreviewHasPhysicalPageBlocksAndMatchesMarkdownExport()
    {
        Environment.SetEnvironmentVariable("IVYPDF_LICENSE_STATUS", "Community");
        byte[] pdf = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "example.pdf"));
        var converter = new PdfMarkdownConverter();
        var preview = await converter.ConvertDemoAsync(new MemoryStream(pdf));
        Assert.Equal(await converter.ConvertAsync(new MemoryStream(pdf)), preview.Markdown);
        Assert.Equal(4, preview.Pages.Count);
        Assert.All(preview.Pages, page => Assert.NotEmpty(page.Blocks));
        Assert.All(preview.Pages.SelectMany(page => page.Blocks), block =>
        {
            Assert.True(block.Right >= block.Left && block.Bottom >= block.Top);
            Assert.False(string.IsNullOrWhiteSpace(block.Markdown));
        });
    }

    [Fact]
    public async Task BinaryGzipResponseRoundTripsUnicodeMarkdown()
    {
        const string markdown = "# Résumé\n\n| A | B |\n| --- | --- |\n| 1 | 2 |\n";
        using var response = await Invoke(Fake(markdown), Event());
        var root = response.RootElement;
        Assert.Equal(200, root.GetProperty("statusCode").GetInt32());
        Assert.True(root.GetProperty("isBase64Encoded").GetBoolean());
        Assert.Equal("gzip", root.GetProperty("headers").GetProperty("content-encoding").GetString());
        Assert.Equal("no-store", root.GetProperty("headers").GetProperty("cache-control").GetString());
        using var bytes = new MemoryStream(Convert.FromBase64String(root.GetProperty("body").GetString()!));
        using var gzip = new GZipStream(bytes, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        Assert.Equal(markdown, await reader.ReadToEndAsync());
    }

    [Theory]
    [InlineData("GET", "application/pdf", true, null, 405)]
    [InlineData("POST", "multipart/form-data", true, null, 415)]
    [InlineData("POST", "application/pdf", false, null, 400)]
    [InlineData("POST", "application/pdf", true, "gzip", 415)]
    public async Task RejectsInvalidHttpRequestsBeforeConversion(string method, string type, bool binary, string? encoding, int status)
    {
        var function = new Function((_, _) => throw new Exception("Converter must not run"));
        using var response = await Invoke(function, Event(method: method, contentType: type, binary: binary, encoding: encoding));
        Assert.Equal(status, response.RootElement.GetProperty("statusCode").GetInt32());
        Assert.False(response.RootElement.GetProperty("isBase64Encoded").GetBoolean());
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task RejectsMalformedEvent(string input)
    {
        using var response = await Invoke(Fake(), new MemoryStream(Encoding.UTF8.GetBytes(input)));
        Assert.Equal(400, response.RootElement.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task RejectsMalformedBase64()
    {
        using var response = await Invoke(Fake(), Event(body: "!not base64!"));
        Assert.Equal(400, response.RootElement.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task RejectsPdfAboveLimitBeforeConverterRuns()
    {
        using var response = await Invoke(new Function((_, _) => throw new Exception("must not run")),
            Event(new byte[RequestLimits.PdfBytes + 1]));
        Assert.Equal(413, response.RootElement.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task AcceptsPdfExactlyAtLimit()
    {
        var function = new Function(async (input, ct) =>
        {
            Assert.Equal(RequestLimits.PdfBytes, (await RequestLimits.ReadAsync(input, RequestLimits.PdfBytes, ct)).Length);
            return "# Accepted";
        });
        using var response = await Invoke(function, Event(new byte[RequestLimits.PdfBytes]));
        Assert.Equal(200, response.RootElement.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task NonSeekableInputEnforcesLimitWithoutLengthOrPosition()
    {
        using var stream = new NonSeekable(new byte[100]);
        Assert.Equal(100, (await RequestLimits.ReadAsync(stream, 100, default)).Length);
        using var tooBig = new NonSeekable(new byte[101]);
        var error = await Assert.ThrowsAsync<RequestException>(() => RequestLimits.ReadAsync(tooBig, 100, default));
        Assert.Equal(413, error.StatusCode);
    }

    [Fact]
    public async Task BoundsTheOuterEventToo()
    {
        using var response = await Invoke(Fake(), new NonSeekable(new byte[RequestLimits.EventBytes + 1]));
        Assert.Equal(413, response.RootElement.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task DoesNotExposeConverterExceptions()
    {
        using var response = await Invoke(new Function((_, _) => throw new InvalidOperationException("secret PDF contents")), Event());
        Assert.Equal(500, response.RootElement.GetProperty("statusCode").GetInt32());
        Assert.DoesNotContain("secret", response.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task RejectsCompressedOutputAboveBufferedResponseLimit()
    {
        var random = new byte[RequestLimits.CompressedResponseBytes + 200_000];
        new Random(17).NextBytes(random);
        // Base64 is text, but compresses to roughly the original random byte count.
        using var response = await Invoke(Fake(Convert.ToBase64String(random)), Event());
        Assert.Equal(422, response.RootElement.GetProperty("statusCode").GetInt32());
        Assert.False(response.RootElement.GetProperty("isBase64Encoded").GetBoolean());
    }

    [Fact]
    public async Task StandaloneConverterAlsoEnforcesPdfLimit()
    {
        using var input = new NonSeekable(new byte[RequestLimits.PdfBytes + 1]);
        var exception = await Assert.ThrowsAsync<RequestException>(() => new PdfMarkdownConverter().ConvertAsync(input));
        Assert.Equal(413, exception.StatusCode);
    }

    [Fact]
    public async Task ConverterRejectsEmptyAndNonPdfStreamsBeforeLicensing()
    {
        var converter = new PdfMarkdownConverter();
        using var empty = new MemoryStream();
        Assert.Equal(400, (await Assert.ThrowsAsync<RequestException>(() => converter.ConvertAsync(empty))).StatusCode);
        using var invalid = new MemoryStream("hello"u8.ToArray());
        Assert.Equal(400, (await Assert.ThrowsAsync<RequestException>(() => converter.ConvertAsync(invalid))).StatusCode);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ActualModelsProduceGzippedMarkdownThroughTheHandler()
    {
        Environment.SetEnvironmentVariable("IVYPDF_LICENSE_STATUS", "Community");
        byte[] pdf = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "example.pdf"));
        using var response = await Invoke(new Function(), Event(pdf));
        Assert.Equal(200, response.RootElement.GetProperty("statusCode").GetInt32());
        using var bytes = new MemoryStream(Convert.FromBase64String(response.RootElement.GetProperty("body").GetString()!));
        using var gzip = new GZipStream(bytes, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        string actual = await reader.ReadToEndAsync();
        var parser = PdfLayout.Open(pdf);
        using var document = parser.IvyDocument;
        parser.BuildLayout(new LayoutOptions { RequireModels = true });
        Assert.Equal(parser.ToMarkdown(), actual);
        Assert.Contains("|", actual);
    }

    private sealed class NonSeekable(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 127));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer[..Math.Min(buffer.Length, 127)], cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
