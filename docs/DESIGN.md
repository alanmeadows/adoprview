# ADO PR View — design

A Windows-native dashboard that shows the Azure DevOps pull requests in any
number of repositories (notifying for **your** PRs plus a whitelist of authors), with
enough detail inline that you rarely need to click into ADO.

## Architecture

```
┌──────────────── AdoPrView.exe (.NET 10, WPF) ─────────────────┐
│  MainWindow (themed title bar, taskbar overlay badge, tray icon)│
│  └─ WebView2  ── https://app.local/ (wwwroot, offline assets)  │
│        ▲  postMessage JSON-RPC  │  push events                 │
│        │                        ▼                              │
│  Bridge ── PrService ── AdoClient ── HttpClient ── ADO REST 7.1│
│              │  │          └─ TokenProvider (az CLI / PAT)     │
│              │  └─ Poller (refresh + merge re-check timers)    │
│              └─ SettingsStore (%LOCALAPPDATA%\AdoPrView)       │
└────────────────────────────────────────────────────────────────┘
```

* **Host:** WPF window hosting WebView2. Native pieces: theme-aware title
  bar, tray icon with balloon notifications when a PR newly needs human action or
  becomes blocked. A bespoke four-note chime plays once per update when one or
  more PRs enter Needs Human, even in the foreground. Initial load, unchanged
  rows, hidden/error rows, disabled chimes and headless captures are
  silent. Chime playback is independent of tray notifications; close-to-tray
  still follows tray notifications. Full refresh and single-PR refresh share transition detection.
* **UI:** plain HTML/CSS/JS (no build step) served from a WebView2 virtual host.
  `marked` + `DOMPurify` are vendored for safe Markdown descriptions.
  Explain additionally uses vendored Mermaid 11.12.2 for optional evidence-grounded
  flowcharts and sequence diagrams. Only completed Explain fences are hydrated;
  strict rendering uses app-scoped containers and a second SVG allowlist removes
  HTML, links, resources and renderer CSS. App CSS supplies theme-aware colors.
  Invalid/unsafe diagrams expose their escaped source and an error, not a stuck spinner.
  `?mock=1` runs the UI in any browser against fixture data for fast iteration.
  Semantic CSS palettes provide Light Mode (default, Primer-inspired) and Dark
  Mode. Native settings own the selection; a derived navigation hint applies
  it before first paint. A dedicated transactional theme RPC saves independently
  of unfinished settings edits and updates app-owned native chrome. External
  PoP/sign-in content and Windows system surfaces are not restyled.
* **Auth:** `AZURE_DEVOPS_EXT_PAT` → `AZURE_DEVOPS_PAT` → `az account
  get-access-token --resource 499b84ac-…` (cached until expiry). Tokens never
  reach the UI.
* **Storage:** `settings.json` (repos, whitelist, hidden PRs, intervals, auto-
  complete options, optional review bot, Fix prompt options, Windows checkout mappings and retained legacy WSL mappings) in
  `%LOCALAPPDATA%\AdoPrView`. A missing file starts empty; an unreadable or
  invalid file stops startup with a message and is never overwritten. Every
  settings object keeps unrecognized JSON members and writes them back; saves
  are atomic (temporary file, then replace).
* **Reviewer approval:** `Bridge -> PrService.ReviewerVotes -> AdoClient`.
  `ReviewVoteTarget` captures the signed-in reviewer, source and target commits,
  branch refs, latest iteration and previous vote. One click submits only the
  authenticated user's ordinary vote (`10`). Native checks reject inactive,
  hidden or unmonitored PRs, identity changes and stale revisions.
  A per-PR duplicate guard and the shared refresh gate serialize requests.
  `PutOnceAsync` never retries; authoritative reviewer, PR, iteration and ref
  reads must confirm the vote and revision before publishing success.
  ADO has no atomic revision-conditioned vote: post-write races or failed reads
  explicitly report an unconfirmed, possibly recorded vote, without retry or
  rollback. Policy classification comes from refreshed ADO state, not the vote.
  The frontend overlays only the confirmed vote controls during row interaction;
  the full readback (including lane/membership/actions) goes through the deferred
  snapshot path. Title expansion and PoP cannot expose its structural changes
  early, and a newer pending revision is never replaced by an older vote reply.
