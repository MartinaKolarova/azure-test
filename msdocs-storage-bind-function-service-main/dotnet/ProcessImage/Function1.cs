using Azure.Storage.Blobs;
using Microsoft.Azure.Functions.Worker;
namespace ProcessImage;

public class ProcessImage
{
    [Function("ProcessImageUpload")]
    public Task Run([BlobTrigger("imageanalysis/{name}", Connection = "StorageConnection")] BlobClient blob,
        string name, CancellationToken cancellationToken) => SafeExecution.RunAsync("image_processing_failed", async () =>
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProcessingPolicy.InvocationTimeout);
        var ct = timeout.Token;
        var properties = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value;
        var request = Guid.Empty;
        if (properties.Metadata.TryGetValue("reprocess-request", out var value)
            && (!Guid.TryParseExact(value, "D", out request) || request == Guid.Empty)) throw new InputRejected();
        // Pin the observed version. Download rejects an overwrite via If-Match.
        var source = new SourceVersion(blob.Uri.GetLeftPart(UriPartial.Path), name,
            properties.ETag.ToString(), properties.VersionId, request);
        using var service = new AzureOcrService();
        await new ProcessingEngine(new SqlWorkStore(), service).Process(source, ct);
    });
}
