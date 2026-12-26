# DAWVC host conformance suite

This package exercises a writable DAWVC host over binary stdin/stdout.
It implements its own framing and compares downloaded envelopes with fixed
test vectors. Copy `run.py` and `vectors.json` together. Python 3.11+ is the
only runner dependency. External hosts may use any language or storage layer.

**Use a disposable repository.** The suite writes commits and advances main.
It never deletes external refs or resets external storage. Provision a fresh
repository for each invocation, including retries and different versions.

## Reference receiver

From the repository root, build the CLI and run each supported version.

```sh
dotnet build -c Release
python tests/host-conformance/run.py --version 1 --dll src/DawVcs.Cli/bin/Release/net10.0/dawvc.dll
python tests/host-conformance/run.py --version 2 --dll src/DawVcs.Cli/bin/Release/net10.0/dawvc.dll
```

Each `--dll` invocation creates an isolated temporary bare repository and
policy, starts a new receiver process per session and removes the temporary
directory on exit. Both commands run in Windows and Linux CI.

## External host

Provision one empty bare repository with no refs or fixture objects. Return
this configuration in hello. For the identity guard use an unindented
`repositoryId` block mapping entry on its own line.

```yaml
schemaVersion: 1
repositoryId: 00000000-0000-4000-8000-000000000004
projectName: Fixture
primaryArtifact: song.flp
defaultBranch: main
```

Expose these aliases to the same test identity.

| Alias | Required policy |
|---|---|
| `conformance/write` | Read and push, including validate and main creation |
| `conformance/read` | Read the same repository with push denied |
| `conformance/denied` | Deny hello or leave unmapped |

Allow simultaneous connections sharing persistent state. Use default receiver
limits or equivalent headroom. The runner passes everything after `--command`
as an argument list. The executable must serve one session, keep stdout
binary-only and terminate on EOF or terminal error. The runner discards stderr.
For example, use a local executable or an SSH test host with a verified host
key and a preconfigured test identity.

```sh
python tests/host-conformance/run.py --version 2 --command ./my-receiver --profile disposable
python tests/host-conformance/run.py --version 2 --command ssh -T -o BatchMode=yes -o StrictHostKeyChecking=yes dawvc-test dawvc serve
```

The default version is 2. Run v1 separately if supported. The runner pins
the requested version with no fallback. It prints RUN and PASS per scenario
and exits zero only after all six pass. A mismatch, premature EOF, process
launch failure or 45-second scenario timeout exits nonzero. The last RUN
identifies the failing scenario.

## Fixtures and expected outcomes

[The fixed vectors](vectors.json) contain object type, expected BLAKE3-256
hex digest and exact payload as a JSON string. Decode the string once and
encode it as UTF-8. Preserve the NUL and final newline of the 22-byte synthetic
blob. The snapshot references that blob as song.flp. The root commit and two
different children share the snapshot. The root timestamp is 1700000000000
Unix milliseconds. The children are one and two seconds later. The payloads
were produced with DAWVC's canonical serializers. No licensed media is used.

| Scenario | Expected result |
|---|---|
| Access | Both aliases advertise empty refs. V2 advertises effective rights and writer validation. V1 omits Capabilities. Forbidden hello and read-only begin terminate with denied. |
| Corrupt upload | Replace the last blob byte with `!` under the original hash. The receiver returns integrity. No blob or ref appears and a new writer can begin. |
| Interrupted upload | Close stdin one byte early. Accept EOF or a terminal remote or integrity error. The blob remains absent, refs stay empty and a fresh begin succeeds. |
| Incomplete closure | Stage only the root commit. Publishing without its snapshot fails with integrity. No ref appears. |
| Publish and download | Upload blob, snapshot and root. Verify main equals root from another session. Compare all three full envelopes byte for byte, including the 56-byte headers. |
| Competing pushes and stale updates | Two sessions validate the same root before either begins. Each attempts a different child. Exactly one publishes. A busy or stale loser returns remote or denied at begin or publish. Verify the winner's ref and bytes. A new begin with stale root returns denied. Rewinding from the winning tip to root returns non-fast-forward. The winning ref survives both failures. |

This profile checks externally observable behavior and expects failed closure
validation to leave staged objects unpublished. It does not inspect internal
locks, simulate power loss or certify SSH key management. See the [v1 transfer
rules](../../Docs/Remote_Protocol.md) and [v2 negotiation](../../Docs/Remote_Protocol_v2.md).
