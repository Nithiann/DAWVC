# JSON errors, warnings and recovery

See [exit codes](CLI_JSON.md#error-codes) and [process cancellation](CLI_Progress.md).
Use the stable code and recovery action for decisions. Messages are display
text. Technical exception strings, local recovery paths, URLs and SSH
diagnostics are excluded. Never infer the cause by parsing a message.

A pull can fetch and publish tracking refs before the dirty workspace guard
prevents a local checkout. For example, exit 4 can return the following.

```json
{
  "schemaVersion": 1,
  "command": "pull",
  "success": false,
  "exitCode": 4,
  "data": null,
  "error": {
    "code": "DIRTY_WORKSPACE",
    "message": "The working tree contains uncommitted changes.",
    "recoveryAction": "reviewChanges"
  },
  "warnings": [
    {"code":"CHANGES_PUBLISHED","message":"Changes were published before the operation stopped. Refresh state before retrying."}
  ],
  "publishedChanges": ["trackingReferences"],
  "publicationUncertain": false
}
```

## Error actions

| Code | `error.recoveryAction` | Suggested client response |
|---|---|---|
| `INVALID_ARGUMENT` | `checkArguments` | Check required values, option compatibility and input redirection. |
| `REPOSITORY_BUSY` | `retryLater` | Wait for the current operation to release its lock. |
| `RECOVERY_REQUIRED`, `RECOVERY_FAILED` | `inspectRecovery` | Inspect transactions and preserve recovery files. |
| `DIRTY_WORKSPACE` | `reviewChanges` | Show local changes before offering a new operation. |
| `MISSING_DEPENDENCY` | `inspectDependencies` | Check doctor and bindings. |
| `OBJECT_CORRUPT` | `checkIntegrity` | Inspect the relevant store with fsck. |
| `NON_FAST_FORWARD` | `fetchAndCompare` | Compare histories before selecting a merge strategy. |
| `REMOTE_UNAVAILABLE`, `REMOTE_ERROR` | `checkRemote` | Check remote configuration, access and availability. |
| `ACCESS_DENIED` | `checkPermissions` | Review local access rights. |
| `NOT_A_REPOSITORY`, `FILE_NOT_FOUND`, `UNSAFE_PATH`, `STAGING_CONFLICT`, `STATE_CHANGED`, `TIMEOUT`, `TRANSFER_FAILED`, `OPERATION_CANCELLED`, `COMMAND_FAILED` | `inspectState` | Refresh the relevant repository and inspect any published changes. |

Only classified failures get specific codes. An inaccessible filesystem
remote or failure to launch SSH can yield `REMOTE_UNAVAILABLE`. SSH session
termination can also mean host-key rejection, policy, protocol or network
failure. The receiver can deny a quota or branch update without revealing
why. These cases stay `REMOTE_ERROR`. No `AUTHENTICATION_FAILED` code is
issued from an ambiguous failure. Unknown codes and actions should trigger
inspection before retrying.

## Publication and warnings

`publishedChanges` lists distinct, observed durable milestones. Possible
strings are `stagingIndex` (add), `localBranch` (commit), `workspace`
(checkout transaction), `cloneConfiguration`, `trackingReferences` and
`remoteBranch` (acknowledged push). Temporary bare provisioning refs
are excluded. This list is advisory. An empty array cannot prove that
no files, objects or remote state changed. `publicationUncertain` is a
boolean indicating that push entered its publication phase without
observing successful acknowledgement. Inspect the remote before retrying.

Each element in `warnings` contains a stable string code and a display
message. A warning can accompany success or failure.

| Code | Meaning |
|---|---|
| `ESTIMATE` | Dry-run transfer counts are estimates. |
| `RECOVERY_COPY_CREATED` | A recovery copy was created during a forced operation. |
| `INCOMPLETE_SNAPSHOT` | The recorded snapshot has incomplete dependencies. |
| `BINDING_UNVERIFIED` | Inspect the returned binding status. |
| `ARTIFACT_WARNING` | Review scan detection and findings. |
| `CHANGES_PUBLISHED` | Some work was published before failure or cancellation. |
| `PUBLICATION_UNCERTAIN` | Remote publication needs verification. |
| `CANCELLATION_TOO_LATE` | The command finished despite the cancellation request. |
| `INSPECT_RECOVERY` | Recovery was cancelled. Inspect remaining transactions. |

Older schema 1 executables can omit these additive fields. Default to an
unknown publication state when fields are absent. An action is a hint and
never authorizes a forced retry or rollback.
