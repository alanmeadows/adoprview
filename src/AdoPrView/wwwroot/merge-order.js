'use strict';

const mergeOrderRanks = new Map();
const MO = { open: false, run: null, settling: false, result: null, message: '', ranksApplied: false };
const MERGE_ORDER_LIMIT = 12;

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
  return JSON.stringify([S.lane, S.scope, S.q, S.repo, s?.mergeOrderAllowValidation, s?.mergeOrderFallbackStrategy,
    s?.mergeOrderGoTimeoutMinutes, s?.fixBackend, s?.fixBackend === 'wsl' ? s.wslDistro : null]);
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
  const { groups, eligible } = mergeOrderScope(snapshot);
  // A ref read failure can move a conflicted PR into Needs Human without confirming new eligibility.
  const hasLiveHeads = p => p.currentSourceCommit && p.currentTargetCommit;
  const multipleRepos = eligible.length > 1;
  if (multipleRepos && eligible.some(([repo, group]) => repo !== run.repo && group.prs.some(hasLiveHeads)))
    return { reason: 'More than one repository now has eligible PRs. Choose one in the repository filter.' };
  const target = snapshot.defaultBranches?.[run.repo];
  if (target && target !== run.target) return { reason: 'The repository’s default branch changed.' };

  const members = new Map(groups.get(run.repo)?.prs.map(p => [p.key, p]));
  const rows = new Map(snapshot.prs.map(p => [p.key, p]));
  const unreadable = new Set();
  const targetMoved = { reason: 'The target branch moved to a different commit.' };
  let missing = multipleRepos;
  for (const [key, before] of run.members) {
    const previousHead = before.liveHead || before.head;
    if (previousHead && before.sourceRead?.head && before.sourceRead.head !== previousHead)
      return { reason: 'A source branch moved to a different commit.' };
    const pr = rows.get(key);
    if (!pr) { missing = true; continue; }
    if (!pr.targetRef || !pr.projectId || !pr.repoId || pr.error) {
      unreadable.add(key);
      missing = true;
      continue;
    }
    const now = mergeOrderMember(pr);
    if (repoKey(pr) !== run.repo || now.project !== before.project || now.repo !== before.repo || now.fork !== before.fork)
      return { reason: 'The selected repository identity changed.' };
    if (pr.targetRef !== run.target) return { reason: `The target branch for !${pr.id} changed.` };
    if (now.strategy !== before.strategy) return { reason: `The merge strategy for !${pr.id} changed.` };
    if (now.liveHead && previousHead && now.liveHead !== previousHead)
      return { reason: `The source commit for !${pr.id} changed.` };
    const expectedBase = run.verifiedBase || before.base;
    if (now.base && expectedBase && now.base !== expectedBase) return targetMoved;
    if (!now.liveHead || !now.base) missing = true;
    for (const field of ['source', 'head', 'iteration']) {
      if (now[field] && before[field] && now[field] !== before[field])
        return { reason: `The source revision for !${pr.id} changed.` };
      if (Boolean(now[field]) !== Boolean(before[field])) missing = true;
    }
  }
  const expectedBase = run.verifiedBase || run.base;
  if (expectedBase && run.targetRead.head && run.targetRead.head !== expectedBase) return targetMoved;
  if (!target) return unavailable("The dashboard could not verify the repository's default branch.");
  const added = [...members.values()].filter(p => !run.members.has(p.key));
  if (added.some(hasLiveHeads) ||
      [...run.members.keys()].some(key => !members.has(key) && !unreadable.has(key)))
    return { reason: 'The eligible Needs Human PRs changed.' };
  return missing || added.length ? unavailable('The dashboard could not verify one or more PR or target revisions.') : null;
}

function invalidateMergeOrder(issue) {
  const focus = document.activeElement === $('#mergeOrderStop') || document.activeElement === $('#mergeOrderClear');
  if (S.lane !== 'needsHuman') MO.open = false;
  clearMergeOrder(`${issue.reason} Refresh Needs Human (R), then select Analyze merge order again.`);
  if (focus && MO.open) $('#mergeOrderToggle').focus();
  S.rowsPending = true;
  requestAnimationFrame(flushRowUpdates);
}

function mergeOrderObserve(snapshot) {
  if (!MO.run) return;
  const issue = mergeOrderFreshness(snapshot, MO.run);
  // An incomplete dashboard read is not proof of movement. Let native finish its own pin checks,
  // but do not publish or keep verified ranks while the current dashboard inputs are unknown.
  if (issue && (!issue.unavailable || MO.result?.status === 'complete')) invalidateMergeOrder(issue);
}

