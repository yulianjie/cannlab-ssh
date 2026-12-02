'use strict';
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const http = require('node:http');
const net = require('node:net');
const crypto = require('node:crypto');
const { spawn } = require('node:child_process');
const { Tunnel, redact } = require('./core.cjs');
const store = require('./store.cjs');
const cloud = require('./api.cjs');
const { isPairedNpu, selectRunningCpuEnvironment } = require('./environment.cjs');
const { sshDiagnostic, ensureAuthorizedIdentity, atomicWrite } = require('./identity.cjs');
const { CONFLICT, CONFLICT_EXIT, ensureNoVscodeForward } = require('./conflict.cjs');
const { ROOT, STATE, ensureState, readJson, writeJson, loadSecret, saveSecret } = store;
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const args = process.argv.slice(2), command = args[0] || 'help';
function option(name, fallback) { const i = args.indexOf(name); return i < 0 ? fallback : args[i + 1]; }
function localPort() {
  const port = Number(option('--port', 34022));
  if (!Number.isInteger(port) || port < 1024 || port > 65535) throw new Error('Local port must be between 1024 and 65535.');
  return port;
}
function sshConfiguration(profile, port, identityPath = profile.identityFile) {
  const quote = value => '"' + value.replace(/\\/g, '/').replace(/"/g, '') + '"';
  return ['Host cannlab-tunnel', '    HostName 127.0.0.1', `    Port ${port}`, `    User ${profile.username}`,
    `    IdentityFile ${quote(identityPath)}`, '    IdentitiesOnly yes', '    PreferredAuthentications publickey', '    PasswordAuthentication no', '    KbdInteractiveAuthentication no',
    `    HostKeyAlias cannlab-${profile.devEnvId}`,
    `    UserKnownHostsFile ${quote(path.join(STATE, 'known_hosts'))}`, '    StrictHostKeyChecking accept-new',
    '    ServerAliveInterval 30', '    ServerAliveCountMax 3', ''].join('\n');
}
function saveKey(id, value) {
  if (!/^[a-zA-Z0-9_-]+$/.test(id)) throw new Error('Invalid environment ID');
  validatePrivateKey(value);
  const keyDir = path.join(STATE, 'keys'); fs.mkdirSync(keyDir, { recursive: true });
  const identityFile = path.join(keyDir, id);
  atomicWrite(identityFile, value); return identityFile;
}
async function importExisting() {
  const directory = path.join(os.homedir(), '.atomgitdevenv', 'forward-bootstrap', 'vscode');
  const wanted = option('--env');
  const files = fs.readdirSync(directory).filter(file => file.endsWith('.json') && (!wanted || file === wanted + '.json'));
  if (files.length !== 1) throw new Error('Select an existing environment using import-vscode --env <devEnvId>.');
  const cfg = JSON.parse(fs.readFileSync(path.join(directory, files[0]), 'utf8'));
  const id = cfg.devEnvId;
  if (!/^[a-zA-Z0-9_-]+$/.test(id)) throw new Error('Invalid environment ID');
  const sshConfig = fs.readFileSync(path.join(os.homedir(), '.atomgitdevenv', '.ssh', 'config'), 'utf8');
  const block = sshConfig.split(/^\s*Host\s+/m).find(part => part.split(/\r?\n/)[0].includes('.' + id + '.atomgit.'));
  const username = block?.match(/^\s*User\s+(\S+)/m)?.[1];
  if (!username || !/^[a-zA-Z0-9_-]+$/.test(username)) throw new Error('Cannot find SSH user in the existing environment configuration.');
  const identityFile = saveKey(id, fs.readFileSync(path.join(os.homedir(), '.atomgitdevenv', '.ssh', 'IdentityFile', id), 'utf8'));
  const url = new URL(cfg.serverAddr);
  if (url.protocol !== 'wss:' || url.hostname !== 'dev.gitcode.com') throw new Error('Unexpected cached gateway host');
  saveSecret('gateway.dpapi', { serverAddr: cfg.serverAddr });
  writeJson('profile.json', { devEnvId: id, username, identityFile, name: block.split('.')[0].trim(), remotePort: cfg.remotePort || 22 });
  store.importVscodeAuth();
  console.log('已导入环境、SSH 私钥及加密登录信息；后续运行不读取 VS Code。');
}
async function configure() {
  const environments = (await cloud.list()).filter(environment => !isPairedNpu(environment)), wanted = option('--env');
  const selected = environments.find(e => e.id === wanted || e.devstage_id === wanted) || (!wanted && environments.length === 1 ? environments[0] : undefined);
  if (!selected) throw new Error('Use list, then configure --env <environment ID>.');
  if (selected.status !== 2) throw new Error('Environment is not running. Start it in the cloud console first.');
  const detail = await cloud.api('/instances/' + selected.id);
  const content = JSON.parse(detail.content), username = content.content?.username || 'developer';
  if (!/^[a-zA-Z0-9_-]+$/.test(username)) throw new Error('Invalid SSH user');
  if (isPairedNpu({ ...selected, content: detail.content })) throw new Error('Select the paired CPU environment. This client follows the extension and does not connect directly to paired NPU instances.');
  await ensureNoVscodeForward(selected.devstage_id);
  const identityFile = saveKey(selected.devstage_id, await cloud.key(selected.id));
  const serverAddr = await cloud.connectUrl(selected.id);
  saveSecret('gateway.dpapi', { serverAddr });
  writeJson('profile.json', { devEnvId: selected.devstage_id, instanceId: selected.id, username, identityFile, name: selected.name, remotePort: 22 });
  console.log(`已配置：${selected.name} (${selected.devstage_id})`);
}
async function gateway(profile) {
  await ensureNoVscodeForward(profile.devEnvId);
  if (loadSecret('auth.dpapi')) {
    if (!profile.instanceId) {
      const selected = (await cloud.list()).find(e => e.devstage_id === profile.devEnvId);
      if (!selected) throw new Error('Environment not found in this account. Run list/configure.');
      if (selected.status !== 2) throw new Error('Cloud environment is not running.');
      profile.instanceId = selected.id; writeJson('profile.json', profile);
    }
    const serverAddr = await cloud.connectUrl(profile.instanceId);
    saveSecret('gateway.dpapi', { serverAddr }); return serverAddr;
  }
  const cached = loadSecret('gateway.dpapi');
  if (!cached?.serverAddr) throw new Error('No gateway credentials. Run login/configure or import-vscode.');
  console.log('使用加密缓存的连接码；过期后需要 login/configure。'); return cached.serverAddr;
}
function controlRequest(session, endpoint) {
  const token = loadSecret('control.dpapi')?.token;
  if (!session || !token) return Promise.reject(new Error('Tunnel is not running.'));
  return new Promise((resolve, reject) => {
    const req = http.request({ hostname: '127.0.0.1', port: session.controlPort, path: endpoint, method: 'POST',
      headers: { Authorization: 'Bearer ' + token }, timeout: 3000 }, res => {
      let body = ''; res.on('data', data => { body += data; });
      res.on('end', () => { try { if (res.statusCode !== 200) throw new Error('Control request rejected'); resolve(JSON.parse(body)); } catch { reject(new Error('Tunnel control request failed.')); } });
    });
    req.on('timeout', () => req.destroy()); req.on('error', () => reject(new Error('Tunnel is not running.'))); req.end();
  });
}
async function existingSession() {
  const session = readJson('session.json');
  if (!session) return undefined;
  try {
    const status = await controlRequest(session, '/status');
    return status.pid === session.pid ? status : undefined;
  } catch { return undefined; }
}
async function run() {
  if (await existingSession()) throw new Error('An independent tunnel is already running. Use status or stop.');
  const profile = readJson('profile.json');
  if (!profile) throw new Error('No environment profile. Use import-vscode or login/configure.');
  const validId = value => typeof value === 'string' && /^[a-zA-Z0-9_-]+$/.test(value);
  if (!validId(profile.devEnvId) || !validId(profile.username) || (profile.instanceId != null && !validId(profile.instanceId))) {
    throw new Error('Invalid SSH profile. Configure the CPU environment again.');
  }
  const savedInstanceId = profile.instanceId;
  const hasAuth = Boolean(loadSecret('auth.dpapi'));
  if (hasAuth) {
    const environments = await cloud.list();
    const selected = selectRunningCpuEnvironment(environments, profile);
    if (!validId(selected.id) || selected.devstage_id !== profile.devEnvId) {
      throw new Error('The SSH profile no longer matches this CPU environment. Refresh the list and select it again.');
    }
    profile.instanceId = selected.id;
  }
  const lockPath = path.join(STATE, 'run.lock');
  let lock;
  try { lock = fs.openSync(lockPath, 'wx'); }
  catch (e) {
    if (e.code !== 'EEXIST') throw e;
    const pid = Number(fs.readFileSync(lockPath, 'utf8'));
    let alive = false; try { process.kill(pid, 0); alive = true; } catch {}
    if (alive) throw new Error('Another tunnel process is starting/running.');
    fs.unlinkSync(lockPath); lock = fs.openSync(lockPath, 'wx');
  }
  fs.writeFileSync(lock, String(process.pid));
  const token = crypto.randomBytes(32).toString('hex');
  const tunnel = new Tunnel({ getUrl: () => gateway(profile), port: localPort(), remotePort: profile.remotePort });
  tunnel.on('warning', message => console.log(new Date().toISOString() + ' ' + redact(message)));
  let controlServer, session, stopping = false, tokenTimer;
  async function cleanup() {
    if (stopping) return; stopping = true;
    clearInterval(tokenTimer);
    await tunnel.stop();
    if (controlServer?.listening) { controlServer.closeAllConnections(); await new Promise(resolve => controlServer.close(resolve)); }
    if (readJson('session.json')?.pid === process.pid) fs.unlinkSync(path.join(STATE, 'session.json'));
    fs.closeSync(lock);
    if (fs.existsSync(lockPath) && fs.readFileSync(lockPath, 'utf8') === String(process.pid)) fs.unlinkSync(lockPath);
  }
  tunnel.once('fatal', (message, error) => {
    if (!session && error?.code === CONFLICT) return; // Startup will report the real cause, not the SSH probe error.
    console.error(redact(message)); cleanup().then(() => process.exit(error?.code === CONFLICT ? CONFLICT_EXIT : 1));
  });
  process.once('SIGINT', () => cleanup().then(() => process.exit(0)));
  process.once('SIGTERM', () => cleanup().then(() => process.exit(0)));
  try {
    await tunnel.start();
    const banner = await probe(tunnel.port);
    if (!banner.startsWith('SSH-')) throw new Error('Cloud SSH banner could not be verified.');
    const existingKeyPath = path.join(STATE, 'keys', profile.devEnvId);
    fs.mkdirSync(path.dirname(existingKeyPath), { recursive: true });
    const sshClient = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'OpenSSH', 'ssh.exe');
    const verifyIdentity = async identityPath => {
      if (tunnel.connectionFailure) throw tunnel.connectionFailure;
      try { await authenticateViaSsh({ sshClient, identityPath, profile, port: tunnel.port }); }
      catch (error) { throw tunnel.connectionFailure || error; }
      if (tunnel.connectionFailure) throw tunnel.connectionFailure;
    };
    const identity = await ensureAuthorizedIdentity({
      identityPath: existingKeyPath,
      fetchCurrentKey: () => {
        if (tunnel.connectionFailure) throw tunnel.connectionFailure;
        if (!hasAuth) throw new Error('SSH key needs refreshing. Sign in to CANNLab and reconnect.');
        return cloud.key(profile.instanceId);
      },
      verify: verifyIdentity
    });
    const profileChanged = identity.refreshed || profile.identityFile !== existingKeyPath || savedInstanceId !== profile.instanceId;
    profile.identityFile = existingKeyPath;
    if (profileChanged) writeJson('profile.json', profile);
    saveSecret('control.dpapi', { token });
    controlServer = http.createServer((req, res) => {
      if (req.headers.authorization !== 'Bearer ' + token || req.method !== 'POST') { res.writeHead(403); res.end(); return; }
      if (req.url === '/status') { res.setHeader('Content-Type', 'application/json'); res.end(JSON.stringify({ ...session, connected: tunnel.connected, connections: tunnel.connections.size })); }
      else if (req.url === '/stop') { res.once('finish', () => cleanup().then(() => process.exit(0))); res.end('{"stopped":true}'); }
      else { res.writeHead(404); res.end(); }
    });
    await new Promise((resolve, reject) => { controlServer.once('error', reject); controlServer.listen(0, '127.0.0.1', resolve); });
    if (tunnel.connectionFailure) throw tunnel.connectionFailure;
    session = { pid: process.pid, controlPort: controlServer.address().port, port: tunnel.port, username: profile.username,
      devEnvId: profile.devEnvId, name: profile.name, startedAt: new Date().toISOString() };
    atomicWrite(path.join(STATE, 'ssh-config'), sshConfiguration(profile, tunnel.port, existingKeyPath));
    writeJson('session.json', session);
    tokenTimer = setInterval(() => {
      cloud.accessToken().catch(error => console.log('登录令牌自动检查：' + redact(error.message)));
    }, 5 * 60 * 1000);
    if (identity.refreshed) console.log('SSH 密钥已刷新并通过公钥验证。');
    console.log(`隧道已启动：127.0.0.1:${tunnel.port} -> ${profile.name || profile.devEnvId}:22`);
    console.log('连接：tunnel.cmd ssh；停止：tunnel.cmd stop');
    await new Promise(resolve => { controlServer.once('close', resolve); });
  } catch (error) { throw tunnel.connectionFailure || error; }
  finally { await cleanup(); }
}
async function start() {
  const existing = await existingSession();
  if (existing) { console.log(JSON.stringify(existing, null, 2)); return; }
  if (!args.includes('--background')) return run();
  const logPath = path.join(STATE, 'tunnel.log'), log = fs.openSync(logPath, 'w');
  const child = spawn(process.execPath, ['--disable-warning=ExperimentalWarning', path.join(ROOT, 'tunnel.cjs'), 'run', '--port', String(localPort())], {
    detached: true, windowsHide: true, stdio: ['ignore', log, log], cwd: ROOT,
    env: { ...process.env, CANNLAB_TUNNEL_DIR: ROOT }
  });
  fs.closeSync(log); child.unref();
  let failed; child.once('error', () => { failed = true; }); child.once('exit', code => { if (code !== 0) failed = true; });
  for (let i = 0; i < 90; i++) {
    await sleep(500);
    const session = readJson('session.json');
    if (session?.pid === child.pid && await existingSession()) { console.log(`后台隧道已启动：127.0.0.1:${session.port}；PID ${session.pid}`); return; }
    if (failed) break;
  }
  let alive = false; try { process.kill(child.pid, 0); alive = true; } catch {}
  if (alive) throw new Error('Tunnel is still starting. Check status and .state/tunnel.log; do not start another process.');
  throw new Error('Tunnel did not start. Check .state/tunnel.log.');
}
async function probe(port) {
  return new Promise((resolve, reject) => {
    const socket = net.connect(port, '127.0.0.1'); let data = '', done = false;
    const finish = (error, value) => { if (done) return; done = true; socket.destroy(); error ? reject(error) : resolve(value); };
    socket.setTimeout(10000, () => finish(new Error('SSH banner timed out.')));
    socket.on('connect', () => socket.write('SSH-2.0-cannlab_standalone_probe\r\n'));
    socket.on('data', chunk => {
      data += chunk;
      const banner = data.split(/\r?\n/).find(line => line.startsWith('SSH-'));
      if (banner && data.includes('\n')) finish(null, banner);
      else if (data.length > 8192) finish(new Error('Invalid SSH banner.'));
    });
    socket.on('error', () => finish(new Error('SSH endpoint not reachable.')));
    socket.on('close', () => finish(new Error('SSH endpoint closed before banner.')));
  });
}
function authenticateViaSsh({ sshClient, identityPath, profile, port }) {
  return new Promise((resolve, reject) => {
    const args = ['-F', 'NUL', '-o', 'BatchMode=yes', '-o', 'IdentitiesOnly=yes', '-o', 'PreferredAuthentications=publickey',
      '-o', 'PasswordAuthentication=no', '-o', 'KbdInteractiveAuthentication=no', '-o', 'ConnectTimeout=8', '-o', 'StrictHostKeyChecking=accept-new',
      '-o', `HostKeyAlias=cannlab-${profile.devEnvId}`, '-o', `UserKnownHostsFile=${path.join(STATE, 'known_hosts')}`,
      '-p', String(port), '-i', identityPath, `${profile.username}@127.0.0.1`, 'true'];
    let stderr = '', settled = false;
    let child;
    try { child = spawn(sshClient, args, { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'] }); }
    catch { reject(Object.assign(new Error('Windows OpenSSH client could not start.'), { code: 'SSH_TRANSPORT_ERROR' })); return; }
    const timer = setTimeout(() => child.kill(), 10000);
    const finish = (error) => {
      if (settled) return; settled = true; clearTimeout(timer);
      if (!error) { resolve(); return; }
      const classified = sshDiagnostic(stderr);
      reject(Object.assign(new Error(classified.message), { code: classified.code }));
    };
    child.stderr.on('data', chunk => { if (stderr.length < 8192) stderr += chunk.toString('utf8'); });
    child.once('error', () => finish(Object.assign(new Error('ssh.exe failed to start.'), { code: 'SSH_TRANSPORT_ERROR' })));
    child.once('close', (code, signal) => {
      if (code === 0) finish();
      else finish(Object.assign(new Error('SSH public-key authentication failed.'), { code: code === null ? 'SSH_TRANSPORT_ERROR' : undefined, signal }));
    });
  });
}
async function main() {
  if (command === 'help' || args.includes('--help')) {
    console.log('CANNLab Tunnel — independent Node.js client\n\nimport-vscode [--env ID]  Import current account once (read-only VS Code)\nlogin [--no-browser]     Independent GitCode browser OAuth\nlist                    List cloud environments\nconfigure --env ID      Select running environment and obtain SSH key\nstart [--background] [--port 34022]\nstatus | probe | stop\nssh [remote command...] Connect using isolated SSH config\nlogout                  Remove independent OAuth and connection-code cache'); return;
  }
  ensureState();
  if (command === 'import-vscode') return importExisting();
  if (command === 'login') return cloud.login({ noBrowser: args.includes('--no-browser') });
  if (command === 'list') { for (const e of (await cloud.list()).filter(environment => !isPairedNpu(environment))) console.log(JSON.stringify({ name: e.name, id: e.id, devEnvId: e.devstage_id, status: e.status })); return; }
  if (command === 'configure') { if (await existingSession()) throw new Error('Stop the tunnel before changing environment.'); return configure(); }
  if (command === 'run') return run();
  if (command === 'start') return start();
  if (command === 'status') { const session = await existingSession(); console.log(session ? JSON.stringify(session, null, 2) : '隧道未运行。'); return; }
  if (command === 'stop') { const session = readJson('session.json'); if (!await existingSession()) { console.log('隧道未运行。'); return; } await controlRequest(session, '/stop'); console.log('隧道已停止。'); return; }
  if (command === 'probe') { const session = await existingSession(); if (!session) throw new Error('Tunnel is not running.'); console.log(await probe(session.port)); return; }
  if (command === 'ssh') {
    if (!await existingSession()) throw new Error('Tunnel is not running. Use start --background first.');
    const child = spawn('ssh.exe', ['-F', path.join(STATE, 'ssh-config'), 'cannlab-tunnel', ...args.slice(1)], { stdio: 'inherit', windowsHide: true });
    child.on('error', () => { console.error('Windows OpenSSH client not found.'); process.exitCode = 1; });
    await new Promise(resolve => child.once('exit', code => { process.exitCode = code || 0; resolve(); })); return;
  }
  if (command === 'logout') {
    if (await existingSession()) throw new Error('Stop the tunnel before logout.');
    for (const file of ['auth.dpapi', 'gateway.dpapi', 'control.dpapi']) fs.rmSync(path.join(STATE, file), { force: true });
    console.log('独立登录和连接码已删除。SSH 私钥及已知主机保留。'); return;
  }
  throw new Error('Unknown command; use help.');
}
main().catch(error => { console.error('Error: ' + redact(error.message)); process.exitCode = error.code === CONFLICT ? CONFLICT_EXIT : 1; });
