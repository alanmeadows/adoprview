'use strict';

const mergeOrderRanks = new Map();
const MO = { open: false, run: null, settling: false, result: null, message: '', ranksApplied: false };
const MERGE_ORDER_LIMIT = 12;

function mergeOrderGroups(snapshot = S.pendingSnapshot || S.snap) {
  const groups = new Map();
  if (S.lane !== 'needsHuman') return groups;
  for (const p of baseVisible(snapshot)) {
    if (p.lane !== 'needsHuman' || !p.isActive || p.isDraft || p.isHidden || p.error ||
        !p.projectId || !p.repoId || !p.targetRef?.startsWith('refs/heads/')) continue;
    const key = JSON.stringify([p.org.toLowerCase(), p.projectId.toLowerCase(), p.repoId.toLowerCase(), p.targetRef]);
    if (!groups.has(key)) groups.set(key, { label: `${p.repo} → ${p.targetBranch} (${p.org} / ${p.project})`, prs: [] });
    groups.get(key).prs.push(p);
  }
  return groups;
}

function mergeOrderFilter() { return JSON.stringify([S.lane, S.scope, S.q, S.repo]); }
function mergeOrderImageId() { return $('#mergeOrderImage').value.trim(); }
function mergeOrderSignature(group) {
  return JSON.stringify((group?.prs || []).map(p => [p.key, p.sourceBranch, p.targetRef,
    p.mergeOrderSourceCommit, p.currentTargetCommit, p.mergeOrderIteration, p.mergeStrategy])
    .sort((a, b) => a[0].localeCompare(b[0])));
}

