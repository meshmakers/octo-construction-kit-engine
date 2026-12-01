# Archive lifecycle logging

What the archive lifecycle service (`ArchiveLifecycleService`, `Runtime.Engine.StreamData`) writes to the service logs
when the activation of an archive fails, and where the details are.

## Rule

A failed CrateDB table provisioning (activate, retry activation, and the column reconciliation of an already activated
archive) writes **no archive id and no engine message at Warning or above**. The asset repository calls the same
service on the archive method path and on the deprecated REST/mutation fallback path; a caller there must not learn a
target id through the service logs, and a CrateDB message may name the table, which is derived from the archive id.

| Level | Line | Carries |
|-------|------|---------|
| Error | `Provisioning the CrateDB table of an archive failed (was {FromStatus}, {ExceptionType}) ...` | previous status, exception type |
| Debug | `Failed to provision Crate table for archive {ArchiveRtId} (was {FromStatus})` | archive id, the exception with its message and stack |
| Error | `Recording the Failed status of an archive after an activation error failed ({ExceptionType}) ...` | exception type (only when the bookkeeping write fails too) |
| Debug | `Failed to record Failed status for archive {ArchiveRtId} after activation error` | archive id, the bookkeeping exception |

## Where the diagnosis is

- `Archive.StatusReason` on the archive (`Provisioning the CrateDB table failed: <engine message>`), readable by callers
  with access to the archive (an already activated archive keeps its status and gets no reason);
- the audit event of the transition to `Failed` (`IArchiveAuditTrail`), with the engine message;
- the trace: activity `archive.activate` with the tag `streamdata.archive.rtid` and the error status;
- the Debug lines above (`Logging:LogLevel:Meshmakers.Octo.Runtime.Engine.StreamData.ArchiveLifecycleService=Debug`).

The caller still gets `ArchiveActivationFailedException` (`STREAMDATA_ACTIVATION_FAILED`) and the archive goes to
`Failed` as before. Tests: `ArchiveLifecycleServiceLoggingTests`.

## Not covered

Other lifecycle lines (computed columns, hidden-column re-validation, rollup watermarks) still name the archive id; the
metric label `archive` and the activity tag are not log lines.
