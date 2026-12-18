'use strict';

const mergeOrderRanks = new Map();
const MO = { open: false, run: null, settling: false, result: null, outcome: '', message: '', ranksApplied: false, heldBody: null };
function mergeOrderRunSize() { return S.settings?.mergeOrderRunSize ?? 12; }

function mergeOrderLaneRows(snapshot = S.pendingSnapshot || S.snap) {
  return S.scope === 'drafts' ? [] : baseVisible(snapshot).filter(p => p.lane === 'needsHuman');
}

function mergeOrderScope(snapshot = S.pendingSnapshot || S.snap) {
  const rows = mergeOrderLaneRows(snapshot);
  const groups = new Map();
  const validId = id => /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(id) && id !== '00000000-0000-0000-0000-000000000000';
  for (const p of rows) {
    const repo = repoKey(p);
    const target = snapshot.defaultBranches?.[repo];
    if (!groups.has(repo)) groups.set(repo, {
      repo, label: `${p.repo} (${p.org} / ${p.project})`, target, prs: [], total: 0, nonDefault: 0, skipped: 0,
    });
    const group = groups.get(repo);
    group.total++;
    if (!p.isActive || p.isDraft || p.isIgnoredDraft || p.isHidden || p.error ||
        !validId(p.projectId) || !validId(p.repoId) || !p.targetRef?.startsWith('refs/heads/') || !target) group.skipped++;
    else if (p.targetRef !== target) group.nonDefault++;
    else group.prs.push(p);
  }
  const eligible = [...groups].filter(([, group]) => group.prs.length > 0);
  const selected = S.repo ? groups.get(S.repo) : eligible.length === 1 ? eligible[0][1]
    : groups.size === 1 ? groups.values().next().value : null;
  return { rows, groups, eligible, selected };
}

function mergeOrderFilter() {
  const s = S.settings;
  // The analysis always uses Needs Human membership, independently of the lane being viewed.
  return JSON.stringify([S.scope, S.q, S.repo, s?.mergeOrderAllowValidation, s?.mergeOrderFallbackStrategy,
    mergeOrderRunSize(), s?.mergeOrderGoTimeoutMinutes, s?.fixBackend, s?.fixBackend === 'wsl' ? s.wslDistro : null]);
}
function mergeOrderMember(p) {
  return {
    id: p.id, project: p.projectId.toLowerCase(), repo: p.repoId.toLowerCase(), source: p.sourceBranch, fork: !!p.isFork,
    head: p.mergeOrderSourceCommit?.toLowerCase(), liveHead: p.currentSourceCommit?.toLowerCase(),
    base: p.currentTargetCommit?.toLowerCase(), iteration: p.mergeOrderIteration, strategy: p.mergeStrategy || '',
  };
}

function mergeOrderRefRead(snapshot, run, ref, latest = { sequence: 0, head: null }) {
  for (const p of snapshot.prs) {
    if (!p.error && p.currentTargetCommit && Number.isSafeInteger(p.currentTargetRead) &&
        p.currentTargetRead > latest.sequence && p.targetRef === ref && repoKey(p) === run.repo &&
        p.repoId?.toLowerCase() === run.identity.repo && p.projectId?.toLowerCase() === run.identity.project)
      latest = { sequence: p.currentTargetRead, head: p.currentTargetCommit.toLowerCase() };
  }
  return latest;
}

