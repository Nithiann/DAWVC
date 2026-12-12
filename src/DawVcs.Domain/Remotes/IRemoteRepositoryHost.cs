namespace DawVcs.Domain.Remotes;

/// <summary>A host bound to an authenticated principal by the caller, outside the wire protocol.</summary>
public interface IRemoteRepositoryHost
{
    /// <summary>
    /// Resolve a validated logical alias and authorize reads. Return null for unknown or
    /// forbidden repositories. Ownership of the returned transport passes to the receiver.
    /// </summary>
    Task<RepositoryAccess?> OpenAsync(string repositoryAlias, CancellationToken cancellationToken);
}

/// <summary>One connection's read grant. Writing requires both permission and push support.</summary>
public sealed record RepositoryAccess(IRemoteTransport Transport, bool AllowPush = false)
{
    public IRemotePushTransport? Writer => AllowPush ? Transport as IRemotePushTransport : null;
}
