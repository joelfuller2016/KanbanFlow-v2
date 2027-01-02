# Fleet API contracts

Runner-facing request shapes for card updates, handoff packets, and lease release.
USER-GUIDE.md remains the product overview. This file is the exact contract.

## Orchestrator decisions (#3916)

`POST /api/fleet/decisions` records one decision. Writes use the same open Fleet API as the other `/api/fleet` routes.

```json
{
  "actor": "orchestrator",
  "kind": "requeue",
  "taskId": 3916,
  "machineId": "pc:TDesk",
  "laneId": "codex-1",
  "summary": "Lease expired; card returned to the queue",
  "reason": "Heartbeat older than two minutes",
  "reversible": false,
  "reverseAction": null,
  "reverseArgs": null,
  "audience": "orchestrator",
  "recommendation": null
}
```

| Field | Contract |
|---|---|
| `actor` | Required, up to 200 characters. |
| `kind` | Required. One of `requeue`, `retry`, `reassign`, `review-approve`, `review-changes`, `merge`, `mark-blocked`, `unblock`, `deploy-test`, `escalate`, `defer`, `reverse`, `spend`, `cleanup-stale`. |
| `summary` | Required, at most 140 characters. |
| `taskId`, `machineId`, `laneId` | Optional. `projectId` is filled from the card when the card still exists. History is kept if the card is later deleted. |
| `reason`, `recommendation` | Optional authored text. |
| `reversible` | Optional, default `false`. |
| `reverseAction` | A `WorkerActionRegistry` id, or `null`. |
| `reverseArgs` | Optional JSON stored with the reverse action. |
| `audience` | `orchestrator` (default) or `owner`. |
| `amountUsd` | Required and greater than 0 when `kind` is `spend`. Rejected on every other kind. |

HTTP 201 returns the stored row, including `id`, `at`, `status` (`done`), and `amountUsd`. Missing `summary` or `kind`, a summary longer than 140 characters, an unknown kind or reverse action, and the `amountUsd` rules above return HTTP 422.

`GET /api/fleet/decisions?since=&taskId=&audience=&status=&limit=` lists decisions newest first. An omitted `status` returns every status, including `deferred`. `limit` defaults to 50 and is capped at 200. `since` is an ISO 8601 timestamp. `status` is `done`, `open`, `deferred`, `resolved`, or `declined`. Each item includes `amountUsd` (`null` unless the kind is `spend`).

Closed rows (`done`, `resolved`, `declined`) older than 90 days are pruned at most once a day. `open` and `deferred` rows stay. A prune failure is logged and does not fail the write or list. Native MCP tools `record_orchestrator_decision` and `list_orchestrator_decisions` use the same store.

## PC samples and the Fleet map (#3730, #3716)

A worker may include a snapshot in `POST /api/fleet/heartbeat`. The existing top-level
`lanes` report still carries card, provider and phase. Snapshot lane process counts
supply a fallback when no lease or fresh detailed report covers the lane.

```json
{
  "machineName": "Desk",
  "snapshot": {
    "sampledAt": "2027-01-02T06:10:00Z",
    "pollIntervalMs": 40000,
    "cpuPercent": 51.2,
    "ramUsedBytes": 12000000000,
    "ramTotalBytes": 32000000000,
    "disks": [{"name": "C", "freeBytes": 40000000000, "totalBytes": 450000000000}],
    "lanes": [{"laneId": "build-1", "agentProcesses": 1}]
  }
}
```

Use an ISO 8601 timestamp with offset. Only the interval is optional within a
snapshot. It defaults to 40,000 ms and accepts 1 through 600,000 ms.
Send `cpuPercent` from 0 to 100 or `null` before the first measurement.
A null reading shows no CPU bar or warning. Byte totals must be positive
and usage or free space must fit the total. Supply up to 64 disks and 32
distinct lanes with 0 to 256 processes each.
Names must contain 1 to 64 characters without control characters. A malformed
snapshot leaves the last valid sample intact and the heartbeat still succeeds.

Both Fleet views count a PC as up until two poll intervals have elapsed since
the sample. A reachable inventory host alone cannot establish worker presence.
VMs retain their power-state rule. Workers without any valid sample use the old
heartbeat timeout and show no sample meters. A heartbeat without a sample cannot
renew an existing sample. The first receipt caps future timestamps even for
small skew (zero tolerance). Display and age use the capped instant. Each new
`sampledAt` must strictly exceed the last accepted original worker timestamp,
even if the worker clock was ahead. A silent PC becomes offline after
`Fleet:SnapshotOfflineSeconds` (default 300).