function mergeOrderFreshness(snapshot, run) {
  const unavailable = reason => ({ reason, unavailable: true });
  if (mergeOrderFilter() !== run.filter) return { reason: 'The view filters or analysis settings changed.' };
  // Keep the newest successful shared-branch read, even if a later dashboard snapshot loses it.
  run.targetRead = mergeOrderRefRead(snapshot, run, run.target, run.targetRead);
  for (const before of run.members.values()) {
    if (!before.fork && before.source)
      before.sourceRead = mergeOrderRefRead(snapshot, run, `refs/heads/${before.source}`, before.sourceRead);
  }
  if (snapshot.error) return unavailable('Dashboard refresh failed.');
  const visible = new Set(mergeOrderLaneRows(snapshot).map(p => p.key));
  const hidden = hiddenSet();
  const target = snapshot.defaultBranches?.[run.repo];
  if (target && target !== run.target) return { reason: 'The repository’s default branch changed.' };

  const rows = new Map(snapshot.prs.map(p => [p.key, p]));
  const included = new Set();
  const targetMoved = { reason: 'The target branch moved to a different commit.' };
  let missing = false;
  for (const [key, before] of run.members) {
    // A live native read can confirm closure before the dashboard catches up.
    if (run.original && !run.original.rows.some(r => r.key === key)) continue;
    const pr = rows.get(key);
    if (!pr) {
      if (snapshot.incompleteActiveRepos?.includes(run.repo) && !snapshot.completed?.some(p => p.key === key)) missing = true;
      continue;
    }
    if (pr.error) { missing = true; continue; }
    if (!pr.isActive || pr.isDraft || pr.isIgnoredDraft || pr.isHidden || hidden.has(key.toLowerCase())) continue;
    if (!pr.targetRef || !pr.projectId || !pr.repoId) { missing = true; continue; }
    const now = mergeOrderMember(pr);
    if (repoKey(pr) !== run.repo || now.id !== before.id || now.project !== before.project || now.repo !== before.repo || now.fork !== before.fork)
      return { reason: 'The selected repository identity changed.' };
    if (pr.targetRef !== run.target) return { reason: `The target branch for !${pr.id} changed.` };
    if (!now.liveHead || !now.base) missing = true;
    if (!visible.has(key)) continue;
    included.add(key);
    const previousHead = before.liveHead || before.head;
    if (previousHead && before.sourceRead?.head && before.sourceRead.head !== previousHead)
      return { reason: 'A source branch moved to a different commit.' };
    if (now.strategy !== before.strategy) return { reason: `The merge strategy for !${pr.id} changed.` };
    if (now.liveHead && previousHead && now.liveHead !== previousHead)
      return { reason: `The source commit for !${pr.id} changed.` };
    const expectedBase = run.verifiedBase || before.base;
    if (now.base && expectedBase && now.base !== expectedBase) return targetMoved;
    for (const field of ['source', 'head', 'iteration']) {
      if (now[field] && before[field] && now[field] !== before[field])
        return { reason: `The source revision for !${pr.id} changed.` };
      if (Boolean(now[field]) !== Boolean(before[field])) missing = true;
    }
  }
  const expectedBase = run.verifiedBase || run.base;
  if (expectedBase && run.targetRead.head && run.targetRead.head !== expectedBase) return targetMoved;
  if (included.size && !target) return unavailable("The dashboard could not verify the repository's default branch.");
  if (missing) return unavailable('The dashboard could not verify one or more PR or target revisions.');
  run.included = included;
  return null;
}

function invalidateMergeOrder(issue) {
  clearMergeOrder(`${issue.reason} Refresh Needs Human (R), then select Analyze merge order again.`, 'Stale');
  if (S.lane !== 'needsHuman') return;
  S.rowsPending = true;
  requestAnimationFrame(flushRowUpdates);
}

function releaseMergeOrderHeight() {
  if (!MO.heldBody) return;
  MO.heldBody.style.blockSize = '';
  MO.heldBody = null;
}

function mergeOrderObserve(snapshot) {
  if (!MO.run) return;
  // Update stale evidence immediately, but keep expanded details from moving a held row action.
  if (!MO.heldBody && !$('#mergeOrderPanel').hidden && $('#mergeOrderReasons').open && rowsInUse()) {
    const body = $('#mergeOrderPanel .body');
    body.style.blockSize = `${body.getBoundingClientRect().height}px`;
    MO.heldBody = body;
  }
  const issue = mergeOrderFreshness(snapshot, MO.run);
  // An incomplete dashboard read is not proof of movement. Let native finish its own pin checks,
  // but do not publish or keep verified ranks while the current dashboard inputs are unknown.
  if (issue) {
    if (!issue.unavailable || MO.result?.status === 'complete') invalidateMergeOrder(issue);
    return;
  }
  if (!MO.run.original || !projectMergeOrder(MO.run) || S.lane !== 'needsHuman') return;
  removeMergeOrderBadges();
  renderMergeOrder(snapshot);
  S.rowsPending = true;
  requestAnimationFrame(flushRowUpdates);
}

