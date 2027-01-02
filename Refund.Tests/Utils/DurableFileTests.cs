using System.Text;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.Services.Core.Repositories;
using Refund.Utils;

namespace Refund.Tests.Utils;

public sealed class DurableFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("relay-durable-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string PathOf(string name) => Path.Combine(_directory, name);

    private static JsonNode Parse(string text) => JsonNode.Parse(text) ?? throw new InvalidDataException("null");

    [Fact]
    public void WritingKeepsThePreviousVersionAsBackupAndLeavesNoTemporaryFiles()
    {
        string path = PathOf("space.relay");

        DurableFile.Write(path, Encoding.UTF8.GetBytes("""{"v":1}"""), keepBackup: true);
        Assert.False(File.Exists(DurableFile.BackupPath(path)));
        DurableFile.Write(path, Encoding.UTF8.GetBytes("""{"v":2}"""), keepBackup: true);

        Assert.Equal("""{"v":2}""", File.ReadAllText(path));
        Assert.Equal("""{"v":1}""", File.ReadAllText(DurableFile.BackupPath(path)));
        Assert.Equal(["space.relay", "space.relay.bak"],
                     Directory.GetFiles(_directory).Select(Path.GetFileName).Order().ToArray());
    }

    [Theory]
    [InlineData("""{"v":2""")] // cut off mid-write
    [InlineData("")]           // rename kept, data lost
    [InlineData(null)]         // crash between the two renames
    public void AnUnreadableFileIsRestoredFromItsBackup(string? broken)
    {
        string path = PathOf("space.relay");
        File.WriteAllText(DurableFile.BackupPath(path), """{"v":1}""");
        if (broken != null)
            File.WriteAllText(path, broken);

        var value = DurableFile.ReadWithBackup(path, Parse);

        Assert.Equal(1, value["v"]!.GetValue<int>());
        Assert.Equal("""{"v":1}""", File.ReadAllText(path));
        Assert.True(File.Exists(DurableFile.BackupPath(path)));
        var aside = Directory.GetFiles(_directory, "space.relay.unreadable-*");
        if (broken != null)
            Assert.Equal(broken, File.ReadAllText(Assert.Single(aside)));
        else
            Assert.Empty(aside);
    }

    [Fact]
    public void WithoutAReadableBackupTheOriginalErrorSurfaces()
    {
        string path = PathOf("space.relay");
        File.WriteAllText(path, "{broken");
        File.WriteAllText(DurableFile.BackupPath(path), "{also broken");

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => DurableFile.ReadWithBackup(path, Parse));
        Assert.Equal("{broken", File.ReadAllText(path));
    }

    [Fact]
    public void ASpaceCorruptedDuringASaveLoadsFromItsBackup()
    {
        var user = new User { Id = 1 };
        var users = new List<User> { user }.AsReadOnly();
        string projectsPath = PathOf("projects.relay");
        string spacePath = PathOf("space.relay");
        File.WriteAllText(DurableFile.BackupPath(spacePath),
                          new Space { Id = 1, Alias = "Saved", RootDirectory = _directory }.ToJson().ToJsonString());
        File.WriteAllText(spacePath, "{\"Id\": 1, \"Ali");
        var project = new Project { Id = 1, Owner = user }.ToJson();
        project["Spaces"] = new JsonArray(spacePath);
        File.WriteAllText(projectsPath, new JsonObject { ["Projects"] = new JsonArray(project) }.ToJsonString());

        using var repository = new DataRepository(projectsPath);
        repository.LoadAll(users);

        Assert.Equal("Saved", Assert.Single(repository.Projects[0].Spaces).Alias);
    }
}
