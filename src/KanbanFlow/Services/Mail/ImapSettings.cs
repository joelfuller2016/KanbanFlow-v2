using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// An IMAP server preset (KF-43), ported from job-email-tracker's <c>ImapProviderPreset</c> without
/// the SMTP fields, since sync only reads. Outlook.com is left out: Microsoft no longer accepts
/// passwords over IMAP, so those mailboxes use the Microsoft 365 provider.
/// </summary>
public sealed record ImapProviderPreset(string Name, string Host, int Port, bool UseSsl, IReadOnlyList<string> Domains)
{
    public static IReadOnlyList<ImapProviderPreset> Defaults { get; } =
    [
        new("Gmail", "imap.gmail.com", 993, true, ["gmail.com", "googlemail.com"]),
        new("Yahoo Mail", "imap.mail.yahoo.com", 993, true, ["yahoo.com"]),
        new("AOL", "imap.aol.com", 993, true, ["aol.com"]),
        new("iCloud", "imap.mail.me.com", 993, true, ["icloud.com", "me.com", "mac.com"]),
        new("Proton Mail Bridge", "127.0.0.1", 1143, false, ["protonmail.com", "proton.me"]),
    ];

    /// <summary>The preset for an address's domain, or null when none is known.</summary>
    public static ImapProviderPreset? ForAddress(string? address)
    {
        var domain = (address ?? "").Split('@').LastOrDefault()?.Trim().ToLowerInvariant() ?? "";
        return domain.Length == 0 ? null : Defaults.FirstOrDefault(p => p.Domains.Contains(domain, StringComparer.Ordinal));
    }
}

/// <summary>
/// The IMAP server settings of an account (KF-43), kept as JSON in <c>MailAccount.ProviderSettings</c>.
/// None of them is secret; the password is stored apart, protected, and never returned.
/// </summary>
public sealed record ImapConnectionSettings(string Host, int Port, bool UseSsl, string Username)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public const int MaxPasswordLength = 1024;

    /// <summary>The settings in an account's provider settings, or null when there are none.</summary>
    public static ImapConnectionSettings? Read(string? providerSettings)
    {
        if (string.IsNullOrWhiteSpace(providerSettings)) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredSettings>(providerSettings, Json)?.Imap;
            return stored is { Host.Length: > 0, Username.Length: > 0 } ? stored : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToProviderSettings() => JsonSerializer.Serialize(new StoredSettings(this), Json);

    /// <summary>Validated settings: a host name or address, a port from 1 to 65535, and a username.</summary>
    public static ImapConnectionSettings Create(string? host, int port, bool useSsl, string? username)
    {
        var cleanHost = (host ?? "").Trim().TrimEnd('.');
        if (cleanHost.Length is 0 or > 253 || cleanHost.Contains("://", StringComparison.Ordinal)
            || Uri.CheckHostName(cleanHost.Trim('[', ']')) == UriHostNameType.Unknown)
            throw new ValidationException($"'{host}' is not an IMAP server name. Give a host such as imap.example.com.");
        if (port is < 1 or > 65535)
            throw new ValidationException($"{port} is not a port. IMAP uses 993 with SSL or 143 without.");
        var cleanUser = (username ?? "").Trim();
        if (cleanUser.Length is 0 or > 320)
            throw new ValidationException("Give the IMAP username, usually the mailbox address.");
        return new ImapConnectionSettings(cleanHost.ToLowerInvariant(), port, useSsl, cleanUser);
    }

    /// <summary>The usual port for a connection with or without SSL.</summary>
    public static int DefaultPort(bool useSsl) => useSsl ? 993 : 143;

    /// <summary>Whether the server is on this machine, where no traffic crosses the network (a local mail bridge).</summary>
    [JsonIgnore]
    public bool IsLoopback =>
        Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(Host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));

    private sealed record StoredSettings(ImapConnectionSettings? Imap);
}
