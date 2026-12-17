# PDF to Markdown with AWS Lambda

A small C# example for a website conversion endpoint. Send a PDF as the raw POST
body; IvyPdf.Layout runs its native engine and models, and returns **gzip-compressed
UTF-8 Markdown**. Browsers automatically decompress the HTTP response, so the
caller uses `await response.text()` rather than a gzip library.

This project is independent of the WebAssembly prototype. It does not alter the
website, existing libraries or editor. Nothing is deployed by building/testing it.

## Architecture

```text
Browser POST application/pdf
    -> authenticated proxy / CloudFront (for the public website)
    -> Lambda Function URL (IAM-protected)
    -> Function.FunctionHandler(Stream AWS-event JSON)
    -> PdfMarkdownConverter.ConvertAsync(Stream PDF)
    -> native IvyPdf parser + Layout + Markdown
    -> gzip -> base64 AWS response envelope
    -> Function URL decodes envelope -> HTTP gzip response
    -> browser transparently decompresses -> Markdown renderer
```

The handler uses `Stream` input/output and System.Text.Json directly, so it needs
no Lambda event/serializer NuGet packages. Its stream contains AWS's **HTTP API
v2 JSON event**, not raw PDF bytes. The reusable converter accepts the decoded PDF
stream. Function URLs buffer the HTTP upload before invocation; this is not an
incremental upload or parsing implementation. IvyPdf currently opens an in-memory
byte array, so the bounded stream is collected before parsing.

Models/sessions are reused within a warm Lambda execution environment; parsers,
documents and results belong to each request. All models are required when the
normal pipeline uses them: missing/broken models fail rather than silently using
engine-only output. Normal short-document heading-model policy still applies.
Rendering and OCR are disabled. Image-only PDFs are rejected; mixed scanned/text
documents can have pages with no Markdown.

## Why the PDF limit is 4 MB

The application accepts at most **4,000,000 bytes** (decimal MB), inclusive.
The limit is checked against actual bytes, not a trusted `Content-Length`.
Non-seekable streams work too. Empty input is rejected.

