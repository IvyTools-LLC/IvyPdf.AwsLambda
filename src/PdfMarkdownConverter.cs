using System.Diagnostics;
using IvyPdf;

namespace IvyPdf.Layout.Lambda;

/// <summary>Bounded PDF stream to Markdown. Independent of Lambda's HTTP event envelope.</summary>
public sealed class PdfMarkdownConverter
{
    // One set per Lambda execution environment. Parsers/documents are always request-local.
    private static readonly Lazy<LayoutModelSessions> Sessions = new(() =>
    {
        string? declaration = Environment.GetEnvironmentVariable("IVYPDF_LICENSE_STATUS");
        if (!Enum.TryParse<LicenseStatus>(declaration, true, out var status) || !Enum.IsDefined(status))
            throw new InvalidOperationException("Set IVYPDF_LICENSE_STATUS to Community, Commercial or Enterprise.");
        License.SetStatus(status);
        return new LayoutModelSessions();
    });

    public async Task<string> ConvertAsync(Stream pdf, CancellationToken cancellationToken = default)
        => (await ConvertCoreAsync(pdf, false, cancellationToken)).Markdown;

    /// <summary>Returns Markdown and physical-page blocks for the website preview.</summary>
    public Task<DemoDocument> ConvertDemoAsync(Stream pdf, CancellationToken cancellationToken = default)
        => ConvertCoreAsync(pdf, true, cancellationToken);

    private async Task<DemoDocument> ConvertCoreAsync(Stream pdf, bool includeBlocks, CancellationToken cancellationToken)
    {
        byte[] bytes = await RequestLimits.ReadAsync(pdf, RequestLimits.PdfBytes, cancellationToken);
        if (bytes.Length == 0)
            throw new RequestException(400, "The PDF is empty.");
        if (bytes.AsSpan(0, Math.Min(bytes.Length, 1024)).IndexOf("%PDF-"u8) < 0)
            throw new RequestException(400, "The input does not have a PDF header.");

        LayoutModelSessions sessions = Sessions.Value;
        cancellationToken.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        PdfParser parser;
        try
        {
            parser = PdfLayout.Open(bytes);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            // PdfPig exceptions can include document contents; return a fixed public message.
            throw new RequestException(400, "The PDF could not be read. Check that it is valid and not password-protected.");
        }
        using var document = parser.IvyDocument;
        double readMs = watch.Elapsed.TotalMilliseconds;
        if (!parser.AllTokens.Any(token => !string.IsNullOrWhiteSpace(token.Text)))
            throw new RequestException(422, "No extractable text was found. This example does not perform OCR.");

        cancellationToken.ThrowIfCancellationRequested();
        watch.Restart();
        var layout = parser.BuildLayout(new LayoutOptions
        {
            RequireModels = true,
            ModelSessions = sessions,
            ModelDirectory = Path.Combine(AppContext.BaseDirectory, "layout-models")
        });
        double layoutMs = watch.Elapsed.TotalMilliseconds;
        cancellationToken.ThrowIfCancellationRequested();
        watch.Restart();
        string markdown = parser.ToMarkdown();
        var pages = new List<DemoPage>();
        if (includeBlocks)
        {
            var options = new ExportOptions { PageHeaders = false, PageSeparators = false };
            foreach (var page in layout.Pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var blocks = page.GetBlocksInReadingOrder().Select((block, index) =>
                {
                    var bounds = block.Bounds;
                    // Document export prints this physical fragment; Block.ToMarkdown exports the logical whole table.
                    var physical = new Document(new[] { new Page(block.Page, new[] { block }) });
                    return new DemoBlock($"p{page.PageNumber}-b{index}", block.Type.ToString(),
                        bounds.Left, bounds.Top, bounds.Right, bounds.Bottom,
                        physical.ToMarkdown(options), block is TableBlock t && t.ContinuesPreviousPage);
                }).ToArray();
                pages.Add(new DemoPage(page.PageNumber, blocks));
            }
        }
        var timings = new DemoTimings(readMs, layoutMs, watch.Elapsed.TotalMilliseconds);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            stage = "conversion", inputBytes = bytes.Length,
            readMs, layoutMs, exportMs = watch.Elapsed.TotalMilliseconds
        }));
        return new DemoDocument(markdown, pages, timings);
    }
}

public sealed record DemoDocument(string Markdown, IReadOnlyList<DemoPage> Pages, DemoTimings Timings);
public sealed record DemoPage(int Number, IReadOnlyList<DemoBlock> Blocks);
public sealed record DemoBlock(string Id, string Type, float Left, float Top, float Right, float Bottom, string Markdown, bool Continued);
public sealed record DemoTimings(double ReadMs, double LayoutMs, double ExportMs);
