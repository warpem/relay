using Refund.Utils;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Refund.DataModel;

namespace Refund.JobExecution;

public sealed class JsonExecutionStateStore : IExecutionStateStore
{
    private const int FormatVersion = 2;

    private readonly string _path;
    private readonly JsonSerializerOptions _options = new() { WriteIndented = true };
    private string _lastDocument;

    public JsonExecutionStateStore(string path)
    {
        _path = path;
    }

    public async Task<ExecutionCoordinatorSnapshot> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return null;

        string json = await File.ReadAllTextAsync(_path, cancellationToken);
        var node = JsonNode.Parse(json)?.AsObject()
                   ?? throw new InvalidDataException($"Execution state in {_path} is empty.");

        int version = node["Version"]?.GetValue<int>() ?? 0;
        if (version == 1)
            TranslateVersion1(node);
        else if (version != FormatVersion)
            throw new InvalidDataException(
                $"Execution state version {version} is not supported by this Relay version.");

        var document = node.Deserialize<ExecutionStateDocument>(_options);
        _lastDocument = json;
        return document.Coordinator;
    }

    // Version 1 kept one worker group per attempt and that group's queue configuration on the attempt. The group
    // becomes the single pool's group, with the minimum and per-worker share that version applied implicitly.
    private static void TranslateVersion1(JsonObject document)
    {
        foreach (var attempt in document["Coordinator"]?["Attempts"]?.AsArray() ?? new JsonArray())
        {
            var item = attempt!.AsObject();
            var group = item["WorkerGroup"]?.AsObject();
            var configuration = item["WorkerBackendConfiguration"]?.GetValue<string>();
            item.Remove("WorkerGroup");
            item.Remove("WorkerBackendConfiguration");

            var groups = new JsonArray();
            if (group != null)
            {
                int desired = group["DesiredCount"]?.GetValue<int>() ?? 0;
                int peak = Math.Max(group["PeakDesiredCount"]?.GetValue<int>() ?? 0, desired);
                int limit = group["SubmissionLimit"]?.GetValue<int>() ?? 0;
                group["Name"] = WorkerGroupDefinition.SinglePoolName;
                group["BackendConfiguration"] = configuration;
                group["MinimumSize"] = 1;
                group["SubmissionsPerWorker"] = limit / Math.Max(1, peak);
                groups.Add(group);
            }
            item["WorkerGroups"] = groups;
        }
        document["Version"] = FormatVersion;
    }

    public Task SaveAsync(
        ExecutionCoordinatorSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(
            new ExecutionStateDocument(FormatVersion, snapshot), _options);
        if (json == _lastDocument)
            return Task.CompletedTask;

        cancellationToken.ThrowIfCancellationRequested();
        DurableFile.Write(_path, Encoding.UTF8.GetBytes(json));
        _lastDocument = json;
        return Task.CompletedTask;
    }

    private sealed record ExecutionStateDocument(
        int Version,
        ExecutionCoordinatorSnapshot Coordinator);
}
