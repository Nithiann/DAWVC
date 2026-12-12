using DawVcs.Domain.Remotes;

namespace DawVcs.Infrastructure.Remotes.Ssh;

internal sealed record WireCapabilities
{
    public required int[] Versions { get; init; }
    public required bool Read { get; init; }
    public required bool Write { get; init; }
    public required long MaxObjectBytes { get; init; }
    public required long MaxTransferBytes { get; init; }
    public required int MaxRequests { get; init; }
    public required int SessionTimeoutSeconds { get; init; }
    public required string[] Features { get; init; }

    public static WireCapabilities Advertise(ServeConfiguration policy, HostedRepository repository) => new()
    {
        Versions = [2, 1],
        Read = true,
        Write = repository.AllowPush,
        MaxObjectBytes = policy.MaxObjectBytes,
        MaxTransferBytes = policy.MaxTransferBytes,
        MaxRequests = policy.MaxRequests,
        SessionTimeoutSeconds = policy.SessionTimeoutSeconds,
        Features = repository.AllowPush ? ["validate"] : []
    };

    public RemoteCapabilities Negotiate()
    {
        if (Versions is null || !Versions.Contains(2) || Versions.Any(v => v < 1) ||
            Versions.Distinct().Count() != Versions.Length || Features is null ||
            Features.Any(string.IsNullOrWhiteSpace) || Features.Distinct(StringComparer.Ordinal).Count() != Features.Length ||
            MaxObjectBytes is < 1 or > RemoteWire.MaxObjectBytes || MaxTransferBytes < 1 ||
            MaxRequests < 1 || SessionTimeoutSeconds < 1)
            throw new IncompatibleRemoteRepositoryException("Invalid SSH v2 capability advertisement.");
        if (!Read) throw new PushRejectedException("SSH host does not grant repository read access.");
        return new RemoteCapabilities(Read, Write, MaxObjectBytes, MaxTransferBytes, MaxRequests,
            SessionTimeoutSeconds, Features.Contains("validate", StringComparer.Ordinal));
    }
}

// One per SSH connection. Access is serialized by the transport gate.
internal sealed class SessionBudget(RemoteCapabilities capabilities)
{
    private int _requests = 1; // hello
    private long _remaining = capabilities.MaxTransferBytes;

    public void CheckRequest(WireRequest request)
    {
        if (request.Operation is "validate" or "begin" or "put" or "publish" && !capabilities.CanWrite)
            throw new PushRejectedException("SSH host advertises read-only access. Push requires write access.");
        if (request.Operation == "validate" && !capabilities.SupportsValidation)
            throw new IncompatibleRemoteRepositoryException("SSH host lacks the required 'validate' push feature.");
        if (request.Operation == "put" && request.Length > capabilities.MaxObjectBytes)
            throw new PushRejectedException("Upload exceeds the SSH host object size limit.");
        if (_requests >= capabilities.MaxRequests)
            throw new RemoteException("SSH host request limit reached.");
        _requests++;
    }

    public void Charge(long bytes)
    {
        if (bytes > _remaining) throw new RemoteException("SSH host transfer byte limit exceeded.");
        _remaining -= bytes;
    }
}
