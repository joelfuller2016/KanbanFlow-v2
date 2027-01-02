# Fleet + Needs-you redesign: build plan (data first)

Owner: Coding & Orchestration (plan + review). Builder: Expert Coder (Codex lanes). gsd-workflow changes: GSD Bot.
Approved design: round-4 prototype, approved by Joel Jan 2, 2027 (/workspace/mockups/fleet-2027-01-02-r4/).
Code read: joelfuller2016/KanbanFlow-v2 master **7994a98**; joelfuller2016/gsd-workflow master **cb5932d**.
Written Jan 2, 2027 (ET). Nothing here has been built; this is a plan only.

---

## 1. Bottom line and phase overview

**Bottom line.** About 60% of the data the design needs already exists in KanbanFlow. What's missing is mostly one new concept, the **orchestrator decision log**, plus a **human-only rule** for Needs-you. Build order: data and API first, behind additive tables only (no unique indexes, nothing an older build trips on), then the new pages behind a per-device opt-in. The old Fleet and Needs-you pages stay the default until UT-020..042 pass live.

**24 PR-sized steps: 21 code PRs, 1 docs PR, 2 no-code steps (reconcile, cutover flip).** Estimate: 6–8 working days of Codex lanes with 2–3 running in parallel. The first visible UI lands around day 3.