function projectMergeOrder(run) {
  const original = run.original;
  const rows = original.rows.filter(r => run.included.has(r.key));
  if (MO.result?.rows.length === rows.length && rows.every((r, i) => r === MO.result.rows[i])) return false;
  const order = original.order.filter(key => run.included.has(key));
  MO.result = { ...original, rows, order, shortened: original.shortened || order.length !== original.order.length };
  MO.ranksApplied = false;
  mergeOrderRanks.clear();
  order.forEach((key, i) => mergeOrderRanks.set(key, i + 1));
  MO.message = mergeOrderSummary(MO.result, rows.length);
  delete $('#mergeOrderReasons').dataset.run;
  if (!rows.length) $('#mergeOrderReasonList').textContent = '';
  return true;
}

function removeMergeOrderBadges() {
  // Remove stale labels without replacing any actionable row controls.
  document.querySelectorAll('#rows [data-merge-rank], #rows [data-merge-evidence]').forEach(el => el.remove());
}

function clearMergeOrder(reason = '', outcome = '') {
  const old = MO.run;
  const hadRanks = mergeOrderRanks.size > 0;
  MO.run = null;
  MO.result = null;
  MO.ranksApplied = false;
  mergeOrderRanks.clear();
  removeMergeOrderBadges();
  $('#mergeOrderReasons').open = false;
  $('#mergeOrderReasonList').textContent = '';
  MO.outcome = outcome;
  MO.message = reason;
  if (old?.running) {
    MO.settling = true;
    void rpc('cancelMergeOrder', { runId: old.id }).catch(() => {
      toast('Could not send cancellation. Late analysis results will not be applied.', 'error');
    });
  }
  renderMergeOrder();
  if (hadRanks && S.lane === 'needsHuman') renderStatus();
}

function mergeOrderSorted(rows) {
  if (S.lane !== 'needsHuman' || !mergeOrderRanks.size) return rows;
  const ranked = rows.filter(p => mergeOrderRanks.has(p.key));
  ranked.sort((a, b) => mergeOrderRanks.get(a.key) - mergeOrderRanks.get(b.key));
  return ranked.concat(rows.filter(p => !mergeOrderRanks.has(p.key)));
}

function mergeOrderBadge(key) {
  if (S.lane !== 'needsHuman' || MO.result?.status !== 'complete') return '';
  const rank = mergeOrderRanks.get(key);
  if (rank) return `<span class="merge-order-rank" data-merge-rank>${mergeOrderRankLabel(key, rank)}</span>`;
  const row = MO.result.rows.find(r => r.key === key);
  if (!row || !['conflict', 'blocked'].includes(row.status)) return '';
  const label = row.status === 'blocked' ? `Locally blocked by ${mergeOrderAncestors(row)}`
    : MO.result.shortened && row.conflictAfterStep > 0 ? 'Local conflict in original order'
    : row.conflictAfterStep === 0 ? 'Local conflict vs pinned target'
    : row.targetStatus === 'conflict' ? `Local conflict vs target & after step ${row.conflictAfterStep}`
    : `Local conflict after step ${row.conflictAfterStep}`;
  return `<span class="merge-order-evidence" data-merge-evidence title="${esc(label)}">${esc(label)}</span>`;
}

function mergeOrderAncestors(row) {
  const ids = row.blockedBy?.filter(key => MO.run.included.has(key)).map(key => MO.run.members.get(key)?.id).filter(Boolean);
  return ids?.length ? ids.map(id => `!${id}`).join(', ') : 'an unranked ancestor';
}