* **Approval provider (optional):** the provider's **+1** action occupies the
  Review slot when offered; otherwise it shows ordinary **Approve**. Ordinary
  approval is also available in expanded **Your ADO review** details.
  A provider is trusted native .NET code that the
  core loads only from an explicitly configured local assembly; it is not a
  sandbox or plugin marketplace. See [Approval provider contract](#approval-provider-contract).
* **Explain:** `Bridge -> ExplainService -> ExplainContext / ExplainModel`.
  The service captures repository/PR identity and the latest iteration's source
  and common-base commits, pages changes with `$compareTo=0`, and supplies bounded
  diffs, file windows and directory listings through four host-owned read-only
  tools. The model must inspect context beyond the diff to establish the affected
  component's role in the repository. The final summary is limited to 1-3 sentences
  and 80 words, with at most one compression attempt; host-recorded evidence and
  omissions stay behind a separate disclosure. Final verification
  rejects changed iterations, refs, commits or failed context reads. `ExplainModel`
  lazily owns a native Windows SDK runtime under `AdoPrView\Explain\runtime`,
  uses a fresh session per request, and verifies the effective tool catalog
  exactly matches its allowlist before sending PR data. Configuration discovery,
  instructions, skills, hooks, host Git operations, memory and session storage
  are disabled; all permission requests are rejected. The child environment
  excludes token overrides and ADO credentials. Copilot authentication uses the
  SDK's logged-in-user mechanism; because the runtime home is private, that
  resolves in practice through the Windows `gh` CLI sign-in (`gh auth token`),
  not a standalone `copilot login` account list. Investigations and video reuse
  this model with their own runtime homes and the same authentication. Stream events carry PR/request identity and a
  monotonic sequence; only the explanation panel updates. Completed Markdown
  permits no attributes, links, media or interactive controls. Shutdown cancels
  and awaits work before disposing the runtime. See [usage](usage.md#explain-this-pr)
  for bounds and [development](development.md) for offline checks.

* **PR video:** `Bridge -> VideoService -> VideoModel / ExplainContext ->
  AzureSpeechVoice -> VideoRenderer -> VideoArtifacts`. Exact Opus 5.5 uses the
  same denied-permission source boundary as Explain, with actual textual diff
  and full-file evidence required. A bounded structured storyboard, never
  generated programs/URLs, selects verified cat IDs/roles, bounded animated
  compositions, reveal cues and motion. Cats can recur within explanations
  instead of being forced separate cutaways. Native layout-fit validation runs
  before billed narration; supported render choices cannot issue commands.
  Active/monitoring/draft eligibility and pinned revisions are checked before
  and after long work. One job runs at a time; cancellation is exact-job scoped.
  First-use setup uses host-owned read-only Azure CLI commands to discover
  subscriptions/accounts, checks voice access and actual sample synthesis, and
  persists only a non-secret Speech connection. Entra Speech tokens never enter
  model tools, frontend state or logs. Cloud requests use validated Azure
  endpoints, bounded responses, nonredirecting HTTP and escaped SSML text.
  Windows MediaComposition locally encodes scene PNGs plus measured PCM audio
  into H.264/AAC; output codec/duration and representative decoded frames are
  verified before atomic publication. An unmapped `pr-video.local` WebView2 host
  intercepts registered GUID MP4 URLs with bounded HTTP ranges; no filesystem
  directory is mapped. A separate host is necessary because the dashboard's
  mapped `app.local` host bypasses WebResourceRequested interception.

Draft exclusion is opt-in through the persisted `IgnoreDrafts` setting
(default `false`). Ignored drafts retain list metadata for the dedicated filter,
but skip policy/thread/build reads, classification and automatic merge writes.
Fresh native action preflights reject a newly ignored draft. Notification queues
store PR keys and lanes, then revalidate against visible current rows and settings
before delivery. Publishing restores detailed monitoring on the next refresh.

## Approval provider contract

The public dashboard contains no approval-service integration. `ApprovalProvider.cs`
defines a small native contract (`ApprovalProviderContract.Version`) that a
separately built, locally installed assembly may implement:

* `Evaluate(PrView)` returns an `ApprovalOffer` (button title and optional detail)
  or null. Only the fixed **+1** slot renders it, as escaped text; providers cannot
  supply HTML, scripts or new UI surfaces.
* `RequestAsync` runs for the PR captured by the native snapshot key, with a host
  scoped to that PR (fresh re-read, hidden check, removal of one reviewer). The
  returned `ApprovalOutcome` (kind, message, raw response, refresh warning) is
  shown as text in that row; the dashboard re-reads the PR when asked.
* Optional settings expose a message, help text and allow-listed action IDs;
  native dialogs run on the UI thread with the main window as owner.

The core loads a provider only when its own settings explicitly configure one
with an absolute local path. It requires exactly one exported provider type and
a matching contract version, and an https link if any. Load failures are shown
as an explicit error; nothing is guessed from files, tokens or profiles that
happen to exist. When no provider is configured, the core does not probe for
one, the approval RPCs (`generateApproval`, `approvalSettings`,
`approvalSettingsAction`) are refused natively, and the UI shows no provider
settings. A provider is trusted in-process code, not a security boundary.
Service identity, repository scope, credentials and reviewer rules belong to the
provider, never to the core.

[INSTALL.md](../INSTALL.md) is the agent-facing setup runbook: scoped read-only
identity/repo discovery, backup/atomic merge, lifecycle safety and a verified
real launch.

## ADO calls

| Purpose | Call |
|---|---|
| Identity | `GET {org}/_apis/connectionData` |
| Active PRs per repo | `GET git/repositories/{repo}/pullrequests?searchCriteria.status=active&$top=1000` (all authors; marks mine/whitelisted for alerts) |
| Full PR (description > 400 chars) | `GET git/repositories/{repo}/pullrequests/{id}` |
| Policy gates | `GET policy/evaluations?artifactId=vstfs:///CodeReview/CodeReviewId/{projectId}/{id}` |
| Pending review-enforcement details | `GET …/pullrequests/{id}/statuses` (latest matching context and configured author) |
| Threads | `GET …/pullrequests/{id}/threads` (system threads ignored) |
| Review bot state | `GET …/pullrequests/{id}/iterations` + comments by the configured `reviewBot.authorId` containing `Iteration #N` |
| Failed-gate log tail | `GET build/builds/{id}/timeline` → failed Task `log.id`; `GET build/builds/{id}/logs` (lineCount); `GET …/logs/{logId}?startLine=&endLine=` |
| Merge re-check | Shared exact source/target ref reads. Stale same-repo previews use background Git for monitored mine/watched PRs. ADO recovery and forced sweeps use fresh PR GET + `PATCH pullrequests/{id} {mergeOptions}` (ADO "Restart merge") + immediate GET. Never restart `queued`/`notSet` or automatically restart current conflicts |
| Auto-complete | `PATCH pullrequests/{id} {autoCompleteSetBy:{id:me}, completionOptions:{mergeStrategy:squash, deleteSourceBranch:true, transitionWorkItems:true}}` |
| Ordinary reviewer approval | Fresh identity/PR/latest iteration/source and target ref GETs; one nonretrying `PUT …/pullrequests/{id}/reviewers/{authenticatedUserId} {id:authenticatedUserId, vote:10}`; reviewer GET plus fresh PR/iteration/ref read-back |
| Cancel auto-complete | `PATCH … {autoCompleteSetBy:{id:"00000000-…"}}` |
| Publish draft | `PATCH … {isDraft:false}` |
| Re-queue build policy | `PATCH policy/evaluations/{evaluationId}` |
| PoP | Opens a separate native inline Edge WebView2 pane for the captured PR; human sign-in/key action only, real policy read on Check status/return/close; explicit external Edge fallback |

## Classification ("lanes", sorted top → bottom)

1. **Needs Human** — no observed blockers or other pending automated gates;
   pending/unverified merge information does not hide available human work.
   Human reviewer approval (+1), Proof of Presence, and enabling auto-complete
   belong here, in any combination. Publishing a draft also remains a human
   action. The human can be you or another reviewer; it is not an ownership lane.
2. **Blocked** — merge conflicts, failed build/status check, unresolved
   comments, open review-bot findings, missing work-item link, rejecting vote.
   A current Waiting for author vote (-5) takes precedence in the blocker list
   and Reviews gate. Triage identifies it as a reviewer hold, not a code fix.
3. **Waiting** — other automated builds/checks/review-bot gates are pending,
   or merge verification remains with no available human work
   (human actions stay highlighted so you can do them early). Automated review-
   enforcement statuses saying *Missing Approvals* or *Waiting on reviewer(s)
   to approve*, or *Additional human sign-off is required* are human requirements,
   even when their policy says queued, running or rejected. Actual processing or
   unknown review-status waits stay Waiting;
   broken/failed automation stays Blocked. Optional reviewers with no vote do
   not create a requirement; rejecting / waiting-for-author votes stay Blocked.
   With nothing else outstanding (auto-complete set), the PR stays Waiting
   with "Auto-complete is set; waiting for Azure DevOps to complete the PR."
   The Ready enum value is kept for type stability but no longer assigned.

**Completed** is a separate, read-only `completed` snapshot collection, not a
lane of active PRs. Each full refresh reads each repository
(`status=completed`, `queryTimeRangeType=closed`, `minTime` 7 days ago,
`$top` at most 1000 and no larger than the remaining cap, `$skip` advancing
by the raw page size) and keeps matches by actual closed date. The
`completedHistoryLimit` setting defaults to 100 per repository before
filters; `0` removes the cap, not the date cutoff. A short page ends the read.
Reaching the cap warns of possible truncation because ADO does not guarantee
closed-date ordering or return a total. A denied, timed-out, malformed, or
non-advancing page adds a repo-labeled history warning. Earlier pages remain
visible with an incomplete history warning, and active PRs are unaffected.
A PR detail/re-check that reports
completed with a closed date between the 7-day cutoff and now (invariant-culture
wire format) moves it into history in the same snapshot, only while its repository
is still configured; a terminal detail is recorded before any
active-only enrichment, so a policy/thread failure cannot keep it active. Find, actions, notifications and the Fix shelf use active PRs only.

The optional review bot is identified only by the configured `reviewBot`
identity ID; its display name is a label. It applies only to PRs in its
configured `reviewBot.organization`; other organizations, a missing bot and a
bot without an organization (reported as a refresh error) all get a "not
applicable" gate, and no warning or wait is derived from bot comments. With one:

* **Partial review** is a terminal result: the run completed, but only some
  reviewer agents ran. Keep the amber **Partial** coverage warning and its
  detail; do not treat it as pending work, retry it, or call it fully clean.
* The bot reviews the initial PR, not every subsequent ADO update. Retain its
  recorded outcome across later iterations; resolved initial findings remain
  **Addressed**, rather than waiting for reports that will never arrive. Open
  findings from any iteration still block, even if a newer review is clean.
* Missing or unrecognized outcomes show a warning; absence of a report is not
  evidence of an active run and does not add a Waiting condition. The detail
  identifies the reviewed iteration separately from the PR's current iteration.

The **+1** action is larger and amber when human approval (including one
invalidated by later commits) is needed. Without a provider it opens the PR in
ADO. With a provider, its offer replaces the button title for that PR; any
service-specific checks, such as which repositories are supported or how a stale
vote is handled, are the provider's responsibility and are reported back as its
outcome.

At startup and on explicit Refresh (button, R shortcut or tray), order is lane
priority then most recently updated first. The backend still produces that sort;
only an explicit refresh increments `Snapshot.OrderRevision`. The frontend
retains surviving keys in their existing order on all other snapshots, including
single-row updates and automatic merge sweeps. New keys append; removed/hidden
rows disappear. Lane changes update each row's colored lane label and the header
counts in place. Per-section lane headings are replaced by truthful per-row
labels, so a lane transition cannot silently move an active row or leave it under
the wrong heading. Active lane filters use current membership: a PR leaving the
selected lane disappears and a returning PR reappears in its surviving-key position.
Pointer/keyboard interaction defers the newest snapshot until interaction ends,
keeping the displayed action bound to its PR. Filters preserve relative order. Expansion and scroll survive
repaints where possible; a main Refresh deliberately re-sorts surviving rows.

## Merge preview scheduling

AdoClient spaces production REST dispatches by at least 75 ms (about 13 starts/
second), retaining the eight-in-flight limit without serializing response waits.
Read fan-out, automatic restart preflights/PATCH/readback, manual actions and
transport retries share this admission gate. `Retry-After` delta/date headers
extend a shared not-before deadline on every response, including HTTP 200 and
non-replayed writes. Waiters recheck extensions and resume one spaced dispatch
at a time, never as a catch-up burst. Relative deadlines use the monotonic
Stopwatch clock, and the next slot starts after synchronous HTTP send startup
returns, without awaiting the response. Retries reuse this same wait, not a second
sleep; success and once-only writes are never replayed. Cancellation and the
fresh `beforeSend` guard are checked after admission waits. There is no separate
automatic-restart sleep/timer or randomized priority order.

All REST responses expose headers before body buffering, so Retry-After takes
effect even while a JSON/text body is slow or stalled. Buffered requests retain
one HTTP timeout across headers and body, the configured buffer size limit,
caller cancellation and response disposal on failure. Bounded streaming retains
its existing header-only HTTP timeout and explicit caller-controlled body reads;
once-only merge PATCH responses are not buffered.

Full refreshes share lazy exact-ref reads, including fork source repository/project
identity. Only a preview matching both current source and target commits proves
Clean or Conflicts. Missing preview commits are recoverable when both current heads
are verified; missing/failed ref reads are explicit errors, never clean evidence.
Ref reads recover on the next poll without waiting for the merge interval.

For monitored mine/watched same-repository PRs with both exact heads but a
nonmatching `succeeded` or `conflicts` preview, one background worker checks
up to 16 distinct pairs per batch. It verifies the ADO remote, fetches unique
SHAs into bounded negotiation refs in a session-owned bare repo, and runs
`merge-tree --write-tree` independently against each target. No checkout,
commit, validation or model is involved. The worker takes the refresh gate only
to publish matching results against the latest rows. A single-row read of a
shared branch updates matching local source or target pins by read sequence,
including stacked PRs. Fork sources stay separate. A changed pin invalidates
the approval target without changing iteration or ADO preview evidence.
**Local conflict** blocks;
**Local clean** is advisory. A current ADO result always wins. Pending and
cached local answers suppress automatic restarts, not GETs or explicit actions.
Local errors back off for one merge cadence and leave ADO recovery available.
Shutdown cancels the worker before removing the session's Git cache.

Automatic restarts cover only active, monitored mine/watched PRs, excluding hidden
and ignored drafts. Source/target movement makes only affected previews eligible;
it does not sweep unrelated current previews. Target churn coalesces behind an
unanswered accepted request's cooldown. Explicit merge sweeps additionally request
current clean previews once, with bounded failure recovery, not recurring writes.
Current conflicts consume deferred sweep work and are never automatically restarted.
Older or missing-evidence conflicts can recover after a fresh preflight verifies
both current heads. Deliberate manual Re-check Merge can recheck current conflicts.

At most four attempts run per refresh. Never-attempted rows go first, then oldest
attempt time, with stale conflicts preferred on ties. Failed preflights count for
fairness too. The first accepted retry waits one configured merge cadence; after
two attempts on the same pair, recurring stale recovery waits three cadences.
There is no permanent two-attempt dead end. Initial failures wait at least one
refresh interval; repeated failures/preflight errors use the slow interval.
Unknown manual heads never reset the pair's retry history. Fresh successful
evidence superseding a failed attempt clears its obsolete error.

Full refresh, single-PR refresh and manual merge restarts share the refresh gate.
Writes are sequential and use AdoClient's shared throttle. A fresh PR read
revalidates active/in-flight state, then a single non-transport-retried PATCH
resends only the existing `mergeOptions`, never completion options. One subsequent
PR GET immediately observes the result. Every normal refresh independently fetches
the PR result and current refs between restart requests, including while queued.
PATCH acceptance is only a trigger, not proof of queueing or recomputation.
No local pending timer masks authoritative PR reads. Request timestamps and
cadence prevent old stale results from immediately causing another restart.
Post-trigger read failures are reported independently of write acceptance and
do not accelerate retries. Retry attempts always repeat fresh preflight and
one non-replayed PATCH, followed by immediate readback. Raw queued/notSet statuses are never restarted; notSet is unset, not proof
of a running job.

The status line reports actual submitted/queued/unknown/error counts. Merge gate
tooltips and expanded details distinguish Queued, Waiting for ADO, Retry scheduled,
and Check error, with the next attempt time and last accepted request. They do not
repeat old clean/conflict prose as if it were the current result. Stale alone never claims a job was
queued. None of this changes approval, policy or auto-complete behavior, and
automatic sweeps never advance the UI's order revision.

Background snapshots are held while the pointer is over the rows, a pointer
gesture is in progress, or a row control has keyboard-visible focus. The displayed
snapshot remains the action source until interaction ends; only the newest pending
snapshot is then applied. Metadata-only refresh events do not rebuild the rows;
periodic redraws and asynchronous log expansion are also deferred. Mouse-click
focus does not pin updates after the pointer leaves. Explicit actions can still expand details and show
busy/outcome feedback against the displayed PR's stable key. The bridge resolves
that key, never a row index; a removed PR cannot fall through to another row.

Hide exists only in the row's right-click context menu; it captures PR identity
when the menu opens, not when a later menu click looks up a possibly moved row.
Native context menus remain available in terminal output, input and links.
Hide requires confirmation with the selected PR's full title, number and repo.
Only completed hides enter the session's undo history; the toast's Undo action
restores that exact PR, and Ctrl+Z restores the most recent hide. Failed undos
surface an error and remain retryable. Text fields retain their normal Ctrl+Z
behavior, and no other PR operation is undone. Settings, rather than a potentially
older snapshot's hidden flag, determine row visibility after a restore.

## UI

* Header: lane counters (click to filter), search, repo filter, scope
  (all / mine / mine + whitelist, persisted), last refresh, refresh, settings.
* Table row: lane stripe, title + `!id` + repo + branch, author, gate chips
  (Merge · Build · Checks · Comments · Review bot),
  updated age, one-click actions (+1, Publish, PoP, Auto-complete, Fix PR, Open).
  A needed human/latest-iteration +1 is larger amber; otherwise it is compact.
  It opens ADO unless an approval provider offers an action for that PR.
  Hide is right-click only. One shared
  action grid reserves fixed +1 / Publish / PoP / Auto / Fix / Open slots even
  when a button is compact, busy, unavailable or absent. Buttons do not wrap,
  clip or shift neighboring actions.
* Expanded row: approval/load error/failed build log tails (copy, open in ADO,
  re-queue) first, then a live/uncertain/needs-attention Fix run, then
  rendered description · Status (one Fix execution-scope notice) · policy list ·
  unresolved threads · reviewers and votes, then Explain, video and
  finished/not-started Fix runs. Cards update in place and move only on
  existing deferred row renders. In narrow windows, a display-only pinned
  `!id · repo` cue marks rows whose PR column is panned out of view.
  When a provider offers approval, the row also shows its action, optional
  provider link and the last outcome/error as text (kept in UI memory across
  refreshes).
* Settings drawer: repositories (paste any ADO repo URL, or discover repos
  with your PRs), whitelist authors (alias, UPN or display name; scope
  notifications), hidden PRs
  (restore), refresh/merge-check intervals, auto-complete options, Windows Fix
  mappings, and provider settings only when a provider is loaded.
* Fix PR: builds the existing context-rich prompt (PR URL, branch, blockers,
  log tail, threads and safety constraints), validates fresh active
  ADO PR identity plus its exact source ref/commit, then starts Copilot in an
  isolated Windows worktree. Source checkout work files/index/branch are untouched.
  New runs use `backend: windows-native`; missing backend on old records means
  `legacy-wsl`. A detached native supervisor creates the CLI suspended, assigns
  it to an exact nonce-named kill-on-close Windows Job, then resumes it. Durable
  receipts/logs allow dashboard detach and exact descendant cancellation.
  Restricted host job breakaway is an explicit failure, not a lifetime-inheriting
  fallback. Native worktrees are retained and crashes are not automatically
  replayed; original WSL recovery remains separate.
  `triageInstructions` replaces the default Ask; `fixSkill` optionally names a
  local skill for it. When `fixReviewerModels` lists models, the shared
  generated Fix/Copy prompt requires one independent read-only review per named
  model after implementation and before any already-permitted publication.
  Each reviewer receives `NO GOLD PLATING` and
  a correctness/regression/requested-requirements-only scope. The main agent
  must assess feedback, implement justified required fixes and run targeted
  checks; unavailable required reviewers explicitly block publication without
  substitution. Existing authority boundaries remain unchanged.
  Final completion/publication also requires a live full-description GET and
  accuracy check after reviewer-required changes, including no-code-change
  runs. Changed work or inaccurate descriptions require maintenance. Every
  write is counted against 4000 characters and immediately GET/read-back
  compared with the intended text, normalizing only line endings/trailing
  newlines. One corrective retry is permitted; unreadable/mismatched results
  block completion with explicit lengths/status. Later edits repeat the check.
  Unique run worktrees permit concurrent PRs, with durable cross-instance
  same-PR reservations and per-run driver leases.
  The native runner launches hidden child processes and streams bounded plain
  output/status/exit snapshots into that PR's inline card, without replacing row
  DOM while streaming. Output is retained across renders. A run's card renders
  only inside its own PR's expanded details, so filters and collapse hide it with
  its row. Runs whose PR is absent from the whole active snapshot (completed,
  abandoned, no longer returned) appear collapsed in a panel below the table, in
  the unfiltered view only. Changing views never cancels a run. Cancellation
  targets only owned tasks.
  `%LOCALAPPDATA%\AdoPrView\CopilotRuns` stores atomic private launch/state
  receipts (no prompt, output body or credentials), including exact bgtask task
  and preassigned Copilot session UUID. New CLI launches use `--session-id`;
  normal GUI disposal detaches followers without stopping supervision. Startup
  reconciles live owned tasks and reattaches output. Only a definitely inactive,
  interrupted job with an existing exact session and verified retained worktree
  can use `--resume <UUID>` once; its saved instructions are preserved rather
  than replaying a new Fix template. Missing/ambiguous state is needs-attention.
  Successful, explicitly cancelled and ordinary failed jobs never auto-resume.
  Success is durable before immediate cleanup; startup catches up cleanup even
  when the task finished while the UI was closed. Under the per-repo metadata
  lock, a fresh receipt/liveness/execution-lock check allows only exact owned,
  clean worktrees to be removed. Changed HEAD must be freshly proven reachable
  in the intended remote PR source. Dirty/untracked/ignored/unpublished work and
  failed/cancelled worktrees are preserved with reasons/paths. The owned branch
  and refs are deleted only after `git worktree remove` succeeds; if Git refuses
  (e.g. initialized submodules) everything is kept and reported retained. Cleanup errors
  never invalidate terminal completion; history/log pointers survive removal.
  Legacy launches without the new registry/session proof are not adopted or
  deleted. No broad cleanup or force worktree removal is used. Each deliberate run uses
  `--yolo` for tool/path/URL permissions without changing global configuration;
  inherited allow-all environment settings are cleared and assisted approval is
  disabled for the child process. The worktree is not a filesystem sandbox.
  New runs persist explicit source-branch push authority in their request and
  launch in a `*-push` runner mode without the `git push` deny (resume keeps the
  same mode); records lacking it stay no-push. Push-authorized launches also
  require every effective push URL of the chosen remote to be the PR's
  repository (prepare re-checks their hash). The exact verified remote, captured
  source ref and a push command that re-checks that hash and uses
  `--no-follow-tags --recurse-submodules=check` (unpublished submodule commits
  block instead of being pushed) are appended to the staged prompt; ref/no-force limits are
  prompt instructions, not enforced. Merge/PR-update command denies and prompt
  restrictions on approval, auto-complete and policy bypass remain. Noninteractive sign-in limitations
  are explicit. Copy prompt remains separate and never focuses another app.
  The row's running indicator derives from run-ID-keyed native history and the
  latest captured per-PR run, not the
  launch RPC or expansion state. Events update its fixed button in place even
  while collapsed; preparing/recovering/running/cancelling remains active until a terminal
  run state arrives.
* Inline PoP prototype: a native resizable pane below the dashboard owns a
  separate WebView2 environment/profile (`PoPWebView2`), with Windows
  primary-account SSO enabled. HTTPS sign-in popups use additional unprivileged
  WebView2 controls in the same pane/environment. They use WinForms WebView2 inside WPF
  `WindowsFormsHost`: the WPF WebView2 control's built-in website-close handler
  closes its containing WPF Window. The PoP host instead defers website close
  callbacks and closes only the still-current popup/pane. There is no dashboard message
  dispatcher, host object or `app.local` mapping on any website surface; web
  messages/host objects are disabled and dashboard RPC also verifies its source.
  Origin display omits URL paths/query/fragment. Local/non-HTTPS navigation,
  external URI schemes and downloads are blocked without weakening browser or
  tenant protections. A captured immutable PR selection guards asynchronous
  initialization/status results against row changes/reuse. A read-only native
  ADO refresh consumes actual policy state on Check status/return/close, without
  marking navigation as approval or incrementing the explicit-order revision.
  Native key/PIN dialogs remain human-only. App-owned SSO is not proof of
  managed Edge/Conditional Access compatibility; external Edge is an explicit
  fallback, never an automatic popup escape.