[Lambda synchronous invocation payloads are limited to 6 MB](https://docs.aws.amazon.com/lambda/latest/dg/gettingstarted-limits.html).
[Function URLs base64-encode binary bodies inside a JSON event](https://docs.aws.amazon.com/lambda/latest/dg/urls-invocation.html).
Base64 adds approximately one third to the size, before HTTP-event headers and
JSON. A 6 MB PDF therefore cannot fit. The conservative 4 MB application cap
leaves room for the envelope. AWS can reject an oversized invocation before the
handler runs; extremely large headers also consume that envelope budget.

The compressed response is separately capped at 4,000,000 bytes before base64,
keeping its buffered response envelope below the invocation limit. A small PDF
can expand into large amounts of text or expensive work; the upload cap is not
a guarantee about memory or execution time. The template starts at 2 GB memory,
a 120-second timeout and two concurrent executions. Tune after measuring.

**The 4 MB application cap can be raised/removed later by switching uploads to
S3**: let the browser upload using a short-lived presigned URL, pass an object
key to Lambda, and call the converter with an S3 object stream. Change the
converter's explicit byte limit as part of that upgrade; switching transport
alone does not change this constant. Keep a deliberate larger limit, validate
object ownership/size, and delete temporary uploads. Large outputs may also need
S3 download URLs or response streaming. None of that is implemented here.

## Prerequisites

- .NET 10 SDK. The example targets AWS's managed `dotnet10` runtime on Amazon
  Linux 2023, x86-64; IvyPdf.Layout itself remains .NET 8.
- An explicit `IVYPDF_LICENSE_STATUS` declaration: Community, Commercial or Enterprise.
  All categories provide identical functionality. The declaration does not grant a license; the applicable license is still required.
  No key is supplied. The converter declares the category once per execution environment; after changing this configuration,
  replace/restart warm environments.
- For deployment: AWS CLI credentials, AWS SAM CLI and permission to create the
  stack. Building does not require credentials or contact your AWS account.

The default project reference builds the current library from this checkout.
When using an available packaged release instead, set
`-p:UseRepositoryProjects=false`; the example then references `IvyPdf.Layout`
1.0.1 from your configured NuGet feed. This does not claim that this version has
been published. This example's `nuget.config` uses nuget.org instead of inheriting
the distribution-only local feed in its parent folder. To test a locally packed
release, supply your local package source explicitly when restoring.

Run commands below from this `AwsLambda` directory. Unlike the editor workspace,
this directory has no .NET 8 SDK pin; use the installed .NET 10 SDK.

```powershell
dotnet build src/IvyPdf.Layout.Lambda.csproj -c Release

# Protocol/boundary tests:
dotnet test tests/IvyPdf.Layout.Lambda.Tests.csproj -c Release --filter "Category!=Integration"

# Include a real PDF + all model steps and compare its Markdown with native export:
# Integration tests declare Community status explicitly; no key or secret is required.
dotnet test tests/IvyPdf.Layout.Lambda.Tests.csproj -c Release
```

Integration tests use the fictional four-page PDF from the browser example;
no private review PDF is distributed. Models are copied into `layout-models/`.
Tests cover binary/gzip/Unicode round trips, exact/over-limit uploads,
non-seekable reads, malformed events, unsupported HTTP bodies and safe errors.

## Build a deployment directory

```powershell
dotnet publish src/IvyPdf.Layout.Lambda.csproj -c Release -r linux-x64 --self-contained false -o publish
sam validate --lint --template-file template.yaml
```

Publish from a clean output directory. Check for:

- `IvyPdf.Layout.Lambda.dll`, `.deps.json` and `.runtimeconfig.json`;
- IvyPdf/Layout/reader managed dependencies and the four ONNX models plus their
  JSON metadata in `layout-models/`;
- Linux x64 ONNX Runtime native assets, including `libonnxruntime.so`.

Keep trimming and Native AOT off: some IvyPdf managed dependencies are embedded
with Costura. PDF rendering/OCR native dependencies are not exercised by this
example. Cross-compiling a publish directory does not prove it runs on Linux;
run integration checks in Linux or a Lambda-compatible container before release.
Deployment package limits still apply. Use SAM's S3 packaging rather than
assuming a large native-runtime bundle fits a direct API upload.

## Deploy when ready

`template.yaml` references the prebuilt `publish/` directory. You can deploy it
without `sam build`:

```powershell
sam deploy --guided --template-file template.yaml
```

Choose `IvyPdfLicenseStatus` (Community, Commercial or Enterprise) at the prompt.
This is a declaration, not a secret or a feature switch. There is no default: make an explicit choice.
`AllowedOrigin` must match the actual website origin, including `www` if used.
The function receives only the normal logging execution role; S3 access is not
needed in this version.

The output URL is deliberately **IAM-protected**, not an anonymous public
converter. Anonymous/unsigned calls receive 403 before invoking the function.
Authorized callers need both `lambda:InvokeFunctionUrl` and
`lambda:InvokeFunction`; sign requests with AWS SigV4 using short-lived
credentials. Do not put AWS credentials in static JavaScript.

For an IAM-authenticated smoke test, AWS CLI can invoke the function using a
v2 event file (the file contains base64 PDF bytes). This bypasses Function URL
HTTP handling and returns its JSON envelope, so decode base64 and gzip yourself.
Never treat a successful direct invocation as proof that CORS/CloudFront/gzip
HTTP behavior is correctly deployed. Actual cloud verification is a separate step.

## Browser caller

Use this against a configured authenticated website proxy or CloudFront URL,
not the IAM-protected Function URL directly:

```javascript
async function convertPdf(file, endpoint) {
  if (!file.size || file.size > 4_000_000) {
    throw new Error("Choose a PDF up to 4 MB.");
  }
  // Required for POST through CloudFront OAC to a Lambda Function URL.
  const bytes = await file.arrayBuffer();
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  const sha256 = Array.from(new Uint8Array(digest), b =>
    b.toString(16).padStart(2, "0")).join("");
  const response = await fetch(endpoint, {
    method: "POST",
    headers: {
      "Content-Type": "application/pdf",
      "x-amz-content-sha256": sha256
    },
    body: bytes
  });
  if (!response.ok) {
    const error = await response.json().catch(() => null);
    throw new Error(error?.error ?? `Conversion failed (${response.status}).`);
  }
  return await response.text(); // HTTP Content-Encoding: gzip is decoded by fetch.
}
```

Do not set `Accept-Encoding` from browser JavaScript; the browser manages it.
Errors are uncompressed JSON. Successful responses use `text/markdown;
charset=utf-8`, `Content-Encoding: gzip`, `Cache-Control: no-store` and
`X-Content-Type-Options: nosniff`. Configure the proxy to preserve those headers
and not cache conversion responses. A CLI HTTP caller can use `curl --compressed`.

Markdown is source text, not a rendered page. Parse it with a Markdown renderer
and sanitize the resulting HTML before inserting it into the DOM. Do not allow
remote images or unsafe links from untrusted PDF text. This example does not
include a second UI; the existing website preview can consume its text later.

## Can it be restricted to just the website?

**Not reliably for an anonymous public page.** Anyone who can use the page can
inspect and reproduce its requests. CORS controls which browser pages can read
responses; it does not stop scripts, curl or a scraper. `Origin`/`Referer` can be
spoofed outside browsers. A JavaScript API key or hidden endpoint is not a secret.

A practical public-demo setup is:

1. Put CloudFront in front of this Lambda URL with **Origin Access Control**,
   always signing origin requests. Keep the URL's `AWS_IAM` authentication.
   Grant CloudFront both invoke permissions, restricted by `AWS:SourceArn` to
   your specific distribution. Do not grant anonymous invoke permission. This
   prevents bypassing CloudFront by calling the Lambda URL directly.
2. Configure the POST behavior with caching disabled and the required forwarded
   headers. Browser POSTs through OAC must include the SHA-256 body hash shown
   above. Handle CORS/preflight for the chosen API domain; do not forward the
   website's unrelated cookies or viewer authorization unnecessarily.
3. Attach AWS WAF to CloudFront: start with rate limits and add a browser
   challenge/CAPTCHA when needed. A challenge on a fetch endpoint needs AWS's
   browser integration/token flow; a challenged PDF POST is not an ordinary
   Markdown response. Rate limits/CAPTCHAs deter abuse, not prove website use.
4. Keep low Lambda reserved concurrency, timeout limits and cost monitoring.
   Reserved concurrency bounds simultaneous work, not total daily spend, and
   can throttle legitimate visitors. WAF rate limits are not exact quotas.
   Add a server-enforced daily quota if a firm conversion budget is required.
5. If stronger control is needed, require login and enforce per-user quotas
   on the server. CORS can still restrict other browser origins as a secondary
   measure, but authorization must remain server-side.

The SAM template includes IAM authentication, exact-origin CORS, timeout and
reserved concurrency. **CloudFront, WAF, CAPTCHA, login and durable quotas are
deployment choices described here, not resources provisioned by this example.**
Do not change the URL to `NONE` and assume CORS provides these protections.

## Errors, logging and operational limits

| HTTP status | Meaning |
| --- | --- |
| 200 | Gzipped Markdown |
| 400 | Empty/non-PDF/unreadable/password-protected input or malformed event |
| 405 | Method is not POST |
| 413 | PDF or AWS event exceeds its byte limit |
| 415 | Unsupported content type or compressed request body |
| 422 | No extractable text, or compressed output exceeds the response cap |
| 500 | Missing status/model/configuration failure or unexpected conversion error |

AWS/proxy authentication, throttling, timeouts and pre-invocation size rejections
can return different bodies/status codes. The client must handle non-JSON errors.
The Lambda timeout is the hard stop; synchronous parser/model work is not
interrupted merely because the browser cancels its HTTP request.

The converter logs separate PDF-reading, Layout and export milliseconds and
input size. The handler logs total duration/status and exception type on unexpected
failure. It does not deliberately log PDF bytes, Markdown, filenames or license
keys, and writes no uploaded files to disk. Requests exist temporarily in memory;
this is server-side processing, unlike the local-only WebAssembly demo.

Native desktop timing is not Lambda timing. Measure cold/warm cloud requests,
upload and compression separately before publishing performance claims.

## Local validation recorded 2026-12-01

The full project-reference Release build succeeded (existing library warnings);
all 18 focused tests passed, including the actual-model PDF/Markdown comparison.
Linux x64 publishing succeeded and the output contains the four models/metadata
and ONNX native assets. CloudFormation/SAM lint passed using `cfn-lint`.
No AWS deployment, actual Lambda invocation or Linux execution was performed;
these remain release checks. The browser prototype and website are unchanged.

## AWS references

- [Managed C# runtimes](https://docs.aws.amazon.com/lambda/latest/dg/lambda-csharp.html)
- [C# Stream handlers](https://docs.aws.amazon.com/lambda/latest/dg/csharp-handler.html)
- [Function URL payloads](https://docs.aws.amazon.com/lambda/latest/dg/urls-invocation.html)
- [Function URL authentication](https://docs.aws.amazon.com/lambda/latest/dg/urls-auth.html)
- [CloudFront OAC for Lambda URLs](https://docs.aws.amazon.com/AmazonCloudFront/latest/DeveloperGuide/private-content-restricting-access-to-lambda.html)
- [WAF rate limiting](https://docs.aws.amazon.com/waf/latest/developerguide/waf-rule-statement-type-rate-based-request-limiting.html)
- [WAF CAPTCHA/challenges](https://docs.aws.amazon.com/waf/latest/developerguide/waf-captcha-and-challenge.html)

## Demo infrastructure costs

The website demo uses CloudFront with an IAM-protected Lambda URL. WAF is not
included: there is no fixed monthly WAF charge and no per-IP rate limiter.
Reserved concurrency limits the demo to two simultaneous conversions in total;
it does not reserve paid, always-running instances. Lambda, CloudFront, logs and
S3 deployment storage can still incur usage-based charges. The 4 MB input cap
and execution timeout remain in effect. CORS does not prevent other clients
from calling the public CloudFront endpoint.

## Usage counts and log retention

The demo log group is `/aws/lambda/ivy-layout-demo` in `us-east-1`. Its logs have no expiry, and the template retains the log group if the stack is deleted or the resource is replaced. PDFs and generated Markdown are not stored in these logs.

To count successful conversions, open CloudWatch Logs Insights, select that log group and the date range you want, then run:

```text
filter @message like /"statusCode"\s*:\s*200/
| stats count(*) as successful_conversions
```

For a daily breakdown, use:

```text
filter @message like /"statusCode"\s*:\s*200/
| stats count(*) as successful_conversions by bin(1d)
```

Each successful request writes one completion record. Counts include the Try example button and test conversions; they are not counts of unique visitors. To inspect completed requests by status, including failures:

```text
parse @message /"statusCode"\s*:\s*(?<http_status>\d+)/
| filter ispresent(http_status)
| stats count(*) as requests by http_status
```

Requests rejected before the handler runs, and executions that time out before writing a completion record, are not included in that last query. No custom dashboard, alarm or Google Analytics integration is needed for these counts.

[IvyTools website](https://ivytools.net/)
