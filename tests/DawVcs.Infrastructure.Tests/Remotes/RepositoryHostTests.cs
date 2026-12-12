using DawVcs.Domain.Artifacts;
using DawVcs.Domain.Common;
using DawVcs.Domain.Configuration;
using DawVcs.Domain.Hashing;
using DawVcs.Domain.Remotes;
using DawVcs.Domain.Storage;
using DawVcs.Infrastructure.Remotes.Ssh;

using FluentAssertions;

using Xunit;

namespace DawVcs.Infrastructure.Tests.Remotes;

public sealed class RepositoryHostTests
{
    private static readonly WireRequest Hello = new() { Version = 2, Operation = "hello", Repository = "team/song" };
    private static readonly ContentHash Hash = Blake3ContentHasher.Hash([1, 2, 3]);

    [Theory]
    [InlineData("guest", "team/song", "denied")]
    [InlineData("owner", "team/missing", "denied")]
    [InlineData("owner", "../song", "validation")]
    [InlineData("broken", "team/song", "remote")]
    public async Task DeniedOrInvalidAlias_NeverExposesConfiguration(string principal, string name, string error)
    {
        var host = new Host(principal);
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await RemoteWire.WriteAsync(input, Hello with { Repository = name }, default);
        input.Position = 0;
        (await RemoteProtocolServer.RunAsync(input, output, host, new ReceiverLimits())).Should().Be(8);
        output.Position = 0;
        var reply = await ReplyAsync(output);
        reply.Should().Be(new WireResponse { Version = 2, Error = error });
        host.Opens.Should().Be(error == "validation" ? 0 : 1);
        host.Repository.Should().BeNull();
    }

