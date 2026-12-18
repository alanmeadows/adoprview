# ADO PR View

In the Azure DevOps portal, especially with a lot of pull requests, it is hard
to tell at a glance which PRs have finished all their machine validation and now
only need a person to review, approve or finish them. ADO PR View is a small
Windows app that shows the PRs in your repositories in one table sorted by what
they are waiting on: **Needs Human**, **Blocked**, or **Waiting**. **Mine +
watched** narrows it to your PRs and those of people you choose to watch, which
are also the PRs that notify you. A **Completed** view lists PRs merged in the
last 7 days.

![The default Light Mode dashboard: lane counters in the header, and one row per PR with its lane, gates and actions](docs/images/overview.png)

Screenshots use the default Light Mode with synthetic PR data.

## Get it

- **Download:** the [latest release](../../releases/latest) has a per-user
  installer (`AdoPrView-v<version>-win-x64-setup.exe`, no administrator rights),
  a portable ZIP of the same app, and SHA-256 checksums. It needs Windows 10/11
  x64 and the Microsoft Edge WebView2 Evergreen Runtime; .NET is included. The
  files are not code-signed, so SmartScreen may warn. Close any running
  dashboard before installing, upgrading or uninstalling; setup refuses to run
  while one is open and never touches your settings and data in
  `%LOCALAPPDATA%\AdoPrView`.
- **Updates:** the app checks GitHub releases at startup and then hourly
  (30 minutes after a failed check) and shows a notice when a newer version is
  published. With **Tray notifications** on, a desktop notice also appears once
  per version when the window is not in use. **Settings > Updates**
  also has **Check for updates**. **Upgrade** closes the app, runs the
  verified release installer and reopens it; running Copilot tasks keep going
  and reconnect, and your settings in `%LOCALAPPDATA%\AdoPrView` are preserved.
  Native Fix uses a separate, versioned supervisor outside the installation
  directory so upgrades do not replace its active executable/runtime.
  Portable/ZIP or self-built copies get a link to the release page instead.
- **Set it up with an agent:** give [INSTALL.md](INSTALL.md) to a CLI coding
  agent. It has a copyable kickoff prompt. The agent finds your existing Azure
  sign-in, repositories and settings, checks your ADO identity with read-only
  requests, merges configuration safely and launches the dashboard.

## What it shows you

### Needs Human: a reviewer still has to approve

![Two PRs needing reviewer approval, each with an enlarged +1 button; one also needs PoP](docs/images/needs-human-review.png)

The PR needs reviewer approval, with no observed blockers or other pending
automated gates. A pending or unverified merge preview remains visible without
hiding available human work. The **+1** button is enlarged on these rows. Any approver can
give it, so watched PRs show it too; it is amber only on your own PRs. The +1
can appear alongside finishing steps, like PoP on the second row.

### Needs Human: your finishing steps

![Three PRs with finishing actions: PoP and Auto on your PR, PoP on a watched PR, and a draft needing +1, Publish and Auto](docs/images/needs-human-finish.png)

The finishing actions are **PoP** (Proof of Presence with a security key),
**Auto** (set auto-complete) and **Publish** (a draft). They can appear alone,
in any combination, or alongside +1 when a review is also still needed, as on
the draft. They are amber on your PRs; a watched PR shows the same steps without
amber.

Needs Human highlights available human work; it is not a guarantee that the
merge preview is current or complete, or that every policy is known or green.

