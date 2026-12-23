# Server–worker protocol models

TLA+ models of how the server and a worker agree on who is running what: assignment, completion, reconnects, readiness, host re-checks and cancellation. They exist because this protocol fails in interleavings nobody thinks to test — the 2026-11-18 queue drain was one — and TLC explores every interleaving of a small configuration exhaustively.

Run everything with `scripts/check-protocol.sh` (Java and `tla2tools.jar` v1.7.4: the Arch AUR package `tla-tools`, or the script downloads it).

`WorkerProtocol.tla` models the protocol as built: fenced sessions with reported worker state. Every property must hold, and every design element must be load-bearing (replacing it with its realistic alternative must break a property).

## Why it exists

On 2026-11-18 two workers each failed ~15 queued jobs in milliseconds while really running one job the server had stopped tracking. A worker reconnected mid-job; its buffered `JobCompleted` was replayed before its `Reconnect`, dispatched the next job, and `Reconnect`'s snapshot — taken before the worker had processed that assignment — failed it as lost while the worker ran it. Busy rejections, `RecheckHost` and a blocked diagnostic's `Ready` then looped the rest of the queue into Failed. A model of that protocol (`WorkerProtocolLegacy.tla`, in git history at ad74449) breaks every safety property below; this one is what replaced it. `WorkerReconnectTests` reproduces the incident against a real worker.

## The protocol

1. **Per-worker serialization on the server.** One async lock per worker around connect/supersede, `Resume`, state reports, results, hand-backs, dispatch to that worker, cancel, and the operator's diagnostic, with the fence check inside it. This is what lets the model treat each server handler as one atomic step.
2. **Session epochs without clocks.** A connection is identified by (process instance, a GUID made at start; connection counter, per process), bound into the signed challenge. A later connection of the same process supersedes the current one; so does a process instance not yet superseded, which *retires* the old instance — its handshakes are refused from then on. Anything on a fenced connection is refused with a distinct `Fenced` answer; the worker reconnects rather than counting it as a handshake failure.
3. **Worker state, not events.** The worker reports `{activity, job, diagnostic status, hold}` after every change. A hold is the worker taking no new jobs whatever it is doing (it is shutting down, say); while one is set it hands back any assignment, and a job it is running carries on (except that a worker an operator has set to punt while in use has its running job punted when that hold appears, a punt the model leaves out: see Modelling choices). One kind, someone using the machine, is advisory: an operator can set the worker to take jobs regardless, and then the server doesn't count that hold and each assignment says to take it anyway. In model terms such a hold is no hold at all, so the model leaves it out. The server derives readiness: resumed session ∧ reported idle, healthy and not held ∧ no diagnostic owed ∧ nothing Running for it. There is no `Ready` message. The implementation adds two server-side gates the model leaves out: a launcher-run worker on a stale bundle (which is about to drain and exit for an update), and a worker an operator has paused, are not ready; and the operator's setting to take jobs even while in use makes that hold appear or vanish without a report, as a pause does. A pause only withholds dispatches, which no safety property depends on, and clearing it dispatches like any other readiness edge. So the implementation's readiness matches the model's `Ready`, and `WorkerNotStranded` holds, only for workers neither gate holds back. A drain (`DispatchHold`, for a deploy) withholds every dispatch, fleet-wide, but holds back no worker's readiness, so it leaves that match alone; releasing it dispatches. Dispatch also checks, per job, that a ready worker has room on its disk for it (or can make room by deleting workspaces and git mirrors), which the model leaves out too: a job no ready worker has room for waits as one no ready worker qualifies for does. Room changes with what workers report, so a free-space report that changes it, a workspace-usage report and a workspace or mirror deletion each dispatch, like any other edge; a job's need changes as runs of its script finish, whose results dispatch anyway.
4. **`Resume`** is the first message on a connection: the worker's state plus its unacknowledged results, sent under the worker's state lock. The server applies the results idempotently — host re-checks and notifications only on a real status transition — then reconciles: a job Running for the worker that it didn't mention is re-queued if the same process had it (it never arrived) and failed as lost only if the process changed; a job the worker reports that the server no longer has gets `CancelJob`.
5. **Hand back, never fail, on collision.** An assignment the worker can't take goes back with `RejectJob` and is re-queued — but never the job the worker reports running.
6. **The server says when it gives up**: failing or cancelling a job the worker may be running sends `CancelJob`.
7. **Diagnostic requests are never folded** into a diagnostic already running: one that arrives during a diagnostic gets a fresh one afterwards.
8. **Edge-triggered dispatch**, as today: every handler that can change readiness or the queue — `Resume`, state reports, results, cancel, and in the implementation a priority change, a mode change that stops holding a worker back (an unpause, or taking jobs even while in use), a drain's release, or a report that changes a worker's disk room — runs dispatch afterwards.
9. **The worker acts only on invocations from its current connection.**
10. **A punt waits for the run to stop.** Punting marks the worker's current run of the job and sends `CancelJob`; the job stays Running for the worker until the worker reports that run over. Stopped (`Cancelled`), it is queued again; finished anyway, it completes. Resume tells a worker still running a punted run to stop it, and queues again a punted job the worker no longer has, whichever process had it. So the stopped run and the next never overlap.

