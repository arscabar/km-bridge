'use strict';
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const { once } = require('node:events');
const { root, port } = require('./runtime');
const { version } = require('./app.json');

async function start() {
  const endpoint = `http://127.0.0.1:${port}/health`;
  const ready = async () => {
    try {
      const response = await fetch(endpoint, { signal: AbortSignal.timeout(750) });
      if (!response.ok) return false;
      const app = await response.json();
      return app.app === 'km-bridge' && app.version === version;
    } catch { return false; }
  };
  if (await ready()) return;
  fs.mkdirSync(root, { recursive: true });
  const log = fs.openSync(path.join(root, 'server.log'), 'a');
  const child = spawn(process.execPath, [path.join(__dirname, 'server.js')], {
    detached: true, windowsHide: true, stdio: ['ignore', log, log],
  });
  fs.closeSync(log);
  await once(child, 'spawn');
  for (let retry = 0; retry < 30; retry++) {
    if (await ready()) { child.unref(); return; }
    if (child.exitCode !== null) break;
    await new Promise(resolve => setTimeout(resolve, 200));
  }
  child.unref();
  throw new Error(`앱 시작 실패. 포트 ${port} 및 server.log를 확인하세요.`);
}

start().then(() => console.log('KM 브릿지 앱이 준비되었습니다.')).catch(error => {
  console.error(error.message);
  process.exitCode = 1;
});