In **Needs Human**, choose **Analyze merge order** to simulate an order for
the first eligible PRs targeting one repository's default branch. The default
is 12 per run. Change **PRs per analysis** in **Settings > Analyze merge order**
to include more without hiding any PRs. The app distinguishes
Go-vetted steps from **Git only** steps when Go is unavailable, without changing
anything in Azure DevOps.
See [Merge-order analysis](docs/usage.md#merge-order-analysis) for the one-time
opt-in and installed Go requirements.

### Inline Copilot Fix

![A blocked PR expanded with an inline Copilot run panel showing synthetic demo output and a Cancel run button](docs/images/copilot-fix-inline.png)

The sparkle button on a row starts Copilot CLI on Windows by default to fix that PR in its own
isolated worktree. Its output streams into the PR's expanded row, where you can
follow or cancel it. The output in this picture is synthetic demo data. Fix is
optional. **Settings > Copilot Fix** offers an explicit Windows/WSL choice;
the selected backend needs its own repository path and authenticated full CLI.
WSL is opt-in and also requires an explicit installed distro. It runs with broad
permissions and the worktree is not a sandbox. Read
[Inline Copilot Fix](docs/usage.md#inline-copilot-fix) before using it.

### Explain, ask questions and review with a lens

Expanded PRs offer a plain-spoken, code-grounded deep explanation of what
genuinely improves, architecture, API changes and meaningful risks.
[PR questions and lens reviews](docs/usage.md#pr-questions-and-lens-reviews)
open a follow-up conversation backed by authenticated, pinned Azure DevOps
full-source readers. No WSL or local checkout is needed for Ask/focused review.
Lens findings are private previews: only findings you select and confirm are
posted to ADO, with exact outcomes and confirmed comment links.

### TikTok This PR

Expanded PRs also offer [TikTok This PR](docs/usage.md#tiktok-this-pr): an
Opus 5.5 code-grounded short explainer with Azure neural narration, captions,
animated visuals and real cats integrated into the explanation, rendered locally
and played inline. First use
selects an accessible Azure Speech resource using your Azure CLI sign-in.
Speech processes narration in Azure and charges that resource; no API key or
extra model deployment is needed.

### Merge re-checks and auto-complete

<img src="docs/images/merge-auto.png" width="480" alt="The expanded Status and Merge cards with Re-check merge and Set auto-complete buttons">

- **Merge re-checks:** When ADO's preview is stale, the dashboard automatically
  checks your and watched authors' same-repository PRs with [local Git](docs/usage.md#automatic-merge-re-checks).
  **Local conflict** blocks the PR; **Local clean** is not ADO approval.
  **Re-check merge** requests an ADO evaluation. Neither check merges or pushes.
- **Auto** asks Azure DevOps to complete the PR when its policies allow; it does
  not approve the PR or bypass checks. Once set, it turns into a grey check
  that you can click to cancel.
- **Failed builds:** expand a blocked row to see the failed tasks, their errors
  and the end of the log, with **Re-queue** and **Open logs**.

## What you still do after an agent sets it up

The agent does the configuration. You may still need to:

- complete any sign-in, MFA, SSO or consent prompt it cannot do for you;
- answer a question about which repositories, watched authors or Windows Fix checkout
  to use, only if it cannot work that out;
- sign in to Windows Copilot CLI, only if you want inline Copilot Fix;
- keep existing runs' original environment for recovery; WSL is needed only if opted in;
- sign in to the Windows GitHub CLI (`gh auth login`) with a Copilot-enabled
  account, only if you want Explain, PR questions or TikTok This PR;
- do the actual reviewing, approving, Proof of Presence and other PR decisions.
  The app shows you what is left; it does not do these for you.

Viewing PRs needs neither WSL nor Copilot.

## Documentation

- [INSTALL.md](INSTALL.md): agent-first installation and update guide.
- [docs/usage.md](docs/usage.md): lanes, row actions, keys, diagnostics,
  merge re-checks, Proof of Presence, auto-complete, Copilot Fix and recovery.
- [TROUBLESHOOTING.md](TROUBLESHOOTING.md): per-feature requirements, safe
  checks, log locations and how to file a useful bug report.
- [docs/DESIGN.md](docs/DESIGN.md): architecture, classification rules and the
  ADO calls used.
- [docs/development.md](docs/development.md): building, offline tests and
  releases.
- [Repository usability skill](docs/development.md#repository-usability-skill):
  `/usability-walkthrough main` for isolated issue/PR fixes, or
  `/usability-walkthrough current-branch` to add fixes to an existing PR.

## License

[MIT](LICENSE)
