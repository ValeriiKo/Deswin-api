namespace Deswin.ContactApi;

public sealed class ContactRequest
{
    public string? Name { get; init; }
    public string? Organization { get; init; }
    public string? Phone { get; init; }
    public string? Email { get; init; }
    public string? Service { get; init; }
    public string? Comment { get; init; }
    public bool Consent { get; init; }
    public string? Source { get; init; }

    // Hidden form field used as a basic anti-spam honeypot.
    public string? Website { get; init; }
}
