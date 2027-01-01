# Fleet API contracts

Runner-facing request shapes for card updates, handoff packets, and lease release.
USER-GUIDE.md remains the product overview. This file is the exact contract.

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
