'use strict';
const { spawn } = require('node:child_process');
const os = require('node:os');
const path = require('node:path');

const root = path.resolve(process.env.KM_BRIDGE_DATA || path.join(process.env.LOCALAPPDATA || os.homedir(), 'ccd-km-bridge'));
const deployRoot = path.join(root, 'deploy');
const hostDir = path.join(root, 'host');
const bundledExe = path.join(__dirname, 'bin', 'KmBridge.exe');
const exePath = path.resolve(process.env.KM_BRIDGE_EXE || path.join(hostDir, 'KmBridge.exe'));
const exeDir = path.dirname(exePath);

const port = Number(process.env.KM_BRIDGE_PORT || 4798);
if (!Number.isInteger(port) || port < 1024 || port > 65535) {
  throw new Error('앱 포트는 1024~65535 사이여야 합니다.');
}
const controlFile = path.join(root, `control-${port}.txt`);

function runPs(script) {
  return new Promise((resolve, reject) => {
    const encoded = Buffer.from(script, 'utf16le').toString('base64');
    const child = spawn('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', encoded], {
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8').on('data', d => { stdout += d; });
    child.stderr.setEncoding('utf8').on('data', d => { stderr += d; });
    child.on('error', reject);
    child.on('close', code => {
      if (code === 0) resolve(stdout.trim());
      else reject(new Error(stderr.trim() || `PowerShell 종료 (${code})`));
    });
  });
}

module.exports = {
  root,
  deployRoot,
  hostDir,
  bundledExe,
  exePath,
  exeDir,
  port,
  controlFile,
  runPs,
};