The hub keeps the latest snapshot and a rolling hour of CPU and RAM points.
CPU uses the arithmetic mean of measured values in the minute ending at the last
sample. Disk usage uses the fullest volume and decimal GB. Warnings appear
strictly above `Fleet:CpuWarningPercent`, `Fleet:RamWarningPercent` and
`Fleet:DiskWarningPercent` (each defaults to 90). In the map, choose
**Manage machines** to retire a machine. Use **Show retired machines** and
**Manage machines** to restore it. Retirement removes it from view totals
without changing assignments or stopping workers.

## Owner controls

Read `GET /api/fleet/cards/{id}/actions` before acting. The response includes the current state, opaque `version`, primary action, available actions and any `disabledReason`. For reassignment, read `GET /api/projects/{projectId}/worker-lanes` for the assigned machines' reported lanes and busy status.

Send `POST /api/fleet/cards/{id}/actions/{action}` with the exact `version` from that read. The UI uses the same service with actor `owner`. A changed snapshot returns HTTP 409 with `Card #N moved to X. Refreshed.` and makes no change. Fetch the actions again before asking the owner to choose. An unavailable action returns HTTP 422.

| Action | Additional fields and effect |
|---|---|
| `send`, `top`, `up`, `down`, `remove` | Queue the card, move it or remove it. Build admission requires the existing brief. |
| `undo` | Send `undoEventId` from the move or removal response and the **post-action** version. Undo expires at `undoUntil` (eight seconds), on subsequent Fleet activity or when the relevant card or queue state changes. |
| `stop` | Revoke the active lease and requeue the same stage. |
| `retry` | Release the lease, clear a worker block and requeue the same stage. |
| `reassign` | Send `machineId` and `laneId`. Revoke the active lease and requeue the stage targeted to this lane. |
| `take`, `release` | Claim the card manually or release the owner's claim. |
| `review`, `log`, `evidence` | Record the view. The actions read includes the PR URL and checks. The log action returns `log`. |
| `approve` | Requires `ownerApproved: true` and uses the same deploy approval rules as `approve-deploy`. The label uses the environment of the latest deployment receipt for this merge, defaulting to PROD. |
| `reopen` | Return a Done card to To Do using normal status and pipeline reopening rules. |

### Owner stop and renewal

Stop & requeue and Reassign archive an active lease with its original lease ID and end reason `stopped by owner`. While this is the latest lease for the card, `POST /api/tasks/{id}/lease/heartbeat` from that machine and lane (case-insensitive) returns HTTP 409 with the following body.

```json
{"code":"LEASE_REVOKED","revokedBy":"owner","reason":"stopped by owner"}
```

Stop the agent and skip reclaim. Repeated heartbeats report the same stop. Direct acquisition and `/api/fleet/assign` in assign or claim mode cannot reclaim the stopped holder's lease. A fresh queue dispatch through `POST /api/fleet/next` can grant a new lease even to the same lane. Compare the returned lease ID on every renewal and stop the old run if it changes. A different current holder produces the usual HTTP 409 with `holder`. Ordinary expiry still returns HTTP 422 with `Task {id} has no active lease to renew.` A later expiry never reactivates an older stop.

With no active lease, `DELETE /api/tasks/{id}/lease?machineId=...&laneId=...` returns 204 and leaves the requeue intact even with `reason=failed`. Include the original `leaseId` in the DELETE query or the assign release body so delayed cleanup becomes a no-op if the lease has changed. Without it, a release from the same machine and lane identifies the current run.

## `POST /api/fleet/cards/{id}/update`

Milestone check-in. One accepted update per lane per minute. A second update inside that window returns HTTP 429 with `{ "message": "..." }`.

```json
{
  "laneId": "De-codex-1",
  "note": "Packet posted; waiting on review",
  "actor": "De-codex-1",
  "machineId": "pc:Dell",
  "checklist": [{ "index": 0, "done": true }],
  "commits": [{ "sha": "abcdef1", "message": "Add pipeline query" }],
  "prUrl": "https://github.com/joelfuller2016/KanbanFlow-v2/pull/718"
}
```

