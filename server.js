'use strict';
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const fs = require('node:fs/promises');
const { spawn } = require('node:child_process');
const { randomUUID } = require('node:crypto');
const { deployRoot, bundledExe, exePath, exeDir, root, port, controlFile, runPs } = require('./runtime');
const { version } = require('./app.json');

const files = {
  '/': ['index.html', 'text/html; charset=utf-8'],
  '/style.css': ['style.css', 'text/css; charset=utf-8'],
  '/app.js': ['app.js', 'text/javascript; charset=utf-8'],
};

const control = randomUUID();
let closing = false;

function send(res, code, value, type = 'application/json; charset=utf-8') {
  res.writeHead(code, { 'content-type': type, 'cache-control': 'no-store', 'x-content-type-options': 'nosniff' });
  res.end(Buffer.isBuffer(value) ? value : JSON.stringify(value));
}

async function readBody(req, limit = 64 * 1024) {
  const chunks = [];
  let size = 0;
  for await (const chunk of req.iterator({ destroyOnReturn: false })) {
    size += chunk.length;
    if (size > limit) {
      req.resume();
      throw Object.assign(new Error('요청이 너무 큽니다.'), { status: 413 });
    }
    chunks.push(chunk);
  }
  return Buffer.concat(chunks).toString('utf8');
}

function isTailscaleIp(ip, ifName = '') {
  if (ifName.toLowerCase().includes('tailscale')) return true;
  const parts = ip.split('.').map(Number);
  return parts.length === 4 && parts[0] === 100 && parts[1] >= 64 && parts[1] <= 127;
}

function isPrivateLanIp(ip) {
  const parts = ip.split('.').map(Number);
  if (parts.length !== 4) return false;
  if (parts[0] === 10) return true;
  if (parts[0] === 192 && parts[1] === 168) return true;
  if (parts[0] === 172 && parts[1] >= 16 && parts[1] <= 31) return true;
  return false;
}

function getSelfNetworkInfo() {
  const ifaces = os.networkInterfaces();
  const lanIps = [];
  const tailscaleIps = [];

  for (const [name, list] of Object.entries(ifaces)) {
    if (!Array.isArray(list)) continue;
    for (const item of list) {
      if (item.family !== 'IPv4' || item.internal) continue;
      if (isTailscaleIp(item.address, name)) {
        if (!tailscaleIps.includes(item.address)) tailscaleIps.push(item.address);
      } else if (isPrivateLanIp(item.address)) {
        if (!lanIps.includes(item.address)) lanIps.push(item.address);
      }
    }
  }

  return {
    hostname: os.hostname(),
    lanIps,
    tailscaleIps,
    recommendedIps: [...lanIps, ...tailscaleIps],
  };
}

function hostConfigPath() {
  return path.join(exeDir, 'kmbridge.json');
}

async function ensureHostExe() {
  await fs.mkdir(exeDir, { recursive: true });
  const hasExe = await fs.access(exePath).then(() => true, () => false);
  if (hasExe) return true;

  const hasBundled = await fs.access(bundledExe).then(() => true, () => false);
  if (!hasBundled) return false;

  await fs.copyFile(bundledExe, exePath);
  return true;
}

async function readHostConfig() {
  const raw = await fs.readFile(hostConfigPath(), 'utf8').catch(() => '');
  let parsed = {};
  if (raw) {
    try { parsed = JSON.parse(raw); } catch {}
  }

  const portNum = Number.isInteger(parsed.Port) && parsed.Port > 0 ? parsed.Port : 49150;
  const controlPort = Number.isInteger(parsed.ControlPort) && parsed.ControlPort > 0 ? parsed.ControlPort : 49151;
  const btName = typeof parsed.BtName === 'string' && parsed.BtName.trim() ? parsed.BtName.trim() : 'M1300Q';

  let targets = [];
  if (Array.isArray(parsed.Targets) && parsed.Targets.length > 0) {
    targets = parsed.Targets.map((t, i) => ({
      name: String(t.Name || t.name || `PC-${i + 1}`).trim(),
      ips: Array.isArray(t.Ips || t.ips) ? (t.Ips || t.ips).map(s => String(s).trim()).filter(Boolean) : [],
      btName: String(t.BtName || t.btName || btName).trim(),
    })).filter(t => t.ips.length > 0);
  } else if (Array.isArray(parsed.PeerIps) && parsed.PeerIps.length > 0) {
    targets = [{
      name: 'B-PC',
      ips: parsed.PeerIps.map(s => String(s).trim()).filter(Boolean),
      btName,
    }];
  }

  return { port: portNum, controlPort, btName, targets };
}

async function getEngineStatus(controlPort) {
  try {
    const res = await fetch(`http://127.0.0.1:${controlPort}/status`, { signal: AbortSignal.timeout(700) });
    if (!res.ok) return { online: false };
    const data = await res.json();
    return { online: true, ...data };
  } catch {
    return { online: false };
  }
}

