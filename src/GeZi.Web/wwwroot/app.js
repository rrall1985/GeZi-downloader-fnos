/* GeZi Web — 鸽子下载飞牛版前端 */
const $ = (id) => document.getElementById(id);
const CRED_FIELDS = {
  Quark: [
    ['quarkCookie', '夸克登录 Cookie（含 __puus）'],
  ],
  Uc: [
    ['ucCookie', 'UC 网盘登录 Cookie（含 __puus）'],
  ],
  Aliyun: [
    ['refreshToken', 'refresh_token（可选）'],
    ['accessToken', 'access_token（网页登录获取）'],
    ['aliyunDeviceId', '设备 ID（可选）'],
    ['aliyunDevicePrivateKey', '设备私钥（64 hex，可选）'],
  ],
  Xunlei: [
    ['panToken', 'pan_token（Authorization Bearer）'],
    ['captchaToken', 'x-captcha-token（可选）'],
    ['deviceId', '设备 ID（可选）'],
  ],
};
const STATE_TEXT = {
  queued: '排队中', downloading: '下载中', paused: '已暂停',
  completed: '已完成', cancelled: '已取消', error: '失败',
};

let accounts = [];
let currentShare = null;
let currentEntries = [];
let qrPollTimer = null;

function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c =>
    ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
function fmtSize(n) {
  if (!n || n <= 0) return '—';
  const u = ['B', 'KB', 'MB', 'GB', 'TB'];
  let i = 0, v = n;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return v.toFixed(i === 0 ? 0 : 1) + ' ' + u[i];
}
function fmtSpeed(n) { return n > 0 ? fmtSize(n) + '/s' : '—'; }
function toast(msg, isErr = false) {
  const el = $('toast');
  el.textContent = msg;
  el.className = 'toast' + (isErr ? ' err' : '');
  clearTimeout(toast._t);
  toast._t = setTimeout(() => el.classList.add('hidden'), 4000);
}
async function api(path, opts = {}) {
  const res = await fetch('api/' + path, {
    headers: { 'Content-Type': 'application/json' },
    ...opts,
  });
  const text = await res.text();
  let data;
  try { data = text ? JSON.parse(text) : {}; } catch { data = { error: text }; }
  if (!res.ok) throw new Error(data.error || data.message || `请求失败 (${res.status})`);
  return data;
}
function post(path, body) {
  return api(path, { method: 'POST', body: JSON.stringify(body || {}) });
}

function initTheme() {
  const saved = localStorage.getItem('gezi-theme');
  const dark = saved ? saved === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches;
  document.documentElement.dataset.theme = dark ? 'dark' : 'light';
}
$('themeBtn').onclick = () => {
  const next = document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark';
  document.documentElement.dataset.theme = next;
  localStorage.setItem('gezi-theme', next);
};

async function loadStatus() {
  try {
    const s = await api('status');
    $('statusBadge').textContent =
      `${s.opensslAvailable ? 'OpenSSL ' + (s.opensslVersion || '3.5+').split(' ')[1] : 'OpenSSL 不可用'} · 并发预算 ${s.recommendedGlobalConcurrency}`;
  } catch (e) {
    $('statusBadge').textContent = '服务连接异常';
  }
}

async function loadAccounts() {
  accounts = await api('accounts');
  const list = $('accountList');
  if (!accounts.length) {
    list.innerHTML = '<div class="account-empty">还没有账号，点击「添加账号」或「夸克扫码登录」开始。</div>';
  } else {
    list.innerHTML = accounts.map(a => `
      <div class="account-item">
        <div>
          <div class="name">${esc(a.label)}</div>
          <div class="meta">${esc(a.kindName)} · ${a.hasCredential ? '凭据已加密保存' : '凭据缺失'}</div>
        </div>
        <button class="btn danger sm" data-id="${esc(a.id)}">删除</button>
      </div>`).join('');
    list.querySelectorAll('button[data-id]').forEach(b => b.onclick = async () => {
      if (!confirm('确认删除这个账号？')) return;
      await api('accounts/' + encodeURIComponent(b.dataset.id), { method: 'DELETE' });
      toast('已删除账号');
      await refreshAll();
    });
  }
  const sel = $('parseAccount');
  const old = sel.value;
  sel.innerHTML = accounts.map(a =>
    `<option value="${esc(a.id)}">${esc(a.kindName)} · ${esc(a.label)}</option>`).join('');
  if (accounts.some(a => a.id === old)) sel.value = old;
}

