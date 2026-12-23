'use strict';
const $ = id => document.getElementById(id);
const text = (id, message) => {
  const value = String(message ?? '');
  if ($(id).textContent !== value) $(id).textContent = value;
};
let noticeTimer;
function notice(message) {
  text('notice', message);
  $('notice').hidden = false;
  clearTimeout(noticeTimer);
  noticeTimer = setTimeout(() => $('notice').hidden = true, 3500);
}
async function request(path, options) {
  const response = await fetch(path, { cache: 'no-store', ...options });
  if (!response.ok) throw new Error(response.status === 500 ? '操作失败，请查看运行详情' : await response.text());
  return response;
}
const post = path => request(path, { method: 'POST' });
const postJson = (path, data) => request(path, {
  method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data)
});
const getJson = async path => (await request(path)).json();

let activeForm, previousFocus, submitting = false;
function openForm(id) {
  if (activeForm || dragging) return;
  previousFocus = document.activeElement;
  activeForm = $(id);
  $('backdrop').hidden = activeForm.hidden = false;
  $('panel').setAttribute('aria-hidden', 'true');
  activeForm.querySelector('input, select, button').focus();
}
function closeForm() {
  if (!activeForm) return;
  $('backdrop').hidden = activeForm.hidden = true;
  activeForm = null;
  $('panel').removeAttribute('aria-hidden');
  previousFocus?.focus();
}
$('backdrop').onclick = event => {
  if (submitting) return;
  if (event.target === $('backdrop') || event.target.matches('footer button[type=button]:not([id]):not([data-system])')) closeForm();
};
document.addEventListener('keydown', event => {
  if (!activeForm) return;
  if (event.key === 'Escape' && !submitting) closeForm();
  if (event.key !== 'Tab') return;
  const items = [...activeForm.querySelectorAll('button, input, select')].filter(el => !el.hidden && !el.disabled);
  const first = items[0], last = items[items.length - 1];
  if (document.activeElement === (event.shiftKey ? first : last)) {
    event.preventDefault();
    (event.shiftKey ? last : first).focus();
  }
});
function onSubmit(id, action) {
  $(id).onsubmit = async event => {
    event.preventDefault();
    if (submitting) return;
    submitting = true;
    const button = $(id).querySelector('.primary');
    button.disabled = true;
    try {
      await action();
      closeForm();
    } catch (error) {
      notice(error.message);
    } finally {
      button.disabled = submitting = false;
    }
  };
}
$('openDetails').onclick = () => openForm('details');
onSubmit('details', () => {});
const accessibilityGuide = window.webkit?.messageHandlers?.accessibilityGuide;
let accessibilityTrusted;
document.querySelectorAll('[data-system]').forEach(button => {
  button.onclick = () => {
    if (button.dataset.system === 'accessibility' && accessibilityGuide && !accessibilityTrusted) {
      accessibilityGuide.postMessage('show');
      return;
    }
    request('/open-' + button.dataset.system).catch(error => notice(error.message));
  };
});

let devices = [], outgoingId = '', deviceSignature;
let connecting = false;
async function connect(host, port) {
  if (connecting) throw new Error('正在连接，请稍候');
  connecting = true;
  notice('正在连接 ' + host + '…');
  try {
    await post('/host/connect?' + new URLSearchParams({host, port}));
    notice('已连接 ' + host);
  } finally {
    connecting = false;
    refresh();
  }
}
$('addDevice').onclick = () => openForm('connectForm');
onSubmit('connectForm', () => connect($('manualHost').value.trim(), $('manualPort').value));
$('scanHost').onclick = async () => {
  if (activeForm || dragging) return;
  const button = $('scanHost');
  button.disabled = true;
  notice('正在扫描局域网…');
  try {
    await post('/host/scan');
    await refresh();
    notice(devices.length ? '设备列表已更新' : '未发现设备，可手动添加');
  } catch (error) {
    notice(error.message);
  } finally {
    button.disabled = false;
  }
};
function renderDevices() {
  const signature = JSON.stringify([outgoingId, devices]);
  if (signature === deviceSignature) return;
  deviceSignature = signature;
  text('count', devices.length || '');
  const list = $('deviceList');
  list.replaceChildren();
  if (!devices.length) {
    list.innerHTML = '<div class="empty"><svg><use href="#scan"/></svg><strong>未发现其他设备</strong>确认设备在同一局域网内<button>扫描网络</button></div>';
    list.querySelector('button').onclick = () => $('scanHost').click();
    return;
  }
  for (const device of devices) {
    const row = document.createElement('div');
    row.className = 'device';
    row.innerHTML = '<strong></strong><small></small><div class="row"><span class="state"></span><button></button></div>';
    row.querySelector('strong').textContent = device.Name || device.Host;
    row.querySelector('small').textContent = device.Host + ':' + device.Port;
    const state = row.querySelector('span');
    state.textContent = device.Status;
    state.classList.toggle('ok', device.Connected);
    const button = row.querySelector('button');
    const outgoing = outgoingId && outgoingId === device.Key;
    button.hidden = device.Connected && !outgoing;
    button.textContent = outgoing ? '断开' : '连接';
    button.onclick = async () => {
      button.disabled = true;
      try {
        if (outgoing) {
          await post('/host/disconnect');
          await refresh();
        } else {
          await connect(device.Host, device.Port);
        }
      } catch (error) {
        notice(error.message);
      } finally {
        button.disabled = false;
      }
    };
    list.appendChild(row);
  }
}

