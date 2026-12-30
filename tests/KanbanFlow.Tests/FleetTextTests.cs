using System.Text;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class FleetTextTests
{
    [Fact]
    public void RepairTurnsCommonMojibakeBackIntoPunctuation()
    {
        Assert.Equal("A–H", FleetText.Repair("AΓÇôH"));
        Assert.Equal("A—H", FleetText.Repair("AΓÇöH"));
        Assert.Equal("it’s", FleetText.Repair("itΓÇÖs"));
        Assert.Equal("A–H", FleetText.Repair("Aâ€“H"));
        Assert.Equal("A–H", FleetText.Repair("A–H"));
        Assert.Null(FleetText.Repair(null));
    }

    [Fact]
    public void DecodeUtf8KeepsAnEnDash()
    {
        var bytes = Encoding.UTF8.GetBytes("A–H");
        Assert.Equal("A–H", FleetText.DecodeUtf8(bytes));
        Assert.Equal(new byte[] { 0x41, 0xE2, 0x80, 0x93, 0x48 }, bytes);
    }

    [Fact]
    public void StripTagsRemovesMarkupFromPreviewTitles()
    {
        Assert.Equal("codex-5", FleetText.StripTags("<article>codex-5</article>"));
        Assert.Equal("", FleetText.StripTags("</article>"));
        Assert.Equal("fix/paylocity", FleetText.StripTags("fix/paylocity"));
    }
}