function renderCredFields() {
  const kind = $('accKind').value;
  const defs = CRED_FIELDS[kind] || [];
  $('credFields').innerHTML = defs.map(([key, label]) => `
    <div class="field">
      <label for="f_${key}">${esc(label)}</label>
      <input id="f_${key}" data-key="${key}" type="text" autocomplete="off" />
    </div>`).join('');
  $('credHint').textContent = {
    Quark: 'Cookie 可从浏览器 F12 → Network → 任意 pan.quark.cn 请求头中复制；也支持上方的扫码登录。',
    Uc: 'UC 网盘 Cookie（__puus），注意与夸克 Cookie 不同。',
    Aliyun: '网页登录后从浏览器存储或抓包获取 access_token；设备签名两项可选。',
    Xunlei: '从浏览器抓包获取 Authorization Bearer token；x-captcha-token 需过滑块验证。',
  }[kind] || '';
}
$('accKind').onchange = renderCredFields;
$('addAccountBtn').onclick = () => {
  $('accountForm').classList.toggle('hidden');
  renderCredFields();
};
$('cancelAccountBtn').onclick = () => $('accountForm').classList.add('hidden');
$('saveAccountBtn').onclick = async () => {
  const body = {
    kind: $('accKind').value,
    label: $('accLabel').value,
  };
  $('credFields').querySelectorAll('input[data-key]').forEach(i => body[i.dataset.key] = i.value.trim());
  try {
    await post('accounts', body);
    $('accountForm').classList.add('hidden');
    $('accLabel').value = '';
    $('credFields').querySelectorAll('input').forEach(i => i.value = '');
    toast('账号已保存（凭据加密存储）');
    await refreshAll();
  } catch (e) { toast(e.message, true); }
};

async function parseShare() {
  const btn = $('parseBtn');
  btn.disabled = true;
  try {
    const res = await post('share/parse', {
      text: $('shareText').value.trim(),
      passcode: $('passcode').value.trim(),
      accountId: $('parseAccount').value,
    });
    currentShare = res.share;
    currentEntries = res.entries.filter(e => !e.isDir);
    $('resultTitle').textContent = `${res.share.kindName} · 共 ${currentEntries.length} 个文件`;
    $('fileList').innerHTML = currentEntries.map((e, i) => `
      <label class="file-item">
        <input type="checkbox" data-i="${i}" checked />
        <span class="fname" title="${esc(e.name)}">${esc(e.name)}</span>
        <span class="fsize">${fmtSize(e.size)}</span>
      </label>`).join('');
    $('parseResult').classList.remove('hidden');
  } catch (e) { toast(e.message, true); }
  finally { btn.disabled = false; }
}
$('parseBtn').onclick = parseShare;
$('shareText').onkeydown = (e) => { if (e.key === 'Enter') parseShare(); };
$('selectAll').onchange = (e) => {
  $('fileList').querySelectorAll('input[type=checkbox]').forEach(c => c.checked = e.target.checked);
};

async function startDownload() {
  const picked = [...$('fileList').querySelectorAll('input[type=checkbox]:checked')]
    .map(c => currentEntries[Number(c.dataset.i)]);
  if (!picked.length) return toast('请先勾选文件', true);
  const chunks = $('chunkCount').value.trim();
  try {
    const jobs = await post('download', {
      accountId: $('parseAccount').value,
      share: currentShare,
      files: picked,
      destDir: $('destDir').value.trim(),
      chunkCount: chunks ? Number(chunks) : null,
    });
    toast(`已创建 ${jobs.length} 个下载任务`);
    await loadTasks();
  } catch (e) { toast(e.message, true); }
}
$('startDownloadBtn').onclick = startDownload;

