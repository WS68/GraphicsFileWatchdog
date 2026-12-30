# Recursive watching and conversion specification

## 1. Status and scope

This document specifies the target functionality; implementation progress and verification evidence are recorded in [the work plan](../../plans/task_plan.md). Repository constraints remain authoritative: [root guidance](../../AGENTS.md) and [architect guidance](../../.roo/rules-architect/AGENTS.md).

Confirmed decisions:
- Windows x64 first, .NET 10 Windows GUI application, Eto UI abstraction, no direct Windows Forms application APIs.
- The application executable is named [gfwdog.exe](../../gfwdog.exe).
- Preserve a concurrency-safe per-file dictionary, a FIFO command queue, and one background conversion worker.
- Use a fixed two-second debounce interval and per-file revisions in addition to filesystem modification timestamps.
- Read global `settings.json` beside the executable and optional `.gfwdog.json` from each discovered directory in the watched tree.
- Run converters with the executable directory as their working directory.
- Support executable programs and Windows command/batch scripts, wait for completion, and obtain their exit codes. Literal Windows START is not required.

The policies below are approved requirements, including the user's 12 December 2026 simplification: no custom program lookup in any v1 queue, simple process launching, whole-token file arguments and space-only quoting. This document does not itself deliver application code.

## 2. Paths and startup

Capture three independent absolute paths before starting background work:

| Name | Meaning |
| --- | --- |
| Launch directory | The process working directory at entry; capture once and never change it globally. |
| Application directory | The directory containing the application binary; also contains configuration and is the converter working directory. |
| Watched root | The sole optional positional command-line argument, resolved against the launch directory; otherwise the launch directory itself. |

Accept zero or one positional argument. Standard command-line quoting permits a directory containing spaces. Extra positional arguments, invalid paths, a missing watched root, an inaccessible root, or the removed `-i`/`--initial-message` options are startup errors. Do not silently substitute the application directory.

Startup order:
1. Capture and normalize paths; load and validate the complete configuration.
2. Create the main window and UI log projection, cancellation coordination, file-state dictionary, FIFO queue, and conversion worker.
3. Configure and enable recursive file watching before beginning discovery.
4. Enumerate existing files in the root and ordinary subdirectories through directory depth 15 on a background producer; submit matching files through the same registration path used for notifications.
5. Continue processing watcher notifications during discovery. Startup discovery and watcher overlap may submit duplicates; revisions make superseded pending commands harmless.
6. After discovery completes, report `All files processed.` once when the worker next observes an empty queue, including an empty initial tree. Wake an already idle worker for a recheck. This is a best-effort queue-idle notification, not a guarantee of successful conversions or future inactivity; rare races may suppress it.

Root-level startup failures are shown in the GUI log and a GUI error indication, with no watcher or converter started; the window remains closable. A failing descendant directory is logged and skipped while other directories continue. Discovery traverses ordinary directories to a maximum depth of 15 relative to the watched root (root depth 0); files directly inside depth-15 directories are included, but deeper directories are not traversed. Subtree scans and notification-triggered discovery use the same root-relative limit.

## 3. Configuration contract

Configuration is UTF-8 strict JSON: property names require double quotes, comments and trailing commas are invalid, and duplicate or unknown properties are rejected. The unquoted outer property in the original illustrative example must therefore be quoted in the actual file.

| Property | Contract |
| --- | --- |
| [`extensions`](watch-conversion-spec.md:57) | Required object mapping input extensions to converter definitions. Global configuration requires at least one definition; local configuration may be empty. |
| [`exe`](watch-conversion-spec.md:59) | Required nonempty string identifying one executable or command/batch script; it is not an entire shell command and has no macro expansion. |
| [`args`](watch-conversion-spec.md:60) | Required string containing the argument template; an empty template is valid. |
| `utf8errors` | Optional per-converter boolean, default false; true selects UTF-8 decoding of standard error, false selects the Windows system ANSI code page. |
| [`ignoreGlobals`](watch-conversion-spec.md:70) | Optional local-file boolean. When true, global settings are not loaded. It is not valid in `settings.json`. |

Extension keys have no leading dot. Reject empty keys, whitespace, path separators, wildcard characters, and keys containing dots. Matching is case-insensitive on Windows and uses the final filename extension. Reject normalized duplicates such as puml and PUML. Files without a mapped extension are ignored.

