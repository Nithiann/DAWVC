using DawVcs.Domain.Remotes;

namespace DawVcs.Infrastructure.Remotes.Ssh;

/// <summary>Reference adapter for an SSH account's trusted alias map.</summary>
public sealed class FileSystemRepositoryHost(ServeConfiguration configuration) : IRemoteRepositoryHost
{
    public Task<RepositoryAccess?> OpenAsync(string repositoryAlias, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!configuration.Repositories.TryGetValue(repositoryAlias, out var hosted))
            return Task.FromResult<RepositoryAccess?>(null);

        FileSystemRemoteTransport.GuardWritablePath(hosted.Path);
        FileSystemRemoteTransport.GuardWritablePath(Path.Combine(hosted.Path, "dawvc.yaml"));
        return Task.FromResult<RepositoryAccess?>(new RepositoryAccess(
            new FileSystemRemoteTransport(hosted.Path), hosted.AllowPush));
    }
}

public static partial class RemoteProtocolServer
{
    // Preserve the original entry point for callers using serve.json.
    public static Task<int> RunAsync(Stream input, Stream output, ServeConfiguration policy, CancellationToken cancellationToken = default)
        => RunAsync(input, output, new FileSystemRepositoryHost(policy), policy, cancellationToken);
}
