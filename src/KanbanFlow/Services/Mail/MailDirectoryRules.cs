using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// The rules that turn mail addresses into people and domains into companies (KF-39), ported from
/// job-email-tracker's domain-to-company rule and video-review's roster matching: names compare
/// case- and whitespace-insensitively, a work domain is a company, and a free-mail domain never is.
/// </summary>
public static class MailDirectoryRules
{
    public const int MaxNameLength = 200;
    public const int MaxListEntries = 50;

    /// <summary>Mail domains anyone can sign up for. An address on one of these is a person with no company.</summary>
    public static readonly FrozenSet<string> FreeMailDomains = new[]
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "hotmail.co.uk", "hotmail.fr", "live.com", "live.co.uk",
        "msn.com", "passport.com", "yahoo.com", "yahoo.co.uk", "yahoo.ca", "yahoo.co.in", "yahoo.fr", "yahoo.de", "ymail.com",
        "rocketmail.com", "aol.com", "aim.com", "icloud.com", "me.com", "mac.com", "protonmail.com", "protonmail.ch", "proton.me",
        "pm.me", "mail.com", "email.com", "gmx.com", "gmx.net", "gmx.de", "web.de", "t-online.de", "zoho.com", "zohomail.com",
        "yandex.com", "yandex.ru", "mail.ru", "fastmail.com", "fastmail.fm", "hey.com", "tutanota.com", "tuta.io", "hushmail.com",
        "inbox.com", "qq.com", "163.com", "126.com", "naver.com", "rediffmail.com", "comcast.net", "verizon.net", "att.net",
        "sbcglobal.net", "bellsouth.net", "cox.net", "charter.net", "earthlink.net", "optonline.net", "juno.com", "btinternet.com",
        "orange.fr", "free.fr", "laposte.net", "libero.it"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Second-level labels under a two-letter country domain, as in example.co.uk or example.ac.jp.</summary>
    private static readonly FrozenSet<string> CountrySecondLevels = new[]
    {
        "co", "com", "net", "org", "ac", "gov", "edu", "ne", "or", "go", "gob", "mil", "sch", "ltd", "plc", "nhs"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>A name folded for matching: trimmed, surrounding quotes removed, single spaced, lower case.</summary>
    public static string NameKey(string? name) => Collapse(name).ToLowerInvariant();

    /// <summary>
    /// The display name from a header when it names someone; null when blank, just an address, or longer than a name
    /// may be (<see cref="MaxNameLength"/>): such a name is not used, never shortened, and the address names the person.
    /// </summary>
    public static string? CleanDisplayName(string? displayName)
    {
        var cleaned = Collapse(displayName);
        if (cleaned.Length == 0 || cleaned.Contains('@') || cleaned.Length > MaxNameLength) return null;
        return cleaned;
    }

    /// <summary>A name made from an address's local part, such as "Jordan Ellis" from jordan.ellis@example.edu.</summary>
    public static string NameFromAddress(string address)
    {
        var at = address.IndexOf('@');
        var local = at > 0 ? address[..at] : address;
        var plus = local.IndexOf('+');
        if (plus > 0) local = local[..plus];
        var words = local.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return address;
        return string.Join(' ', words.Select(TitleCase));
    }

    /// <summary>The domain of an address, lower case; empty when it has none.</summary>
    public static string DomainOf(string address)
    {
        var at = address.LastIndexOf('@');
        return at < 0 || at == address.Length - 1 ? "" : address[(at + 1)..].Trim().ToLowerInvariant();
    }

    /// <summary>True for a domain that can belong to a company: it has a dot and is not free mail.</summary>
    public static bool IsWorkDomain(string? domain) =>
        !string.IsNullOrWhiteSpace(domain) && domain.Contains('.') && !domain.Contains('@') && !domain.StartsWith('[')
        && !domain.Split('.').All(label => label.All(char.IsAsciiDigit))
        && !FreeMailDomains.Contains(domain) && !FreeMailDomains.Contains(RegistrableDomain(domain));

    /// <summary>The domain an organization registers: the last two labels, or three under a country second level (example.co.uk).</summary>
    public static string RegistrableDomain(string domain)
    {
        var labels = domain.Trim().TrimEnd('.').ToLowerInvariant().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length <= 2) return string.Join('.', labels);
        var keep = labels[^1].Length == 2 && CountrySecondLevels.Contains(labels[^2]) ? 3 : 2;
        return string.Join('.', labels[^keep..]);
    }

    /// <summary>The domain and each parent up to its registrable domain, most specific first.</summary>
    public static IReadOnlyList<string> DomainAndParents(string domain)
    {
        var registrable = RegistrableDomain(domain);
        var result = new List<string>();
        var current = domain.Trim().TrimEnd('.').ToLowerInvariant();
        while (current.Length > 0)
        {
            result.Add(current);
            if (current.Length <= registrable.Length) break;
            var dot = current.IndexOf('.');
            if (dot < 0) break;
            current = current[(dot + 1)..];
        }
        return result;
    }