async function loadTasks() {
  const tasks = await api('tasks');
  const box = $('taskList');
  if (!tasks.length) {
    box.innerHTML = '<div class="account-empty">暂无下载任务</div>';
    return;
  }
  box.innerHTML = tasks.map(t => {
    const cls = t.status === 'completed' ? 'done' : t.status === 'error' ? 'err' : '';
    const actions = t.status === 'downloading' || t.status === 'queued'
      ? `<button class="btn ghost sm" data-act="pause" data-id="${t.id}">暂停</button>
         <button class="btn danger sm" data-act="cancel" data-id="${t.id}">取消</button>`
      : t.status === 'paused'
      ? `<button class="btn subtle sm" data-act="resume" data-id="${t.id}">继续</button>
         <button class="btn danger sm" data-act="cancel" data-id="${t.id}">取消</button>`
      : '';
    return `<div class="task-item">
      <div class="task-row">
        <span class="tname" title="${esc(t.name)}">${esc(t.name)}</span>
        <span class="tsize">${fmtSize(t.downloaded)} / ${fmtSize(t.size)} · ${fmtSpeed(t.speed)}</span>
        <span class="state ${t.status}">${STATE_TEXT[t.status] || t.status}</span>
        ${actions}
      </div>
      <div class="progress ${cls}"><div style="width:${Math.min(100, t.percent || 0).toFixed(1)}%"></div></div>
      ${t.error ? `<div class="hint" style="color:var(--danger)">${esc(t.error)}</div>` : ''}
      ${t.phase ? `<div class="hint">${esc(t.phase)}</div>` : ''}
    </div>`;
  }).join('');
  box.querySelectorAll('button[data-act]').forEach(b => b.onclick = async () => {
    try {
      await post(`tasks/${encodeURIComponent(b.dataset.id)}/${b.dataset.act}`);
      await loadTasks();
    } catch (e) { toast(e.message, true); }
  });
}
$('refreshTasksBtn').onclick = loadTasks;

// 夸克扫码登录
$('qrLoginBtn').onclick = async () => {
  $('qrModal').classList.remove('hidden');
  $('qrCanvas').innerHTML = '';
  $('qrStatus').textContent = '正在获取二维码…';
  try {
    const r = await post('qr/start');
    if (!r.ok) throw new Error(r.error || '获取二维码失败');
    const qr = qrcode(0, 'M');
    qr.addData(r.qrUrl);
    qr.make();
    $('qrCanvas').innerHTML = qr.createSvgTag({ cellSize: 5, margin: 2 });
    $('qrStatus').textContent = '请用夸克 App 扫码并在手机上确认';
    clearInterval(qrPollTimer);
    qrPollTimer = setInterval(async () => {
      try {
        const p = await post('qr/poll', { token: r.token });
        if (p.loggedIn) {
          clearInterval(qrPollTimer);
          $('qrModal').classList.add('hidden');
          toast('夸克扫码登录成功');
          await refreshAll();
        } else if (p.stage === 'Expired') {
          clearInterval(qrPollTimer);
          $('qrStatus').textContent = '二维码已过期，请关闭后重试';
        } else if (p.stage === 'ScannedWaitConfirm') {
          $('qrStatus').textContent = '已扫码，请在手机上点确认…';
        } else if (p.error) {
          clearInterval(qrPollTimer);
          $('qrStatus').textContent = p.error;
        }
      } catch (e) {
        clearInterval(qrPollTimer);
        $('qrStatus').textContent = e.message;
      }
    }, 3000);
  } catch (e) {
    $('qrStatus').textContent = e.message;
  }
};
$('closeQrBtn').onclick = () => {
  clearInterval(qrPollTimer);
  $('qrModal').classList.add('hidden');
};

async function refreshAll() {
  await Promise.all([loadStatus(), loadAccounts(), loadTasks()]);
}
initTheme();
refreshAll().catch(e => toast(e.message, true));
setInterval(() => loadTasks().catch(() => {}), 1500);
