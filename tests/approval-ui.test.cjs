const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '..', 'src', 'AdoPrView', 'wwwroot', 'app.js'), 'utf8');
const themeSource = fs.readFileSync(path.join(__dirname, '..', 'src', 'AdoPrView', 'wwwroot', 'theme.js'), 'utf8');
const investigationSource = fs.readFileSync(path.join(__dirname, '..', 'src', 'AdoPrView', 'wwwroot', 'investigation.js'), 'utf8');
const diagramSource = fs.readFileSync(path.join(__dirname, '..', 'src', 'AdoPrView', 'wwwroot', 'explain-diagrams.js'), 'utf8');
const mergeOrderSource = fs.readFileSync(path.join(__dirname, '..', 'src', 'AdoPrView', 'wwwroot', 'merge-order.js'), 'utf8');

function setup(search = '?mock=1', native = false) {
  const elements = new Map();
  const element = () => ({
    innerHTML: '', textContent: '', dataset: {}, scrollTop: 0, children: [],
    classList: { toggle() {} }, addEventListener() {}, querySelectorAll: () => [],
    insertAdjacentHTML(_, html) { this.innerHTML += html; },
    showModal() { this.open = true; }, close() { this.open = false; },
    appendChild(child) { this.children.push(child); }, remove() { this.removed = true; },
    setAttribute() {},
  });
  const document = {
    documentElement: { dataset: {} },
    querySelector(selector) {
      if (!elements.has(selector)) elements.set(selector, element());
      return elements.get(selector);
    },
    createElement: element, addEventListener() {}, querySelectorAll: () => [],
    body: { insertAdjacentHTML() {} },
  };
  const dialogs = [];
  const sent = [];
  const window = { MockHost: { rpc: () => new Promise(() => {}) }, addEventListener() {}, getSelection: () => '',
    confirm: text => { dialogs.push(text); return true; } };
  if (native) window.chrome = { webview: { postMessage: text => sent.push(text === 'ready' ? text : JSON.parse(text)), addEventListener() {} } };
  const location = { href: 'https://app.local/index.html' + search, search };
  const context = vm.createContext({
    window, document, URL, URLSearchParams, location,
    history: { replaceState(_, __, url) { location.href = url.href; location.search = url.search; } },
    console, crypto: require('node:crypto').webcrypto, setTimeout() {}, setInterval() {}, queueMicrotask, confirm: text => window.confirm(text),
  });
  vm.runInContext(themeSource, context);
  context.AppTheme = window.AppTheme;
  vm.runInContext(investigationSource, context);
  vm.runInContext(diagramSource, context);
  vm.runInContext(mergeOrderSource, context);
  vm.runInContext(source.replace(/^boot\(\)\.catch.*$/m, '') + '\nglobalThis.hooks = { S, onHostMessage, onAction, actionButtons, renderDetail, setSnapshot, flushRowUpdates, renderHeader, renderRows, undoHide, baseVisible, updateCopilotRun, renderRunShelf, runForPr, runActive, onDrawerAction, loadApprovalSettings, renderDrawer, renderExplanation, updateExplanation, explanationBody, renderVideo, updateVideo, videoContent, openSpeechSetup, onSpeechAction, closeSpeechSetup, changeTheme, applySavedTheme, loadLog, logKey };', context);
  const { hooks } = context;
  const pr = {
    key: 'repo:123', id: 123, repo: 'sample-service', title: 'Offline PR',
    org: 'contoso', project: 'Sample', approval: { title: 'Request approval via Sample approval for only this PR' },
    isMine: true, lane: 'needsHuman', humanActions: ['pop', 'autocomplete'], gates: {},
  };
  hooks.S.settings = { repos: [{}], hidden: [], whitelist: [], autoComplete: { mergeStrategy: 'squash' }, refreshSeconds: 120, mergeCheckMinutes: 10 };
  elements.set('#completedHistoryLimit', { value: '100' });
  elements.set('#mergeOrderRunSize', { value: '12' });
  elements.set('#mergeOrderGoTimeoutMinutes', { value: '15' });
  hooks.S.settings.videoSpeech = { voice: 'offline-voice' };
  hooks.S.snap = { prs: [pr], lastRefresh: new Date().toISOString(), approvalProvider: { name: 'Sample approval' } };
  return { hooks, pr, window, elements, dialogs, document, context, element, sent };
}

test('update banner survives declining Upgrade and stays dismissed after explicit Dismiss', () => {
  const { hooks, window, context, dialogs } = setup();
  window.confirm = text => { dialogs.push(text); return false; };
  window.MockHost.rpc = () => assert.fail('Declined upgrade must not call the host');
  vm.runInContext("setUpdate({ available: true, canInstall: true, latest: '2.0', current: '1.0' })", context);
  const banner = hooks.S.updateToast;
  banner.children[0].onclick();
  assert.equal(dialogs.length, 1);
  assert.ok(!banner.removed);
  assert.equal(hooks.S.updateBusy, false);
  vm.runInContext('setUpdate(S.update)', context);
  assert.equal(hooks.S.updateToast, banner);
  banner.children[1].onclick();
  assert.equal(banner.removed, true);
  vm.runInContext('setUpdate(S.update)', context);
  assert.equal(hooks.S.updateToast, banner);
  assert.equal(banner.removed, true);
});

test('update banner survives a rejected download and Upgrade can retry', async () => {
  const { hooks, window, context, elements } = setup();
  let installs = 0;
  window.MockHost.rpc = async method => {
    assert.equal(method, 'installUpdate');
    installs++;
    throw Error('Synthetic download rejected');
  };
  vm.runInContext("setUpdate({ available: true, canInstall: true, latest: '2.0', current: '1.0' })", context);
  const banner = hooks.S.updateToast;
  for (let attempt = 1; attempt <= 2; attempt++) {
    banner.children[0].onclick();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(installs, attempt);
    assert.ok(!banner.removed);
    assert.equal(hooks.S.updateBusy, false);
    assert.match(elements.get('#toasts').children.at(-1).innerHTML, /Synthetic download rejected/);
  }
});

test('update banner survives Upgrade while an update operation is busy', () => {
  for (const busy of ['check', 'install']) {
    const { hooks, window, context, dialogs } = setup();
    window.MockHost.rpc = () => assert.fail('Busy upgrade must not call the host');
    vm.runInContext("setUpdate({ available: true, canInstall: true, latest: '2.0', current: '1.0' })", context);
    const banner = hooks.S.updateToast;
    hooks.S.updateBusy = busy;
    banner.children[0].onclick();
    assert.ok(!banner.removed);
    assert.equal(hooks.S.updateBusy, busy);
    assert.equal(dialogs.length, 0);
  }
});

test('View release and ordinary toast actions still dismiss their notifications', () => {
  const { hooks, window, context } = setup();
  const calls = [];
  window.MockHost.rpc = async (method, params) => { calls.push({ method, ...params }); };
  vm.runInContext("setUpdate({ available: true, canInstall: false, latest: '2.0', current: '1.0', releaseUrl: 'https://example.com/release' })", context);
  const banner = hooks.S.updateToast;
  banner.children[0].onclick();
  assert.equal(banner.removed, true);
  assert.deepEqual(calls, [{ method: 'openUrl', url: 'https://example.com/release' }]);
  const ordinary = vm.runInContext("toast('Synthetic action', 'info', { label: 'Act', run: () => { S.testToastAction = true; } })", context);
  ordinary.children[0].onclick();
  assert.equal(hooks.S.testToastAction, true);
  assert.equal(ordinary.removed, true);
});

test('expanded AI tools precede full diagnostics, Fix has one stable home, and approvals lead without hiding outstanding votes', () => {
  const { hooks, pr } = setup();
  pr.failedBuilds = [{ name: 'Failed synthetic build', tasks: [] }];
  pr.reviewers = [
    { name: 'Required no vote', vote: 0, isRequired: true },
    { name: 'Optional approved', vote: 10, isRequired: false },
    { name: 'Required rejected', vote: -10, isRequired: true },
    { name: 'Required approved group', vote: 10, isRequired: true, isContainer: true },
    { name: 'Suggestions', vote: 5, isRequired: false },
    { name: 'Waiting', vote: -5, isRequired: false },
    { name: 'Second optional approved', vote: 10, isRequired: false },
  ];
  for (const status of [null, 'running', 'completed', 'needs-attention']) {
    hooks.S.runs.clear();
    if (status) hooks.S.runs.set('one-run', { ...pr, runId: 'one-run', status, output: 'Synthetic output', mayBeRunning: status === 'running' });
    const html = hooks.renderDetail(pr);
    const order = ['Status</h3>', 'PR assistance</span>', 'Alternate output: short video', 'class="full stack fix-home"', 'Failed synthetic build', '>Description</h3>'];
    assert.ok(order.every((text, i) => html.includes(text) && (!i || html.indexOf(text) > html.indexOf(order[i - 1]))), status);
    assert.equal((html.match(/data-act="triage"/g) || []).length, 1);
    assert.equal((html.match(/class="small run-scope"/g) || []).length, 1);
    const reviewers = html.slice(html.indexOf('class="card reviewers"'));
    const names = ['Required approved group', 'Optional approved', 'Second optional approved', 'Suggestions', 'Required rejected', 'Waiting', 'Required no vote'];
    assert.ok(names.every((name, i) => !i || reviewers.indexOf(name) > reviewers.indexOf(names[i - 1])));
    assert.match(reviewers, /1 rejected · 1 waiting for author · 1 no vote/);
    assert.doesNotMatch(reviewers, /merge blockers/i);
  }
});

test('optional pipelines stay secondary to required failures and retain inspectable diagnostics', async () => {
  const { hooks, pr, window } = setup();
  pr.approval = null;
  pr.failedBuilds = [
    { buildId: 2, evaluationId: 'optional', name: 'Optional CI', isBlocking: false,
      tasks: [{ name: 'Optional task', issues: ['Optional issue'], logId: 22 }] },
    { buildId: 3, evaluationId: 'unknown', name: 'Legacy CI', tasks: [] },
    { buildId: 1, evaluationId: 'required', name: 'Required CI', isBlocking: true,
      tasks: [{ name: 'Required task', issues: ['Required issue'], logId: 11 }] },
  ];
  const reads = [];
  window.MockHost.rpc = async (method, params) => { reads.push({ method, ...params }); return 'Synthetic log'; };
  const html = hooks.renderDetail(pr);
  await new Promise(resolve => setImmediate(resolve));
  assert.match(html, /class="card optional-build".*Optional failed build \(not a merge blocker\) · Optional CI/s);
  assert.match(html, /data-eval="optional"/);
  assert.match(html, /Optional task/);
  assert.match(html, /Optional issue/);
  assert.match(html, /data-build="2" data-logid="22"/);
  assert.match(html, /requiredness unknown/);
  assert.ok(html.indexOf('Required CI') < html.indexOf('Optional CI'));
  assert.ok(html.indexOf('Required CI') < html.indexOf('Legacy CI'));
  assert.doesNotMatch(html, /Failed gate · Optional CI/);
  assert.deepEqual(reads.filter(r => r.method === 'logTail').map(r => r.buildId), [1]);
  pr.failedBuilds = pr.failedBuilds.filter(f => f.isBlocking === false);
  const optionalOnly = hooks.renderDetail(pr);
  assert.doesNotMatch(optionalOnly, /class="card failed"|Failed gate/);
  assert.match(optionalOnly, /Optional failed build/);
  assert.deepEqual(Array.from(pr.humanActions), ['pop', 'autocomplete']);
});

test('native Fix delivery is acknowledged even when rendering rejects data; only native sequenced events get acknowledgements', () => {
  const { hooks, sent } = setup('', true);
  hooks.onHostMessage({ event: 'copilotRun', data: null, deliveryId: 41 });
  assert.equal(sent.at(-1).method, 'copilotRunAck');
  assert.equal(sent.at(-1).params.deliveryId, 41);
  const count = sent.length;
  hooks.onHostMessage({ event: 'copilotRun', data: null });
  assert.equal(sent.length, count);
});

test('a delayed pre-navigation Fix snapshot cannot overwrite newer initial output or terminal state', () => {
  const { hooks, pr } = setup();
  const current = { key: pr.key, runId: 'same-run', status: 'running', output: 'new output', outputOffset: 200 };
  hooks.updateCopilotRun(current);
  hooks.updateCopilotRun({ ...current, output: 'old output', outputOffset: 100 });
  assert.equal(hooks.S.runs.get(current.runId).output, 'new output');
  hooks.updateCopilotRun({ ...current, status: 'cancelled', mayBeRunning: false });
  hooks.updateCopilotRun(current);
  assert.equal(hooks.S.runs.get(current.runId).status, 'cancelled');
  const removed = { ...current, status: 'completed', worktreeStatus: 'removed-clean', revision: 12 };
  hooks.updateCopilotRun(removed);
  hooks.updateCopilotRun({ ...removed, worktreeStatus: 'retained-changes', revision: 11 });
  assert.equal(hooks.S.runs.get(current.runId).worktreeStatus, 'removed-clean');
  hooks.updateCopilotRun({ ...removed, error: 'newer cleanup diagnostic', revision: 13 });
  assert.equal(hooks.S.runs.get(current.runId).error, 'newer cleanup diagnostic');
});

test('whole native init cannot replace a newer received or queued snapshot and run state', async () => {
  for (const queued of [false, true]) {
    const { hooks, pr, sent, window, context } = setup('', true);
    const booted = vm.runInContext('wire = () => {}; boot()', context);
    const init = sent.find(message => message.method === 'init');
    const current = { key: pr.key, runId: 'same-run', status: 'completed', output: 'latest', outputOffset: 200,
      revision: 12, worktreeStatus: 'removed-clean' };
    hooks.updateCopilotRun(current);
    hooks.S.pointerInRows = queued;
    hooks.onHostMessage({ event: 'snapshot', data: { ...hooks.S.snap, revision: 12, orderRevision: 3,
      prs: [{ ...pr, title: 'new authoritative title' }] } });
    hooks.onHostMessage({ id: init.id, result: { settings: hooks.S.settings,
      snapshot: { ...hooks.S.snap, revision: 11, orderRevision: 2, prs: [{ ...pr, title: 'old init title' }] },
      runs: [{ ...current, revision: 11, worktreeStatus: 'retained-changes' }] } });
    await booted;
    assert.equal((hooks.S.pendingSnapshot || hooks.S.snap).prs[0].title, 'new authoritative title');
    assert.equal(hooks.S.runs.get(current.runId).worktreeStatus, 'removed-clean');
    assert.equal(window.__ready, true);
    hooks.S.pointerInRows = false;
    hooks.flushRowUpdates();
    assert.equal(hooks.S.snap.prs[0].title, 'new authoritative title');
    assert.equal(hooks.S.orderRevision, 3);
  }
});

test('Fix drawer saves additional instructions independently without changing captured running sessions', async () => {
  const { hooks, window, elements } = setup();
  hooks.S.settings.triageInstructions = 'CUSTOM ASK';
  hooks.S.settings.additionalTriageInstructions = '  MORE\r\nfinal\n';
  hooks.S.settings.futureSetting = 'KEEP';
  const existing = { key: 'repo:123', runId: 'captured', status: 'running', output: 'retained' };
  hooks.S.runs.set(existing.runId, existing);
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /Custom Ask \(override\)/);
  assert.match(elements.get('#drawerBody').innerHTML, /Additional instructions \(append\)/);
  for (const id of ['refreshSeconds', 'mergeCheckMinutes', 'triageInstructions', 'additionalTriageInstructions',
    'wslDistro', 'mergeStrategy', 'notifications', 'sound', 'deleteSourceBranch', 'transitionWorkItems'])
    elements.set('#' + id, { value: '', checked: false });
  elements.get('#triageInstructions').value = 'CUSTOM ASK';
  elements.get('#additionalTriageInstructions').value = '  UPDATED\r\nfinal\n';
  const calls = [];
  window.MockHost.rpc = async (method, p) => {
    calls.push({ method, settings: { ...p.settings } });
    return p.settings;
  };
  await hooks.onDrawerAction('save', {});
  assert.equal(calls.length, 1);
  assert.equal(calls[0].method, 'saveSettings');
  assert.equal(calls[0].settings.triageInstructions, 'CUSTOM ASK');
  assert.equal(calls[0].settings.additionalTriageInstructions, '  UPDATED\r\nfinal\n');
  assert.equal(calls[0].settings.futureSetting, 'KEEP');
  assert.equal(hooks.S.runs.get(existing.runId), existing);
});

