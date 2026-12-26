using System.Text.Json;

using FluentAssertions;

using Xunit;

namespace DawVcs.EndToEndTests;

public sealed class JsonContractTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DAWVC café [音] ").FullName;
    private const string Song = "Mix [音] 1.flp";
    private string Repo => Path.Combine(_root, "project");

    public void Dispose() => Directory.Delete(_root, true);

    private static async Task<JsonElement> Run(int expected, string command, params string[] args)
    {
        var (exit, output, error) = await CliProcess.CaptureAsync([.. command.Split(' '), .. args, "--json"]);
        error.Should().BeEmpty();
        output.TrimEnd().Should().NotContain("\n").And.NotContain("\u001b");
        using var doc = JsonDocument.Parse(output);
        var root = doc.RootElement;
        exit.Should().Be(expected, output);
        root.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        root.GetProperty("command").GetString().Should().Be(command == "remote rm" ? "remote remove" : command);
        root.GetProperty("exitCode").GetInt32().Should().Be(exit);
        root.GetProperty("success").GetBoolean().Should().Be(exit == 0);
        root.GetProperty(exit == 0 ? "error" : "data").ValueKind.Should().Be(JsonValueKind.Null);
        return root.GetProperty(exit == 0 ? "data" : "error").Clone();
    }

    private Task<JsonElement> Success(string command, params string[] args) =>
        Run(0, command, [.. args, "--dir", Repo]);

    private async Task Init()
    {
        Directory.CreateDirectory(Repo);
        await File.WriteAllTextAsync(Path.Combine(Repo, Song), "synthetic");
        var init = await Success("init", "--primary", Song);
        init.GetProperty("primaryArtifact").GetString().Should().Be(Song);
    }

    [Fact]
    public async Task HistoryAndBranchesPreserveIdsAndRejectDirtySwitch()
    {
        await Init();
        (await Success("status")).GetProperty("headCommit").ValueKind.Should().Be(JsonValueKind.Null);
        (await Success("log")).GetProperty("entries").GetArrayLength().Should().Be(0);
        (await Success("add", "-A")).GetProperty("stagedPaths").GetArrayLength().Should().Be(1);
        const string message = "音 🎧 [bold] \"take\"";
        var commit = await Success("commit", "-m", message);
        var entry = (await Success("log", "-n", "1")).GetProperty("entries")[0];
        entry.GetProperty("message").GetString().Should().Be(message);
        entry.GetProperty("timestamp").GetDateTimeOffset().Should().NotBe(default);
        foreach (var key in new[] { "commitId", "snapshotId" })
        {
            var id = commit.GetProperty(key).GetString();
            id.Should().HaveLength(64);
            entry.GetProperty(key).GetString().Should().Be(id);
        }

        await Success("branch", "mix");
        (await Success("branch")).GetProperty("branches").GetArrayLength().Should().Be(2);
        await Success("switch", "mix");
        (await Success("status")).GetProperty("isClean").GetBoolean().Should().BeTrue();
        await File.AppendAllTextAsync(Path.Combine(Repo, Song), "changed");
        var failure = await Run(7, "switch", "main", "--dir", Repo);
        failure.GetProperty("code").GetString().Should().Be("DIRTY_WORKSPACE");
        var status = await Success("status");
        status.GetProperty("modified")[0].GetProperty("sizeBytes").GetInt64().Should().Be(16);
        var human = await CliProcess.RunAsync("status", "--dir", Repo);
        human.Output.Should().Contain("On branch").And.NotContain("schemaVersion");
    }

    [Fact]
    public async Task RemoteLifecycleIncludesPreviewsAndOmitsLocations()
    {
        await Init();
        await Success("commit", "-m", "base");
        var host = Path.Combine(_root, "private-host");
        await Run(0, "init", "--bare", "--from", Repo, "--dir", host);
        (await Success("remote")).GetProperty("remotes").GetArrayLength().Should().Be(0);
        await Success("remote add", "origin", host);
        (await Success("remote list")).GetRawText().Should().NotContain("private-host");
        await Success("remote track", "origin", "main");
        var preview = await Success("push", "origin", "main", "--dry-run");
        preview.GetProperty("bytesTransferred").GetInt64().Should().BePositive();
        preview.GetProperty("isDryRun").GetBoolean().Should().BeTrue();
        await Success("push", "origin", "main");
        var clone = Path.Combine(_root, "clone");
        await Run(0, "clone", host, clone);
        foreach (var command in new[] { "fetch", "pull" })
        {
            var plan = await Run(0, command, "origin", "main", "--dry-run", "--dir", clone);
            plan.GetProperty("isDryRun").GetBoolean().Should().BeTrue();
            await Run(0, command, "origin", "main", "--dir", clone);
        }
        await Success("remote rm", "origin");
    }

    [Theory]
    [InlineData("log", "--limit", "oops")]
    [InlineData("status", "--unknown", "secret")]
    [InlineData("init", "--from", "dawvc://user:secret@host/path", 7)]
    public async Task InvalidArgumentsAreSafe(string command, string option, string value, int exit = 1)
    {
        var error = await Run(exit, command, option, value);
        error.GetProperty("code").GetString().Should().Be("INVALID_ARGUMENT");
        error.GetRawText().Should().NotContain("secret");
    }

    [Fact]
    public async Task MissingValuesCannotConsumeJsonAndMutateTheRepository()
    {
        await Init();
        var error = await Run(1, "commit", "--dir", Repo, "-m");
        error.GetProperty("code").GetString().Should().Be("INVALID_ARGUMENT");
        (await Success("log")).GetProperty("entries").GetArrayLength().Should().Be(0);
        var outside = await Run(1, "status", "--dir", _root);
        outside.GetProperty("code").GetString().Should().Be("NOT_A_REPOSITORY");
        Directory.Exists(Path.Combine(_root, ".dawvc")).Should().BeFalse();
    }

    [Fact]
    public async Task ScanRecoveryAndExternalCheckoutReturnStructuredResults()
    {
        await Init();
        (await Success("scan")).GetProperty("artifact").GetString().Should().Be(Song);
        var binding = await Success("bind", "sample", Path.Combine(_root, "private.wav"));
        binding.GetProperty("status").GetString().Should().Be("Missing");
        binding.GetRawText().Should().NotContain("private.wav");
        (await Success("recover")).GetProperty("pending").GetArrayLength().Should().Be(0);
        await Success("commit", "-m", "base");
        (await Success("commit", "-m", "repeat")).GetProperty("created").GetBoolean().Should().BeFalse();
        var result = await Success("checkout", "main", "--restore-to", Path.Combine(_root, "restore"));
        result.GetProperty("restoredFiles")[0].GetString().Should().Be(Song);
    }

    [Fact]
    public async Task DiagnosticReportsRemainUnwrapped()
    {
        await Init();
        await Success("commit", "-m", "base");
        foreach (var command in new[] { "doctor", "fsck" })
        {
            var result = await CliProcess.CaptureAsync(command, "--json", "--dir", Repo);
            using var doc = JsonDocument.Parse(result.Output);
            doc.RootElement.TryGetProperty("success", out _).Should().BeFalse();
            doc.RootElement.GetProperty(command == "doctor" ? "artifactHealth" : "repositoryIntegrity");
            if (command == "fsck") result.Code.Should().Be(0);
            else result.Code.Should().BeOneOf(0, 6);
        }
    }
}
