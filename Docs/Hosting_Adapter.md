# Connecting a host to the DAWVC receiver

An independent server in any language can implement [SSH v2](Remote_Protocol_v2.md)
and the [shared v1 transfer rules](Remote_Protocol.md). The following adapter
is for .NET hosts that want to reuse DAWVC's framing and session handling.
The [filesystem receiver](Self_Hosting_SSH.md) uses the same interface.

Run the [host conformance suite](../tests/host-conformance/README.md) against a disposable repository to check the adapter through its wire interface.

## Bind the authenticated user

Create an `IRemoteRepositoryHost` per authenticated connection. Obtain the user
from the trusted SSH service. Bind user and tenant in the host instance. The
only client input to `OpenAsync` is a validated, case-sensitive repository alias.
Resolve that alias within the user's tenant and check read access before opening
storage. Return null for both unknown aliases and denied reads. This produces
`denied` without returning configuration or revealing whether a repository exists.

For example, the following adapter takes a host-defined lookup function that
checks permissions and opens a fresh transport for an authorized reader.

```csharp
using DawVcs.Domain.Remotes;
using DawVcs.Infrastructure.Remotes.Ssh;

sealed class AccountHost(
    string accountId,
    Func<string, string, CancellationToken, Task<RepositoryAccess?>> lookup)
    : IRemoteRepositoryHost
{
    public Task<RepositoryAccess?> OpenAsync(string repositoryAlias, CancellationToken cancellationToken)
        => lookup(accountId, repositoryAlias, cancellationToken);
}
```

Inside the lookup, return `new RepositoryAccess(transport)` for a reader.
Use `new RepositoryAccess(transport, AllowPush: true)` only for an authorized
writer. The receiver enables writes only when that same transport implements
`IRemotePushTransport`. This applies to both v1 and v2. The v2 Write flag
and validate feature reflect the effective grant.

Pass the authenticated channel's binary streams and host-selected limits
to the receiver once per connection.

```csharp
var host = new AccountHost(authenticatedAccountId, lookup);
var limits = new ReceiverLimits { MaxRequests = 5000 };
int status = await RemoteProtocolServer.RunAsync(input, output, host, limits, cancellationToken);
```

The caller owns the streams and host. Close the channel on return. Status 0
means clean EOF and 8 means session failure. Invalid host limits throw before
any frame is read. The same timeout, request and byte bounds apply as for
[serve.json](Self_Hosting_SSH.md). No policy file or directory is required
by this overload.

## Implement storage

| Interface | Host responsibilities |
|---|---|
| `IRemoteTransport` | Return the authorized repository's stable configuration from HandshakeAsync. List branch heads and read published objects. Use a logical RemoteUrl. |
| `IRemotePushTransport` | Check branch policy and expected tip at validation and begin. Serialize competing writers or provide equivalent conditional updates. |
| `IRemotePushSession` | Verify uploads, isolate staged objects, validate the full graph and ancestry, then atomically publish the expected branch. Release resources on disposal. |

A missing download returns null. A present download starts at byte zero of
the full envelope and must expose its exact `Stream.Length`. A non-seekable
object store can wrap its response stream with a length from trusted metadata.
The receiver bounds the transfer and closes on truncation. It disposes each
download stream.

A new upload supplies a header and a bounded payload stream. Verify bytes
against the declared length, type and digest. For an existing hash the receiver
passes `Stream.Null` so the backend can verify the stored object before skipping
transfer. Use `IncomingObjectVerifier` and `PushClosure.ReadAsync` where applicable.
Do not trust an existence check as proof of integrity.

The host owns live permission checks, including revocation and branch-specific
rules. Enforce them in storage operations and again at publication. Throw
`PushRejectedException` for policy refusal. The receiver maps exceptions to
[terminal errors](Remote_Protocol.md#terminal-errors) without exposing backend
messages. Honor cancellation on every operation. The receiver disposes an
active push before its transport on EOF, failure or cancellation. Disposal
must release locks and discard unpublished work without committing it.

See [receiver tests](../tests/DawVcs.Infrastructure.Tests/Remotes/RepositoryHostTests.cs)
for an in-memory test double. It exercises delegation and lifetime, and omits
production persistence and graph validation.
