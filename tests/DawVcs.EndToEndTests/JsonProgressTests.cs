using System.Text.Json;

using FluentAssertions;

using Xunit;

namespace DawVcs.EndToEndTests;

public sealed class JsonProgressTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DAWVC progress ").FullName;
    private string Source => Path.Combine(_root, "private source");
    private string Clone => Path.Combine(_root, "clone");

    public void Dispose() => Directory.Delete(_root, true);

    private static JsonElement Parse(string input)
    {
        using var document = JsonDocument.Parse(input);
        return document.RootElement.Clone();
    }

    private static async Task<(JsonElement Result, JsonElement[] Events)> Run(int expected, params string[] args)
    {
        var (code, output, error) = await CliProcess.CaptureAsync([.. args, "--json", "--progress-json"]);
        code.Should().Be(expected, output);
        var result = Parse(output);
        if (args[0] is not ("doctor" or "fsck"))
            result.GetProperty("exitCode").GetInt32().Should().Be(code);
        var events = error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToArray();
        events.Should().NotBeEmpty();
        error.Should().NotContain("private source").And.NotContain("\u001b");
        foreach (var item in events)
        {
            item.GetProperty("schemaVersion").GetInt32().Should().Be(1);
            item.GetProperty("command").GetString().Should().Be(args[0]);
            item.GetProperty("type").GetString().Should().BeOneOf("progress", "warning");
        }
        events[0].GetProperty("phase").GetString().Should().Be("started");
        events[0].GetProperty("total").ValueKind.Should().Be(JsonValueKind.Null);
        events[^1].GetProperty("phase").GetString().Should().Be(code == 0 ? "completed" : "failed");
        return (result, events);
    }

    private async Task Init()
    {
        Directory.CreateDirectory(Source);
        await File.WriteAllTextAsync(Path.Combine(Source, "song.flp"), "base");
        await Run(0, "init", "--primary", "song.flp", "--dir", Source);
        await Run(0, "commit", "-m", "base", "--dir", Source);
    }

    [Fact]
    public async Task PullFailureDistinguishesPublishedTrackingRefsFromUntouchedWorkspace()
    {
        await Init();
        var (_, events) = await Run(0, "clone", Source, Clone);
        events.Count(e => e.GetProperty("phase").GetString() == "completed").Should().Be(1);
        events.Should().Contain(e => e.GetProperty("phase").GetString() == "transferringObjects"
            && e.GetProperty("bytesProcessed").GetInt64() == 4 && e.GetProperty("totalBytes").GetInt64() == 4
            && e.GetProperty("completed").GetInt64() == 1);

        await File.WriteAllTextAsync(Path.Combine(Source, "song.flp"), "incoming");
        await Run(0, "commit", "-m", "next", "--dir", Source);
        var local = Path.Combine(Clone, "song.flp");
        await File.WriteAllTextAsync(local, "local edits");
        var (failure, failedEvents) = await Run(4, "pull", "--dir", Clone);
        failure.GetProperty("error").GetProperty("code").GetString().Should().Be("DIRTY_WORKSPACE");
        failure.GetProperty("publishedChanges").EnumerateArray().Select(e => e.GetString()).Should().Equal("trackingReferences");
        failure.GetProperty("warnings")[0].GetProperty("code").GetString().Should().Be("CHANGES_PUBLISHED");
        failedEvents[^2].GetProperty("type").GetString().Should().Be("warning");
        (await File.ReadAllTextAsync(local)).Should().Be("local edits");
    }

    [Fact]
    public async Task ProgressIsSampledAndLegacyReportRemainsUnwrapped()
    {
        await Init();
        for (var i = 0; i < 250; i++) await File.WriteAllBytesAsync(Path.Combine(Source, $"{i}.wav"), [1, 2]);
        var (_, events) = await Run(0, "status", "--dir", Source);
        events.Length.Should().BeLessThan(100);
        events.Should().Contain(e => e.GetProperty("phase").GetString() == "hashingFiles"
            && e.GetProperty("bytesProcessed").GetInt64() >= 500);
        var (report, _) = await Run(0, "fsck", "--dir", Source);
        report.GetProperty("repositoryIntegrity").GetProperty("isIntact").GetBoolean().Should().BeTrue();
        report.TryGetProperty("success", out _).Should().BeFalse();
    }

    [Fact]
    public async Task PreviewAndPushDistinguishEstimatedAndConfirmedPublication()
    {
        await Init();
        await Run(0, "init", "--bare", "--from", Source, "--dir", Clone);
        var add = await CliProcess.CaptureAsync("remote", "add", "origin", Clone, "--dir", Source, "--json");
        add.Code.Should().Be(0);
        var (plan, warnings) = await Run(0, "push", "--dry-run", "--dir", Source);
        plan.GetProperty("publishedChanges").GetArrayLength().Should().Be(0);
        warnings[^2].GetProperty("code").GetString().Should().Be("ESTIMATE");
        var (result, events) = await Run(0, "push", "--dir", Source, "--cancel-stdin");
        result.GetProperty("publishedChanges")[0].GetString().Should().Be("remoteBranch");
        result.GetProperty("publicationUncertain").GetBoolean().Should().BeFalse();
        var last = events.Last(e => e.GetProperty("phase").GetString() == "transferringObjects");
        last.GetProperty("bytesProcessed").GetInt64().Should().Be(result.GetProperty("data").GetProperty("bytesTransferred").GetInt64());
        last.GetProperty("completed").GetInt64().Should().Be(last.GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task MissingJsonFlagRejectsMutationBeforeStarting()
    {
        var (code, output, error) = await CliProcess.CaptureAsync("init", "--dir", Source, "--progress-json");
        code.Should().Be(1);
        error.Should().BeEmpty();
        Parse(output).GetProperty("error").GetProperty("recoveryAction").GetString().Should().Be("checkArguments");
        Directory.Exists(Source).Should().BeFalse();
    }
}