| Field | Required | Rules |
|---|---|---|
| `laneId` | yes | 1–64 characters, starts with a letter or digit, then letters, digits, `.`, `_`, `:`, or `-`. Missing or invalid returns HTTP 422. |
| `note` | yes | Plain text, 1–500 characters. Missing returns HTTP 422 `Status note is required.` |
| `actor` | no | Defaults to `laneId` when omitted or blank. |
| `machineId` | no | When present, must be `pc:Name` or `vm:Name`. |
| `checklist` | no | Omit or send `[]` to leave ticks unchanged. Each item needs `done` and either `index` (done-when position, starting at 0) or `text` matching an existing item. The card must already have a brief. |
| `commits` | no | Each item needs `sha` (7–40 hex characters) and `message` (plain text, up to 200 characters). |
| `prUrl` | no | GitHub pull request URL. Recorded once per URL. |

Success returns the card board view, including `checklist`, `lastStatus`, and `events`. Unknown cards return HTTP 404.

## Handoff packet

`POST /api/fleet/cards/{id}/handoff` stores a completed packet (`packet` is forced true). `POST /api/tasks/{id}/handoffs` with `"packet": true` uses the same path.

Required packet fields:

| Field | Rules |
|---|---|
| `agentName` | Required, up to 200 characters. |
| `summary` | Required authored text. |
| `machineId` | Required `pc:` or `vm:` id. |
| `branch` | Required, up to 200 characters. |
| `prUrl` | Required GitHub pull request URL. |
| `worktreePath` | Required, up to 500 characters. |
| `testsRun` | Required authored text. |
| `whatsLeft` | Required authored text. |
| `risks` | Required authored text. |
| `howToVerify` | Required authored text. |
| `stage` | Optional. When present, must match the card's current pipeline stage to count as complete. |
| `driveNotesUrl` | Optional https Drive notes link. |

A packet is complete for release or advance only when the latest packet has a PR URL and its `stage` is empty or equal to the current pipeline stage.

## Lease release

Fleet runners changing board status through `PATCH /api/tasks/{id}/status` send
`{ "status": "Review", "actor": "runner", "machineId": "pc:Dell", "laneId": "De-codex-1" }`.
The hub checks both IDs against the unexpired lease in the same transaction as the status
write. A different holder, an expired lease or a missing lease returns HTTP 409. Supply
both IDs together. Existing `pc:Name/lane` and `vm:Name/lane` actor labels also identify
the caller. A bare lane ID shared by two machines requires an explicit machine and lane.
Human and admin callers continue to use their ordinary actor labels and the usual status gates.

Release with either:

- `DELETE /api/tasks/{id}/lease?machineId=pc:Dell&laneId=De-codex-1`
- `POST /api/fleet/assign` `{ "taskId", "machineId", "laneId", "actor", "mode": "release" }`

Optional `reason` on DELETE (`?reason=failed` or `?reason=rollback`) or on the assign body (`"reason": "failed"`) marks the attempt as failed.

Rules:

1. `machineId` and `laneId` must identify the current holder. A different holder returns HTTP 409 with the current holder. A missing or invalid id returns HTTP 422 JSON `{ "message": "..." }`.
2. A release with a completed packet for the current stage advances when the later gates pass (Review move, recorded review, QA on TEST, owner deploy approval).
3. A release without a completed packet, or with `reason` `failed`, `failure`, `rollback`, `rolled-back`, or `error`, does **not** mark the queue item Done. The item returns to `queued` at the top of the same stage. If the card is already in Review and a completed packet exists, a failed release leaves the build or review queue item unchanged.
4. Lease expiry and a rate-limited heartbeat do the same requeue. They do not mark the item Done.
5. After that requeue, the card's board status is restored to the status it had when it was queued. A Todo card that became In Progress for the dispatch returns to Todo. If the card was already In Progress when it was queued, it returns to Todo so the board and the fleet chip both show it as queued. The claim is cleared unless a newer holder already owns it. When a newer holder owns the claim, the board status stays as that holder left it.
6. A lease release with `rollback=true` (claim compensation) restores the board status the card had before the claim. A queued card also returns to `queued` at its original position. An unqueued card that moved from Todo or Backlog to In Progress returns to that earlier status.
7. `POST /api/fleet/cards/{id}/advance` still requires a completed packet. Release validation failures return JSON 4xx. They do not return HTTP 405.

## Project default repository

