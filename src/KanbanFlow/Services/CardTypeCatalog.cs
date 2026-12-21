using System.Diagnostics.CodeAnalysis;

namespace KanbanFlow.Services;

/// <summary>
/// The card types a project offers (Bug, Task, or anything else the owner defines) and the one
/// place that reads, validates and matches them. The list lives in <c>Projects.CardTypes</c> as one
/// name per line; null means the project uses <see cref="Defaults"/>.
/// </summary>
/// <remarks>
/// A card stores the type's name, not a reference to the list. Taking a type off the list therefore
/// never changes a card: it keeps its type until someone picks another one, but no other card can
/// be given the removed type.
/// </remarks>
public static class CardTypeCatalog
{
    public const int MaxNameLength = 40;
    public const int MaxTypes = 30;

    /// <summary>The types a project offers until it defines its own.</summary>
    public static readonly IReadOnlyList<string> Defaults = ["Task", "Bug", "Enhancement", "Chore"];

    /// <summary>The types to offer, in the project's order, for the stored <c>Projects.CardTypes</c> value.</summary>
    public static IReadOnlyList<string> Resolve(string? stored)
    {
        var names = SplitLines(stored);
        return names.Length == 0 ? Defaults : names;
    }

    /// <summary>One name per line, as the project settings text box shows and edits it.</summary>
    public static string ToText(string? stored) => string.Join('\n', Resolve(stored));

    /// <summary>Splits the settings text box into names, ignoring blank lines.</summary>
    public static string[] SplitLines(string? text) =>
        (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Validates a project's list and produces the value to store. An empty list, or one equal to
    /// <see cref="Defaults"/>, stores null so the project follows the defaults.
    /// </summary>
    public static bool TryNormalizeList(
        IEnumerable<string?> names, out string? stored, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(names);
        stored = null;
        error = null;

        var result = new List<string>();
        foreach (var raw in names)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name))
                continue;
            if (name.Length > MaxNameLength)
            {
                error = $"Card type '{name}' is too long. Use {MaxNameLength} characters or fewer.";
                return false;
            }
            if (name.Any(char.IsControl))
            {
                error = "Card type names cannot contain line breaks or control characters.";
                return false;
            }
            if (result.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                error = $"Card type '{name}' is listed more than once.";
                return false;
            }
            result.Add(name);
        }

        if (result.Count > MaxTypes)
        {
            error = $"A project can have at most {MaxTypes} card types.";
            return false;
        }

        stored = result.Count == 0 || result.SequenceEqual(Defaults, StringComparer.Ordinal)
            ? null
            : string.Join('\n', result);
        return true;
    }

    /// <summary>
    /// Matches a requested type against the project's list, ignoring case, and returns the list's
    /// spelling. A blank request is valid and means "no type".
    /// </summary>
    public static bool TryMatch(
        string? stored, string? requested, out string? cardType, [NotNullWhen(false)] out string? error)
    {
        cardType = null;
        error = null;
        var name = requested?.Trim();
        if (string.IsNullOrEmpty(name))
            return true;

        var types = Resolve(stored);
        cardType = types.FirstOrDefault(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
        if (cardType is not null)
            return true;

        error = $"Invalid card type '{name}'. This project's card types: {string.Join(", ", types)}.";
        return false;
    }

    /// <summary>
    /// The dropdown's options for a card: the project's types, plus the card's own type when it is
    /// no longer on the list, so opening the card never hides or changes what it holds.
    /// </summary>
    public static IReadOnlyList<string> OptionsFor(string? stored, string? current)
    {
        var types = Resolve(stored);
        return string.IsNullOrWhiteSpace(current) || types.Contains(current, StringComparer.Ordinal)
            ? types
            : [.. types, current];
    }
}