test('Fix backend settings preserve both checkouts and label each captured run host', async () => {
  const { hooks, pr, window, elements, document } = setup();
  hooks.S.settings.repos = [{ org: 'contoso', project: 'Sample', repo: 'sample-service' }];
  hooks.S.settings.wslDistro = 'Legacy-Ubuntu';
  hooks.S.settings.wslRepoDirectories = { 'contoso/sample/sample-service': '/legacy/source' };
  hooks.S.settings.nativeRepoDirectories = { 'contoso/sample/sample-service': 'C:\\repos\\sample-service' };
  hooks.renderDrawer();
  const drawer = elements.get('#drawerBody').innerHTML;
  assert.match(drawer, /Copilot Fix/);
  assert.match(drawer, /Windows \(default\)/);
  assert.match(drawer, /WSL \(opt in\)/);
  assert.match(drawer, /data-native-repo="contoso\/sample\/sample-service"/);
  assert.match(drawer, /C:\\repos\\sample-service/);
  assert.match(drawer, /Ask and focused reviews always use Windows independently/);
  assert.match(drawer, /id="wslDistro"/);
  assert.match(drawer, /data-wsl-repo/);
  assert.match(drawer, /aria-label="WSL checkout for contoso \/ Sample \/ sample-service"/);
  assert.doesNotMatch(drawer, /placeholder="~\/clones/);
  for (const id of ['refreshSeconds', 'mergeCheckMinutes', 'triageInstructions', 'additionalTriageInstructions',
    'mergeStrategy', 'notifications', 'sound', 'deleteSourceBranch', 'transitionWorkItems'])
    elements.set('#' + id, { value: '', checked: false });
  elements.set('#fixBackend', { value: 'windows-native' });
  elements.set('#wslDistro', { value: 'Legacy-Ubuntu' });
  elements.get('#drawerBody').querySelectorAll = selector => selector === '[data-native-repo]'
    ? [{ dataset: { nativeRepo: 'contoso/sample/sample-service' }, value: ' C:\\other\\checkout ' }] : [];
  let saved;
  window.MockHost.rpc = async (method, params) => {
    assert.equal(method, 'saveSettings'); saved = params.settings; return params.settings;
  };
  await hooks.onDrawerAction('save', {});
  assert.equal(saved.nativeRepoDirectories['contoso/sample/sample-service'], 'C:\\other\\checkout');
  assert.equal(saved.wslDistro, 'Legacy-Ubuntu');
  assert.equal(saved.wslRepoDirectories['contoso/sample/sample-service'], '/legacy/source');
  const native = { key: pr.key, runId: 'native', status: 'running', backend: 'windows-native', output: 'native log' };
  hooks.S.runs.set(native.runId, native);
  assert.match(hooks.renderDetail(pr), /Fix PR · Copilot on Windows/);
  assert.doesNotMatch(hooks.renderDetail(pr), /Legacy Copilot in WSL/);
  hooks.S.runs.clear();
  const legacy = { key: pr.key, runId: 'legacy', status: 'running', backend: 'legacy-wsl',
    distro: 'Legacy-Ubuntu', output: 'retained legacy log' };
  hooks.S.runs.set(legacy.runId, legacy);
  assert.match(hooks.renderDetail(pr), /Fix PR · Legacy Copilot in WSL/);
  assert.match(hooks.renderDetail(pr), /retained legacy log/);
  assert.equal(hooks.S.runs.get(legacy.runId), legacy);
  hooks.S.runs.clear();
  const opted = { ...legacy, runId: 'opted', backend: 'wsl' };
  hooks.S.runs.set(opted.runId, opted);
  assert.match(hooks.renderDetail(pr), /Fix PR · Copilot in WSL/);
  assert.doesNotMatch(hooks.renderDetail(pr), /Legacy Copilot in WSL/);
});

test('Ask and focused review advertise authenticated native source without mandatory checkout or Linux tools', () => {
  const { hooks, pr } = setup();
  const html = hooks.renderDetail(pr);
  assert.match(html, /Fix is a separate code-changing run/);
  assert.doesNotMatch(html, /mapped WSL Git\/Python|separate WSL code-changing/);
  const source = fs.readFileSync(path.join(__dirname, '..', 'src', 'AdoPrView', 'wwwroot', 'investigation.js'), 'utf8');
  assert.match(source, /No WSL or local checkout is needed/);
});

test('first video requires explicit Azure setup and missing az stays an actionable setup error without starting generation', async () => {
  const { hooks, pr, window, elements } = setup();
  hooks.S.settings.videoSpeech = null;
  const calls = [];
  window.MockHost.rpc = async method => { calls.push(method); throw Error('Azure CLI (az) is not available. Install Azure CLI and run az login.'); };
  await hooks.onAction('tiktokPr', {}, pr.key);
  assert.deepEqual(calls, ['listSpeechSubscriptions']);
  assert.equal(elements.get('#speechDialog').open, true);
  assert.match(elements.get('#speechBody').innerHTML, /Azure CLI \(az\) is not available/);
  assert.match(elements.get('#speechBody').innerHTML, /billed to the selected resource/);
  assert.equal(hooks.S.speechSetup.key, pr.key);
  window.MockHost.rpc = async method => { calls.push(method); return {}; };
  await hooks.closeSpeechSetup();
  assert.equal(elements.get('#speechDialog').open, false);
  assert.equal(calls.at(-1), 'cancelSpeechSetup');
});

test('Speech setup saves its verified connection but explains why an ineligible original PR cannot auto-generate', async () => {
  const { hooks, pr, window, elements } = setup();
  hooks.S.settings.videoSpeech = null;
  const calls = [];
  window.MockHost.rpc = async method => {
    calls.push(method);
    if (method === 'listSpeechSubscriptions') return [];
    if (method === 'selectSpeechResource')
      return {...hooks.S.settings, hidden:[pr.key], videoSpeech:{voice:'offline-verified-voice'}};
    throw Error('Unexpected generation');
  };
  await hooks.openSpeechSetup(pr.key);
  Object.assign(hooks.S.speechSetup, {
    resource:'offline-verified', voice:'offline-verified-voice',
    resources:[{resourceId:'offline-verified',voices:['offline-verified-voice'],compatible:true}],
  });
  await hooks.onSpeechAction('use');
  assert.equal(hooks.S.settings.videoSpeech.voice,'offline-verified-voice');
  assert.equal(calls.includes('tiktokPr'),false);
  assert.equal(elements.get('#speechDialog').open,false);
  assert.match(elements.get('#toasts').children.at(-1).innerHTML,/No video was started/);
});

test('exact Speech selection rejects incomplete fields without falling back to discovery or starting a video', async () => {
  for (const [exactId, exactVoice] of [
    ['', 'exact-voice'], [' \t ', 'exact-voice'], ['exact-resource', ''], ['exact-resource', ' \t '], ['', ''],
  ]) {
    const { hooks, pr, window, elements } = setup();
    const calls = [];
    window.MockHost.rpc = async (method, params) => {
      calls.push({ method, params });
      if (method === 'listSpeechSubscriptions') return [];
      if (method === 'selectSpeechResource') return { ...hooks.S.settings, videoSpeech: { voice: 'discovered-voice' } };
      return {};
    };
    await hooks.openSpeechSetup(pr.key);
    const settings = hooks.S.settings;
    const state = hooks.S.speechSetup;
    Object.assign(state, {
      resource: 'discovered-resource', voice: 'discovered-voice',
      resources: [{ resourceId: 'discovered-resource', voices: ['discovered-voice'], compatible: true }],
      exactId, exactVoice, exactOpen: true,
    });
    elements.set('#speechExactId', { value: exactId });
    elements.set('#speechExactVoice', { value: exactVoice });
    await hooks.onSpeechAction('exact');
    assert.deepEqual(calls.map(c => c.method), ['listSpeechSubscriptions']);
    assert.equal(hooks.S.settings, settings);
    assert.equal(hooks.S.speechSetup, state);
    assert.equal(state.busy, false);
    assert.equal(state.resource, 'discovered-resource');
    assert.equal(state.voice, 'discovered-voice');
    assert.equal(elements.get('#speechDialog').open, true);
    assert.match(elements.get('#speechBody').innerHTML, /Enter both an exact resource ID and a voice name/);
  }
});

test('exact Speech selection verifies the trimmed exact pair instead of the discovery selection', async () => {
  const { hooks, window, elements } = setup();
  const calls = [];
  const settings = { ...hooks.S.settings, videoSpeech: { voice: 'exact-voice' } };
  window.MockHost.rpc = async (method, params) => {
    calls.push({ method, params });
    if (method === 'listSpeechSubscriptions') return [];
    if (method === 'selectSpeechResource') return settings;
    throw Error('Unexpected generation');
  };
  await hooks.openSpeechSetup();
  Object.assign(hooks.S.speechSetup, { resource: 'discovered-resource', voice: 'discovered-voice' });
  elements.set('#speechExactId', { value: '  exact-resource \t' });
  elements.set('#speechExactVoice', { value: ' \t exact-voice  ' });
  await hooks.onSpeechAction('exact');
  assert.deepEqual(calls.map(c => c.method), ['listSpeechSubscriptions', 'selectSpeechResource']);
  assert.equal(calls[1].params.resourceId, 'exact-resource');
  assert.equal(calls[1].params.voice, 'exact-voice');
  assert.equal(hooks.S.settings, settings);
  assert.equal(hooks.S.speechSetup, null);
  assert.equal(elements.get('#speechDialog').open, false);
});

test('video setup surfaces dependency failure allows retry and fences cancelled setup progress/results', async () => {
  const { hooks, pr, window, elements } = setup();
  hooks.S.settings.videoSpeech = null;
  const calls = [];
  window.MockHost.rpc = async method => {
    calls.push(method); throw Error('Windows AAC dependency check failed. Install Media Feature Pack, then retry video setup.');
  };
  await hooks.openSpeechSetup(pr.key);
  assert.match(elements.get('#speechBody').innerHTML, /AAC dependency check failed.*retry/);
  let release;
  window.MockHost.rpc = method => {
    calls.push(method);
    return method === 'cancelSpeechSetup' ? Promise.resolve({}) : new Promise(resolve => { release = resolve; });
  };
  const retry = hooks.onSpeechAction('reload');
  const epoch = hooks.S.speechEpoch;
  hooks.onHostMessage({event:'speechSetupProgress',data:{epoch:epoch-1,message:'Wrong old setup'}});
  assert.doesNotMatch(elements.get('#speechBody').innerHTML, /Wrong old setup/);
  hooks.onHostMessage({event:'speechSetupProgress',data:{epoch,message:'Checking Windows H.264 and AAC encoders'}});
  assert.match(elements.get('#speechBody').innerHTML, /Checking Windows H.264 and AAC encoders/);
  await hooks.closeSpeechSetup();
  release([{id:'offline-subscription',name:'Late result'}]); await retry;
  hooks.onHostMessage({event:'speechSetupProgress',data:{epoch,message:'Late progress'}});
  assert.equal(hooks.S.speechSetup,null);
  assert.equal(elements.get('#speechDialog').open,false);
  assert.equal(calls.includes('tiktokPr'),false);
});

test('TikTok uses a separate captured-key job with duplicate prevention, honest progress and exact cancellation', async () => {
  const { hooks, pr, window } = setup();
  assert.match(hooks.renderDetail(pr), /data-act="tiktokPr"/);
  const calls = [];
  let release;
  const state = { key: pr.key, requestId: 'a'.repeat(32), sequence: 1, status: 'storyboarding',
    message: 'Reading real code', evidence: [], coverage: [], model: 'claude-opus-5.5' };
  window.MockHost.rpc = (method, p) => { calls.push({ method, p }); return new Promise(r => { release = r; }); };
  const start = hooks.onAction('tiktokPr', {}, pr.key);
  await hooks.onAction('tiktokPr', {}, pr.key);
  assert.equal(calls.length, 1);
  assert.deepEqual(Object.keys(calls[0].p), ['key']);
  assert.equal(calls[0].method, 'tiktokPr');
  release(state); await start;
  const html = hooks.renderVideo(pr.key);
  assert.match(html, /Generating\.\.\./);
  assert.match(html, /aria-busy="true"/);
  assert.doesNotMatch(html, /\d+%|ETA|<video/);
  window.MockHost.rpc = async (method, p) => {
    calls.push({ method, p }); return { ...state, sequence: 2, status: 'cancelled' };
  };
  await hooks.onAction('cancelVideo', { dataset: { requestId: state.requestId } }, pr.key);
  assert.equal(calls.at(-1).method, 'cancelVideo');
  assert.equal(calls.at(-1).p.requestId, state.requestId);
  assert.match(hooks.renderVideo(pr.key), /Retry video/);
});

test('TikTok rejects unsafe media URLs, ignores stale events and escapes the local path and evidence', () => {
  const { hooks, pr } = setup();
  const ready = { key: pr.key, requestId: 'b'.repeat(32), sequence: 8, status: 'completed', message: 'Ready',
    evidence: ['<img src=x onerror=alert(1)>'], coverage: [], model: 'claude-opus-5.5', durationSeconds: 68,
    path: 'C:\\owned\\<video>.mp4', mediaUrl: `https://pr-video.local/${'b'.repeat(32)}.mp4` };
  for (const mediaUrl of ['file:///C:/secret', 'https://evil.invalid/video.mp4', ready.mediaUrl + '?path=secret'])
    assert.throws(() => hooks.updateVideo({ ...ready, mediaUrl }), /invalid video state/);
  hooks.updateVideo(ready);
  hooks.updateVideo({ ...ready, requestId: 'a'.repeat(32), sequence: 7, status: 'rendering', mediaUrl: null });
  assert.equal(hooks.S.videos.get(pr.key).requestId, ready.requestId);
  const html = hooks.renderVideo(pr.key);
  assert.match(html, /<video controls playsinline preload="metadata"/);
  assert.match(html, /width="1280" height="720"/);
  assert.match(html, /&lt;video&gt;\.mp4/);
  assert.match(html, /&lt;img src=x onerror=alert\(1\)&gt;/);
  assert.doesNotMatch(html, /autoplay|<img src=x/);
});

test('video shelf follows current lane membership and keeps matching jobs in their rows', () => {
  for (const lane of ['blocked', 'waiting', 'needsHuman']) {
    const { hooks, pr, elements, document } = setup();
    hooks.S.lane = lane;
    hooks.S.expanded.add(pr.key);
    document.querySelector('#videoShelf').contains = () => false;
    document.querySelectorAll = selector => selector === '.pr-video' &&
      elements.get('#rows')?.innerHTML.includes(`data-video-key="${pr.key}"`)
      ? [{ dataset: { videoKey: pr.key } }] : [];
    hooks.S.videos.set(pr.key, { key: pr.key, requestId: 'lane-job', sequence: 1,
      status: 'rendering', message: 'Rendering', evidence: [], coverage: [] });
    hooks.renderRows();
    const shelf = elements.get('#videoShelf').innerHTML;
    if (lane === pr.lane) {
      assert.equal(shelf, '');
      assert.match(elements.get('#rows').innerHTML, /data-video-key="repo:123"/);
    } else {
      assert.match(shelf, /data-video-key="repo:123"/, `${lane}: filtered-out job must remain reachable`);
      assert.match(shelf, /data-act="cancelVideo" data-request-id="lane-job"\s*>/);
      assert.doesNotMatch(elements.get('#rows').innerHTML, /data-key="repo:123"/);
    }
  }
});

test('TikTok refuses hidden inactive ignored and pending-removed PRs but retains exact-job cancellation outside the table', async () => {
  for (const reason of ['hidden', 'inactive', 'ignored', 'removed']) {
    const { hooks, pr, window } = setup();
    const calls = [];
    window.MockHost.rpc = async (method, p) => {
      calls.push({ method, p });
      return { key: pr.key, requestId: p.requestId, sequence: 9, status: 'cancelled', message: 'Cancelled', evidence: [], coverage: [] };
    };
    if (reason === 'hidden') hooks.S.settings.hidden.push(pr.key);
    if (reason === 'inactive') pr.isActive = false;
    if (reason === 'ignored') { hooks.S.settings.ignoreDrafts = true; pr.isDraft = true; }
    if (reason === 'removed') hooks.S.pendingSnapshot = { prs: [] };
    assert.match(hooks.renderVideo(pr.key), /data-act="tiktokPr" disabled/);
    if (reason === 'ignored') await assert.rejects(hooks.onAction('tiktokPr', {}, pr.key), /ignored/);
    else await hooks.onAction('tiktokPr', {}, pr.key);
    assert.equal(calls.length, 0);
    await hooks.onAction('cancelVideo', { dataset: { requestId: 'captured' } }, pr.key);
    assert.equal(calls[0].p.requestId, 'captured');
  }
});

test('theme changes apply immediately, save only the theme and leave other drawer edits alone', async () => {
  const { hooks, window, document, elements, context, element } = setup();
  hooks.S.settings.theme = 'light';
  const selector = element();
  selector.value = 'dark';
  elements.set('#theme', selector);
  const draft = element();
  draft.value = 'unfinished polling edit';
  elements.set('#refreshSeconds', draft);
  let complete;
  const calls = [];
  window.MockHost.rpc = (method, p) => {
    calls.push({ method, ...p });
    return new Promise(resolve => { complete = resolve; });
  };
  const changing = hooks.changeTheme(selector);
  assert.equal(document.documentElement.dataset.theme, 'dark');
  assert.equal(selector.disabled, true);
  await hooks.changeTheme(selector);
  assert.deepEqual(calls, [{ method: 'setTheme', theme: 'dark' }]);
  assert.equal(new URL(context.location.href).searchParams.get('theme'), null, 'Unconfirmed hints must not survive reload');
  complete({ ...hooks.S.settings, theme: 'dark' });
  await changing;
  assert.equal(hooks.S.settings.theme, 'dark');
  assert.equal(new URL(context.location.href).searchParams.get('theme'), 'dark');
  assert.equal(selector.disabled, false);
  assert.equal(draft.value, 'unfinished polling edit');
});

test('failed or unconfirmed theme saves restore the confirmed palette and display an error', async () => {
  for (const invalidReply of [false, true]) {
    const { hooks, window, document, elements, element, context } = setup();
    hooks.S.settings.theme = 'dark';
    hooks.applySavedTheme();
    const selector = element();
    selector.value = 'light';
    elements.set('#theme', selector);
    window.MockHost.rpc = async () => { if (invalidReply) return null; throw Error('Offline disk is read-only'); };
    await hooks.changeTheme(selector);
    assert.equal(hooks.S.settings.theme, 'dark');
    assert.equal(document.documentElement.dataset.theme, 'dark');
    assert.equal(new URL(context.location.href).searchParams.get('theme'), 'dark');
    assert.equal(selector.value, 'dark');
    assert.equal(selector.disabled, false);
    assert.match(elements.get('#toasts').children[0].innerHTML, /Theme was not saved/);
  }
});

test('theme save restores selector focus without stealing focus from another control or a closed drawer', async () => {
  for (const outcome of ['saved', 'failed', 'moved', 'closed']) {
    const { hooks, window, document, elements, element } = setup();
    hooks.S.settings.theme = 'light';
    hooks.S.drawer = true;
    const selector = element(), another = element();
    selector.value = 'dark';
    selector.focus = () => { document.activeElement = selector; };
    Object.defineProperty(selector, 'disabled', { set(value) { if (value) document.activeElement = document.body; } });
    elements.set('#theme', selector);
    document.activeElement = selector;
    window.MockHost.rpc = async () => {
      if (outcome === 'moved') document.activeElement = another;
      if (outcome === 'closed') hooks.S.drawer = false;
      if (outcome === 'failed') throw Error('Read-only settings');
      return { ...hooks.S.settings, theme: 'dark' };
    };
    await hooks.changeTheme(selector);
    assert.equal(document.activeElement, outcome === 'moved' ? another : outcome === 'closed' ? document.body : selector);
  }
});

test('theme bootstrap defaults to Light Mode and accepts legacy github hints without a third choice', () => {
  for (const value of [undefined, 'github', 'light', 'dark', 'future-theme']) {
    const { document, window } = setup(value ? '?theme=' + value : '');
    assert.equal(document.documentElement.dataset.theme, value === 'dark' ? 'dark' : 'light');
    assert.deepEqual(Array.from(window.AppTheme.supported), ['light', 'dark']);
  }
});

test('legacy and unsupported theme settings display Light Mode without overwriting the saved value', () => {
  for (const value of [undefined, 'github', 'future-theme']) {
    const { hooks, document } = setup();
    hooks.S.settings.theme = value;
    hooks.applySavedTheme();
    assert.equal(document.documentElement.dataset.theme, 'light');
    assert.equal(hooks.S.settings.theme, value);
    hooks.renderDrawer();
    const html = document.querySelector('#drawerBody').innerHTML;
    assert.match(html, /value="light" selected>Light Mode/);
    assert.match(html, /value="dark" >Dark Mode/);
    assert.doesNotMatch(html, /value="github"/);
  }
});

test('Explain is available on expanded drafts without changing fixed row actions or starting Fix', async () => {
  const { hooks, pr, window } = setup();
  pr.isDraft = true;
  assert.match(hooks.renderDetail(pr), /data-act="explainPr"/);
  assert.doesNotMatch(hooks.actionButtons(pr), /data-act="explainPr"/);
  const calls = [];
  let resolve;
  window.MockHost.rpc = (method, p) => {
    calls.push({ method, p });
    return new Promise(r => { resolve = r; });
  };
  const pending = hooks.onAction('explainPr', {}, pr.key);
  await hooks.onAction('explainPr', {}, pr.key);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].method, 'explainPr');
  assert.deepEqual(Object.keys(calls[0].p), ['key']);
  assert.match(hooks.renderExplanation(pr.key), /video-spinner.*Requesting explanation/s);
  const state = { key: pr.key, requestId: 'one', sequence: 1, status: 'running', message: 'Reading', output: '', coverage: [], revision: null };
  resolve(state);
  await pending;
  assert.equal(hooks.S.explanations.get(pr.key).requestId, 'one');
  window.MockHost.rpc = async (method, p) => {
    assert.equal(method, 'cancelExplanation');
    assert.equal(p.key, pr.key);
    assert.equal(p.requestId, 'one');
    return { ...state, sequence: 2, status: 'cancelled' };
  };
  await hooks.onAction('cancelExplanation', { dataset: { requestId: 'one' } }, pr.key);
  assert.equal(hooks.S.explanations.get(pr.key).status, 'cancelled');
});

