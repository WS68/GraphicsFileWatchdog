# Operation and guarantee boundaries

This guide describes the implemented behavior and the remaining v1 boundaries, not every detail of the [specification](internal/watch-conversion-spec.md). Watcher errors, including buffer overflow, trigger recovery: the old subscription is released and a new one is enabled before a full recovery scan is requested. If re-establishing the root subscription fails, the application enters a terminal **monitoring-failed** state with a GUI diagnostic and makes no automatic further attempts; that failure does not close the application or clear the queue.

For global `settings.json`, optional watched-root `.gfwdog.json`, converter arguments, macros, and examples, see [Configuration and argument templates](configuration-and-arguments.md).

## Start the application

Run `gfwdog.exe` with zero or one positional directory argument:

- With no argument, the watched root is the process launch/working directory captured at startup.
- With one argument, that directory is resolved against the captured launch directory. Quote it according to normal Windows command-line rules if its path contains spaces.
- Additional positional arguments, an invalid or inaccessible root, or startup configuration errors are reported in the application window; monitoring does not start after a root/configuration startup failure.
- The application version number is displayed at the bottom center of the main window.

The `-i` and `--initial-message` options have been removed and are reported as startup errors; they must not be passed. After initial discovery completes and the command worker observes an empty queue, the log always reports `All files processed.` once, including for an empty initial directory. This is a best-effort idle notification, not a guarantee that every conversion succeeded or that no later changes will occur. Rare races may prevent the notification.

The launch directory, application directory (the directory containing `gfwdog.exe`), and watched root are independent. Global `settings.json` is read from the application directory; optional `.gfwdog.json` is found in the nearest directory or ancestor within the watched tree. When a local file is selected for use, the log reports `using <full path>` once for that file. The local file is resolved on first discovery of a directory, and global settings are read once per run. Configuration edits in the root or known directories require restart; newly discovered subdirectories use their current local files. An invalid local file in a subdirectory skips that branch with a diagnostic, while a root/global startup error prevents monitoring. The converter's working directory and base for explicit relative executable paths remain the application directory. Changing the process working directory is not part of path resolution.

## What is monitored

The recursive watcher is enabled before startup discovery begins. Startup discovery and watcher events overlap so changes during enumeration can be observed; duplicate pending observations are invalidated by revisions. Existing files are submitted through the same path as later changes. Only regular files whose final extension matches a configured mapping are candidates.

Discovery is limited to directory depth **15 relative to the watched root** (root is depth 0). Files directly inside a depth-15 directory are included; depth-16 directories are not traversed. The same root-relative limit applies when a new subtree is discovered; moving or creating a subtree does not reset the budget, and local `.gfwdog.json` files beyond the depth limit are not read. The watcher is intended to monitor new ordinary subdirectories while the application runs and to discover mapped files already present when a subtree is processed. A change notification for an existing directory alone does not trigger a subtree scan; creation and renaming of directories still trigger discovery. `.gfwdog.json` events do not trigger conversion and do not reread configuration.

Enumeration results, including inaccessible areas, are used in recovery reconciliation. A full recovery scan re-registers matching files that it finds, including files converted earlier, so a conversion may run again. State is removed only when a path's absence is confirmed in the examined portion of the tree; an inaccessible branch is not treated as empty, and a newer concurrent revision is not removed. Scan requests are serialized and redundant requests are coalesced. A separate visible log entry for every inaccessible descendant is still not guaranteed, so do not assume that every inaccessible subtree is diagnosed individually.

## Change handling and conversion order

Each accepted observation replaces that path's current revision and adds a command to an in-memory, unbounded FIFO. A pending command becomes eligible after a **two-second monotonic debounce** from its observation; a newer observation supersedes older pending work for that path. The worker rechecks freshness after waiting. There is one logical consumer and at most one active converter process. A change observed while a conversion is running remains queued for later processing.

If the input is locked with a sharing violation, the worker requeues the same current revision with a fresh two-second delay. There is no retry-count limit. The worker does not log every retry attempt; diagnostics report the initial lock wait and eventual recovery. Missing inputs are discarded rather than created; permission and other non-sharing preparation failures are reported and are not endlessly retried. A later real observation or recovery scan may try again.

The FIFO has no capacity bound. Under sustained overload, stale commands can consume memory until dequeued. FIFO eligibility waiting can also cause head-of-line blocking: a not-yet-eligible command at the head can delay ready work behind it, and a long-running converter delays every later conversion. No hard conversion latency bound is provided.

## Diagnostics and process behavior

