using System.Text.RegularExpressions;

namespace KanbanFlow.Tests;

/// <summary>
/// A source generator does not see the C# that the Razor generator makes from a <c>.razor</c> file
/// when the .NET 10 SDK builds the app, so a <c>[GeneratedRegex]</c> or <c>[LoggerMessage]</c> method
/// declared there gets no body and the build fails with CS8795. The .NET 11 SDK does build it, which
/// hides the mistake from anyone who has that SDK installed. Such members belong in a <c>.razor.cs</c> file.
/// </summary>
public partial class RazorSourceGeneratorTests
{
    [Fact]
    public void RazorFiles_DeclareNoSourceGeneratedMembers()
    {
        var root = RepositorySource.Root();
        var razorFiles = Directory.GetFiles(Path.Combine(root, "src", "KanbanFlow", "Components"), "*.razor", SearchOption.AllDirectories);
        Assert.NotEmpty(razorFiles);

        var offenders = razorFiles
            .Where(file => GeneratedMember().IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(root, file));

        Assert.Empty(offenders);
    }

    [GeneratedRegex(@"\b(GeneratedRegex|LoggerMessage|LibraryImport|JsonSerializable)(Attribute)?\s*\(")]
    private static partial Regex GeneratedMember();
}
