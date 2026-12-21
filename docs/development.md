# Development

## Build

```powershell
cd src\AdoPrView
dotnet build                     # dev
dotnet publish -c Release -r win-x64 --self-contained false -o <publish-folder>
```

`.github/scripts/New-ReleasePackage.ps1` builds the self-contained release ZIP,
installer (needs Inno Setup 6) and checksums. CI runs the native, frontend and
install-guide tests on every push and pull request; pushing a `v<version>` tag
that matches the project version and is on `main` publishes a release.

Before tagging, update the project version and add `docs/releases/v<version>.md`
with plain-language highlights and relevant privacy/validation caveats. Merge
the preparation and any required review corrections through PRs first. Pin the
intended `main` commit, then push its matching new tag; never reuse a published
tag. The Release workflow reads curated notes from that tag, adds installation
guidance and GitHub-generated merged-PR notes with a full compare link starting
at the latest published release. It publishes only after package/smoke checks
and uploaded-asset checksum/digest readback succeed. Existing releases (including
drafts) are rejected, not overwritten. An existing unreleased tag can be retried
using the Release workflow's `tag` dispatch input after inspecting live state.

Dev flags: `--mock` (fixture data), `--screenshot out.png [--size WxH] [--eval js] [--eval-wait ms]`.

The pinned `GitHub.Copilot.SDK` package downloads and verifies its matching
Windows Copilot runtime at build time. Explain uses this native runtime.
Explain explicitly selects the bundled `runtimes\win-<process architecture>\native`
stdio wrapper, not the OS architecture: the x64 release also runs under Windows
ARM64 emulation. SDK 1.0.29's default resolver uses the OS architecture instead.
Missing or empty runtime files fail explicitly; there is no global CLI fallback.
Release packaging includes the runtime's redistribution license and the SDK,
DiffPlex and Microsoft.Extensions license texts under `licenses`.
The retained upstream texts come from [DiffPlex 1.9.0](https://github.com/mmanela/diffplex/blob/3cb6415c331a0af2f2686154cb77169ef29b63ce/License.txt),
[Copilot SDK 1.0.29](https://github.com/github/copilot-sdk/blob/v1.0.29/LICENSE),
[Copilot CLI 1.0.107](https://github.com/github/copilot-cli/blob/v1.0.107/LICENSE.md)
and [.NET Extensions](https://github.com/dotnet/extensions/blob/main/LICENSE).
The Windows SDK .NET projection's Microsoft license and C#/WinRT MIT notice are
retained under `licenses\Microsoft.Windows.SDK.NET.Ref`. The official
[Windows SDK redist list](https://learn.microsoft.com/en-us/legal/windows-sdk/redist#microsoftwindowssdknetref)
explicitly permits its unmodified projection/runtime files for WinRT API calls;
they are not relicensed under this application's MIT license.
Review these texts when updating the dependencies or their bundled runtime.

Explain's native fake-HTTP/fake-model checks and frontend checks run in the
ordinary offline suites. The browser mock simulates Explain interactions;
it does not contact a model or establish live ADO endpoint compatibility.
The native suite also checks the actual runtime binaries' PE architecture without
starting Copilot or authenticating. To check a published folder, set
`ADOPRVIEW_TEST_PUBLISH_DIRECTORY` to its absolute path and run the native suite
with `ADOPRVIEW_TEST_FILTER` set to `Explain runtime`.

For retained Explain activity, set `ROW_TEST_FILTER=Explain retained activity|Explain preserves row targets`
and run `node --test --test-name-pattern='real row hit testing' tests\row-actions.browser.test.cjs`.
The focused scenarios use a fail-closed, single-slot fake Explain host for missing,
filtered, hidden, cancelled, replaced and returning PRs. No model or ADO calls
are made. `node --test --test-name-pattern=Explain tests\approval-ui.test.cjs`
also checks exact-request cancellation without current PR membership.

PR investigation tests use fake models and synthetic ADO responses, including
follow-up identity, cancellation, stale revisions, lens preview validation,
explicit selection/confirmation, idempotency and partial/uncertain posting.
The production default is `AdoInvestigationSource`: full pinned Azure DevOps
source reads through `ExplainContext`, no WSL process, local checkout or Git
configuration. Native tests deliberately supply unusable legacy WSL settings,
then exercise the production capture path, all three revision sides, broader
files/directories, exact finding windows, read bounds and denied/wrong-scope
responses. No real authentication, model or ADO write is invoked.
Run `dotnet run --project tests\AdoPrView.Tests` with
`ADOPRVIEW_TEST_FILTER=Investigation|Explain` for these targeted checks.
Set `ADOPRVIEW_TEST_WSL_INVESTIGATION=1` to also exercise the production worktree
scripts retained for legacy parity against a disposable local Git upstream in WSL; it does not authenticate
or contact ADO/Copilot. The fixture checks pinned before/after reads, symlink/LFS/
size omissions, no executed checkout filters and an unchanged primary checkout.
`node --test tests\investigation.browser.test.cjs` exercises the real popup in a
temporary headless Edge profile with synthetic host replies, never live comments.

New Windows Fix coverage lives in `NativeFixTests.cs` and `NativeFixStartTests.cs`. Its bounded synthetic
fixtures exercise native executable discovery, captured Git preparation,
supervisor/job ownership, log recovery and exact stopping without a real model,
private checkout, WSL launch or ADO write:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'Native Fix|Copilot'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER
```

`CopilotSourceTests.cs` also replaces the published dashboard snapshot during a
failed-build log read. Fix rejects completed, inactive, ignored-draft or
identity-mismatched replacements; an equivalent active row keeps the original
captured PR, source ref/commit, prompt and settings.

The separate supervisor runs from an immutable versioned deployment outside the
installer's app directory: `CopilotRuns\supervisors\<content-hash>`.
`AdoPrView.FixSupervisor` is a separate self-contained host; release packaging
ships its bundle, and new runs deploy the verified version into private state.
Upgrade fixtures replace the disposable app
files while the old supervisor keeps its job alive, then reconnect and stop it
from a new dashboard instance. Preserve active deployment versions and recorded
ownership; replacing only the process name is not upgrade isolation.
Restricted automation hosts may reject detached Windows Job breakaway. Nested
fixtures can verify job assignment, recovery and exact descendant cancellation,
but do not by themselves prove independence from that enclosing host's exit.
Never silently use inherited-lifetime execution as production fallback.

Late-Stop regressions use synthetic owned native exit receipts to verify that
finished outcomes, diagnostics and retained work survive repeated Stop requests
and reopening without new cancellation markers. The cancellation checks also
cover active native jobs and WSL runs with pending history or cleanup.

## Offline checks

The serialized dashboard poll loop waits for targeted PR actions to release the
refresh gate, so Refresh now and settings wakes are not deferred until the next
poll interval. Other refresh callers still skip a busy gate by default.
`ADOPRVIEW_TEST_FILTER=Queued refresh|Auto-complete` exercises this behavior with
a held synthetic PATCH, including sticky reorder requests and settings reload.

PR video uses Windows media APIs through the Windows SDK target framework,
not bundled FFmpeg or downloaded voice models. Azure Speech uses bounded REST
requests authenticated by the user's Windows Azure CLI, independently of
Copilot authentication. The model never receives Azure credentials or a shell.
Cat provenance/license notices and verified thumbnail hashes ship with the app.
The precurated `VideoAssets\cats.json` contains each photo's selection ID,
visual description/storytelling hints, author, source, approved license and
SHA-256. Opus receives only ID, description and framing hints; generation has
no photo-search/download tool. The catalog is bounded to 2-8 assets. To replace
or extend it within that bound, verify the original license, add the JPEG and
manifest/notice entry, and set its full-photo and face crops in
`VideoRenderer.Looks`. Update the release package's required-asset checks.
Do not treat Google Images or a stock search's "free" label as reuse permission.
The current set uses five CC0 photographs and three free Unsplash photographs,
not Unsplash+ or Pixabay assets; their own licenses, not MIT, cover the photos.
Opus directs a bounded animated storyboard rather than generated renderer code:
6-10 scenes, 120-210 spoken words and 30-150 seconds of measured narration.
The host draws at 15 fps (at most 2,250 frames), encodes H.264/AAC at 30 fps,
and removes intermediate frame JPEGs afterward. Motion-heavy videos can be
substantially larger than static slides; the observed 69-second pilot was 53 MB.
Only narration, scene keyframes, storyboard/evidence and the completed MP4 are
retained normally; cleanup failures are surfaced rather than silently ignored.

No live approval, PR or auth requests are made:

Update-check fixtures hold synthetic HTTP responses to verify that overlapping
automatic/manual checks share a request, cancellation reaches both callers, and
a late response from a replaced app lifetime cannot overwrite the current release
or its installer. A replacement lifetime waits for the active check before making
its own fresh request. Select them with `ADOPRVIEW_TEST_FILTER=update check`.

```powershell
dotnet build tests\AdoPrView.Tests -c Release -warnaserror
dotnet run --project tests\AdoPrView.Tests -c Release --no-build
node --test tests\approval-ui.test.cjs
node --test tests\row-actions.browser.test.cjs
powershell -NoProfile -ExecutionPolicy Bypass -File tests\install-guide.tests.ps1
```

The frontend suite covers the sticky update banner with synthetic host replies:
declining Upgrade, clicking while busy, or a rejected download keeps the banner
available for retry. Explicit Dismiss, View release and other toast actions still
dismiss their notifications. No installer is launched by these checks.

`ADOPRVIEW_TEST_FILTER=Video|Explain` selects source/video/native offline
regressions, including fake Azure CLI/HTTP resource discovery, denied synthesis,
SSML escaping, media validation failure, cancellation and range requests.
The browser suite includes first-use setup and responsive video controls.
The browser mock never invokes Azure, Copilot or a renderer and never pretends
its synthetic generation produced a real MP4.

Explicit integration harnesses are separate from offline suites:

```powershell
dotnet run --project tests\AdoPrView.Tests -c Release -- --video-discovery-test <account-resource-id> <evidence-directory> <voice-name>
dotnet run --project tests\AdoPrView.Tests -c Release -- --video-speech-test <account-resource-id> <output-directory> <voice-name>
dotnet run --project tests\AdoPrView.Tests -c Release -- --video-pilot <this-public-repo-checkout> <artifact-directory> <account-resource-id> <voice-name>
dotnet run --project tests\AdoPrView.Tests -c Release -- --video-playback <actual-mp4-path> <evidence-directory>
```

Speech tests incur Azure usage for a generic sample sentence. The pilot also
uses real Copilot Opus 5.5 and Speech calls; its ADO GET transport is synthetic
around authentic pinned public PR #19 Git objects, not a production private PR.
No ADO writes are permitted. It records actual-vs-synthetic boundaries, timing,
source evidence, storyboard and media artifacts outside Git. Playback uses a
disposable native WebView2 profile and verifies decoded audio/video, seek,
HTTP ranges, unregistered-URL rejection and player preservation. It does not
establish a human listening judgment; audition the actual generated WAV/MP4.

CI and the release package treat compiler warnings as errors (`-warnaserror`
on the build and `dotnet publish`), so keep both projects warning-clean.

The browser regression uses Node 22+ and the installed Microsoft Edge (or set
`ROW_TEST_BROWSER` to another Chromium executable). Real mouse/keyboard input
is used, with all URL launches and PR actions intercepted; no live PR is changed.
It also renders hostile synthetic PR description/comment markdown through the
vendored marked and DOMPurify and checks no script runs or native-bridge call is made.
Native fake-HTTP/fake-clock checks cover periodic/forced restarts, target-change
sweeps, retries, in-flight deduplication and fresh result handling. Failed manual
preflight reads retain any later retry deadline while an accepted request awaits
evaluation evidence, and expose the error until a subsequent request succeeds.
Failures after completed evaluations still use the ordinary short backoff.
Manual build observations are applied before selecting failure backoff even if
the subsequent preflight read fails.
The install guide check parses every PowerShell block in INSTALL.md and runs its settings
merge against a disposable folder.

The native and Edge merge-order tests share `tests\AdoPrView.Tests\Fixtures\merge-order-snapshot.json`.
For an intentional wire change, review the actual `Bridge.PushSnapshotAsync` envelope
printed by the failing native test before replacing the fixture. Keep it synthetic;
Edge reads it directly without building .NET.
Stacked-source browser regressions also refresh a non-default-target PR to observe
a ranked PR's source branch. They cover completed and in-flight analysis, cached
and older reads, matching heads, unrelated identities, and fork-name collisions.
Lane-switch tests hold synthetic replies through navigation and cancellation.
At launch the dashboard takes the first `mergeOrderRunSize` eligible rows
(default 12) in displayed order, before clearing prior ranks. Native code
checks the full group for a single repository and default target, and requires
distinct eligible keys numbering exactly the smaller of the configured size
and eligible count. Native snapshot order can differ from the stable table.
Final checks only consider original members, and the browser filters those results again on
each snapshot. A missing PR from a failed or capped active list is not a
confirmed removal. Dropping a ranked step makes the rest suggestions, not
a verified shorter sequence. The cumulative trial budget is twice the candidate
count, with a minimum of 24. Planning time scales with pairwise work. Above
512 pairs the planner skips the model proposal, not the local checks.
The cumulative Git test substitutes a local fixture for HTTPS and checks that
Git advertises the pinned target on the next fetch. Analysis retains these
refs only in its disposable repository, separate from dashboard merge checks.

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'merge order'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER
node --test --test-name-pattern='merge order' tests\approval-ui.test.cjs
$env:ROW_TEST_FILTER = 'Needs Human merge order'
node --test --test-name-pattern='real row hit testing' tests\row-actions.browser.test.cjs
Remove-Item Env:\ROW_TEST_FILTER
```

Draft-monitoring regressions use fake HTTP responses to cover opt-in persistence,
skipped detail reads and writes, publication/back-to-draft transitions, and stale
notification delivery. Frontend checks cover the Ignored drafts filter, deferred
snapshots and retained Fix controls without starting a live Fix.

Additional Fix guidance has focused offline settings, copied/captured prompt,
complete staged-input boundary and durable-history regressions:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'additional instructions|settings additional Fix'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER
node --test --test-name-pattern='Fix drawer' tests\approval-ui.test.cjs
node --test --test-name-pattern='Additional Fix fields' tests\row-actions.browser.test.cjs
```

The last check edits the actual current-source settings drawer in a disposable
headless Edge profile using mouse/keyboard input. Its settings host is synthetic;
native tests separately verify disk persistence, launch staging and recovery.
It does not launch Copilot, contact ADO or modify the installed app.

The opt-in WSL preflight regression uses a disposable `/tmp` checkout and fake
CLI executables. It checks non-login discovery, quoted paths, inherited child
PATH and dependency diagnostics without starting a Fix or contacting ADO:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'WSL preflight'
$env:ADOPRVIEW_TEST_WSL_PREFLIGHT = '1'
dotnet run --project tests\AdoPrView.Tests
Remove-Item Env:\ADOPRVIEW_TEST_FILTER, Env:\ADOPRVIEW_TEST_WSL_PREFLIGHT
```

Worktree preparation and native browser failure checks have separate opt-ins:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'Copilot preparation|Native action'
$env:ADOPRVIEW_TEST_WSL_PREPARE = '1'
$env:ADOPRVIEW_TEST_NATIVE_ACTION = '1'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER, Env:\ADOPRVIEW_TEST_WSL_PREPARE, Env:\ADOPRVIEW_TEST_NATIVE_ACTION
```

Preparation uses only disposable `/tmp` Git repositories, a synthetic Git
failure shim and the production setup script: no live remote, model, supervisor
job or installed app state. It covers quoted/linked checkouts, preserved dirty
source files, exact commits and safe stage/reason/exit errors. The native action
probe uses a disposable WPF WebView2 profile, intercepts popup launch with a
synthetic Windows failure and verifies the dashboard stays visible/responding.
Browser row checks cover lost/uncertain process activity and failed action
feedback with both normal and reduced motion.

Focused Fix output/control checks use only fake transports, small synthetic
output and disposable settings/history, without a model or live ADO requests:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'Copilot'
dotnet run --project tests\AdoPrView.Tests -c Release
node --test --test-name-pattern='native Fix delivery|pre-navigation Fix|Copilot' tests\approval-ui.test.cjs
Remove-Item Env:\ADOPRVIEW_TEST_FILTER
```

They cover bounded per-chunk allocations, a follower that ignores
cancellation, stop/detach with retained output, uncertain owned liveness and
browser acknowledgement/coalescing/disposal, fair delivery between runs,
independent response deadlines with blocking/throwing cancellation callbacks,
and intentional recovered-history replay after cancellation, including a
potentially live needs-attention run blocked in preflight. They also cover
startup/shutdown reservation races, controls surviving failed teardown,
synchronous posting hangs and same-output lifecycle revisions, including the
serialized native init/action/delivery projection. The existing
`ADOPRVIEW_TEST_NATIVE_ACTION=1` opt-in also enables `Native Copilot`: a real
disposable WPF/WebView2 window with withheld output acknowledgements, a fake
hung follower, an actual unrelated recovery blocked at its fake preflight, and
the production shutdown sequence held before final control disposal.
The native button stops the selected run while those sentinels remain blocked,
asserts a three-second control deadline and prints the measured milliseconds.
It also verifies retained output/work, durable exact-task stop proof, and that
the actual WebView message carries the projected lifecycle revision.
This bounded synthetic check is
not an installed-app or live WSL/model end-to-end test. Do not run browser or WSL
opt-ins during unresolved shared-machine overload.
`Copilot short saved output` measures an eight-tail empty/short-history fixture
against a 64 KiB allocation limit, then checks growth, wrap and unchanged
maximum retention. This is a small deterministic allocation regression, not a
system stress test or a quota on task memory.

`Copilot native menu` uses actual generated menu items and click callbacks to
check full run identity, duplicate PR labels and unreadable-history eligibility.
`Native init reads` holds a synthetic asynchronous run list while the real
publisher advances the whole snapshot, then checks the serialized init response.
The frontend whole-init regression exercises the real boot/RPC/event path with
unrelated DOM wiring stubbed, including queued row updates and late run state.
Publication revision is separate from `OrderRevision`; row ordering is unchanged.
`Copilot restored replay` verifies pending and in-flight snapshots retain newer
lifecycle/worktree state or same-revision output when restoration offers old data.
`Copilot restored delivery reports` uses the production delivery factory to
check failure/repeated-failure/success/later-failure notification recovery and
prove an abandoned late success or failure cannot clear the current marker
or report after completed disposal. The actual
WPF control fixture uses that same factory.
`Copilot task registry context` verifies durable registry capture and exact
cancellation while recovery preflight is blocked or its registry changed.
The `WSL captured task registry` case uses the actual production WSL transport,
preflight/parser, launch request, status, Stop and log scripts with a fake
file-backed supervisor. It covers default HOME, quoted XDG paths and a relative
`BGTASK_STATE_DIR` override, then replaces the environment file with a failing
sentinel and checks that control bypasses it, retaining synthetic work/logs.
Enable only in an already-running Ubuntu distribution:

```powershell
$env:ADOPRVIEW_TEST_WSL_PREFLIGHT = '1'
$env:ADOPRVIEW_TEST_FILTER = 'WSL captured task registry|Copilot task registry context'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_WSL_PREFLIGHT, Env:\ADOPRVIEW_TEST_FILTER
```

The fixture has a 25-second host deadline and removes its exact temporary
directory. Its fake supervisor never launches the runner or kills a process;
this is production-transport registry proof, not live bgtask/model integration,
kernel escalation or an installed/native UI rerun.
It also checks private prompt deletion after replacing the environment file,
without sourcing that file or deleting synthetic work. `Copilot private prompt
cleanup` holds a fake discard transport past its two-second response limit and
separately returns a failed discard: both preserve verified stopped state,
work/output and an explicit cleanup warning within three seconds. The hanging
fake is deliberately released in `finally`; no live process is involved.
The existing pre-follow cancellation case also asserts that legacy records'
ownership/history commands do not re-source environment files. Actual transport
proof checks default-registry legacy log access with the same failing sentinel.
`Copilot confirmed-stopped` holds recovery preflight for an already-exited
needs-attention record. Exact-run cancellation must complete within three
seconds, retain work/output and the real exit code, persist stop proof and send
no redundant task Stop or resume. The fake preflight is released in `finally`.
`Copilot recovery history cannot` holds a fake log reader that ignores
cancellation, both before and during Stop finalization, plus a returned-error
case. Stop and disposal remain bounded, partial output/real exit/logs/work and
durable stop proof survive, and abandoned callbacks cannot append late output.
Both fake history and preflight sentinels are released in `finally`.
The same `historyFirst` case asserts one reader, one occurrence of each received
segment and the exact saved offset plus received-character count. Replay
progress is entry-local, not a persisted schema change or output reset.
The clamped countervariant publishes a bounded synthetic tail before Stop;
incomplete replay still warns when truncation has removed the recovery header.
Completed replay remains single-pass without a false unavailable-history warning.
`Copilot native Stop notice` exercises the production message/icon formatter
used by the native dialog: returned cleanup/history diagnostics remain visible,
clean stopped results stay informational, and uncertain/missing results never
claim inactive proof. This is offline notice composition, not a displayed
WPF dialog or installed-app E2E.
`Copilot terminal history` publishes failed/completed/cancelled state while a
fake reader ignores cancellation, then clicks the captured actual native menu
target. Stop and disposal must remain bounded, preserve real exit codes and
partial logs/work/stop proof, and send no redundant task Stop or cleanup.
The fake reader is released and menu items disposed in `finally`.
`Copilot completed cleanup` covers normal and recovered completed runs with a
held fake cleanup transport ignoring cancellation. Captured native Stop and
disposal must finish within three seconds without changing exit/output/offset,
relaunching, stopping an exited task or accepting a late `REMOVED` reply.
The cleanup transport is always released; no real worktree removal is attempted.
`Copilot admitted recovery callback` captures the actual inner production stdout
delegate to model admission before the outer Invoke fence closes, then invokes
it after Stop. Output/offset/exit/proof must remain unchanged. This is a
deterministic admitted-callback logic fixture, not an actual scheduler race or
displayed browser proof.

The smaller kernel-control opt-in executes the exact production runner in an
explicitly selected, already-responsive WSL distribution:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'Copilot kernel'
$env:ADOPRVIEW_TEST_WSL_CONTROL = '1'
$env:ADOPRVIEW_TEST_WSL_DISTRO = 'Ubuntu'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER, Env:\ADOPRVIEW_TEST_WSL_CONTROL, Env:\ADOPRVIEW_TEST_WSL_DISTRO
```

It requires Bash, Python 3 with Linux pidfd support, `flock`, `setsid` and
`timeout`, plus permission to become a child subreaper. Before creating any
fixture directory or helper, it opens a pidfd for itself and sends signal zero
to check actual syscall availability and permission. Unavailable-open and
denied-signal regressions prohibit directory/process creation and assert this
preflight fails explicitly. A disposable sleeping
CLI and its descendant ignore TERM so the runner must escalate only its owned
group to KILL. The fixture checks the real exit receipt, free execution lock,
preserved synthetic work/logs, a held orphan-descendant lock and refusal of a
foreign ownership receipt. It additionally exercises the verbatim production
signal guards with stale-start/absent captured identities and a real disposable
leader; it does not force genuine host PID reuse. A fixture-only `BASH_ENV`
DEBUG hook schedules TERM immediately before the production identity-capture
assignment, proving pending Stop is replayed. A deliberately missing readiness
file verifies cleanup of unregistered descendants. The report includes measured
TERM-to-KILL time. It has a 20-second Linux deadline, a 25-second host
cancellation deadline and identity-checked, pidfd-backed cleanup of only its
own descendant tree, independent of successful readiness. Cleanup has a
two-second deadline; unconfirmed cleanup preserves the fixture directory and
fails rather than claiming success.
It never invokes Copilot, bgtask, ADO, installed app state or existing user jobs;
it does not establish live supervisor integration or installed-app E2E.

Focused browser checks can set `ROW_TEST_FILTER` to a `|`-separated list of
subtest-name substrings, for example `Fix output` or `GUI `. Then run
`node --test tests\row-actions.browser.test.cjs` and clear the variable.
The harness uses disposable Edge profiles and intercepted service calls.
Use `ROW_TEST_FILTER='Auto effects|Auto turns grey'` with
`node --test --test-name-pattern='real row hit testing' tests\row-actions.browser.test.cjs`
for saved Auto effects across all cleanup flags and merge strategies, both views,
settings saves, keyboard set/cancel and pending/confirmed labels. The lightweight
counterpart is `node --test --test-name-pattern='Auto' tests\approval-ui.test.cjs`.
Use `GUI settings drawer|ordinary Approve preserves` for Settings focus,
provider coexistence, dismissal, rerender/theme focus and approval busy checks.

Direct reviewer approval has a focused offline native suite:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'Reviewer vote'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER
```

Its fake HTTP transport checks the authenticated reviewer-only payload, captured
source/target revisions, latest iteration, monitoring eligibility, duplicate
requests, nonretrying writes and explicit ambiguity on post-write races or
read-back failure. The frontend and browser suites exercise one-click row and
expanded actions, busy/error/confirmed states, provider coexistence and stable
neighboring action targets. All approval writes in these checks are intercepted.

`src\AdoPrView\wwwroot\index.html?mock=1` runs the UI in a browser against
synthetic fixtures. The screenshots in [images](images) were captured from that
mock UI with synthetic data.

## Repository usability skill

This repository includes the
[`usability-walkthrough` Copilot skill](../.github/skills/usability-walkthrough/SKILL.md).
Use exactly one explicit mode:

- `/usability-walkthrough main` reviews a pinned clean default-main snapshot in
  a separate checkout, generates an offline HTML report, and creates one issue
  and isolated main-based PR per accepted necessary functional/layout finding.
- `/usability-walkthrough current-branch` reviews the current worktree,
  including meaningful local changes and PR commits, generates the same report,
  and adds only its own fix commits and evidence to the existing open PR.
  It creates no new issues or PRs and preserves unrelated changes and staging.

No argument asks for the mode without executing; invalid or extra arguments
show the two allowed commands and stop. Main mode still requires an explicit
decision before excluding active branch/PR work. Current-branch mode blocks
publication on a missing, ambiguous, mismatched or closed PR or default branch.
Generated-looking files alone do not establish whether a worktree is active.

The skill uses synthetic safe fixtures, inventories source-only or blocked
flows honestly, and requires layout/density, button hierarchy and
progressive-disclosure assessment with KEEP / necessary CHANGE / DEFER advice.
Grounded layout improvements need no crash reproducer, but implementation still
requires necessary narrow scope, concrete user cost, source/render evidence and
observable criteria. It distinguishes functional bugs, observed layout issues,
expert judgement and untested hypotheses; no broad restyling, invented measured
benefits or target finding count. It does not authorize real
model/Speech/approval/PoP/ADO test writes, merging, installing or releasing.
Reports and screenshots stay outside Git.
Its [decision cases](../.github/skills/usability-walkthrough/decision-cases.md)
and [evidence checklist](../.github/skills/usability-walkthrough/evidence.md)
describe preservation, publication and observable closure requirements.

The skill is repository-local Markdown instructions, not an enforced CLI
argument parser. `copilot skill list --json` can verify its name, description,
project source, path and enabled status without invoking a model. This is
metadata discovery, not proof that a running session can load the skill.
In Copilot CLI, start a new session or use `/skills reload`,
then `/skills info usability-walkthrough` to check discovery. Other Copilot
surfaces use their own skill discovery; do not assume an already-running app
session or general chat refreshes its skill list automatically. No
personal/global installation or app configuration is required. See GitHub's
[agent skills documentation](https://docs.github.com/en/copilot/concepts/customizations/agent-skills)
and [CLI authoring guide](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-skills).

## Theme design and checks

`wwwroot/themes.css` defines semantic canvas, surface, foreground, border,
control, focus, status and output roles for `light` and `dark`.
Components in `app.css` consume these roles rather than fixed colors.
`AppTheme.cs` mirrors only the small native chrome subset; a native test checks
it against the CSS. Set `color-scheme` per palette for native browser controls.

Light Mode is a Primer-inspired theme, not a clone of github.com's navigation
or a statement about its current default theme. The sources are official
[Primer color primitives](https://primer.style/product/primitives/color/),
[color usage](https://primer.style/product/getting-started/foundations/color-usage/),
[typography](https://primer.style/product/getting-started/foundations/typography/)
and [buttons](https://primer.style/product/components/button/). The bundled subset
adapts [Primer primitives 11.10.0 light tokens](https://cdn.jsdelivr.net/npm/@primer/primitives@11.10.0/dist/css/functional/themes/light.css):
white/subtle gray canvases, cool gray borders, blue links/focus, green primary
actions, 6px radii, 1px borders and system fonts. The upstream MIT notice is
retained at `licenses/Primer/LICENSE.txt` and included in build/publish output.
No Primer runtime package, CDN request, remote font, GitHub logo or endorsement
is involved.

Native `settings.json` is the only preference authority. `setTheme` validates
and atomically saves only that field, rolling it back on failure, then updates
native chrome. General settings saves deliberately cannot reset a separately
saved theme. `AppTheme.DashboardUri` supplies a derived `?theme=` first-paint
hint; the synchronous `theme.js` applies it before the stylesheet and updates
the current URL after confirmed saves so reloads also start with the right
palette. There is no localStorage preference. Missing keys default to Light Mode.
The former `github` value normalizes to `light` in memory and on subsequent saves,
without rewriting the file at load. Unknown future values render the effective
default with a notice without being silently rewritten.

Busy/refresh indicators preserve their state and accessible labels when
`prefers-reduced-motion` disables animation. Browser checks explicitly emulate
both `no-preference` and `reduce`, independent of the test host's OS preference.

The regular frontend/browser checks cover live switching, failure rollback,
reload, first-paint defaults, representative computed colors/contrast and
hover/focus/disabled states. To save synthetic screenshots, set
`ADOPRVIEW_THEME_SCREENSHOTS` to an output directory before running the browser
suite. The optional native check uses a disposable settings file and WebView2
profile, the real bridge and selector, and no ADO requests or installed app data:

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'theme'
$env:ADOPRVIEW_TEST_NATIVE_THEME = '1'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER, Env:\ADOPRVIEW_TEST_NATIVE_THEME
```

## Native PoP checks

CI and release checks enable the native PoP regression with the installed
WebView2 Evergreen Runtime; the WebView2 SDK is not downgraded.
The same check can be enabled locally. It intercepts all website requests with synthetic pages
and uses a disposable browser profile. It exercises sign-in popup/page
`window.close()` in normal and maximized windows, captured-policy rechecks,
stale-close selection isolation, host disposal and ordinary deliberate window close,
without real sign-in or PR writes. The fixture emulates close-to-tray so an
unexpected host close cannot pass merely because the process remains alive.
These synthetic checks do not establish that the full tenant sign-in flow in
[#15](https://github.com/alanmeadows/adoprview/issues/15) is resolved; human validation remains outstanding.
The popup also follows an intercepted HTTP redirect to a synthetic callback,
returns its opener to a synthetic PR page, and closes. The dashboard must stay
visible; this return must not infer a satisfied PoP policy. Trace assertions
require successful HTTP 200 navigation to the exact synthetic callback and
opener return pages, not just a navigation-completed event. Popup readiness is
owned by that popup and correlates the exact initial synthetic page's
`NavigationStarting` and `NavigationCompleted` IDs, requiring HTTP 200 success;
initialization or late events from an earlier popup cannot release the next
iteration. Matching failures report only navigation ID, success, HTTP status and
WebView error status, not URLs. The fixture checks the current popup identity and live opener before
and after the redirect, and logs the Evergreen runtime version for CI diagnosis.
They also
check deferred close/disposal ordering, stale-selection decisions, safe handled
exception structure and omission of synthetic auth-query/fragment canaries.
It also forces a diagnostic rotation write failure inside a real WebView
website-close callback, exercises the production warning-dispatch helper with
a synthetic notification sink, and verifies exactly one notification after
the callback returns while the dashboard stays visible. Trace writes still
flush synchronously; the modal failure warning is deferred to the UI dispatcher.

The production PoP pane writes `pop-*` events into the same bounded
`Diagnostics\<session>\events.jsonl` as the main window. Each record identifies
an opaque pane, numbered surface and selection revision, not a PR identity.
Events cover initialization, navigation outcomes, popup/website-close requests,
applied/ignored decisions, disposal, policy-check failures and browser-process
failure kind/reason/exit code. No URL, page content, headers, cookies or exception
messages are recorded by this trace. Correlate it with `window-close-requested`,
`window-visibility` and `close-kept-in-tray`; do not assume a website close caused
a host hide merely because the events are nearby.

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'Native PoP WebView2'
$env:ADOPRVIEW_TEST_POP_WEBVIEW = '1'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER, Env:\ADOPRVIEW_TEST_POP_WEBVIEW
```

Merge recovery regressions use synthetic ADO replies and a virtual clock. They
exercise both stages: immediate GET after an accepted restart and periodic result
reads between spaced restart requests, including unchanged and queued responses,
missing preview commits, both clean/conflict transitions, target churn, repeated
403s, failed-preflight fairness and superseded errors. Lane membership tests cover
Needs Human/Waiting to Blocked and back, surviving order, counters, and pointer/
keyboard action identity in headless Edge without screenshots or live ADO calls.
`ADO pacing` tests exercise actual dispatch times with injected short spacing
(other offline clients default to zero), parallel responses, shared Retry-After
on 200/429/once-only writes, HTTP dates, extended deadlines, cancellation and
fresh send guards. They assert the full injected minimum using Stopwatch, include
slow synchronous send startup, and hold/stall buffered JSON/text bodies to verify
header-time cooldowns, one headers-plus-body timeout, cancellation and disposal.
The stalled-body deadline uses an injected manual timeout clock: headers consume
40 minutes of a virtual hour, and the body must cancel at the original hour, not
an hour after headers. Cancellation reason and disposal have separate assertions;
real-time waits only bound hangs, not correctness.
Streaming keeps its original header-only timeout. Production uses a 75 ms minimum;
no tests contact ADO. `ordinary Approve` Edge cases also move a filtered PR from
Needs Human to Waiting, then expand its title and click PoP while the full
readback remains pending, checking vote controls and exact action identity.

```powershell
$env:ADOPRVIEW_TEST_FILTER = 'merge|restart|conflict|target|preflight|sweep|draft'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER
$env:ADOPRVIEW_TEST_FILTER = 'ADO pacing'
dotnet run --project tests\AdoPrView.Tests -c Release
Remove-Item Env:\ADOPRVIEW_TEST_FILTER
node --test tests\approval-ui.test.cjs
$env:ROW_TEST_FILTER = 'ordinary Approve|active lane membership|keyboard-focused controls|multi-action sequence|Needs Human merge order|settings'
node --test --test-name-pattern='real row hit testing' tests\row-actions.browser.test.cjs
Remove-Item Env:\ROW_TEST_FILTER
```

See [DESIGN.md](DESIGN.md) for the architecture, approval provider contract,
ADO calls, classification and merge preview scheduling.
