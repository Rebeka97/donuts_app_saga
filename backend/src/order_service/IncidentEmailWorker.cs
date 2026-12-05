using System.Net;
using System.Net.Mail;
using BuildingBlocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace OrderService;

public sealed class EmailAlertOptions
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public int PollIntervalSeconds { get; set; } = 5;
    public int MaxAttempts { get; set; } = 5;
    public int BaseDelayMs { get; set; } = 5000;
    public int MaxDelayMs { get; set; } = 60000;

    public void Validate()
    {
        if (!Enabled) return;
        if (string.IsNullOrWhiteSpace(Host) || Port is < 1 or > 65535 ||
            !MailAddress.TryCreate(From, out _) || !MailAddress.TryCreate(To, out _) ||
            string.IsNullOrWhiteSpace(Username) != string.IsNullOrWhiteSpace(Password) ||
            PollIntervalSeconds < 1 || MaxAttempts < 1 || BaseDelayMs < 1 ||
            MaxDelayMs < BaseDelayMs)
            throw new InvalidOperationException("Invalid EmailAlerts configuration. Check host, port, addresses, credentials and retry settings.");
    }
}

public interface IIncidentEmailSender
{
    Task SendAsync(OperatorIncidentEntity incident, CancellationToken cancellationToken);
}

public sealed class SmtpIncidentEmailSender(IOptions<EmailAlertOptions> options) : IIncidentEmailSender
{
    public async Task SendAsync(OperatorIncidentEntity incident, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var message = new MailMessage(settings.From, settings.To)
        {
            Subject = $"Donut Saga alert: {incident.IncidentType}",
            Body = $"An incident requires attention.\n\nIncident: {incident.IncidentId}\n" +
                   $"Order: {incident.OrderId}\nSaga: {incident.SagaId}\n" +
                   $"Type: {incident.IncidentType}\nTime: {incident.CreatedAt:O}\n\n" +
                   "See the operator incident view for details."
        };
        using var smtp = new SmtpClient(settings.Host, settings.Port)
        {
            EnableSsl = true,
            Timeout = 15000,
            UseDefaultCredentials = false
        };
        if (!string.IsNullOrWhiteSpace(settings.Username))
            smtp.Credentials = new NetworkCredential(settings.Username, settings.Password);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await smtp.SendMailAsync(message, timeout.Token);
    }
}

public sealed class IncidentEmailWorker(
    IDbContextFactory<OrderDbContext> databaseFactory,
    IOptions<EmailAlertOptions> options,
    IIncidentEmailSender sender,
    ILogger<IncidentEmailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        settings.Validate();
        if (!settings.Enabled) return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.PollIntervalSeconds));
        do
        {
            await ProcessPendingAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task ProcessPendingAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        await using var database = await databaseFactory.CreateDbContextAsync(cancellationToken);
        var pending = (await database.IncidentEmails
                .Where(email => email.Status == "Pending")
                .ToListAsync(cancellationToken))
            .Where(email => email.NextAttemptAt <= DateTimeOffset.UtcNow)
            .OrderBy(email => email.NextAttemptAt)
            .ToList();

        foreach (var email in pending)
        {
            var incident = await database.OperatorIncidents
                .SingleAsync(item => item.IncidentId == email.IncidentId, cancellationToken);
            try
            {
                await sender.SendAsync(incident, cancellationToken);
                email.Attempts++;
                email.Status = "Sent";
                email.SentAt = DateTimeOffset.UtcNow;
                await database.SaveChangesAsync(cancellationToken);
            }
            catch (Exception exception) when (
                exception is SmtpException or IOException or TimeoutException ||
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                email.Attempts++;
                email.Status = email.Attempts >= settings.MaxAttempts ? "Failed" : "Pending";
                email.NextAttemptAt = DateTimeOffset.UtcNow.Add(
                    ResilienceHelpers.ComputeBackoffWithJitter(
                        email.Attempts - 1, settings.BaseDelayMs, settings.MaxDelayMs));
                await database.SaveChangesAsync(cancellationToken);
                logger.LogError(exception,
                    "Email alert for incident {IncidentId} failed on attempt {Attempt}; status {Status}.",
                    email.IncidentId, email.Attempts, email.Status);
            }
        }
    }
}
