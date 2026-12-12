using FluentAssertions;

using Xunit;

namespace DawVcs.EndToEndTests;

public sealed class CliHelpTests
{
    [Theory]
    [InlineData("--help", "dawvc <command> --help", "dawvc serve --help")]
    [InlineData("-h", "Getting started", "compatible DAWVC host")]
    [InlineData("serve --help", "serve --config /etc/dawvc/serve.json", "AllowPush defaults to false")]
    [InlineData("init --help", "init --bare --from ./Song", "without history")]
    [InlineData("clone --help", "clone dawvc://alice@studio/projects/song Song", "clone ./Song ./Song-host --bare")]
    [InlineData("remote --help", "Protocol v2", "explicit v1 incompatible reply")]
    [InlineData("remote add --help", "dawvc://alice@studio:2222/projects/song", "port 22")]
    [InlineData("remote track --help", "--local-branch mix", "Fetch still defaults to origin")]
    [InlineData("remote list --help", "dawvc remote list", "configured remote")]
    [InlineData("remote rm --help", "dawvc remote remove studio", "repository")]
    [InlineData("fetch --help", "fetch studio --dry-run", "Read access")]
    [InlineData("pull --help", "pull --dry-run", "fast-forward")]
    [InlineData("push --help", "push studio main --dry-run", "require write access")]
    [InlineData("merge --help", "merge studio/main --take incoming", "--take local")]
    [InlineData("add --help", "--all", "Files to stage")]
    [InlineData("branch --help", "start-point", "Branch name")]
    [InlineData("fsck --help", "--artifacts", "integrity")]
    public async Task Help_ExplainsUsageWithoutInternalCodesOrEmptyDefaults(string invocation, string first, string second)
    {
        var (code, output) = await CliProcess.RunAsync(invocation.Split(' '));
        code.Should().Be(0, output);
        output.Should().Contain(first).And.Contain(second);
        output.Should().NotMatchRegex(@"\b(?:FR|AC)-[A-Z0-9]").And.NotContain("[]").And.NotContain("[, ]");
    }
}