test('Explain hides incremental output without scrolling and ignores stale request/sequence events', () => {
  const { hooks, pr, document, element, elements } = setup();
  const nodes = Object.fromEntries(['.explain-status', '.explain-revision', '.explain-output', '.explain-coverage', '.explain-evidence', '.explain-notices',
    '[data-act="explainPr"]', '[data-act="cancelExplanation"]'].map(s => [s, element()]));
  nodes['.assistance-explanation'] = { dataset: { resultRequest: 'one' }, querySelector: () => null };
  const card = { dataset: { explainKey: pr.key }, querySelector: s => nodes[s] };
  document.querySelectorAll = s => s === '.explanation' ? [card] : [];
  const sentinel = { innerHTML: 'neighbor stays put' };
  elements.set('#rows', sentinel);
  const state = { key: pr.key, requestId: 'one', sequence: 5, status: 'running', message: 'Reading',
    output: '<script>unsafe</script>', coverage: ['Binary not inspected'], revision: { iteration: 4, sourceCommit: 'a'.repeat(40), baseCommit: 'b'.repeat(40) } };
  nodes['.explain-output'].scrollTop = 73;
  nodes['.explain-output'].scrollHeight = 400;
  nodes['.explain-output'].clientHeight = 340;
  hooks.updateExplanation({ ...state, sequence: 4, status: 'preparing' });
  assert.equal(nodes['.explain-output'].innerHTML, '');
  assert.equal(nodes['.explain-output'].hidden, true);
  assert.match(hooks.renderExplanation(pr.key), /explain-waiting small" role="status"\s*><span class="video-spinner"/);
  hooks.updateExplanation(state);
  assert.equal(nodes['.explain-output'].innerHTML, '');
  assert.equal(nodes['.explain-output'].scrollTop, 73);
  assert.doesNotMatch(hooks.renderExplanation(pr.key), /unsafe|explain-stream/);
  assert.equal(nodes['[data-act="cancelExplanation"]'].dataset.requestId, 'one');
  assert.equal(nodes['[data-act="explainPr"]'].disabled, true);
  assert.equal(sentinel.innerHTML, 'neighbor stays put');
  nodes['.assistance-explanation'].dataset.resultRequest = 'new';
  hooks.updateExplanation({ ...state, requestId: 'new', sequence: 8, status: 'completed', output: 'finished' });
  hooks.updateExplanation({ ...state, sequence: 6, output: 'late old response' });
  assert.equal(hooks.S.explanations.get(pr.key).output, 'finished');
  assert.equal(nodes['[data-act="cancelExplanation"]'].hidden, true);
  assert.equal(nodes['[data-act="explainPr"]'].disabled, false);
  assert.equal(nodes['.explain-output'].scrollTop, 73);
  assert.equal(nodes['.explain-output'].innerHTML, 'finished');
  hooks.updateExplanation({ ...state, requestId: 'new', sequence: 9, status: 'running', output: 'late active event' });
  assert.equal(hooks.S.explanations.get(pr.key).status, 'completed');
  assert.equal(nodes['.explain-output'].innerHTML, 'finished');
  assert.match(nodes['.explain-revision'].textContent, /merge base bbbbbbbbbbbb/);
});

test('Explain refuses hidden, failed and removed pending rows without sending their content', async () => {
  for (const reason of ['hidden', 'error', 'removed']) {
    const { hooks, pr, window } = setup();
    let calls = 0;
    window.MockHost.rpc = async () => { calls++; };
    if (reason === 'hidden') hooks.S.settings.hidden.push(pr.key);
    if (reason === 'error') pr.error = 'Repository unavailable';
    if (reason === 'removed') hooks.S.pendingSnapshot = { prs: [] };
    assert.match(hooks.renderExplanation(pr.key), /data-act="explainPr" disabled/);
    await hooks.onAction('explainPr', {}, pr.key);
    assert.equal(calls, 0, reason);
  }
});

test('ignored drafts disable Explain but still allow cancelling an in-flight explanation', async () => {
  const { hooks, pr, window } = setup();
  hooks.S.settings.ignoreDrafts = true;
  pr.isDraft = true;
  assert.match(hooks.renderExplanation(pr.key), /data-act="explainPr" disabled/);
  const calls = [];
  hooks.S.explanations.set(pr.key, { key: pr.key, requestId: 'one', sequence: 1, status: 'running', output: '', coverage: [] });
  window.MockHost.rpc = async (method, p) => { calls.push(method); return { key: pr.key, requestId: p.requestId, sequence: 2, status: 'cancelled' }; };
  await assert.rejects(hooks.onAction('explainPr', {}, pr.key), /Draft PRs are ignored/);
  await hooks.onAction('cancelExplanation', { dataset: { requestId: 'one' } }, pr.key);
  assert.deepEqual(calls, ['cancelExplanation']);
});

test('Explain cancellation needs the exact active request, not current PR membership', async () => {
  const { hooks, pr, window } = setup();
  const state = { key: pr.key, requestId: 'replacement', sequence: 3, status: 'running', output: '', coverage: [] };
  hooks.S.explanations.set(pr.key, state);
  hooks.S.snap.prs = [];
  const calls = [];
  window.MockHost.rpc = async (method, p) => {
    calls.push({ method, ...p });
    return { ...state, sequence: 4, status: 'cancelled' };
  };
  await hooks.onAction('cancelExplanation', { dataset: { requestId: 'obsolete' } }, pr.key);
  assert.equal(calls.length, 0);
  await hooks.onAction('cancelExplanation', { dataset: { requestId: 'replacement' } }, pr.key);
  assert.deepEqual(calls, [{ method: 'cancelExplanation', key: pr.key, requestId: 'replacement' }]);
  await hooks.onAction('cancelExplanation', { dataset: { requestId: 'replacement' } }, pr.key);
  assert.equal(calls.length, 1);
});

test('Explain sanitizes completed Markdown and hides failed/cancelled drafts with truthful retry state', () => {
  const { hooks, pr, window, context } = setup();
  let options;
  context.marked = window.marked = { parse: text => text, Renderer: class {} };
  context.DOMPurify = window.DOMPurify = { sanitize: (_, config) => { options = config; return '<p>safe</p>'; } };
  assert.equal(hooks.explanationBody({ output: '<img src="https://evil.invalid/">', status: 'completed' }), '<p>safe</p>');
  for (const tag of ['a', 'img', 'script', 'iframe', 'input', 'button', 'style', 'svg'])
    assert.ok(!options.ALLOWED_TAGS.includes(tag));
  assert.equal(options.ALLOWED_ATTR.length, 0);
  for (const [sequence, status, message] of [[10, 'failed', 'Sign in required'], [11, 'cancelled', 'Cancellation confirmed']]) {
    hooks.updateExplanation({ key: pr.key, requestId: status, sequence, status,
      message, output: 'partial <b>text</b>', coverage: ['No full diff inspected'], revision: null });
    const html = hooks.renderExplanation(pr.key);
    assert.ok(html.includes(message));
    assert.match(html, /No full diff inspected/);
    assert.doesNotMatch(html, /partial &lt;b&gt;text/);
    assert.match(html, /Retry Explain/);
    assert.match(html, /explain-waiting small" role="status" hidden/);
    assert.match(html, /<details class="explain-details">/);
    assert.doesNotMatch(html, /<details[^>]*\bopen\b/);
  }
});

test('Explain recognizes optional completed Mermaid fences without forcing diagrams or changing ordinary code', () => {
  const { hooks, window, context } = setup();
  context.marked = window.marked = require('../src/AdoPrView/wwwroot/vendor/marked.min.js');
  context.DOMPurify = window.DOMPurify = { sanitize: html => html };
  const output = 'A code-grounded flow.\n\n```mermaid\nflowchart LR\n  Reader --> Result["$& $$"]\n```\n\n```bicep\n  name: \'sample\'\n```';
  assert.equal(hooks.explanationBody({ output, status: 'running' }, true), '');
  const html = hooks.explanationBody({ output, status: 'completed' }, true);
  assert.match(html, /class="explain-diagram"/);
  assert.match(html, /Reader --&gt; Result/);
  assert.match(html, /\$&amp; \$\$/);
  assert.match(html, /<strong>Bicep<\/strong>.*<code>  name: &#39;sample&#39;/s);
  assert.equal(html, hooks.explanationBody({ output, status: 'completed' }, true), 'Placeholder HTML stays stable across rerenders');
  assert.doesNotMatch(hooks.explanationBody({ output: 'Plain prose.', status: 'completed' }, true), /explain-diagram/);
  assert.doesNotMatch(hooks.explanationBody({ output, status: 'completed' }), /class="explain-diagram"/, 'Unrelated Ask Markdown stays unchanged');
});

test('Explain diagram guard rejects unsafe configuration resources styles and oversized sources before rendering', () => {
  const { context } = setup();
  const problem = source => vm.runInContext(`explanationDiagramProblem(${JSON.stringify(source)})`, context);
  assert.equal(problem('flowchart LR\n  Reader --> Result'), '');
  assert.equal(problem('flowchart LR\n  Reader <--> Result\n  Result <-.-> Evidence'), '');
  assert.equal(problem('flowchart LR\n Class["ExplainModel"] --> Link["Native bridge"]\n Link --> Class'), '');
  assert.equal(problem('sequenceDiagram\n  Reader->>Host: Read pinned source\n  Host-->>Reader: Evidence'), '');
  assert.equal(problem('sequenceDiagram\n  Reader<<->>Host: Exchange\n  Host<<-->>Reader: Evidence'), '');
  for (const source of [
    'pie\n  "Other" : 1',
    '%%{init: {"securityLevel": "loose"}}%%\nflowchart LR\n A --> B',
    '---\nconfig:\n  securityLevel: loose\n---\nflowchart LR\n A --> B',
    'flowchart LR\n A["<img src=x onerror=alert(1)>"] --> B',
    'flowchart LR\n A <--> B["<script>alert(1)</script>"]',
    'flowchart LR\n A --> B\n click A "https://evil.invalid/"',
    'flowchart LR\n A --> B; style A fill:red',
    'flowchart LR\n A@{ img: "https://evil.invalid/x" }',
    'flowchart LR\n A --> B\n classDef bad fill:red',
    'flowchart LR\n' + 'x'.repeat(6000),
  ]) assert.ok(problem(source), source.slice(0, 80));
});

function addReviewVote(pr) {
  pr.isActive = true;
  pr.repoId = 'repository-id';
  pr.reviewers = [];
  pr.sourceBranch = 'feature';
  pr.targetBranch = 'main';
  pr.reviewVote = {
    reviewerId: 'signed-in-user', reviewerName: 'Signed-in Reviewer', vote: 0, canApprove: true,
    detail: 'Only your ordinary vote. Required reviews and PoP remain separate.',
    target: { reviewerId: 'signed-in-user', sourceCommit: 'a'.repeat(40), targetCommit: 'b'.repeat(40),
      sourceRef: 'refs/heads/feature', targetRef: 'refs/heads/main', iterationId: 4, vote: 0 },
  };
}

function approvedResult(pr) {
  return { confirmed: true, message: 'Your ordinary ADO vote is Approved. Other reviewers remain required.',
    pr: { ...pr, reviewVote: { ...pr.reviewVote, vote: 10, canApprove: false, target: { ...pr.reviewVote.target, vote: 10 } },
      reviewers: [{ name: 'Signed-in Reviewer', id: 'signed-in-user', vote: 10 }] } };
}

test('ordinary Approve submits once without confirmation and preserves provider and captured identity/revisions', async () => {
  const { hooks, pr, window, dialogs } = setup();
  addReviewVote(pr);
  assert.match(hooks.actionButtons(pr), /data-act="generateApproval"/);
  const detail = hooks.renderDetail(pr);
  assert.match(detail, /Your ADO review/);
  assert.match(detail, /data-act="approve"/);
  assert.match(detail, /data-act="generateApproval"/);
  delete pr.approval;
  assert.match(hooks.actionButtons(pr), /data-act="approve"/);
  assert.match(hooks.actionButtons(pr), /<span>Approve<\/span>/);
  window.confirm = () => { throw new Error('Ordinary approval must not open a confirmation dialog'); };
  let calls = 0;
  window.MockHost.rpc = async (method, p) => {
    calls++;
    assert.equal(method, 'approve');
    assert.equal(p.key, pr.key);
    assert.deepEqual(Object.keys(p), ['key', 'expected']);
    assert.equal(p.expected.reviewerId, 'signed-in-user');
    assert.equal(p.expected.sourceCommit, 'a'.repeat(40));
    assert.equal(p.expected.targetCommit, 'b'.repeat(40));
    assert.equal(p.expected.iterationId, 4);
    assert.equal(p.expected.vote, 0);
    return approvedResult(pr);
  };
  await hooks.onAction('approve', {}, pr.key);
  assert.equal(calls, 1);
  assert.equal(dialogs.length, 0);
  assert.equal(hooks.S.snap.prs[0].reviewVote.vote, 10);
  assert.match(hooks.actionButtons(hooks.S.snap.prs[0]), /disabled/);
});

test('ordinary approval locks row and expanded controls, suppresses duplicate clicks and retains required-review gates', async () => {
  const { hooks, pr, window, dialogs } = setup();
  addReviewVote(pr);
  delete pr.approval;
  pr.humanActions = ['reviews', 'pop'];
  pr.gates.reviews = { state: 'human', label: 'More required' };
  let resolve, calls = 0;
  window.MockHost.rpc = () => { calls++; return new Promise(r => { resolve = r; }); };
  const pending = hooks.onAction('approve', {}, pr.key);
  await hooks.onAction('approve', {}, pr.key);
  assert.equal(calls, 1);
  assert.match(hooks.actionButtons(pr), /data-act="approve"[\s\S]*?disabled aria-busy="true"/);
  assert.match(hooks.renderDetail(pr), /data-act="approve"[\s\S]*?disabled aria-busy="true"/);
  resolve(approvedResult(pr));
  await pending;
  assert.equal(hooks.S.snap.prs[0].gates.reviews.state, 'human');
  assert.deepEqual(hooks.S.snap.prs[0].humanActions, ['reviews', 'pop']);
  await hooks.onAction('approve', {}, pr.key);
  assert.equal(calls, 1);
  assert.equal(dialogs.length, 0);
  assert.match(hooks.renderDetail(hooks.S.snap.prs[0]), /Your ordinary ADO vote is Approved/);
});

test('ordinary approval never turns malformed, wrong-identity, changed-revision or failed read-back into success', async () => {
  for (const kind of ['empty', 'wrong-pr', 'wrong-user', 'changed-source', 'changed-target', 'unconfirmed', 'transport']) {
    const { hooks, pr, window, dialogs } = setup();
    addReviewVote(pr);
    let calls = 0;
    window.MockHost.rpc = async () => {
      calls++;
      if (kind === 'transport') throw new Error('<denied> Approval not confirmed; refresh before retrying.');
      if (kind === 'empty') return {};
      const result = approvedResult(pr);
      if (kind === 'wrong-pr') result.pr.key = 'other:456';
      if (kind === 'wrong-user') result.pr.reviewVote.target.reviewerId = 'someone-else';
      if (kind === 'changed-source') result.pr.reviewVote.target.sourceCommit = 'c'.repeat(40);
      if (kind === 'changed-target') result.pr.reviewVote.target.targetCommit = 'c'.repeat(40);
      if (kind === 'unconfirmed') result.confirmed = false;
      return result;
    };
    await hooks.onAction('approve', {}, pr.key);
    assert.equal(calls, 1, kind);
    assert.equal(dialogs.length, 0, kind);
    assert.equal(hooks.S.snap.prs[0].reviewVote.vote, 0, kind);
    assert.equal(hooks.S.reviewVotes.get(pr.key).kind, 'error', kind);
    assert.equal(hooks.S.busy.size, 0, kind);
    if (kind === 'transport') assert.match(hooks.renderDetail(pr), /&lt;denied&gt;/);
    else assert.match(hooks.S.reviewVotes.get(pr.key).message, /may have recorded your vote/);
  }
});

test('ordinary approval refuses inactive, hidden and pending changed-revision rows before submitting', async () => {
  for (const kind of ['inactive', 'hidden', 'pending', 'removed', 'error']) {
    const { hooks, pr, window, dialogs } = setup();
    addReviewVote(pr);
    let calls = 0;
    window.MockHost.rpc = async () => { calls++; };
    if (kind === 'inactive') pr.isActive = false;
    if (kind === 'hidden') hooks.S.settings.hidden.push(pr.key.toUpperCase());
    if (kind === 'pending') hooks.S.pendingSnapshot = { prs: [{ ...pr, reviewVote: { ...pr.reviewVote, target: { ...pr.reviewVote.target, iterationId: 5 } } }] };
    if (kind === 'removed') hooks.S.pendingSnapshot = { prs: [] };
    if (kind === 'error') pr.error = 'Could not refresh';
    await hooks.onAction('approve', {}, pr.key);
    assert.equal(calls, 0, kind);
    assert.equal(dialogs.length, 0, kind);
  }
});

test('ordinary approval supports monitored drafts without publishing', async () => {
  const { hooks, pr, window } = setup();
  addReviewVote(pr);
  pr.isDraft = true;
  const calls = [];
  window.MockHost.rpc = async method => { calls.push(method); return approvedResult(pr); };
  await hooks.onAction('approve', {}, pr.key);
  assert.deepEqual(calls, ['approve']);
  assert.equal(hooks.S.snap.prs[0].isDraft, true);
});

test('ordinary approval applies only confirmed captured PR and never overwrites newer queued revision or neighbor', async () => {
  const { hooks, pr, window } = setup();
  addReviewVote(pr);
  const neighbor = { ...pr, key: 'other:456', id: 456 };
  hooks.S.snap.prs.push(neighbor);
  let resolve;
  window.MockHost.rpc = () => new Promise(r => { resolve = r; });
  const pending = hooks.onAction('approve', {}, pr.key);
  const newer = { ...pr, reviewVote: { ...pr.reviewVote, target: { ...pr.reviewVote.target, iterationId: 5 } } };
  hooks.S.pendingSnapshot = { prs: [newer, neighbor] };
  resolve(approvedResult(pr));
  await pending;
  assert.equal(hooks.S.snap.prs[0].reviewVote.vote, 10);
  assert.equal(hooks.S.pendingSnapshot.prs[0].reviewVote.target.iterationId, 5);
  assert.equal(hooks.S.pendingSnapshot.prs[0].reviewVote.vote, 0);
  assert.equal(hooks.S.snap.prs[1], neighbor);
});

test('a later vote reset or revision change clears earlier ordinary-approval success message', async () => {
  const { hooks, pr, window } = setup();
  addReviewVote(pr);
  window.MockHost.rpc = async () => approvedResult(pr);
  await hooks.onAction('approve', {}, pr.key);
  assert.equal(hooks.S.reviewVotes.get(pr.key).kind, 'confirmed');
  hooks.setSnapshot({ ...hooks.S.snap, prs: [{ ...pr, reviewVote: { ...pr.reviewVote, target: { ...pr.reviewVote.target, iterationId: 5 } } }] });
  assert.equal(hooks.S.reviewVotes.has(pr.key), false);
  assert.equal(hooks.S.snap.prs[0].reviewVote.vote, 0);
});

test('ordinary approval keeps lane and actions in the displayed snapshot until interaction ends', async () => {
  const { hooks, pr, window, elements } = setup();
  addReviewVote(pr);
  hooks.setSnapshot(hooks.S.snap);
  hooks.S.lane = 'needsHuman';
  hooks.S.pointerInRows = true;
  const result = approvedResult(pr);
  result.pr.lane = 'waiting';
  result.pr.humanActions = [];
  window.MockHost.rpc = async () => result;
  await hooks.onAction('approve', {}, pr.key);
  assert.equal(hooks.S.snap.prs[0].lane, 'needsHuman');
  assert.equal(hooks.S.snap.prs[0].reviewVote.vote, 10);
  assert.equal(hooks.S.pendingSnapshot.prs[0].lane, 'waiting');
  await hooks.onAction('toggle', {}, pr.key);
  assert.match(elements.get('#rows').innerHTML, /data-key="repo:123"/);
  hooks.S.pointerInRows = false;
  hooks.flushRowUpdates();
  assert.equal(hooks.S.snap.prs[0].lane, 'waiting');
  assert.doesNotMatch(elements.get('#rows').innerHTML, /data-key="repo:123"/);
});

test('ignored drafts are opt-in, excluded from attention and discoverable without write actions', () => {
  const { hooks, pr, elements } = setup();
  pr.isDraft = true;
  assert.equal(hooks.baseVisible().length, 1);
  hooks.S.settings.ignoreDrafts = true;
  hooks.renderRows();
  assert.equal(hooks.baseVisible().length, 0);
  hooks.S.scope = 'drafts';
  hooks.renderHeader();
  assert.doesNotMatch(elements.get('#laneCounters').innerHTML, /<span class="n">[1-9]/);
  hooks.renderRows();
  assert.equal(hooks.baseVisible().length, 1);
  assert.match(elements.get('#rows').innerHTML, /Ignored draft/);
  assert.doesNotMatch(hooks.actionButtons(pr), /data-act="(?:autocomplete|publish|triage|pop|generateApproval)"/);
  assert.match(hooks.actionButtons(pr), /data-act="open"/);
  hooks.S.expanded.add(pr.key);
  assert.match(hooks.renderDetail(pr), /no attention notifications or automatic merge checks/);
});

test('back-to-draft pending snapshot suppresses stale row actions and lane retention', async () => {
  const { hooks, pr } = setup();
  hooks.S.settings.ignoreDrafts = true;
  hooks.S.pendingSnapshot = { prs: [{ ...pr, isDraft: true, isIgnoredDraft: true }] };
  assert.equal(hooks.baseVisible().length, 0);
  await assert.rejects(hooks.onAction('triage', {}, pr.key), /Draft PRs are ignored/);
  hooks.S.pendingSnapshot = null;
  assert.equal(hooks.baseVisible().length, 1);
});

test('existing Fix controls remain reachable when its PR is ignored', () => {
  const { hooks, pr, elements } = setup();
  hooks.S.settings.ignoreDrafts = true;
  pr.isDraft = true;
  hooks.S.runs.set('run', { key: pr.key, runId: 'run', title: pr.title, id: pr.id, repo: pr.repo,
    status: 'running', output: '', worktree: '/tmp/offline', startedAt: new Date().toISOString() });
  hooks.renderRunShelf();
  assert.match(elements.get('#runShelf').innerHTML, /Ignored draft/);
  hooks.S.expanded.add(pr.key);
  hooks.renderRunShelf();
  assert.match(elements.get('#runShelf').innerHTML, /data-act="cancelRun"/);
});

test('draft filter resets when disabled and settings Save preserves the opt-in choice', async () => {
  const { hooks, elements, window } = setup();
  hooks.S.scope = 'drafts';
  hooks.renderHeader();
  assert.equal(hooks.S.scope, 'all');
  assert.equal(elements.get('#draftFilter').hidden, true);
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /id="ignoreDrafts"/);
  for (const id of ['refreshSeconds', 'mergeCheckMinutes', 'triageInstructions', 'wslDistro', 'mergeStrategy',
    'notifications', 'ignoreDrafts', 'deleteSourceBranch', 'transitionWorkItems'])
    elements.set('#' + id, { value: '', checked: id === 'ignoreDrafts' });
  let calls = 0;
  window.MockHost.rpc = async (method, p) => {
    assert.equal(method, 'saveSettings');
    assert.equal(p.settings.ignoreDrafts, true);
    calls++;
    return p.settings;
  };
  await hooks.onDrawerAction('save', {});
  assert.equal(calls, 1);
  assert.equal(hooks.S.settings.ignoreDrafts, true);
});

test('settings expose and save independent tray notifications and chime controls in every combination', async () => {
  for (const notifications of [false, true]) for (const sound of [false, true]) {
    const { hooks, window, elements } = setup();
    Object.assign(hooks.S.settings, { notifications, sound, futureSetting: 'KEEP' });
    hooks.renderDrawer();
    const html = elements.get('#drawerBody').innerHTML;
    assert.match(html, /id="notifications"[^>]*\/> Tray notifications \(closing the window keeps it in the tray\)/);
    assert.match(html, /id="sound"[^>]*\/> Play chime for new Needs Human PRs/);
    assert.equal(/id="notifications" checked/.test(html), notifications);
    assert.equal(/id="sound" checked/.test(html), sound);
    for (const id of ['refreshSeconds', 'mergeCheckMinutes', 'triageInstructions', 'wslDistro', 'mergeStrategy',
      'notifications', 'sound', 'deleteSourceBranch', 'transitionWorkItems']) {
      if (!elements.has('#' + id)) elements.set('#' + id, { value: '', checked: false });
    }
    elements.get('#notifications').checked = !notifications;
    elements.get('#sound').checked = !sound;
    let calls = 0;
    window.MockHost.rpc = async (method, p) => {
      assert.equal(method, 'saveSettings');
      assert.equal(p.settings.notifications, !notifications);
      assert.equal(p.settings.sound, !sound);
      assert.equal(p.settings.futureSetting, 'KEEP');
      calls++;
      return p.settings;
    };
    await hooks.onDrawerAction('save', {});
    assert.equal(calls, 1);
    assert.equal(hooks.S.settings.notifications, !notifications);
    assert.equal(hooks.S.settings.sound, !sound);
  }
});

test('only rows with a provider offer expose the approval action; existing actions remain', () => {
  const { hooks, pr } = setup();
  const html = hooks.actionButtons(pr);
  for (const action of ['generateApproval', 'pop', 'autocomplete', 'triage', 'open'])
    assert.ok(html.includes(`data-act="${action}"`));
  assert.ok(!hooks.actionButtons({ ...pr, approval: null }).includes('generateApproval'));
  const approval = html.match(/<button[^>]*data-act="generateApproval"[^>]*>.*?<\/button>/)[0];
  assert.ok(approval.includes('aria-label="Request approval via Sample approval for only this PR"'));
  assert.ok(approval.includes('M3 12h8M7 8v8M15 9l3-2v10M15 17h6'));
  assert.ok(!approval.includes('<span>'), 'Approval should be an icon, not a text button');
  assert.ok(!html.includes('data-act="hide"'), 'Hide must only be available through the row context menu');
  assert.ok(hooks.renderDetail(pr).includes('M3 12h8M7 8v8M15 9l3-2v10M15 17h6'));
});

test('row and expanded action disable together and rapid duplicate sends once', async () => {
  const { hooks, pr, window } = setup();
  let resolve;
  const calls = [];
  window.MockHost.rpc = (method, params) => {
    calls.push({ method, params });
    return new Promise((r) => { resolve = r; });
  };
  const first = hooks.onAction('generateApproval', {}, pr.key);
  await hooks.onAction('generateApproval', {}, pr.key);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].method, 'generateApproval');
  assert.deepEqual(Object.keys(calls[0].params), ['key']);
  assert.equal(calls[0].params.key, pr.key);
  assert.ok(hooks.S.expanded.has(pr.key));
  assert.match(hooks.actionButtons(pr), /data-act="generateApproval"[^>]*disabled aria-busy="true"/);
  assert.match(hooks.renderDetail(pr), /data-act="generateApproval" disabled aria-busy="true"/);
  resolve({ kind: 'returned', message: 'HTTP success does not confirm approval', response: '{"error":"denied"}' });
  await first;
  assert.equal(hooks.S.busy.size, 0);
  assert.equal(hooks.S.approvals.get(pr.key).kind, 'returned');
  assert.match(hooks.renderDetail(pr), /denied/);
});

