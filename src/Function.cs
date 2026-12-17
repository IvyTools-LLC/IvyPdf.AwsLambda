using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace IvyPdf.Layout.Lambda;

/// <summary>Lambda Function URL / API Gateway v2 stream handler. No serializer attribute is needed for Stream I/O.</summary>
public sealed class Function
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Func<Stream, CancellationToken, Task<string>> _convert;
    private readonly Func<Stream, CancellationToken, Task<DemoDocument>>? _convertDemo;

    public Function() : this(new PdfMarkdownConverter()) { }

    private Function(PdfMarkdownConverter converter) : this(converter.ConvertAsync, converter.ConvertDemoAsync) { }

    internal Function(Func<Stream, CancellationToken, Task<string>> convert,
        Func<Stream, CancellationToken, Task<DemoDocument>>? convertDemo = null)
    {
        _convert = convert;
        _convertDemo = convertDemo;
    }

    // The Stream contains the AWS HTTP-event JSON, not the raw HTTP body.
    // AWS buffers the upload before invoking this handler. Conversion receives a bounded PDF stream.
    public async Task<Stream> FunctionHandler(Stream input)
    {
        var watch = Stopwatch.StartNew();
        Response response;
        try
        {
            byte[] json = await RequestLimits.ReadAsync(input, RequestLimits.EventBytes, default);
            var request = JsonSerializer.Deserialize<Request>(json, Json)
                ?? throw new RequestException(400, "The HTTP event is missing.");
            if (request.Version != "2.0")
                throw new RequestException(400, "Expected a Function URL or API Gateway HTTP API v2 event.");
            if (request.RequestContext?.Http?.Method != "POST")
                throw new RequestException(405, "Use POST with an application/pdf body.");
            if (!string.Equals(Header(request, "content-type").Split(';')[0].Trim(), "application/pdf", StringComparison.OrdinalIgnoreCase))
                throw new RequestException(415, "Use Content-Type: application/pdf with raw PDF bytes, not multipart form data.");
            string encoding = Header(request, "content-encoding");
            if (encoding.Length > 0 && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                throw new RequestException(415, "Compressed request bodies are not supported.");
            if (!request.IsBase64Encoded || request.Body == null)
                throw new RequestException(400, "Expected a base64-encoded binary body in the AWS event.");
            if (request.Body.Length > 4 * ((RequestLimits.PdfBytes + 2) / 3))
                throw new RequestException(413, "Maximum PDF size is 4,000,000 bytes (4 MB).");

            byte[] pdf;
            try { pdf = Convert.FromBase64String(request.Body); }
            catch (FormatException) { throw new RequestException(400, "The binary request body is invalid."); }
            if (pdf.Length > RequestLimits.PdfBytes)
                throw new RequestException(413, "Maximum PDF size is 4,000,000 bytes (4 MB).");
            using var stream = new MemoryStream(pdf, writable: false);
            bool demo = Header(request, "accept").Split(',').Any(value =>
                value.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase));
            string resultText = demo
                ? JsonSerializer.Serialize(await (_convertDemo ?? throw new InvalidOperationException("Demo converter is unavailable."))(stream, default), Json)
                : await _convert(stream, default);
            using var compressed = new MemoryStream();
            await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            await using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
                await writer.WriteAsync(resultText);
            if (compressed.Length > RequestLimits.CompressedResponseBytes)
                throw new RequestException(422, "The generated Markdown is too large for a buffered Lambda response.");

            response = new Response(200, new()
            {
                ["content-type"] = demo ? "application/json; charset=utf-8" : "text/markdown; charset=utf-8",
                ["content-encoding"] = "gzip",
                ["cache-control"] = "no-store",
                ["x-content-type-options"] = "nosniff"
            }, Convert.ToBase64String(compressed.ToArray()), true);
        }
        catch (RequestException exception)
        {
            response = Error(exception.StatusCode, exception.Message);
        }
        catch (JsonException)
        {
            response = Error(400, "The HTTP event is invalid JSON.");
        }
        catch (Exception exception)
        {
            // No PDF bytes, Markdown, license, exception message or stack trace in public responses/logs.
            Console.WriteLine(JsonSerializer.Serialize(new { stage = "failure", exceptionType = exception.GetType().Name }));
            response = Error(500, "Conversion failed. Check the server configuration and logs.");
        }
        Console.WriteLine(JsonSerializer.Serialize(new { response.StatusCode, elapsedMs = watch.Elapsed.TotalMilliseconds }, Json));
        var result = new MemoryStream();
        await JsonSerializer.SerializeAsync(result, response, Json);
        result.Position = 0;
        return result;
    }

    private static string Header(Request request, string name)
        => request.Headers?.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";

    private static Response Error(int status, string message)
    {
        var headers = new Dictionary<string, string>
        {
            ["content-type"] = "application/json; charset=utf-8", ["cache-control"] = "no-store",
            ["x-content-type-options"] = "nosniff"
        };
        if (status == 405) headers["allow"] = "POST";
        return new(status, headers, JsonSerializer.Serialize(new { error = message }, Json), false);
    }

    private sealed record Request(string? Version, Dictionary<string, string>? Headers, string? Body,
        bool IsBase64Encoded, RequestContext? RequestContext);
    private sealed record RequestContext(HttpContext? Http);
    private sealed record HttpContext(string? Method);
    private sealed record Response(int StatusCode, Dictionary<string, string> Headers, string Body, bool IsBase64Encoded);
}
