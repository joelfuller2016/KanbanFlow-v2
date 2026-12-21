using System.Text.RegularExpressions;
using KanbanFlow.Components.Shared;
using KanbanFlow.Services;
using KanbanFlow.Services.Files;
using KanbanFlow.Services.Mail;
using KanbanFlow.Tests.Files;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests.Mail;

/// <summary>
/// KF-40: what the Communication view's reader shows about a link's reason, rendered on the server. The rest of the
/// view runs in the browser and is covered by scripts/project-communication-view.browser.mjs.
/// </summary>
public sealed class ProjectCommunicationViewComponentTests
{
    private const string Reason = "Mentions the autoload rules.";

    [Fact]
    public async Task AnAiSuggestion_ShowsHowSureTheAiIs_NextToItsReason()
    {
        using var kit = new MailTestKit();

        var html = await RenderLinkedEmailAsync(kit, "Ai", "Suggested", 0.99);

        Assert.Equal(Reason, TextOf(html, "comms-link-evidence"));
        Assert.Equal("The AI is 99% sure.", TextOf(html, "comms-link-confidence"));
    }

    [Theory]
    [InlineData("Rule", "Suggested", 0.99)]
    [InlineData("Thread", "Suggested", 0.99)]
    [InlineData("Tie", "Suggested", 0.99)]
    [InlineData("User", "Suggested", 0.99)]
    [InlineData("User", "Verified", 0.99)] // a suggestion a person verified: its confidence is still stored
    [InlineData("Ai", "Verified", 0.99)] // no longer a suggestion
    [InlineData("Ai", "Suggested", null)]
    public async Task AnyOtherLink_ShowsItsReason_AndNoConfidence(string source, string state, double? confidence)
    {
        using var kit = new MailTestKit();

        var html = await RenderLinkedEmailAsync(kit, source, state, confidence);

        Assert.Equal(Reason, TextOf(html, "comms-link-evidence"));
        Assert.Null(TextOf(html, "comms-link-confidence"));
    }

    /// <summary>The text of the element with this test id, or null when the page has none.</summary>
    private static string? TextOf(string html, string testId) =>
        Regex.Match(html, $"data-testid=\"{testId}\"[^>]*>([^<]*)<") is { Success: true } element ? element.Groups[1].Value : null;

    /// <summary>The reader's HTML for an email linked to the project as given.</summary>
    private static async Task<string> RenderLinkedEmailAsync(MailTestKit kit, string source, string state, double? confidence)
    {
        var project = await kit.CreateProjectAsync();
        var account = await kit.CreateAccountAsync("projects@example.com");
        await kit.AddBindingAsync(project, account);
        var email = await kit.ImportAsync(account, SampleMail.Build("jordan.ellis@example.edu", "projects@example.com", "Autoload rules"));
        var links = new MailLinkService(kit.Db, TimeProvider.System);
        await links.SetLinkAsync(project, new MailLinkInput(MessageId: email.MessageId, State: state, Source: source, Confidence: confidence, Evidence: Reason), "test");

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMailQueryService>(kit.Queries)
            .AddSingleton<IMailLinkService>(links)
            .AddSingleton<IMailAccountService>(kit.Accounts)
            .AddSingleton<IMailDirectoryService>(kit.Directory)
            .AddSingleton<IMailAiService>(new MailAiService(kit.Db, new FakeLlmClient(), links, kit.Queries, kit.Matcher, MailAiOptions.Default,
                TimeProvider.System, NullLogger<MailAiService>.Instance))
            .AddSingleton<IFileViewerService>(new FileViewerService([], new RecordingOfficePdfConverter(available: false), new MarkdownRenderer(),
                new FileViewerOptions(kit.Root)))
            .AddSingleton<IJSRuntime, UnusedJsRuntime>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<ProjectCommunicationView>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(ProjectCommunicationView.ProjectId)] = project,
                [nameof(ProjectCommunicationView.InitialMessageId)] = email.MessageId
            }));
            return output.ToHtmlString();
        });
    }

    /// <summary>Test double: static rendering never runs OnAfterRender, so no JS call is made.</summary>
    private sealed class UnusedJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new InvalidOperationException($"Unexpected JS call {identifier}.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            throw new InvalidOperationException($"Unexpected JS call {identifier}.");
    }
}