test('Auto effects match saved options in row and expanded title/aria for every strategy', async t => {
  for (const mergeStrategy of ['squash', 'noFastForward', 'rebase', 'rebaseMerge']) {
    for (const deleteSourceBranch of [false, true]) for (const transitionWorkItems of [false, true]) {
      await t.test(`${mergeStrategy}: delete=${deleteSourceBranch}, complete=${transitionWorkItems}`, () => {
        const { hooks, pr } = setup();
        hooks.S.settings.autoComplete = { mergeStrategy, deleteSourceBranch, transitionWorkItems };
        const expected = `Set auto-complete (${[mergeStrategy,
          ...(deleteSourceBranch ? ['delete branch'] : []),
          ...(transitionWorkItems ? ['complete work items'] : [])].join(', ')})`;
        const rendered = [hooks.actionButtons(pr), hooks.renderDetail(pr)].map((html, i) => {
          const button = html.match(/<button\b[^>]*data-act="autocomplete"[^>]*>/)[0];
          return { view: i ? 'expanded' : 'row',
            title: button.match(/title="([^"]*)"/)[1], aria: button.match(/aria-label="([^"]*)"/)[1] };
        });
        assert.deepEqual(rendered, ['row', 'expanded'].map(view => ({ view, title: expected, aria: expected })));
      });
    }
  }
});

