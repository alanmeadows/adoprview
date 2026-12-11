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
      label: `${p.repo} (${p.org} / ${p.project})`, target, prs: [], total: 0, nonDefault: 0, skipped: 0,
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
    s?.fixBackend, s?.fixBackend === 'wsl' ? s.wslDistro : null]);
}
function mergeOrderSignature(group) {
  return JSON.stringify([group?.target, (group?.prs || []).map(p => [p.key, p.sourceBranch, p.targetRef,
    p.mergeOrderSourceCommit, p.currentTargetCommit, p.mergeOrderIteration, p.mergeStrategy])
    .sort((a, b) => a[0].localeCompare(b[0]))]);
}

function mergeOrderObserve(snapshot) {
  if (!MO.run) return;
  const changedFilter = mergeOrderFilter() !== MO.run.filter;
  if (changedFilter || snapshot.error || mergeOrderSignature(mergeOrderScope(snapshot).selected) !== MO.run.signature) {
    clearMergeOrder(changedFilter ? 'The view filters or analysis settings changed.' : 'The selected repository, default branch, or a pinned revision changed.');
    if (S.lane !== 'needsHuman') MO.open = false;
    S.rowsPending = true;
    requestAnimationFrame(flushRowUpdates);
  }
}

function clearMergeOrder(reason = '') {
  const old = MO.run;
  const hadRanks = mergeOrderRanks.size > 0;
  MO.run = null;
  MO.result = null;
  MO.ranksApplied = false;
  mergeOrderRanks.clear();
  // Remove stale labels without replacing any actionable row controls.
  document.querySelectorAll('#rows [data-merge-rank]').forEach(el => el.remove());
  $('#mergeOrderReasons').open = false;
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
  const rank = S.lane === 'needsHuman' && mergeOrderRanks.get(key);
  return rank ? `<span class="merge-order-rank" data-merge-rank>Merge order #${rank}</span>` : '';
}

function mergeOrderTableStatus() {
  if (!mergeOrderRanks.size) return 'Row order stays fixed until Refresh (R)';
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
  const receipt = mergeOrderRanks.size ? (MO.ranksApplied ? 'Showing verified merge order. ' : 'Verified, waiting to update the table. ') : '';
  const message = (receipt + MO.message) || mergeOrderBlocker(scope);
  if (status.textContent !== message) status.textContent = message;
  const reasons = $('#mergeOrderReasons');
  reasons.hidden = !MO.result?.rows?.length;
  if (MO.result && reasons.dataset.run !== MO.result.runId) {
    reasons.dataset.run = MO.result.runId;
    const members = new Map((selected?.prs || []).map(p => [p.key, p.id]));
    const rows = [...MO.result.rows].sort((a, b) => (mergeOrderRanks.get(a.key) || Infinity) - (mergeOrderRanks.get(b.key) || Infinity));
    $('#mergeOrderReasonList').innerHTML = rows.map(r => {
      const strategy = r.strategy && `${r.assumed ? 'assumed ' : ''}${r.strategy === 'noFastForward' ? 'no-fast-forward' : r.strategy}`;
      const rank = mergeOrderRanks.get(r.key);
      return `<li><b>!${esc(members.get(r.key) ?? r.key)}</b> ${rank ? `· Merge order #${rank} ` : ''}— ${esc(r.detail)}${strategy ? ` (${esc(strategy)})` : ''}</li>`;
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
    trial: `Checking cumulative step ${p.verified + 1} of ${p.total} · trial ${p.trials}…`,
    verifying: `Rechecking pinned PR and target revisions · ${p.verified} initially verified…`,
  })[p.stage] || 'Analysis in progress…';
  if (p.base) MO.message += ` Base ${p.base.slice(0, 12)}.`;
  renderMergeOrder();
}

async function startMergeOrder() {
  MO.open = true;
  const scope = mergeOrderScope();
  if (MO.run?.running || MO.settling) return;
  const blocker = mergeOrderBlocker(scope);
  if (blocker) { MO.message = ''; renderMergeOrder(); return; }
  const group = scope.selected;
  clearMergeOrder();
  const run = { id: crypto.randomUUID(), filter: mergeOrderFilter(), signature: mergeOrderSignature(group), running: true };
  MO.run = run;
  MO.message = 'Starting merge-order analysis…';
  renderMergeOrder();
  $('#mergeOrderStop').focus();
  renderRows(true);
  try {
    const result = await rpc('analyzeMergeOrder', {
      runId: run.id, lane: S.lane, scope: S.scope, query: S.q, repo: S.repo, keys: group.prs.map(p => p.key),
    });
    mergeOrderObserve(S.pendingSnapshot || S.snap);
    if (MO.run !== run || result.runId !== run.id) return;
    MO.result = result;
    if (result.status === 'complete')
      result.order.forEach((k, i) => mergeOrderRanks.set(k, i + 1));
    const planner = ({ copilot: 'Copilot proposal', fallback: 'Deterministic fallback' })[result.planner];
    const total = group.prs.length;
    MO.message = result.status === 'complete'
      ? `${mergeOrderRanks.size} of ${total} verified in this order · ${total - mergeOrderRanks.size} unranked${planner ? ` · ${planner}` : ''}. ${result.detail}`
      : result.detail;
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