function mergeOrderRankLabel(key, rank) {
  if (MO.result?.shortened) return `Suggested #${rank}`;
  return `${MO.result?.rows?.some(r => r.key === key && r.status === 'gitOnly') ? 'Git only' : 'Merge order'} #${rank}`;
}

function mergeOrderTableStatus() {
  if (S.lane !== 'needsHuman' || !mergeOrderRanks.size) return 'Row order stays fixed until Refresh (R)';
  if (MO.result.shortened) return MO.ranksApplied ? 'Suggested order first; shortened sequence not revalidated'
    : 'Suggested order; waiting to update the table';
  if (MO.result?.gitOnlyReason)
    return MO.ranksApplied ? 'Git-only fallback order first; Go vet not verified for Git-only steps'
      : 'Git-only fallback order; Go vet not verified; waiting to update the table';
  return MO.ranksApplied ? 'Verified merge order first; other rows stay fixed until Refresh (R)'
    : 'Merge order verified; waiting to update the table';
}

function mergeOrderRowsRendered(shown) {
  if (S.lane !== 'needsHuman' || MO.ranksApplied || !mergeOrderRanks.size ||
    shown.filter(p => mergeOrderRanks.has(p.key)).length !== mergeOrderRanks.size) return;
  MO.ranksApplied = true;
  renderMergeOrder();
  renderStatus();
}

function mergeOrderScopeLabel({ rows, selected, eligible, groups }) {
  const run = MO.run;
  if (run) {
    const omitted = run.members.size - run.included.size;
    const added = eligible.reduce((sum, [, group]) => sum + group.prs.filter(p => !run.members.has(p.key) && !run.overflow.has(p.key)).length, 0);
    if (run.overflow.size || omitted || added)
      return [`${run.label} → ${run.target.slice('refs/heads/'.length)}`,
        run.overflow.size && `First ${run.members.size} of ${run.members.size + run.overflow.size} eligible at start · ${run.overflow.size} outside run`,
        (omitted || added) && `${run.included.size} of ${run.members.size} original PRs remain`,
        omitted && `${omitted} omitted`, added && `${added} new, not analyzed`].filter(Boolean).join(' · ');
  }
  if (!selected) return `${rows.length} Needs Human across ${groups.size} repositories · ${eligible.length} repositories with eligible PRs`;
  const target = selected.target?.slice('refs/heads/'.length);
  return [`${rows.length} Needs Human`, `${selected.prs.length} eligible for ${selected.label}${target ? ` → ${target}` : ''}`,
    selected.nonDefault && `${selected.nonDefault} target a non-default branch`,
    selected.skipped && `${selected.skipped} skipped (draft or missing verification)`,
    rows.length > selected.total && `${rows.length - selected.total} in other repositories`].filter(Boolean).join(' · ');
}