test('confirmed Auto result updates captured PR immediately despite deferred snapshot and remains muted through refresh/collapse', async () => {
  const { hooks, pr, window } = setup();
  const neighbor = { ...pr, key: 'other:456', id: 456 };
  hooks.S.snap.prs.push(neighbor);
  hooks.S.pointerInRows = true;
  const confirmed = { ...pr, autoCompleteBy: 'Offline Reviewer', humanActions: ['pop'], gates: { autocomplete: { state: 'ok' } } };
  window.MockHost.rpc = async (method, p) => {
    assert.equal(method, 'autoComplete'); assert.equal(p.key, pr.key); assert.equal(p.enable, true);
    hooks.setSnapshot({ ...hooks.S.snap, prs: [confirmed, { ...neighbor, title: 'Deferred unrelated change' }] });
    return confirmed;
  };
  await hooks.onAction('autocomplete', {}, pr.key);
  assert.equal(hooks.S.snap.prs[0].autoCompleteBy, 'Offline Reviewer');
  assert.equal(hooks.S.snap.prs[1], neighbor);
  assert.match(hooks.actionButtons(hooks.S.snap.prs[0]), /class="act auto-set[^"]*" data-act="cancelAuto"/);
  assert.match(hooks.renderDetail(hooks.S.snap.prs[0]), /Cancel auto-complete/);
  hooks.S.pointerInRows = false; hooks.flushRowUpdates();
  await hooks.onAction('toggle', {}, pr.key);
  await hooks.onAction('toggle', {}, pr.key);
  assert.match(hooks.actionButtons(hooks.S.snap.prs[0]), /aria-pressed="true"/);
  assert.match(hooks.actionButtons(hooks.S.snap.prs[1]), /data-act="autocomplete"/);
});

test('Auto guards row/expanded duplicate set or cancel and enables cancellation only from confirmed state', async () => {
  const { hooks, pr, window } = setup();
  let resolve, calls = 0;
  window.MockHost.rpc = () => { calls++; return new Promise(r => { resolve = r; }); };
  const first = hooks.onAction('autocomplete', {}, pr.key);
  await hooks.onAction('autocomplete', {}, pr.key);
  await hooks.onAction('cancelAuto', {}, pr.key);
  assert.equal(calls, 1);
  assert.match(hooks.renderDetail(pr), /data-act="autocomplete"[^>]*disabled aria-busy="true"/);
  resolve({ ...pr, autoCompleteBy: 'Offline', humanActions: [], gates: { autocomplete: { state: 'ok' } } });
  await first;
  window.MockHost.rpc = async (method, p) => {
    assert.equal(p.enable, false);
    return { ...pr, autoCompleteBy: null };
  };
  await hooks.onAction('cancelAuto', {}, pr.key);
  assert.equal(hooks.S.snap.prs[0].autoCompleteBy, null);
  assert.match(hooks.actionButtons(hooks.S.snap.prs[0]), /class="act hot[^"]*" data-act="autocomplete"/);
});

test('failed or unconfirmed Auto does not mark success, retains escaped error and never changes neighboring PR', async () => {
  for (const result of [null, { key: 'wrong:456', autoCompleteBy: 'Offline' }, { key: 'repo:123', autoCompleteBy: null }]) {
    const { hooks, pr, window } = setup();
    window.MockHost.rpc = async () => result;
    await hooks.onAction('autocomplete', {}, pr.key);
    assert.equal(hooks.S.snap.prs[0], pr);
    assert.doesNotMatch(hooks.actionButtons(pr), /auto-set/);
    assert.match(hooks.renderDetail(pr), /read-back was not confirmed/);
  }
  const { hooks, pr, window } = setup();
  window.MockHost.rpc = async () => { throw new Error('<offline denied>'); };
  await hooks.onAction('autocomplete', {}, pr.key);
  assert.match(hooks.renderDetail(pr), /&lt;offline denied&gt;/);
  assert.doesNotMatch(hooks.actionButtons(pr), /auto-set/);
});

test('native Auto state takes priority over stale attention arrays and synchronizes while rows remain stable', () => {
  const { hooks, pr } = setup();
  hooks.S.pointerInRows = true;
  hooks.setSnapshot({ ...hooks.S.snap, prs: [{ ...pr, autoCompleteBy: 'Offline' }] });
  assert.equal(hooks.S.snap.prs[0].autoCompleteBy, 'Offline');
  assert.match(hooks.actionButtons({ ...pr, autoCompleteBy: 'Offline' }), /data-act="cancelAuto"/);
  assert.doesNotMatch(hooks.actionButtons({ ...pr, autoCompleteBy: 'Offline' }).match(/data-slot="auto">(<button[^>]+)/)[1], /class="act hot/);
});

test('service JSON is escaped; nested failure and refresh warning persist across snapshots', async () => {
  const { hooks, pr, window } = setup();
  window.MockHost.rpc = async () => ({
    kind: 'returned', message: 'Inspect the response; approval is not confirmed',
    response: '{"results":[{"error":"<img src=x onerror=alert(1)>"}]}',
    refreshWarning: 'Gate refresh failed; do not resubmit',
  });
  await hooks.onAction('generateApproval', {}, pr.key);
  hooks.setSnapshot({ ...hooks.S.snap, prs: [{ ...pr }] });
  const html = hooks.renderDetail(pr);
  assert.ok(!html.includes('<img src=x'));
  assert.ok(html.includes('&lt;img'));
  assert.ok(html.includes('Gate refresh failed; do not resubmit'));
  assert.equal(hooks.S.approvals.size, 1);
});

test('authentication/promise errors remain visible and release busy state', async () => {
  const { hooks, pr, window } = setup();
  window.MockHost.rpc = async () => { throw new Error('Provider requires a deliberate human step'); };
  await hooks.onAction('generateApproval', {}, pr.key);
  assert.equal(hooks.S.busy.size, 0);
  assert.equal(hooks.S.approvals.get(pr.key).kind, 'error');
  assert.match(hooks.renderDetail(pr), /Provider requires a deliberate human step/);
});

test('malformed RPC result never produces a success-shaped outcome', async () => {
  const { hooks, pr, window } = setup();
  window.MockHost.rpc = async () => null;
  await hooks.onAction('generateApproval', {}, pr.key);
  assert.equal(hooks.S.approvals.get(pr.key).kind, 'error');
  assert.match(hooks.renderDetail(pr), /Approval is not confirmed/);
});

test('Needs Human label, filter, reviewer gate and status explain the human requirement', () => {
  const { hooks, pr, elements } = setup();
  pr.humanActions = ['reviews'];
  pr.gates.reviews = { state: 'human', label: 'Needs +1', detail: 'Another reviewer is required' };
  pr.gates.agency = { state: 'warn', label: 'Partial', detail: 'Review bot completed with partial coverage' };
  pr.agency = { state: 'partial', detail: 'Review bot completed with partial coverage' };
  pr.policies = [{ name: 'Latest iteration sign-off', kind: 'review', status: 'running', statusDescription: 'Waiting on reviewer(s) to approve', isBlocking: true }];
  hooks.S.lane = 'needsHuman';
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr] });
  assert.match(elements.get('#laneCounters').innerHTML, /Needs Human/);
  assert.match(elements.get('#laneCounters').innerHTML, /data-lane="needsHuman"/);
  assert.ok(!elements.get('#laneCounters').innerHTML.includes('Needs you'));
  assert.doesNotMatch(elements.get('#rows').innerHTML, /data-act="gate" data-gate="(?:reviews|pop|autocomplete)"/);
  assert.match(elements.get('#rows').innerHTML, /pill warn click[^>]*data-act="gate" data-gate="agency"/);
  assert.match(hooks.renderDetail(pr), /Review bot completed with partial coverage/);
  assert.match(hooks.renderDetail(pr), /Human reviewer approval needed \(\+1\)/);
  assert.match(hooks.renderDetail(pr), /Waiting on reviewer\(s\) to approve/);
});

test('Awaiting ADO completion is Waiting and retains partial coverage warning without claiming all gates are green', () => {
  const { hooks, pr, elements } = setup();
  pr.lane = 'waiting';
  pr.humanActions = [];
  pr.waiting = ['Auto-complete is set; waiting for Azure DevOps to complete the PR.'];
  pr.gates.agency = { state: 'warn', label: 'Partial', detail: 'Review bot completed with partial coverage' };
  hooks.S.lane = 'waiting';
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr] });
  assert.match(hooks.renderDetail(pr), /Auto-complete is set; waiting for Azure DevOps to complete the PR\./);
  assert.match(elements.get('#rows').innerHTML, /Partial/);
  assert.ok(!elements.get('#rows').innerHTML.includes('All gates green'));
});

test('Needs Human keeps pending merge diagnostics without promising all machine work is complete', () => {
  const { hooks, pr, elements } = setup();
  pr.mergeStatus = 'queued';
  pr.mergeRecheckPending = true;
  pr.mergeRecheckRequestedAt = '2026-01-01T00:00:00Z';
  pr.gates.merge = { state: 'pending', label: 'Queued', detail: 'ADO reports a queued merge evaluation; human actions can proceed.' };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr] });
  assert.match(elements.get('#rows').innerHTML, /Human actions available; merge preview may still be pending or unverified/);
  assert.doesNotMatch(elements.get('#rows').innerHTML, /Only human actions remain/);
  assert.match(elements.get('#rows').innerHTML, /Queued/);
  assert.match(hooks.actionButtons(pr), /data-act="pop"/);
  assert.match(hooks.actionButtons(pr), /data-act="autocomplete"/);
  const detail = hooks.renderDetail(pr);
  assert.match(detail, /ADO accepted a request at /);
  assert.match(detail, /<dt>Merge preview<\/dt><dd>Queued/);
  assert.doesNotMatch(detail, /awaiting ADO result/);
});

test('merge pill and drawer show one current recovery status without calling acceptance queued', () => {
  const { hooks, pr, elements } = setup();
  pr.mergeRecheckRequestedAt = '2026-01-01T00:00:00Z';
  pr.gates.merge = { state: 'na', label: 'Waiting for ADO', detail: 'ADO accepted the request; waiting for an updated merge result.' };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr] });
  assert.match(elements.get('#rows').innerHTML, /pill na click[^>]*data-gate="merge"[^>]*>.*Waiting for ADO/);
  let detail = hooks.renderDetail(pr);
  assert.match(detail, /<dt>Merge preview<\/dt><dd>Waiting for ADO.*waiting for an updated merge result/);
  assert.doesNotMatch(detail, /<dd>Queued|<dd>Clean/);

  pr.gates.merge = { state: 'warn', label: 'Retry scheduled', detail: 'Next automatic attempt on a refresh at or after 2026-01-01 01:00:00Z.' };
  hooks.renderRows();
  assert.match(elements.get('#rows').innerHTML, /pill warn click[^>]*data-gate="merge"[^>]*>.*Retry scheduled/);
  detail = hooks.renderDetail(pr);
  assert.match(detail, /<dt>Merge preview<\/dt><dd>Retry scheduled/);
  assert.match(detail, /data-act="restartMerge"/);
  assert.match(hooks.actionButtons(pr), /data-act="pop"/);
});

test('addressed review bot finding leaves only PoP plus human sign-off', () => {
  const { hooks, pr, elements } = setup();
  pr.id = 4242;
  pr.humanActions = ['reviews', 'pop'];
  pr.agency = { state: 'addressed', iteration: 1, currentIteration: 7, detail: 'Review bot findings from iteration #1 resolved; ADO updates do not trigger another bot review' };
  pr.gates.agency = { state: 'ok', label: 'Addressed', detail: pr.agency.detail };
  pr.gates.reviews = { state: 'human', label: 'Needs +1', detail: 'Additional human sign-off is required' };
  pr.gates.pop = { state: 'human', label: 'Tap key' };
  pr.policies = [{ name: 'Latest iteration sign-off', kind: 'review', status: 'rejected', isBlocking: true, statusDescription: 'Additional human sign-off is required' }];
  hooks.S.lane = 'needsHuman';
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr] });
  assert.match(elements.get('#rows').innerHTML, /Addressed/);
  assert.ok(!elements.get('#rows').innerHTML.includes('Reviewing'));
  const detail = hooks.renderDetail(pr);
  assert.match(detail, /Human reviewer approval needed \(\+1\)/);
  assert.match(detail, /Additional human sign-off is required/);
  assert.match(detail, /ADO updates do not trigger another bot review/);
  assert.match(hooks.actionButtons(pr), /data-act="generateApproval"/);
  assert.match(hooks.actionButtons(pr), /data-act="pop"/);
});

