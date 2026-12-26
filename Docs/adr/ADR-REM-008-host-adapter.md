# ADR-REM-008 — Separate receiver sessions from repository hosting

Proposed for HOST-COMPAT-03. Related requirements FR-REM-001..012 and FR-FET-001.

## Context

The SSH receiver previously resolved aliases from a filesystem policy, checked
paths and constructed a filesystem transport inside the protocol loop. Reusing
the receiver required a local repository layout.

## Decision

Bind an authenticated principal to an `IRemoteRepositoryHost` outside the wire
protocol. Resolve one validated alias per session. A successful lookup grants
read access and optionally permits push through the same transport. Derive
advertised write support from both permission and implementation. Reuse
the existing transport and push contracts for storage. Keep connection limits
independent of alias configuration.

The filesystem adapter retains alias lookup and path guards. The existing
ServeConfiguration overload delegates to the new receiver entry point.
The CLI, policy JSON and v1/v2 message formats remain compatible.

## Consequences

The receiver owns framing, quotas, sequencing and resource release. Each
backend owns its access checks, object verification and conditional publication.
A backend must expose the envelope length before streaming downloads.
No account database, storage schema or .NET dependency is imposed on
independent wire implementations. See the [adapter guide](../Hosting_Adapter.md).
