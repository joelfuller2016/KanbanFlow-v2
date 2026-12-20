using System.Text.Json;
using System.Text.Json.Serialization;

namespace KanbanFlow.Services.Exports;

public sealed record SystemMapData
{
    [JsonPropertyName("statusMeta")]
    public Dictionary<string, SystemMapStatusMeta> StatusMeta { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("edgeStyle")]
    public Dictionary<string, SystemMapEdgeStyle> EdgeStyle { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("nodeW")]
    public double NodeW { get; init; } = 244;

    [JsonPropertyName("nodeH")]
    public double NodeH { get; init; } = 66;

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("defaultViewSlug")]
    public string? DefaultViewSlug { get; init; }

    [JsonPropertyName("viewOrder")]
    public List<SystemMapView> ViewOrder { get; init; } = [];

    [JsonPropertyName("views")]
    public Dictionary<string, SystemMapView> Views { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record SystemMapStatusMeta(
    [property: JsonPropertyName("bg")] string? Bg,
    [property: JsonPropertyName("fg")] string? Fg);

public sealed record SystemMapEdgeStyle(
    [property: JsonPropertyName("color")] string? Color,
    [property: JsonPropertyName("dash")] string? Dash,
    [property: JsonPropertyName("label")] string? Label);

public sealed record SystemMapView
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("tabLabel")]
    public string? TabLabel { get; init; }

    [JsonPropertyName("viewKind")]
    public string? ViewKind { get; init; }

    [JsonPropertyName("hintText")]
    public string? HintText { get; init; }

    [JsonPropertyName("edgeFlow")]
    public string? EdgeFlow { get; init; }

    [JsonPropertyName("showEdgeLabels")]
    public bool ShowEdgeLabels { get; init; }

    [JsonPropertyName("worldW")]
    public double WorldW { get; init; } = 1436;

    [JsonPropertyName("worldH")]
    public double WorldH { get; init; } = 900;

    [JsonPropertyName("zones")]
    public List<SystemMapZone> Zones { get; init; } = [];

    [JsonPropertyName("highlights")]
    [JsonConverter(typeof(LenientHighlightListConverter))]
    public List<SystemMapHighlight> Highlights { get; init; } = [];

    [JsonPropertyName("nodes")]
    public List<SystemMapNode> Nodes { get; init; } = [];

    [JsonPropertyName("edges")]
    public List<SystemMapEdge> Edges { get; init; } = [];
}

public sealed record SystemMapZone(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("w")] double W,
    [property: JsonPropertyName("h")] double H,
    [property: JsonPropertyName("accent")] string? Accent,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("sub")] string? Sub,
    [property: JsonPropertyName("executiveTitle")] string? ExecutiveTitle = null,
    [property: JsonPropertyName("executiveSub")] string? ExecutiveSub = null,
    [property: JsonPropertyName("extra")] JsonElement? Extra = null);

public sealed record SystemMapHighlight(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("color")] string? Color,
    [property: JsonPropertyName("fillOpacity")] double? FillOpacity,
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("badgeX")] double? BadgeX,
    [property: JsonPropertyName("badgeY")] double? BadgeY,
    [property: JsonPropertyName("badgeW")] double? BadgeW,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("x")] double? X,
    [property: JsonPropertyName("y")] double? Y,
    [property: JsonPropertyName("w")] double? W,
    [property: JsonPropertyName("h")] double? H,
    [property: JsonPropertyName("executiveLabel")] string? ExecutiveLabel = null);

public sealed record SystemMapNode(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("zone")] string? Zone,
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("sub")] string? Sub,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("executiveTitle")] string? ExecutiveTitle = null,
    [property: JsonPropertyName("executiveSub")] string? ExecutiveSub = null,
    [property: JsonPropertyName("executiveRole")] string? ExecutiveRole = null,
    [property: JsonPropertyName("executiveSummary")] string? ExecutiveSummary = null,
    [property: JsonPropertyName("extra")] JsonElement? Extra = null);

public sealed record SystemMapEdge(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("route")] string? Route);

public sealed record SystemMapAvailability(
    bool Available,
    string? ResolvedPath,
    int MainDiagramNodes,
    int DbMigrationNodes,
    string? SourceKind = null,
    string? SourceDisplay = null,
    string? DiagnosticError = null,
    string? MainDiagramViewKey = null,
    string? MainDiagramTitle = null,
    string? SecondaryDiagramViewKey = null,
    string? SecondaryDiagramTitle = null);

public sealed record SystemMapExportViewSelection(
    string? MainViewKey,
    string? MainViewTitle,
    string? MainViewHint,
    int MainNodeCount,
    string? SecondaryViewKey,
    string? SecondaryViewTitle,
    string? SecondaryViewHint,
    int SecondaryNodeCount);

/// <summary>
/// Tolerates non-array or null highlight entries (for example from external Studio bundles) without failing map load.
/// </summary>
internal sealed class LenientHighlightListConverter : JsonConverter<List<SystemMapHighlight>>
{
    public override bool HandleNull => true;

    public override List<SystemMapHighlight> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return [];

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return [];
        }

        var list = new List<SystemMapHighlight>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
                break;

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            var item = JsonSerializer.Deserialize<SystemMapHighlight>(ref reader, options);
            if (item is not null)
                list.Add(item);
        }

        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<SystemMapHighlight> value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}
