'use strict';
const fs = require('node:fs/promises');
const { port, controlFile } = require('./runtime');

async function stop() {
  const control = await fs.readFile(controlFile, 'utf8').catch(error => {
    if (error.code !== 'ENOENT') throw error;
    return '';
  });
  if (!control) return;
  const response = await fetch(`http://127.0.0.1:${port}/internal/stop`, {
    method: 'POST',
    headers: { 'x-km-bridge-control': control },
    signal: AbortSignal.timeout(2500),
  }).catch(error => {
    if (error.cause?.code !== 'ECONNREFUSED') throw error;
    return null;
  });
  if (response && !response.ok) {
    const { error } = await response.json().catch(() => ({}));
    throw new Error(error || `앱 중지 실패 (${response.status})`);
  }
}

stop().catch(error => { console.error(error.message); process.exitCode = 1; });