| Phase | What | Steps | Parallel? |
|---|---|---|---|
| 0 | Docs: UT-020..042 into \`docs/user-tests/\`, guides into \`docs/help/\` topic articles, this plan into \`docs/plans/\` | P0.1 | Any time, no deps |
| 1 | Data model + API (KanbanFlow) | P1.1–P1.5 | P1.1, P1.3, P1.4 in parallel; P1.5 after P1.3 (same composer file); P1.2 after P1.1 |
| 2 | Worker reporting (gsd-workflow, **owned by GSD Bot**) | P2.1 | Parallel with phase 1 |
| 3 | Needs-you server rule + decision actions | P3.1–P3.3 | After P1.1; P3.1 and P3.3 in parallel |
| 4 | Fleet page UI (behind opt-in) | P4.1–P4.7 | P4.1 any time; P4.2–P4.7 after their data PRs |
| 5 | Needs-you UI (behind the same opt-in) | P5.1–P5.3 | After P3.x |
| 6 | Reconcile parked work (#756, 2 branches) | P6.1 | Before P4.5 starts |
| 7 | Live re-run, red-only test, UX Coach dogfood, cutover | P7.1–P7.3 | Last |

Critical path: P1.1 → P3.1 → P3.2 → P5.1 → P5.2 → P7.1 → P7.2.

---

## 2. What exists today (verified in code, 7994a98 / cb5932d)

| Design needs | Exists? | Exactly what is there | Gap |
|---|---|---|---|
| PC stats history (sparklines, 30-min heartbeat bar) | **Yes, partly** | \`FleetPcSamples\` table (\`Data/FleetWorkerSchema.cs\`): MachineName, At, PollIntervalMs, Cpu, Ram, CpuMissing. Written in \`FleetHeartbeatStore\` (~line 186), **1 hour retention**, pruned on every heartbeat. Read by \`FleetHeartbeatStore.HistoryAsync\` and \`FleetMapView.razor\` \`WatchSamplesAsync\`. | No disk history (design only needs current disks, fine). No JSON API for samples. Prune runs on every sample (wasteful). |
| Silent-PC cutoff | **Yes** | \`StoredPcSnapshot.StatusAt\` (\`Models/FleetPcSample.cs\`): online while sample < 2× poll interval (default poll 40 s → 80 s), "not-reporting" after that, "offline" after \`Fleet:SnapshotOfflineSeconds\` (default 300 s, \`FleetWorkerOptions.SnapshotOfflineAfter\`). Separate \`HeartbeatOfflineAfter\` 90 s for legacy heartbeats; lanes stale after 2 min (\`FleetHeartbeatStore.cs:80\`). | Three different cutoffs. The design's "never hide a silent PC" rule is not coded. |
| Retired PCs | **Yes** | \`FleetMachinePreferences.Retired\`; \`FleetMapModel.Retired\` rooms split out (~line 227). | Placement rule only. |
| Room ordering, assigned-but-offline | **Yes, partly** | \`FleetMapRoom.Priority\` (\`Components/Shared/FleetMapModel.cs:43\`): AssignedOffline first, then Silent/Alert/problem lanes. \`FleetMapModel.IsAssigned\`. | "Offline first **only when cards wait on it**" needs a waiting-card count per PC. |
| Bot's current step | **Partly** | \`FleetPhaseEvents\` (\`Data/FleetPhaseEventSchema.cs\`): Phase, Reason, Detail, OccurredAt per lane. Worker phases sent today: claimed, brief-read, working, tests, pr-opened, handoff, stalled (\`gsd-workflow apps/gsd/fleet-worker/telemetry.mjs\`). Card update notes via \`FleetCardEventStore\` (\`LastStatus\`). \`FleetLaneStatus\` record in \`FleetPhaseEventStore.cs\`. | No short human "Now" text (Detail is mostly empty), no "Next". |
| Next step | **No** (only in handoff packets) | \`FleetHandoffView.NextStep\` exists on stage handoffs only. | Derive Next server-side from role + phase (P1.3). |
| Orchestrator reason + planned action with time | **No** | The only automatic actor today is the lease sweeper: \`WorkerLeaseService\` (~lines 195–235) requeues an expired lease, increments \`StallRetryCount\`, \`FleetWorkerOptions.MaxStallRetries = 2\`. It writes audit rows as actor \`lease-sweeper\`. Planned time is derivable from \`Tasks.LeaseExpiresAt\`. | No reason text and no plan text. Nothing tells the UI "requeues at 9:20". |
| Decision log | **No** | \`ActivityEvents\` (ChangeAudit) records field changes with Actor, Before/After JSON. \`WorkerUndo.razor\` + \`WorkerActionRegistry\` (\`Undo: true\` actions) give owner actions an undo. \`DecisionGraphProjection\` is the memory map (unrelated). \`FleetDecision\` is an existing class name (card stage decision), so **don't reuse that name**. | A decision entity with why / reversible / reverse action / who. |
| Needs-you server rule | **Partly** | \`NeedsYouService\` kinds: stuck, deploy, review, blocked, stale; \`NeedsYouInbox.OwnerCount\` = stuck+deploy+review (drives \`NavMenu.razor\` badge). No JSON API (Razor only). Deploy env is on \`FleetDeployment.Environment\` (upper-cased). | No "audience" (owner vs orchestrator), no spend/secret/irreversible/escalation sources. |
| Handoff chain per card | **Data yes, view no** | \`FleetCardActivityStore\` → \`FleetCardActivity\`: ActiveLease, PastLeases (\`FleetTaskLeaseHistoryView\`: machine, lane, provider, AcquiredAt, EndedAt, EndReason), Handoffs (\`FleetHandoffView\`: AgentName, Provider, Summary, NextStep, Status, CreatedAt). | A chain projection: who, role, how long, outcome. |
| "Auto-decided today" | **No** | — | Count over the decision log in Joel's time zone. |
| Sign-in / secret expired signal | **No** | Worker \`engineStatus\` is only \`running\`/\`idle\`. | Worker must report it (P2.1). |
| Deploy rollback | **No** | KanbanFlow has no rollback action; deploys go through Heystack Hub. | Rollback = owner request the orchestrator runs through the Hub (P3.2). |
| Per-device preference | **Yes (pattern)** | \`FleetDashboard.razor\` stores a "classic" toggle in localStorage (~line 305). | Reuse for the offline switch and the opt-in. |
| Help route map | **Yes** | \`docs/help/README.md\` article table + \`MIGRATION.md\`. No code reads it yet. | P0.1 adds rows. |

**Decisions I made (with reasons):**
- **One silent cutoff for the UI:** keep the existing rule (up < 2× poll, not reporting until 5 min, offline after). **Not reporting is never hidden.** The offline switch hides a PC only when it's offline **and** holds no active lease **and** has no queued card that only it can take. Reason: no new config, and UT-038 passes by construction.
- **Next step is derived on the server** from lane role + phase (working → "run tests, then open a PR", tests → "open the PR", pr-opened → "hand off to review", etc.), not sent by the worker. Reason: this needs no gsd change, works for every engine, and the worker only adds a short "Now" detail.
- **Planned action time is computed at read time** (lease expiry → "requeues at 9:20"; retry count → "then marks blocked"), not stored. Reason: nothing to go stale, no writes.
- **Retention:** keep samples at 1 hour, the decision log 90 days (pruned daily, not per request).
- **Non-prod deploy approvals are the orchestrator's.** Only PROD approval stays human-only, per the approved rule.

---

## 3. Steps (PR-sized)

Rules for every PR: ≤ ~300 lines non-test code, build-and-test + gitleaks green, one Codex review, Coding & Orchestration reviews against this plan. **Schema rules from #761:** every patch runs in one transaction; index work is conditional (check \`sqlite_master\` before DROP/CREATE, never drop-and-recreate on every startup); no unique index that a row from the new build can violate under an old build; new tables only (\`CREATE TABLE IF NOT EXISTS\`) so an older build simply ignores them. If a PR can't meet that, it ships a rollback runbook in the PR body. Snapshot the TDesk DB before every deploy that adds schema (\`D:\\KanbanFlow\\backups\\pre-<pr>-<date>\`).

### Phase 0 — Docs

**P0.1 Fleet redesign test cases and help articles are in the repo** (docs only, ~0 code, ~1,400 doc lines)
- Goal: one source for the new tests and guides before any code.
- Files: \`docs/user-tests/test-cases/UT-020-see-bot-now.md\` … \`UT-042-equal-grid-desktop.md\` (one file per case, existing naming; IDs 020–042 are free, verified); \`docs/user-tests/runs/2027-01-02-r4-mockup.md\` (round-4 run log + screenshots under \`runs/assets/\`); \`docs/plans/fleet-redesign-2027-01.md\` (this plan).
- Help: **topic articles, not one per test case** (the README rule is one article per topic, and per-case guides would duplicate steps). New: \`fleet-rooms.md\` (UT-021,022,023,035,040,041,042), \`fleet-bot-sheet.md\` (UT-020,029,034), \`fleet-offline-pcs.md\` (UT-026,037,038), \`orchestrator-decisions.md\` (UT-024,025,027,028), \`needs-you-requests.md\` (UT-030–033), \`fleet-colors.md\` (UT-039), \`fleet-problem-room.md\` (UT-036). Front matter: \`status: planned\`, \`last_verified_build: mockup-r4\`. Rows added to the README table; existing \`needs-you\`, \`worker-offline-recovery\`, \`stop-requeue-reassign\` get a "Changing with the Fleet redesign" link only. **Nothing deleted**; MIGRATION.md lists which old sections retire at cutover.
- Tests/done: every UT file links a help id that exists; README table lists all 7 ids; no step text appears in both a test case and an article (grep check); backlog:check passes.
- Risk: low. Prototype-only setup steps ("yellow demo bar") go in each article's **For testers** section and are replaced with real setup in P7.1.

### Phase 1 — Data model and API

**P1.1 Orchestrator decisions are stored and readable** (~250 code)
- Files: new \`Models/OrchestratorDecision.cs\`, \`Data/OrchestratorDecisionSchema.cs\` (called from \`Program.cs\` next to \`FleetWorkerSchema.EnsureSchema\`), \`Services/OrchestratorDecisionStore.cs\`, \`AppDbContext\` DbSet, endpoints in new \`OrchestratorDecisionEndpoints.cs\`; MCP tool in \`Mcp/FleetMcpTools.cs\`; \`docs/fleet-api.md\`.
- Schema (additive, new table only): \`OrchestratorDecisions(Id PK AUTOINCREMENT, At TEXT NOT NULL, Actor TEXT NOT NULL, Kind TEXT NOT NULL, TaskId INTEGER NULL, ProjectId INTEGER NULL, MachineId TEXT NULL, LaneId TEXT NULL, Summary TEXT NOT NULL /*≤140*/, Reason TEXT NULL, Reversible INTEGER NOT NULL DEFAULT 0, ReverseAction TEXT NULL, ReverseArgsJson TEXT NULL, ReversedById INTEGER NULL, Audience TEXT NOT NULL DEFAULT 'orchestrator', Status TEXT NOT NULL DEFAULT 'done' /* done|open|deferred|resolved|declined */, DeferredUntil TEXT NULL, Recommendation TEXT NULL, AmountUsd REAL NULL /*spend only*/, ResolvedAt TEXT NULL, ResolvedBy TEXT NULL, OwnerNote TEXT NULL)\`. Non-unique indexes \`(At)\`, \`(TaskId, At)\`, \`(Status, Audience)\`. No FK to Tasks (history survives card deletes, same as ActivityEvents). Rollback: older builds ignore the table; no runbook needed.
- API: \`POST /api/fleet/decisions\` \`{actor, kind, taskId?, machineId?, laneId?, summary, reason?, reversible, reverseAction?, reverseArgs?, audience?, recommendation?, amountUsd?}\` → 201 \`{id,…}\`; 422 on missing summary/kind or summary > 140; \`reverseAction\` must be a \`WorkerActionRegistry\` id or \`null\`. \`GET /api/fleet/decisions?since=&taskId=&audience=&status=&limit=50\` (max 200, newest first). Writes follow the established open-access contract (AGENTS.md: no auth, CORS lock or rate limiting), same as the existing owner-action and deploy-approval handlers.
- Tests: schema idempotent twice on an existing DB; old-schema DB upgrade; validation; list filters; 90-day prune runs at most once a day.
- Done: API contract in fleet-api.md; no UT yet (data only). Risk: kind vocabulary creep → fixed list in code (\`requeue, retry, reassign, review-approve, review-changes, merge, mark-blocked, unblock, deploy-test, escalate, defer, reverse, spend, cleanup-stale\`). \`spend\` requires \`amountUsd\` > 0 (422 otherwise); \`amountUsd\` is rejected on other kinds.

**P1.2 Automatic lease-sweeper decisions land in the log with a reason** (~150 code) — after P1.1
- Files: \`Services/WorkerLeaseService.cs\` (expired-lease requeue ~195–235 and the MaxStallRetries → blocked path), \`Services/WorkerActionService.cs\` (owner retry resets \`StallRetryCount\` ~195; owner actions are **not** logged as orchestrator decisions).
- Writes one decision per sweep action in the same transaction: \`requeue\` "Lease expired on tdesk-codex-1 after 10 min; back in queue (retry 1 of 2)", reversible=false; \`mark-blocked\` after the last retry, reversible=true via \`unblock\`.
- Tests: an expired lease writes exactly one row; a rolled-back sweep writes none; retry counting.
- Done: UT-024 data path (the reason text exists). Risk: double write on sweeper races → same transaction plus the existing re-read guard.

**P1.3 Each bot reports Now, Next and the orchestrator's plan** (~250 code) — parallel with P1.1
- Files: \`Services/FleetPhaseEventStore.cs\` (\`FleetLaneStatus\` gains \`Now\`, \`Next\`, \`Plan\`, \`PlanAt\`), new \`Services/FleetNextStep.cs\` (role + phase → Next text table), \`Services/FleetBotText.cs\` (short Now from phase Detail, else last \`FleetCardEventStore\` status note, else phase label), \`Services/FleetLiveComposer.cs\` (adds fields to \`GET /api/fleet/live\` lanes, additive JSON).
- Plan rules (read time): lease heartbeat older than 2 min → "Requeues at {LeaseExpiresAt local}"; stalled with retries left → "Retries at …"; retries exhausted → "Marks blocked at …, asks orchestrator"; PC offline with a lease → "Moves #N to the next free bot at {expiry}".
- Tests: table tests for every phase × role; plan times from a fixed TimeProvider; Detail over 80 chars truncated.
- Done: data for UT-020, UT-024, UT-025, UT-038. Risk: Now text reads robotic until P2.1 ships a real Detail → acceptable fallback.

**P1.4 A card's handoff chain is one API call** (~200 code) — parallel
- Files: new \`Services/FleetHandoffChain.cs\` (projection over \`FleetCardActivity.ActiveLease/PastLeases/Handoffs\` + \`FleetPhaseEvents\`), endpoint \`GET /api/tasks/{id}/handoff-chain\` in \`FleetHandoffEndpoints.cs\`.
- Contract: \`[{actor, machineId, laneId, provider, role: build|review|qa|deploy|owner, startedAt, endedAt?, durationSeconds, outcome: handed-off|pr-opened|reviewed|qa-passed|qa-failed|expired|released|in-progress}]\`, oldest first, max 50.
- Tests: build → review → QA → deploy fixture; an expired lease mid-chain; a card with no fleet history returns \`[]\`.
- Done: data for UT-029. Risk: role inference for legacy leases with no stage → falls back to lane role from assignments.

**P1.5 PC presence, history and waiting work come from the server** (~200 code) — after P1.3 (same composer file)
- Files: \`Services/FleetHeartbeatStore.cs\` (prune at most once a minute; \`HistoryAsync(machine, window)\`), \`Services/FleetLiveComposer.cs\` / \`Components/Shared/FleetMapModel.cs\` (per PC: \`presence: up|not-reporting|offline\`, \`lastSeenAt\`, \`lastKnown: bool\`, \`waitingCards\` = active leases held + queued cards whose only eligible lanes are on this PC, \`assignedProjects\`), endpoint \`GET /api/fleet/machines/{id}/history?minutes=30|60\` → \`[{at, cpu?, ram}]\`.
- Tests: presence thresholds at exactly 2× poll and 300 s; waitingCards counts; history window and gaps; prune frequency.
- Done: data for UT-025, UT-026, UT-037, UT-038, UT-041. Risk: the "only this PC can take it" query is expensive → compute once per live refresh (already cached 5 s pattern in \`FleetStuckCache\`).

### Phase 2 — Worker reporting (gsd-workflow, **GSD Bot owns it**)

**P2.1 The fleet worker sends a short step text and a sign-in-expired signal** (~150 code, gsd-workflow) — parallel with phase 1
- Files: \`apps/gsd/fleet-worker/telemetry.mjs\` (\`phase(laneId, phase, reason, detail)\`: fill \`detail\` with a ≤80-char step, e.g. "running npm test", "writing code for #3722"), \`worker.mjs\` (call sites), \`engine.mjs\` (detect engine auth failure → \`phase('stalled', 'auth-expired', '<engine> sign-in expired')\` and \`engineStatus: 'auth-required'\` on the heartbeat), tests in \`apps/gsd/test/fleet-telemetry.test.mjs\`.
- Also verify (no code if already true): a revoked lease kills the agent process tree (\`process-tree.mjs\`), needed for UT-034 Stop.
- Done: KanbanFlow shows the Detail as Now (P1.3) and classifies \`auth-expired\` as needs-you (P3.1). Risk: secrets in Detail → worker passes step text through \`secrets.mjs\` redaction.
- **Card:** goes on the gsd-workflow board, filed by GSD Bot (not on KanbanFlow project 2; Joel's rule is that tasks go on the matching project).

### Phase 3 — Needs-you rule + decision actions

**P3.1 Needs-you has a human-only rule on the server** (~250 code) — after P1.1
- Files: \`Services/NeedsYouService.cs\` (\`NeedsYouItem\` gains \`Audience\` = owner|orchestrator and \`HumanReason\` = prod-deploy|spend|secret|irreversible|escalation), new \`Services/NeedsYouRule.cs\` (pure function, table-tested), new \`GET /api/needs-you?audience=owner|orchestrator|all\` (default \`all\` = today's behaviour).
- Rule: owner only when (a) deploy approval for env \`PROD\`; (b) an open \`escalate\` decision (P1.1, Status=open, Audience=owner); (c) lane \`auth-expired\` / \`engineStatus=auth-required\` (secret/sign-in); (d) an open decision whose kind is flagged irreversible; (e) a \`spend\` decision that needs the owner under the spend gate below. Everything else (review, stuck, blocked, stale, non-PROD deploy) → orchestrator.
- **Spend gate (Joel, Jan 2 12:14 PM):** a spend goes to Needs-you only when its \`amountUsd\` > \`Fleet:SpendOwnerOverUsd\` (default 20) **or** the day's spends already logged before it total > \`Fleet:SpendDailyOwnerOverUsd\` (default 50); "day" = midnight in \`Fleet:OwnerTimeZone\`. Both are config values (FleetWorkerOptions), never hard-coded. Applied server-side on \`POST /api/fleet/decisions\` with \`kind=spend\`: gated → stored \`Status=open, Audience=owner\`, response \`needsOwner: true\` (the bot must not spend until it's resolved approved); not gated → \`Status=done, Audience=orchestrator\`. **Every spend of any size is logged** in the feed; declined spends don't count toward the daily total. Tests: $20.00 not gated, $20.01 gated; prior total $50.00 not gated, $50.01 gated; midnight/DST boundary; both values read from config.
- \`NeedsYouInbox.OwnerCount\` stays as is; new \`HumanCount\` used only by the v2 badge (P5.3). **The old page and badge are unchanged.**
- Tests: every current kind maps as above; a PROD vs TEST deploy; an escalation appears and disappears when resolved; a deferred (snoozed) request stays visible and still counts in the badge, showing its reminder time until \`DeferredUntil\` (UT-033).
- Done: UT-027 data ("Nothing needs you" is true on a normal day), UT-039 data. Risk: hiding something a human must do → the rule is an allow-list for owner and a test asserts every open escalation shows.

**P3.2 Owner requests can be approved, declined, deferred, reversed and rolled back** (~280 code) — after P3.1
- Endpoints: \`POST /api/fleet/decisions/{id}/resolve\` \`{outcome: approved|declined, note?}\`; \`/defer\` \`{until}\`; \`/reverse\` (only when Reversible and not already reversed: runs \`ReverseAction\` through \`WorkerActionService.ExecuteAsync\` with the card version, writes a \`reverse\` decision linked by \`ReversedById\`, 409 on a stale card like the actions API); \`/rollback\` on a deploy decision → writes an owner-approved \`escalate\` of kind rollback that the orchestrator executes through Heystack Hub (KanbanFlow has no rollback of its own).
- PROD approve reuses the existing \`POST /api/fleet/cards/{id}/approve-deploy\` and logs the decision.
- Tests: double reverse → 409; reverse on a non-reversible decision → 422; defer keeps the request visible and counted with its reminder time (UT-033); decline keeps the note; rollback writes exactly one request.
- Done: data for UT-028, UT-030, UT-031, UT-032, UT-033. Risk: "Rollback" isn't instant (the orchestrator runs it) → UI copy says "Orchestrator rolls back through the Hub, usually within 5 min".

**P3.4 Stale cards are cleaned up in batches, each logged with Reverse** (~200 code) — after P1.1 and P3.2 (uses \`/reverse\`). Approved by Joel Jan 2 12:14 PM.
- Scope: cards "in progress with no claim" for 24 h+ (NeedsYouService \`stale\` kind; 317 on Jan 2). Orchestrator endpoint + MCP tool \`POST /api/fleet/stale-cleanup\` \`{actor, limit, dryRun=true}\`: moves each stale card back to the queue (Backlog when it has no eligible lane) in its own transaction and writes one \`cleanup-stale\` decision per card (summary + reason, \`Reversible=1\`, \`ReverseAction\` restores the prior status; add a registry action if none fits). Batch cap \`Fleet:StaleCleanupBatchMax\` (default 25). Dry run by default, printing what it would move.
- Tests: dry run writes nothing; batch never exceeds the cap; one decision per card; reverse restores the exact prior status; a card claimed between read and write is skipped (version check).
- Done: stale count drops in logged, reversible batches. Risk: moving cards someone still works on → claim/version check + 24 h floor; first live batch small (5) and reviewed.

**P3.3 "Auto-decided today" and the feed are one query** (~100 code) — parallel with P3.1
- \`GET /api/fleet/decisions/summary\` → \`{autoDecidedToday, reversibleToday, openForOwner}\`, "today" = midnight in \`Fleet:OwnerTimeZone\` (default \`America/Detroit\`).
- Tests: DST boundary, midnight boundary, reversed decisions counted once.
- Done: UT-021, UT-027 numbers.

### Phase 4 — Fleet page UI (behind the opt-in)

**P4.1 The new Fleet page can be switched on per device** (~150 code) — any time
- Files: new \`Components/Shared/FleetRoomsView.razor\` (empty shell), \`Components/Pages/FleetOverview.razor\` (chooses view), \`wwwroot/js/kanbanflow.js\` (localStorage key \`kf.fleet.v2\`), config \`Fleet:Redesign\` = \`off|optin|default\` (default \`optin\`). "Try the new Fleet" / "Back to classic" link. \`?classic=1\` always forces the old page.
- Tests: config × localStorage matrix; old page renders unchanged when off.
- Done: UT-001/UT-019 still pass on the classic page (regression).

**P4.2 Stage strip, summary line and auto-decided row** (~280 code) — after P1.3, P3.3
- Files: new \`Components/Shared/FleetStageStrip.razor\`, \`FleetRoomsView.razor\`, CSS in \`wwwroot/css\`.
- Done: **UT-021, UT-022, UT-023** pass on a seeded DB in \`scripts/ui-e2e.mjs\`. Risk: the ~300 px summary height (run-log finding) → cap at 220 px at 390 px width, checked in the test.

**P4.3 Fixed-height rooms with top 3 bots, "+N more · problems" and the color rule** (~300 code) — after P1.3, P1.5
- Files: new \`Components/Shared/FleetRoom.razor\`; \`FleetMapModel.cs\` (slot order: header with worst-state chip → stats line → 3 rows, problems first, idle never takes a slot while work exists → overflow label carrying the problem count → reserved banner slot; room ordering: problem rooms, offline with waiting cards, busy, idle, retired last). Color tokens: \`--kf-needs-you\` (red) only where \`Audience=owner\`; \`--kf-orchestrator\` (amber); neutral otherwise. Brings in the project name on rows from \`cursor/fleet-card-project-name-4db5\` (see P6.1).
- Tests: model tests for slot order and overflow text ("+5 more · 1 quiet"); CSS test that \`--kf-needs-you\` appears only under \`[data-audience=owner]\`.
- Done: **UT-035, UT-036, UT-039, UT-040, UT-042**.

**P4.4 Offline switch that never hides a silent PC** (~150 code) — after P1.5, P4.3
- Files: \`FleetRoomsView.razor\`, localStorage key \`kf.fleet.showOffline\`; amber chip copy "2 offline PCs are assigned to projects · Show" (fixes the r4 "work assigned" wording).
- Done: **UT-026, UT-037, UT-038**.

**P4.5 Bot sheet: Now, Next, Last, handoff chain and controls** (~300 code) — after P1.3, P1.4, P6.1
- Files: new \`Components/Shared/FleetBotSheet.razor\` (bottom sheet ≤ 768 px, side drawer above, reuses \`FleetLaneDrawerModel\`), reuses \`WorkerBar.razor\` + \`WorkerActionRegistry\` for Stop/Reassign/Retry, the orchestrator plan line, and close returning to the Fleet scroll position (the intent of \`cursor/phone-fleet-card-panel-eceb\`).
- Done: **UT-020, UT-024, UT-025, UT-029 (bot path), UT-034**. Risk: two drawers (old \`FleetLaneDrawer\`, new sheet) → new one only in v2; old removed in P7.3.

**P4.6 Full room list and PC detail with sparklines and heartbeat bar** (~250 code) — after P1.5, P4.5
- Files: new \`Components/Shared/FleetRoomListSheet.razor\`, \`FleetPcDetail.razor\` (CPU/RAM 60-min sparklines with gaps, 30-min heartbeat bar, all disks, last-known labels).
- Done: **UT-041**, UT-025 (detail path).

**P4.7 Handoff chain on the board card panel** (~120 code) — after P1.4
- Files: \`Components/Shared/FleetCardActivityPanel.razor\` (chain section), shared \`FleetHandoffChainView.razor\` also used by P4.5.
- Done: **UT-029** (card path), UT-005 regression.

### Phase 5 — Needs-you UI

**P5.1 Needs-you shows only human items, plus the Decided-by-orchestrator feed** (~300 code) — after P3.1, P3.3, P4.1
- Files: new \`Components/Shared/NeedsYouV2.razor\` chosen by \`Components/Pages/NeedsYou.razor\` under the same opt-in; feed rows: summary, reason, card link, time, **Reverse** when reversible (confirm sheet, then undo toast pattern from \`WorkerUndo.razor\`); empty state "Nothing needs you".
- Done: **UT-027, UT-028**.

**P5.2 Request cards: approve, decline with note, not now, roll back** (~250 code) — after P3.2, P5.1
- Files: new \`Components/Shared/NeedsYouRequestCard.razor\`; deploy card shows env, PR, QA/review checks, and the orchestrator's recommendation; "Not now · stays here" defers; Rollback sits on the approved decision row.
- Done: **UT-030, UT-031, UT-032, UT-033**.

**P5.3 The Needs-you badge counts only human items on v2** (~80 code) — after P3.1
- Files: \`Components/Layout/NavMenu.razor\` (HumanCount when v2 is on, OwnerCount otherwise).
- Done: UT-021 (badge shows 0 on a normal day), UT-039; UT-003 still passes on classic.

### Phase 6 — Reconcile parked work

**P6.1 Parked Fleet and Needs-you branches are closed or folded in** (no new code; before P4.5)
- PR **#756** (draft, "Needs you: filter and group the inbox by project", open): **close with a note.** With owner-only items the list is ~1–5 rows, so a project filter is clutter. Its grouping code stays on the branch if we ever need it.
- Branch **cursor/fleet-card-project-name-4db5** (2fc106d, 6 behind / 1 ahead, +126/−11, 9 files): the project name on lane chips and in the drawer → **cherry-pick into P4.3/P4.5** (the design shows the project on each bot row).
- Branch **cursor/phone-fleet-card-panel-eceb** (f9fd322, +406/−12, 10 files; the width half already merged as #759): close-returns-to-Fleet → **fold the behaviour into P4.5**, don't land it on the classic page.
- Deleting the remote branches waits for Joel's OK; closing #756 is a reviewer call I'll make.

### Phase 7 — Prove it live, then cut over

**P7.1 UT-020..042 pass live, plus a red-only e2e test and a UX Coach dogfood** (~150 code for the test) — after all of phases 4–5 deploy via the Hub
- \`scripts/ui-e2e.mjs\` gains a red-only check: on \`/fleet\` and \`/needs-you\` (v2, 390×844 and 1440×900) every element whose computed color matches the needs-you red has an \`[data-audience=owner]\` ancestor. Runs in CI against a seeded DB.
- Live run: user-walkthrough-ui-test on all 23 cases with real data, run log \`docs/user-tests/runs/<date>-<build>.md\`, compared against the r4 mockup run; help articles move to \`status: live\` with real screenshots. UX Coach ce-dogfood, findings → cards.
- Done: 23/23 pass live (or each failure has a card and Joel accepts it), red-only test green.

**P7.2 New Fleet and Needs-you become the default** (config only) — after P7.1 + 7 days of opt-in use
- \`Fleet:Redesign=default\`; classic stays one tap away (\`?classic=1\` / "Back to classic"). Rollback = flip the config back (no schema involved).

**P7.3 Classic Fleet and Needs-you code is removed** (~−1,000 code) — 14 days after P7.2 with no classic use
- Remove \`FleetMapView\` duplicates, \`FleetLaneDrawer\`, the old Needs-you list; MIGRATION.md entries retired only after the central articles are verified. UT-001..019 re-run.

---

## 4. Migration of today's ~225 Needs-you items

At 8:58 AM: reviews 222, stuck 8, deploy 1, blocked 132, stale 317 (the badge counts stuck + deploy + review).

**The migration is a reclassification, not a data change.** P3.1 changes who sees an item; no card is edited. That keeps it reversible (turn v2 off) and needs no approval.

| Today | Becomes | Who acts | Notes |
|---|---|---|---|
| Review (222) | Orchestrator queue; shown as the Review count on the Fleet strip | Reviewer lanes + orchestrator; each merge/approve/changes-requested writes a decision (feed, not reversible after merge) | Orchestrator works the backlog down in batches of ~20 a day, oldest first. Cards whose PR is already merged or closed get triaged first (likely the bulk). |
| Stuck (8) | Orchestrator; amber in rooms with a plan ("Retries at 9:20") | Lease sweeper / orchestrator (retry, requeue, reassign: decisions, reversible where the action is) | Escalates to Needs-you only with a recommendation when a human is needed (secret, spend). |
| Deploy (1) | **Stays** if PROD | Joel | TEST/non-prod deploy approvals → orchestrator. |
| Blocked (132) | Not on Needs-you (it isn't today either); shown on the card/board | Orchestrator checks dependency blocks weekly; worker-blocked cards get a reason or an escalation | — |
| Stale (317) | Not on Needs-you; feed filter "stale" | Orchestrator, in batches, logged with Reverse (P3.4) | Joel approved batch cleanup (Jan 2, 12:14 PM). |

Expected Needs-you count after P3.1 + v2: **0–3 on a normal day** (the 1 PROD deploy plus any escalations).

---

## 5. Cutover and flags

- \`Fleet:Redesign\` config (\`off|optin|default\`) + per-device localStorage opt-in, the same pattern as the existing FleetDashboard "classic" toggle. Default \`optin\` from P4.1 on.
- Old \`/fleet\` and \`/needs-you\` and the old badge count are untouched until P7.2. The API additions are all additive (\`audience\` defaults to \`all\`, new fields on \`/api/fleet/live\`).
- Schema: P1.1's new table is the only schema change (no new columns, no index changes on existing tables). Old builds ignore \`OrchestratorDecisions\`, so a rollback past any of these deploys needs no cleanup. Snapshot the DB before deploying P1.1 anyway.
- Every deploy goes through Heystack Hub with a live check; P7.2 happens only after P7.1 passes.

---

## 6. Open questions for Joel

Answered by Joel, Jan 2, 2027 12:14 PM:
1. **Stale cards:** yes. The orchestrator cleans them up in batches, each action logged in the decision log with Reverse. Own small PR after P1.1 and P3.2 (P3.4).
2. **Spending:** only spends over **$20** go to Needs-you, plus a daily total: once the day's spends pass **$50**, the next one goes to Needs-you. Every spend of any size is logged in the feed. Both thresholds are config values (\`Fleet:SpendOwnerOverUsd\`, \`Fleet:SpendDailyOwnerOverUsd\`). See P1.1 (\`spend\` kind, \`AmountUsd\`) and P3.1 (spend gate).

---

## 7. Risks and confidence

- **Biggest risk: the orchestrator has to actually decide.** Moving 222 reviews off Needs-you only helps if the orchestrator clears them. Otherwise they become invisible instead of handled. Mitigation: the Fleet strip shows the Review count, the summary shows "N waiting on orchestrator", and the orchestrator gets a daily target. If the count grows 3 days in a row, it escalates to Joel.
- **Decision-log adoption:** the only automatic actor in code today is the lease sweeper. Reviews, merges and requeues by bots only show in the feed if each bot posts a decision. Mitigation: P1.2 covers the sweeper. Bots post through the API or MCP tool, and the orchestrator's review checklist requires it.
- **Rollback isn't instant** (Hub-side). The copy says so.
- **Builder contention:** P1.3, P1.5 and P4.x touch \`FleetLiveComposer.cs\` / \`FleetMapModel.cs\`, so those are serialized as marked.
- **Mockup vs real data:** the "Now" text reads robotic until P2.1 lands on all PCs.

Confidence: **80%** that this ships as designed in 6–8 working days. 90% that the data phase lands cleanly, and 70% that UT-020..042 pass 23/23 live on the first live run.

---

## 8. Cards created (KanbanFlow project 2, feature 12 "Unsorted", Jan 2, 2027)

| Step | Card |
|---|---|
| P0.1 | #3915 |
| P1.1 | #3916 |
| P1.2 | #3917 |
| P1.3 | #3918 |
| P1.4 | #3919 |
| P1.5 | #3920 |
| P3.1 | #3921 |
| P3.2 | #3922 |
| P3.3 | #3923 |
| P3.4 | #3939 |
| P4.1 | #3924 |
| P4.2 | #3925 |
| P4.3 | #3926 |
| P4.4 | #3927 |
| P4.5 | #3928 |
| P4.6 | #3929 |
| P4.7 | #3930 |
| P5.1 | #3931 |
| P5.2 | #3932 |
| P5.3 | #3933 |
| P6.1 | #3934 |
| P7.1 | #3935 |
| P7.2 | #3936 |
| P7.3 | #3937 |
| P2.1 | Not created here: it belongs on the gsd-workflow board, filed by GSD Bot |

Note: feature 12 is the project's "Unsorted" bucket. I'd move these 23 cards to a dedicated "Fleet redesign" feature; moving them is a board edit, so it wasn't done in this step.