### What the model doesn't prove

Two elements are kept although the model shows them saving churn rather than correctness: the counter ordering within a process, and instance retirement. Without either, a late handshake can take the session from the worker's live connection; the live connection is then fenced, reconnects, and takes it back, and heartbeats and `Resume` repair everything else. In a bounded run that churn runs out the connection budget, which is all TLC can show. They stay because they're cheap and because without retirement two processes sharing a key would take turns superseding each other forever.

Docker leftovers are outside the model too: `ReportDockerLeftovers`, `DockerLeftoverDeleted` and the server's `DeleteDockerLeftover`/`DeleteDockerLeftovers` are accepted from the current session but touch neither readiness nor dispatch, unlike the workspace usage and deletion messages they resemble, so they take no worker lock and dispatch nothing. `RecordWorkspaceDeletion` is outside it as well: history that nothing is decided by. It takes the worker lock only so that a record sent twice is stored once.

Revoking a worker is outside the model: it deletes the worker, so the server stops tracking a run the worker may still be going with, which `NoUntrackedRun` rules out for a worker that exists. The server sends `CancelJob` first and then fails the worker's running jobs as lost rather than queue them again, so a run still going can't overlap a rerun.

### Implementation obligations

The model takes these for granted; this is where the C# makes them true.

- **Handlers are atomic.** `WorkerSessions` holds one async lock per worker; every hub handler that reads or changes a worker's state, dispatch to it, cancel and the operator's diagnostic run under it, with the fence check inside.
- **Invocations from the current connection only.** The worker builds a fresh `HubConnection` per transport, and registers its handlers on that connection alone, so an invocation is always from the session it arrived on (`WorkerService.HubSession`). Handlers post to the session's inbox, processed in order; those that change the worker's state, and cancel, wait for the state lock — so an invocation that arrives during Resume waits rather than being dropped — and act only if their session is still current and resumed. A cancel matters here as much as an assignment: it names only the job, and the same job may be running again on this worker since, after a punt.
- **Nothing changes during Resume.** The worker holds its state lock from the Resume snapshot until the answer (`WorkerService.SyncAsync`).
- **Ordered reports.** A state change and the report of it happen under the worker's state lock, onto the session's single ordered outbox; reports also carry a sequence number, and the server keeps the highest.
- **Ordered sends.** `WorkerMessenger` keeps one queue per connection, written under the worker's lock and drained by one task, so an `AssignJob` and the `CancelJob` after it arrive in that order, and no lock waits on a stalled connection.
- **Retirement** keeps the last 16 superseded instances per worker, in memory; a server restart forgets them, which costs nothing but a possible round of churn.
- **Locking.** The global dispatch lock is taken before a worker's lock, never inside it; handlers dispatch after releasing the worker's lock.
- **Heartbeat** is an invocation answered Ok or Fenced, with a timeout; either failure starts a new session.
- **Outcomes carry an assignment id** (`Job.AssignmentId`), so a stale completion or hand-back can't touch a later assignment; a requeue clears the job's worker, start time, assignment and instance. The assignment id is the model's `run`, and what implements its hand-back guard.
- **A punt is the assignment it was for** (`Job.PuntAssignmentId`): pending only while that is still the job's assignment, so however else the run ends — a hand-back, a cancel, a completion — nothing of the punt is left for the next run.
- **Outcomes are kept until acknowledged** (`WorkerProtocolState`), apart from the lossy log buffer. They don't survive a process restart, which Resume treats as a different instance (`Job.WorkerInstanceId`).
- **Every exit from a job records an outcome**, atomically with going idle, so the same instance never comes back idle without having said what became of its job.
- **Server restart** drops every connection; workers resume and rebuild the session state. Whether a diagnostic is owed is persisted (`Worker.DiagnosticOwed`), set in the same transaction as the Failed that caused it.
- **Errors as values.** Calls answer `SessionAnswer` rather than throwing, so the worker tells a fenced session from a server fault without parsing messages.