const keyboard = $('keyboardSharingEnabled'), target = $('keyboardTargetDevice');
const loginStartup = $('loginStartup');
keyboard.onchange = () => {
  $('keyboardOnlyEnabled').disabled = target.disabled = !keyboard.checked;
};
$('openSettings').onclick = async () => {
  if (activeForm) return;
  try {
    // Take a single snapshot so polling never overwrites edits in progress.
    const settings = await getJson('/input-sharing.json');
    if (activeForm) return;
    $('mouseSharingEnabled').checked = settings.MouseSharingEnabled;
    keyboard.checked = settings.KeyboardSharingEnabled;
    $('keyboardOnlyEnabled').checked = settings.KeyboardOnlyEnabled;
    keyboard.onchange();
    target.replaceChildren(new Option('当前连接设备', ''));
    for (const d of devices) target.add(new Option(d.Name || d.Host, d.DeviceId || d.Key));
    const saved = settings.KeyboardTargetDeviceId;
    if (saved && ![...target.options].some(option => option.value === saved)) {
      target.add(new Option('已保存的设备（离线）', saved));
    }
    target.value = saved || '';
    const startup = settings.LoginStartup;
    loginStartup.disabled = !startup?.Available;
    loginStartup.defaultChecked = loginStartup.checked = !!startup?.Enabled;
    text('startupHint', startup?.Message);
    $('startupHint').hidden = !startup?.Message;
    openForm('settingsForm');
  } catch (error) {
    notice(error.message);
  }
};
onSubmit('settingsForm', async () => {
  const response = await postJson('/input-sharing/update', {
    mouseSharingEnabled: $('mouseSharingEnabled').checked,
    keyboardSharingEnabled: keyboard.checked,
    keyboardOnlyEnabled: keyboard.checked && $('keyboardOnlyEnabled').checked,
    keyboardTargetDeviceId: target.value,
    loginStartup: !loginStartup.disabled && loginStartup.checked !== loginStartup.defaultChecked
      ? loginStartup.checked : undefined
  });
  notice(response.headers.get('X-Login-Startup') === 'requires-approval'
    ? '请在“系统设置 → 通用 → 登录项”中允许 IPControl，开机启动才能生效。'
    : '设置已保存');
});