async function callEngine(controlPort, endpoint) {
  const res = await fetch(`http://127.0.0.1:${controlPort}${endpoint}`, {
    method: 'POST',
    signal: AbortSignal.timeout(1500),
  });
  return res.json();
}

async function launchEngine() {
  const ok = await ensureHostExe();
  if (!ok) {
    throw new Error(`KmBridge.exe를 찾을 수 없습니다: ${exePath} (릴리즈 패키지 또는 engine 빌드 필요)`);
  }
  const child = spawn(exePath, [], {
    cwd: exeDir,
    detached: true,
    windowsHide: false,
    stdio: 'ignore',
  });
  child.unref();
  for (let i = 0; i < 20; i++) {
    await new Promise(r => setTimeout(r, 200));
    const st = await getEngineStatus(49151);
    if (st.online) return st;
  }
  return { online: true };
}

async function getAutostartState() {
  if (process.platform !== 'win32') return { supported: false, registered: false, state: 'Unsupported' };
  try {
    const out = await runPs(
      "$t = Get-ScheduledTask -TaskName 'KmBridge-Host' -ErrorAction SilentlyContinue; " +
      "if ($null -eq $t) { 'NONE' } else { $t.State.ToString() }"
    );
    if (!out || out === 'NONE') return { supported: true, registered: false, state: '미등록' };
    return { supported: true, registered: true, state: out };
  } catch (err) {
    return { supported: true, registered: false, state: '조회 실패', error: err.message };
  }
}

async function setAutostart(enabled) {
  if (process.platform !== 'win32') throw new Error('Windows에서만 지원됩니다.');
  const esc = s => s.replaceAll("'", "''");
  if (enabled) {
    const ok = await ensureHostExe();
    if (!ok) throw new Error(`KmBridge.exe가 없습니다: ${exePath}`);
    const ps = [
      `$exe = '${esc(exePath)}'`,
      `$dir = '${esc(exeDir)}'`,
      "$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $dir",
      "$trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME",
      "$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0) -MultipleInstances IgnoreNew",
      "Register-ScheduledTask -TaskName 'KmBridge-Host' -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null",
    ].join('; ');
    await runPs(ps);
  } else {
    await runPs("Unregister-ScheduledTask -TaskName 'KmBridge-Host' -Confirm:$false -ErrorAction SilentlyContinue");
  }
  return getAutostartState();
}

