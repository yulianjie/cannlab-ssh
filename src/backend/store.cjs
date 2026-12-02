'use strict';
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');
const { spawnSync } = require('node:child_process');
const ROOT = path.resolve(process.env.CANNLAB_TUNNEL_DIR || (fs.existsSync(path.join(__dirname, 'dpapi.ps1')) ? __dirname : path.join(__dirname, '..')));
const STATE = path.resolve(process.env.CANNLAB_STATE_DIR || path.join(ROOT, '.state'));
const POWERSHELL = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
function dpapi(mode, data, target) {
  const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', path.join(ROOT, 'dpapi.ps1'), mode];
  if (target) args.push(target);
  const result = spawnSync(POWERSHELL, args, { input: data ? data.toString('base64') : '', encoding: 'utf8', windowsHide: true, timeout: 15000 });
  if (result.status !== 0 || result.error) throw new Error('Windows credential protection failed. Run under your own Windows account.');
  return data ? Buffer.from(result.stdout.trim(), 'base64') : undefined;
}
function ensureState() {
  if (process.platform !== 'win32') throw new Error('This version requires Windows DPAPI.');
  fs.mkdirSync(STATE, { recursive: true }); dpapi('secure', undefined, STATE);
}
function writeJson(file, value) {
  const target = path.join(STATE, file), temp = target + '.' + process.pid + '.tmp';
  fs.writeFileSync(temp, JSON.stringify(value, null, 2), { mode: 0o600 }); fs.renameSync(temp, target);
}
function readJson(file) { try { return JSON.parse(fs.readFileSync(path.join(STATE, file), 'utf8')); } catch { return undefined; } }
function saveSecret(file, value) {
  const target = path.join(STATE, file), temp = target + '.' + process.pid + '.tmp';
  fs.writeFileSync(temp, dpapi('protect', Buffer.from(JSON.stringify(value))), { mode: 0o600 }); fs.renameSync(temp, target);
}
function loadSecret(file) {
  const target = path.join(STATE, file);
  if (!fs.existsSync(target)) return undefined;
  return JSON.parse(dpapi('unprotect', fs.readFileSync(target)).toString('utf8'));
}
function importVscodeAuth() {
  const { DatabaseSync } = require('node:sqlite');
  const codeDir = path.join(process.env.APPDATA || path.join(os.homedir(), 'AppData', 'Roaming'), 'Code');
  const db = new DatabaseSync(path.join(codeDir, 'User', 'globalStorage', 'state.vscdb'), { readOnly: true });
  let row;
  try { row = db.prepare('SELECT value FROM ItemTable WHERE key = ?').get('secret://{"extensionId":"atomgit-cloudenv.cannlabdevspace","key":"userInfo"}'); }
  finally { db.close(); }
  if (!row) throw new Error('No CANNLab login found. Run login for independent browser sign-in.');
  const serialized = JSON.parse(row.value);
  const encrypted = serialized.type === 'Buffer' ? Buffer.from(serialized.data) : Buffer.from(serialized, 'base64');
  let plain;
  if (encrypted.subarray(0, 3).toString() === 'v10') {
    const local = JSON.parse(fs.readFileSync(path.join(codeDir, 'Local State'), 'utf8'));
    const protectedKey = Buffer.from(local.os_crypt.encrypted_key, 'base64');
    if (protectedKey.subarray(0, 5).toString() !== 'DPAPI') throw new Error('Unsupported VS Code encryption key format; use login.');
    const key = dpapi('unprotect', protectedKey.subarray(5));
    const decipher = crypto.createDecipheriv('aes-256-gcm', key, encrypted.subarray(3, 15));
    decipher.setAuthTag(encrypted.subarray(-16));
    try { plain = Buffer.concat([decipher.update(encrypted.subarray(15, -16)), decipher.final()]); }
    finally { key.fill(0); }
  } else plain = dpapi('unprotect', encrypted);
  try {
    const auth = JSON.parse(plain.toString('utf8'));
    if (!auth.oauth_access_token) throw new Error('CANNLab login data is empty; use login.');
    if (auth.runtime_environment === 'development') throw new Error('Test-environment login is unsupported; use production browser login.');
    saveSecret('auth.dpapi', auth);
  } finally { plain.fill(0); }
}
module.exports = { ROOT, STATE, dpapi, ensureState, readJson, writeJson, saveSecret, loadSecret, importVscodeAuth };