test('provider offer title and detail render as escaped text on both +1 controls and in the expanded row', () => {
  const { hooks, pr } = setup();
  pr.approval = { title: 'Renew <b>stale</b> approval for only this PR', detail: 'Removes one <i>stale</i> reviewer first' };
  hooks.S.snap.approvalProvider = { name: 'Team <provider>', linkUrl: 'https://approval.example/', linkLabel: 'Provider site' };
  for (const html of [hooks.actionButtons(pr), hooks.renderDetail(pr)]) {
    assert.match(html, /Renew &lt;b&gt;stale&lt;\/b&gt; approval for only this PR/);
    assert.doesNotMatch(html, /<b>stale/);
  }
  const detail = hooks.renderDetail(pr);
  assert.match(detail, /Removes one &lt;i&gt;stale&lt;\/i&gt; reviewer first/);
  assert.match(detail, /Team &lt;provider&gt;/);
  assert.match(detail, /data-act="url" data-url="https:\/\/approval\.example\/"[^>]*>.*Provider site/);
  hooks.S.snap.approvalProvider = { name: 'Sample approval' };
  assert.doesNotMatch(hooks.renderDetail(pr), /data-act="url"/);
});

test('reviewer removal remains explicit when a later provider request fails', async () => {
  const { hooks, pr, window } = setup();
  window.MockHost.rpc = async () => ({
    kind: 'error',
    message: 'Removed one stale reviewer entry before the request. The provider returned HTTP 403; approval is not confirmed.',
  });
  await hooks.onAction('generateApproval', {}, pr.key);
  assert.match(hooks.renderDetail(pr), /Removed one stale reviewer entry/);
  assert.match(hooks.renderDetail(pr), /approval is not confirmed/);
  assert.equal(hooks.S.approvals.get(pr.key).kind, 'error');
  assert.equal(hooks.S.busy.size, 0);
});

test('refresh keeps displayed row data and routing together while a pointer targets the table', async () => {
  const { hooks, pr, window, elements } = setup();
  pr.url = 'https://dev.azure.com/org/project/_git/sample-service/pullrequest/123';
  hooks.setSnapshot(hooks.S.snap);
  hooks.S.pointerInRows = true;
  const other = { ...pr, key: 'other:456', id: 456, repo: 'sample-api',
    url: 'https://dev.azure.com/org/project/_git/sample-api/pullrequest/456' };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [other] });
  assert.equal(hooks.S.snap.prs[0], pr);
  let destination;
  window.MockHost.rpc = async (method, p) => { destination = { method, key: p.key }; return { message: 'Offline inline pane' }; };
  await hooks.onAction('pop', {}, pr.key);
  assert.deepEqual(destination, { method: 'openPop', key: pr.key });
  hooks.S.pointerInRows = false;
  hooks.flushRowUpdates();
  assert.equal(hooks.S.snap.prs[0], other);
  assert.equal(hooks.S.pendingSnapshot, null);
  assert.doesNotMatch(elements.get('#statusline').innerHTML, /paused/);
});

test('refresh metadata does not replace row DOM, and redraw waits for pointer release', () => {
  const { hooks, elements } = setup();
  hooks.setSnapshot(hooks.S.snap);
  const rows = elements.get('#rows');
  rows.innerHTML = 'existing row nodes';
  hooks.setSnapshot({ ...hooks.S.snap, refreshing: true, error: 'Transient status' });
  assert.equal(rows.innerHTML, 'existing row nodes');
  hooks.S.rowPointerDown = true;
  hooks.renderRows();
  assert.equal(rows.innerHTML, 'existing row nodes');
  assert.equal(hooks.S.rowsPending, true);
  hooks.S.rowPointerDown = false;
  hooks.flushRowUpdates();
  assert.notEqual(rows.innerHTML, 'existing row nodes');
});

test('Hide requires confirmation with full title, repo and PR number; Cancel has no effect', async () => {
  const { hooks, pr, window } = setup();
  let confirmation;
  window.confirm = text => { confirmation = text; return false; };
  window.MockHost.rpc = async () => assert.fail('Cancelled Hide must not call native RPC');
  await hooks.onAction('hide', {}, pr.key);
  for (const text of [pr.title, pr.repo, '!123', 'Ctrl+Z']) assert.ok(confirmation.includes(text));
  assert.equal(hooks.S.hideUndo.length, 0);
});

test('only completed hides enter undo history; undo is guarded and restores despite a stale hidden snapshot', async () => {
  const { hooks, pr, window } = setup();
  const calls = [];
  let finishUndo;
  window.MockHost.rpc = async (method, p) => {
    calls.push({ method, key: p.key });
    if (method === 'hide') return { ...hooks.S.settings, hidden: [pr.key] };
    return new Promise(resolve => { finishUndo = () => resolve({ ...hooks.S.settings, hidden: [] }); });
  };
  await hooks.onAction('hide', {}, pr.key);
  assert.equal(hooks.S.hideUndo.length, 1);
  assert.equal(hooks.baseVisible().length, 0);
  pr.isHidden = true;
  const first = hooks.undoHide();
  await hooks.undoHide();
  assert.equal(calls.filter(c => c.method === 'unhide').length, 1);
  finishUndo(); await first;
  assert.equal(hooks.S.hideUndo.length, 0);
  assert.equal(hooks.baseVisible()[0], pr);
  assert.equal(hooks.S.hideUndoBusy, false);
  await hooks.undoHide();
  assert.equal(calls.length, 2);
});

test('failed hide cannot be undone and failed undo remains retryable with explicit feedback', async () => {
  const { hooks, pr, window, elements } = setup();
  window.MockHost.rpc = async () => { throw Error('Hide failed'); };
  await hooks.onAction('hide', {}, pr.key);
  assert.equal(hooks.S.hideUndo.length, 0);
  assert.match(elements.get('#toasts').children.at(-1).innerHTML, /Hide failed/);
  window.MockHost.rpc = async () => ({ ...hooks.S.settings, hidden: [pr.key] });
  await hooks.onAction('hide', {}, pr.key);
  const entry = hooks.S.hideUndo[0];
  window.MockHost.rpc = async () => { throw Error('Undo failed'); };
  await hooks.undoHide();
  assert.equal(hooks.S.hideUndo[0], entry);
  assert.equal(hooks.S.hideUndoBusy, false);
  assert.equal(hooks.baseVisible().length, 0);
  assert.match(elements.get('#toasts').children.at(-1).innerHTML, /Undo failed/);
});

test('confirmed hides undo in reverse order without undoing other row actions', async () => {
  const { hooks, pr, window } = setup();
  const second = { ...pr, key: 'other:456', id: 456, title: 'Second PR' };
  hooks.S.snap.prs.push(second);
  const calls = [];
  window.MockHost.rpc = async (method, p) => {
    calls.push({ method, key: p.key });
    const hidden = hooks.S.settings.hidden.filter(k => k !== p.key);
    if (method === 'hide') hidden.push(p.key);
    return { ...hooks.S.settings, hidden };
  };
  await hooks.onAction('hide', {}, pr.key);
  await hooks.onAction('hide', {}, second.key);
  await hooks.onAction('restartMerge', {}, pr.key);
  await hooks.undoHide(); await hooks.undoHide();
  assert.deepEqual(calls.filter(c => c.method === 'unhide').map(c => c.key), [second.key, pr.key]);
  assert.equal(hooks.S.hideUndo.length, 0);
});

test('Updated and lane changes preserve surviving positions; only explicit Refresh revisions sort them', () => {
  const { hooks, pr, elements } = setup();
  const second = { ...pr, key: 'repo:456', id: 456, updated: '2026-01-01', lane: 'waiting' };
  pr.updated = '2026-01-02';
  hooks.setSnapshot({ prs: [second, pr], lastRefresh: '2026-01-01', orderRevision: 0 });
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [pr.key, second.key]);
  const changed = { ...second, lane: 'blocked', updated: '2099-01-01' };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [changed, pr] });
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [pr.key, second.key]);
  assert.equal(hooks.S.snap.prs[1].lane, 'blocked');
  assert.match(elements.get('#rows').innerHTML, /row-lane[^>]*>Blocked/);
  assert.match(elements.get('#laneCounters').innerHTML, /Blocked/);
  hooks.setSnapshot({ ...hooks.S.snap, prs: [changed, pr], orderRevision: 1 });
  // Needs Human precedes Blocked on an explicit refresh, even if older.
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [pr.key, second.key]);
  const newestHuman = { ...changed, lane: 'needsHuman' };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [newestHuman, pr] });
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [pr.key, second.key]);
  hooks.setSnapshot({ ...hooks.S.snap, orderRevision: 2 });
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [second.key, pr.key]);
});

test('new arrivals append without reordering survivors; removals and filters keep the surviving order', () => {
  const { hooks, pr } = setup();
  const second = { ...pr, key: 'repo:456', id: 456 };
  hooks.setSnapshot({ prs: [pr, second], lastRefresh: '2026-01-01' });
  const newcomer = { ...pr, key: 'repo:789', id: 789, updated: '2099-01-01' };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [newcomer, second, pr] });
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [pr.key, second.key, newcomer.key]);
  hooks.S.q = '456';
  assert.equal(hooks.baseVisible()[0].key, second.key);
  hooks.S.q = '';
  hooks.setSnapshot({ ...hooks.S.snap, prs: [newcomer, pr] });
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [pr.key, newcomer.key]);
});

test('merge outcomes are neutral for in-flight skips and explicit on missing confirmations', async () => {
  const { hooks, pr, window, elements } = setup();
  pr.mergeRecheckRequestedAt = '2026-01-01T00:00:00Z';
  pr.gates.merge = { state: 'warn', label: 'Unverified', detail: 'Restart denied; retry later' };
  assert.match(hooks.renderDetail(pr), /Restart denied; retry later/);
  window.MockHost.rpc = async () => ({ requested: false, message: 'Already checking; not restarted' });
  await hooks.onAction('restartMerge', {}, pr.key);
  assert.match(elements.get('#toasts').children.at(-1).innerHTML, /Already checking; not restarted/);
  window.MockHost.rpc = async () => null;
  await hooks.onAction('restartMerge', {}, pr.key);
  assert.match(elements.get('#toasts').children.at(-1).innerHTML, /not confirmed/);
});

test('active lane filters track current membership in both directions without reordering survivors', () => {
  for (const lane of ['needsHuman', 'waiting']) {
  const { hooks, pr, elements } = setup();
  const second = { ...pr, key: 'repo:456', id: 456, lane };
  const third = { ...pr, key: 'repo:789', id: 789, lane };
  const first = { ...pr, lane };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [first, second, third] });
  hooks.S.lane = lane;
  hooks.renderRows();
  hooks.setSnapshot({ ...hooks.S.snap, prs: [third, { ...first, lane: 'blocked' }, second] });
  assert.doesNotMatch(elements.get('#rows').innerHTML, /data-key="repo:123"/);
  assert.ok(elements.get('#rows').innerHTML.indexOf('repo:456') < elements.get('#rows').innerHTML.indexOf('repo:789'));
  assert.match(elements.get('#laneCounters').innerHTML, new RegExp(`data-lane="${lane}"[^]*?<span class="n">2`));
  assert.doesNotMatch(elements.get('#statusline').innerHTML, /changed lane stay here/);
  hooks.setSnapshot({ ...hooks.S.snap, prs: [third, first, second] });
  assert.match(elements.get('#rows').innerHTML, /data-key="repo:123"/);
  assert.deepEqual(Array.from(hooks.S.snap.prs, p => p.key), [pr.key, second.key, third.key]);
  }
});

test('needed +1 is larger amber on mine or watched PRs; compact after latest-iteration approval, unsupported remains manual', () => {
  const { hooks, pr } = setup();
  for (const isMine of [true, false]) {
    const needy = { ...pr, isMine, humanActions: ['reviews'], gates: { reviews: { state: 'human', label: '1 +more' } } };
    const button = hooks.actionButtons(needy).match(/<button[^>]*data-act="generateApproval"[^>]*>.*?<\/button>/)[0];
    assert.match(button, /provider-approval hot/);
    assert.match(button, /review-needed/);
    assert.doesNotMatch(button, /<span>/, 'The +1 icon must not be duplicated by a second +1 label');
    assert.match(hooks.renderDetail(needy), /act provider-approval hot/);
    const satisfied = hooks.actionButtons({ ...needy, humanActions: [], gates: { reviews: { state: 'ok' } } });
    const compact = satisfied.match(/<button[^>]*data-act="generateApproval"[^>]*>.*?<\/button>/)[0];
    assert.doesNotMatch(compact, /hot|<span>/);
    const unsupported = hooks.actionButtons({ ...needy, approval: null });
    assert.doesNotMatch(unsupported, /generateApproval/);
    assert.match(unsupported, /data-act="manualReview"[^>]*Open this PR to arrange review/);
  }
});

test('Fix PR starts once with captured identity, never clipboard/focus; Copy prompt stays separate', async () => {
  const { hooks, pr, window } = setup();
  let resolve;
  const calls = [];
  window.MockHost.rpc = async (method, p) => {
    calls.push({ method, ...p });
    if (method === 'copyPrompt') return { prompt: 'offline' };
    return new Promise(r => resolve = r);
  };
  const first = hooks.onAction('triage', {}, pr.key);
  await hooks.onAction('triage', {}, pr.key);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].method, 'startCopilot');
  assert.equal(calls[0].key, pr.key);
  const r = { key: pr.key, id: pr.id, repo: pr.repo, title: pr.title, runId: 'offline-1', status: 'running', message: 'Started fake CLI', output: '<script>not executable</script>', worktreePath: '/tmp/offline-worktree' };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [{ ...pr, updated: '2099-01-01', lane: 'waiting' }] });
  resolve(r); await first;
  assert.equal(hooks.runForPr(pr.key).runId, r.runId);
  assert.match(hooks.actionButtons(pr).match(/<button[^>]*data-act="triage"[^>]*>/)[0], /running/);
  assert.match(hooks.renderDetail(pr), /&lt;script&gt;/);
  assert.doesNotMatch(hooks.renderDetail(pr), /<script>not executable/);
  await hooks.onAction('triage', {}, pr.key);
  assert.equal(calls.length, 1, 'Active run must be shown rather than resubmitted');
  await hooks.onAction('copyPrompt', {}, pr.key);
  assert.equal(calls.at(-1).method, 'copyPrompt');
  assert.ok(calls.every(c => !['copy', 'triage', 'openUrl'].includes(c.method)));
});

test('Copilot indicator follows per-PR run state through collapse, another PR, refresh/filter and terminal events', async () => {
  const { hooks, pr, window } = setup();
  const b = { ...pr, key: 'other:456', id: 456 };
  window.getSelection = () => ({ toString: () => '' });
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr, b] });
  const button = p => hooks.actionButtons(p).match(/<button[^>]*data-act="triage"[^>]*>/)[0];
  const run = { key: pr.key, runId: 'offline-active', status: 'running', output: '', id: pr.id, repo: pr.repo, title: pr.title };
  hooks.updateCopilotRun(run);
  hooks.S.expanded.add(pr.key);
  await hooks.onAction('toggle', {}, pr.key);
  await hooks.onAction('toggle', {}, b.key);
  hooks.renderRows();
  hooks.setSnapshot({ ...hooks.S.snap, prs: [{ ...b, updated: '2099-01-01' }, pr], orderRevision: 1 });
  hooks.S.q = 'not-found'; hooks.renderRows();
  hooks.S.q = ''; hooks.renderRows();
  assert.match(button(pr), /running/);
  assert.match(button(pr), /aria-busy="true"/);
  assert.doesNotMatch(button(pr), /disabled/);
  assert.doesNotMatch(button(b), /running|aria-busy/);
  hooks.updateCopilotRun({ ...run, key: b.key, runId: 'independent', status: 'cancelling' });
  for (const status of ['completed', 'failed', 'cancelled']) {
    hooks.S.expanded.delete(pr.key);
    hooks.updateCopilotRun({ ...run, status });
    assert.doesNotMatch(button(pr), /running|aria-busy/);
    assert.match(button(b), /running/);
    run.runId = 'offline-after-' + status;
    hooks.updateCopilotRun(run);
  }
});