function sanitizeFolderName(name) {
  return String(name || 'Client').replace(/[<>:"/\\|?*]+/g, '-').trim() || 'Client';
}

function validateIpList(ips) {
  const ipRe = /^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/;
  return ips.filter(ip => ipRe.test(ip));
}

async function applyConfig(payload) {
  const portNum = Number(payload.port) || 49150;
  const controlPort = Number(payload.controlPort) || 49151;
  if (!Number.isInteger(portNum) || portNum < 1024 || portNum > 65535) {
    throw new Error('UDP 포트는 1024~65535 사이여야 합니다.');
  }
  const defaultBt = String(payload.btName || 'M1300Q').trim() || 'M1300Q';
  const rawTargets = Array.isArray(payload.targets) ? payload.targets : [];

  const targets = [];
  for (let i = 0; i < rawTargets.length; i++) {
    const t = rawTargets[i];
    const name = String(t.name || `PC-${i + 1}`).trim();
    const rawIps = Array.isArray(t.ips) ? t.ips.map(s => String(s).trim()).filter(Boolean) : [];
    const ips = validateIpList(rawIps);
    if (ips.length !== rawIps.length) {
      throw new Error(`'${name}'에 올바르지 않은 IPv4 주소가 포함되어 있습니다.`);
    }
    if (ips.length === 0) continue;
    const btName = String(t.btName || defaultBt).trim() || defaultBt;
    targets.push({ Name: name, Ips: ips, BtName: btName });
  }

  if (targets.length === 0) {
    throw new Error('최소 1개 이상의 대상 PC(B, C...)와 유효한 IP를 입력하세요.');
  }

  const exeReady = await ensureHostExe();
  const hostJson = {
    Role: 'host',
    Targets: targets,
    Port: portNum,
    ControlPort: controlPort,
    BtName: defaultBt,
  };
  await fs.writeFile(hostConfigPath(), JSON.stringify(hostJson, null, 2) + '\n', 'utf8');

  const self = getSelfNetworkInfo();
  for (const t of targets) {
    const cDir = path.join(deployRoot, sanitizeFolderName(t.Name));
    await fs.mkdir(cDir, { recursive: true });
    const clientJson = {
      Role: 'client',
      PeerIps: self.recommendedIps,
      Port: portNum,
      BtName: t.BtName,
    };
    await fs.writeFile(path.join(cDir, 'kmbridge.json'), JSON.stringify(clientJson, null, 2) + '\n', 'utf8');
    if (exeReady) {
      const targetExe = path.join(cDir, 'KmBridge.exe');
      if (path.resolve(targetExe) !== path.resolve(exePath)) {
        await fs.copyFile(exePath, targetExe).catch(() => {});
      }
    }
  }

  const st = await getEngineStatus(controlPort);
  if (st.online) {
    await callEngine(controlPort, '/reload');
  } else if (exeReady) {
    await launchEngine();
  }

  return { ok: true, self, config: await readHostConfig() };
}

async function route(req, res) {
  if (![`127.0.0.1:${port}`, `localhost:${port}`].includes(req.headers.host)) {
    return send(res, 403, { error: '로컬 앱 주소를 사용하세요.' });
  }

  const url = new URL(req.url, 'http://127.0.0.1');
  const pathname = url.pathname;

  if (req.method === 'POST' && pathname === '/internal/stop' && req.headers['x-km-bridge-control'] === control) {
    closing = true;
    await fs.unlink(controlFile).catch(() => {});
    send(res, 200, { ok: true });
    server.close();
    return;
  }

  if (closing) return send(res, 503, { error: '앱을 중지하는 중입니다.' });

  if (req.method === 'GET') {
    const file = Object.hasOwn(files, pathname) && files[pathname];
    if (file) return send(res, 200, await fs.readFile(path.join(__dirname, 'web', file[0])), file[1]);
    if (pathname === '/health') return send(res, 200, { app: 'km-bridge', version });
    if (pathname === '/api/state') {
      const cfg = await readHostConfig();
      const [engine, autostart] = await Promise.all([
        getEngineStatus(cfg.controlPort),
        getAutostartState(),
      ]);
      return send(res, 200, {
        self: getSelfNetworkInfo(),
        config: cfg,
        engine,
        autostart,
        deployRoot,
        exePath,
      });
    }
    return send(res, 404, { error: 'Not Found' });
  }

  if (req.method !== 'POST' || req.headers['x-km-bridge'] !== '1' ||
      (req.headers.origin && req.headers.origin !== `http://${req.headers.host}`)) {
    return send(res, 403, { error: '허용되지 않은 요청입니다.' });
  }

  const bodyText = await readBody(req);
  const body = bodyText ? JSON.parse(bodyText) : {};

  if (pathname === '/api/apply') {
    return send(res, 200, await applyConfig(body));
  }
  if (pathname === '/api/autostart') {
    return send(res, 200, await setAutostart(Boolean(body.enabled)));
  }
  if (pathname === '/api/engine') {
    const cfg = await readHostConfig();
    const action = String(body.action || '');
    const st = await getEngineStatus(cfg.controlPort);
    if (action === 'start') {
      if (!st.online) return send(res, 200, await launchEngine());
      return send(res, 200, await callEngine(cfg.controlPort, '/start'));
    }
    if (action === 'stop') {
      if (!st.online) return send(res, 200, { ok: true });
      return send(res, 200, await callEngine(cfg.controlPort, '/stop'));
    }
    if (action === 'release') {
      if (!st.online) return send(res, 400, { error: 'KmBridge.exe가 실행 중이 아닙니다.' });
      return send(res, 200, await callEngine(cfg.controlPort, '/release'));
    }
    return send(res, 400, { error: '지원하지 않는 엔진 제어 명령입니다.' });
  }
  if (pathname === '/api/firewall') {
    const cfg = await readHostConfig();
    await runPs(
      `New-NetFirewallRule -DisplayName 'KmBridge UDP' -Direction Inbound -Protocol UDP -LocalPort ${cfg.port} -Action Allow -ErrorAction Stop | Out-Null`
    );
    return send(res, 200, { ok: true, port: cfg.port });
  }
  if (pathname === '/api/open-deploy') {
    const targetName = typeof body.name === 'string' && body.name.trim() ? sanitizeFolderName(body.name) : '';
    const dir = targetName ? path.join(deployRoot, targetName) : deployRoot;
    const exists = await fs.access(dir).then(() => true, () => false);
    if (!exists) {
      throw Object.assign(new Error(`폴더가 아직 생성되지 않았습니다. 먼저 '설정 저장 및 즉시 적용'을 누르세요. (${dir})`), { status: 404 });
    }
    const child = spawn('explorer.exe', [dir], { detached: true, stdio: 'ignore' });
    child.unref();
    return send(res, 200, { ok: true, dir });
  }

  return send(res, 404, { error: 'Not Found' });
}

const server = http.createServer((req, res) => {
  route(req, res).catch(error => {
    send(res, error.status || 400, { error: error.message || '요청 처리 오류' });
  });
});

async function main() {
  await fs.mkdir(root, { recursive: true });
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(port, '127.0.0.1', resolve);
  });
  await fs.writeFile(controlFile, control, 'utf8');
}

main().catch(error => {
  console.error(error.message);
  process.exitCode = 1;
});
