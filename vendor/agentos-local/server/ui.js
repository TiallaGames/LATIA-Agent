import { randomBytes } from 'node:crypto'
import fs from 'node:fs/promises'
import http from 'node:http'
import path from 'node:path'
import { DATA_DIR, WORKSPACE_ROOT, readJson } from './lib.js'
import {
  activateLicenseKey, deactivateLicense, getLicenseStatus,
  loadRegisteredWorkspaces, saveRegisteredWorkspaces,
} from './license.js'
import {
  loadPolicy, outputHandoffReport, readAuditEvents, readBatchDetails, savePolicy,
} from './handoff.js'
import {
  outputClean, outputList, outputPurge, outputRestore, outputScan, outputTrack,
} from './outputledger.js'
import { taskledgerList } from './taskledger.js'
import { outputReview } from './outputledger.js'
import { publishReviewEndpoint } from './review-launcher.js'

function sendJson(res, status, data) {
  const body = JSON.stringify(data)
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
  })
  res.end(body)
}

async function readBody(req, limit = 512 * 1024) {
  const chunks = []
  let size = 0
  for await (const chunk of req) {
    size += chunk.length
    if (size > limit) throw new Error('Request payload too large')
    chunks.push(chunk)
  }
  const raw = Buffer.concat(chunks).toString('utf8').trim()
  return raw ? JSON.parse(raw) : {}
}

async function summarizeOtherWorkspace(wsPath) {
  const dataDir = path.join(wsPath, '.agentos')
  const registry = await readJson(path.join(dataDir, 'outputs', 'registry.json'), null)
  const artifacts = registry?.artifacts || []
  const active = artifacts.filter((a) => a.status === 'active')
  const quarantined = artifacts.filter((a) => a.status === 'quarantined')
  const deliverables = active.filter((a) => a.kind === 'deliverable').length
  const review = active.filter((a) => a.disposition === 'review').length
  const disposable = active.filter((a) => a.disposition === 'disposable').length
  const quarantinedBytes = quarantined.reduce((s, a) => s + (a.current?.sizeBytes || 0), 0)
  let exists = false
  try { exists = (await fs.stat(wsPath)).isDirectory() } catch { exists = false }
  return {
    path: wsPath,
    label: path.basename(wsPath) || wsPath,
    exists,
    initialized: Boolean(registry),
    deliverables,
    review,
    disposable,
    quarantinedCount: quarantined.length,
    quarantinedBytes,
  }
}

