namespace IvyPdf.Layout.Lambda;

internal static class RequestLimits
{
    // Decimal MB. Leave room for base64 (4/3), HTTP headers and JSON in Lambda's invocation.
    internal const int PdfBytes = 4_000_000;
    internal const int EventBytes = 6_000_000;
    internal const int CompressedResponseBytes = 4_000_000;

    internal static async Task<byte[]> ReadAsync(Stream input, int maximum, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            // Read at most one byte beyond the limit, even for non-seekable streams.
            int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum - (int)output.Length + 1)), cancellationToken);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximum)
                throw new RequestException(413, "The upload exceeds the permitted size.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }
}

internal sealed class RequestException(int statusCode, string message) : Exception(message)
{
    internal int StatusCode { get; } = statusCode;
}