    [Theory]
    [InlineData(1, "validate")]
    [InlineData(2, "begin")]
    [InlineData(2, "put")]
    [InlineData(2, "publish")]
    public async Task ReadGrant_RestrictsWritableBackend(int version, string operation)
    {
        var host = new Host("reader");
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await RemoteWire.WriteAsync(input, Hello with { Version = version }, default);
        await RemoteWire.WriteAsync(input, new WireRequest { Version = version, Operation = operation, Branch = "main" }, default);
        input.Position = 0;
        (await RemoteProtocolServer.RunAsync(input, output, host, new ReceiverLimits())).Should().Be(8);
        output.Position = 0;
        var hello = await ReplyAsync(output);
        if (version == 2) hello.Capabilities!.Write.Should().BeFalse();
        (await ReplyAsync(output)).Error.Should().Be("denied");
        host.Repository!.Writes.Should().Be(0);
        host.Repository.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task NonFilesystemHost_ServesEnvelopeAndReleasesReadSession()
    {
        var host = new Host("reader");
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await RemoteWire.WriteAsync(input, Hello, default);
        await RemoteWire.WriteAsync(input, new WireRequest { Version = 2, Operation = "get", Hash = Hash.ToString() }, default);
        await RemoteWire.WriteAsync(input, new WireRequest { Version = 2, Operation = "refs" }, default);
        input.Position = 0;
        (await RemoteProtocolServer.RunAsync(input, output, host, new ReceiverLimits { MaxRequests = 8 })).Should().Be(0);
        output.Position = 0;
        (await ReplyAsync(output)).Capabilities!.MaxRequests.Should().Be(8);
        (await ReplyAsync(output)).Length.Should().Be(59);
        var body = new byte[59];
        await output.ReadExactlyAsync(body);
        body.Should().Equal(Repository.Envelope());
        (await ReplyAsync(output)).Refs.Should().BeEmpty();
        host.Opens.Should().Be(1);
        host.Repository!.Disposed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Push_DelegatesPublicationAndReleasesSessionEvenOnEof(bool publish)
    {
        var host = new Host("owner");
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await RemoteWire.WriteAsync(input, Hello, default);
        await RemoteWire.WriteAsync(input, new WireRequest { Version = 2, Operation = "begin", Branch = "main" }, default);
        await RemoteWire.WriteAsync(input, new WireRequest
        {
            Version = 2,
            Operation = "put",
            Hash = Blake3ContentHasher.Hash([4, 5]).ToString(),
            Length = 2,
            Type = 1
        }, default);
        input.Write([4, 5]);
        if (publish)
            await RemoteWire.WriteAsync(input, new WireRequest { Version = 2, Operation = "publish", Tip = Hash.ToString() }, default);
        input.Position = 0;
        (await RemoteProtocolServer.RunAsync(input, output, host, new ReceiverLimits())).Should().Be(0);
        output.Position = 0;
        (await ReplyAsync(output)).Capabilities!.Write.Should().BeTrue();
        var repository = host.Repository!;
        repository.Session!.Received.Should().Equal((byte)4, (byte)5);
        repository.Session.Published.Should().Be(publish);
        repository.Session.Disposed.Should().BeTrue();
        repository.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task TruncatedDownload_ClosesWithoutInjectingErrorIntoBinaryBody()
    {
        var host = new Host("truncated");
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await RemoteWire.WriteAsync(input, Hello, default);
        await RemoteWire.WriteAsync(input, new WireRequest { Version = 2, Operation = "get", Hash = Hash.ToString() }, default);
        input.Position = 0;
        (await RemoteProtocolServer.RunAsync(input, output, host, new ReceiverLimits())).Should().Be(8);
        output.Position = 0;
        await ReplyAsync(output);
        (await ReplyAsync(output)).Length.Should().Be(59);
        (output.Length - output.Position).Should().Be(58);
        host.Repository!.Disposed.Should().BeTrue();
    }

    private sealed class TruncatedStream() : MemoryStream(Repository.Envelope()[..^1])
    {
        public override long Length => 59;
    }

    private static async Task<WireResponse> ReplyAsync(Stream output)
        => await RemoteWire.ReadAsync<WireResponse>(output, default) ?? throw new EndOfStreamException();

    private sealed class Host(string principal) : IRemoteRepositoryHost
    {
        public int Opens { get; private set; }
        public Repository? Repository { get; private set; }

        public Task<RepositoryAccess?> OpenAsync(string repositoryAlias, CancellationToken cancellationToken)
        {
            Opens++;
            if (principal == "broken") throw new IOException("private storage details");
            if (repositoryAlias != "team/song" || principal == "guest") return Task.FromResult<RepositoryAccess?>(null);
            Repository = new Repository(principal == "truncated");
            return Task.FromResult<RepositoryAccess?>(new RepositoryAccess(Repository, principal == "owner"));
        }
    }

    private sealed class Repository(bool truncated) : IRemoteTransport, IRemotePushTransport
    {
        public string RemoteUrl => "memory";
        public bool Disposed { get; private set; }
        public int Writes { get; private set; }
        public Push? Session { get; private set; }

        public Task<RemoteHandshake> HandshakeAsync(CancellationToken cancellationToken)
        {
            var config = new RepositoryConfig(RepositoryId.New(), "Song", new ArtifactPath("song.flp"));
            return Task.FromResult(new RemoteHandshake(1, config.RepositoryId) { Configuration = config });
        }

        public Task<IReadOnlyList<RemoteRef>> ListRefsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteRef>>([]);

        public static byte[] Envelope()
        {
            var bytes = new byte[59];
            new ObjectEnvelopeHeader(ObjectType.Blob, 3, Hash).WriteTo(bytes);
            new byte[] { 1, 2, 3 }.CopyTo(bytes, 56);
            return bytes;
        }

        public Task<Stream?> OpenObjectPayloadStreamAsync(ContentHash hash, CancellationToken cancellationToken)
        {
            if (hash != Hash) return Task.FromResult<Stream?>(null);
            return Task.FromResult<Stream?>(truncated ? new TruncatedStream() : new MemoryStream(Envelope()));
        }

        public Task<bool> ObjectExistsAsync(ContentHash hash, CancellationToken cancellationToken)
            => Task.FromResult(hash == Hash);

        public Task ValidatePushAsync(BranchName branch, CommitId? expectedTip, CancellationToken cancellationToken)
        {
            Writes++;
            return Task.CompletedTask;
        }

        public Task<IRemotePushSession> BeginPushAsync(BranchName branch, CommitId? expectedTip, CancellationToken cancellationToken)
        {
            Writes++;
            Session = new Push();
            return Task.FromResult<IRemotePushSession>(Session);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class Push : IRemotePushSession
    {
        public bool Disposed { get; private set; }
        public bool Published { get; private set; }

        public byte[]? Received { get; private set; }

        public async Task<bool> ReceiveObjectAsync(ObjectEnvelopeHeader header, Stream payload, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await payload.CopyToAsync(buffer, cancellationToken);
            Received = buffer.ToArray();
            Blake3ContentHasher.Hash(Received).Should().Be(header.PayloadHash);
            return true;
        }

        public Task PublishAsync(CommitId newTip, CancellationToken cancellationToken)
        {
            Published = true;
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }
}