function clearMergeOrder(reason = '') {
  const old = MO.run;
  const hadRanks = mergeOrderRanks.size > 0;
  MO.run = null;
  MO.result = null;
  MO.ranksApplied = false;
  mergeOrderRanks.clear();
  // Remove stale labels without replacing any actionable row controls.
  document.querySelectorAll('#rows [data-merge-rank], #rows [data-merge-evidence]').forEach(el => el.remove());
  $('#mergeOrderReasons').open = false;
  $('#mergeOrderReasonList').textContent = '';
  MO.message = reason;
  if (old?.running) {
    MO.settling = true;
    void rpc('cancelMergeOrder', { runId: old.id }).catch(() => {
      toast('Could not send cancellation. Late analysis results will not be applied.', 'error');
    });
  }
  renderMergeOrder();
  if (hadRanks) renderStatus();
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
    : row.conflictAfterStep === 0 ? 'Local conflict vs pinned target'
    : row.targetStatus === 'conflict' ? `Local conflict vs target & after step ${row.conflictAfterStep}`
    : `Local conflict after step ${row.conflictAfterStep}`;
  return `<span class="merge-order-evidence" data-merge-evidence title="${esc(label)}">${esc(label)}</span>`;
}

function mergeOrderAncestors(row) {
  const ids = row.blockedBy?.map(key => MO.run.members.get(key)?.id).filter(Boolean);
  return ids?.length ? ids.map(id => `!${id}`).join(', ') : 'an unranked ancestor';
}

function mergeOrderRankLabel(key, rank) {
  return `${MO.result?.rows?.some(r => r.key === key && r.status === 'gitOnly') ? 'Git only' : 'Merge order'} #${rank}`;
}

function mergeOrderTableStatus() {
  if (!mergeOrderRanks.size) return 'Row order stays fixed until Refresh (R)';
  if (MO.result?.gitOnlyReason)
    return MO.ranksApplied ? 'Git-only fallback order first; Go vet not verified for Git-only steps'
      : 'Git-only fallback order; Go vet not verified; waiting to update the table';
  return MO.ranksApplied ? 'Verified merge order first; other rows stay fixed until Refresh (R)'
    : 'Merge order verified; waiting to update the table';
}

function mergeOrderRowsRendered(shown) {
  if (MO.ranksApplied || !mergeOrderRanks.size ||
    shown.filter(p => mergeOrderRanks.has(p.key)).length !== mergeOrderRanks.size) return;
  MO.ranksApplied = true;
  renderMergeOrder();
  renderStatus();
}