The example defines puml using java with argument template `plantuml.jar %f -tsvg`, and drawio using an absolute executable path with argument template `%f -export %d%n.svg`. Executable paths containing spaces remain plain JSON strings without embedded command-line quote characters; JSON backslashes must be escaped normally.

Valid example contents for [settings.json](../../settings.json):

```json
{
  "extensions": {
    "puml": {
      "exe": "java",
      "args": "plantuml.jar %f -tsvg"
    },
    "drawio": {
      "exe": "C:\\Program Files\\Drawio\\drawio.exe",
      "args": "%f -export %d%n.svg"
    }
  }
}
```

Search for the nearest `.gfwdog.json` in each discovered ordinary directory, including the watched root, within the root-relative depth-15 boundary. A directory with no local file inherits the nearest ancestor's snapshot, including when that ancestor has no local file. A local file has the same strict UTF-8 JSON and converter-definition format as the global file, plus optional boolean `ignoreGlobals`. Duplicate and unknown properties are rejected. Local extension definitions completely replace global definitions for the same extension, case-insensitively. A local extension value of `null` disables that extension, even if it is globally configured. Local `extensions` may be empty, and an empty merged result is valid.

Each local file replaces the complete inherited local layer for its own subtree: mappings, disabled extensions and `ignoreGlobals` do not merge across local files. Each selected local file (root or descendant) emits one visible `using <full path>` log entry. Unless the selected local `ignoreGlobals` is `true`, load the required global `settings.json` beside the executable and merge its mappings with the selected local layer. If `ignoreGlobals` is `true`, do not read or require the global file. If no local file exists, global settings alone apply and remain required. A missing selected local file is valid; an unreadable, malformed, or invalid file prevents startup only when it belongs to the watched root. An invalid local file in a descendant skips that branch, reports its path and validation reason once where the branch is discovered, and leaves siblings working; descendants inherit that failure rather than falling back to another local file. A local file requiring an unavailable global configuration likewise skips only its branch.

The root configuration is validated before monitoring starts. A directory's local snapshot is captured when the directory is first discovered; repeated scans, events before scanning, and recovery reuse that snapshot. New, renamed, or moved-in directories are resolved using their new parent context. Editing the root or a known directory's local file requires restart; creating a previously absent local file in a known directory does not retroactively change that snapshot. Nested files are not hot-reloaded, and events solely for `.gfwdog.json` neither register it as a conversion candidate nor reread it. Converter working directory and base for explicit relative executable paths remain the application directory.

Launch the configured program using standard [.NET process launching](watch-conversion-spec.md:91), without a custom resolver, directory search, executable-existence probe, extension probing or cached lookup results. An explicit relative path containing a directory component may be normalized once against the application directory; this is path normalization, not a search. Pass a bare name unchanged to the standard launch mechanism, accepting its platform-dependent lookup behavior without guaranteeing application-first lookup or suffix priority. Do not use the watched root as a program lookup base. Prefer an explicit full program path when deterministic selection matters; specify command/batch script extensions explicitly. A missing program is a per-conversion launch failure, not a startup validation error; later conversions attempt launching again.

## 4. Argument templates and macros

| Macro | Replacement |
| --- | --- |
| `%f` | Absolute normalized path to the input file. |
| `%n` | Base filename only, without its final extension or any directory components. |
| `%d` | Absolute input parent directory with exactly one trailing directory separator native to the current operating system. |
| `%s` | Input parent directory relative to the captured launch directory, with a trailing native OS directory separator unless empty. |
| `%e` | Final extension including its leading dot, preserving the input filename's spelling. |
| `%%` | A literal percent sign in the template. |

Directory separators come from the operating system's path API, not a hard-coded backslash: Windows uses `\`, while Linux and macOS use `/`. This applies to both absolute and relative path macros.

