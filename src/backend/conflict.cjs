'use strict';
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const CONFLICT = 'CANNLAB_GATEWAY_CONFLICT';
const CONFLICT_EXIT = 75;
function gatewayConflict() {
  return Object.assign(new Error('同一 CPU 云环境的隧道正在被其他客户端使用（4401）。请先断开该环境的 VS Code 或其他客户端连接，再启动独立隧道。'), { code: CONFLICT });
}
function preempted(code, reason) {
  return code === 4401 && /\bpreempted by others\b/i.test(String(reason || ''));
}
async function findVscodeForward(id, request = fetch, read = fs.readFileSync) {
  if (typeof id !== 'string' || !/^[a-zA-Z0-9_-]+$/.test(id)) return false;
  const lock = path.join(os.homedir(), '.atomgitdevenv', '.hub', 'vscode', '1.1.2.LOCK');
  try {
    const content = read(lock, 'utf8').trim();
    const entry = /^(\d+)\|(\d+)$/.exec(content);
    const port = Number(entry?.[2]);
    if (!entry || port < 1 || port > 65535) return false;
    const base = `http://127.0.0.1:${port}`;
    const get = async route => {
      const response = await request(base + route, { signal: AbortSignal.timeout(1200), redirect: 'error' });
      return response.ok ? response.json() : undefined;
    };
    const version = await get('/version');
    if (!version?.success || version.extensionVersion !== '1.1.2' || version.protocolVersion !== 2 || version.buildId !== 'he82599d82ba9c2e9') return false;
    const result = await get(`/get-forward-hub-info?devenvId=${encodeURIComponent(id)}`);
    return read(lock, 'utf8').trim() === content && result?.success === true && Array.isArray(result.data) &&
      result.data.some(item => item?.remotePort === 22 && Number.isInteger(item.localPort) && item.localPort > 0 && item.localPort <= 65535);
  } catch { return false; }
}
async function ensureNoVscodeForward(id) {
  if (await findVscodeForward(id)) throw gatewayConflict();
}
module.exports = { CONFLICT, CONFLICT_EXIT, gatewayConflict, preempted, findVscodeForward, ensureNoVscodeForward };
