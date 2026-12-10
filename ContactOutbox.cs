using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Deswin.ContactApi;

public sealed class OutboxSettings
{
    // Directory is created on demand. In Docker it is backed by a named volume.
    public string Directory { get; init; } = "outbox";
    public int RetrySeconds { get; init; } = 60;
    public int RetentionDays { get; init; } = 30;
}

public sealed class OutboxItem
{
    public DateTimeOffset ReceivedAtUtc { get; init; }
    public int Attempts { get; init; }
    public ContactRequest? Request { get; init; }
}

/// <summary>
/// Durable file-based queue for contact requests. Every accepted submission is written to disk
/// first, so a submission is never lost while the mailbox is not configured or SMTP is down.
/// </summary>
public sealed class ContactOutbox(
    IOptions<OutboxSettings> options,
    ILogger<ContactOutbox> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // Keep Cyrillic readable when a queued file is inspected on the server.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly OutboxSettings _settings = options.Value;

    private string Root => Path.GetFullPath(
        string.IsNullOrWhiteSpace(_settings.Directory) ? "outbox" : _settings.Directory);

    public async Task<string> SaveAsync(ContactRequest request, CancellationToken cancellationToken)
    {
        var pending = Path.Combine(Root, "pending");
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(pending, $"{now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.json");
        var item = new OutboxItem { ReceivedAtUtc = now, Request = request };

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(pending);
            await WriteAsync(path, item, cancellationToken);
            return path;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetPendingAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var pending = Path.Combine(Root, "pending");
            if (!Directory.Exists(pending))
                return [];

            return Directory.GetFiles(pending, "*.json")
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OutboxItem?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path))
                return null;

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await JsonSerializer.DeserializeAsync<OutboxItem>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException exception)
        {
            logger.LogError(exception, "Outbox file is not valid JSON and will be quarantined.");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordAttemptAsync(string path, OutboxItem item, CancellationToken cancellationToken)
    {
        var updated = new OutboxItem
        {
            ReceivedAtUtc = item.ReceivedAtUtc,
            Attempts = item.Attempts + 1,
            Request = item.Request
        };

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(path))
                await WriteAsync(path, updated, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkSentAsync(string path, CancellationToken cancellationToken)
    {
        var sent = Path.Combine(Root, "sent");
        var target = Path.Combine(sent, Path.GetFileName(path));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(sent);
            if (File.Exists(path))
                File.Move(path, target, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task QuarantineAsync(string path, CancellationToken cancellationToken)
    {
        var corrupt = Path.Combine(Root, "corrupt");
        var target = Path.Combine(corrupt, Path.GetFileName(path));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(corrupt);
            if (File.Exists(path))
                File.Move(path, target, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PruneAsync(CancellationToken cancellationToken)
    {
        var retentionDays = Math.Clamp(_settings.RetentionDays, 1, 3650);
        var threshold = DateTimeOffset.UtcNow.AddDays(-retentionDays);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var directory in new[] { "sent", "corrupt" })
            {
                var full = Path.Combine(Root, directory);
                if (!Directory.Exists(full))
                    continue;

                foreach (var file in Directory.GetFiles(full, "*.json"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < threshold.UtcDateTime)
                            File.Delete(file);
                    }
                    catch (IOException exception)
                    {
                        logger.LogDebug(exception, "Could not prune old outbox file {File}.", file);
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task WriteAsync(string path, OutboxItem item, CancellationToken cancellationToken)
    {
        // Write to a temp file first so a crash cannot leave a half-written submission.
        var temp = path + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, item, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        File.Move(temp, path, overwrite: true);
    }
}