const canvas = $('screenCanvas');
let screens = [], layoutSignature, zoom = 1, panX = 0, panY = 0, scale = 1;
let dragging = false, saving = false, editing;
function position(node, screen) {
  node.style.left = (screen.X * scale + originX) + 'px';
  node.style.top = (screen.Y * scale + originY) + 'px';
  node.style.width = Math.max(20, screen.Width * scale) + 'px';
  node.style.height = Math.max(16, screen.Height * scale) + 'px';
  node.classList.toggle('compact', screen.Height * scale < 55 || screen.Width * scale < 116);
}
let originX, originY;
function arrange() {
  if (!screens.length || dragging) return;
  const x = Math.min(...screens.map(s => s.X)), y = Math.min(...screens.map(s => s.Y));
  const width = Math.max(...screens.map(s => s.X + s.Width)) - x;
  const height = Math.max(...screens.map(s => s.Y + s.Height)) - y;
  scale = zoom * Math.min((canvas.clientWidth - 56) / width, (canvas.clientHeight - 56) / height, 300 / Math.max(...screens.map(s => s.Width)));
  originX = (canvas.clientWidth - width * scale) / 2 - x * scale + panX;
  originY = (canvas.clientHeight - height * scale) / 2 - y * scale + panY;
  screens.forEach((screen, i) => position(canvas.children[i], screen));
}
new ResizeObserver(arrange).observe(canvas);
$('fitView').onclick = () => { zoom = 1; panX = panY = 0; arrange(); };
$('zoomIn').onclick = () => { zoom = Math.min(zoom * 1.2, 5); arrange(); };
$('zoomOut').onclick = () => { zoom = Math.max(zoom / 1.2, .3); arrange(); };
canvas.addEventListener('wheel', event => {
  if (dragging || window.innerWidth < 620) return;
  event.preventDefault();
  panX -= event.deltaX;
  panY -= event.deltaY;
  arrange();
}, { passive: false });

async function saveScreen(screen, removed = false) {
  if (saving) throw new Error('正在保存布局');
  saving = true;
  text('saveStatus', '保存中…');
  try {
    await postJson('/layout/update', {
      deviceId: screen.DeviceId, x: screen.X, y: screen.Y,
      width: screen.Width, height: screen.Height, isDeleted: removed
    });
    text('saveStatus', '已保存到本机');
  } catch (error) {
    text('saveStatus', '保存失败');
    arrange();
    throw error;
  } finally {
    saving = false;
    refresh();
  }
}
function editScreen(screen) {
  if (saving || dragging) return;
  editing = screen;
  text('screenTitle', screen.Name || '编辑屏幕');
  $('customWidth').value = screen.Width;
  $('customHeight').value = screen.Height;
  $('preset').value = screen.Width + ' × ' + screen.Height;
  if (!$('preset').value) $('preset').value = '';
  $('deleteScreen').hidden = screen.IsLocal;
  openForm('screenForm');
}
$('preset').onchange = () => {
  if ($('preset').value) [$('customWidth').value, $('customHeight').value] = $('preset').value.split(' × ');
};
$('customWidth').oninput = $('customHeight').oninput = () => $('preset').value = '';
onSubmit('screenForm', () => saveScreen({...editing, Width: +$('customWidth').value, Height: +$('customHeight').value}));
$('deleteScreen').onclick = async () => {
  if (editing.IsLocal || saving) return;
  try {
    await saveScreen(editing, true);
    closeForm();
  } catch (error) { notice(error.message); }
};

function renderScreens(next) {
  const signature = JSON.stringify(next);
  if (signature === layoutSignature) return;
  if (next.length !== screens.length) { zoom = 1; panX = panY = 0; }
  layoutSignature = signature;
  screens = next;
  canvas.replaceChildren();
  for (const screen of screens) {
    const block = document.createElement('button');
    block.className = screen.IsLocal ? 'screen local' : 'screen';
    block.innerHTML = '<strong></strong><small></small>';
    block.querySelector('strong').textContent = screen.Name || screen.DeviceId;
    block.querySelector('small').textContent = (screen.IsLocal ? '本机' : '远端') + ' · ' + screen.Width + ' × ' + screen.Height;
    block.title = block.querySelector('strong').textContent + ' · ' + block.querySelector('small').textContent + ' · 点按编辑';
    block.oncontextmenu = event => { event.preventDefault(); editScreen(screen); };
    let moved = false;
    block.onclick = event => { if (!moved || !event.detail) editScreen(screen); };
    block.onpointerdown = event => {
      if (event.button !== 0 || dragging || saving) return;
      moved = false;
      dragging = true;
      let draft = {...screen};
      block.setPointerCapture(event.pointerId);
      block.onpointermove = current => {
        const dx = current.clientX - event.clientX, dy = current.clientY - event.clientY;
        if (!moved && Math.hypot(dx, dy) < 4) return;
        moved = true;
        block.classList.add('dragging');
        draft.X = screen.X + Math.round(dx / scale);
        draft.Y = screen.Y + Math.round(dy / scale);
        for (const peer of screens) {
          if (peer === screen) continue;
          for (const x of [peer.X, peer.X + peer.Width, peer.X - screen.Width])
            if (Math.abs(x - draft.X) * scale < 8) draft.X = x;
          for (const y of [peer.Y, peer.Y + peer.Height, peer.Y - screen.Height])
            if (Math.abs(y - draft.Y) * scale < 8) draft.Y = y;
        }
        position(block, draft);
      };
      block.onpointerup = block.onpointercancel = block.onlostpointercapture = end => {
        block.onpointerup = block.onpointercancel = block.onpointermove = block.onlostpointercapture = null;
        block.classList.remove('dragging');
        dragging = false;
        if (end.type === 'pointerup' && moved && (screen.X !== draft.X || screen.Y !== draft.Y)) {
          saveScreen(draft).catch(error => notice(error.message));
        } else arrange();
      };
    };
    canvas.appendChild(block);
  }
  arrange();
}