test('Copilot uncertain owned task remains busy despite newer terminal history until its actual stop', () => {
  const { hooks, pr } = setup();
  const live = { key: pr.key, runId: 'uncertain', status: 'needs-attention', mayBeRunning: true,
    output: '', message: 'Task status unavailable; check supervised status', startedAt: '2026-01-01T00:00:00Z' };
  hooks.updateCopilotRun(live);
  hooks.updateCopilotRun({ ...live, runId: 'later-terminal', status: 'failed', mayBeRunning: false,
    startedAt: '2026-01-02T00:00:00Z' });
  assert.equal(hooks.runForPr(pr.key).runId, live.runId);
  assert.match(hooks.actionButtons(pr).match(/<button[^>]*data-act="triage"[^>]*>/)[0], /running.*aria-busy/);
  assert.match(hooks.renderDetail(pr), /data-act="triage"[^>]*aria-busy="true"/);
  hooks.updateCopilotRun({ ...live, status: 'cancelled', mayBeRunning: false, exitCode: 143 });
  assert.doesNotMatch(hooks.actionButtons(pr).match(/<button[^>]*data-act="triage"[^>]*>/)[0], /running|aria-busy/);
});

test('an outstanding cancelable recovery run stays the PR run over newer terminal history', () => {
  const { hooks, pr } = setup();
  const recovery = { key: pr.key, runId: 'recovery', id: 7, status: 'needs-attention', mayBeRunning: false,
    output: '', message: 'Task status unavailable', startedAt: '2026-01-01T00:00:00Z' };
  hooks.updateCopilotRun(recovery);
  hooks.updateCopilotRun({ ...recovery, runId: 'later-done', id: 8, status: 'completed', startedAt: '2026-01-02T00:00:00Z' });
  assert.equal(hooks.runForPr(pr.key).runId, 'recovery');
  assert.match(hooks.renderDetail(pr), /Show run/);
});

test('PoP requests only the captured native key and never opens an external tab or infers approval', async () => {
  const { hooks, pr, window } = setup();
  let resolve;
  const calls = [];
  window.MockHost.rpc = (method, p) => { calls.push({ method, ...p }); return new Promise(r => resolve = r); };
  const action = hooks.onAction('pop', {}, pr.key);
  hooks.setSnapshot({ ...hooks.S.snap, prs: [{ ...pr, id: 999, key: 'other:999' }] });
  resolve({ message: 'Inline PoP opened; not approved.' }); await action;
  assert.deepEqual(calls, [{ method: 'openPop', key: pr.key }]);
  assert.ok(calls.every(c => c.method !== 'openUrl'));
  assert.deepEqual(pr.humanActions, ['pop', 'autocomplete']);
});

test('run output remains attached after removal/filtering and cancellation includes exact run identity', async () => {
  const { hooks, pr, window, elements } = setup();
  const run = { key: pr.key, id: pr.id, repo: pr.repo, title: pr.title, runId: 'offline-1', status: 'running', message: 'Running', output: 'Fake stdout\nFake stderr', worktreePath: '/tmp/offline-worktree' };
  hooks.updateCopilotRun(run);
  hooks.setSnapshot({ ...hooks.S.snap, prs: [] });
  await hooks.onAction('toggle', {}, pr.key);
  assert.match(elements.get('#runShelf').innerHTML, /!123/);
  assert.match(elements.get('#runShelf').innerHTML, /sample-service/);
  assert.match(elements.get('#runShelf').innerHTML, /Fake stdout/);
  window.MockHost.rpc = async (method, p) => {
    assert.equal(method, 'cancelCopilot'); assert.equal(p.key, pr.key); assert.equal(p.runId, run.runId);
    return { ...run, status: 'cancelled', message: 'Preserved worktree', worktreeRetained: true };
  };
  await hooks.onAction('cancelRun', { dataset: { runId: run.runId } }, pr.key);
  assert.equal(hooks.runForPr(pr.key).status, 'cancelled');
  assert.match(elements.get('#runShelf').innerHTML, /Preserved worktree/);
  hooks.updateCopilotRun({ ...run, status: 'completed', exitCode: 0, message: 'CLI exited normally; not verified fixed' });
  assert.match(elements.get('#runShelf').innerHTML, /exit 0/);
  assert.match(elements.get('#runShelf').innerHTML, /not verified fixed/);
});

test('active run panel stays with its own row across lanes, search, repo, scope and collapse; never orphaned below a view', async () => {
  const { hooks, pr, elements } = setup();
  const blocked = { ...pr, key: 'other:456', id: 456, repo: 'sample-api', lane: 'blocked', isMine: false };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr, blocked] });
  hooks.updateCopilotRun({ key: pr.key, id: pr.id, repo: pr.repo, title: pr.title, runId: 'live-1', status: 'running', output: 'live output' });
  hooks.S.expanded.add(pr.key);
  const rows = () => elements.get('#rows').innerHTML;
  const shelf = () => elements.get('#runShelf').innerHTML;
  const ownRunCard = () => (rows().split('<div class="pr ').find(chunk => chunk.includes(`data-key="${pr.key}"`)) || '').includes('data-run-id="live-1"');
  const views = [
    () => { hooks.S.lane = 'needsHuman'; }, () => { hooks.S.lane = 'blocked'; }, () => { hooks.S.lane = 'waiting'; },
    () => { hooks.S.lane = 'completed'; }, () => { hooks.S.lane = null; hooks.S.q = 'no-such-pr'; },
    () => { hooks.S.q = ''; hooks.S.repo = 'contoso/sample/sample-api'; }, () => { hooks.S.repo = ''; hooks.S.scope = 'watched'; },
    () => { hooks.S.scope = 'all'; },
  ];
  for (const apply of views) {
    apply();
    hooks.renderRows();
    assert.equal(shelf(), '', 'A run whose PR is loaded must never render outside its row');
    const visible = rows().includes(`data-key="${pr.key}"`);
    assert.equal(ownRunCard(), visible, 'The run card renders exactly when its own expanded row is visible');
    assert.equal((rows().match(/class="card copilot-run" data-run-key/g) || []).length, visible ? 1 : 0);
  }
  await hooks.onAction('toggle', {}, pr.key);
  assert.equal(ownRunCard(), false, 'Collapsing the owning row hides its run panel');
  assert.match(rows().split('<div class="pr ').find(chunk => chunk.includes(`data-key="${pr.key}"`)), /class="act copilot\s+running" data-act="triage"/, 'The collapsed row still shows the running indicator');
  assert.equal(shelf(), '');
  await hooks.onAction('toggle', {}, pr.key);
  assert.equal(ownRunCard(), true, 'Reopening the owning row shows the same run');
  hooks.S.lane = null;
  const runsBefore = JSON.stringify([...hooks.S.runs]);
  hooks.setSnapshot({ ...hooks.S.snap, prs: [blocked] });
  assert.match(shelf(), /PR no longer in the active list/);
  assert.doesNotMatch(shelf(), /live output/, 'A PR expanded while active starts collapsed once it leaves the active list');
  await hooks.onAction('toggle', {}, pr.key);
  assert.match(shelf(), /live output/, 'The departed entry can be deliberately expanded');
  assert.match(shelf(), /data-act="cancelRun" data-run-id="live-1" >/, 'The running run keeps its cancel control');
  hooks.setSnapshot({ ...hooks.S.snap, prs: [blocked] });
  assert.match(shelf(), /live output/, 'A later refresh without the PR keeps the deliberate expansion');
  await hooks.onAction('toggle', {}, pr.key);
  assert.doesNotMatch(shelf(), /live output/, 'The departed entry can be collapsed again');
  assert.equal(JSON.stringify([...hooks.S.runs]), runsBefore, 'Leaving the active list never changes run or cancel state');
  hooks.S.lane = 'blocked'; hooks.renderRows();
  assert.equal(shelf(), '', 'Filtered views never show runs for PRs outside the loaded data');
});

test('a hidden PR with a retained run does not reappear on the shelf after leaving the active list', () => {
  const { hooks, pr, elements } = setup();
  hooks.updateCopilotRun({ key: pr.key, id: pr.id, repo: pr.repo, title: 'Hidden sample title', runId: 'hidden-1', status: 'running', output: 'hidden output' });
  hooks.S.settings = { ...hooks.S.settings, hidden: [pr.key.toUpperCase()] };
  hooks.setSnapshot({ ...hooks.S.snap, prs: [] });
  assert.equal(elements.get('#runShelf').innerHTML, '', 'Hidden PRs never render a shelf card');
  assert.doesNotMatch(elements.get('#rows').innerHTML, /Hidden sample title/);
  assert.equal(hooks.S.runs.get('hidden-1')?.status, 'running', 'The retained run is not deleted or cancelled');
  hooks.S.settings = { ...hooks.S.settings, hidden: [] };
  hooks.renderRows();
  assert.match(elements.get('#runShelf').innerHTML, /Hidden sample title/, 'Unhiding shows the retained run again');
});

test('approval provider settings exchange only allow-listed action ids and stay silent without a provider', async () => {
  const { hooks, window, elements } = setup();
  const calls = [];
  window.MockHost.rpc = async (method, p) => {
    calls.push({ method, p });
    return method === 'approvalSettings' ? { message: 'Credential <saved>', help: null, actions: [{ id: 'replace', label: 'Replace <credential>' }] } : { message: 'Native dialog cancelled' };
  };
  hooks.S.drawer = true;
  await hooks.loadApprovalSettings();
  assert.match(elements.get('#drawerBody').innerHTML, /Credential &lt;saved&gt;/);
  assert.match(elements.get('#drawerBody').innerHTML, /data-dact="approvalSettingsAction" data-id="replace"[^>]*>Replace &lt;credential&gt;/);
  await hooks.onDrawerAction('approvalSettingsAction', { dataset: { id: 'replace' } });
  assert.deepEqual(calls.map(c => c.method), ['approvalSettings', 'approvalSettingsAction', 'approvalSettings']);
  assert.equal(JSON.stringify(calls[1].p), JSON.stringify({ id: 'replace' }));
  calls.length = 0;
  hooks.S.snap = { ...hooks.S.snap, approvalProvider: null, approvalProviderError: 'The configured approval provider was not loaded: <missing>' };
  await hooks.loadApprovalSettings();
  hooks.renderDrawer();
  assert.equal(calls.length, 0);
  assert.equal(hooks.S.approvalSettings, null);
  assert.doesNotMatch(elements.get('#drawerBody').innerHTML, /approvalSettingsAction/);
  assert.match(elements.get('#drawerBody').innerHTML, /not loaded: &lt;missing&gt;/);
});

test('review bot labels come from settings and fall back to a generic name', () => {
  const { hooks, pr } = setup();
  pr.agency = { state: 'findings', detail: '1 open finding' };
  pr.threads = [{ id: 1, status: 'active', author: 'Bot identity', isBot: true, isAgency: true, content: 'Finding', replies: 0 }];
  assert.match(hooks.renderDetail(pr), /<dt>Review bot<\/dt>/);
  assert.match(hooks.renderDetail(pr), /Review bot · current/);
  hooks.S.settings.reviewBot = { name: 'Team <Bot>', authorId: '00000000-0000-4000-8000-0000000000b0' };
  assert.match(hooks.renderDetail(pr), /<dt>Team &lt;Bot&gt;<\/dt>/);
  assert.match(hooks.renderDetail(pr), /Team &lt;Bot&gt; · current/);
});

test('late start replies and old run events cannot overwrite completed or newer inline runs', () => {
  const { hooks, pr } = setup();
  const first = { key: pr.key, id: pr.id, repo: pr.repo, title: pr.title, runId: 'offline-1',
    status: 'running', message: 'Running', output: 'Partial', startedAt: '2026-01-01T00:00:00Z' };
  hooks.updateCopilotRun({ ...first, status: 'completed', output: 'Final', exitCode: 0 });
  hooks.updateCopilotRun({ ...first, status: 'preparing', output: '' });
  hooks.updateCopilotRun(first);
  assert.equal(hooks.runForPr(pr.key).output, 'Final');
  const second = { ...first, runId: 'offline-2', startedAt: '2026-01-01T00:01:00Z', output: 'New run' };
  hooks.updateCopilotRun(second);
  hooks.updateCopilotRun({ ...first, status: 'completed', output: 'Old final' });
  assert.equal(hooks.runForPr(pr.key).runId, second.runId);
  assert.equal(hooks.runForPr(pr.key).output, 'New run');
  assert.equal(hooks.S.runs.get(first.runId).output, 'Old final');
});

test('Fix output rejects stale UTF-16 offsets without blocking same-offset status changes or another run', () => {
  const { hooks, pr } = setup();
  const output = 'Synthetic \u{1f680} output\n';
  const run = { key: pr.key, runId: 'offset-run', status: 'running', output, outputOffset: output.length,
    updatedAt: '2026-01-01T00:00:00Z' };
  hooks.updateCopilotRun(run);
  hooks.updateCopilotRun({ ...run, output: 'Synthetic ', outputOffset: 10, updatedAt: '2026-01-01T00:00:01Z' });
  assert.equal(hooks.S.runs.get(run.runId).output, output);
  hooks.updateCopilotRun({ ...run, status: 'completed', updatedAt: '2026-01-01T00:00:02Z' });
  assert.equal(hooks.S.runs.get(run.runId).status, 'completed');
  hooks.updateCopilotRun({ ...run, runId: 'another-offset-run', output: 'New', outputOffset: 3 });
  assert.equal(hooks.S.runs.get('another-offset-run').output, 'New');
});

test('recovered sessions keep independent history, recovered spinner and original run cancellation identity', async () => {
  const { hooks, pr, elements, window } = setup();
  const old = { key: pr.key, id: pr.id, repo: pr.repo, title: pr.title, runId: 'old-completed',
    status: 'completed', output: 'old work', startedAt: '2026-01-01T00:00:00Z' };
  const recovered = { ...old, runId: 'recovered-session', status: 'recovering', sessionId: 'exact-session',
    logPath: '/private/log', output: 'replayed output', startedAt: '2026-01-02T00:00:00Z' };
  hooks.updateCopilotRun(recovered);
  hooks.updateCopilotRun(old);
  assert.match(hooks.actionButtons(pr).match(/<button[^>]*data-act="triage"[^>]*>/)[0], /running/);
  assert.match(hooks.renderDetail(pr), /exact-session/);
  assert.match(hooks.renderDetail(pr), /data-run-id="old-completed"/);
  assert.doesNotMatch(elements.get('#runShelf').innerHTML, /old-completed/);
  hooks.setSnapshot({ ...hooks.S.snap, prs: [] });
  await hooks.onAction('toggle', {}, pr.key);
  assert.match(elements.get('#runShelf').innerHTML, /old-completed/);
  assert.match(elements.get('#runShelf').innerHTML, /recovered-session/);
  hooks.updateCopilotRun({ ...recovered, status: 'needs-attention', message: 'Session unavailable' });
  hooks.updateCopilotRun({ ...recovered, status: 'running', message: 'Reattached authoritative live state' });
  assert.equal(hooks.runForPr(pr.key).status, 'running');
  hooks.updateCopilotRun({ ...recovered, status: 'needs-attention', message: 'Session unavailable' });
  assert.match(hooks.renderDetail(pr), /data-act="cancelRun"[^>]*>/);
  window.MockHost.rpc = async (method, p) => {
    assert.equal(method, 'cancelCopilot'); assert.equal(p.runId, recovered.runId);
    return { ...recovered, status: 'cancelled' };
  };
  await hooks.onAction('cancelRun', { dataset: { runId: recovered.runId } }, pr.key);
  assert.equal(hooks.runForPr(pr.key).status, 'cancelled');
  assert.equal(hooks.S.runs.get(old.runId).status, 'completed');
});

