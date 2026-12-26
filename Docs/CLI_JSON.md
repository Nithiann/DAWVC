# Public CLI JSON contract v1

See [progress and cancellation](CLI_Progress.md) for optional stderr and
stdin channels and [errors and recovery](CLI_Error_Codes.md) for recovery
hints and publication semantics.

Run one command per process. Pass arguments separately, set the working
directory to the project and read stdout and stderr independently. Append the
literal flag `--json` before any `--` separator. Use help separately. For example,
`dawvc status --dir "My Song" --json` returns one UTF-8 JSON object and a newline.

```json
{"schemaVersion":1,"command":"status","success":true,"exitCode":0,"data":{"currentBranch":"main","headCommit":null,"isClean":true,"staged":[],"modified":[],"missing":[],"renamed":[],"untracked":[]},"error":null,"warnings":[],"publishedChanges":[],"publicationUncertain":false}
```

```json
{"schemaVersion":1,"command":"pull","success":false,"exitCode":4,"data":null,"error":{"code":"DIRTY_WORKSPACE","message":"The working tree contains uncommitted changes.","recoveryAction":"reviewChanges"},"warnings":[],"publishedChanges":[],"publicationUncertain":false}
```

* `schemaVersion` and `exitCode` are integers. The latter equals the process
  exit code. `command` is the canonical command string, including the remote
  subcommand, or `unknown` when parsing cannot select a command.
* `success` is true exactly for exit 0. Only the matching object, `data` or
  `error`, is populated. Error codes are stable strings. Display messages
  may change. Treat missing output after process termination as indeterminate.
* Additive schema 1 fields include `warnings` (array of code/message objects),
  `publishedChanges` (array of strings), `publicationUncertain` (boolean)
  and `error.recoveryAction` (string on failure). Older clients can ignore them.
* Strings preserve Unicode. Names, file paths and commit text are user data.
  Never render them as markup. Remote URLs, local binding locations, raw
  exceptions and SSH diagnostics are excluded. Avoid logging project data.
* Collections are arrays, empty as `[]`. Missing optional values are null.
  Variant-specific fields occur only on that variant. IDs are full strings,
  timestamps are ISO 8601 strings with offset. Counts and byte sizes are
  integers (use 64 bits for bytes). Scores and durations are JSON numbers.
* Ignore new properties and tolerate unknown enum strings. Incompatible
  changes require a new schema version. Reject unsupported versions.
  This version is independent of the CLI, repository and SSH versions.

## Invocation and successful data

Prefix each invocation below with `dawvc` and append `--json`. Square brackets
mark optional arguments. All except clone accept `--dir PATH`. For init and
scan this defaults to the current directory. Other commands discover the
nearest working repository unless given its root. See [CLI reference](CLI_Reference.md)
and `dawvc COMMAND --help` for operations and defaults.

Each example shows the complete `data` object inside the success envelope
above. Quoted values are strings. For readability, substitute full 64-digit
hex IDs for `C`, `S`, `A` and `B` in these examples. The last column lists
typical failure codes in addition to the shared errors below.

| Invocation | Example data | Failures |
|---|---|---|
| `init [--name NAME] [--primary FILE]` | `{"bare":false,"repositoryId":"8ccd600f-1538-407a-a620-dedab8ff41a6","projectName":"Song","primaryArtifact":"Song.flp","defaultBranch":"main","wasAlreadyInitialized":false}` | 1, 7 |
| `init --bare --from SOURCE` | `{"bare":true,"repositoryId":"8ccd600f-1538-407a-a620-dedab8ff41a6","projectName":"Song","primaryArtifact":"Song.flp","defaultBranch":"main"}` | 3, 7, 8 |
| `status` | See full example above. Each file array contains objects like `{"path":"Song.flp","oldPath":null,"sizeBytes":42,"hash":null}`. | 1 |
| `add PATH...` or `add -A` | `{"stagedPaths":["Song.flp"]}` | 1 |
| `commit -m TEXT [--author NAME] [--allow-incomplete] [--consolidate]` | `{"created":true,"commitId":"C","snapshotId":"S","branch":"main","message":"Mix","author":"Alex","timestamp":"2026-01-02T03:04:05Z","isComplete":true}` or `{"created":false}` for a clean tree | 5 |
| `log [-n COUNT]` | `{"entries":[{"commitId":"C","snapshotId":"S","author":"Alex","timestamp":"2026-01-02T03:04:05Z","message":"Mix","parents":["A","B"]}]}` | 1 |
| `branch` | `{"branches":[{"name":"main","commitId":null,"isCurrent":true}]}` | 1 |
| `branch NAME [START]` | `{"created":{"name":"mix","commitId":"C","isCurrent":false}}` | 1 |
| `branch -d NAME` or `branch -D NAME` | `{"name":"mix","deleted":true}` | 1 |
| `switch BRANCH [--create] [--start-point REF] [--force]` | `{"branch":"mix","commitId":"C","alreadyOnBranch":false,"createdNewBranch":true,"restoredFilesCount":1,"recoveryCreated":false}` | 3, 7 |
| `checkout REF [--restore-to PATH] [--force]` | `{"commitId":"C","snapshotId":"S","restoredFiles":["Song.flp"],"recoveryCreated":false}` | 3, 5, 7 |
| `merge REF --take local -m TEXT [--author NAME]` | `{"commitId":"C","snapshotId":"S","branch":"main","localParent":"A","incomingParent":"B","taken":"local","restoredFiles":[]}` | 3, 4, 7 |
| `scan [--file FILE] [--timeout SECONDS]` | `{"artifact":"Song.flp","primaryDawName":"FL Studio","status":"Valid","confidence":1,"detectedVersion":null,"requiresOpaqueFallback":false,"durationMs":2.5,"samples":["Kick.wav"],"plugins":[],"findingCount":0}` | 1 |
| `bind DEPENDENCY-ID PATH` | `{"dependencyId":"kick","status":"Verified"}` | 1 |
| `recover` | `{"pending":[{"id":"txn","state":"Prepared","files":2,"stagedEntries":1}]}` | 10 |
| `recover --rollback` | `{"rolledBack":1,"committedCleaned":0}` | 10 |

