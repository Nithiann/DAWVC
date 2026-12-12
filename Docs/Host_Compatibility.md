# DAWVC SSH host compatibility policy

HOST-COMPAT-06 · policy revision 1.0

A DAWVC host can use any language, identity system or storage engine. The
interoperability boundary is the authenticated SSH channel running the
constant command `dawvc serve`. The client selects a logical repository
alias in hello. A web API, provider account format and local repository
directory layout are outside this contract.

## Supported combinations

| Client and host | Expected behavior |
|---|---|
| Current CLI and v2 host | Use [v2](Remote_Protocol_v2.md) and enforce the connection's advertised rights, features and limits. |
| Current CLI and v1-only host | Retry once on a fresh SSH connection after a plain v1 incompatible response to v2 hello. Apply [v1](Remote_Protocol.md) rules. |
| v1 client and reference receiver | Reply in v1 throughout. Omit the Capabilities key entirely. |
| v1 client and v2-only host | No common version. Reject the unsupported offer. |
| Current CLI and read-only repository | Permit Clone, Fetch and Pull. Refuse Push, including push preview. |
| Current CLI and writable v2 host without validate | Reads remain available. Refuse Push and its preview before begin. |

A plain legacy rejection carries Version 1, Error `incompatible` and only
absent or default data fields. Never downgrade after failed authentication,
denied access, a malformed frame, missing v2 capabilities, a v2 error,
timeout or EOF. Never retry a write automatically. If a publish reply is
lost, inspect the remote tip over a fresh connection before deciding whether
to retry.

## What must remain stable

- Keep the negotiated version fixed through all frames, including errors and
  upload acknowledgements. Preserve the v1 envelope, exact payload bytes,
  BLAKE3 identity and conditional, fast-forward publication rules in v2.
  Every parent and referenced object must be verified before publication.
- Keep wire, envelope, metadata schema and repository schema versions separate.
  A matching CLI release number is unnecessary. A common wire version alone
  cannot establish a matching repository UUID or supported schema.
- The host authenticates the peer and enforces authorization on its operations.
  Advertisements never grant privileges. A host may restrict branches, object
  sizes and session budgets. Document restrictions with compatibility claims.
  Clients must handle safe terminal errors without exposing private host details.
- A readable host supports hello, refs, exists and get. A host claiming CLI
  Push support also implements validate, begin, put and publish, with validate
  advertised on writable v2 sessions. Preserve rejection of stale expected tips,
  corrupt uploads, incomplete history and non-fast-forward updates.
- Ignore unrecognized optional feature names. Never silently enable them.
  Unknown JSON fields remain invalid. A change to framing, required fields,
  operation semantics or integrity guarantees requires a new documented wire
  version. Editorial clarifications can change the document revision alone.
  Publish migration guidance and update the test matrix before removing support
  for a version. No retirement date is set here.

## Evidence for a compatibility claim

1. State the host revision, wire versions, tested CLI build, operating system,
   SSH implementation, supported operations and effective limits.
2. Run the [black-box suite](../tests/host-conformance/README.md) on a fresh,
   disposable repository for each claimed writable version. Preserve the
   results including negative cases. A read-only service should report its
   restricted scope separately. It cannot pass the full writable profile.
3. Exercise the same CLI against the candidate and reference hosts. Check
   restored bytes, final branch tips, local integrity, denied writes, and
   fetch without workspace changes. Test SSH authentication separately from
   local process transport. Record any skipped cases and deployment limits.

The [independent host comparison](../tests/independent-host/README.md)
uses the same Release CLI against the filesystem receiver and a separate
Python/SQLite implementation, including a v1-only run. Linux CI runs that
comparison over local pipes. The OpenSSH variant also checks unknown and
changed host keys. The tests cover the specified scenarios. They do not
certify third-party services, production durability, arbitrary project sizes,
Windows OpenSSH or NAS filesystem behavior.
