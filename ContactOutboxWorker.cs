using Microsoft.Extensions.Options;

namespace Deswin.ContactApi;

/// <summary>
/// Retries queued contact requests until the mailbox accepts them. Runs independently from
/// incoming HTTP requests, so submissions survive a missing or temporarily broken SMTP setup.
/// </summary>
public sealed class ContactOutboxWorker(
    ContactOutbox outbox,
    ContactEmailSender emailSender,
    IOptions<OutboxSettings> options,
    ILogger<ContactOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retryDelay = TimeSpan.FromSeconds(Math.Clamp(options.Value.RetrySeconds, 10, 3600));
        logger.LogInformation("Contact outbox worker started; retrying pending submissions every {Seconds} s.", retryDelay.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingAsync(stoppingToken);
                await outbox.PruneAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Contact outbox processing cycle failed.");
            }

            try
            {
                await Task.Delay(retryDelay, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private async Task ProcessPendingAsync(CancellationToken cancellationToken)
    {
        var files = await outbox.GetPendingAsync(cancellationToken);
        if (files.Count == 0)
            return;

        var pending = 0;
        var oldest = TimeSpan.Zero;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = await outbox.ReadAsync(file, cancellationToken);
            if (item is null)
            {
                await outbox.QuarantineAsync(file, cancellationToken);
                continue;
            }

            if (item.Request is null)
            {
                await outbox.QuarantineAsync(file, cancellationToken);
                continue;
            }

            try
            {
                await emailSender.SendAsync(item.Request, cancellationToken);
                await outbox.MarkSentAsync(file, cancellationToken);
                logger.LogInformation("Queued contact request from {ReceivedAtUtc:u} was sent.", item.ReceivedAtUtc);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                pending++;
                var age = DateTimeOffset.UtcNow - item.ReceivedAtUtc;
                oldest = age > oldest ? age : oldest;

                if (item.Attempts == 0)
                {
                    logger.LogInformation(
                        exception,
                        "Contact request could not be emailed yet; it stays queued and will be retried.");
                }
                else
                {
                    logger.LogDebug(exception, "Retry {Attempts} for queued contact request failed.", item.Attempts + 1);
                }

                await outbox.RecordAttemptAsync(file, item, cancellationToken);
            }
        }

        if (pending == 0)
            return;

        if (oldest >= TimeSpan.FromHours(1))
        {
            logger.LogWarning(
                "{Count} contact request(s) have been waiting in the outbox for over an hour (oldest: {Age}). Check the SMTP settings.",
                pending,
                oldest.ToString(@"d\.hh\:mm"));
        }
    }
}
