using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Azure.CognitiveServices.Vision.ComputerVision;
using Microsoft.Azure.CognitiveServices.Vision.ComputerVision.Models;
using Microsoft.Rest;
using Microsoft.Rest.TransientFaultHandling;

namespace ProcessImage;

public sealed class AzureOcrService : IOcrService, IDisposable
{
    private ComputerVisionClient? client;
    private ComputerVisionClient Client
    {
        get
        {
            if (client != null) return client;
            client = new ComputerVisionClient(new ApiKeyServiceClientCredentials(
                Environment.GetEnvironmentVariable("ComputerVisionKey")))
            {
                Endpoint = Environment.GetEnvironmentVariable("ComputerVisionEndpoint"),
                HttpClient = { Timeout = TimeSpan.FromSeconds(30) }
            };
            // POST must not be retried invisibly: an HTTP timeout can mean accepted.
            client.SetRetryPolicy(new RetryPolicy(new HttpStatusCodeErrorDetectionStrategy(), 0));
            return client;
        }
    }

    public async Task<byte[]> Download(SourceVersion source, CancellationToken ct)
    {
        var options = new BlobClientOptions
        {
            Diagnostics = { IsLoggingEnabled=false, IsLoggingContentEnabled=false },
            Retry = { MaxRetries=2, Delay=TimeSpan.FromSeconds(2), MaxDelay=TimeSpan.FromSeconds(5), NetworkTimeout=TimeSpan.FromSeconds(20) }
        };
        var blob = new BlobClient(Environment.GetEnvironmentVariable("StorageConnection"), "imageanalysis", source.Name, options);
        if (blob.Uri.GetLeftPart(UriPartial.Path) != source.Source) throw new InputRejected();
        if (source.VersionId is not null) blob = blob.WithVersion(source.VersionId);
        try
        {
            var conditions = new BlobRequestConditions { IfMatch = new ETag(source.ETag) };
            var props = (await blob.GetPropertiesAsync(conditions, ct)).Value;
            if (props.ContentLength <= 0 || props.ContentLength > ProcessingPolicy.MaxBytes) throw new InputRejected();
            // Fetch at most one byte beyond the cap even if a server misbehaves.
            var download = await blob.DownloadStreamingAsync(new BlobDownloadOptions { Conditions=conditions }, ct);
            await using var stream = download.Value.Content;
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, ProcessingPolicy.MaxBytes+1-(int)output.Length)), ct);
                if (count==0) return output.ToArray();
                output.Write(buffer,0,count);
                if (output.Length>ProcessingPolicy.MaxBytes) throw new InputRejected();
            }
        }
        catch (RequestFailedException error) when (error.Status is 404 or 412) { throw new InputRejected(); }
    }

    public async Task<Guid> Submit(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, false);
        // F0 returns at most two pages. Page 2 is a sentinel, not an accepted
        // partial CV: reject multi-page input until verified page-count preflight
        // and a suitable service tier are introduced. No silent truncation.
        var headers = await Client.ReadInStreamAsync(stream, pages:new[] { "1-2" }, cancellationToken:ct);
        if (!Uri.TryCreate(headers.OperationLocation, UriKind.Absolute, out var location)
            || !Guid.TryParse(location.Segments.Last(), out var operation)) throw new InvalidOperationException("ocr_operation_invalid");
        return operation;
    }

    public Task<string> Poll(Guid operation, CancellationToken ct)
    {
        // At most 30 polls, spaced 4 s apart. This is a per-invocation bound;
        // host.json limits concurrency per instance, not across scaled instances.
        return ProcessingPolicy.PollUntilComplete(async token =>
        {
            var result = await Client.GetReadResultAsync(operation, token);
            if (result.Status is OperationStatusCodes.Running or OperationStatusCodes.NotStarted) return null;
            if (result.Status != OperationStatusCodes.Succeeded || result.AnalyzeResult?.ReadResults is null)
                throw new InputRejected();
            return ProcessingPolicy.AssembleOcr(result.AnalyzeResult.ReadResults.Select(page => page.Lines.Select(line => line.Text)));
        }, Task.Delay, ct);
    }

    public void Dispose() => client?.Dispose();
}
