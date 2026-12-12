# DAWVC Remote Protocol v1

**Normative SSH hosting specification · HOST-COMPAT-01 · revision 1.0**

See the [host compatibility policy](Host_Compatibility.md) for supported combinations and testing requirements.

See [protocol v2](Remote_Protocol_v2.md) for capability negotiation and legacy fallback.

This document defines wire Version 1 for the DAWVC CLI, engine and independent
hosts. Any language and storage backend may implement it. SSH authenticates
the peer. The host MUST enforce repository and operation permissions.
The reference receiver's filesystem layout, locks and policy file are
implementation details. See [SSH self-hosting](Self_Hosting_SSH.md).

Revision 1.0 records the existing exchange. Editorial corrections may update
this document without changing wire Version. Changes to accepted fields,
operations or semantics require a separately documented protocol version.
Version 1 has no capability negotiation, downgrade or provider-specific
extensions. Repository schema and envelope versions are independent of
wire Version. The deployment notes below describe the reference implementation.

## Address and transport

`dawvc://[user@]host[:port]/repository-alias` uses OpenSSH, default port 22.
Aliases contain literal ASCII name segments (`A-Z a-z 0-9 _ -`, with interior
periods allowed), at most 64 characters per segment and 256 overall. They are
case-sensitive allowlist keys, not absolute paths. Dot segments, URI escapes,
empty components, passwords, query strings, fragments and backslashes are refused.
DAWVC interprets these addresses in the CLI; this change does not register an OS/browser URL handler.
Use SSH config/agent for identities and jump-host configuration. There is no
implicit HTTPS/SSH scheme fallback. Filesystem/file:// remain separate transports.

The client executes OpenSSH using an argument list and the constant remote
command `dawvc serve`. All repository selection travels over stdin. The URL never
supplies a command, config path or remote shell argument. OpenSSH verifies known
host keys strictly, authenticates noninteractively using public keys/agent and
disables password/keyboard-interactive login, forwarding and local commands.
Host keys must be independently verified and provisioned outside DAWVC.

## Frames and state

The authenticated SSH channel carries stdout/stdin binary frames. A control frame
is a four-byte signed positive big-endian length, followed by UTF-8 JSON, maximum
1,048,576 bytes and JSON depth 16. Property names are case-sensitive PascalCase;
unknown fields fail closed. Every request/response carries `Version: 1`.
No banners, progress messages or terminal escape sequences belong on stdout.

The first request is `{"Version":1,"Operation":"hello","Repository":"projects/song"}`.
The host binds the connection to that alias and replies with `Configuration`, the
versioned repository YAML (not host policy). Subsequent requests must omit
Repository or set it to null. Configuration is capped at 262,144 UTF-16 code units at the client and remains
subject to the 1 MiB frame byte limit. Unknown versions,
operations and state transitions terminate the session with a safe error code.

| Operation | Request fields | Response / body |
|---|---|---|
| `refs` | none | `Refs`: Name/Commit strings, maximum 4096 |
| `exists` | Hash (64 hex) | Exists boolean |
| `get` | Hash | Exists; when true Length followed by exactly Length raw envelope bytes |
| `validate` | Branch, nullable ExpectedTip | No error means current ref/active-HEAD checks pass; requires write permission |
| `begin` | Branch, nullable ExpectedTip | Acquires the receiver's ref lock and opens a push session |
| `put` | Hash, Type, Length (payload bytes) | Existing verified object: Ready=false. Missing: Ready=true, then client sends exactly Length payload bytes, then host replies Received=true for a newly staged object (false if already present after a race) |
| `publish` | Tip | Validate complete closure and expected ancestry, promote objects, atomically publish ref; dispose receiving session and acknowledge |

Only one request/body is outstanding on a connection. A bounded body stream never
consumes the next frame. Closing an incompletely read download faults the client
connection. A put payload has no envelope header on wire: the host constructs it
from the declared identity/type/length and verifies the resulting envelope and
BLAKE3 against the expected hash. Downloads preserve the original full envelope. Shared incoming verification also
rejects any trailing bytes beyond its declared payload, for filesystem and SSH.

## Interoperability rules

A sender MUST use the fields in the operation table plus integer `Version`
and, for requests, string `Operation`. A receiver MUST accept both sparse
messages and the CLI's expanded form. Unused request fields
`Repository`, `Branch`, `ExpectedTip`, `Tip`, `Hash` default to null,
`Type` (signed 32-bit) and `Length` (signed 64-bit) to zero. Unused response
fields `Error`, `Configuration`, `Refs` default to null, `Length` to zero,
`Exists`, `Ready`, `Received` to false. Use JSON numbers and booleans,
unique keys and no BOM. Key order and whitespace are immaterial.
For example, these requests have identical meaning after hello.