Paths in status are repository-relative. `oldPath` and content `hash` are
nullable strings. Root `dawvc.yaml` is reserved metadata and excluded from
new staging and untracked file discovery. Previously tracked copies remain visible. Branch tips and HEAD can be null before
the first commit. Log walks first parents and reports all immediate parents.
Merge accepts `local` or `incoming` for the whole snapshot. Recovery states
are `Prepared` and `Committed`. Scan returns sample basenames and plugin
names as string arrays. DAW name and version may be null. Detection states
are `Valid`, `Suspicious`, `Unsupported`, `Invalid` and `Unknown`. Binding
states are `Unresolved`, `Verified`, `Mismatch` and `Missing`. Success means
the inspection or binding operation finished, regardless of its findings.

## Collaboration

| Invocation | Example data | Failures |
|---|---|---|
| `remote` or `remote list` | `{"remotes":[{"name":"origin","transport":"ssh"}]}` | 1 |
| `remote add NAME URL` | `{"name":"origin","transport":"filesystem"}` | 1 |
| `remote remove NAME` or `remote rm NAME` | `{"name":"origin","removed":true}` | 1 |
| `remote track NAME BRANCH [--local-branch LOCAL]` | `{"remoteName":"origin","localBranch":"mix","remoteBranch":"main"}` | 7 |
| `clone URL [PATH] [--bare] [--force]` | `{"projectName":"Song","defaultBranch":"main","headCommit":"C","objectsFetched":3,"bytesFetched":4096,"materializedFiles":["Song.flp"],"doctorSummary":null}` | 3, 7, 8 |
| `fetch [REMOTE] [BRANCH] [--dry-run]` | `{"remoteName":"origin","isDryRun":true,"objectsFetched":3,"bytesFetched":4096,"updatedRefs":[{"branch":"main","oldCommit":null,"newCommit":"C"}]}` | 3, 8 |
| `pull [REMOTE] [BRANCH] [--force] [--ff-only] [--dry-run]` | `{"remoteName":"origin","isDryRun":false,"branch":"main","state":"FastForward","oldCommit":"A","newCommit":"C","objectsFetched":3,"bytesFetched":4096,"materializedFiles":["Song.flp"],"recoveryCreated":false,"doctorSummary":null}` | 3, 4, 8, 9 |
| `push [REMOTE] [BRANCH] [--dry-run]` | `{"remoteName":"origin","isDryRun":true,"localBranch":"main","remoteBranch":"main","oldCommit":null,"newCommit":"C","objectsTransferred":3,"bytesTransferred":4096,"upToDate":false}` | 3, 7, 8, 9 |

Transport values are `ssh` for dawvc URLs and `filesystem` for paths.
Dry-run transfer numbers are estimates. Old tips and the pull target can be
null. Pull states are `UpToDate`, `FastForward`, `LocalAhead` and `Diverged`.
Restored and materialized files are arrays of path strings. When available,
`doctorSummary` has the following shape.

```json
{"reproducibilityScore":1,"requiredPluginsCount":2,"installedPluginsCount":2,"missingPluginsCount":0,"resolvedAssetsCount":3,"missingAssetsCount":0}
```

## Error codes

All commands can return 1 for parser errors (`INVALID_ARGUMENT`) or
`COMMAND_FAILED` when the cause cannot be classified safely. Repository
discovery can return `NOT_A_REPOSITORY` (1). Repository operations may also
encounter access, integrity, recovery, cancellation and lock errors.

| Exit | Machine codes |
|---|---|
| 1 | `INVALID_ARGUMENT`, `COMMAND_FAILED`, `NOT_A_REPOSITORY`, `ACCESS_DENIED`, `TIMEOUT` |
| 3 | `OBJECT_CORRUPT`, `UNSAFE_PATH`, `FILE_NOT_FOUND`, merge `STAGING_CONFLICT` |
| 4 | `DIRTY_WORKSPACE` for pull or merge |
| 5 | `MISSING_DEPENDENCY` |
| 7 | `DIRTY_WORKSPACE` for switch or checkout, `STAGING_CONFLICT`, `STATE_CHANGED`, command validation `INVALID_ARGUMENT` |
| 8 | `REMOTE_ERROR`, `REMOTE_UNAVAILABLE`, push `TRANSFER_FAILED` or `ACCESS_DENIED` |
| 9 | `NON_FAST_FORWARD` |
| 10 | `RECOVERY_REQUIRED`, `RECOVERY_FAILED` |
| 11 | `REPOSITORY_BUSY` |
| 130 | `OPERATION_CANCELLED` when cancellation reaches the handler |

## Existing protocols

`doctor --json [--dir PATH]` and `fsck --json [--artifacts] [--dir PATH]`
retain their indented, unwrapped diagnostic reports and legacy enum encodings.
Doctor returns 6 for blocking artifact issues, 5 for blocking dependencies
and 0 otherwise. Fsck returns 4 for repository corruption, 6 for artifact
failure and 0 otherwise. Execution errors may produce human output (1, 10,
11). With either new process-control option, errors before report creation
use the JSON error envelope. Treat these reports as local diagnostics that may contain machine paths.
See the [reference](CLI_Reference.md). Never pass this flag to `serve`.
