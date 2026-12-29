using System.Text.Json.Nodes;

namespace Refund.DataModel;

/// <summary>A connection between two sub-jobs of a factory definition, as "SubJobId.PortName" references.</summary>
public readonly record struct FactoryEdge(string Source, string Target, ClassSelection ClassSelection = null)
{
    public JsonNode ToJson()
    {
        var node = new JsonObject
        {
            ["Source"] = Source,
            ["Target"] = Target
        };
        if (ClassSelection != null)
            node["ClassSelection"] = ClassSelection.ToJson();
        return node;
    }

    public static FactoryEdge FromJson(JsonNode node) => new(
        node["Source"]?.GetValue<string>() ?? "",
        node["Target"]?.GetValue<string>() ?? "",
        ClassSelection.FromJson(node["ClassSelection"])
    );
}

/// <summary>
/// A connection between a factory sub-job and a job outside the factory. The class selection
/// applies when the external job is the source.
/// </summary>
public readonly record struct FactoryExternalEdge(
    int SubJobId,
    string SubJobPort,
    int ExternalJobId,
    string ExternalPort,
    ClassSelection ClassSelection = null)
{
    public JsonNode ToJson()
    {
        var node = new JsonObject
        {
            ["SubJobId"] = SubJobId,
            ["SubJobPort"] = SubJobPort,
            ["ExternalJobId"] = ExternalJobId,
            ["ExternalPort"] = ExternalPort
        };
        if (ClassSelection != null)
            node["ClassSelection"] = ClassSelection.ToJson();
        return node;
    }

    public static FactoryExternalEdge FromJson(JsonNode node) => new(
        node["SubJobId"]?.GetValue<int>() ?? 0,
        node["SubJobPort"]?.GetValue<string>() ?? "",
        node["ExternalJobId"]?.GetValue<int>() ?? 0,
        node["ExternalPort"]?.GetValue<string>() ?? "",
        ClassSelection.FromJson(node["ClassSelection"])
    );
}
