# Compatibility register

Code kept only so the server can still talk to workers on older worker protocol versions (`WorkerProtocol`; see CLAUDE.md, "Protocol compatibility"). Each entry lives under the version that retires it: once `WorkerProtocol.MinSupportedVersion` reaches that version, no worker that needs the code can connect, so it goes, along with the test that sends it an older worker's message.

`CompatRegisterTests` fails once the minimum reaches a heading here, naming what to delete. Delete the code, its test and the entry, then the heading once it's empty.

Compatibility code is kept for a month, not until every worker has caught up. A heading ends with the date its first entry was written, and a month after that date its entries are due: propose raising the minimum past them, naming any worker that still speaks the old version and so needs rebuilding or updating.

An entry names the code and says what it does for older workers:

```
## Until v3 (added 2026-12-01)

- `WorkerHub.ReportOutcome`: treats a missing `DiskUse` as unknown, for workers before v3. Test: `DiskUseTests.AnOutcomeWithoutDiskUse_IsStored`.
```

## Until v5 (added 2026-12-23)

- A worker before v5 doesn't list its git mirrors (`WorkerAuthenticate.Mirrors`, `JobOutcome.Mirrors`, `WorkspaceUsageReport.MirrorSizes` are null), and neither deletes one when told to nor to make room. So `WorkerSession.Mirrors` is nullable, and null means its mirrors aren't counted as room, nor the job's taken to be missing (`WorkerRepository.DiskOf`, `DispatchJob.NeedOn`), and a delete is refused without asking it (`WorkspaceDeletionService.RequestMirrorAsync`). Going with it: the nullability of `WorkspaceUsageReport.MirrorSizes`, and the mention of old workers in that refusal. The rest stays, since listing the mirrors can also fail. Nor does a worker before v5 tell a run's fetch from its script (`JobDiskUse.FetchedBytes`, `StoppedInFetch` are null); `StoppedInFetch` becomes a plain bool, but `DiskRun.MayIncludeFetch` stays while runs stored without it are in the history. The single "git mirrors" row of `WorkspaceTable` stays, for workers that aren't connected. Test: `MirrorDeletionTests.AWorkerBeforeV5_HasNoMirrorsToCount_AndIsSentNoDelete`, and the older worker's part of `DispatchPlanTests.AWorkerWithoutTheJobsMirror_NeedsRoomToFetchIt_OneThatDoesntSayDoesnt`.

## Until v4 (added 2026-12-22)

- `WorkerFloor.Of`: judges a worker before v4 (`WorkerFloor.TakenFromServerFromVersion`), which keeps the floor of its own `ILMARINEN_MIN_FREE_GB` and ignores `JobAssignment.MinFreeBytes`, by the floor it reports (`DiskSpaceReport.MinFreeBytes`) over the one set on the server. Going with it: the version check and its constant, the `protocolVersion` parameters of `WorkerFloor.Of`/`SourceOf` and `WorkerRepository.DiskOf`, `DiskSpaceReport.MinFreeBytes`, `WorkerFloorSource.Worker` and the worker page's "too old to take its floor" line, and the floor comparison in `WorkerRepository.SetDiskSpace`. Tests: `WorkerFloorTests.AWorkerBeforeV4_IsJudgedByTheFloorItReports`, `WorkerFloorSettingTests.AWorkerBeforeV4_KeepsTheFloorItReports_UntilItUpdates`, and the last stanza of `DiskRoomTests.ASleeper_IsJudgedByTheFloorSetForIt_OrIfOlderThanV4_TheOneItReported` (and the `OrIfOlderThanV4` in its name).
- `RunHistoryRepository.SaveRunAsync`: stores a run whose outcome has no `JobOutcome.Setup`, for workers before v4, which don't send it. With it goes the member's nullability: it becomes set for every Completed outcome, as `DiskUse` is. (`FreeBytesAtStart` and `FreeBytesAtEnd` stay nullable: a disk can be unreadable.) Test: the older worker's half of `JobRunHistoryTests.SetupAndFreeSpace_AreStored_AndMissingFromAWorkerBeforeV4`.

## Until v3 (added 2026-12-05)

- `DockerLeftoversService.FromProtocolVersion`: sends Docker leftover deletions only to workers at v3 or later, which handle `DeleteDockerLeftover`/`DeleteDockerLeftovers` (a v2 worker would log and drop them), and with it `DockerLeftoversService.Supported` and the card's "too old to report Docker leftovers" line. Test: `DockerLeftoversServiceTests.AWorkerBeforeV3_IsSentNoDeletion`.

## Until v2 (added 2026-11-23)

- `WorkerReadiness.EffectiveHold`: keeps a worker's in-use hold even in `WorkerMode.EvenWhileInUse` when it speaks v1, which hands back any assignment while it is held (it doesn't know `JobAssignment.TakeWhileInUse`). Going with it:
  - the version check and `WorkerReadiness.TakesJobsWhileInUseFromVersion`;
  - `WorkerView.SpeaksTooOldAProtocolToTakeJobsWhileInUse` and the label it gives (`WorkerBadge.GetStatusLabel`);
  - the README sentence on workers older than protocol v2;
  - the `protocolVersion` parameters of `DirectedWorker.ReadyAsync`, `ConnectAsync` and `ConnectAsCounterAsync`, and of `WorkerHoldTests.InUseAsync`, unless something else uses them by then.
  - Tests: `WorkerHoldTests.AnOlderWorkerInUse_StaysHeld_EvenWhileInUse`, `WorkerBadgeTests.AWorkerTooOldToTakeJobsWhileInUse_SaysWhyTheOverrideDoesNothing`, and the `Older` rows of `WorkerReadinessTests.EffectiveHold_WaivesOnlyInUse_OnlyEvenWhileInUse_AndOnlyForAWorkerThatCanTakeTheJob`.
- `LogStreamService.ProcessChunkAsync` and `WorkerHub.StreamMetrics`: take a log or metrics chunk that names no assignment (`LogChunk.AssignmentId`, `JobMetricsChunk.AssignmentId`) as the current run's, for workers before v2, which don't send it. With it go the "names no assignment" branches, and the two members become `required`. Test: `JobLogRunTests.OutputNamingNoRun_FromAWorkerBeforeV2_CountsAsTheCurrentRuns`.