function renderMergeOrder(snapshot = S.pendingSnapshot || S.snap) {
  const toggle = $('#mergeOrderToggle'), panel = $('#mergeOrderPanel');
  const busy = !!MO.run?.running;
  toggle.hidden = S.lane !== 'needsHuman';
  toggle.disabled = toggle.hidden || busy || MO.settling;
  if (toggle.hidden) MO.ranksApplied = false;
  panel.hidden = toggle.hidden || !MO.open;
  toggle.setAttribute('aria-expanded', String(!panel.hidden));
  if (panel.hidden) return;
  const stop = $('#mergeOrderStop'), close = $('#mergeOrderClear'), heading = $('#mergeOrderHeading');
  const focused = document.activeElement;
  stop.hidden = !busy;
  close.hidden = busy;
  close.disabled = MO.settling;
  const scope = mergeOrderScope(snapshot);
  $('#mergeOrderScope').textContent = mergeOrderScopeLabel(scope);
  $('#mergeOrderSettings').hidden = !MO.run?.overflow.size;
  const status = $('#mergeOrderMessage');
  const receipt = !mergeOrderRanks.size ? '' : MO.result.shortened
    ? (MO.ranksApplied ? 'Showing suggested order. ' : 'Suggested order, waiting to update the table. ')
    : MO.result?.gitOnlyReason
    ? (MO.ranksApplied ? 'Showing Git-only fallback order. ' : 'Git-only fallback, waiting to update the table. ')
    : (MO.ranksApplied ? 'Showing verified merge order. ' : 'Verified, waiting to update the table. ');
  const partial = MO.result?.status === 'complete' && MO.result.order.length < MO.result.rows.length;
  const blocker = !MO.run && !MO.message && mergeOrderBlocker(scope);
  $('#mergeOrderState').textContent = MO.settling ? 'Cleaning up…' : busy ? 'In progress' : MO.outcome || (blocker ? 'Not started' : 'Ready');
  const message = (partial ? `${MO.message} ${receipt}`.trim() : receipt + MO.message) || blocker || 'Select Analyze merge order to start.';
  if (status.textContent !== message) status.textContent = message;
  const context = MO.settling ? 'Waiting for analysis and cleanup to finish before another run.'
    : busy ? MO.run.context || '' : '';
  if ($('#mergeOrderContext').textContent !== context) $('#mergeOrderContext').textContent = context;
  const reasons = $('#mergeOrderReasons');
  reasons.hidden = MO.result?.status !== 'complete' || !MO.result.rows?.length;
  if (reasons.hidden && reasons.open) reasons.open = false;
  if (!busy && (focused === stop || focused === heading || (reasons.hidden && reasons.contains(focused))))
    (MO.settling ? heading : close).focus({ preventScroll: true });
  if (!reasons.hidden && reasons.dataset.run !== MO.result.runId) {
    reasons.dataset.run = MO.result.runId;
    const rows = [...MO.result.rows].sort((a, b) => (mergeOrderRanks.get(a.key) || Infinity) - (mergeOrderRanks.get(b.key) || Infinity));
    $('#mergeOrderReasonList').innerHTML = rows.map(r => {
      const strategy = r.strategy && `${r.assumed ? 'assumed ' : ''}${r.strategy === 'noFastForward' ? 'no-fast-forward' : r.strategy}`;
      const rank = mergeOrderRanks.get(r.key);
      let detail = r.status === 'blocked' ? `Blocked locally by unranked ancestor PRs: ${mergeOrderAncestors(r)}.` : r.detail;
      if (r.conflictAfterStep !== 0 && r.targetStatus === 'conflict') detail += ' Conflicts against the pinned target alone.';
      if (r.status === 'conflict' && r.targetStatus === 'merged') detail += ' Merged cleanly against the pinned target alone.';
      if (MO.result.shortened) detail = `Original run: ${detail}`;
      return `<li><b>!${esc(MO.run.members.get(r.key)?.id ?? r.key)}</b> ${rank ? `· ${mergeOrderRankLabel(r.key, rank)} ` : ''}— ${esc(detail)}${strategy ? ` (${esc(strategy)})` : ''}</li>`;
    }).join('');
  }
}

function mergeOrderBlocker({ rows, selected, eligible }) {
  if (!S.settings?.mergeOrderAllowValidation) return 'Enable Run Go vet on the configured host in Settings > Analyze merge order.';
  if (S.settings.fixBackend === 'wsl' && !S.settings.wslDistro?.trim()) return 'Select an installed WSL distro in Settings > Copilot Fix.';
  if (eligible.length > 1) return 'Choose one repository in the dashboard repository filter, then select Analyze merge order again.';
  if ((S.pendingSnapshot || S.snap).error) return 'Refresh Needs Human before analyzing merge order.';
  if (rows.length && (!selected || !selected.target) && eligible.length === 0)
    return 'No eligible PRs with a verified default branch. Refresh Needs Human or check the repository in Azure DevOps.';
  if (!selected?.prs.length) return 'No eligible Needs Human PRs target the repository’s default branch.';
  return '';
}