`GET /api/projects/{id}/fleet-queue` returns `defaultRepository` as `owner/name`. Resolution order is project `repositoryName` when it is already `owner/name`, then the GitHub repository URL, then GitHub sync organization and project. Startup does not seed a repository by project id.

Set the project default with the audited settings endpoint:

`PUT /api/projects/{projectId}/fleet-queue/settings`

```json
{ "repositoryName": "owner/name", "defaultBranch": "master", "actor": "owner" }
```

`repositoryName` must be `owner/name`. An empty value clears it. The same write is recorded through the shared audit save. `PUT /api/projects/{id}` can also set `repositoryName` and `repositoryUrl`.

## GitHub milestones and stage advancement

The hub polls linked Fleet PRs every 60 seconds. Set `Fleet:GitHubPollSeconds` to change the interval (5–3600 seconds). Configure the repository in `GitHub:AllowedRepositories` or `KANBANFLOW_GITHUB_ALLOWED_REPOS` and supply the existing GitHub read credential for private repositories. The reader uses conditional requests and honors GitHub rate-limit cooldowns. It needs access to the PR, reviews, target branch rules, check runs, and commit statuses.

The completed handoff packet identifies the PR used to advance the card. The poller can also observe a runner's PR milestone, a card attachment or an active external PR link before the packet arrives. The card's verification comments record changes. `GET /api/fleet/cards/{id}/brief` exposes the observed PR URL, head, state, review, required checks and merge SHA on `pipeline`.

A replacement PR or a new head commit invalidates previously synchronized approval, QA and deployment consent. The next poll evaluates the current head. A dismissed approval can send a card back to Review.

A formal approval can advance Review. A request for changes returns the card to Build. Codex and Copilot reviews are labeled automated. A comment-only review from either bot records the automated verdict and allows the card to enter QA. Done still requires formal approval from GitHub or approval recorded through the review endpoint. A required-check failure returns the card for rework. Passing checks leave the QA gate unchanged. Closing a PR without merging keeps Done blocked.

The reader matches required check names and GitHub App IDs against check runs and commit statuses on the PR head. It records `unknown` when branch rules are unreadable, check pages are incomplete, or a required-workflow rule has no status context. Pending or unknown checks preserve the recorded QA result. A replacement PR or new head clears it.

In QA, record an explicit result through `POST /api/fleet/cards/{id}/qa` even when all checks pass. For a docs-only change, send `{ "environment": "TEST", "passed": true, "findings": "QA not applicable: docs-only change" }`. When findings start with `QA not applicable`, the pass satisfies the gate and the timeline shows the findings without claiming a TEST run. The next eligible poll advances the card to Deploy.

## Heystack Hub deployment callback

Send `POST /api/fleet/cards/{id}/deploy` with `Content-Type: application/json` and `Authorization: Bearer <deploy-callback-token>`. Provision the same dedicated secret in Heystack Hub and in the server setting `Fleet:DeployCallbackToken` (environment variable `Fleet__DeployCallbackToken`). Use HTTPS to send the callback. Keep the secret in the Authorization header. The URL in the payload should be a shareable build page.

```json
{
  "environment": "PROD",
  "buildId": "hub-1042",
  "sha": "a123456789abcdef0123456789abcdef01234567",
  "url": "https://hub.example/builds/1042",
  "status": "succeeded"
}
```

| Field | Contract |
|---|---|
| `environment` | Required, up to 80 characters. Stored in uppercase. Send the environment that actually received the release. |
| `buildId` | Required, up to 200 characters. Stable identifier for this attempt within the card and environment. |
| `sha` | Full 40-character Git commit SHA of the deployed build. |
| `url` | Absolute HTTP(S) build URL, up to 2048 characters, without embedded credentials. |
| `status` | `pending`, `succeeded`, or `failed`. Also accepts `in_progress`, `success`, and `failure`. |

**Delivery and retries.** HTTP 200 returns the stored receipt. The same card, environment and build ID identify a retry. A pending receipt can become terminal. Replaying an earlier pending delivery preserves the terminal result. A conflicting SHA, URL or terminal result returns 409. Use a new build ID for a new attempt. Missing or incorrect credentials return 401, an unconfigured callback returns 503, an unknown card returns 404 and invalid fields or a card outside the Fleet pipeline return 422.