function updatePanel(data) {
  const s = data.Status;
  const visible = data.Layout.Screens.filter(screen => !screen.IsDeleted);
  const local = visible.find(screen => screen.IsLocal);
  const connected = data.Devices.some(d => d.Connected);
  text('localName', local?.Name || '这台 Mac');
  $('localName').title = $('localName').textContent;
  text('connection', s.PairingToken ? '正在配对' : connected || s.IsAuthenticated ? '已连接' : s.IsConnected ? '正在连接' : '等待连接');
  $('connection').className = 'state' + (connected || s.IsAuthenticated ? ' ok' : '');
  text('addresses', (data.Addresses[0] || '127.0.0.1') + ':' + s.Port);
  $('pairing').hidden = !s.PairingToken;
  text('pairingToken', s.PairingToken);
  // Only the native app knows whether onboarding was handled on a previous launch.
  if (accessibilityTrusted === undefined && s.AccessibilityTrusted === false) {
    accessibilityGuide?.postMessage('initial');
  } else if (accessibilityTrusted !== true && s.AccessibilityTrusted === true) {
    accessibilityGuide?.postMessage('granted');
  }
  accessibilityTrusted = s.AccessibilityTrusted;
  const helperPending = s.AccessibilityTrusted && s.InputHelperReady === false;
  $('permission').querySelector('span').textContent = !s.AccessibilityTrusted ? '授权辅助功能'
    : helperPending ? '输入助手未就绪' : '辅助功能已授权';
  $('permission').classList.toggle('warn', !s.AccessibilityTrusted || helperPending);
  $('permission').title = s.InputHelperMessage || '';
  text('inputHelper', s.InputHelperMessage || '未知');
  text('localIPs', data.Addresses.join('、') || '无局域网地址');
  text('remoteHost', s.RemoteEndpoint || '无');
  text('tls', s.UseTls ? '开启' : '关闭');
  text('packets', s.PacketCount);
  text('injector', s.InjectorName + (s.InjectorCapable ? '' : '（自检失败）'));
  text('hostStatus', s.HostMessage);
  text('transferLog', s.FileTransferMessage);
  text('clipboard', s.ClipboardMessage);
  text('diagnostics', s.Diagnostics);
  text('lastError', s.LastError || '无');
  updateTransfer(data.CanSend, s.FileTransferMessage);
  if (!dragging && !saving && activeForm !== $('screenForm')) {
    const removed = new Set(data.Layout.Screens.filter(screen => screen.IsDeleted).map(screen => screen.DeviceId));
    devices = data.Devices.filter(d => d.Connected || !removed.has(d.DeviceId));
    outgoingId = data.OutgoingId;
    renderDevices();
    renderScreens(visible);
  }
}

let refreshing = false, pending = false, timer;
async function refresh() {
  if (refreshing) { pending = true; return; }
  clearTimeout(timer);
  if (document.hidden) return;
  refreshing = true;
  try {
    updatePanel(await getJson('/panel.json'));
  } catch (error) {
    console.error(error);
    text('connection', '无法连接本机服务');
    $('connection').className = 'state warn';
    $('pairing').hidden = true;
    updateTransfer(false);
  } finally {
    refreshing = false;
    timer = setTimeout(refresh, pending ? 0 : 4000);
    pending = false;
  }
}
document.addEventListener('visibilitychange', refresh);
document.addEventListener('DOMContentLoaded', refresh);
