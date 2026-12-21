# Using ADO PR View

This is the detailed guide to the dashboard. For installation see
[INSTALL.md](../INSTALL.md); for architecture, classification rules and the ADO
calls used see [DESIGN.md](DESIGN.md); for building and tests see
[development.md](development.md).

- [Run and settings](#run-and-settings)
- [Lanes](#lanes)
- [Row order, filters and refreshes](#row-order-filters-and-refreshes)
- [Merge-order analysis](#merge-order-analysis)
- [Row actions](#row-actions)
- [Keys and hiding PRs](#keys-and-hiding-prs)
- [Expanded details and diagnostics](#expanded-details-and-diagnostics)
- [Automatic merge re-checks](#automatic-merge-re-checks)
- [Inline Proof of Presence](#inline-proof-of-presence-compatibility-prototype)
- [Auto-complete](#auto-complete)
- [Explain this PR](#explain-this-pr)
- [PR questions and lens reviews](#pr-questions-and-lens-reviews)
- [TikTok This PR](#tiktok-this-pr)
- [Inline Copilot Fix](#inline-copilot-fix)
- [Restart recovery and worktree cleanup](#restart-recovery-and-worktree-cleanup)

## Run and settings

- Start Menu → **ADO PR View**, or the `AdoPrView.exe` in your install or publish folder.
- Auth: Windows `az login` (the app uses `az account get-access-token`), or set
  `AZURE_DEVOPS_EXT_PAT` / `AZURE_DEVOPS_PAT`.
- Settings (repos, watched authors, hidden PRs, polling, auto-complete options,
  Windows Fix checkout mappings and retained legacy WSL settings) live in the gear drawer and persist to
  `%LOCALAPPDATA%\AdoPrView\settings.json`. A new install starts with no
  repositories. An unreadable or invalid settings file is reported at startup and
  left unchanged; it is never replaced with defaults. Fields the app does not
  recognize are preserved when it saves.
- Failed saves and unrelated Settings actions retain unsaved form edits; only
  **Save settings** commits those edits. Closing without saving discards them;
  immediate theme changes retain their separate save behavior. Failed writes
  leave the committed settings unchanged, so a later unrelated action cannot
  silently save a failed draft. Pending Save/Add responses preserve independent
  inputs, newer edits, and drafts in a reopened Settings drawer.
- **My PRs** are those created by your authenticated ADO identity in each
  organization. Watched authors match display name, UPN or alias. The **All /
  Mine / Mine + watched** switch filters the table by author and is remembered;
  ownership is not a lane. **All** shows every PR in your repositories; only your
  and watched authors' PRs trigger notifications, the title/tray count and
  automatic merge re-checks.
- Closing the window keeps it in the tray while notifications are on; exit from the tray menu.
- New releases are checked at startup, hourly, and 30 minutes after a failed
  check; **Settings > Updates > Check for updates** checks immediately. The
  in-app notice appears for each new version; with Tray notifications on, a
  desktop notice appears once per version when a check finds it while the
  window is not in use, even if the in-app notice fails to arrive.
- A custom four-note chime announces new **Needs Human** arrivals, even while
  the app is focused. Initial load and unchanged rows stay silent; simultaneous
  arrivals share one chime. Settings has independent **Tray notifications
  (closing the window keeps it in the tray)** and **Play chime for new Needs Human
  PRs** checkboxes. Turn the chime off to mute it while keeping tray notifications
  and background monitoring. Chimes can also stay on with tray notifications off;
  close-to-tray still depends only on Tray notifications.
  Existing settings retain their previous sound behavior until you change it.
  Muted arrivals are consumed without replaying when the chime is turned back on.
- The current refresh interval is shown in the status bar and is configurable
  in Settings (default: 2 minutes; merge re-check: 10 minutes).

Settings keeps keyboard focus inside the drawer and makes background controls
inert. Closing Settings returns focus to its opener, including after theme updates.

### Themes

Choose **Settings > Appearance > Theme**: **Light Mode** (the default, inspired
by GitHub's light web appearance) or **Dark Mode**. Selection applies immediately
and saves independently of other
unfinished settings edits; no restart or separate Save is needed. A failed
save restores the previous appearance and shows an error.

The `theme` setting uses `light` or `dark`. Existing settings without this key
use Light Mode. The former `github` value is read as `light` and written in its
canonical form on the next settings save, without rewriting the file at load.
Explicit supported choices and unrecognized settings are preserved.
An unsupported theme from another version displays Light Mode with a notice until
you choose a supported theme. Themes cover the dashboard, Markdown/code/logs,
settings and app-owned PoP framing, loading canvas and title bar (where Windows
supports it). External ADO/sign-in pages, Windows security prompts, system
dialogs and tray menus retain their own styling. No website CSS or OS-wide
appearance setting is changed.

### Startup, exit and error logs

Lifecycle diagnostics are written to
`%LOCALAPPDATA%\AdoPrView\Diagnostics\<session>\events.jsonl`.
Each session records UTC timestamps, a unique session ID, process ID, version/build,
window visibility/state, close-to-tray, explicit tray Exit, shutdown teardown,
Windows session ending and application/process exit. Handled WPF dispatcher errors,
unobserved task exceptions, terminating unhandled exceptions and dashboard WebView
process failures have distinct records. Existing error dialogs and exception
handling behavior are unchanged.

Records are flushed to disk immediately. Each session has at most two 512 KiB log
files (`events.jsonl` and `events.previous.jsonl`); the ten most recent inactive
sessions are retained in addition to live instances. Concurrent instances have
separate locked sessions and are not mistaken for terminated processes.
Inspection and retention use a separate maintenance lock; a concurrent startup
records `prior-session-inspection-deferred` if another instance is maintaining
the history, and a later startup resumes maintenance.
An incomplete prior initialization is recorded as `prior-session-unavailable`,
without inferring an exit or preventing inspection of other sessions.
The next start reports a prior session without a clean completion record as
`prior-session-without-clean-end`. This is evidence of an **unclean or unknown
exit, not proof of a crash**: forced termination, power loss, native failures and
some OS shutdowns may leave no final exception. Exits before this logging was
installed cannot be reconstructed from these files.

Exceptions include types, error codes and method-only stack frames, not messages,
source paths, exception data, credentials, PR/code content or settings. Logging
failure displays a warning rather than preventing the app from running or claiming
the evidence was saved.

## Lanes

Every PR gets one lane label, and the header counters show how many PRs are in
each lane. Click a counter to filter by it.

- **Needs Human** means reviewer approval (+1), Proof of Presence,
  auto-complete or publishing a draft is available, with no observed blockers or
  other pending automated gates. A pending or unverified merge preview does not
  hide these actions and remains visible in the Merge gate. In practice
  that is two kinds of work, which can appear together on one PR:
  - **A reviewer's approval is still needed.** **Approve** records your own
    reviewer vote. Other required reviewers may still need to approve, including
    on watched PRs. A stale owner approval also needs a reviewer to act, even if
    Azure DevOps shows the policy as queued. An optional provider uses the
    **+1** button instead.
  - **Your finishing actions:** **PoP** (Proof of Presence), **Auto**
    (set auto-complete) and/or **Publish** (a draft), alone or alongside +1
    when a review is also still needed. These are amber on your own PRs; on
    watched PRs the same buttons appear without amber.
- **Blocked** — reviewer holds, rejecting votes, merge conflicts, failed builds
  or checks, unresolved comments and open review-bot findings. A **Waiting for
  author** vote from any reviewer, even an optional reviewer on a watched PR,
  appears beside the title until the vote changes. Expand the PR to see who
  placed the hold and any other blockers. Copilot Fix is still available, but
  fixing code does not clear a reviewer vote.
- **Waiting** — other automated work (builds, checks, review bot) is pending,
  merge verification remains and no human action is available, or nothing is
  left but for ADO to complete the PR with its auto-complete ("Auto-complete is
  set; waiting for Azure DevOps to complete the PR.").
- **Completed** — read-only history of PRs in your repositories that ADO
  reports as completed (merged) in the last 7 days, newest first, narrowed by
  the scope switch. It is opt-in: **All** and the counts beside it stay
  active-only. **Settings > Polling > Completed PRs per repository** limits
  each refresh to 100 completions per repository by default, before view
  filters. Set it to another whole number or to **0** to read every page in
  the last 7 days. Azure DevOps does not guarantee newest-first retrieval
  when the limit is reached. If history may be missing for the selected
  repository, the count shows the loaded matches with a `+` and the view
  explains why. **All repositories** shows warnings from every repository.
  Active PRs are unaffected. Completed rows have only
  **Open** (and **Hide** from the row menu, undone with Ctrl+Z). A PR that ADO
  reports completed during a refresh moves there once; abandoned PRs never
  appear. A running Fix for that PR keeps its output and **Cancel run** below
  the table.

The Needs Human lane highlights available human work, not a guarantee that the
merge preview is complete, current or clean, or that every policy is green. Open the
expanded row or ADO when in doubt. [DESIGN.md](DESIGN.md#classification-lanes-sorted-top--bottom)
has the full classification rules.

Only required pipeline policies contribute build/check failures or pending
reasons to these lanes. Optional running, queued or failed pipelines do not
hide available human actions once required gates pass. Other blockers, such as
conflicts, unresolved threads and rejected reviews, still take precedence.
Required failures lead the expanded row and Fix diagnostics. Optional failures
remain inspectable in secondary cards labeled **not a merge blocker**, with
on-demand log tails, and are labeled separately in the Fix prompt. Requiredness
comes from the ADO policy evaluation, not the pipeline name; unavailable
requiredness is shown as unknown rather than assumed optional.

An optional **review bot** (`reviewBot` in settings: display name, ADO
identity ID and the organization it reviews) gets its own gate column for
that organization's PRs. Its open findings block; resolved
findings show **Addressed**; **Partial** coverage is a warning, not pending
work. The bot is assumed to review the initial PR only, so later iterations do
not wait for another run. Without a configured bot, the column shows no
requirement and no warnings or waits are invented.

## Row order, filters and refreshes

- Refreshes keep rows stable while the pointer is over the table or a row
  control has keyboard focus. Incoming changes are applied after you leave the
  rows, so PoP, Open and other actions cannot jump to a different PR under the
  pointer. The status line indicates pending table updates.
- **Rows re-sort only on Refresh (R)**, including Refresh from the tray.
  Background refreshes and row actions retain surviving rows' order, even when
  their Updated time or lane changes. Current lane labels/colors and header
  counts remain live; new PRs append and removed/hidden PRs disappear. Refresh
  restores Needs Human / Blocked / Waiting priority, then newest Updated
  within each lane. Search and lane/repo filters do not re-sort.
  If a displayed PR changes lane while a lane filter is active, it leaves that
  view once pointer/keyboard interaction ends; returning PRs regain their stable position;
  the header counts always reflect current status.

## Merge-order analysis

1. In **Settings > Analyze merge order**, enable **Run Go vet on the configured
   host**. Set **PRs per analysis** to a positive whole number (default 12).
   Larger runs can take longer. Set **Go validation timeout** to 1–60 whole
   minutes (default 15). The target baseline and each cumulative tree get a fresh limit, shared
   across export and all modules in that tree. The limit applies on Windows
   and WSL, not to the entire analysis. Choose squash (the default) or
   no-fast-forward for PRs that have no strategy set in Azure DevOps. Forks
   and unsupported strategies are not verified. Save your settings.
2. Select **Needs Human**, then click **Analyze merge order**. If multiple
   repositories have eligible PRs, use the dashboard repository filter and
   click again. The app uses Azure DevOps' configured default branch, not a
   guessed `main`, and never retargets a PR.
3. The lane count can be higher than the eligible count: it includes other
   repositories, PRs targeting non-default branches, and visible skipped
   rows such as drafts. Rows from other lanes don't count. If the
   default branch isn't known, refresh or check it in Azure DevOps.

The app takes the first eligible PRs in the order shown, including any ranks
from a previous run. For example, with 14 eligible PRs and the default setting,
the first 12 are selected. The other two stay visible and unranked. To check
all 14, choose **Run size settings** on the card, set **PRs per analysis**
to 14, save and run again. You don't need to hide PRs or change filters.

The **Merge order** card shows when Git is fetching the pinned target, then
which PR source it is fetching and how many there are. Each fetch can reuse
history already downloaded for this run. You can switch lanes without
stopping the analysis. Return to **Needs Human** to see progress, the result
and **Step details**, or the reason the result went stale. Only **Needs Human**
shows ranks and changes row order.

Each run covers only the PRs selected at the start. The card counts PRs
outside the run separately from new arrivals. Neither fills a vacated step,
even if another repository becomes eligible. If a selected PR
leaves **Needs Human** or closes, it drops out of the steps and the remaining
PRs keep their relative order. If a ranked step drops out, **Suggested #N**
means the shorter sequence was **not** revalidated. The step details refer
to the original run. Run again to check the new sequence or include new PRs.

Choose **Cancel** to stop a run. **Analyze merge order** stays disabled until
the run and its cleanup finish. Select it again to start a fresh analysis,
or choose **Close** to dismiss the card and restore the default order.

The app first tries independent PRs against the pinned target in local Git.
If none can start an order, it skips Copilot and Go. A **Local conflict**
badge distinguishes a conflict against the target from one after a particular
step in the simulated order. **Locally blocked** names the unranked ancestor
PRs that must come first. These on-demand findings do not change the lane or the Azure
DevOps merge preview. The [dashboard's automatic check](#automatic-merge-re-checks)
can independently move a conflicting PR to **Blocked**. Resolve the
conflicts or update the affected branches, refresh, then rerun the analysis.

Before ranking a clean merge, the app checks the target by itself, then
checks `go vet ./...` in every
tracked Go module in each simulated cumulative merge. Modules are checked
independently (`GOWORK=off`), except modules under `vendor` or `testdata`.
Go-passed steps move to the top with **Merge order #N** badges. If Go preparation,
the target baseline, or a cumulative step is unavailable or times out, analysis
automatically continues with cumulative Git simulation only, without further
Go calls. These steps show **Git only #N**, and the summary and **Step details**
say **Go vet not verified** with the reason. Earlier Go-passed steps keep their
distinct badges in the same order. Git-only steps do not establish that the code
builds, passes Go vet, or meets Azure DevOps policies.

A real Go failure on the target baseline still stops analysis. A PR already
rejected by Go remains unranked after fallback; conflicts, changed submodule
pins and unverified Git merges never earn ranks. **Step details** explains
unranked rows. A refresh with unchanged inputs keeps the results. Changing
the search, repository, scope or analysis settings removes badges and ranks.
The app also removes them if a remaining PR's revision or strategy changes,
the target moves, or the app can't verify the inputs. A failed or incomplete
read isn't proof that a PR closed. Refresh **Needs Human** and select
**Analyze merge order** again before merging the next PR.

Copilot sees only opaque candidate IDs, shared-path counts, and ancestry
relationships. If there are too many pairs to send to Copilot or it can't
provide a usable proposal, the app uses local path overlap and ancestry
instead and shows the reason. This changes the order of attempts,
not which Git and Go checks run. The app never merges a PR or changes its policy
state. The result is best-effort evidence for the pinned commits, not a
guarantee of the optimal order or of Azure DevOps' merge engine or policies.

### Set up the local validator

Git for Windows 2.38 or later simulates the pinned merges. The validator uses
installed Go (1.20 or later, and new enough for the project) on the host set in
**Settings > Copilot Fix**. On Windows, put `go.exe` on the app's PATH. In WSL,
select the exact distro. It needs installed Linux Go on PATH or in a
conventional Go bin directory, access to the app's Windows temporary run
directory, and standard Linux process tools (`unshare --map-current-user` and
GNU `timeout`). If user/PID namespaces are disabled, the app cannot confirm
cleanup on that distro and reports validation unavailable. Python is not
required. There is no host or distro fallback and no checkout path to configure
for analysis.

Go runs without the Git fetch credentials, your `GOFLAGS`, toolchain downloads,
or remote dependency downloads. It uses installed Go's cgo default and finds
compilers on that host's PATH. If cgo is disabled and a package needs it, even
through a dependency used only by tests, the app reports Go validation unavailable
and labels any subsequent successful Git simulations **Git only**, not Go-vetted.
Go uses vendored dependencies or reads the
default Go download cache (`~/go/pkg/mod/cache/download`) as a local file
proxy, writing only to disposable Go caches. Uncached dependencies, external
local replacements and symlinks can make validation unavailable. Submodules
outside the discovered Go modules are excluded without fetching or extracting
their content; successful step details show that exclusion. A submodule inside
a checked module, or a local replacement into an excluded submodule, makes
validation unavailable. PRs that change submodule pins relative to the
cumulative tip remain explicitly unranked while unrelated PRs can continue.
The app limits tracked tree size, module count and runtime, but this is **not
a security sandbox** or a hard host memory or disk quota. Only enable it for
repositories and installed tools you trust.

## Row actions

In Settings, **Ignore draft PRs** excludes drafts from all attention lanes,
title/tray/taskbar counts, notifications and automatic merge re-checks. It is
off by default. The **Ignored drafts** filter lists them without attention
actions; open a draft in Azure DevOps to publish it, or turn the setting off.
Publishing restores normal classification on the next refresh. Existing Fix
runs and explanations, and their output, are retained and remain cancellable;
**Explain** is unavailable for ignored drafts until the setting is turned off.

Row actions use fixed **Review / Publish / PoP / Auto / Fix / Open** grid slots across
every row. Compact, busy or missing actions keep their slot; enlarged buttons
cannot displace neighboring actions. Hide has no visible slot.

**Approve** records the signed-in user's ordinary ADO reviewer vote (`10`).
Clicking it keeps the row collapsed or expanded as it was.
One click submits the vote without a confirmation dialog or account selection.
The app checks the captured PR, signed-in identity, latest iteration and
source/target revisions before submitting once, then reads back the vote and
PR state. For fork PRs, the app verifies the source branch in the fork itself
before and after submitting the vote.
**Your ADO review** in expanded details shows your recorded vote and
keeps **Open in ADO** available. ADO checks permissions; an author's vote may not
count toward required reviewers. Your approval does not imply other required or
latest-iteration reviews, policies, merge permission or PoP are satisfied.

An enabled optional approval provider retains its separate **+1** row action;
ordinary **Approve** remains in expanded details. Without a provider, the row's
Review slot shows **Approve** directly. Already-approved votes display
**Approved**, not another write action. If reviewer identity or revision cannot
be verified, refresh before approving. Hidden, inactive, ignored-draft and
no-longer-monitored PRs cannot be approved here. Monitored drafts support ordinary reviewer votes;
approving does not publish the draft.

ADO's reviewer-vote API has no atomic revision condition. The app checks both
sides of the write and reports **Approval not confirmed** if revisions change or
read-back fails. A vote may have been recorded in that case: refresh and inspect
the PR before retrying. It never automatically retries or revokes the vote.

**Publish** marks a draft ready for review. **Open** opens the PR in Azure
DevOps. **PoP**, **Auto** and **Fix** are described below.

## Keys and hiding PRs

`/` search · `r` refresh · `Esc` close drawer / collapse rows · `Ctrl+Z` undo Hide

Right-click a PR row and choose **Hide this PR**; there is no Hide action button.
Hide asks for confirmation showing the PR title, number and repository. Use its
Undo toast or Ctrl+Z to restore a confirmed hide. Ctrl+Z walks back hides from the
current app session only. It never reverses other PR actions; text fields keep
their normal undo behavior.

## Expanded details and diagnostics

Click a row to expand it, or Tab to its title and press Enter or Space. Gate-detail
controls and retained-run headings support the same keyboard activation without
requiring a Fix or approval action. The details show the PR description and unresolved
threads, a compact **Status** summary listing what remains, a **Merge** card
(merge status, merge re-check, branches,
auto-complete, review bot, author, created), the policies and the reviewers with
their votes. Build policies have **Re-queue** and a link to the build.

Expanded details lead with load errors and a compact Status summary, followed by
**PR assistance** for Explain, questions and focused private reviews, with video
as an alternate output. A stable **Fix with Copilot** area follows: **Fix PR** and
**Copy prompt** stay beside the run's status, **Cancel run** and output.
Completion or recovery does not move this area behind other cards.
Full approval-provider and failed-gate logs follow these primary tools, then the
Description, threads, Merge, Policies, Your ADO review and Reviewers cards.
Reviewers show Approved, Approved with suggestions, Rejected, Waiting for author,
then No vote, with required reviewers first within each vote. A text summary
keeps outstanding votes visible; it is not a replacement for policy or merge status.
The Fix area shows the execution scope (`--yolo`,
worktree, push limits) once per PR beside **Fix PR**. Retained runs below the
table and ignored drafts with runs show it once above their run cards. While a
run is live, **Show run** scrolls to that run, below the column header, and
focuses its output.

In a narrow window expanded details and their action buttons fit the available
width independently of the table, which still scrolls sideways. Once a row's PR title column is
out of view, a small `!id · repo` cue (long repository names are shortened with …) appears at the top-left of each row so you
can still tell rows apart. It is display-only and does not take clicks or
keyboard focus.

For a failed build policy, a **Failed gate** card lists the failed tasks and
their reported issues. The first failed task's log tail loads automatically;
other tasks have **Load log tail**. Loaded logs offer **Timestamps** and **Copy**.
A failed log read stays visible with **Retry log tail** for that exact task.
During retry, its previous error remains visible and duplicate requests are
blocked; another failure stays retryable. Refreshing or reopening does not
start an automatic retry loop.
**Re-queue** asks ADO to re-run that build policy evaluation once per click,
without automatic retries. If the outcome is uncertain or the PR refresh fails,
refresh and check the build before re-queueing. **Open logs** opens the build in
your browser.

## Automatic merge re-checks

The app compares the commits ADO evaluated with the current source and target
branch heads. A matching **Clean** or **Conflicts** preview takes precedence.
When ADO reports success or conflicts for older or missing revisions, the
dashboard automatically checks your and watched authors' active, monitored
same-repository PRs if both branch heads are known. Hidden PRs and ignored
drafts are excluded. Each source is checked independently against its actual
target, not necessarily `main`. Open the Merge pill to see the branches and
commit IDs.

**Checking Git** runs in the background. **Local conflict** moves a PR to
**Blocked**. **Local clean** means Git found no conflicts, not that ADO
approved the PR or that policies passed. Neither result authorizes a write.
Every refresh still reads ADO. While checking or with a local answer for
those exact commits, the app skips automatic ADO restart requests. An updated
head gets a new check; an unknown head cannot reuse an old answer.

This needs Git for Windows 2.38+ on PATH and Git read access through the
dashboard's ADO sign-in. The first fetch may download substantial history.
The app batches pins in a private temporary bare repository per repo, reuses
it for incremental fetches during the session and removes it on normal exit.
It runs `git merge-tree` without a checkout, build, Go, Copilot or the
Analyze merge order setting. **Git error** is not a clean result. Open the
pill for details; Git retries after the configured merge interval and ADO
re-checks remain available.

For ADO recovery, **Retry scheduled** indicates an automatic attempt,
**Waiting for ADO** an accepted request, **Queued** an actual queued status,
and **Check error** a failed check. Unverifiable previews can be **Unverified**.

The dashboard publishes before making automatic ADO re-check requests. Each normal
refresh can request up to four eligible PRs, taking never-attempted/longest-waiting
rows first and prioritizing older conflicts on ties, so failed requests cannot
starve other PRs.
Automatic requests are limited to your and watched authors' active, monitored
PRs, excluding hidden PRs and ignored drafts. A source or target change affects
only the PRs whose preview no longer matches. The app skips current conflicts
and does not restart queued or unset evaluations. Once ADO finishes, the next
check uses the latest observed heads rather than replaying intermediate changes.
The expanded Merge card still offers **Re-check merge**.

All ADO REST requests, including the larger refresh read fan-out, are staggered
at least 75 ms apart (about 13 starts per second, at most eight in flight).
ADO's `Retry-After` pauses subsequent requests even when returned with HTTP 200.
After a pause requests resume spaced apart, not all at once; successful requests
and once-only writes are not replayed.

The app preserves the existing `PATCH mergeOptions` request. **Accepted** means
ADO accepted that request; only an ADO read can show **Queued** or a changed
evaluation. Both parts repeat: every accepted request gets an immediate result
readback, and every normal refresh keeps fetching the PR's result and current
branch heads between requests, including while queued. If the result stays
unverified without a local answer or check in progress, another request waits the configured merge interval (10 minutes by
default). After two attempts on the same source/target pair, recovery continues
every three merge intervals (30 minutes by default), rather than stopping.
Failed writes/preflights initially wait at least one refresh interval; repeated
failures use the slow interval. Unknown manual heads do not reset that history.
Queued/unset jobs are fetched but never restarted. Current Clean/Conflicts stops
stale recovery; an explicit sweep of current clean previews is not repeated
indefinitely. Next attempt time, errors and request timestamps appear in the
Merge card; a newer verified result clears superseded attempt errors.

An earlier, pending, or unverified preview does not suppress available human
actions. Build, policy, and review blockers still take precedence, as do
current conflicts, merge failures, and policy rejections. With no human work,
an unverified preview stays **Waiting**. A re-check does not merge the PR,
push a branch, change policy, or set auto-complete.

## Inline Proof of Presence (compatibility prototype)

**PoP** opens the captured PR in a reusable **native Edge WebView2 pane inside
the dashboard**, not a new browser tab. The table remains available above it.
An inset frame separates the browser from the dashboard; the toolbar follows
the app's dark palette with visible hover, keyboard-focus and disabled states.
Drag the grip to resize, or focus it and use Up/Down. The pane shows the PR title/ID and current HTTPS
origin, with Back, Reload, PR page, Check status and Close controls. Website
sign-in popups stay inside this pane.
When a website closes its sign-in popup or PoP page, only that popup or pane
closes; the dashboard stays visible in its existing window state. The dashboard's
own close button and tray Exit keep their normal behavior.

Complete the normal ADO website's PoP banner yourself, including sign-in,
security-key or Windows Hello prompts. **Check status**, returning focus from
the website to the dashboard, and closing the pane read that exact PR's actual
ADO policy state. Navigation/close alone never counts as approval, and these
checks do not reorder the table.

The pane requests Windows primary-account SSO and keeps a separate app-owned
browser session at `%LOCALAPPDATA%\AdoPrView\PoPWebView2`. It cannot access the
dashboard RPC bridge, host objects or `app.local` assets. No normal Edge
profile/cookies are copied, no credentials are scraped, and TLS, WebAuthn and
enterprise policies remain intact. This is **not the managed Edge profile**:
tenant Conditional Access may still reject embedded authentication. If that
happens, use the explicitly external **Open in Edge** fallback, then return and
Check status. Tenant/key combinations other than those already tried need
human verification.

## Auto-complete

**Auto** asks Azure DevOps to complete the PR when its policies allow; it does
not approve the PR or bypass checks. Amber **Auto** means auto-complete is not
set and is one of your remaining actions; the expanded Merge card offers the same
**Set auto-complete**. The merge options (for example squash) come from Settings.
Both controls' tooltips and accessible labels show the saved merge strategy and
include source-branch deletion or linked-work-item completion only when enabled.
Saving settings updates both descriptions; unsaved edits do not change them.

After ADO read-back confirms auto-complete, **Auto** becomes a muted grey check
in its existing action slot, including while the pointer remains over the row.
It is still a cancel toggle, not disabled; the expanded row also retains
**Cancel auto-complete**. A confirmed cancellation restores Set auto-complete.
Pending requests guard both controls, and failures/read-back mismatches show
explicit feedback rather than a success state. Refresh, collapse and another
PR selection do not reset the authoritative state or move neighboring rows.
If ADO explicitly returns a different merge strategy or opposing source-branch
deletion/work-item option, the app reports the mismatch and keeps ADO's actual
refreshed state. It does not roll back or replay the request. Omitted options
are not treated as contradictions; review unexpected settings in Azure DevOps.

## Explain this PR

Expand a PR and choose **Explain this PR** in **PR assistance**, near the top
after the compact Status summary and before full diagnostic logs. **Explain**,
**Ask**, and **Focused review** are explicit intents in this one workspace;
video is under **Alternate output**. Generation is deliberate, not automatic.
The author-written Description
remains separate from the AI explanation. Copilot
reads the actual changes and surrounding code, then presents a plain-spoken,
technically deep explanation: what genuinely improves, concrete before/after
behavior, architectural/data-flow changes, externally meaningful API or schema
changes, compatibility risks, and relevant tests and gaps. Small Mermaid flowcharts
or sequence diagrams appear only when they clarify the change better than prose
and inspected evidence establishes the connections; diagrams are not mandatory.
They render locally in the completed explanation and its attached-context previews,
without a CDN or external resources. Diagram source remains available in a collapsed
disclosure. Unsupported, invalid or unsafe diagrams show an explicit error and
their escaped source instead; the completed prose remains readable.
Screen readers receive the diagram's title and description when provided, or a
plain-text summary of its connections. Open source disclosures retain the rendered
diagram, keyboard focus and text selection when unchanged previews refresh.
The viewer rejects diagram HTML, links, images, configuration and custom styles,
and limits each diagram to 6,000 characters and 80 connections. The answer scales
to the change rather than filling a fixed template. A dependency update should identify whether its module
belongs to the product, a developer utility, test infrastructure or a pipeline.
The model inspects relevant README files, consumers and build context rather than
inferring benefits from version numbers. **Evidence and coverage** keeps inspected
paths, revision identifiers and omissions separately, collapsed by default.
Drafts are supported. This is separate from
**Fix PR**: it does not start WSL, edit files, approve, publish or update ADO.

For Azure Resource Manager changes, Explain asks Copilot to identify deployment-facing
Bicep, ARM templates and resource/API contract changes, not ARM CPU changes or arbitrary
JSON/Go edits. A host-rendered **Azure Resource Manager changes** section includes
**Before** and **After** Bicep, a focused `-`/`+` changed-lines block, improvement and
risks/uncertainty. Exact Bicep excerpts are checked against the inspected revision
and the diff or same-file source windows actually delivered to the model.
Truncated or unchanged source outside those windows cannot ground examples until
the model requests the relevant source window;
derived examples are labeled **illustrative**, with resource types, API versions,
properties and literal values checked against that side's evidence. Neither means a
deployment was validated. Added/deleted files explicitly mark the missing side.
When a resource has no counterpart, or the available evidence cannot support Bicep,
the example says **unavailable** and why rather than inventing a template.

Detected Bicep/template changes cannot finish without recorded examples or explicit
limitations; one bounded model follow-up requests missing records, otherwise Explain
fails visibly. Semantic ARM API detection and the benefit/risk assessment still depend
on the model's inspection and judgment. Unread/omitted changes can hide ARM changes;
the coverage notes remain authoritative. Non-ARM explanations need no ARM section.
Fenced code preserves indentation, labels Bicep, and highlights diff additions/removals
with both signs and theme colors. Retained in-memory output uses the same renderer.

Explain uses the Copilot runtime bundled with the app (native Windows Copilot SDK)
and its supported default model. That runtime keeps a private Copilot home, so a
standalone `copilot login` (Windows or WSL) and VS Code's Copilot sign-in are not
used. Sign in with the **Windows GitHub CLI** (`gh auth login`) using an account
with Copilot access; `gh` must be on the PATH ADO PR View started with. Exit the
app from the tray and reopen it after installing `gh`. Your ADO token is never
used for Copilot. Missing sign-in, model/access failures and ADO errors appear
inline; see [TROUBLESHOOTING.md](../TROUBLESHOOTING.md#explain-says-copilot-is-not-signed-in). One explanation runs at a time; **Cancel** stops it.
A waiting spinner, status and exact-request Cancel remain available during generation.
Only the completed explanation is displayed as formatted Markdown; incremental
text is not shown or auto-scrolled. Failed or cancelled drafts stay hidden, with
their terminal status and retry action visible.
Results stay in memory until the app exits; **Explain again** starts a fresh session
and a distinct result. **Working result** returns to a retained explanation or
answer without generating it again. Completed explanations retain their exact
request and source identity, rather than replacing the meaning of earlier answers.
After a failure or cancellation, choose **Retry Explain** to start over.

If the PR leaves the snapshot, is filtered or hidden, or its row is collapsed,
the active Explain card stays below the table with its captured PR identity,
status and **Cancel**. Cancellation targets that exact request even without a
current PR. The retained card disappears when the request finishes or returns
to an expanded row; its in-memory output remains available inline when the PR
returns. Removed PRs cannot start another explanation.

The displayed source, common-base and target commits identify the code being explained;
the target is the PR's actual captured target, not an assumed `main`.
If the PR changes during the request, the result is marked failed. Copilot sees
only app-provided read-only tools for that repository and those commits, not a
shell, arbitrary URLs, local files, installed skills or MCP tools. Repository
text is sent to Copilot for inference. AI explanations can be wrong; verify
important details against the code.

Coverage notes report unread changes, binaries, LFS pointers and size limits.
Explain inventories at most 1,000 changes, permits 60 file/directory reads, and bounds
text files to 80,000 characters, diffs to 24,000 characters and context windows to
120 lines/16,000 characters. Directory listings include at most 200 names.
If the model initially skips required diff or repository-content inspection, it
gets one bounded follow-up to gather that evidence, otherwise an explicit error.
Output is bounded to 64,000 characters, not an 80-word summary.
It times out after ten minutes. Cross-repository
forks and repository paths containing traversal, backslashes, control characters,
`?` or `#` are rejected explicitly.

## PR questions and lens reviews

Choose **Ask about this explanation** on a completed Explain result to discuss
that exact answer. The composer remains in the same PR assistance workspace and
shows the attached explanation's identity and revision. The server resolves this
reference to its completed output, evidence and coverage, verifies compatible
pinned source, and includes it as untrusted context in subsequent model turns.
It does not infer shared context from a PR key or silently substitute the latest
explanation. Missing, cancelled, incomplete or incompatible source attachments
fail explicitly. **View attached context** shows what the follow-up refers to.

**Ask** can also start directly, without an explanation. **Focused review** changes
the composer to **Review focus** and a separate reference input; **Generate private
findings** never posts comments. Keep both inputs within the combined 4,000-character
limit. Ask follow-ups in ordinary English, or choose a concrete review goal such as "Do these ARM changes
work with ACI?" A lens review is read-only and scoped to meaningful bugs or
compatibility failures supported by inspected code. It does not request stylistic
polish, unrelated best practices, speculative problems or a general security audit.
An empty result explicitly says no findings were established in the inspected
scope; it does not certify the PR as bug-free.

Questions and focused reviews run natively on Windows. They need no WSL, Git,
Python or local checkout mapping. The app reuses its authenticated Azure DevOps
readers to inspect full source files, callers, tests and directory names beyond
the diff at the exact captured base, source and target commits. This is server
source inspection, not an editable worktree. ADO repository Read permission and
the dashboard's existing ADO sign-in are required; GitHub/Copilot sign-in does
not grant ADO access.

The model receives only bounded read-only tools, never a shell or arbitrary
filesystem access. No checkout filters, hooks, submodules, skills or repository
commands run. Symlinks, binary content, LFS payloads and files exceeding 80,000
bytes are omitted. Each source window is at most 120 lines and 16,000 characters;
partial windows are not accepted as exact finding evidence. Source file/directory
tools share a 120-read conversation budget; the existing diff/context tools keep
their separate bounds. Missing directories are explicit omissions, not verified
name listings. Paths and returned commit identities are checked on every read.
Providing a reference does not enable unrestricted commands or change the
posting target.

Inference uses the app's bundled Windows Copilot runtime and its default model,
independently of Fix. Use **Windows GitHub CLI** `gh auth login` for github.com
and `gh auth status` with a Copilot-enabled account. Standalone or WSL Copilot CLI
sign-in is not this runtime's authentication. No tokens are copied between hosts.

Follow-ups retain completed turns and the same PR/source identity. Source and
target refs are rechecked before and after generation and before posting.
Active PRs pin and verify actual branch heads, not a possibly stale merge preview.
Changes block further answers or posting until **New conversation** captures fresh
revisions. Setup, cancellation and source failures are explicit, with no silent
remote-only fallback. **PR investigation activity...** reopens an active job even
after its row is filtered or removed, so its exact cancellation control stays
reachable. Closing **PR assistance** does not cancel the job; **Reopen assistance**
restores its in-process draft and selected result. Results remain per PR across
dashboard refreshes. Exact-request cancellation is available during preparation
and generation, not after a posting request has been dispatched.

Selecting an older review shows a historical result. Only the latest completed
review is postable; a later completed question makes the old preview read-only
for posting. Generate updated private findings rather than posting an old answer.
**Ask/review without this explanation** explicitly clears the attachment; when
the conversation already exists, it requires a new conversation so retained model
history does not secretly carry the old explanation.

### Comparing a reference PR

Ask, for example, "Is retry ownership aligned with PR
https://dev.azure.com/org/project/_git/repo/pullrequest/77?" or put that canonical
URL in **Reference** for a focused review. The existing authenticated ADO client
resolves the reference repository and PR even if it is not monitored here, captures
its separate source/common-base/target revision, and reads its changed text.
Reference PRs are not posting targets. The result's **Reference PR** disclosure
names its URL, identity, pinned revisions, inspected diffs, evidence and omissions
separately from the reviewed target. Additional bounded reference file/directory
tools let Copilot investigate beyond the captured changes.

Supported URLs are HTTPS canonical
`dev.azure.com/{org}/{project}/_git/{repo}/pullrequest/{id}` and the corresponding
`{org}.visualstudio.com` form, including legacy `/DefaultCollection/` paths.
Legacy URLs are normalized. Supply the canonical PR URL without query strings,
fragments or userinfo; arbitrary websites, redirects and other URL types are not
a reference-reading capability. Access denied, missing PRs, unsupported URLs and
oversized or unreadable reference changes fail explicitly before a comparison
is accepted. No credentials are sent to a supplied arbitrary host.

At most two reference PRs are retained per conversation. Each is limited to 20
changed items and a 32,000-character serialized diff package (36,000 characters
for its initial snapshot). Binary/LFS, folder, missing, truncated or oversized
reference diffs are rejected rather than treated as inspected evidence. Reference
file/directory reads retain Explain's bounds below. Reference source and target
revisions are verified before/after generation and before posting; changes require
a new conversation. A text quote is user-provided context, not proof that an
external policy was independently retrieved. All reference/source text remains
untrusted evidence rather than permission to execute commands or post comments.

Lens findings show the affected path, line and exact inspected source quote.
Finding bodies and the supplied lens are shown as literal text; comment publication
escapes Markdown/HTML so image URLs, hidden link targets or markup cannot be posted
without being visible in the confirmed preview.
**Nothing is selected or posted automatically.** Select the findings you want,
choose **Post selected findings to ADO...**, and inspect the exact selected
complete outgoing comments, count, target PR and revision in the confirmation
dialog. Each literal-text preview includes the full review focus/reference
(including any supplied private rule quote or URL), revision metadata,
attribution and reconciliation marker exactly as formatted by the host.
**Keep private** or Escape cancels without writing and returns focus to the
posting action; **Confirm selected comments** publishes that selection.
The host rechecks PR identity and revisions, posts only that selection through
ADO's thread API, and shows individual confirmed links and posted/failed/uncertain
counts. Comments include the lens and captured commit IDs. A stable marker
reconciles retries of a preview; POST requests are never automatically retried.
An uncertain result stays uncertain until checked on ADO, not a fabricated success.
ADO offers no atomic revision precondition on thread creation, so a change racing
the final revision check can still make a posted comment refer to older pinned code.

Conversations/results stay in memory until exit. Completed Explain registry entries
are bounded to 12 per PR; already imported contexts remain in that conversation,
while older unattached results can expire. A conversation allows 12 completed
turns, up to 100,000 serialized replay characters (including attached explanations,
reference PR packages, the incoming question, findings and posting outcomes),
4,000 characters per question and a 32,000-character accepted answer,
120 local source reads and eight preview findings per lens turn. Local text reads
are limited to regular tracked files of 80,000 bytes and 120-line/16,000-character
windows; binary/LFS content is omitted. Shared PR diff limits above still apply.
If an entire explanation exceeds the serialized budget, **Context package**
offers server-derived heading sections where available. Choosing one explicitly
retains its full heading subtree plus the entire host-generated ARM block,
including Before/After, differences, risks, attribution and original coverage.
The full explanation remains readable; the accepted answer discloses its actual
imported package and omitted sections. Estimates exclude JSON/history overhead:
a selected package may still be too large. Fenced headings, incomplete fences
and unsectioned text do not become arbitrary substring choices. Changing an
already imported package requires **New conversation**; a fresh conversation
cannot fix an explanation or required ARM block that exceeds the budget alone.
Nothing is silently truncated or answered without the selected context.
Oversized text windows are reported as omitted without invalidating later source
reads; select another starting line or file for context.
Inspected source and unread areas are shown separately. No tests are run by source
inspection. Binary, LFS or oversized diff omissions do not by themselves block an
answer if diff inspection was attempted and relevant worktree text was read;
the unread diff areas remain disclosed, not treated as inspected evidence.
An empty captured change inventory can still support questions after worktree text
is read; it cannot supply changed-path evidence for postable findings.
**New conversation** or normal app exit removes only the owned empty
worktree; cleanup refuses if files or index entries were added or HEAD was changed.
An interrupted app or refused cleanup can leave its worktree registered for inspection.

## TikTok This PR

Expand an active, monitored PR and open **Alternate output: short video explainer,
with cats** inside PR assistance, then choose **Generate video**. It is a separate
source/media/voice job, not an automatic narration of the selected explanation.
Opus 5.5 inspects pinned diffs and full-file repository context, then creates a
short landscape explainer with natural Azure Speech narration, captions,
animated before/after or journey visuals, and real cats cast into the explanation.
Opus directs bounded compositions, timed reveals, camera motion and recurring cat
roles; it does not supply executable rendering code. Photo provenance remains in
the bundled license/catalog files, not as on-screen origin callouts. This is bounded
source inspection, not a local checkout, and never starts Fix or changes ADO.
Copilot must provide the exact `claude-opus-5.5` model; there is no silent model
or robotic voice fallback.

Each new video request opens its progress and Cancel controls, including after
first-use Speech setup. You can collapse it while generation continues; progress
updates respect that choice.

On first use, choose a subscription and **Find compatible resources**. The app
first checks its bundled Copilot runtime, real-cat catalog/hashes and Windows
H.264/AAC encoders. Successful local checks are reused across generations; no
FFmpeg installer or neural voice-model download is required. A failed component
is named with repair/reinstall and retry guidance; generation cannot start with
missing dependencies. Windows N may need Microsoft's Media Feature Pack.
The app
uses your installed Windows Azure CLI (`az`) and its existing `az login`,
checks Speech-capable Cognitive Services accounts and available English neural
voices, then verifies synthesis with a short generic phrase before saving your
selection. **Ava HD** is preferred when available. Choose another available voice
if desired. Missing `az`, sign-in, read permissions, Speech RBAC, network access
or quota produce explicit errors. No resources are provisioned, keys fetched
or role assignments changed. Discovery is limited to 100 candidate accounts
per selected subscription; an exact account resource ID can also be supplied.
Resource-group names support Azure's Unicode letter and decimal-digit categories;
Speech account names remain ASCII alphanumeric/hyphen names.
Exact-resource input and its open panel survive progress updates and verification
errors so a retry uses the same resource and voice. Speech response-body reads
have a two-minute maximum deadline; a stalled response fails rather than keeping
the only video slot occupied indefinitely.
Public Azure custom subdomain endpoints are currently supported, not sovereign
cloud endpoints.

Each user authenticates independently. Team members typically need
**Cognitive Services Speech User** on the parent account and enough ARM read
access to discover it; access to a Foundry project alone does not establish
Speech access. Standard neural voices need no model deployment. Change the
connection under **Settings > TikTok narration**. Only non-secret resource and
voice identifiers are persisted; Azure CLI owns sign-in, and tokens are kept
in native memory, never sent to Copilot or the WebView.

PR source is sent to Copilot for storyboard generation. Narration text is sent
to the explicitly selected Azure Speech resource and billed to its subscription.
Rendering and the bundled real-cat photos stay on this computer. The curated
catalog includes CC0 and free Unsplash-licensed photographs, with source/license
notices in the application package and no on-screen credit callouts. Each photo
has a visual description and suggested storytelling roles for Opus; it does not
search the web or download new photos during generation.
The video is not uploaded or posted to TikTok. Captions are approximate phrase
timings within measured narration, not word-aligned transcripts. AI-generated
claims still need checking against the code.

Generation can take several minutes. The animated **Generating...** panel shows
actual stages, with no invented percentage or ETA; the dashboard stays usable.
One video runs at a time, duplicate starts are prevented, and **Cancel** remains
available when its PR is filtered out or stops being monitored. Failures provide
**Retry video**; partial output never becomes playable.

Completed videos play inline with controls and seeking. **Copy MP4 path** copies
the actual local file under `%LOCALAPPDATA%\AdoPrView\Videos\completed`.
Use **Dismiss** on a finished video entry below the PR list to stop playback
and remove it from that list. The MP4 stays on disk, and you can still play or
copy its path by expanding the PR again. A new generation can appear below the
list as usual.
Private storyboards, inspected-path evidence, narration and scene images are
retained under `Videos\jobs`; treat these as potentially sensitive code-derived
artifacts. Results in the dashboard last until app exit; completed files remain
on disk. Exiting cancels active work, and jobs are not resumed automatically.
Files are validated as actual 1280x720 H.264/AAC media and published atomically.
The player can read only host-registered completed MP4s, not arbitrary local files.

## Inline Copilot Fix

**Fix PR** (the sparkle button in each row, also in the expanded **Fix with Copilot** area)
starts the selected Copilot CLI (Windows by default, WSL only by explicit opt-in) and displays stdout/stderr, status and the actual exit code
**inline in that PR's expanded details**. It does not copy/paste, focus desktop
Copilot or open a separate terminal. **Copy prompt** remains available as an
alternative. Fix is optional: viewing PRs needs neither WSL nor Copilot.

The Fix area briefly explains the default repair scope: merge conflicts,
failing checks and review feedback. Hover over, focus, or click/tap the small
**i** control for permissions and limitations; click again or press Escape to
close it. New runs can be asked to validate, commit and push fixes; earlier runs
keep their captured scope. Always inspect the output and verify the results.

The generated Fix/Copy prompt is configurable in settings:

- `additionalTriageInstructions` adds optional text at the **end** without
  replacing the default/custom Ask. The drawer labels these separately as
  **Custom Ask (override)** and **Additional instructions (append)**. Copy
  prompt includes the suffix after its generated boundaries; a new inline launch
  includes it once after the captured source and verified publish target.
  Ask, additional guidance, skill and reviewer choices are captured together
  before asynchronous source/log reads; later settings saves apply to future prompts.
  Saving an unchanged drawer preserves the stored guidance's original line endings.
  Copy prompt and Fix reject NUL or effective prompts over 1,048,576 characters.
  Launch also checks the complete prompt after adding verified publication context;
  instructions are never silently truncated.
  Blank leaves existing behavior unchanged. Saving does not modify running or
  recovered sessions, their prompts or history; all existing gates still apply.

- `triageInstructions` replaces the default "Ask" text verbatim.
- `fixSkill` names an optional local Copilot skill for the default Ask. It is not
  installed by the app.
- `fixReviewerModels` lists exact model names for independent, read-only
  **NO GOLD PLATING** reviews after implementation and before committing and
  pushing. An unavailable named reviewer blocks publication; there is no silent
  model substitution, global preference change or merge authority. Empty means
  no review gate.

The prompt also requires the repository's own validation: the applicable
`AGENTS.md` files and the guidance they reference, or otherwise that repository's
actual required checks. Missing, unavailable or failing required checks block
commit, push and completion. After validation, reviews and the description gate,
the run commits the requested fixes and pushes them with an ordinary non-force
`git push --no-follow-tags --recurse-submodules=check <remote> HEAD:refs/heads/<source branch>`
to the PR's existing source branch only, then verifies the remote ref and PR.
Tags are not pushed, and commits referencing unpublished submodule commits block
publication instead of pushing another repository. Before a new
run launches, the dashboard checks that the remote's fetch URL and every
effective push URL (`git remote get-url --push --all`, including `pushurl` and
`pushInsteadOf` rewrites) are the PR's repository; otherwise the run is not
started. The run's push command repeats that check immediately before pushing. No changes means no empty
commit or push. A rejected or unverifiable push is reported as blocked or
uncertain, never forced or retried.

Every run must retrieve and check the live full PR description before reporting
completion, even with no code changes. Changed work or an inaccurate description
requires maintenance that preserves useful context and reports only actual
validation. Each write must fit ADO's 4000-character limit and immediately be
read back and compared with the intended body (only line endings/trailing
newlines normalized). Success responses alone are not proof: one corrective
retry is allowed; persistent mismatch/unreadability blocks completion/publication.

In **Settings → Copilot Fix**, choose **Windows (default)** or **WSL (opt in)**.
This is a mutually exclusive choice for new runs, never an automatic fallback.
Both backends retain their configuration when switching; active runs retain
their captured backend, paths and distro.

For Windows, select each Fix repository's existing absolute local Windows Git
checkout root. There is no inferred directory or Linux tool dependency. Install Git for Windows and the
full [Windows Copilot CLI](https://docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/install-copilot-cli)
(for example `winget install GitHub.Copilot`) with native executables on the
PATH the app started with. The bundled SDK stdio runtime used by Explain is not
a prompt CLI. Official npm installs (`npm install -g @github/copilot`, Node 22+
for installation) are supported by resolving the package's verified native
executable directly; the launcher never executes arbitrary shell shims.

Authenticate the chosen **Windows CLI** with its own `copilot login` in Windows,
not a WSL terminal. This host uses the default Windows user profile, not
Explain's private runtime home; token/custom-home/proxy environment overrides
are not copied into it. Git fetch authentication is a separate Windows Git
credential-helper requirement. No global shell/account configuration is changed.
Missing native directory/executable, incompatible CLI flags, wrong repository
remote and stale source revision produce explicit errors. Sign-in/entitlement
failure must be corrected outside this noninteractive panel, never by copying
tokens or starting real Fix work as a diagnostic.

Inline-run compatibility checks advertised CLI option names, not exact help
sentences. If a required option is absent, the error lists it. Check
`copilot --no-auto-update --help` for the chosen Windows executable. A working
help command does not establish sign-in or model entitlement.

Each run gets a unique, isolated worktree/branch at the freshly verified PR source
commit, not your current/default branch. Main-checkout files, index and branch
are not switched, reset or stashed. Different PRs can run concurrently from one
source repository; duplicate active runs of the same PR are blocked. A fork whose
source is not the mapped repository is rejected rather than fixed in the wrong
checkout. Fetch/worktree metadata are necessarily shared.

Preparation failures identify the failed stage and exit code, distinguishing
recognized authentication, network, path, conflict, dependency and unsupported
Git/checkout errors. A changed source commit requires a fresh PR refresh, not a
retry against an older commit. No existing worktree, branch or lock is removed to
make setup succeed. A worktree is reported created only after Git creates it.
When the native run directory exists, its `stdout.log`/`stderr.log` hold
private CLI output; paths appear in the run panel. **These files may contain
source, remote URLs or authentication details: review and redact before
sharing.** Raw Git preparation errors do not go into the dashboard or lifecycle
log. Failed prelaunch records are not resumed.

Short Fix output uses only the space it needs; longer output scrolls locally.
Earlier runs retain their status and identity, with output collapsed under
**Show earlier run output** until opened. Selected or paused output remains
open when a new main run appears, and explicit history expansion survives rerenders.
The Fix output panel starts at the latest text and follows new output while you
are at the bottom. Scroll or select text to read earlier output without being
pulled back; reaching the bottom resumes following once any text selection is
cleared. Hiding a selected panel or losing the selected text to truncation does
not resume following. A selection surviving retention at an unchanged,
unclamped bottom still resumes when cleared. Each run keeps its own
reading position across collapse, filtering and ordinary dashboard rerenders.
Background changes to run-shelf cards wait while you interact with their
cancellation controls; live output continues in the existing run panel.
When a selection crosses the log into metadata in that same run card,
background changes that would invalidate it wait. Safe log appends, metadata
outside the selected range and other runs continue updating; queued changes
flush after the selection and other row interaction end. Deferred truncation
is reconciled before selection clearing can resume following; narrowing the
selection into retained log text keeps the selected characters.
If the bounded tail drops the text you were reading, its truncation notice and
remaining beginning are shown instead of silently snapping to the latest text;
the original supervised log remains available.

The inline output is noninteractive, safely rendered and bounded. Each deliberate
Fix PR run uses **`--yolo`**, the documented equivalent of `--allow-all-tools
--allow-all-paths --allow-all-urls`. These permissions apply to that process only;
global Copilot settings are unchanged. Inherited allow-all and assisted-approval
environment choices cannot replace the requested launch behavior. New runs are
launched without a `git push` deny so they can publish to the PR source branch;
the source-branch-only, no-force limit is a prompt instruction, not enforced by
the app. `gh pr merge` and `az repos pr update` command denies remain, as do the
prompt's restrictions on merge, approval, auto-complete and policy bypass. Runs
started by earlier versions keep their original `git push` deny, including when
resumed; they are not resumed or published retrospectively.
The worktree is an isolated starting directory, **not a filesystem sandbox**.
Interactive sign-in is not available in this output panel: authenticate with the chosen Windows CLI
beforehand, or use Copy prompt with your own interactive workflow. Missing
CLI/auth/configuration or denied tools are errors, not clipboard-success
fallbacks. Exit 0 means the CLI exited normally, not that the PR has been verified
fixed.

A run's panel lives in **its own PR's expanded details**. Collapsing the row hides
the panel; reopening shows it again. Lane, search, repository and scope filters
hide the panel together with its row, and never move it to another view. The Fix
icon keeps spinning for that PR's active run, including while its details are
collapsed or another PR is open. If output following disconnects, the app keeps
monitoring the owned task rather than treating the lost output as process exit.
Completion, failure or cancellation clears the indicator only after the actual
task ends. Native runs require their exact owned job and stopped-descendant
receipt; an exited leader alone is not successful completion. Legacy runs also
verify workspace ownership and a free execution lock. Unconfirmed liveness stays
busy with a needs-attention message and exact-run cancellation controls.
Reduced-motion mode keeps the same busy state
and accessible labels without animation. If the PR leaves the active list entirely (completed,
abandoned or no longer returned), its runs appear, collapsed, below the table in
the unfiltered view only. **Cancel run** targets only that app-owned task.
Changing views never cancels a run.

If the dashboard browser is busy, right-click the native tray icon and select
**Stop Copilot run → !number repository**. This bypasses the browser and does
not wait for unrelated startup recovery. Cancellation signals the owned
transport before durable IO; short status/stop/ownership probes have bounded
response limits independent of transport cancellation callbacks. An explicit
Windows Stop targets the exact nonce-named owned job, waits for its descendants
to exit, and retains work/logs. The supervisor assigns the CLI to a kill-on-close
Windows Job before letting it execute, so descendants belong to that run.
No process-name killing is used.

**The following transport-control details apply to WSL runs.**
Their Stop, including one arriving before CLI identity capture, escalates TERM to KILL only for the old
runner's own CLI group, after verifying its captured parent/group/session and
Linux start time; a missing or reused leader is refused. No process-name searches or global WSL
termination are used. Already-running runners retain their original scripts.
If descendants or ownership cannot be proven stopped (including a held
execution lock), the app keeps the reservation and reports uncertainty rather
than claiming success. Worktrees and supervised logs remain available.
During blocked or failed shutdown, exact-run controls stay available until
other service teardown succeeds. A failed exit restores browser output delivery.
Native Stop entries include the full run ID to distinguish retained runs for
the same PR. Unreadable history without a PR identity is not an actionable target.
Legacy launches captured the Linux HOME, XDG config directory and any
`BGTASK_STATE_DIR` override. Launch, status, Stop and log access use that same
registry even if shell configuration changes. Exact-task control and ownership
probes do not re-source environment files for these captured runs, so a blocked
setup cannot redirect or hold their Stop request. Recovery refuses automatic
resume if the captured registry changed; explicit Stop still checks the original
task identity. Older records without registry context retain ownership checks
and report missing/ambiguous tasks as unconfirmed rather than guessing a registry.
Private prompt removal also bypasses shell initialization and has a separate
two-second response limit. If removal fails or times out after a verified Stop,
the task remains truthfully stopped with its work retained and an explicit
private-prompt cleanup warning; cleanup cannot keep Stop waiting for setup.
Ownership/history commands likewise bypass initialization for older records,
using the same environment as their identity-checked status command rather
than sourcing a potentially different registry after Stop.
Stop also interrupts pending recovery for a needs-attention record whose task
is already confirmed stopped. It rechecks owned identity and the free execution
lock without sending another Stop to an exited task, and preserves its real
exit code rather than replacing it with a synthetic cancellation code.
Recovery log replay observes Stop cancellation. Once Stop is verified, replay
has an independent two-second limit; unavailable history reports a warning
without changing verified stopped state or removing retained logs/work.
An interrupted replay retains received output and its offsets instead of
restarting the same log from the beginning. A new dashboard can replay the
retained log again; Stop does not duplicate history in the current run.
Native Stop includes returned cleanup/history diagnostics in its own warning
dialog, even when the dashboard is unavailable. A warning does not undo verified
inactive state or imply that an unconfirmed task stopped.
An already-captured Stop action also interrupts pending terminal history after
the task exits, even if its displayed status has already changed to completed
or failed. Terminal status does not mean background reconciliation has finished.
Completed-run cleanup also observes Stop and dashboard detachment. Interrupted
cleanup retains the verified completed outcome and reports a cleanup warning;
an abandoned late reply cannot mark the worktree removed. Normal cleanup keeps
its existing ownership, publication and execution-lock checks.
Recovery callbacks recheck their individual replay lifetime inside the output
lock. A callback admitted before Stop cannot append afterward; replay closure
also rejects deferred callbacks without resetting output accounting.

Output uses a grow-on-demand tail buffer with the same retained-output limit,
so empty or short saved histories do not each reserve the maximum buffer.
Browser delivery for both backends keeps at most one
unacknowledged browser message plus the latest pending snapshot per run. A busy
browser cannot accumulate an unlimited output/dispatcher queue. Updates
retain the latest terminal/status update while acknowledgements are missing;
pending runs are served fairly even while another run keeps streaming.
Older lifecycle/output replay cannot replace a newer pending or in-flight
snapshot during delivery restoration.
Repeated errors during one unresolved delivery failure are reported once.
A successful resynchronization post resets that suppression, so a later
delivery failure is reported again; abandoned late posts do not reset it.
Dashboard ready/init resynchronizes after navigation or reload. Monotonic
lifecycle revisions reject old same-output status/worktree snapshots. The initial
dashboard response also reads authoritative run states and the latest PR snapshot
after asynchronous lists finish. Whole PR snapshots have a separate publication
revision, so delayed init/refresh messages cannot replace newer displayed or
queued state. This does not change row-order or interaction-pause behavior.
These changes do not cap CPU/RAM or automatically kill tasks; whole-system resource exhaustion
can still affect the app and Windows.


**Open in Azure DevOps** and external links use the same validated HTTPS
launcher. If Windows cannot open its default browser, the action reports an
error instead of closing the dashboard; check Windows' default HTTPS app or
copy the PR URL manually. Native event or dashboard-delivery failures are
recorded as `native-action-failed` diagnostics with safe exception structure,
and report a native error when the dashboard cannot display one.

## Restart recovery and worktree cleanup

Tracked launches are recorded atomically under
`%LOCALAPPDATA%\AdoPrView\CopilotRuns`, separately from settings and credentials.
Records contain captured PR/workspace/task/session identity, task-registry paths, status and log
pointers, not the prompt, output body or credentials. WSL ownership receipts and
supervised logs remain in their existing run/task locations. Cross-instance
reservations and run leases prevent duplicate launches, resumes and cleanup.

### New Windows runs

Each new Windows run records `backend: windows-native`; older records without that
field remain `legacy-wsl`. An out-of-process Windows supervisor owns the CLI
and its descendants. Closing/exiting the dashboard detaches its follower, not
the supervisor; reopening verifies the exact run/nonce/session receipt and
replays its native log. Stop does not require today's CLI installation,
Git remote or authentication to be the same: it controls the recorded job.

New native runs use one on-demand **per-user Task Scheduler task** named
`AdoPrView-Fix-<run-id>-<ownership-token>` to launch the pinned immutable
supervisor. This avoids `CreateProcess` error 5 when the dashboard's host
uses a kill-on-close job without breakaway permission. It does not weaken
survival by inheriting the app's lifetime job or switch to WSL.

Preparation captures only the native environment allowlist, including the
dashboard's PATH, in the owned specification. Scheduled Copilot runs therefore
keep dashboard-local Git/build tool paths without forwarding credential or
arbitrary environment overrides. Older specifications retain their original
environment behavior.

The task uses the current user's interactive Windows token at least privilege:
no stored password, administrator elevation or service installation. It has no
triggers, no restart rule and no runtime/battery time limit. Its only action is
the captured supervisor executable and exact ownership file. Each task is
created once, never updated/reused, and dispatch is attempted once. An uncertain
Scheduler result preserves the run reservation and work; it is never retried.
The supervisor removes its own verified task registration on exit, including
when the dashboard is closed. Cleanup failures are reported in the receipt/log;
the dashboard waits for supervisor exit and rereads both before finalizing.
Removing a registration is not a substitute for Stop of the owned process job.
Logging out ends the interactive-user environment; survival across logout or
machine shutdown is not promised and never causes a crash replay.

Task Scheduler must be available and current-user task registration must be
allowed by Windows policy. A policy/registration failure is explicit and
preserves prepared work. Older native records retain their original direct
launch identity; recovery never migrates or relaunches them through the broker.
Direct-launch diagnostics distinguish output-file failures from supervisor
`CreateProcess` failures and include queried innermost host-job limits.

If supervisor deployment fails before worktree creation, the failed run's
**Error** includes the deployment operation (for example `read-runtime-config`,
`read-dependency-manifest`, `create-supervisors-directory` or `copy-payload`),
exception type and hexadecimal HRESULT. Known Windows codes also include
guidance: access denied (`0x80070005`), a locked file (`0x80070020`/`0x80070021`),
an existing file/directory collision (`0x800700B7`) or a full disk (`0x80070070`).
These failures create neither a worktree nor a Scheduler task. The error survives
reopening the dashboard; unexpected native failures also identify their broad
phase and safe type/code. Existing actionable prerequisite messages remain.
The generated diagnostic text excludes raw exception messages, private paths,
PR details, prompts and credentials. Share the error text, not the complete
saved run, ownership files or CLI logs, which can contain private information.
An error code describes the observed failure, not proof of its underlying cause;
do not delete active supervisor versions or retained work to retry.

Native worktrees are **always retained**, including successful or cancelled
runs. There is no automatic clean-worktree removal or crash replay on this
backend. A lost supervisor's stopped job does not imply successful completion;
history becomes needs-attention and keeps its saved session/work. A deliberate
new Fix run is a new captured source/worktree, not a silent resume or replacement
of old edits. Inspect retained work before choosing how to continue it.

### Opted-in WSL runs and legacy WSL recovery

For new WSL runs, select an installed distro using **Refresh distros** and enter
an existing absolute Linux Git checkout root for each Fix repository, for example
`/home/user/repos/repository`. A distro/path is mandatory: neither the Windows
mapping nor the default distro nor `~/clones` is inferred. The selected distro
must already have Git, the full authenticated Copilot CLI, bgtask and the
supervision/ownership prerequisites checked by preflight. An unavailable distro
or missing tools fails explicitly; it never launches Windows instead.

New opted-in runs record `backend: wsl`. They reconnect to a surviving exact
owned task, but never automatically resume an interrupted task or replay its
prompt. Interrupted work/session state is retained with needs-attention.
The automatic continuation rule below is retained only for legacy records.

Legacy records retain their original transport, environment, authority and
cleanup/resume rules. Do not start a stopped distro merely to test recovery.
Missing WSL/tools leave explicit needs-attention history, never a native restart.

Closing the dashboard detaches its output follower instead of cancelling
the supervised WSL job. Startup checks live bgtask identity/status and reattaches
surviving output. A definitely interrupted job can resume **once**, in its same
verified worktree, using the installed CLI's documented `--resume <exact UUID>`.
New launches preassign that UUID with `--session-id`. Resume sends only a short
continuation preserving the saved task's original instructions; it does not
replay the original prompt or inject a newly generated prompt. Ordinary failures,
successful completions and explicit cancellations are **never auto-resumed**.
Missing exact session state, unavailable WSL/tools or ambiguous ownership/liveness
leave visible needs-attention history and preserved work instead of a fresh run.
The CLI must already be authenticated; this panel cannot perform sign-in.
Any failed continuation (including missing authentication) stays needs-attention
with its output/worktree and cannot trigger another automatic attempt.

Success is persisted before cleanup. Immediately after success, and again on
startup if needed, cleanup rechecks the exact nonce-linked receipt, Git namespace,
inactive owned task and execution lock under a repository metadata lock. Only a
clean worktree with no tracked/untracked/ignored changes is removable. If HEAD
moved, it must be reachable in a fresh fetch of the intended PR source branch;
unpublished or unverifiable commits are retained. Cleanup removes only our exact
worktree, disposable branch and run refs, never the source/main branch, unrelated
worktrees or broad Git metadata. There is no force removal or broad prune.
Dirty/unpublished/uncertain and failed/cancelled work remains with its path/reason.
A successful run whose cleanup fails stays **completed**, not resumable; its
history and supervised log references survive worktree removal.

Launches made by builds without the durable session/nonce registry are not
guessed, auto-resumed or cleaned. Such older builds keep in-memory history and
cancel their owned jobs on real Exit.