test('failed inline log Retry retains errors across refresh/reopen, deduplicates and recovers only its exact task', async () => {
  const { hooks, pr, window, context } = setup();
  const build = { buildId: 9002, name: 'Synthetic CI', url: 'https://example.invalid/build/9002',
    tasks: [{ name: 'Failed task', logId: 102, issues: [] }, { name: 'Additional task', logId: 103, issues: [] }] };
  const a = { ...pr, failedBuilds: [build] };
  const b = { ...pr, key: 'other:123', project: 'Other', failedBuilds: [build] };
  hooks.S.snap.prs = [a, b];
  const calls = [], key = hooks.logKey(a, 9002, 102);
  const firstError = vm.runInContext('new Error("Synthetic log HTTP 503 <transient>")', context);
  const nextError = vm.runInContext('new Error("Synthetic log HTTP 503 again")', context);
  const recovered = '2026-11-21T10:00:00.123Z Recovered synthetic log tail\n';
  let rejectRetry;
  window.MockHost.rpc = (method, p) => {
    calls.push({ method, ...p });
    if (method !== 'logTail') return Promise.resolve();
    if (p.key === b.key || p.logId === 103) return Promise.resolve(`Independent ${p.key}/${p.logId}`);
    const count = calls.filter(c => c.method === 'logTail' && c.key === a.key && c.logId === 102).length;
    if (count === 1) return Promise.reject(firstError);
    if (count === 2) return new Promise((_, reject) => { rejectRetry = reject; });
    return Promise.resolve(recovered);
  };
  hooks.renderDetail(a);
  hooks.renderDetail(b);
  await new Promise(resolve => setImmediate(resolve));
  assert.match(hooks.renderDetail(a), /Synthetic log HTTP 503 &lt;transient&gt;/);
  assert.match(hooks.renderDetail(a), /data-build="9002" data-logid="102"[^>]*>Retry log tail/);
  assert.match(hooks.renderDetail(a), /data-logid="103"[^>]*>Load log tail/);
  const otherKey = hooks.logKey(b, 9002, 102), otherContent = hooks.S.logs.get(otherKey);
  const retry = hooks.loadLog(a.key, 9002, 102);
  await hooks.loadLog(a.key, 9002, 102);
  hooks.setSnapshot({ ...hooks.S.snap, orderRevision: 1 });
  hooks.S.expanded.delete(a.key);
  hooks.renderRows();
  hooks.S.expanded.add(a.key);
  hooks.renderRows();
  assert.equal(hooks.S.logs.get(key), firstError);
  assert.match(hooks.renderDetail(a), /Synthetic log HTTP 503 &lt;transient&gt;/);
  assert.match(hooks.renderDetail(a), /data-logid="102" disabled aria-busy="true">Retry log tail/);
  assert.equal(calls.filter(c => c.key === a.key && c.logId === 102).length, 2);
  await hooks.loadLog(a.key, 9002, 103);
  assert.equal(hooks.S.logs.get(otherKey), otherContent);
  assert.match(hooks.renderDetail(a), /Independent repo:123\/103/);
  rejectRetry(nextError);
  await retry;
  assert.match(hooks.renderDetail(a), /Synthetic log HTTP 503 again/);
  assert.match(hooks.renderDetail(a), /data-logid="102"\s*>Retry log tail/);
  assert.equal(hooks.S.logLoads.size, 0);
  await hooks.loadLog(a.key, 9002, 102);
  const html = hooks.renderDetail(a);
  assert.match(html, /Recovered synthetic log tail/);
  assert.doesNotMatch(html, /Synthetic log HTTP 503|Retry log tail/);
  assert.match(html, /Timestamps/);
  assert.match(html, /Copy/);
  assert.match(html, /Open logs/);
  await hooks.onAction('copyLog', { dataset: { log: key } }, a.key);
  assert.equal(calls.at(-1).text, 'Recovered synthetic log tail\n');
  await hooks.onAction('ts', { dataset: { log: key } }, a.key);
  assert.match(hooks.renderDetail(a), /10:00:00\.123/);
  await hooks.onAction('copyLog', { dataset: { log: key } }, a.key);
  assert.equal(calls.at(-1).text, recovered);
  assert.deepEqual(calls.filter(c => c.method === 'logTail'), [
    { method: 'logTail', key: a.key, buildId: 9002, logId: 102, lines: 200 },
    { method: 'logTail', key: b.key, buildId: 9002, logId: 102, lines: 200 },
    { method: 'logTail', key: a.key, buildId: 9002, logId: 102, lines: 200 },
    { method: 'logTail', key: a.key, buildId: 9002, logId: 103, lines: 200 },
    { method: 'logTail', key: a.key, buildId: 9002, logId: 102, lines: 200 },
  ]);
  assert.equal(hooks.S.logs.get(otherKey), otherContent);
  assert.equal(hooks.S.logs.size, 3);
});

test('failed-build log tails with equal build and log ids stay separate per organization and project', async () => {
  const { hooks, pr, window } = setup();
  const fb = { buildId: 123, name: 'CI', url: 'u', tasks: [{ name: 'Task', path: '', result: 'failed', logId: 7, issues: [] }] };
  const a = { ...pr, failedBuilds: [fb] };
  const b = { ...pr, key: 'other:123', org: 'fabrikam', failedBuilds: [fb] };
  const c = { ...pr, key: 'third:123', project: 'Other', failedBuilds: [fb] };
  hooks.S.snap.prs = [a, b, c];
  const calls = [];
  window.MockHost.rpc = async (method, p) => {
    calls.push(JSON.parse(JSON.stringify([method, p])));
    if (method === 'logTail') return `tail for ${p.key}`;
  };
  const settle = () => new Promise((resolve) => setImmediate(resolve));
  for (const p of [a, b, c]) {
    assert.ok(!hooks.renderDetail(p).includes('tail for'));
    await settle();
  }
  assert.deepEqual(calls.filter(([m]) => m === 'logTail').map(([, p]) => [p.key, p.buildId, p.logId]),
    [[a.key, 123, 7], [b.key, 123, 7], [c.key, 123, 7]]);
  for (const p of [a, b, c]) {
    const html = hooks.renderDetail(p);
    assert.ok(html.includes(`tail for ${p.key}`));
    assert.equal((html.match(/tail for/g) || []).length, 1);
    const log = html.match(/data-act="copyLog" data-log="([^"]+)"/)[1];
    await hooks.onAction('copyLog', { dataset: { log } }, p.key);
    assert.equal(calls.at(-1)[1].text, `tail for ${p.key}`);
  }
  assert.equal(calls.filter(([m]) => m === 'logTail').length, 3);
});

test('merge order run size defaults to twelve and saves only positive whole numbers', async () => {
  const { hooks, window, elements } = setup();
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /id="mergeOrderRunSize"[^>]+value="12"/);
  const sizes = [];
  window.MockHost.rpc = async (method, { settings }) => {
    assert.equal(method, 'saveSettings');
    sizes.push(settings.mergeOrderRunSize);
    return settings;
  };
  for (const value of ['', '-1', '0', '1.5', '2147483648', '1', '14', '1250']) {
    elements.get('#mergeOrderRunSize').value = value;
    await hooks.onDrawerAction('save', {});
  }
  assert.deepEqual(sizes, [1, 14, 1250]);
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /id="mergeOrderRunSize"[^>]+value="1250"/);
});

test('merge order timeout renders the legacy default and saves only bounded whole minutes', async () => {
  const { hooks, window, elements } = setup();
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /id="mergeOrderGoTimeoutMinutes"[^>]+value="15"/);
  const limits = [];
  window.MockHost.rpc = async (method, { settings }) => {
    assert.equal(method, 'saveSettings');
    limits.push(settings.mergeOrderGoTimeoutMinutes);
    return settings;
  };
  for (const value of ['', '-2', '0', '1.5', '61', '1', '60']) {
    elements.get('#mergeOrderGoTimeoutMinutes').value = value;
    await hooks.onDrawerAction('save', {});
  }
  assert.deepEqual(limits, [1, 60]);
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /id="mergeOrderGoTimeoutMinutes"[^>]+value="60"/);
});

test('Completed history setting renders the legacy default, preserves zero and refuses invalid drafts', async () => {
  const { hooks, window, elements } = setup();
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /id="completedHistoryLimit"[^>]+value="100"/);
  for (const id of ['refreshSeconds', 'mergeCheckMinutes', 'triageInstructions', 'additionalTriageInstructions',
    'wslDistro', 'mergeStrategy', 'notifications', 'sound', 'deleteSourceBranch', 'transitionWorkItems'])
    elements.set('#' + id, { value: '', checked: false });
  const limits = [];
  window.MockHost.rpc = async (method, { settings }) => {
    assert.equal(method, 'saveSettings');
    limits.push(settings.completedHistoryLimit);
    return settings;
  };
  const input = elements.get('#completedHistoryLimit');
  for (const value of ['', '-1', '3.5', '2147483648']) {
    input.value = value;
    await hooks.onDrawerAction('save', {});
  }
  assert.deepEqual(limits, [], 'Invalid values do not reach the native settings save');
  for (const value of ['1250', '0']) {
    input.value = value;
    await hooks.onDrawerAction('save', {});
  }
  assert.deepEqual(limits, [1250, 0]);
  hooks.renderDrawer();
  assert.match(elements.get('#drawerBody').innerHTML, /id="completedHistoryLimit"[^>]+value="0"/);
});

test('Completed lane is opt-in read-only history: counts, warnings, filters, Open/Hide/Undo and no active actions', async () => {
  const { hooks, pr, window, elements } = setup();
  const done = { key: 'other:96', id: 96, org: pr.org, project: pr.project, repo: 'history-only', title: 'Merged change', isMine: true,
    url: 'https://dev.azure.com/contoso/Sample/_git/history-only/pullrequest/96', closed: '2026-01-02T00:00:00Z', closedBy: null };
  const friend = { ...done, key: 'other:94', id: 94, title: 'Friend change', isMine: false, author: { name: 'Riley' } };
  const lanes = () => elements.get('#laneCounters').innerHTML;
  const chip = lane => lanes().match(new RegExp(`data-lane="${lane}"[^>]*>\\s*<span class="bar"></span><span class="n">(\\d+\\+?)</span>`))[1];
  hooks.setSnapshot({ ...hooks.S.snap, completed: [], completedWarnings: [
    { org: pr.org, project: pr.project, repo: pr.repo, message: 'Checked 100 completions in this repository; some PRs may be missing.' },
  ] });
  hooks.renderHeader();
  assert.equal(chip('completed'), '0+');
  assert.equal(hooks.baseVisible().length, 1, 'All/totals remain active-only');
  hooks.S.lane = 'completed'; hooks.renderRows();
  assert.match(elements.get('#rows').innerHTML, /Checked 100 completions in this repository; some PRs may be missing\./, 'Capped history warns with zero matches');
  assert.equal(elements.get('#empty').hidden, false);
  assert.match(elements.get('#empty').innerHTML, /No loaded completed PRs match the current filters\. History may be incomplete\./);

  hooks.setSnapshot({ ...hooks.S.snap, completed: [done, friend], completedWarnings: [
    { org: done.org, project: done.project, repo: done.repo, message: 'Completed history incomplete: synthetic failure' },
  ] });
  assert.equal(chip('completed'), '2+');
  assert.match(elements.get('#rows').innerHTML, /Completed history incomplete: synthetic failure/);
  hooks.setSnapshot({ ...hooks.S.snap, completedWarnings: [] });
  hooks.renderHeader();
  assert.equal(chip('completed'), '2', 'History-only snapshot change updates the chip');
  assert.match(elements.get('#repoFilter').innerHTML, /<option value="contoso\/sample\/history-only">history-only<\/option>/);
  const rows = elements.get('#rows').innerHTML;
  assert.match(rows, /data-key="other:96" data-completed/);
  assert.doesNotMatch(rows, /data-key="repo:123"/);
  assert.deepEqual([...rows.matchAll(/data-act="([^"]+)"/g)].map(m => m[1]), ['open', 'open'], 'Only Open; no toggle or launchers');
  hooks.S.scope = 'mine'; hooks.renderHeader(); assert.equal(chip('completed'), '1');
  hooks.S.scope = 'all'; hooks.S.q = 'friend'; hooks.renderHeader(); assert.equal(chip('completed'), '1');
  hooks.S.q = ''; hooks.S.repo = 'contoso/sample/sample-service'; hooks.renderHeader(); assert.equal(chip('completed'), '0');
  hooks.S.repo = null;

  const calls = [];
  window.MockHost.rpc = async (method, p) => {
    calls.push(JSON.parse(JSON.stringify([method, p])));
    if (method === 'hide') return { ...hooks.S.settings, hidden: [p.key] };
    if (method === 'unhide') return { ...hooks.S.settings, hidden: [] };
    return {};
  };
  for (const act of ['triage', 'autocomplete', 'approve', 'toggle']) await hooks.onAction(act, {}, done.key);
  assert.deepEqual(calls, [], 'Completed keys never reach active-only actions');
  await hooks.onAction('open', {}, done.key);
  assert.deepEqual(calls.at(-1), ['openUrl', { url: done.url }]);
  await hooks.onAction('hide', {}, done.key);
  assert.deepEqual(calls.at(-1), ['hide', { key: done.key }]);
  assert.equal(chip('completed'), '1');
  assert.doesNotMatch(elements.get('#rows').innerHTML, /data-key="other:96"/);
  await hooks.undoHide();
  assert.deepEqual(calls.at(-1), ['unhide', { key: done.key }]);
  assert.equal(chip('completed'), '2');
  assert.equal(pr.lane, 'needsHuman');
  await hooks.onAction('cancelRun', { dataset: { runId: 'owned-run' } }, done.key);
  assert.deepEqual(calls.at(-1), ['cancelCopilot', { key: done.key, runId: 'owned-run' }], 'Cancel of an owned run still reaches the host');
});

test('Completed history scopes partial counts, banners and empty copy to the selected repository identity', () => {
  const { hooks, pr, elements } = setup();
  const capped = { org: pr.org, project: 'Another project', repo: pr.repo, message: 'Synthetic cap' };
  const failed = { org: 'other-org', project: pr.project, repo: pr.repo, message: 'Synthetic failure' };
  const done = { ...pr, key: 'complete:96', id: 96, title: 'Complete repo change', closed: '2026-01-02T00:00:00Z' };
  const partial = { ...done, key: 'capped:97', id: 97, title: 'Capped repo change', project: capped.project };
  hooks.S.settings.repos = [pr, capped, failed];
  hooks.S.lane = 'completed';
  hooks.setSnapshot({ ...hooks.S.snap, prs: [pr, { ...pr, key: 'capped:123', project: capped.project }],
    completed: [done, partial], completedWarnings: [capped, failed] });

  const count = () => elements.get('#laneCounters').innerHTML.match(/data-lane="completed"[^>]*>[\s\S]*?<span class="n">([^<]+)</)[1];
  const rows = () => elements.get('#rows').innerHTML;
  const empty = () => elements.get('#empty').innerHTML;
  const options = () => elements.get('#repoFilter').innerHTML;
  const select = repo => { hooks.S.repo = repo; hooks.renderHeader(); hooks.renderRows(); };
  assert.match(options(), /sample-service \(contoso\/Sample\)/);
  assert.match(options(), /sample-service \(contoso\/Another project\)/);
  assert.match(options(), /sample-service \(other-org\/Sample\)/, 'A warning-only repository is selectable');
  assert.equal(count(), '2+');
  assert.match(rows(), /Synthetic cap/);
  assert.match(rows(), /Synthetic failure/);

  select('contoso/sample/sample-service');
  assert.equal(count(), '1');
  assert.equal(hooks.baseVisible().map(p => p.key).join(), pr.key);
  assert.match(rows(), /Complete repo change/);
  assert.doesNotMatch(rows(), /Capped repo change|completed-note/);
  hooks.S.q = 'not loaded';
  hooks.renderHeader(); hooks.renderRows();
  assert.equal(count(), '0');
  assert.match(empty(), /No completed PRs from the last 7 days/);
  assert.doesNotMatch(empty(), /History may be incomplete/);
  hooks.S.q = '';

  select('contoso/another project/sample-service');
  assert.equal(count(), '1+');
  assert.match(rows(), /Synthetic cap/);
  assert.doesNotMatch(rows(), /Synthetic failure|Complete repo change/);
  select('other-org/sample/sample-service');
  assert.equal(count(), '0+');
  assert.match(rows(), /Synthetic failure/);
  assert.doesNotMatch(rows(), /Synthetic cap/);
  assert.match(empty(), /History may be incomplete/);

  hooks.S.settings.ignoreDrafts = true;
  hooks.S.scope = 'drafts';
  hooks.renderHeader(); hooks.renderRows();
  assert.equal(count(), '0');
  assert.doesNotMatch(empty(), /History may be incomplete/);
  hooks.S.scope = 'all';
  hooks.setSnapshot({ ...hooks.S.snap, completedWarnings: [capped] });
  assert.match(options(), /value="other-org\/sample\/sample-service" selected/);
  assert.equal(count(), '0');
  assert.doesNotMatch(rows(), /completed-note/);
});