function renderDashboardHtml(csrfToken) {
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width,initial-scale=1"/>
<title>AgentOS Local — Delivery Review &amp; Quarantine Vault</title>
<style>
:root{
  --bg:#0b1120;--panel:#111a2e;--panel2:#16223b;--border:#233252;
  --text:#e2e8f0;--muted:#94a3b8;--accent:#38bdf8;--accent2:#818cf8;
  --green:#22c55e;--amber:#f59e0b;--red:#ef4444;--teal:#14b8a6;
}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--text);font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;font-size:14px;line-height:1.5}
a{color:var(--accent);text-decoration:none}
.wrap{max-width:1180px;margin:0 auto;padding:20px}
header{display:flex;flex-wrap:wrap;justify-content:space-between;align-items:center;gap:14px;padding-bottom:16px;border-bottom:1px solid var(--border);margin-bottom:20px}
.brand{display:flex;align-items:center;gap:12px}
.logo{width:36px;height:36px;border-radius:10px;background:linear-gradient(135deg,#38bdf8,#818cf8);display:grid;place-items:center;font-weight:800;color:#0b1120;font-size:16px}
.brand h1{margin:0;font-size:18px;letter-spacing:-0.01em}
.brand small{color:var(--muted);font-size:12px;display:block}
.actions{display:flex;flex-wrap:wrap;gap:8px;align-items:center}
button,.btn{background:var(--panel2);color:var(--text);border:1px solid var(--border);padding:8px 13px;border-radius:8px;cursor:pointer;font-size:13px;font-weight:500;display:inline-flex;align-items:center;gap:6px}
button:hover,.btn:hover{border-color:var(--accent);color:#fff}
button.primary,.btn.primary{background:linear-gradient(135deg,#0284c7,#4f46e5);border:none;color:#fff}
button.warn{background:rgba(245,158,11,.14);border-color:rgba(245,158,11,.45);color:#fcd34d}
button.danger{background:rgba(239,68,68,.14);border-color:rgba(239,68,68,.45);color:#fca5a5}
button.good{background:rgba(34,197,94,.14);border-color:rgba(34,197,94,.45);color:#86efac}
button:disabled{opacity:.45;cursor:not-allowed}
.pill{padding:4px 10px;border-radius:999px;font-size:12px;font-weight:600;border:1px solid var(--border);background:var(--panel2)}
.pill.pro{background:rgba(129,140,248,.18);border-color:rgba(129,140,248,.5);color:#c7d2fe}
.pill.free{color:var(--muted)}
.kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(175px,1fr));gap:12px;margin-bottom:20px}
.kpi{background:var(--panel);border:1px solid var(--border);border-radius:12px;padding:14px 16px}
.kpi .label{color:var(--muted);font-size:12px;margin-bottom:4px}
.kpi .val{font-size:24px;font-weight:700;letter-spacing:-0.02em}
.kpi .sub{font-size:12px;color:var(--muted);margin-top:2px}
.tabs{display:flex;gap:6px;border-bottom:1px solid var(--border);margin-bottom:16px;flex-wrap:wrap}
.tab{background:transparent;border:none;border-bottom:2px solid transparent;border-radius:0;padding:10px 14px;color:var(--muted);font-weight:600}
.tab.active{color:var(--accent);border-bottom-color:var(--accent)}
.panel{background:var(--panel);border:1px solid var(--border);border-radius:12px;padding:18px;margin-bottom:16px}
.panel h2{margin:0 0 10px;font-size:16px}
.notice{background:rgba(56,189,248,.08);border:1px solid rgba(56,189,248,.28);border-radius:10px;padding:10px 14px;font-size:13px;color:#bae6fd;margin-bottom:14px}
.notice.warn{background:rgba(245,158,11,.08);border-color:rgba(245,158,11,.35);color:#fde68a}
table{width:100%;border-collapse:collapse;font-size:13px}
th,td{padding:9px 10px;border-bottom:1px solid var(--border);text-align:left;vertical-align:middle}
th{color:var(--muted);font-weight:600;font-size:12px;text-transform:uppercase;letter-spacing:.03em}
code{background:rgba(148,163,184,.12);padding:2px 6px;border-radius:5px;font-size:12px;font-family:ui-monospace,Consolas,monospace}
.badge{display:inline-block;padding:2px 8px;border-radius:999px;font-size:11px;font-weight:600}
.b-protected{background:rgba(34,197,94,.16);color:#86efac}
.b-review{background:rgba(245,158,11,.16);color:#fcd34d}
.b-disposable{background:rgba(56,189,248,.16);color:#7dd3fc}
.b-quarantined{background:rgba(168,85,247,.18);color:#d8b4fe}
.b-purged{background:rgba(239,68,68,.16);color:#fca5a5}
.row-actions{display:flex;gap:6px;flex-wrap:wrap}
.row-actions button{padding:4px 8px;font-size:12px}
input,textarea,select{background:#0f172a;color:var(--text);border:1px solid var(--border);border-radius:8px;padding:8px 10px;font-size:13px;width:100%}
.grid2{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:16px}
.hidden{display:none!important}
.toast{position:fixed;bottom:18px;right:18px;background:#1e293b;border:1px solid var(--accent);color:#fff;padding:12px 16px;border-radius:10px;box-shadow:0 12px 30px rgba(0,0,0,.45);max-width:440px;z-index:90}
.modal-backdrop{position:fixed;inset:0;background:rgba(2,6,23,.72);display:grid;place-items:center;z-index:100;padding:16px}
.modal{background:var(--panel);border:1px solid var(--border);border-radius:14px;max-width:640px;width:100%;padding:20px;max-height:86vh;overflow:auto}
.modal h3{margin:0 0 10px}
.mono-list{background:#0a0f1d;border:1px solid var(--border);border-radius:8px;padding:10px;max-height:220px;overflow:auto;font-family:ui-monospace,Consolas,monospace;font-size:12px;margin:10px 0}
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div class="brand">
      <div class="logo">AO</div>
      <div>
        <h1>AgentOS Local <span id="tierPill" class="pill free">Free Open Core</span></h1>
        <small id="wsLabel">Workspace: loading...</small>
      </div>
    </div>
    <div class="actions">
      <button id="btnScan" class="primary">Run Read-Only Scan</button>
      <button id="btnQuarantinePlan" class="warn">Review Quarantine Plan</button>
      <a class="btn" href="https://tialla.org/agentos/#pricing" target="_blank" rel="noreferrer" id="upgradeBtn">Upgrade Pro · $9</a>
    </div>
  </header>

  <div class="kpis">
    <div class="kpi"><div class="label">Protected Deliverables</div><div class="val" id="kDeliv">-</div><div class="sub" id="kDelivBytes">0 B</div></div>
    <div class="kpi"><div class="label">Needs Review</div><div class="val" id="kReview">-</div><div class="sub">Never auto-cleaned</div></div>
    <div class="kpi"><div class="label">Disposable Candidates</div><div class="val" id="kDisp">-</div><div class="sub" id="kDispBytes">0 B</div></div>
    <div class="kpi"><div class="label">Quarantined (Restorable)</div><div class="val" id="kQuar">-</div><div class="sub" id="kQuarBytes">0 B in vault</div></div>
    <div class="kpi"><div class="label">Task Checkpoints</div><div class="val" id="kTasks">-</div><div class="sub">Cross-session resume</div></div>
  </div>

  <div class="tabs">
    <button class="tab active" data-tab="review">Delivery Review</button>
    <button class="tab" data-tab="vault">Quarantine Vault</button>
    <button class="tab" data-tab="handoff">Handoff &amp; Audit</button>
    <button class="tab" data-tab="pro">Workspaces, Policy &amp; Pro</button>
  </div>

  <section id="tab-review" class="panel">
    <h2>本轮及累计待处理产出</h2>
    <p id="reviewSummary" style="color:var(--muted)"></p>
    <p>关闭窗口或选择“稍后处理”会保留记录，下次继续审核。登记和延期均不会删除文件。</p>
    <div id="reviewQueue" style="overflow:auto;margin-bottom:24px"></div>
    <div class="notice">
      <strong>Human-in-the-Loop Safety:</strong> Read-only scans never move or delete files. Quarantine moves disposable items to <code>.agentos/quarantine</code> so you can restore anytime. Disk space is only freed after a separate irreversible Purge confirmation.
    </div>
    <div style="display:flex;justify-content:space-between;align-items:center;gap:10px;margin-bottom:10px;flex-wrap:wrap">
      <h2 style="margin:0">Tracked &amp; Scanned Workspace Outputs</h2>
      <div style="display:flex;gap:8px;align-items:center">
        <select id="filterDisp" style="width:auto">
          <option value="all">All dispositions</option>
          <option value="protected">Protected</option>
          <option value="review">Needs Review</option>
          <option value="disposable">Disposable</option>
        </select>
        <button id="btnRefresh">Refresh</button>
      </div>
    </div>
    <div style="overflow:auto">
      <table>
        <thead><tr><th>Path</th><th>Kind</th><th>Disposition</th><th>Size</th><th>Reason &amp; Source</th><th>Actions</th></tr></thead>
        <tbody id="outputsBody"><tr><td colspan="6" style="color:var(--muted)">Loading workspace ledger...</td></tr></tbody>
      </table>
    </div>
  </section>

  <section id="tab-vault" class="panel hidden">
    <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:12px;flex-wrap:wrap;gap:10px">
      <h2 style="margin:0">Quarantine Vault (Reversible Staging)</h2>
      <button id="btnPurgePreview" class="danger">Preview Permanent Purge (0+ days)</button>
    </div>
    <div class="notice warn">
      Quarantined files stay intact inside <code>.agentos/quarantine</code> until you explicitly purge them. Restoring refuses to overwrite any new file created at the original path.
    </div>
    <div id="batchesList" style="display:grid;gap:12px"></div>
  </section>

  <section id="tab-handoff" class="panel hidden">
    <div class="grid2">
      <div>
        <h2>Delivery &amp; Artifact Handoff Export</h2>
        <p style="color:var(--muted);margin-top:0">Generate a verifiable manifest with SHA-256 fingerprints, deliverable protection status, and quarantine audit summary.</p>
        <div style="display:flex;gap:8px;flex-wrap:wrap;margin-bottom:14px">
          <button onclick="exportHandoff('json')">Export JSON (Free)</button>
          <button onclick="exportHandoff('markdown')">Export Markdown (Free)</button>
          <button class="primary" onclick="exportHandoff('html')">Export HTML Certificate (Pro)</button>
        </div>
        <div id="handoffResult" style="font-size:13px;color:var(--muted)"></div>
        <h2 style="margin-top:20px">TaskLedger Checkpoints</h2>
        <div id="tasksList"></div>
      </div>
      <div>
        <h2>Recent Audit Trail (<code>audit.jsonl</code>)</h2>
        <div id="auditList" class="mono-list" style="max-height:380px"></div>
      </div>
    </div>
  </section>

  <section id="tab-pro" class="panel hidden">
    <div class="grid2">
      <div>
        <h2>Offline Pro License Activation</h2>
        <p style="color:var(--muted);margin-top:0">AgentOS Local verifies Ed25519 signed keys <strong>100% offline</strong> with zero telemetry. Keys are stored in your home folder (<code>~/.agentos/license.json</code>), never inside project repos.</p>
        <div id="licenseCard" class="notice">Checking license status...</div>
        <label style="display:block;font-size:12px;color:var(--muted);margin-bottom:6px">Paste License Key (<code>AOS1....</code>)</label>
        <textarea id="licenseInput" rows="3" placeholder="AOS1.eyJ2IjoxLCJwbGFuIjoicHJvIi..."></textarea>
        <div style="display:flex;gap:8px;margin-top:10px;flex-wrap:wrap">
          <button id="btnActivate" class="primary">Activate Offline Key</button>
          <button id="btnDeactivate" class="danger hidden">Remove Key</button>
          <a class="btn" href="https://tialla.org/agentos/#pricing" target="_blank" rel="noreferrer">Buy Founding Pro ($9) / Team ($25)</a>
        </div>
      </div>
      <div>
        <h2>Multi-Workspace Portfolio Hub <span class="pill pro">Pro</span></h2>
        <p style="color:var(--muted);margin-top:0">Monitor deliverables, review queues, and quarantine vaults across all your AI project directories.</p>
        <div style="display:flex;gap:8px;margin-bottom:10px">
          <input id="newWsPath" placeholder="Absolute path to another workspace (e.g. D:\\Projects\\my-app)"/>
          <button id="btnAddWs">Add</button>
        </div>
        <div id="wsPortfolio"></div>
      </div>
    </div>
    <hr style="border:none;border-top:1px solid var(--border);margin:20px 0"/>
    <h2>Custom Workspace Protection Policy (<code>.agentos/policy.json</code>) <span class="pill pro">Pro</span></h2>
    <div class="grid2">
      <div>
        <label style="font-size:12px;color:var(--muted)">Extra Protected Path Prefixes (one per line)</label>
        <textarea id="polPaths" rows="4" placeholder="deliverables/\nclient-exports/"></textarea>
      </div>
      <div>
        <label style="font-size:12px;color:var(--muted)">Extra Protected Extensions (comma-separated, e.g. .psd,.blend)</label>
        <input id="polExts" placeholder=".psd, .fig, .unity"/>
        <div style="display:flex;gap:10px;margin-top:10px">
          <div style="flex:1"><label style="font-size:12px;color:var(--muted)">Default TTL (hours)</label><input id="polTtl" type="number" value="24"/></div>
          <div style="flex:1"><label style="font-size:12px;color:var(--muted)">Purge Grace (days)</label><input id="polGrace" type="number" value="7"/></div>
        </div>
        <button id="btnSavePolicy" class="primary" style="margin-top:10px">Save Policy</button>
      </div>
    </div>
  </section>
</div>

<div id="modalHost" class="modal-backdrop hidden"></div>
<div id="toastHost" class="toast hidden"></div>

<script>
const CSRF = ${JSON.stringify(csrfToken)};
let state = null;
let lastScanItems = [];

function fmtBytes(n){
  n = Number(n||0);
  if(n<1024) return n+' B';
  if(n<1048576) return (n/1024).toFixed(1)+' KB';
  if(n<1073741824) return (n/1048576).toFixed(2)+' MB';
  return (n/1073741824).toFixed(2)+' GB';
}
function esc(s){return String(s??'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]))}
function toast(msg){
  const el=document.getElementById('toastHost');
  el.textContent=msg;el.classList.remove('hidden');
  clearTimeout(window.__t);window.__t=setTimeout(()=>el.classList.add('hidden'),4500);
}
async function api(url, opts={}){
  const res = await fetch(url, {
    ...opts,
    headers: { 'Content-Type':'application/json', 'X-AgentOS-Token': CSRF, ...(opts.headers||{}) },
  });
  const data = await res.json();
  if(!res.ok) throw new Error(data.error || ('HTTP '+res.status));
  return data;
}

document.querySelectorAll('.tab').forEach(btn=>{
  btn.onclick=()=>{
    document.querySelectorAll('.tab').forEach(b=>b.classList.remove('active'));
    btn.classList.add('active');
    ['review','vault','handoff','pro'].forEach(id=>{
      document.getElementById('tab-'+id).classList.toggle('hidden', btn.dataset.tab!==id);
    });
  };
});

function renderReviewQueue(){
  const queue=state.reviewQueue||{items:[],pendingCount:0,deferredCount:0,keptCount:0};
  document.getElementById('reviewSummary').textContent='待审核 '+queue.pendingCount+' 项 · 延期 '+queue.deferredCount+' 项 · 已选择保留 '+queue.keptCount+' 项';
  document.getElementById('reviewQueue').innerHTML=queue.items.length?'<table><thead><tr><th>文件</th><th>用途与依据</th><th>体积</th><th>状态</th><th>处理</th></tr></thead><tbody>'+queue.items.map((item,index)=>
    '<tr><td><code>'+esc(item.path)+'</code><br/><small>'+esc(item.taskId)+'</small></td><td>'+esc(item.reason)+'</td><td>'+fmtBytes(item.current?.sizeBytes||0)+'</td><td>'+esc(({pending:'待审核',deferred:'稍后处理',kept:'保留'})[item.reviewState]||'待审核')+'</td><td>'+
    '<button data-review-index="'+index+'" data-review-action="deferred">稍后处理</button> <button data-review-index="'+index+'" data-review-action="kept">保留</button> <button data-review-index="'+index+'" data-review-action="pending">重新审核</button>'+
    (item.disposition==='disposable'&&item.reviewState==='pending'?' <button data-review-index="'+index+'" data-review-action="clean">移入隔离区</button>':'')+'</td></tr>').join('')+'</tbody></table>':'<p>目前没有需要审核的文件。</p>';
  document.querySelectorAll('[data-review-index]').forEach(button=>button.onclick=async()=>{
    const item=queue.items[Number(button.dataset.reviewIndex)];
    try{
      if(button.dataset.reviewAction==='clean'){
        const plan=await api('/api/clean/plan',{method:'POST',body:JSON.stringify({paths:[item.path]})});
        if(!plan.planned)throw new Error(plan.message||'文件需要重新登记后审核');
        openModal('<h3>确认移入隔离区？</h3><p>'+esc(item.path)+'</p><p>体积 '+fmtBytes(plan.totalBytes)+'。可恢复，暂不释放磁盘空间。</p><button id="reviewConfirmClean">确认移入隔离区</button>');
        document.getElementById('reviewConfirmClean').onclick=async()=>{
          try{await api('/api/clean/apply',{method:'POST',body:JSON.stringify({planId:plan.planId,approvalDigest:plan.approvalDigest})});closeModal();await refresh()}catch(e){toast(e.message)}
        };
      }else{
        await api('/api/review/decide',{method:'POST',body:JSON.stringify({path:item.path,fingerprint:item.current.fingerprint,decision:button.dataset.reviewAction})});
        await refresh();
      }
    }catch(e){toast(e.message)}
  });
}
function render(){
  if(!state) return;
  renderReviewQueue();
  const lic = state.license;
  const pill = document.getElementById('tierPill');
  if(lic.valid){
    pill.textContent = lic.tier==='team' ? 'Team Licensed ('+lic.seats+' seats)' : 'Pro Licensed (Offline Verified)';
    pill.className = 'pill pro';
    document.getElementById('upgradeBtn').classList.add('hidden');
    document.getElementById('btnDeactivate').classList.remove('hidden');
    document.getElementById('licenseCard').innerHTML = '<strong>Active '+esc(lic.tier.toUpperCase())+' License</strong> · Verified offline via Ed25519 · Order <code>'+esc(lic.orderId||'local')+'</code> · Updates until <code>'+esc((lic.updatesUntil||'').slice(0,10))+'</code>';
  }else{
    pill.textContent = 'Free Open Core';
    pill.className = 'pill free';
    document.getElementById('upgradeBtn').classList.remove('hidden');
    document.getElementById('btnDeactivate').classList.add('hidden');
    document.getElementById('licenseCard').innerHTML = 'Running <strong>Free Open Core (MIT)</strong>. All 19 MCP tools, single-workspace review, quarantine, and restore are free forever. Upgrade to Pro for multi-workspace portfolio hub, branded HTML Handoff Certificates, and custom policies.';
  }
  document.getElementById('wsLabel').textContent = 'Workspace: '+state.workspaceRoot;

  const active = state.outputs.artifacts.filter(a=>a.status==='active');
  const quar = state.outputs.artifacts.filter(a=>a.status==='quarantined');
  const deliv = active.filter(a=>a.kind==='deliverable' || a.disposition==='protected');
  const rev = active.filter(a=>a.disposition==='review');
  const disp = active.filter(a=>a.disposition==='disposable');

  // Merge read-only scan discoveries not yet in registry
  const trackedPaths = new Set(state.outputs.artifacts.map(a=>a.path));
  const extraScanned = lastScanItems.filter(i=>!trackedPaths.has(i.path)).map(i=>({
    path:i.path, kind:i.kind, disposition:i.disposition, reason:i.reason, source:'scan:'+i.source,
    current:{sizeBytes:i.sizeBytes}, status:'scanned'
  }));
  const combined = [...active.map(a=>({...a, source:'registry'})), ...extraScanned];
  const dispAll = combined.filter(x=>x.disposition==='disposable').filter((item,index,all)=>!all.some(parent=>parent!==item&&item.path.startsWith(parent.path+'/')));

  document.getElementById('kDeliv').textContent = deliv.length;
  document.getElementById('kDelivBytes').textContent = fmtBytes(deliv.reduce((s,x)=>s+(x.current?.sizeBytes||0),0));
  document.getElementById('kReview').textContent = combined.filter(x=>x.disposition==='review').length;
  document.getElementById('kDisp').textContent = dispAll.length;
  document.getElementById('kDispBytes').textContent = fmtBytes(dispAll.reduce((s,x)=>s+(x.current?.sizeBytes||0),0));
  document.getElementById('kQuar').textContent = quar.length;
  document.getElementById('kQuarBytes').textContent = fmtBytes(quar.reduce((s,x)=>s+(x.current?.sizeBytes||0),0))+' in vault';
  document.getElementById('kTasks').textContent = state.tasks.length;

  const filt = document.getElementById('filterDisp').value;
  const rows = combined.filter(x=>filt==='all' || x.disposition===filt);
  const tbody = document.getElementById('outputsBody');
  if(!rows.length){
    tbody.innerHTML = '<tr><td colspan="6" style="color:var(--muted)">No items match. Click "Run Read-Only Scan" or let your AI agent run <code>output_finalize</code>.</td></tr>';
  }else{
    tbody.innerHTML = rows.map(item=>\`<tr>
      <td><code>\${esc(item.path)}</code>\${item.current?.fingerprint?'<br/><small style="color:var(--muted)">sha256: '+esc(item.current.fingerprint.slice(0,12))+'</small>':''}</td>
      <td>\${esc(item.kind||'unknown')}</td>
      <td><span class="badge b-\${esc(item.disposition)}">\${esc(item.disposition)}</span></td>
      <td>\${fmtBytes(item.current?.sizeBytes||0)}</td>
      <td>\${esc(item.reason||'')}<br/><small style="color:var(--muted)">\${esc(item.source||'')}</small></td>
      <td class="row-actions">
        <button class="good" onclick="reclassify(\${JSON.stringify(item.path)},'protected')">Protect</button>
        <button onclick="reclassify(\${JSON.stringify(item.path)},'review')">Review</button>
        <button class="warn" onclick="reclassify(\${JSON.stringify(item.path)},'disposable')">Disposable</button>
      </td>
    </tr>\`).join('');
  }

  // Quarantine Vault
  const bHost = document.getElementById('batchesList');
  if(!state.batches.length){
    bHost.innerHTML = '<div style="color:var(--muted)">No quarantine batches yet.</div>';
  }else{
    bHost.innerHTML = state.batches.map(b=>{
      const restorable = (b.items||[]).filter(i=>i.status==='quarantined');
      return \`<div style="border:1px solid var(--border);border-radius:10px;padding:14px;background:var(--panel2)">
        <div style="display:flex;justify-content:space-between;align-items:center;gap:10px;flex-wrap:wrap">
          <div><strong><code>\${esc(b.batchId)}</code></strong> <span class="badge b-\${esc(b.status==='closed'?'protected':'quarantined')}">\${esc(b.status)}</span>
            <small style="color:var(--muted);margin-left:8px">\${esc(b.createdAt)}</small></div>
          <div>\${restorable.length ? '<button class="good" onclick="restoreBatch('+JSON.stringify(b.batchId)+')">Restore All ('+restorable.length+')</button>' : ''}</div>
        </div>
        <div class="mono-list">\${(b.items||[]).map(i=>\`[\${esc(i.status)}] \${esc(i.path)} (\${fmtBytes(i.sizeBytes)})\`).join('\\n')}</div>
      </div>\`;
    }).join('');
  }

  // Tasks & Audit
  document.getElementById('tasksList').innerHTML = state.tasks.length
    ? state.tasks.map(t=>\`<div style="border:1px solid var(--border);border-radius:8px;padding:10px;margin-bottom:8px"><strong>\${esc(t.taskId)}</strong> (rev \${t.revision})<div style="color:var(--muted);font-size:12px">\${esc(t.objective)}</div></div>\`).join('')
    : '<div style="color:var(--muted)">No TaskLedger checkpoints yet.</div>';
  document.getElementById('auditList').textContent = state.audit.length
    ? state.audit.map(e=>\`\${e.at||''}  \${(e.event||'').toUpperCase().padEnd(12)} \${JSON.stringify(e)}\`).join('\\n')
    : 'No audit events recorded yet.';

  // Workspaces portfolio
  const wsHost = document.getElementById('wsPortfolio');
  wsHost.innerHTML = state.workspaces.map(w=>\`<div style="border:1px solid var(--border);border-radius:8px;padding:10px;margin-bottom:8px;background:var(--panel2)">
    <div style="display:flex;justify-content:space-between"><strong>\${esc(w.label)}</strong><small style="color:var(--muted)">\${w.initialized?'Active':'Not scanned'}</small></div>
    <div style="font-size:12px;color:var(--muted);margin:3px 0"><code>\${esc(w.path)}</code></div>
    <div style="font-size:12px">Deliverables: <strong>\${w.deliverables}</strong> · Review: <strong>\${w.review}</strong> · Disposable: <strong>\${w.disposable}</strong> · Vault: <strong>\${fmtBytes(w.quarantinedBytes)}</strong></div>
  </div>\`).join('');

  // Policy fields
  document.getElementById('polPaths').value = (state.policy.extraProtectedPaths||[]).join('\\n');
  document.getElementById('polExts').value = (state.policy.extraProtectedExtensions||[]).join(', ');
  document.getElementById('polTtl').value = state.policy.defaultTtlHours ?? 24;
  document.getElementById('polGrace').value = state.policy.purgeGraceDays ?? 7;
}

async function refresh(){
  state = await api('/api/overview');
  render();
}

async function reclassify(filePath, disposition){
  try{
    const kind = disposition==='protected' ? 'deliverable' : disposition==='disposable' ? 'scratch' : 'unknown';
    await api('/api/track', { method:'POST', body: JSON.stringify({ path:filePath, kind, disposition, reason:'Human review classification in AgentOS Local UI' }) });
    toast('Updated '+filePath+' -> '+disposition);
    await refresh();
  }catch(e){ toast('Error: '+e.message); }
}

async function restoreBatch(batchId){
  try{
    const res = await api('/api/restore', { method:'POST', body: JSON.stringify({ batchId }) });
    toast('Restored '+res.restored+' item(s) safely!');
    await refresh();
  }catch(e){ toast('Restore blocked: '+e.message); }
}

async function exportHandoff(format){
  try{
    const res = await api('/api/handoff', { method:'POST', body: JSON.stringify({ format }) });
    document.getElementById('handoffResult').innerHTML = 'Saved <code>'+esc(res.reportPath)+'</code> · Digest <code>'+esc(res.manifestDigest.slice(0,16))+'</code>';
    toast('Exported '+format.toUpperCase()+' handoff report!');
  }catch(e){ toast(e.message); }
}

function closeModal(){ document.getElementById('modalHost').classList.add('hidden'); }
function openModal(html){
  const m=document.getElementById('modalHost');
  m.innerHTML='<div class="modal">'+html+'</div>';
  m.classList.remove('hidden');
}

document.getElementById('btnRefresh').onclick = refresh;
document.getElementById('filterDisp').onchange = render;

document.getElementById('btnScan').onclick = async ()=>{
  try{
    const btn = document.getElementById('btnScan');
    btn.disabled = true; btn.textContent = 'Scanning (read-only)...';
    const res = await api('/api/scan', { method:'POST', body: JSON.stringify({ minAgeMinutes: 0 }) });
    lastScanItems = res.items || [];
    toast('Read-only scan complete: '+res.itemCount+' candidate(s) ('+fmtBytes(res.totalBytes)+'), '+res.visitedEntries+' entries visited.');
    await refresh();
  }catch(e){ toast('Scan error: '+e.message); }
  finally{ const b=document.getElementById('btnScan'); b.disabled=false; b.textContent='Run Read-Only Scan'; }
};

document.getElementById('btnQuarantinePlan').onclick = async ()=>{
  try{
    const trackedPaths = state.outputs.artifacts.filter(a=>a.status==='active'&&a.disposition==='disposable'&&!['kept','deferred'].includes(a.userReview?.state)).map(a=>a.path);
    const scannedPaths = lastScanItems.filter(i=>i.disposition==='disposable').map(i=>i.path);
    const paths = [...new Set([...trackedPaths, ...scannedPaths])];
    if(!paths.length){ toast('No disposable items ready for quarantine. Mark items Disposable or Run Read-Only Scan first.'); return; }
    const plan = await api('/api/clean/plan', { method:'POST', body: JSON.stringify({ paths }) });
    if(!plan.planned){ toast(plan.message || 'No eligible disposable items.'); return; }
    openModal(\`<h3>Approve Reversible Quarantine</h3>
      <p style="color:var(--muted)">Review the exact items below. Confirming moves them to <code>.agentos/quarantine</code> (fully restorable; disk space is not yet freed).</p>
      <div><strong>Plan ID:</strong> <code>\${esc(plan.planId)}</code> · <strong>Items:</strong> \${plan.itemCount} · <strong>Total:</strong> \${fmtBytes(plan.totalBytes)}</div>
      <div class="mono-list">\${plan.items.map(i=>\`\${esc(i.path)}  (\${fmtBytes(i.sizeBytes)})  sha256:\${esc(i.fingerprint.slice(0,12))}\`).join('\\n')}</div>
      <div style="display:flex;justify-content:flex-end;gap:8px">
        <button onclick="closeModal()">Cancel</button>
        <button class="warn" id="confirmQuarBtn">Approve &amp; Move to Quarantine</button>
      </div>\`);
    document.getElementById('confirmQuarBtn').onclick = async ()=>{
      try{
        const applied = await api('/api/clean/apply', { method:'POST', body: JSON.stringify({ planId:plan.planId, approvalDigest:plan.approvalDigest }) });
        closeModal();
        toast('Quarantined '+applied.quarantined+' item(s) into batch '+applied.batchId+' (restorable anytime).');
        lastScanItems = [];
        await refresh();
      }catch(e){ toast('Quarantine error: '+e.message); }
    };
  }catch(e){ toast('Plan error: '+e.message); }
};

document.getElementById('btnPurgePreview').onclick = async ()=>{
  try{
    const plan = await api('/api/purge/plan', { method:'POST', body: JSON.stringify({ olderThanDays: 0 }) });
    if(!plan.planned){ toast(plan.message || 'No quarantined items eligible for purge.'); return; }
    openModal(\`<h3 style="color:#fca5a5">Irreversible Permanent Purge</h3>
      <div class="notice warn"><strong>Warning:</strong> This permanently deletes quarantined items from disk and CANNOT be undone.</div>
      <div><strong>Plan ID:</strong> <code>\${esc(plan.planId)}</code> · <strong>Items:</strong> \${plan.itemCount} · <strong>Space to Free:</strong> \${fmtBytes(plan.totalBytes)}</div>
      <div class="mono-list">\${plan.items.map(i=>\`\${esc(i.path)}  (\${fmtBytes(i.sizeBytes)})\`).join('\\n')}</div>
      <label style="font-size:12px;color:var(--muted)">Type <code>PURGE</code> to unlock permanent deletion:</label>
      <input id="purgeConfirmTxt" placeholder="PURGE" style="margin:6px 0 12px"/>
      <div style="display:flex;justify-content:flex-end;gap:8px">
        <button onclick="closeModal()">Cancel</button>
        <button class="danger" id="confirmPurgeBtn" disabled>Permanently Delete</button>
      </div>\`);
    const inp = document.getElementById('purgeConfirmTxt');
    const btn = document.getElementById('confirmPurgeBtn');
    inp.oninput = ()=>{ btn.disabled = inp.value.trim() !== 'PURGE'; };
    btn.onclick = async ()=>{
      try{
        const res = await api('/api/purge/apply', { method:'POST', body: JSON.stringify({ planId:plan.planId, approvalDigest:plan.approvalDigest }) });
        closeModal();
        toast('Permanently purged '+res.purged+' item(s), freed '+fmtBytes(res.freedBytes)+'.');
        await refresh();
      }catch(e){ toast('Purge error: '+e.message); }
    };
  }catch(e){ toast('Purge preview error: '+e.message); }
};

document.getElementById('btnActivate').onclick = async ()=>{
  try{
    const key = document.getElementById('licenseInput').value.trim();
    const res = await api('/api/license/activate', { method:'POST', body: JSON.stringify({ key }) });
    document.getElementById('licenseInput').value = '';
    toast('Activated '+res.tier.toUpperCase()+' license offline!');
    await refresh();
  }catch(e){ toast(e.message); }
};
document.getElementById('btnDeactivate').onclick = async ()=>{
  await api('/api/license/deactivate', { method:'POST', body:'{}' });
  toast('License removed.');
  await refresh();
};
document.getElementById('btnAddWs').onclick = async ()=>{
  try{
    const p = document.getElementById('newWsPath').value.trim();
    if(!p) return;
    await api('/api/workspaces/add', { method:'POST', body: JSON.stringify({ path: p }) });
    document.getElementById('newWsPath').value = '';
    toast('Workspace added to portfolio!');
    await refresh();
  }catch(e){ toast(e.message); }
};
document.getElementById('btnSavePolicy').onclick = async ()=>{
  try{
    const extraProtectedPaths = document.getElementById('polPaths').value.split(/\\r?\\n/).map(s=>s.trim()).filter(Boolean);
    const extraProtectedExtensions = document.getElementById('polExts').value.split(',').map(s=>s.trim()).filter(Boolean);
    const defaultTtlHours = Number(document.getElementById('polTtl').value || 24);
    const purgeGraceDays = Number(document.getElementById('polGrace').value || 7);
    await api('/api/policy', { method:'POST', body: JSON.stringify({ extraProtectedPaths, extraProtectedExtensions, defaultTtlHours, purgeGraceDays }) });
    toast('Saved .agentos/policy.json');
    await refresh();
  }catch(e){ toast(e.message); }
};

refresh();
</script>
</body>
</html>`
}

export async function startReviewUi({ port = 4318 } = {}) {
  const instanceId = randomBytes(20).toString('hex')
  const csrfToken = randomBytes(24).toString('hex')
  const html = renderDashboardHtml(csrfToken)

  const server = http.createServer(async (req, res) => {
    try {
      const origin = `http://127.0.0.1:${server.address().port}`
      if (req.headers.host !== `127.0.0.1:${server.address().port}` || (req.headers.origin && req.headers.origin !== origin)) {
        sendJson(res, 403, { error: 'Local review origin required' })
        return
      }
      const url = new URL(req.url || '/', 'http://127.0.0.1')
      if (req.method === 'GET' && url.pathname === '/') {
        res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' })
        res.end(html)
        return
      }
      if (req.method === 'GET' && url.pathname === '/api/health') {
        sendJson(res, 200, { ok: true, version: '0.5.0', instanceId, workspaceRoot: WORKSPACE_ROOT })
        return
      }
      if (req.method === 'GET' && url.pathname === '/api/overview') {
        const [license, outputs, batches, tasksResult, audit, policy, regWorkspaces] = await Promise.all([
          getLicenseStatus(),
          outputList({}),
          readBatchDetails(DATA_DIR),
          taskledgerList(),
          readAuditEvents(60, DATA_DIR),
          loadPolicy(DATA_DIR),
          loadRegisteredWorkspaces(WORKSPACE_ROOT),
        ])
        const workspaces = await Promise.all(regWorkspaces.map((w) => summarizeOtherWorkspace(w.path)))
        sendJson(res, 200, {
          workspaceRoot: WORKSPACE_ROOT,
          reviewQueue: await outputReview(),
          license,
          outputs,
          batches,
          tasks: tasksResult.tasks || [],
          audit,
          policy,
          workspaces,
        })
        return
      }
      if (req.method === 'POST') {
        if (req.headers['x-agentos-token'] !== csrfToken) {
          sendJson(res, 403, { error: 'Invalid CSRF token' })
          return
        }
        const body = await readBody(req)
        if (url.pathname === '/api/review/decide') {
          sendJson(res, 200, await outputReview({ ...body, action: 'decide' }))
          return
        }
        if (url.pathname === '/api/scan') {
          sendJson(res, 200, await outputScan({ projectPath: '.', minAgeMinutes: body.minAgeMinutes ?? 0, includeProtected: Boolean(body.includeProtected) }))
          return
        }
        if (url.pathname === '/api/track') {
          sendJson(res, 200, await outputTrack(body))
          return
        }
        if (url.pathname === '/api/clean/plan') {
          sendJson(res, 200, await outputClean({ paths: body.paths, dryRun: true }))
          return
        }
        if (url.pathname === '/api/clean/apply') {
          sendJson(res, 200, await outputClean({ dryRun: false, planId: body.planId, approvalDigest: body.approvalDigest }))
          return
        }
        if (url.pathname === '/api/restore') {
          sendJson(res, 200, await outputRestore({ batchId: body.batchId, paths: body.paths }))
          return
        }
        if (url.pathname === '/api/purge/plan') {
          sendJson(res, 200, await outputPurge({ olderThanDays: body.olderThanDays ?? 0, dryRun: true }))
          return
        }
        if (url.pathname === '/api/purge/apply') {
          sendJson(res, 200, await outputPurge({ dryRun: false, planId: body.planId, approvalDigest: body.approvalDigest }))
          return
        }
        if (url.pathname === '/api/handoff') {
          sendJson(res, 200, await outputHandoffReport({ format: body.format || 'markdown', taskId: body.taskId }))
          return
        }
        if (url.pathname === '/api/license/activate') {
          sendJson(res, 200, await activateLicenseKey(body.key))
          return
        }
        if (url.pathname === '/api/license/deactivate') {
          sendJson(res, 200, await deactivateLicense())
          return
        }
        if (url.pathname === '/api/workspaces/add') {
          const lic = await getLicenseStatus()
          if (!lic.valid || !lic.features.multiWorkspace) {
            sendJson(res, 402, { error: 'Multi-Workspace Portfolio Hub requires AgentOS Local Pro ($9 Founding). Visit https://tialla.org/agentos/#pricing' })
            return
          }
          const resolved = path.resolve(String(body.path || ''))
          if (!(await fs.stat(resolved)).isDirectory()) throw new Error('Workspace path must be an existing directory')
          const current = await loadRegisteredWorkspaces(WORKSPACE_ROOT)
          current.push({ path: resolved, label: path.basename(resolved) })
          await saveRegisteredWorkspaces(current)
          sendJson(res, 200, { added: resolved })
          return
        }
        if (url.pathname === '/api/policy') {
          sendJson(res, 200, await savePolicy(body, DATA_DIR))
          return
        }
      }
      sendJson(res, 404, { error: 'Not found' })
    } catch (error) {
      sendJson(res, 400, { error: error.message || 'Request failed' })
    }
  })

  await new Promise((resolve, reject) => {
    server.once('error', reject)
    server.listen(port, '127.0.0.1', resolve)
  })
  await publishReviewEndpoint(server, instanceId)
  return server
}
