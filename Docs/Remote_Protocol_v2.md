# DAWVC SSH hosting protocol v2

**Normative specification · HOST-COMPAT-02 · revision 2.0**

See the [host compatibility policy](Host_Compatibility.md) for supported combinations and testing requirements.

Version 2 adds a repository-specific capability advertisement to hello.
The [v1 specification](Remote_Protocol.md) continues to define SSH, framing,
repository identity, refs, binary transfers, closure checks, atomic publication
and errors. The following rules replace its version and hello requirements.
No repository, object or SSH command changes are required.

Hosts embedding the .NET receiver can use the [host adapter guide](Hosting_Adapter.md).

The [host conformance suite](../tests/host-conformance/README.md) includes fixed test vectors and expected results for both versions.

## Selecting a version

The client offers one exact version per connection, highest preference first.
The CLI starts with this frame (length prefix omitted in all examples).

```json
{"Version":2,"Operation":"hello","Repository":"projects/song"}
```

A host supporting v2 pins Version 2 before checking the alias. Every subsequent
request and response, including errors and put acknowledgements, MUST use 2.
Changing versions terminates the session with `incompatible` in the pinned
version. A v1 hello retains v1 semantics. Omit the Capabilities key entirely
on v1 connections because legacy parsers reject unknown fields.

A v1-only receiver can answer the initial offer with
`{"Version":1,"Error":"incompatible"}` and close. Only this rejection
(with other fields absent or at v1 defaults) allows the CLI to retry once
on a fresh authenticated SSH connection using v1. The original command
deadline covers both attempts. A v2 incompatibility, denial, missing
capabilities, malformed reply, timeout or disconnect MUST NOT trigger retry.
If neither version succeeds, fail the operation. Never replay a write.
The legacy handshake exposes no permissions or budgets. Rely on v1 server
checks and errors for those sessions.

## Successful v2 hello

```json
{
  "Version": 2,
  "Configuration": "schemaVersion: 1\nrepositoryId: 00000000-0000-4000-8000-000000000001\nprojectName: Song\nprimaryArtifact: song.flp\ndefaultBranch: main\n",
  "Capabilities": {
    "Versions": [2, 1],
    "Read": true,
    "Write": true,
    "MaxObjectBytes": 8589934592,
    "MaxTransferBytes": 34359738368,
    "MaxRequests": 100000,
    "SessionTimeoutSeconds": 600,
    "Features": ["validate"]
  }
}
```

All capability fields are mandatory and case-sensitive. Capabilities appears
only on successful v2 hello. Reject missing or malformed offers. Unknown
object keys remain invalid. Extend optional behavior through Features.

| Field | Contract |
|---|---|
| Versions | Distinct positive signed 32-bit integers including the selected version. Order has no effect. A v2-only host sends [2]. |
| Read | Boolean. The host must authorize reads before releasing configuration. Deny unauthorized hello with `denied`. The client rejects false even if configuration was returned. |
| Write | Boolean. False permits reads only. The client refuses validate, begin, put and publish locally. True never overrides host authorization, branch checks or quotas. |
| MaxObjectBytes | Positive integer up to 8 GiB per payload, excluding the 56-byte header. The fixed 2 MiB metadata ceiling still applies. |
| MaxTransferBytes | Positive signed 64-bit session budget. Count full get envelopes and put payloads after Ready=true. Deduplicated puts with Ready=false consume no body budget. |
| MaxRequests | Positive signed 32-bit request budget including hello. A put counts once, including its body and both replies. |
| SessionTimeoutSeconds | Positive signed 32-bit host deadline measured from receiver start. The client retains its own command deadlines. |
| Features | Array of distinct nonblank, case-sensitive strings. Ignore unknown names. Empty is valid. |

The CLI uses the intersection of advertised and implemented features. The
optional `validate` feature enables the v1 validate preflight. CLI Push and
its preview require it on writable v2 hosts. If absent, fail explicitly
before begin. Reads remain available. A host without validate support still
must enforce all begin and publish checks. No feature relaxes integrity rules.

The reference receiver derives Read from alias access, Write from AllowPush
and advertises validate on writable aliases. It enforces its own limits
regardless of client behavior. The CLI checks request counts before sending,
upload sizes before put and cumulative bytes before transferring bodies.
If an announced body exceeds a limit, discard the connection. Fetch refs
before retrying an ambiguous publication. Capabilities expire at disconnect
and must never be copied into repository configuration or upstream settings.