function renderMergeOrder() {
  const toggle = $('#mergeOrderToggle'), panel = $('#mergeOrderPanel');
  toggle.hidden = S.lane !== 'needsHuman';
  panel.hidden = toggle.hidden || !MO.open;
  toggle.setAttribute('aria-expanded', String(!panel.hidden));
  if (panel.hidden) return;
  const busy = !!MO.run?.running;
  const scope = mergeOrderScope();
  const { rows, selected } = scope;
  $('#mergeOrderStop').hidden = !busy;
  $('#mergeOrderClear').disabled = busy || !MO.run;
  const target = selected?.target?.slice('refs/heads/'.length);
  $('#mergeOrderScope').textContent = selected
    ? `${rows.length} Needs Human · ${selected.prs.length} eligible for ${selected.label}${target ? ` → ${target}` : ''} · ` +
      `${selected.nonDefault} target a non-default branch · ${selected.skipped} skipped (draft or missing verification) · ${rows.length - selected.total} in other repositories`
    : `${rows.length} Needs Human across ${scope.groups.size} repositories · ${scope.eligible.length} repositories with eligible PRs`;
  const status = $('#mergeOrderStatus');
  const receipt = !mergeOrderRanks.size ? '' : MO.result?.gitOnlyReason
    ? (MO.ranksApplied ? 'Showing Git-only fallback order. ' : 'Git-only fallback, waiting to update the table. ')
    : (MO.ranksApplied ? 'Showing verified merge order. ' : 'Verified, waiting to update the table. ');
  const partial = MO.result?.status === 'complete' && MO.result.order.length < MO.run.members.size;
  const message = (partial ? `${MO.message} ${receipt}`.trim() : receipt + MO.message) || mergeOrderBlocker(scope);
  if (status.textContent !== message) status.textContent = message;
  const reasons = $('#mergeOrderReasons');
  reasons.hidden = MO.result?.status !== 'complete' || !MO.result.rows?.length;
  if (!reasons.hidden && reasons.dataset.run !== MO.result.runId) {
    reasons.dataset.run = MO.result.runId;
    const members = new Map((selected?.prs || []).map(p => [p.key, p.id]));
    const rows = [...MO.result.rows].sort((a, b) => (mergeOrderRanks.get(a.key) || Infinity) - (mergeOrderRanks.get(b.key) || Infinity));
    $('#mergeOrderReasonList').innerHTML = rows.map(r => {
      const strategy = r.strategy && `${r.assumed ? 'assumed ' : ''}${r.strategy === 'noFastForward' ? 'no-fast-forward' : r.strategy}`;
      const rank = mergeOrderRanks.get(r.key);
      let detail = r.status === 'blocked' ? `Blocked locally by unranked ancestor PRs: ${mergeOrderAncestors(r)}.` : r.detail;
      if (r.conflictAfterStep !== 0 && r.targetStatus === 'conflict') detail += ' Conflicts against the pinned target alone.';
      if (r.status === 'conflict' && r.targetStatus === 'merged') detail += ' Merged cleanly against the pinned target alone.';
      return `<li><b>!${esc(members.get(r.key) ?? r.key)}</b> ${rank ? `· ${mergeOrderRankLabel(r.key, rank)} ` : ''}— ${esc(detail)}${strategy ? ` (${esc(strategy)})` : ''}</li>`;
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
  if (selected.prs.length > MERGE_ORDER_LIMIT) return `Narrow the filters to at most ${MERGE_ORDER_LIMIT} eligible PRs.`;
  return '';
}

function mergeOrderProgress(p) {
  if (!MO.run?.running || MO.run.id !== p.runId || !MO.open) return;
  MO.message = ({
    pinning: 'Pinning target and PR revisions…', preparing: 'Checking installed Go on the configured host…',
    fetching: 'Reading the pinned target into a disposable Git repository…',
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
  if (p.gitOnlyReason) MO.message += ` Go vet not verified: ${p.gitOnlyReason}`;
  else if (p.goTimeoutMinutes && p.stage !== 'verifying') MO.message += ` Go limit: ${p.goTimeoutMinutes} min per step.`;
  if (p.base) MO.message += ` Base ${p.base.slice(0, 12)}.`;
  renderMergeOrder();
}

function mergeOrderSummary(result, total) {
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
  MO.open = true;
  const snapshot = S.pendingSnapshot || S.snap;
  const scope = mergeOrderScope(snapshot);
  if (MO.run?.running || MO.settling) return;
  const blocker = mergeOrderBlocker(scope);
  if (blocker) { MO.message = ''; renderMergeOrder(); return; }
  const group = scope.selected;
  clearMergeOrder();
  const members = new Map(group.prs.map(p => [p.key, mergeOrderMember(p)]));
  const run = { id: crypto.randomUUID(), filter: mergeOrderFilter(), repo: group.repo, target: group.target,
    identity: members.values().next().value, base: [...members.values()].find(member => member.base)?.base,
    members, running: true };
  run.targetRead = { sequence: mergeOrderRefRead(snapshot, run, run.target).sequence, head: null };
  for (const member of members.values()) {
    if (!member.fork && member.source)
      member.sourceRead = { sequence: mergeOrderRefRead(snapshot, run, `refs/heads/${member.source}`).sequence, head: null };
  }
  MO.run = run;
  MO.message = 'Starting merge-order analysis…';
  renderMergeOrder();
  $('#mergeOrderStop').focus();
  renderRows(true);
  try {
    const result = await rpc('analyzeMergeOrder', {
      runId: run.id, lane: S.lane, scope: S.scope, query: S.q, repo: S.repo, keys: group.prs.map(p => p.key),
    });
    if (MO.run !== run || result.runId !== run.id) return;
    run.running = false;
    if (result.status === 'complete') {
      if (typeof result.base !== 'string' || !/^[a-f0-9]{40}$/i.test(result.base)) {
        invalidateMergeOrder({ reason: 'The analysis did not report a verified target commit.' });
        return;
      }
      run.verifiedBase = result.base.toLowerCase();
    }
    const issue = mergeOrderFreshness(S.pendingSnapshot || S.snap, run);
    if (issue && (!issue.unavailable || result.status === 'complete')) {
      invalidateMergeOrder(issue);
      return;
    }
    MO.result = result;
    if (result.status === 'complete')
      result.order.forEach((k, i) => mergeOrderRanks.set(k, i + 1));
    MO.message = result.status === 'complete' ? mergeOrderSummary(result, group.prs.length) : result.detail;
    renderRows(true);
  } catch (e) {
    if (MO.run === run) MO.message = e.message || String(e);
  } finally {
    const restoreFocus = document.activeElement === $('#mergeOrderStop');
    run.running = false;
    MO.settling = false;
    renderMergeOrder();
    if (restoreFocus && MO.open && S.lane === 'needsHuman') (MO.run ? $('#mergeOrderClear') : $('#mergeOrderToggle')).focus();
  }
}

function wireMergeOrder() {
  const toggle = $('#mergeOrderToggle');
  toggle.addEventListener('click', () => void startMergeOrder());
  $('#mergeOrderStop').addEventListener('click', () => {
    clearMergeOrder('Cancelled. No ranks applied.');
    renderRows(true);
    toggle.focus();
  });
  $('#mergeOrderClear').addEventListener('click', () => {
    clearMergeOrder('Merge order cleared.');
    renderRows(true);
    toggle.focus();
  });
}