function mergeOrderProgress(p) {
  if (!MO.run?.running || MO.run.id !== p.runId || !MO.open) return;
  MO.message = ({
    pinning: 'Pinning target and PR revisions…', preparing: 'Checking installed Go on the configured host…',
    fetchingTarget: 'Fetching the pinned target into a disposable Git repository…',
    fetchingSource: `Fetching pinned source ${p.sourceIndex} of ${p.sourceCount} · PR !${p.prId}…`,
    baseline: 'Checking the target baseline with Go vet…', planning: 'Planning candidate order…',
    comparing: 'Checking independent PRs against the pinned target…', proposing: 'Requesting a Copilot proposal…',
    vet: `Running Go vet on cumulative step ${p.simulated + 1} of ${p.total}…`,
    gitOnly: 'Continuing with cumulative Git-only simulation…',
    trial: p.gitOnlyReason
      ? `Simulating cumulative Git-only step ${p.simulated + 1} of ${p.total} · trial ${p.trials}…`
      : `Checking cumulative step ${p.simulated + 1} of ${p.total} · trial ${p.trials}…`,
    verifying: p.gitOnlyReason
      ? `Rechecking pinned PR and target revisions · ${p.simulated} cumulative steps simulated…`
      : `Rechecking pinned PR and target revisions · ${p.verified} initially verified…`,
  })[p.stage] || 'Analysis in progress…';
  const context = [];
  if (p.gitOnlyReason) context.push(`Go vet not verified: ${p.gitOnlyReason}`);
  else if (p.goTimeoutMinutes && p.stage !== 'verifying') context.push(`Go limit: ${p.goTimeoutMinutes} min per step`);
  if (p.base) context.push(`Base ${p.base.slice(0, 12)}`);
  MO.run.context = context.join(' · ');
  renderMergeOrder();
}

function mergeOrderSummary(result, total) {
  if (!total) return 'None of the original PRs remain eligible. Run again to analyze the current selection.';
  if (result.shortened)
    return `${result.order.length} suggested · ${total - result.order.length} unranked. The shortened sequence was not revalidated. ` +
      `Step details describe the original run.${result.gitOnlyReason ? ' Go vet not verified for Git-only steps.' : ''}`;
  const ranked = result.order.length;
  const count = status => result.rows.filter(row => row.status === status).length;
  const gitOnly = count('gitOnly');
  const summary = result.gitOnlyReason
    ? `${ranked - gitOnly} Go-vetted · ${gitOnly} Git only · ${total - ranked} unranked`
    : `${ranked} of ${total} verified in this order · ${total - ranked} unranked`;
  const planner = result.planner === 'fallback' ? `Deterministic fallback: ${result.plannerReason || 'No usable Copilot proposal.'}`
    : result.planner === 'copilot' ? 'Copilot proposal.' : '';
  const parts = [];
  if (ranked < total) {
    const reasons = [];
    const conflicts = count('conflict'), blocked = count('blocked'), failed = count('checkFailed');
    if (conflicts) reasons.push(`${conflicts} local conflict${conflicts === 1 ? '' : 's'}`);
    if (blocked) reasons.push(`${blocked} blocked dependent${blocked === 1 ? '' : 's'}`);
    if (failed) reasons.push(`${failed} Go failure${failed === 1 ? '' : 's'}`);
    if (count('alreadyIncluded')) reasons.push(`${count('alreadyIncluded')} already included`);
    if (count('unverified')) reasons.push(`${count('unverified')} unverified`);
    if (count('notChecked')) reasons.push(`${count('notChecked')} not checked`);
    parts.push(`${ranked ? 'Partial order' : 'No order'}: ${reasons.join(', ') || 'not all steps verified'}.`);
    parts.push(conflicts ? 'Resolve local conflicts, then refresh and rerun.'
      : failed ? 'Fix Go failures, then refresh and rerun.'
      : blocked ? 'Check the listed ancestors, then refresh and rerun.' : 'Check Step details before retrying.');
  }
  if (ranked || result.gitOnlyReason) parts.push(summary + '.');
  parts.push(result.detail, planner);
  return parts.filter(Boolean).join(' ');
}

