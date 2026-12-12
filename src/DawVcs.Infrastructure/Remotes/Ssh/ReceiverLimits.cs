using DawVcs.Domain.Remotes;

namespace DawVcs.Infrastructure.Remotes.Ssh;

/// <summary>Host-selected bounds for one receiver connection, including hello.</summary>
public record ReceiverLimits
{
    public int SessionTimeoutSeconds { get; init; } = 600;
    public int MaxRequests { get; init; } = 100_000;
    public long MaxObjectBytes { get; init; } = RemoteWire.MaxObjectBytes;
    public long MaxTransferBytes { get; init; } = 32L * 1024 * 1024 * 1024;

    internal void Validate()
    {
        if (SessionTimeoutSeconds is < 5 or > 3600 || MaxRequests is < 1 or > 2_000_000 ||
            MaxObjectBytes is < 1 or > RemoteWire.MaxObjectBytes || MaxTransferBytes < MaxObjectBytes)
            throw new RemoteException("Invalid host policy limits.");
    }
}
