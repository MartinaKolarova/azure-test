using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProcessImage;

public static class ProcessingPolicy
{
    // Below Vision F0's 4 MB boundary. The second page detects multipage input.
    public const int MaxBytes = 3_999_999, MaxPages = 1, MaxOcrChars = 4_000;
    public static readonly TimeSpan InvocationTimeout = TimeSpan.FromSeconds(210);
    public const int MaxPolls = 30;
    public static readonly TimeSpan PollDelay = TimeSpan.FromSeconds(4);

    public static async Task<string> PollUntilComplete(
        Func<CancellationToken, Task<string?>> read,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        for (int attempt = 0; attempt < MaxPolls; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await delay(PollDelay, ct);
            var result = await read(ct);
            if (result is not null) return result;
        }
        throw new TimeoutException("ocr_poll_limit");
    }

    public static string Key(SourceVersion source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new[] { source.Source, source.ETag, source.RequestId.ToString("D") }))));

    public static void ValidateSource(SourceVersion source)
    {
        if (string.IsNullOrEmpty(source.Source) || source.Source.Length > 2048
            || string.IsNullOrEmpty(source.Name) || source.Name.Length > 255
            || string.IsNullOrEmpty(source.ETag) || source.ETag.Length > 128
            || source.VersionId?.Length > 128) throw new InputRejected();
    }

    public static void ValidateFile(string name, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes) throw new InputRejected();
        bool valid = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".pdf" => bytes.StartsWith("%PDF-"u8),
            ".png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            ".jpg" or ".jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
            ".tif" or ".tiff" => bytes.StartsWith(new byte[] { 73, 73, 42, 0 }) || bytes.StartsWith(new byte[] { 77, 77, 0, 42 }),
            _ => false
        };
        if (!valid) throw new InputRejected();
    }

    public static string AssembleOcr(IEnumerable<IEnumerable<string>> pages)
    {
        var text = new StringBuilder();
        int count = 0;
        foreach (var page in pages)
        {
            if (++count > MaxPages) throw new InputRejected();
            foreach (var line in page)
            {
                if (text.Length + line.Length + Environment.NewLine.Length > MaxOcrChars)
                    throw new InputRejected();
                text.AppendLine(line);
            }
        }
        return text.ToString();
    }
}

public sealed class InputRejected : Exception { }
public sealed record SourceVersion(string Source, string Name, string ETag, string? VersionId, Guid RequestId);
public sealed record Contacts(string? Name, string? Email, string? Phone, string Status);

public interface ICandidateStore
{
    Task<bool> Exists(string key, CancellationToken ct);
    // One atomic INSERT of OCR, contacts, status and key; no update of existing rows.
    Task<bool> Insert(SourceVersion source, string text, Contacts contacts, CancellationToken ct);
}

public interface IOcrService
{
    Task<byte[]> Download(SourceVersion source, CancellationToken ct);
    Task<Guid> Submit(byte[] bytes, CancellationToken ct);
    Task<string> Poll(Guid operation, CancellationToken ct);
}

public sealed class ProcessingEngine(ICandidateStore store, IOcrService ocr)
{
    // true = inserted; false = already stored, including a concurrent winner.
    public async Task<bool> Process(SourceVersion source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ProcessingPolicy.ValidateSource(source);
        if (await store.Exists(ProcessingPolicy.Key(source), ct)) return false;
        var bytes = await ocr.Download(source, ct);
        ProcessingPolicy.ValidateFile(source.Name, bytes);
        var operation = await ocr.Submit(bytes, ct);
        var text = await ocr.Poll(operation, ct);
        var contacts = ContactExtractor.Extract(text);
        ct.ThrowIfCancellationRequested();
        return await store.Insert(source, text, contacts, ct);
    }
}