### Model action ↔ code

| Action | C# |
| --- | --- |
| `SrvConnect` | `WorkerHub.Connect` + `Authenticate` → `WorkerSessions.TryStart` (`SessionEpoch.Supersedes`) |
| `SrvResume` | `WorkerHub.Resume` |
| `SrvState` | `WorkerHub.ReportState` |
| `SrvResult` | `WorkerHub.ReportOutcome` → `JobScheduler.ApplyOutcomeAsync` |
| `SrvHeartbeat` | `WorkerHub.Heartbeat` |
| `SrvDispatch` | `JobScheduler.DispatchAsync` (readiness: `WorkerReadiness.IsReady`) |
| `SrvCancel` | `JobScheduler.CancelJobAsync` |
| `SrvPunt` | `JobScheduler.PuntJobAsync`; its requeue, `JobScheduler.ApplyOutcomeAsync` and `WorkerHub.Resume` → `RequeuePuntedAsync` (the requeue after a disk stop, `RequeueStoppedForDiskAsync`, isn't modelled) |
| `SrvOperatorDiagnostic` | `JobScheduler.RequestDiagnosticAsync` |
| `SrvDisconnected` | `WorkerHub.OnDisconnectedAsync` |
| `WConnect`, `WOnReply` | `WorkerService.OpenSessionAsync`, `SyncAsync`, `SendAsync` |
| `WOnAssign`, `WReportCompletion` | `WorkerService.OnJobAssignedAsync`, `FinishJobAsync` (`WorkerProtocolState.Assign`, `FinishJob`) |
| `WHold`, `WRelease` | `WorkerService.SetHoldAsync` (`WorkerProtocolState.SetHold`) |
| `WOnDiagnosticRequest`, `WDiagnosticStart`, `WDiagnosticDone` | `WorkerService.OnDiagnosticRequestedAsync`, `TryStartDiagnosticAsync`, `RunDiagnosticAsync` |
| `WHeartbeat`, `WAbandon` | `WorkerService.KeepAliveAsync`, `EndSession` |

Out of scope: waking sleeping workers (the server only sends wake-on-LAN packets; a woken worker connects like any other), sweeping Running jobs after a server restart, fencing artifact uploads (plain HTTP), log streaming (which needs only a current connection), the bundle-update drain, priorities beyond one competitor, the competitor being cancelled.

### Modelling choices

- One worker W in full, plus an optional competitor that takes and finishes queued jobs, so double runs are observable. It's off in most configurations because it would mask a stranded W.
- Connections may drop, go silent while both ends think they're up, be timed out by the server while working, or have their handshakes arrive late and out of order. The worker may restart. Within a connection, replies may overtake queued invocations: the SignalR client's symbols (`invocationMessageChannel`) are consistent with invocations running on their own loop, which is an assumption, not a reading of its code.
- Diagnostics come back Healthy or Unhealthy (bounded), with the retry loop.
- The worker's reasons for a hold are one flag: what matters to the protocol is whether one is set. Holds are bounded, and each is eventually released (a restart releases it too, as a new process starts with none); a hold that never ends would strand the worker by design, which is why `WorkerNotStranded` asks only about a worker that isn't holding back.
- `MaxQueue` bounds how far the worker may run ahead of the server on one connection; it's a bound on the model, not a protocol rule.
- Results and assignments carry a run number (the assignment id), so a result applies only to the run it reports. Runs are counted only in configurations with punts (or `AltNoRunIdentity`): elsewhere every assignment is run 1, so those configurations keep the state space they had before runs were modelled, and lean on the hand-back guard as they did. That equivalence is argued, not checked: counting runs everywhere puts liveness out of reach.
- Punts are bounded and the operator's; nothing forces one. The implementation also punts on its own, for a worker set to punt while someone uses its machine, as often as someone sits down at it; such a job may be punted forever, so the model's liveness doesn't hold for it, and these punts are left out. Each is an ordinary punt, under the worker's lock, so the safety properties cover it as they cover an operator's. The forecast that refuses a punt which would come straight back, and naming the run by its start time, are UI and API matters the model leaves out. Left out too is the requeue of a job whose worker stopped it for disk: it is the punted run's requeue, on a `Failed` outcome instead of a `Cancelled` one, under the same lock and only while the job is still in that run, and it is bounded, at three such stops a job. A job not marked idempotent can be neither punted nor queued again so.

## Properties

| Property | Meaning |
| --- | --- |
| `NoUntrackedRun` | The server never silently gives up on a job the worker is still running. |
| `NoUnexplainedFailure` | A job is Failed only because the worker's run of it failed or its process died — never because the worker was busy when it arrived. |
| `NoSpuriousFailure` | A job is failed as lost only when the process it was assigned to has died and the live process doesn't have it. |
| `NoUnexplainedCancel` | A job is Cancelled only because someone cancelled it — never by a stop meant for another run of it, such as a punted one's. |
| `NoDoubleRun` | Two workers never run the same job. |
| `NotIncident` | The worker never runs a job the server failed as lost while the server considers it ready for more. |
| `AllJobsSettle` | Every job eventually reaches a final status (under fairness). |
| `WorkerNotStranded` | A connected, idle, healthy worker that isn't holding back is eventually seen by the server as ready (under fairness). |

`NeverRerunsAPuntedJob` checks that a punted job is queued again and run again. `NoSpuriousFailure` and `NotIncident` only bite where a job can be failed as lost, which takes a process restart; the restart configurations exercise them, and the witness `NeverLosesAJob` checks that they do. `NeverHandsBack` likewise checks that hand-back is exercised.

## Results

`scripts/check-protocol.sh`, TLC 1.7.4 on 32 shared cores: about 4 hours in full, about 70 minutes with `quick` (which skips `reorder`, `restart1`, `restart`, `punt-restart1` and the checks that need them). The punt configurations account for most of the growth.

| Check | Result |
| --- | --- |
| Base, stall, false timeout, cancel, operator diagnostic, unhealthy retry, competitor, cancel + operator diagnostic, competitor + operator diagnostic, hold, hold + operator diagnostic, punt, punt + competitor, punt + cancel, punt + stall, punt + hold, out-of-order handshakes (3 connections), restart with 1 job | every safety property and both liveness properties hold |
| Restart with 2 jobs; punt + restart with 1 job | safety holds; liveness at these sizes doesn't finish in reasonable time |
| Witnesses `NeverHandsBack` (operator diagnostic), `NeverRerunsAPuntedJob` (punt), `NeverLosesAJob` (restart, 1 job) | violated, as expected: the guarded paths are taken |

Each design element replaced by its alternative (deadlock checking off, so a bounded run exhausting its reconnects doesn't count):

| Alternative | Configuration | Breaks |
| --- | --- | --- |
| `AltReconcileBeforeResume` — a connection takes work as soon as it's accepted | base | `NoUntrackedRun` (the incident's shape) |
| `AltFailCollision` — a refused assignment is failed | operator diagnostic | `NoUnexplainedFailure` |
| `AltNoHandBackGuard` — a hand-back requeues the job W reports running | competitor + operator diagnostic | `NoDoubleRun` |
| `AltFailUndelivered` — Resume fails a job the same process never received | base | `NoSpuriousFailure` |
| `AltNoAbortOnResume` — Resume doesn't stop a job the server gave up | cancel | `NoUntrackedRun` |
| `AltFoldDiagnostic` — a request during a diagnostic is folded into it | operator diagnostic | liveness |
| `AltReadyFromTransitions` — readiness raised by completion transitions | cancel | liveness |
| `AltStateDoesNotDispatch` — a state report doesn't trigger dispatch | base | liveness |
| `AltNoInvocationEpoch` — W acts on an invocation from an older connection | stall | `NoUntrackedRun` |
| `AltClockEpochs` — clock epochs step back across a restart | restart, 1 job | liveness (the restarted process is fenced out for good) |
| `AltPuntRequeuesAtOnce` — a punt queues the job again when asked, not once the run has stopped | competitor + punt | `NoDoubleRun` |
| `AltNoRunIdentity` — a result applies to the job whichever run of it reported it | stall + punt | `NoUnexplainedCancel` (the punted run's resent Cancelled outcome cancels the rerun) |
| `AltHoldFromEvents` — the hold is a server-side flag that live reports set and clear, so Resume's state doesn't carry it | hold | liveness (a release made while disconnected is never heard, and the worker is held for good) |