```json
{"Version":1,"Operation":"refs"}
```
```json
{"Version":1,"Operation":"refs","Repository":null,"Branch":null,"ExpectedTip":null,"Tip":null,"Hash":null,"Type":0,"Length":0}
```

A successful empty advertisement is `{"Version":1,"Refs":[]}`.
A successful acknowledgement without data is `{"Version":1}`.
Flush each frame or body before waiting for the peer. Neither carries a
trailing delimiter. Never put JSON inside a binary body to signal an error.

### Repository and refs

Return `Configuration` as a JSON string containing repository YAML.
For example, the decoded string can be

```yaml
schemaVersion: 1
repositoryId: 00000000-0000-4000-8000-000000000001
projectName: Song
primaryArtifact: song.flp
defaultBranch: main
```

Preserve the nonzero UUID across clones, the project name, relative artifact
path, default branch, policies and repository extensions. Keep host secrets
outside this document. The alias selects an existing repository. The client
checks repository identity when synchronizing existing repositories.

Advertise branch heads as an array of objects with string fields `Name`
(short branch name such as `mix/v2`) and `Commit` (commit hash). Use unique
ordinal names and no symbolic HEAD or upstream records. Branch arguments
are limited to 256 UTF-16 code units. Reject blank names, empty slash
components, `..` anywhere, trailing dot or case-insensitive `.lock` suffix,
control characters, ASCII space and any of `~ ^ : ? * [ \`. Treat all names
as untrusted logical identifiers. Hosts may impose additional access rules.

### Object representation

Emit hashes as 64 lowercase hex digits encoding BLAKE3-256 of the exact
payload bytes, excluding the header. Preserve original bytes even for JSON.
For example, a zero-byte blob has hash
`af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262`.
Its put has Type 1 and Length 0. If Ready is true, the final reply is still
required. Its get has Length 56 and the following body (hex).

```text
44575643 0100 0100 0000000000000000 0000000000000000
af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262
```

| Byte offset | Envelope v1 value |
|---|---|
| 0–3 | ASCII DWVC |
| 4–5 | unsigned little-endian version 1 |
| 6–7 | unsigned little-endian type 1 Blob, 2 Tree, 3 Snapshot, 4 Commit |
| 8–15 | zero compression, zero flags, six zero reserved bytes |
| 16–23 | unsigned little-endian payload length N |
| 24–55 | raw 32-byte payload hash |
| 56 onward | exactly N payload bytes |

Verify type, length, envelope and digest against the requested identity
before trusting an object. An exists result alone proves no integrity.
Missing get returns Exists false and no body. A put with Ready false ends
that operation immediately. Send each staged hash only once. Count get
envelopes and accepted put payloads against the session byte quota.

### Session and atomic publication

1. Start with hello. After success, refs, exists, get and validate are
   available between complete exchanges, including during a push. Reads
   address published storage. Validate is an optional preflight with no
   reservation. Write permission is required for validate, begin, put and publish.
2. Begin binds one branch and its expected tip. Null or omitted ExpectedTip
   requires absence. Otherwise require exact current commit equality. Reject
   nested begin, writes to a checked-out branch and unsafe workspace state.
   Serialize competing updates and recheck the precondition under protection.
3. Only an active push accepts put and publish. Isolate incoming objects
   until verified. Publish starts at Tip (Commit) and walks the combined
   staged and stored graph. For canonical UTF-8 JSON metadata require
   `schemaVersion` 1. Follow every commit's `snapshotId` and all `parents`
   (null or absent means none). For each snapshot require `entries`. Each
   entry's `blobId` and `hash` must identify the same Blob of nonnegative
   `size` bytes. Check entry paths and dependency `relativePath` values
   for unsafe paths, including absolute paths and traversal. Reject entry
   path case collisions. Tree has no traversal edge in this schema.
   Reject missing, corrupt or inconsistent objects, including repeated
   references with conflicting types or sizes. The reference walk refuses
   another unseen object once it has visited 1,000,000 objects or 50,000 commits.
4. For an existing branch require ExpectedTip in the visited commits
   (including Tip itself). Make verified immutable objects available before
   atomically replacing the branch conditional on the same ExpectedTip.
   Never overwrite a conflicting object. Failure before the ref update must
   leave the ref unchanged, though unreferenced objects can remain.
5. Release the push and acknowledge only after publication. The receiver
   returns to the post-hello state. The CLI normally closes the connection.
   EOF before publish aborts the push. There is no force, delete or abort verb.

### Terminal errors

Send a final versioned response when framing permits, for example
`{"Version":1,"Error":"denied"}`, then close. Stop on any non-null Error.
The reference receiver returns process status 8 on failure and 0 on clean
EOF. SSH authentication failures can precede any frame. Never infer successful
publication from exit status alone.

| Error | Reference receiver examples | CLI failure |
|---|---|---|
| incompatible | wrong first operation, version mismatch, repository reselection, incompatible schema | incompatible repository |
| denied | unknown alias, read-only host, stale ExpectedTip, quota, nested begin or missing push | push rejected |
| non-fast-forward | expected commit absent from new ancestry | non-fast-forward |
| integrity | invalid envelope, missing closure object, unsafe snapshot path | invalid envelope |
| validation | invalid hash, tip or branch argument | argument error |
| timeout | receiver deadline | remote failure |
| remote | unknown operation, malformed frame, missing Version, busy writer, exhausted request budget | remote failure |

Unknown error strings also fail as remote failures. Never send host paths,
stack traces or policy details. After truncation discard the channel.

## Reference deployment notes

### Limits, ownership and failure

The client bounds each command/object read to five minutes, including connection
setup; OpenSSH also has a 15-second connect timeout and keepalives. Host policy
bounds the entire session (default 600 seconds, configurable 5–3600), request
count including hello (default 100,000, maximum 2,000,000), individual payload size (default and
maximum 8 GiB) and cumulative binary transfer (default 32 GiB). Metadata remains
limited to 2 MiB per object. The existing push closure limits still apply.
Limits are deliberate and configurable downwards; this version has no resumable
transfer or dynamic limit negotiation. Very large libraries may require a later
protocol extension. Administrators also enforce connection/storage quotas in SSH
and the operating system; per-process limits do not bound aggregate clients.

The receiver checks alias access before opening a repository. The configured
SSH account/key determines the host policy; aliases grant read access and
AllowPush explicitly grants write access. The host refuses links/reparse points
in repository metadata paths. OS permissions and trusted administrators remain
part of the boundary; protection against a hostile local actor replacing paths
between checks is not claimed.

The host owns transport/push-session resources and disposes them on EOF, handled
error or deadline. Client cancellation kills the SSH process; the receiving host
observes disconnect/EOF and releases its session. Abrupt host termination releases
OS locks but may leave quarantine. Acknowledgement loss after ref publication is
ambiguous: fetch/inspect refs before retrying. Push-session disposal closes that
SSH connection. No implicit tracking-ref/upstream changes or destructive repair.


### Bare provisioning compatibility (WP-SYNC-04)

Bare init/clone adds no wire operation or version change. A local operator uses
`init --bare --from <source>` to read source configuration via hello, or
`clone --bare` to read configuration/refs/verified objects via the existing read
operations. The target is a local filesystem directory. Provisioning never asks
SSH serve to create an arbitrary remote path; expose the resulting host path
through an explicitly configured alias/push policy. First Push keeps the same
repository identity and fast-forward/closure/conditional-publication checks.


### Explicit Merge compatibility (WP-SYNC-05)

Explicit local Merge uses the existing multi-parent commit payload and a reused
snapshot ID. Object traversal/closure validation and fast-forward checks already
follow all parents; no hello, ref, object, publication operation or wire version
changes. Fetch precedes local Merge; publication remains ordinary Push. Receivers
need the existing compatible DAWVC protocol, not a native FLP merge service.

WP-SYNC-08: receiving push sessions acquire the same destination operation lease
as upgraded local writers before the ref lock, retaining both through session
disposal. Busy destinations fail through the existing remote error, not a new
wire frame/code. This applies to bare `operation.lock` and non-bare
`.dawvc/operation.lock`. A prior handshake is not authorization to bypass a later
pending recovery/ownership check. Hosts/older clients/raw backends and storage
qualification remain cooperative deployment responsibilities.

WP-SYNC-09 fresh previews reuse handshake/refs/object reads with no new wire
operation. Missing commit/snapshot metadata is verified in bounded memory and
parent links are pinned for ancestry; preview blob bodies are not downloaded.
Upstream settings are client-local and `remote track` makes no host request.
Actual Pull re-reads the host before publication. No ref reservation is provided.
