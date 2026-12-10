using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Features.Alerts;

/// <summary>
/// Background job: every <see cref="AlertOptions.RetrySeconds"/> (30 by default) it sends the WhatsApp message again for
/// alerts where whatsapp_sent_at is still empty. Limits: at most <see cref="CaregiverAlert.MaxWhatsappAttempts"/> tries
/// per alert (the first try counts), and only alerts younger than 24 hours. Oldest first, 20 per tick.
///
/// Assumes ONE Care instance. Overlapping ticks are still safe: every try is claimed in the database first
/// (see <see cref="AlertWhatsappSender"/>), so one alert never gets two messages from two overlapping runs.
/// </summary>
public sealed class AlertRetryService(
    IServiceScopeFactory scopeFactory, TimeProvider clock, IOptions<AlertOptions> options, ILogger<AlertRetryService> logger)
    : BackgroundService
{
    public const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.RetrySeconds), clock);

        do
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // the app is stopping
            }
            catch (Exception e)
            {
                // For example the database is down. Log the type only and try again at the next tick.
                logger.LogWarning("Alert retry tick failed ({Reason}); will retry.", e.GetType().Name);
            }
        }
        while (await WaitForNextTickAsync(timer, stoppingToken));
    }

    /// <summary>One sweep. Returns how many messages were sent.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<AlertWhatsappSender>();

        var oldest = clock.GetUtcNow() - CaregiverAlert.RetryWindow;
        var ids = await db.CaregiverAlerts.AsNoTracking()
            .Where(a => a.WhatsappSentAt == null && a.WhatsappAttempts < CaregiverAlert.MaxWhatsappAttempts && a.CreatedAt > oldest)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Take(BatchSize)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        var sent = 0;
        foreach (var id in ids)
            if (await sender.TrySendAsync(id, cancellationToken)) sent++;

        if (ids.Count > 0) logger.LogInformation("Alert retry: {Sent} of {Tried} message(s) sent.", sent, ids.Count);
        return sent;
    }

    private static async Task<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try { return await timer.WaitForNextTickAsync(stoppingToken); }
        catch (OperationCanceledException) { return false; }
    }
}