    /// <summary>A company name made from a domain, such as "Example" from example.edu.</summary>
    public static string CompanyNameFromDomain(string domain)
    {
        var registrable = RegistrableDomain(domain);
        var label = registrable.Split('.')[0];
        var words = label.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? registrable : string.Join(' ', words.Select(TitleCase));
    }

    /// <summary>A name a person typed: trimmed and single spaced, 1 to 200 characters, without control characters.</summary>
    public static string NormalizeName(string? name, string what)
    {
        var cleaned = Collapse(name);
        if (cleaned.Length == 0) throw new ValidationException($"{what} is required.");
        if (cleaned.Length > MaxNameLength) throw new ValidationException($"{what} is at most {MaxNameLength} characters.");
        if (cleaned.Any(char.IsControl)) throw new ValidationException($"{what} cannot contain control characters.");
        return cleaned;
    }

    /// <summary>An optional title: trimmed, at most 200 characters; null when blank.</summary>
    public static string? NormalizeTitle(string? title)
    {
        var cleaned = Collapse(title);
        if (cleaned.Length == 0) return null;
        if (cleaned.Length > MaxNameLength) throw new ValidationException($"A title is at most {MaxNameLength} characters.");
        return cleaned;
    }

    /// <summary>Aliases: trimmed, distinct by key, without the name itself. A merge may keep more than the typed limit.</summary>
    public static IReadOnlyList<string> NormalizeAliases(IEnumerable<string>? aliases, string name, bool enforceLimit = true)
    {
        var nameKey = NameKey(name);
        var seen = new HashSet<string>(StringComparer.Ordinal) { nameKey };
        var result = new List<string>();
        foreach (var alias in aliases ?? [])
        {
            var cleaned = Collapse(alias);
            if (cleaned.Length == 0) continue;
            if (cleaned.Length > MaxNameLength) throw new ValidationException($"An alias is at most {MaxNameLength} characters.");
            if (seen.Add(NameKey(cleaned))) result.Add(cleaned);
        }
        if (enforceLimit && result.Count > MaxListEntries) throw new ValidationException($"At most {MaxListEntries} aliases.");
        return result;
    }

    /// <summary>Company domains a person typed: lower case, without @ or a leading www., distinct. Free-mail domains are refused.</summary>
    public static IReadOnlyList<string> NormalizeDomains(IEnumerable<string>? domains)
    {
        var result = new List<string>();
        foreach (var raw in domains ?? [])
        {
            var domain = (raw ?? "").Trim().TrimStart('@').TrimEnd('.').ToLowerInvariant();
            if (domain.Length == 0) continue;
            if (domain.StartsWith("www.", StringComparison.Ordinal)) domain = domain[4..];
            if (domain.Length > 253 || !domain.Contains('.') || domain.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                || domain.Split('.').Any(label => label.Length == 0 || label.Length > 63))
                throw new ValidationException($"'{raw}' is not a mail domain. Use a domain such as example.edu.");
            if (FreeMailDomains.Contains(domain) || FreeMailDomains.Contains(RegistrableDomain(domain)))
                throw new ValidationException($"{domain} is a free-mail domain; it never belongs to a company.");
            if (!result.Contains(domain)) result.Add(domain);
        }
        if (result.Count > MaxListEntries) throw new ValidationException($"At most {MaxListEntries} domains.");
        return result;
    }

    /// <summary>Splits typed list text (comma, semicolon or line separated) into trimmed entries.</summary>
    public static IReadOnlyList<string> SplitList(string? text) =>
        (text ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Splits stored list text, one entry per line, so an entry may hold a comma ("Ellis, Jordan").</summary>
    public static IReadOnlyList<string> SplitLines(string? text) =>
        (text ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Stored list text, one entry per line; null when empty.</summary>
    public static string? JoinLines(IReadOnlyCollection<string> entries) => entries.Count == 0 ? null : string.Join('\n', entries);

    /// <summary>Keys as <c>|a|b|</c> for a substring match in SQL; null when empty.</summary>
    public static string? KeysOf(IEnumerable<string> entries)
    {
        var keys = entries.Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return keys.Count == 0 ? null : "|" + string.Join('|', keys) + "|";
    }

    /// <summary>Alias keys (folded names) as <c>|a|b|</c>; null when empty.</summary>
    public static string? AliasKeysOf(IEnumerable<string> aliases) => KeysOf(aliases.Select(NameKey));

    private static string Collapse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Trim().Trim('"', '\'').Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }
            if (space && builder.Length > 0) builder.Append(' ');
            space = false;
            builder.Append(c);
        }
        return builder.ToString();
    }

    private static string TitleCase(string word) =>
        word.Length == 0 ? word : char.ToUpper(word[0], CultureInfo.InvariantCulture) + word[1..].ToLowerInvariant();
}
