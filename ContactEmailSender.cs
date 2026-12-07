using System.Net;
using System.Net.Mail;
using MailKit;
using MailKitSmtpClient = MailKit.Net.Smtp.SmtpClient;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Deswin.ContactApi;

public sealed class ContactEmailSender(IOptions<SmtpSettings> options)
{
    private readonly SmtpSettings _settings = options.Value;

    public async Task SendAsync(ContactRequest request, CancellationToken cancellationToken)
    {
        var username = Required(_settings.Username, "Smtp:Username");
        var password = Required(_settings.Password, "Smtp:Password");
        var fromEmail = Required(
            string.IsNullOrWhiteSpace(_settings.FromEmail) ? username : _settings.FromEmail,
            "Smtp:FromEmail");
        var toEmail = Required(_settings.ToEmail, "Smtp:ToEmail");
        var host = Required(_settings.Host, "Smtp:Host");

        if (!MailAddress.TryCreate(fromEmail, out _) || !MailAddress.TryCreate(toEmail, out _))
            throw new InvalidOperationException("Smtp:FromEmail or Smtp:ToEmail is not a valid email address.");

        var name = Clean(request.Name);
        var organization = Clean(request.Organization);
        var phone = Clean(request.Phone);
        var email = Clean(request.Email);
        var service = Clean(request.Service);
        var comment = Clean(request.Comment);
        var source = Clean(request.Source);

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(_settings.FromName, fromEmail));
        message.To.Add(MailboxAddress.Parse(toEmail));
        if (!string.IsNullOrWhiteSpace(email))
            message.ReplyTo.Add(MailboxAddress.Parse(email));

        message.Subject = $"Новая заявка с сайта DESWIN — {RemoveHeaderBreaks(name)}";
        message.Date = DateTimeOffset.UtcNow;
        message.Body = new BodyBuilder
        {
            TextBody = BuildTextBody(name, organization, phone, email, service, comment, source),
            HtmlBody = BuildHtmlBody(name, organization, phone, email, service, comment, source)
        }.ToMessageBody();

        using var smtp = new MailKitSmtpClient
        {
            Timeout = Math.Clamp(_settings.TimeoutSeconds, 5, 60) * 1000
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_settings.TimeoutSeconds, 5, 60)));

        var socketOptions = _settings.Port switch
        {
            465 => SecureSocketOptions.SslOnConnect,
            587 => SecureSocketOptions.StartTls,
            _ => throw new InvalidOperationException("Use SMTP port 465 (SSL/TLS) or 587 (STARTTLS).")
        };

        await smtp.ConnectAsync(host, _settings.Port, socketOptions, timeoutCts.Token);
        await smtp.AuthenticateAsync(username, password, timeoutCts.Token);
        await smtp.SendAsync(message, timeoutCts.Token);
        await smtp.DisconnectAsync(true, timeoutCts.Token);
    }

    private static string Required(string? value, string settingName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Missing required configuration: {settingName}.");
        return value.Trim();
    }

    private static string Clean(string? value) => value?.Trim() ?? string.Empty;

    private static string RemoveHeaderBreaks(string value) =>
        value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string BuildTextBody(
        string name,
        string organization,
        string phone,
        string email,
        string service,
        string comment,
        string source)
    {
        return $"""
        Новая заявка с сайта DESWIN

        Имя: {name}
        Организация: {EmptyAsDash(organization)}
        Телефон: {EmptyAsDash(phone)}
        Email: {EmptyAsDash(email)}
        Услуга: {EmptyAsDash(service)}

        Комментарий:
        {EmptyAsDash(comment)}

        Источник: {EmptyAsDash(source)}
        Дата (UTC): {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}
        Согласие на обработку персональных данных: получено через форму сайта.
        """;
    }

    private static string BuildHtmlBody(
        string name,
        string organization,
        string phone,
        string email,
        string service,
        string comment,
        string source)
    {
        static string E(string value) => WebUtility.HtmlEncode(EmptyAsDash(value));
        var safeComment = E(comment).Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", "<br>", StringComparison.Ordinal);

        return $"""
        <!doctype html>
        <html lang="ru">
        <head><meta charset="utf-8"></head>
        <body style="font-family:Arial,sans-serif;color:#202124;line-height:1.5">
          <h2>Новая заявка с сайта DESWIN</h2>
          <table cellpadding="8" cellspacing="0" style="border-collapse:collapse">
            <tr><td><b>Имя</b></td><td>{E(name)}</td></tr>
            <tr><td><b>Организация</b></td><td>{E(organization)}</td></tr>
            <tr><td><b>Телефон</b></td><td>{E(phone)}</td></tr>
            <tr><td><b>Email</b></td><td>{E(email)}</td></tr>
            <tr><td><b>Услуга</b></td><td>{E(service)}</td></tr>
            <tr><td><b>Комментарий</b></td><td>{safeComment}</td></tr>
            <tr><td><b>Источник</b></td><td>{E(source)}</td></tr>
          </table>
          <p style="color:#666;font-size:12px">Дата UTC: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}. Согласие на обработку персональных данных отмечено в форме.</p>
        </body>
        </html>
        """;
    }

    private static string EmptyAsDash(string value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;
}
