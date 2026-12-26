using System.Text.Json;
using System.Text.Json.Serialization;

using DawVcs.Domain.Remotes;

namespace DawVcs.Infrastructure.Remotes.Ssh;

public sealed record HostedRepository
{
    public string Path { get; init; } = "";
    public bool AllowPush { get; init; }
}

/// <summary>Host-owned policy, selected by the SSH account or forced command, never by the client.</summary>
public sealed record ServeConfiguration : ReceiverLimits
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 8 };
    public Dictionary<string, HostedRepository> Repositories { get; init; } = new(StringComparer.Ordinal);
    public static string DefaultPath => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "dawvc", "serve.json");

    public static ServeConfiguration Load(string path)
    {
        if (new FileInfo(path).Length > 256 * 1024) throw new RemoteException("Host policy exceeds the supported size.");
        var config = JsonSerializer.Deserialize<ServeConfiguration>(File.ReadAllBytes(path), JsonOptions)
            ?? throw new RemoteException("Host policy is empty.");
        config.Validate();
        if (config.Repositories is null || config.Repositories.Count > 1024)
            throw new RemoteException("Invalid host policy limits.");
        foreach (var entry in config.Repositories)
        {
            _ = DawVcsAddress.Parse("dawvc://policy/" + entry.Key);
            if (entry.Value is null || !System.IO.Path.IsPathFullyQualified(entry.Value.Path))
                throw new RemoteException("Hosted repository paths must be absolute.");
        }
        return config;
    }
}
