using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

using DawVcs.Infrastructure.Remotes.Ssh;

using FluentAssertions;

using Xunit;

namespace DawVcs.Infrastructure.Tests.Remotes;

public sealed class HostingProtocolV1Tests
{
    // Keep these frames independent of the production DTOs and codec.
    [Theory]
    [InlineData("""{"Version":1,"Operation":"refs"}""", null)]
    [InlineData("""{"Version":1,"Operation":"refs","Repository":null}""", null)]
    [InlineData("""{"Version":1,"Operation":"refs","Repository":"song"}""", "incompatible")]
    [InlineData("""{"Version":2,"Operation":"refs"}""", "incompatible")]
    [InlineData("""{"Version":1,"Operation":"begin","Branch":"main"}""", "denied")]
    [InlineData("""{"Version":1,"Operation":"get","Hash":"bad"}""", "validation")]
    [InlineData("""{"Version":1,"Operation":"capabilities"}""", "remote")]
    public async Task Receiver_BindsAliasAndTerminatesOnError(string request, string? error)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "objects"));
            Directory.CreateDirectory(Path.Combine(root.FullName, "refs", "heads"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "dawvc.yaml"), """
                schemaVersion: 1
                repositoryId: 00000000-0000-4000-8000-000000000001
                projectName: Song
                primaryArtifact: song.flp
                defaultBranch: main
                """);
            var policy = new ServeConfiguration();
            policy.Repositories.Add("song", new HostedRepository { Path = root.FullName });
            using var input = new MemoryStream();
            using var output = new MemoryStream();
            WriteFrame(input, """{"Version":1,"Operation":"hello","Repository":"song"}""");
            WriteFrame(input, request);
            if (error is not null) WriteFrame(input, """{"Version":1,"Operation":"refs"}""");
            input.Position = 0;

            var result = await RemoteProtocolServer.RunAsync(input, output, policy);
            output.Position = 0;

            ReadFrame(output).GetProperty("Configuration").GetString().Should().Contain("projectName: Song");
            var reply = ReadFrame(output);
            result.Should().Be(error is null ? 0 : 8);
            if (error is null) reply.GetProperty("Refs").GetArrayLength().Should().Be(0);
            else reply.GetProperty("Error").GetString().Should().Be(error);
            output.Position.Should().Be(output.Length);
        }
        finally { root.Delete(true); }
    }

    private static void WriteFrame(Stream stream, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, bytes.Length);
        stream.Write(prefix);
        stream.Write(bytes);
    }

    private static JsonElement ReadFrame(Stream stream)
    {
        Span<byte> prefix = stackalloc byte[4];
        stream.ReadExactly(prefix);
        var length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        length.Should().BeInRange(1, 1048576);
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        var frame = JsonSerializer.Deserialize<JsonElement>(bytes);
        frame.GetProperty("Version").GetInt32().Should().Be(1);
        return frame;
    }
}