The GUI log reports conversion starts and outcomes, preparation/launch failures, and visible monitoring/infrastructure failures. An infrastructure failure is distinct from an error in an individual conversion: an unexpected discovery or worker failure, or an unexpected rejection of a newly published command during normal operation, is surfaced as **monitoring-failed** (not as a watcher reconnect). An expected rejection of new work during shutdown is not such a failure. A converter preparation or launch failure, or a nonzero converter exit code, remains an error of that individual conversion. Standard output and standard error are drained concurrently to avoid pipe deadlock; standard output is discarded. After a nonzero exit, captured standard error appears after the failure entry. At most the first 65,536 UTF-16 code units are retained, without splitting a surrogate pair; excess is drained and a truncation notice is logged. Successful conversions do not display standard error. The log still retains at most 1,000 lines. Error decoding defaults to the Windows system ANSI code page; the optional per-converter `utf8errors` setting selects UTF-8. Output is not retained durably.

The application waits for the configured foreground program or script. A converter that detaches child work must wait for that work itself and return its final result; otherwise the application's observed process exit does not establish that conversion is finished. There is no conversion timeout. A hung converter can therefore hold the single worker and block subsequent files until shutdown is requested.

On a watcher error, including a buffer overflow, the application releases the old subscription and enables a new one before requesting a full recovery scan. The log reports the restored monitoring and the requested scan; restoring the subscription does not mean the scan has completed. If re-establishing the root subscription fails, the resulting **monitoring-failed** state is terminal: the GUI reports the diagnostic, no automatic further attempts are made, and the application neither closes itself nor discards the queue.

## Close and restart

Use the **Закрыть** button or close the main window; both start the same coordinated shutdown. New commands are rejected, the watcher is stopped, scans are cancelled, and then the worker is cancelled and the pending backlog is discarded rather than awaited in full. Closing during recovery prevents a late-created subscription from resuming monitoring. If a converter is active, the application attempts to terminate its process tree and observes its exit; this is an attempt, not a guarantee, and termination of detached or escaped descendants cannot be guaranteed. A failure to stop the process is written to the log and is not reported as `Converted`. Cancellation must not be interpreted as a successful conversion.

The queue and per-file pending work are memory-only. Closing or restarting discards pending commands. On a later start, startup discovery can submit matching files again; this is not a durable queue or a guarantee that every prior request will run exactly once.

## Guarantees and non-guarantees

The file lock probe is an exclusive open of an existing input, not a transaction or snapshot. The file may be reopened or changed after the probe and before the converter reads it. New observed changes can queue another conversion, but the application does **not** guarantee exactly-once execution, a consistent input snapshot, or identical output under concurrent writes.

The application does not impose a timeout, bound converter duration, or capture converter stdout/stderr. It cannot guarantee completion for converters that detach work without waiting, nor termination of escaped/detached child processes on Close. In-memory work is not persisted across application exit.

There is no universal output-loop detection, inferred output exclusion, automatic output deletion, or configurable exclusion policy in v1. A converter that writes mapped inputs inside the watched tree may trigger further observations or a conversion loop. Prefer writing outputs outside the watched root or using extensions that are not mapped. The application does not delete generated outputs when an input is deleted.

Program selection uses standard process launching: there is no application-defined executable search, suffix probing, or preflight existence check. Use an explicit full program path when deterministic selection matters. V1 argument handling uses simple space-based quoting and does not provide advanced escaping, guaranteed transport of shell-sensitive characters, pre-launch special-character rejection, or shell-injection protection. CMD/BAT scripts may reinterpret such characters. Use only trusted configuration and trusted input names; do not treat this launcher as a security boundary.

## Evidence and scope

These boundaries follow the implemented-source and discrepancy map in **P033** and the gate record in **P032** in the [task plan](../plans/task_plan.md) as historical basis, together with later accepted records [P038](../plans/task_plan.md), [P039](../plans/task_plan.md), [P041](../plans/task_plan.md), [P049](../plans/task_plan.md), [P051](../plans/task_plan.md), [P052](../plans/task_plan.md), and [P055](../plans/task_plan.md) covering recovery, watcher failure handling, shutdown, script arguments, and GUI behavior. The operational and launch contracts are in [specification sections 2 and 5–9](internal/watch-conversion-spec.md#2-paths-and-startup), [section 12](internal/watch-conversion-spec.md#12-v1-program-launch-and-filename-limitations), and the rest of sections 6–9. P033 records that P032 was accepted with the specified narrow historical-test-risk exception; that exception did not assert a cause or fix for the earlier intermittent test failures and does not remove other limits described here.
