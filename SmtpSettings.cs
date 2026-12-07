namespace Deswin.ContactApi;

public sealed class SmtpSettings
{
    public string Host { get; init; } = "mail.hosting.reg.ru";
    public int Port { get; init; } = 465;
    public string Username { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string FromEmail { get; init; } = string.Empty;
    public string FromName { get; init; } = "DESWIN";
    public string ToEmail { get; init; } = "vkozhevnikovvv@yandex.ru";
    public int TimeoutSeconds { get; init; } = 20;
}
