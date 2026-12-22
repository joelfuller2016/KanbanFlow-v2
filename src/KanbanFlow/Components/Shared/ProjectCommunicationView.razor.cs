using System.Text.RegularExpressions;

namespace KanbanFlow.Components.Shared;

public partial class ProjectCommunicationView
{
    // Here and not in the .razor file: with the .NET 10 SDK, the regex generator does not see code
    // that the Razor generator produced, so the method gets no body and the build fails (CS8795).
    [GeneratedRegex("gmail_quote|<blockquote", RegexOptions.IgnoreCase)]
    private static partial Regex QuoteMarkup();
}
