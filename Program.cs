using System.Net;
using System.Net.Mail;
using System.Threading.RateLimiting;
using Deswin.ContactApi;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    // Contact form payloads are small. Keep the public request body bounded.
    options.Limits.MaxRequestBodySize = 32 * 1024;
});

builder.Services.Configure<SmtpSettings>(builder.Configuration.GetSection("Smtp"));
builder.Services.Configure<OutboxSettings>(builder.Configuration.GetSection("Outbox"));
builder.Services.AddSingleton<ContactEmailSender>();
builder.Services.AddSingleton<ContactOutbox>();
builder.Services.AddHostedService<ContactOutboxWorker>();

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? [];

builder.Services.AddCors(options =>
{
    options.AddPolicy("Website", policy =>
    {
        if (allowedOrigins.Length == 0)
        {
            // Fail closed until production origins are configured.
            policy.SetIsOriginAllowed(_ => false);
            return;
        }

        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

var permitLimit = builder.Configuration.GetValue("RateLimit:PermitLimit", 5);
var windowMinutes = builder.Configuration.GetValue("RateLimit:WindowMinutes", 10);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("ContactForm", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ip,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Clamp(permitLimit, 1, 100),
                Window = TimeSpan.FromMinutes(Math.Clamp(windowMinutes, 1, 1440)),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

var app = builder.Build();

// Trust forwarded headers from the local reverse proxy (loopback is trusted by default).
var forwardedHeaders = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};

// In Docker the request arrives from the Nginx container, not from loopback.
// The API port is never published publicly, so its only reachable client is that proxy.
if (!app.Environment.IsDevelopment())
{
    forwardedHeaders.KnownIPNetworks.Clear();
    forwardedHeaders.KnownProxies.Clear();
}

app.UseForwardedHeaders(forwardedHeaders);

app.UseCors("Website");
app.UseRateLimiter();

app.MapGet("/health", async (ContactOutbox outbox, CancellationToken cancellationToken) =>
{
    var pending = (await outbox.GetPendingAsync(cancellationToken)).Count;

    return Results.Ok(new
    {
        status = "ok",
        application = "DESWIN Contact API",
        runtime = Environment.Version.ToString(),
        outboxPending = pending
    });
});

app.MapPost("/api/contact", async (
    ContactRequest request,
    HttpContext context,
    ContactOutbox outbox,
    ContactEmailSender emailSender,
    ILogger<Program> logger) =>
{
    logger.LogInformation("Received contact form request.");

    // Honeypot: return a success response to bots, but do not store or send anything.
    if (!string.IsNullOrWhiteSpace(request.Website))
    {
        logger.LogInformation("Contact form honeypot was triggered; submission was discarded.");
        return Results.Accepted(value: new { status = "accepted" });
    }

    var validationErrors = Validate(request);
    if (validationErrors.Count > 0)
    {
        logger.LogInformation("Contact form validation failed with {ErrorCount} error(s).", validationErrors.Count);
        return Results.ValidationProblem(validationErrors);
    }

    // Persist first: a submission is never lost, even when the mailbox is not configured yet.
    string queuedPath;
    try
    {
        queuedPath = await outbox.SaveAsync(request, context.RequestAborted);
        logger.LogInformation("Contact form submission saved to the outbox.");
    }
    catch (Exception exception)
    {
        logger.LogError(exception, "Failed to persist DESWIN contact request to the outbox.");
        return Results.Problem(
            title: "Не удалось сохранить заявку",
            detail: "Попробуйте ещё раз или свяжитесь с нами по телефону.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // Try to email immediately for fast feedback. On failure the worker retries later.
    try
    {
        await emailSender.SendAsync(request, context.RequestAborted);
        await outbox.MarkSentAsync(queuedPath, context.RequestAborted);
        logger.LogInformation("DESWIN contact request was sent to the configured mailbox.");
        return Results.Accepted(value: new { status = "sent" });
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // The submission is already queued; leave it for the background worker.
        throw;
    }
    catch (Exception exception)
    {
        // Do not log request content or expose SMTP credentials/server diagnostics to clients.
        logger.LogWarning(exception, "SMTP delivery failed; the contact request stays queued for retry.");
        return Results.Accepted(value: new { status = "queued" });
    }
})
.RequireRateLimiting("ContactForm");

app.Run();

static Dictionary<string, string[]> Validate(ContactRequest request)
{
    var errors = new Dictionary<string, string[]>();

    static string Trim(string? value) => value?.Trim() ?? string.Empty;
    void Add(string field, string message) => errors[field] = [message];

    var name = Trim(request.Name);
    var phone = Trim(request.Phone);
    var email = Trim(request.Email);
    var organization = Trim(request.Organization);
    var service = Trim(request.Service);
    var comment = Trim(request.Comment);

    if (name.Length == 0)
        Add("name", "Укажите ваше имя.");
    else if (name.Length > 120)
        Add("name", "Имя должно содержать не более 120 символов.");

    if (phone.Length == 0 && email.Length == 0)
        Add("phone", "Укажите телефон или email.");
    else if (phone.Length > 50)
        Add("phone", "Телефон должен содержать не более 50 символов.");

    if (email.Length > 254 || (email.Length > 0 && !MailAddress.TryCreate(email, out _)))
        Add("email", "Проверьте правильность email.");

    if (organization.Length > 200)
        Add("organization", "Название организации должно содержать не более 200 символов.");
    if (service.Length > 120)
        Add("service", "Название услуги слишком длинное.");
    if (comment.Length > 4000)
        Add("comment", "Комментарий должен содержать не более 4000 символов.");
    if (!request.Consent)
        Add("consent", "Необходимо согласие на обработку персональных данных.");

    return errors;
}
