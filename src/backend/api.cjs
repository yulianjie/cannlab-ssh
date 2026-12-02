'use strict';
const http = require('node:http');
const crypto = require('node:crypto');
const { spawn } = require('node:child_process');
const { loadSecret, saveSecret } = require('./store.cjs');
const API = 'https://dev.gitcode.com/api/v1/proxy/vscode';
const SERVICE = '/DevContainerService/open-api-inner/v1/devenv';
const TOKEN = 'https://web-api.gitcode.com/score-proxy/api/v1/oauth/token';
const CLIENT = '9a814f097c8a4ed38ce03f75c93f15f3';
const REDIRECT = 'http://127.0.0.1:3000/extension/callback';
async function jsonRequest(url, options = {}) {
  let response;
  try { response = await fetch(url, { ...options, signal: AbortSignal.timeout(20000), redirect: 'error' }); }
  catch { throw new Error('Cloud API network request failed. Check network and HTTPS proxy settings.'); }
  if (!response.ok) {
    const error = new Error(`Cloud API returned HTTP ${response.status}. Login may need refreshing.`);
    error.status = response.status; throw error;
  }
  try { return await response.json(); } catch { throw new Error('Cloud API did not return JSON.'); }
}
function tokenRecord(token, old = {}) {
  if (!token.access_token) throw new Error('OAuth server did not return an access token.');
  const now = Date.now();
  return { oauth_access_token: token.access_token, oauth_refresh_token: token.refresh_token || old.oauth_refresh_token,
    oauth_expires_at: typeof token.expires_in === 'number' ? now + token.expires_in * 1000 : old.oauth_expires_at,
    oauth_token_created_at: now, runtime_environment: 'production' };
}
let tokenOperation;
async function accessToken(force = false) {
  if (tokenOperation) return tokenOperation;
  tokenOperation = refreshAccessToken(force);
  try { return await tokenOperation; } finally { tokenOperation = undefined; }
}
async function refreshAccessToken(force = false) {
  let auth = loadSecret('auth.dpapi');
  if (!auth) throw new Error('No independent login. Run tunnel.cmd login or import-vscode.');
  const expires = auth.oauth_expires_at || (auth.oauth_token_created_at + auth.oauth_expires_in * 1000);
  if (force || !expires || expires - Date.now() < 10 * 60 * 1000) {
    if (!auth.oauth_refresh_token) throw new Error('Login expired. Run tunnel.cmd login.');
    const url = new URL(TOKEN);
    url.search = new URLSearchParams({ grant_type: 'refresh_token', refresh_token: auth.oauth_refresh_token }).toString();
    const result = await jsonRequest(url, { method: 'POST', headers: { Referer: 'https://gitcode.com' } });
    auth = tokenRecord(result, auth); saveSecret('auth.dpapi', auth);
  }
  return auth.oauth_access_token;
}
async function api(endpoint, retry = true) {
  const token = await accessToken();
  let response;
  try { response = await jsonRequest(API + SERVICE + endpoint, { headers: { 'access-token': token } }); }
  catch (error) {
    if (retry && error.status === 401) { await accessToken(true); return api(endpoint, false); }
    throw error;
  }
  if (response.error_code !== '0000') {
    if (retry && ['401', 'HD.9700050'].includes(response.error_code)) { await accessToken(true); return api(endpoint, false); }
    throw new Error(`Cloud environment API rejected request (${String(response.error_code || 'unknown').replace(/[^a-zA-Z0-9._-]/g, '')}).`);
  }
  return response.result;
}
async function list() { return (await api('/instances?devenv_type=1'))?.content || []; }
async function connectUrl(instanceId) {
  if (!/^[a-zA-Z0-9_-]+$/.test(instanceId)) throw new Error('Invalid environment ID');
  const result = await api(`/instances/connect-urls/${instanceId}?source=vscode`);
  if (!result?.connect_url) throw new Error('No connection URL. Check that the environment is running.');
  const raw = new URL(result.connect_url), url = new URL(API);
  url.protocol = 'wss:'; url.pathname = url.pathname.replace(/\/$/, '') + raw.pathname;
  url.search = raw.search; return url.toString();
}
async function key(instanceId) {
  const value = await api(`/instances/private-keys/${instanceId}?source=vscode`);
  const plain = Buffer.from(value, 'base64').toString('utf8');
  if (!plain.includes('PRIVATE KEY-----')) throw new Error('Cloud API returned an invalid SSH private key');
  return plain;
}
async function login({ noBrowser = false } = {}) {
  const state = crypto.randomBytes(32).toString('hex');
  const url = new URL('https://gitcode.com/oauth/authorize');
  url.search = new URLSearchParams({ response_type: 'code', client_id: CLIENT, redirect_uri: REDIRECT, state }).toString();
  let timer;
  let settle;
  const callback = new Promise((resolve, reject) => { settle = { resolve, reject }; });
  const server = http.createServer((req, res) => {
    const received = new URL(req.url, REDIRECT);
    if (received.pathname !== '/extension/callback') { res.writeHead(404); res.end(); return; }
    if (received.searchParams.get('state') !== state) { res.writeHead(400); res.end('Invalid login state'); return; }
    const code = received.searchParams.get('code');
    if (!code || received.searchParams.has('error')) {
      res.writeHead(400); res.end('Authorization was not completed'); settle.reject(new Error('Browser authorization failed.')); return;
    }
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store', 'Referrer-Policy': 'no-referrer' });
    res.end('<!doctype html><title>CANNLab Tunnel</title><h2>登录回调已收到，可以关闭此页，返回终端。</h2>');
    settle.resolve(code);
  });
  await new Promise((resolve, reject) => { server.once('error', reject); server.listen(3000, '127.0.0.1', resolve); });
  try {
    timer = setTimeout(() => settle.reject(new Error('Browser login timed out (5 minutes).')), 300000);
    if (noBrowser) console.log('Open this sign-in URL in your browser:\n' + url);
    else {
      const ps = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', 'Start-Process -WindowStyle Hidden -FilePath $env:CANNLAB_LOGIN_URL'],
        { env: { ...process.env, CANNLAB_LOGIN_URL: url.toString() }, windowsHide: true, stdio: 'ignore' });
      ps.on('error', () => { console.log('Browser could not be opened. Use login --no-browser.'); settle.reject(new Error('Browser launch failed.')); });
      console.log('请在浏览器完成 GitCode 授权；回调端口：127.0.0.1:3000。');
    }
    const code = await callback;
    const tokenUrl = new URL(TOKEN);
    tokenUrl.search = new URLSearchParams({ grant_type: 'authorization_code', code, client_id: CLIENT }).toString();
    const token = await jsonRequest(tokenUrl, { method: 'POST', headers: { Referer: 'https://gitcode.com' } });
    saveSecret('auth.dpapi', tokenRecord(token));
    console.log('独立登录已保存（Windows DPAPI 加密）。');
  } finally { clearTimeout(timer); server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); }
}
module.exports = { list, connectUrl, key, api, login, tokenRecord, accessToken };