For `%s`, a parent equal to the launch directory becomes empty, never a dot plus separator. A descendant such as subs becomes `subs\` on Windows or `subs/` on Linux/macOS. If an explicitly supplied watched root differs from the launch directory, the result may contain a directory prefix or parent-directory segments. The empty-root example applies when the watched root equals the launch directory. If the operating system cannot represent a relative path, such as between different Windows volumes, fail that conversion with a macro diagnostic rather than substitute an absolute path silently; this check is needed only if `%s` is used.

Parse the template into argument tokens before substituting macros. Retain the documented Windows-style double-quote/backslash template grammar and empty quoted arguments; single quotes are ordinary characters. Validate malformed quoting and unknown percent sequences at configuration load. Any token containing at least one [file/name/path macro](watch-conversion-spec.md:78) is, in its entirety, one file-path argument: literal prefixes, suffixes and adjacent macros belong to the same path. The [template `%f %n.svg`](watch-conversion-spec.md:89) therefore contains two file arguments; [the token `%d%n.svg`](watch-conversion-spec.md:89) contains one. A literal-percent escape alone does not mark a token as a file argument. Expand once inside each token, concatenate its parts, never recursively expand or split the result on spaces, and never normalize a resulting filename or require it to exist merely because it is a file argument. Tokens without file macros remain ordinary arguments; literal spaces in the template require template quotes.

Use [`Process.Start()`](watch-conversion-spec.md:91) with [`ProcessStartInfo`](watch-conversion-spec.md:91) and a simply serialized argument string, not a custom executable resolver or a requirement to use the argument-list API. After complete token expansion, enclose the entire file argument in double quotes if it contains a space; otherwise leave it unquoted. Apply the same space-only grouping to ordinary argument values containing spaces and preserve an explicitly empty argument with a pair of double quotes. Do not quote individual macro substitutions separately or double-quote an argument merely because the template had syntactic quotes. For [the template `%f %n.svg`](watch-conversion-spec.md:89) and input [C:\docs\my diagram.puml](watch-conversion-spec.md:91), the argument string is [`"C:\docs\my diagram.puml" "my diagram.svg"`](watch-conversion-spec.md:91): two independently quoted file arguments. No advanced escaping of embedded quotes, trailing-backslash edge cases or shell metacharacters is required in v1; see [limitations](watch-conversion-spec.md:226).

For explicitly named CMD/BAT scripts, start the Windows command interpreter through [the same process API](watch-conversion-spec.md:91), retaining foreground completion, exit codes, working directory, output draining and cancellation. Use only the invocation wrapper needed to execute a script, including a script path with spaces; apply the same simple space-only argument quoting. Do not introduce a custom program search, a separate safety research phase, special-character escaping, special-token rejection or a secondary expansion pass. V1 supports ordinary names, Unicode and spaces, but does not guarantee literal transmission of shell-sensitive characters or protection against command injection from them. Use only trusted configuration and trusted input names. Shell pipelines and redirection are not supported application features; their accidental interpretation is not prevented by this simple quoting policy.

## 5. Notifications and discovery

Watch recursively for file creation, content changes, size/last-write changes, and file/directory creation and renames. Only mapped regular files are submitted for conversion. Discovery processes mapped files only within the root-relative depth-15 boundary; notification-triggered subtree discovery cannot extend or reset that boundary. Metadata/attribute noise can cause duplicate notifications but must not bypass the revision checks.

Recursive monitoring is dynamic, not limited to directories present at startup. Every ordinary subdirectory created, copied, or moved into the watched tree during execution, including newly appearing nested descendants, must become monitored without restarting the application or requiring user action. Keep recursive root watching active while discovering the new subtree; an adapter that requires individual directory subscriptions must establish them before enumerating those directories.

Whenever a new subtree begins being monitored, perform background recursive discovery of its existing contents, limited to directories at depth 15 or less relative to the watched root. A subtree scan does not reset this depth budget. Use the same nearest-local-configuration resolution and snapshot rules for startup, subtree, and recovery discovery. Register every file with a mapped extension through the normal dictionary/revision/queue publication path, even if it was placed there before monitoring began and no individual creation/change notification was received. Apply the same two-second debounce and single-worker conversion rules as at startup. Continue accepting notifications during discovery, including notifications for further nested directories; overlapping events and scans must not lose files, and superseded pending revisions are discarded normally. The depth limit, configuration-branch failure, and inaccessible-directory policies apply equally to notification-triggered discovery.

| Observation | Action |
| --- | --- |
| Existing file during startup | Register a conversion request just like a newly observed change. |
| Created or changed file | Register when its extension matches. |
| Changed existing directory | Do not schedule subtree discovery solely for a directory metadata change. |
| Renamed file | Invalidate the old path; register the new path if mapped. Renaming to an unmapped extension only invalidates old work. |
| Created or moved-in directory | Resolve configuration in its new ancestor context, ensure ongoing recursive monitoring of the new subtree, including future descendants, and schedule background discovery of all existing mapped files for normal conversion queueing. Operating-system notifications alone do not guarantee events for its existing descendants. |
| Renamed directory | Invalidate states under the old path and discover the new subtree. |
| Deleted file or directory | Remove the file's entry from the per-file state dictionary; for a directory, remove descendant entries as well. Leave queued commands in place: the worker discards them when their path has no dictionary entry. Do not enqueue a conversion or lock retry for deletion, and do not delete generated outputs. |
| Watcher error or buffer overflow | Log the failure, re-establish watching as needed, and schedule a full recovery scan. |

Normalize file identities to absolute paths and compare case-insensitively on Windows. Directory-prefix checks must use path-segment boundaries, not simple string prefixes. Case-only renames remain valid observations. No content hashing or filesystem-level hard-link deduplication is required.

Callbacks only classify and register events or request scans; they do not wait for debounce, probe locks, launch converters, or traverse directories. Metadata reads must be short and failure-tolerant. A file disappearing during registration is invalidated/ignored, not treated as an application crash. When a transient metadata read fails but the file may exist, retain the observation using the observation time as a documented fallback and let the worker classify the file later.

Serialize scan requests and coalesce redundant subtree/full scans so watcher errors cannot create concurrent unbounded directory scans. A recovery scan conservatively resubmits all matching files, including ones previously converted, and invalidates paths confirmed absent in successfully enumerated portions. Do not treat an inaccessible subtree as empty. This policy may repeat conversions but avoids trusting incomplete change history. Failure to re-establish root watching produces an explicit monitoring-failed state and GUI diagnostic; do not silently pretend monitoring continues or retry indefinitely in a tight loop.

## 6. File state and command publication

Each immutable dictionary value records:
- The latest observed filesystem modification time in UTC, capped at the UTC observation time when the filesystem timestamp is in the future.
- A revision assigned from a process-wide increasing sequence, never reused while the process is running.
- The monotonic time of the latest observation.

Each immutable queue command records the normalized file path, captured revision, UTC creation time for diagnostics, monotonic creation time, and earliest eligible time equal to creation plus two seconds. A lock-retry command preserves the current file revision but has a new creation time and eligibility time.

Use a concurrency-safe dictionary and a thread-safe FIFO queue supporting many producers and one reader. A short publication gate coordinates state replacement/invalidation and queue publication so a newer published state cannot be left without its command. Never perform file I/O, waits, process launch, or UI calls while holding this gate. A queue rejection during normal operation is an infrastructure fault, not a notification to drop silently; rejection after shutdown begins is expected.

Every accepted creation/change/discovery observation allocates a new revision, replaces the path's state, and enqueues its command as one coordinated operation. Deletion removes the dictionary entry under the same coordination; absence of an entry invalidates every pending command for that path without searching or editing the queue. Revision equality is authoritative: filesystem timestamps are retained as requested but cannot establish command freshness because preserved, coarse, or regressing timestamps are legal. Globally unique revisions avoid an old command becoming valid again after removal and recreation of the same path.

The v1 queue is unbounded so watcher callbacks do not block and requested commands are not silently dropped. This is an explicit memory limitation under sustained overload: stale commands still occupy queue space until consumed. Capacity limits, persistent queues, priority scheduling, and replacement with a keyed coalescing scheduler are separate future decisions. Remove terminal dictionary entries only if their revision still matches; never remove a newer observation during completion of an older command.

## 7. Single-worker algorithm

One logical background consumer runs outside the UI thread, with at most one converter process active. Asynchronous waits need not remain on one OS thread; concurrency must remain one. For each dequeued command:

1. Exit promptly if cancellation is requested. Look up the path in the per-file state dictionary; if no entry exists, discard the command without probing the file or creating a retry. Also discard a command whose revision is stale.
2. Wait cancellably until its two-second monotonic eligibility time. Commands already old enough need no extra delay. Recheck dictionary presence and revision after waiting; discard the command if its entry was removed or superseded during the wait.
3. Verify that the path is still an eligible regular file inside the allowed tree. A missing file removes the state only if its revision still matches, and the command is skipped. Do not launch work for a deleted or unmapped input.
4. Probe exclusive access using open-existing-only mode, read access, and no file sharing. Never use a mode that can create, replace, append to, or truncate the input. Exclusive access succeeds only when an actual handle to the existing file is returned; a missing file or parent directory is not a successful probe. Do not require write permission merely to read a source file. Close the handle immediately on success. A preflight existence check does not replace handling disappearance during the open operation itself.
5. For a sharing/lock violation only, coordinate another freshness check and append a new command for the same current revision with creation time now and a fresh two-second delay. A stale command must not retry itself or overwrite a newer revision. There is no retry count limit; other queued files can proceed after this command is requeued.
6. If the file or parent directory disappears before or during the exclusive open, conditionally remove only the matching revision's dictionary entry and discard the command: do not recreate the file, enqueue a lock retry, or start conversion. Permission failures and other non-sharing I/O failures are logged as preparation failures and are not endlessly retried. A later real event or recovery scan may try again.
7. After releasing the probe, recheck freshness and cancellation and claim this revision for conversion under the short coordination gate. A newer event arriving after the claim remains independently queued and is not canceled by this conversion.
8. Select the nearest local configuration snapshot for the file's directory, merge the cached global layer unless `ignoreGlobals` is true, expand complete file-argument tokens, apply simple quoting, and attempt the configured converter launch without custom program lookup.
9. On completion, conditionally remove only this revision's terminal state. Continue with the next command regardless of a particular converter's failure.

Lock retries do not represent new file modifications and therefore do not allocate a new file revision. Diagnose the first lock wait and eventual recovery without logging every polling attempt. A later observation invalidates earlier retry commands in exactly the same way as other stale commands.

FIFO eligibility waiting can delay ready work behind a newer head command; this head-of-line behavior is accepted for the requested architecture. Conversion duration can delay all later files. There is no hard upper bound on conversion latency.

The exclusive probe is not a transaction: another process may reopen or change the file between probe release and converter access. New observed changes queue another conversion. This design does not guarantee a consistent input snapshot, exactly-once execution, or identical output under concurrent writes. A snapshot-based converter contract would be a different feature.

## 8. Process execution and logs

For an eligible claimed input:
1. Publish `Converting {absolute input path}...` to the main log.
2. Expand and simply quote argument tokens, then attempt the configured process launch in the application directory without an additional console window; do not perform custom program lookup.
3. Wait asynchronously for completion while keeping the main window responsive.
4. Exit code zero publishes exactly `Converted`; any nonzero code publishes `Failed {return_code}`, followed by captured standard error if nonempty and a truncation notice if applicable. The preceding conversion-start line identifies the file because conversions are sequential.

A launch, macro, or preparation failure has no invented return code. Log the affected input, failure stage, and useful exception message separately; do not emit `Converted` or a numeric process-failure line when no process exit code exists. Normal nonzero converter exits and launch failures are not automatically retried; a new observation or recovery scan can submit the file again.

Drain redirected standard output and standard error concurrently and asynchronously to avoid pipe deadlock. Discard standard output. Capture at most the first 65,536 UTF-16 code units of standard error, avoiding a split surrogate pair, and continue draining discarded excess. Report truncation on failure. Decode standard error using the Windows system ANSI code page by default or UTF-8 if the selected extension has `utf8errors` set to true. The converter is responsible for emitting the chosen encoding. Do not publish standard error on successful exit or cancellation. Durable converter-output capture is out of scope.

Waiting covers the launched program or script's foreground command. A converter that detaches work must itself wait for its child and propagate its final exit code; otherwise successful process exit does not prove conversion completion. No conversion timeout is imposed in v1, so a hung converter blocks subsequent conversions until application shutdown.

Every visible log line receives the local-time prefix `[HH:mm:ss] `. Background producers dispatch through the Eto application asynchronous UI invocation mechanism required by [the UI guidance](application-design.md#ui-and-logging). Retain at most 1,000 entries, evict oldest first, and scroll to the newest entry. Long or multiline diagnostic text must not bypass this entry limit. Preserve selectable/copyable read-only text, monospace presentation, and responsive resizing.

The Clear button immediately removes retained and displayed log lines without confirmation or an additional log entry. Later messages remain visible; clearing does not reset the error indicator or affect monitoring.

## 9. Shutdown and failure boundaries

The Close control and normal window-close action converge on one application-lifetime shutdown coordinator. Preserve the existing requirement that Close quits the Eto application. Begin cancellation before disposal, stop/dispose the watcher, stop scan production, reject new registrations, complete the queue, cancel eligibility/retry waits, and discard pending commands. Do not wait for the full backlog. Complete coordinated asynchronous teardown before final application exit rather than launching fire-and-forget cleanup that can be interrupted by process termination; keep UI message processing responsive during teardown.

If a converter is active, request termination of its process tree through the Windows process adapter and asynchronously observe/reap its exit. Failure to terminate is diagnosed where possible; detached or escaped descendants cannot be guaranteed to terminate. Do not misreport cancellation as a successful conversion. UI shutdown must not deadlock waiting for a worker that is dispatching UI logs; stop UI log dispatch once its lifetime ends.

An unexpected worker/infrastructure exception must become a visible monitoring-failed state, not an unobserved background task exception. Per-file failures remain isolated. Queues and pending work are in memory only; after restart, startup discovery reconstructs conversion requests.

Converters must not generate or modify mapped inputs indefinitely. Arbitrary external commands make universal output-loop detection impossible. Use unmapped output extensions or write outputs outside the watched tree. Cycle detection is out of scope and this limitation must be documented.

## 10. Implementation boundaries and execution checklist

Keep configuration validation, path/macro handling, file-state coordination, queue processing, process execution, and UI logging behind independent responsibilities. Business logic must not depend on Windows controls. Isolate Windows command-interpreter launching, lock-error classification, and process-tree termination behind platform adapters. Use injectable clocks, filesystem probes, process runners, and log sinks for deterministic tests.

Implement in this order:
1. Establish the Windows GUI project and test project, respecting repository UI/platform constraints, producing [gfwdog.exe](../../gfwdog.exe), and deploying [settings.json](../../settings.json) beside it; record verified build/run/test commands only after project configuration exists.
2. Implement strict configuration validation, path resolution, argument tokenization, and macro expansion with focused tests.
3. Implement immutable file state, coordinated publication, FIFO queue, unique revisions, monotonic timing, and deterministic worker tests.
4. Implement exclusive-read probing, conditional retry publication, deletion handling, and safe state cleanup.
5. Implement simple executable and CMD/BAT process launching, whole-token file classification, space-only quoting, exit-code handling, pipe draining, and cancellation; no custom program resolver or advanced escaping in any v1 queue.
6. Implement watcher lifecycle, initial/subtree/recovery scans through depth 15 from the watched root, rename handling, and observable failure states.
7. Connect services to the required Eto window and bounded asynchronous log projection; integrate coordinated Close/window-close shutdown.
8. Add end-to-end Windows acceptance tests and user configuration documentation, then verify the target build is warning-free and GUI-only.

## 11. Acceptance scenarios

| Scenario | Required observable result |
| --- | --- |
| Different launch/application directories; no path argument | Watch the launch directory; read configuration and run the converter from the application directory. |
| Explicit relative watched path | Resolve against the captured launch directory without changing the process working directory. |
| Configuration validation | Reject missing/invalid root configuration, unquoted JSON keys, normalized duplicate mappings, unknown properties/macros, and malformed template quoting with actionable GUI diagnostics. Resolve nearest local configurations in nested directories; isolate an invalid descendant branch with one diagnostic while siblings continue. |
| Initial recursive scan | Existing mapped files in root and ordinary directories through depth 15 convert without being edited; unmapped files and files below the depth boundary do not. |
| Change during discovery | No loss caused by enabling the watcher after enumeration; startup/watch duplicates with superseded revisions do not all execute. |
| Rapid notifications | With an idle worker and fake clock, notifications at 0, 0.3, and 0.8 seconds cannot launch before 2.8 seconds; only the newest still-pending revision executes. |
| Preserved/future timestamps | Same or older filesystem timestamps still create distinct revisions; future timestamps are capped; debounce uses monotonic elapsed time despite wall-clock changes. |
| Locked input | A sharing-locked file requeues after its probe and retries no earlier than two seconds later, while another already-ready file can execute; unlocking eventually permits conversion. |
| Event during lock retry/completion | An older retry or completion never overwrites/removes a newer revision or resurrects deleted state. |
| Same-path recreation | Old commands remain stale after deletion and recreation even if filesystem timestamps repeat. |
| Event during conversion | At most one process runs; a newer revision stays queued and converts after its own eligibility time. |
| Rename/delete/move-in | Stale old-path work is skipped; new mapped paths and files inside moved-in directories are discovered; deleting input does not delete output. |
| New directories during execution | Create a nested directory tree after startup: mapped files subsequently added or modified at every new level are converted without application restart. |
| Files already present when subtree monitoring begins | Copy or move in a populated directory, or create files before its notification is processed: recursive discovery queues every existing mapped file, even without individual file notifications. Files and further subdirectories added during discovery are also observed; unmapped files remain ignored. |
| Deletion with pending commands | The deletion handler removes the per-file dictionary entry; queued commands are discarded when dequeued or after their eligibility wait, without exclusive-open attempts, conversion, or retries. |
| Disappearance during exclusive probe | Delete the file or its parent after a successful existence check but before exclusive open: the probe reports absence rather than success, leaves the input absent, removes only matching state, and does not launch or retry conversion. |
| Non-creating exclusive probe | Verify the probe uses existing-only read access with sharing disabled; probing a missing input never creates an empty file, and probing an existing input never changes its contents or length. |
| Macros | Verify root/nested paths, spaces, Unicode, mixed-case extension, adjacent macros, empty arguments, repeated macros, literal percent at the expansion layer, different watched root, parent segments, and cross-volume relative-path failure. Every token containing a file macro is one whole file argument, including its literal suffix; the two-file example and full-token quoting are covered. |
| EXE and CMD/BAT | A stub records the expected arguments and application working directory and returns configurable zero/nonzero codes; program/script paths and file arguments with ordinary names, Unicode and spaces work. Selection uses standard process launching, without custom lookup or suffix ordering. |
| V1 argument limitations | Documentation states space-only quoting and the absence of custom program lookup, advanced escaping, guaranteed special-character preservation, pre-launch special-token validation and shell-injection protection; these are excluded from all v1 queues rather than required tests or blockers. |
| Process output | Large simultaneous stdout/stderr output does not deadlock or grow an in-memory capture buffer without bounds. |
| Failure isolation | Missing converter, access denial, removed input, and nonzero exit do not stop later valid conversions. |
| Recovery | Simulated watcher overflow triggers a logged recovery scan and catches files created during the gap; repeated scan requests coalesce; inaccessible subtrees are not treated as deletions. |
| Shutdown | Closing during eligibility delay, locked-file retry, scan, or a long-running converter cancels pending work, attempts active-tree termination, and does not freeze or access disposed UI controls. |
| UI and deployment | Warning-free Windows x64 target build; GUI-only launch; centered resizable 980 by 450 window; path-derived trailing-preserving title; required spacing, right-aligned Close, selectable scrolling log, and no more than 1,000 retained entries. |

Real filesystem/command-interpreter integration tests complement fake-clock worker tests; operating-system watcher delivery is not precise enough to prove the debounce algorithm using wall-clock sleeps alone.

## 12. V1 program-launch and filename limitations

- These limitations apply to all three work queues, including stabilization and final acceptance. Custom program lookup and robust shell escaping are not deferred v1 features; adding them requires a separate post-v1 decision.
- Program selection uses [standard process launching](watch-conversion-spec.md:91). There is no application-defined search-path traversal, application-directory priority, extension probing, resolver cache or executable preflight. Use an explicit full path and script extension when reliable program selection matters.
- Each token containing any file/name/path macro is one complete file argument, including all literal text. Only after expansion is that entire value quoted when it contains spaces; multiple such tokens remain separate arguments. File classification neither validates path existence nor reinterprets a literal prefix as an option/value separator.
- The supported launch domain is ordinary filenames, Unicode and spaces. Quoting is intentionally simple. Embedded quote handling, special trailing-backslash quoting cases, shell metacharacters such as ampersands, pipes, redirection signs, parentheses, percent and exclamation marks, and environment-expansion interactions are outside the v1 guarantee. Template parsing and literal-percent expansion remain defined, but do not imply safe transport of arbitrary expanded values through a command interpreter.
- There is no required pre-launch rejection or sanitization of unsupported characters and no shell-injection protection guarantee. In particular, command scripts may reinterpret such data as commands or variable expansions. Use trusted configuration and trusted filenames only; do not use v1 on directories populated by untrusted parties. Unsupported-character behavior is not a successful-conversion or safe-failure acceptance requirement.