**When the card reaches Done.** The hub stores callbacks even when GitHub has yet to report the merge. By default the card needs review approval, passing TEST QA, owner deploy approval, completed acceptance criteria and a successful receipt. The deployed SHA must equal the linked PR's merge commit or have it as a Git ancestor. The poller verifies descendants against the PR's repository and retries when GitHub is unavailable. Exact SHA matches need no comparison. An authenticated success from the named environment counts, so Heystack should report success only for a deployment that qualifies for that project's completion policy. The next eligible poll advances the card. Inspect all receipts in the `deployments` array of the card brief.

Projects that finish at merge can opt in through `PUT /api/projects/{projectId}/fleet-queue/settings` with `{ "mergedIsEnough": true, "actor": "owner" }`. The default is `false`. Enabling it waives the deployment receipt and deploy approval for that project. Review approval, TEST QA, the confirmed merge of the current PR, and acceptance criteria still apply. On a fleet-enabled project (at least one enabled PC assignment with a lane, the same rule the Fleet UI uses in `FleetMapModel.IsAssigned`), the board, card panel, and Project Settings show **Finishes when merged** when this is true, otherwise **Needs deploy approval**. Projects with no such assignment hide the label.

## Worker heartbeat and queue summary

`GET /api/fleet/live` includes `workerStatus` and `workerHeartbeatAt` on each PC. Worker status becomes offline after three missed 30-second heartbeats by default. A new heartbeat restores it. A PC with no worker heartbeat reports offline. VM worker fields are null. Configure `Fleet:HeartbeatIntervalSeconds` and `Fleet:MissedHeartbeatLimit` to match the runner cadence. An explicit legacy `Fleet:HeartbeatOfflineSeconds` overrides their product.

`GET /api/projects/{id}/fleet-queue` includes a plain-language `dispatchReasonText`. It identifies conditions such as a project with no online PC lane, busy lanes, or low disk space. The existing fleet summary displays this text.

## Lane phase reports and current claim

Use the same open worker API and the same machine and lane identifiers as a Fleet lease heartbeat. A phase report records evidence only. Continue renewing the lease and using the existing handoff, release and stage gates.

`POST /api/fleet/cards/{taskId}/phase`

```json
{
  "machineId": "pc:TDesk",
  "laneId": "codex-3",
  "leaseId": 123,
  "phase": "tests",
  "detail": "Started the integration suite",
  "occurredAt": "2027-01-01T15:04:00Z"
}
```

- Use `claimed`, `brief-read`, `working`, `tests`, `pr-opened`, `review`, `qa`, `merge`, `deploy` or `stalled`. Include a nonblank `reason` for `stalled`. Optional `detail` accepts up to 500 characters. Omit secrets.
- Send the originating claim’s `leaseId` on every report, including retries. Older workers may omit it. When supplied, it must match the current lease or the former lease eligible for stall reporting.
- Supply the original ISO 8601 `occurredAt` with an offset for retries. Omission uses server receipt time. The server stores UTC and returns HTTP 200 with the event including `id`, `leaseId` and `receivedAt`. Replaying the same task, machine, lane, phase and instant returns the original event. Identifier case follows lease matching.
- HTTP 422 indicates invalid input or ownership. Reports must fall within the current claim, with at most one minute of forward clock skew. For five minutes after loss, the most recent former holder can still report `stalled` against its archived lease. The grace period starts at the earlier of expiry and release. The report stays in that claim’s history.
- Report actual transitions. Repeated reports of the same phase retain its start time. After a stall, report the resumed phase.

`GET /api/fleet/lanes/{machineId}/{laneId}` returns `machineId`, `laneId`, `provider`, `online`, `currentTaskId`, `title`, `phase`, `phaseSince`, `timeInPhaseSeconds`, `lastActivityAt`, `stalledReason` and `events` ordered by occurrence and ID. The newest heartbeat selects the claim when multiple leases share a lane. Missing phases and durations are null. Idle lanes have no claim events and may include `lastTaskId` and `lastTitle`. Card activity at `GET /api/fleet/cards/{taskId}/activity` includes phase entries across claims.

The active lane uses lease heartbeats for online status. A heartbeat older than five minutes takes priority over an explicit stall and the duration check. A phase exceeding twice the median of at least five completed runs among the latest 500 reports also counts as stalled. A worker block is exposed as `error`. The read-only `FleetPhaseEventStore.GetStalledLanesAsync` returns active lanes needing attention with a `url` for the drawer. Open `/fleet?lane=codex-3` or add `&machine=pc%3ATDesk` to disambiguate repeated lane names.