function mergeOrderObserve(snapshot) {
  if (!MO.run) return;
  const changedFilter = mergeOrderFilter() !== MO.run.filter;
  if (changedFilter || snapshot.error || mergeOrderSignature(mergeOrderGroups(snapshot).get(MO.run.group)) !== MO.run.signature) {
    clearMergeOrder(changedFilter ? 'The view filters changed.' : 'The visible group or a pinned revision changed.');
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
  const groups = mergeOrderGroups();
  const groupSelect = $('#mergeOrderGroup'), previous = groupSelect.value;
  const options = [...groups].map(([key, group]) =>
    `<option value="${esc(key)}">${esc(group.label)} · ${group.prs.length} eligible PRs</option>`).join('');
  if (groupSelect.dataset.options !== options) {
    groupSelect.innerHTML = options || '<option value="">No eligible PRs</option>';
    groupSelect.dataset.options = options;
    if (groups.has(previous)) groupSelect.value = previous;
  }
  const busy = !!MO.run?.running;
  const opt = $('#mergeOrderOptIn'), image = $('#mergeOrderImage');
  const selected = groups.get(groupSelect.value);
  for (const field of [groupSelect, opt, image, $('#mergeOrderStrategy')]) field.disabled = busy || MO.settling;
  $('#mergeOrderStart').disabled = busy || MO.settling || !selected || selected.prs.length > MERGE_ORDER_LIMIT ||
    !opt.checked || !/^sha256:[0-9a-f]{64}$/.test(mergeOrderImageId());
  $('#mergeOrderStart').hidden = busy;
  $('#mergeOrderStop').hidden = !busy;
  $('#mergeOrderClear').disabled = busy || !MO.run;
  const scope = [S.scope === 'mine' ? 'Mine' : S.scope === 'watched' ? 'Mine + watched' : 'All authors',
    S.repo || 'All repositories', S.q.trim() && `Search: ${S.q.trim()}`].filter(Boolean);
  $('#mergeOrderScope').textContent = `Scope: ${scope.join(' · ')}`;
  const status = $('#mergeOrderStatus');
  const receipt = mergeOrderRanks.size ? (MO.ranksApplied ? 'Showing verified merge order. ' : 'Verified, waiting to update the table. ') : '';
  const message = (receipt + MO.message) || (selected?.prs.length > MERGE_ORDER_LIMIT ? `Narrow the filters to at most ${MERGE_ORDER_LIMIT} eligible PRs.` :
    'Verifies the target baseline, then each cumulative merge. The tool only suggests an order.');
  if (status.textContent !== message) status.textContent = message;
  const reasons = $('#mergeOrderReasons');
  reasons.hidden = !MO.result?.rows?.length;
  if (MO.result && reasons.dataset.run !== MO.result.runId) {
    reasons.dataset.run = MO.result.runId;
    const group = groups.get(MO.run?.group);
    const members = new Map((group?.prs || []).map(p => [p.key, p.id]));
    const rows = [...MO.result.rows].sort((a, b) => (mergeOrderRanks.get(a.key) || Infinity) - (mergeOrderRanks.get(b.key) || Infinity));
    $('#mergeOrderReasonList').innerHTML = rows.map(r => {
      const strategy = r.strategy && `${r.assumed ? 'assumed ' : ''}${r.strategy === 'noFastForward' ? 'no-fast-forward' : r.strategy}`;
      const rank = mergeOrderRanks.get(r.key);
      return `<li><b>!${esc(members.get(r.key) ?? r.key)}</b> ${rank ? `· Merge order #${rank} ` : ''}— ${esc(r.detail)}${strategy ? ` (${esc(strategy)})` : ''}</li>`;
    }).join('');
  }
}

function mergeOrderProgress(p) {
  if (!MO.run?.running || MO.run.id !== p.runId || !MO.open) return;
  MO.message = ({
    pinning: 'Pinning target and PR revisions…', fetching: 'Reading the pinned target into isolated Git…',
    baseline: 'Checking the target baseline with Go vet…', planning: 'Planning candidate order…',
    trial: `Checking cumulative step ${p.verified + 1} of ${p.total} · trial ${p.trials}…`,
    verifying: `Rechecking pinned PR and target revisions · ${p.verified} initially verified…`,
  })[p.stage] || 'Analysis in progress…';
  if (p.base) MO.message += ` Base ${p.base.slice(0, 12)}.`;
  renderMergeOrder();
}

async function startMergeOrder() {
  const snapshot = S.pendingSnapshot || S.snap;
  const key = $('#mergeOrderGroup').value;
  const group = mergeOrderGroups(snapshot).get(key);
  if ($('#mergeOrderStart').disabled || !group) return;
  clearMergeOrder();
  const run = { id: crypto.randomUUID(), group: key, filter: mergeOrderFilter(), signature: mergeOrderSignature(group),
    image: mergeOrderImageId(), running: true };
  MO.run = run;
  MO.message = 'Starting isolated analysis…';
  const allowValidation = $('#mergeOrderOptIn').checked;
  $('#mergeOrderOptIn').checked = false;
  renderMergeOrder();
  $('#mergeOrderStop').focus();
  renderRows(true);
  try {
    const result = await rpc('analyzeMergeOrder', {
      runId: run.id, lane: S.lane, scope: S.scope, query: S.q, repo: S.repo, keys: group.prs.map(p => p.key),
      strategy: $('#mergeOrderStrategy').value, image: run.image, allowValidation,
    });
    mergeOrderObserve(S.pendingSnapshot || S.snap);
    if (MO.run !== run || result.runId !== run.id) return;
    MO.result = result;
    if (result.status === 'complete')
      result.order.forEach((k, i) => mergeOrderRanks.set(k, i + 1));
    const planner = ({ copilot: 'Copilot proposal', fallback: 'Deterministic fallback' })[result.planner];
    const total = group.prs.length;
    MO.message = result.status === 'complete'
      ? `${mergeOrderRanks.size} of ${total} verified in this order · ${total - mergeOrderRanks.size} unranked · ${group.label}${planner ? ` · ${planner}` : ''}. ${result.detail}`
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
  toggle.addEventListener('click', () => {
    MO.open = !MO.open;
    renderMergeOrder();
    if (MO.open) $('#mergeOrderGroup').focus();
  });
  $('#mergeOrderOptIn').addEventListener('input', renderMergeOrder);
  $('#mergeOrderImage').addEventListener('input', () => {
    if (MO.run && mergeOrderImageId() !== MO.run.image) {
      clearMergeOrder('The validator image changed. Run analysis again to verify the order.');
      renderRows(true);
    } else renderMergeOrder();
  });
  for (const id of ['mergeOrderGroup', 'mergeOrderStrategy'])
    $(`#${id}`).addEventListener('change', () => { clearMergeOrder(); renderRows(true); });
  $('#mergeOrderStart').addEventListener('click', () => void startMergeOrder());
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
