# CLI progress and cancellation v1

The executable runs one command per process. Use the [JSON result](CLI_JSON.md)
as the final authority. The progress schema is versioned independently.

```sh
dawvc clone ./Studio ./Mix --json --progress-json
dawvc fetch origin --json --progress-json --cancel-stdin
dawvc status --json --cancel-stdin
```

All user commands support these two independent switches with `--json`.
Use a separate invocation for help. The binary SSH receiver `serve` has
no such switches. Invalid combinations fail before invoking the operation.
Keep arguments separate and avoid a shell.

## Reading the streams

Start reading both pipes immediately and concurrently. Parse stdout once and
read stderr as UTF-8 NDJSON only when `--progress-json` is enabled. Keep
draining during cancellation. Waiting for process exit before draining a
full pipe can deadlock the operation. Ordering is defined within each pipe.
Use one process per request to correlate events.

```json
{"schemaVersion":1,"type":"progress","command":"clone","phase":"transferringObjects","unit":"objects","completed":2,"total":4,"bytesProcessed":1048576,"totalBytes":4194304}
{"schemaVersion":1,"type":"warning","command":"pull","code":"RECOVERY_COPY_CREATED","message":"A recovery copy was created."}
```

These example lines come from separate invocations. Every line carries the
integer version, event type and canonical command string. Ignore additional
fields and unfamiliar phases. Unknown event versions can be discarded
while continuing to drain stderr.

* After validation, `started` opens the event stream. A normal invocation
  ends with one of `completed`, `failed` or `cancelled`. Parser or repository
  validation failures can produce no events. A completed doctor or fsck
  report can itself have a nonzero diagnostic exit code.
* Progress records have a string `phase` and a string `unit` of `files`,
  `objects` or `items`. Integer `completed` and nullable integer `total`
  count work within the current phase. `bytesProcessed` and `totalBytes`
  are nullable 64-bit byte counts. Zero is a known value. Null means
  unavailable. Display indeterminate activity when the total is unknown.
* Counts may restart as nested operations run. Never add phase totals or
  infer publication, success or a global percentage from the counters.
  Dry-run results contain estimates. Observed byte counts describe payload
  processing, excluding envelope and network overhead.
* The CLI emits the first observation and first known end count for each
  phase, plus intermediate samples at least 100 ms apart. This bounds
  repeated transfer/promotion transitions. Lifecycle records and warnings
  bypass the sampling limit. Very short operations may have only boundaries.
* Warnings have string `code` and `message`. The final envelope also contains
  `warnings` when progress is disabled. See [warnings and recovery](CLI_Error_Codes.md).
  Normal output without the switches remains available.

## Phase reference

| Work | Phases and counts |
|---|---|
| Setup | `openingRepository`, `loadingMetadata`, `connectingRemote`, `readingRemoteReferences` |
| Discovery | `discoveringFiles`, `checkingCache`, `hashingFiles`, `classifyingChanges`. Hash totals cover uncached files only. |
| DAW and dependencies | `inspectingArtifact`, `inspectingArtifacts`, `discoveringDependencies`, `resolvingDependencies`, `probingEnvironment` |
| History and integrity | `traversingHistory`, `writingObjects`, `verifyingObjects`. Recovery counts files during preflight. |
| Workspace | `planningCheckout`, `creatingRecoveryCopy`, `stagingFiles`, `publishingFiles`, `updatingReferences`, `updatingIndex`. Add reports logical file sizes including cache hits. |
| Transfer | `transferringObjects`, `promotingObjects`. Fetch counts verified missing blobs and their payload bytes. History metadata is traversed separately. Push counts accepted objects and reports bytes read from upload sources. Its totals come from preflight and can change if the destination changes. |

The engine reports bytes while streaming large payloads. Byte progress
can precede completion of hash verification or remote acknowledgement.
Nested checkout and fetch operations cannot end the parent event stream.

## Cooperative cancellation

Prefer `--json --cancel-stdin` and a dedicated redirected standard input
pipe on Windows, Linux and macOS. Leave it open during execution. To
request cancellation write the ASCII bytes `cancel` followed by LF and
flush. CRLF also works. No BOM, prompts or response handshake are needed.
Only the first request is read. EOF, an invalid request or closing the
pipe alone does not request cancellation. Without the flag the CLI does
not consume cancellation input.

On Linux and macOS the machine invocation also handles SIGINT and SIGTERM.
On Windows console Ctrl+C depends on the console and process group. A
GUI without a shared console should use the pipe. Wait for startup before
sending OS signals. For either channel, wait for the real result and exit
code. When the application observes cancellation it unwinds operations,
releases locks and lets existing rollback and recovery logic run. A
synchronous call or a critical section can delay the response.

* Exit 130 with `OPERATION_CANCELLED` indicates cooperative cancellation.
  Refresh state, including `publishedChanges`. Staging may be partial,
  verified objects can remain for reuse and clone initialization may
  have created a directory. Retain recovery data.
* Commit finishes index cleanup after updating its branch even when
  cancellation arrives late. An operation that finishes successfully
  can return exit 0 with `CANCELLATION_TOO_LATE`.
* Checkout, switch, merge, clone and pull can publish the workspace
  before dependency resolution or diagnostics. A later error or
  cancellation cannot undo an already committed transaction.
* During push the connection may close after the remote accepted a
  publication but before acknowledgement. Check `publicationUncertain`
  and refresh destination refs before deciding to retry.
* SIGKILL, Windows TerminateProcess and forced process-tree termination
  can bypass cleanup entirely. No JSON or final event is guaranteed.
  Treat missing or truncated output as unknown state. Inspect `status`,
  `recover` and remote refs as applicable. Never delete locks, journals
  or a clone target automatically. Follow the [recovery guide](Recovery_Guide.md).

The original diagnostic reports remain unwrapped on completion. When
either new switch is used, pre-report failures and cancellations use the
standard JSON error envelope. With only `--json`, doctor and fsck keep
their previous behavior.