async function startMergeOrder() {
  if (S.lane !== 'needsHuman' || MO.run?.running || MO.settling) return;
  MO.open = true;
  const snapshot = S.pendingSnapshot || S.snap;
  const scope = mergeOrderScope(snapshot);
  // Freeze the displayed order before clearing ranks. Pending refreshes can change eligibility
  // while the table is held; newly eligible rows not yet rendered follow the displayed rows.
  const displayed = new Map([...document.querySelectorAll('#rows > .pr')].map((el, i) => [el.dataset.key, i]));
  const eligible = scope.selected?.prs ?? [];
  eligible.sort((a, b) => (displayed.get(a.key) ?? displayed.size) - (displayed.get(b.key) ?? displayed.size));
  const limit = mergeOrderRunSize();
  const ranked = mergeOrderRanks.size > 0;
  clearMergeOrder();
  if (ranked) renderRows(true);
  if (mergeOrderBlocker(scope)) { $('#mergeOrderClear').focus(); return; }
  const group = scope.selected;
  const members = new Map(eligible.slice(0, limit).map(p => [p.key, mergeOrderMember(p)]));
  const run = { id: crypto.randomUUID(), filter: mergeOrderFilter(), repo: group.repo, target: group.target,
    identity: members.values().next().value, base: [...members.values()].find(member => member.base)?.base,
    overflow: new Set(eligible.slice(limit).map(p => p.key)),
    label: group.label, members, included: new Set(members.keys()), running: true };
  run.targetRead = { sequence: mergeOrderRefRead(snapshot, run, run.target).sequence, head: null };
  for (const member of members.values()) {
    if (!member.fork && member.source)
      member.sourceRead = { sequence: mergeOrderRefRead(snapshot, run, `refs/heads/${member.source}`).sequence, head: null };
  }
  MO.run = run;
  MO.message = 'Starting merge-order analysis…';
  renderMergeOrder();
  $('#mergeOrderStop').focus();
  try {
    const result = await rpc('analyzeMergeOrder', {
      runId: run.id, lane: S.lane, scope: S.scope, query: S.q, repo: S.repo, keys: [...members.keys()],
    });
    if (MO.run !== run || result.runId !== run.id) return;
    run.running = false;
    if (result.status === 'complete') {
      if (typeof result.base !== 'string' || !/^[a-f0-9]{40}$/i.test(result.base)) {
        invalidateMergeOrder({ reason: 'The analysis did not report a verified target commit.' });
        return;
      }
      run.verifiedBase = result.base.toLowerCase();
      run.original = result;
    }
    const issue = mergeOrderFreshness(S.pendingSnapshot || S.snap, run);
    if (issue && (!issue.unavailable || result.status === 'complete')) {
      invalidateMergeOrder(issue);
      return;
    }
    MO.outcome = ({ complete: 'Complete', stale: 'Stale', cancelled: 'Cancelled' })[result.status] || 'Unavailable';
    if (result.status === 'complete') projectMergeOrder(run);
    else { MO.result = result; MO.message = result.detail; }
    if (S.lane === 'needsHuman') renderRows(true);
  } catch (e) {
    if (MO.run === run) {
      MO.outcome = 'Failed';
      MO.message = e.message || String(e);
    } else if (MO.settling) {
      MO.message += ` ${e.message || String(e)}`;
    }
  } finally {
    run.running = false;
    MO.settling = false;
    renderMergeOrder();
  }
}

function wireMergeOrder() {
  const toggle = $('#mergeOrderToggle');
  toggle.addEventListener('click', () => void startMergeOrder());
  $('#mergeOrderSettings').addEventListener('click', () => {
    void openDrawer();
    $('#mergeOrderRunSize').focus();
  });
  $('#mergeOrderStop').addEventListener('click', () => {
    if (S.lane === 'needsHuman' && MO.run?.running) clearMergeOrder('No ranks applied.', 'Cancelled');
  });
  $('#mergeOrderClear').addEventListener('click', () => {
    if (S.lane !== 'needsHuman' || MO.run?.running || MO.settling) return;
    MO.open = false;
    const ranked = mergeOrderRanks.size > 0;
    clearMergeOrder();
    if (ranked) renderRows(true);
    toggle.focus();
  });
}
