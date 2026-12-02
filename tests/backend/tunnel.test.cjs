'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const net = require('node:net');
const crypto = require('node:crypto');
const { once } = require('node:events');
const { WebSocketServer } = require('ws');
const { Tunnel, encode, decode, redact, MAX_DATA } = require('../../src/backend/core.cjs');
const { CONFLICT, preempted, findVscodeForward } = require('../../src/backend/conflict.cjs');
process.env.CANNLAB_TEST = '1';

async function fixture(t) {
  const server = new WebSocketServer({ host: '127.0.0.1', port: 0, handleProtocols: protocols => protocols.has('devenv') ? 'devenv' : false });
  await once(server, 'listening');
  const received = [], closed = [];
  server.on('connection', ws => ws.on('message', data => {
    const packet = decode(data); received.push(packet);
    if (packet.operation === 255) {
      ws.send(encode(255, 0, packet.dstPort, packet.srcPort, packet.identifier, packet.data));
    } else closed.push(packet.identifier);
  }));
  const tunnel = new Tunnel({ getUrl: async () => 'ws://127.0.0.1:' + server.address().port, port: 0, reconnectMs: 30 });
  tunnel.on('warning', () => {});
  t.after(async () => { await tunnel.stop(); for (const client of server.clients) client.terminate(); await new Promise(resolve => server.close(resolve)); });
  await tunnel.start();
  return { tunnel, server, received, closed };
}
test('gateway preemption reports the conflict and does not reconnect to steal the session back', { timeout: 10000 }, async t => {
  const { tunnel, server } = await fixture(t);
  const fatal = once(tunnel, 'fatal');
  [...server.clients][0].close(4401, 'preempted by others');
  const [message, error] = await fatal;
  assert.equal(error.code, CONFLICT);
  assert.equal(tunnel.connectionFailure, error);
  assert.match(message, /4401/);
  assert.equal(tunnel.connected, false);
  assert.equal(tunnel.reconnectTimer, undefined);
  assert.equal(preempted(4401, 'expired token'), false);
});
test('VS Code conflict lookup only blocks a matching SSH forward on the verified helper', async () => {
  const version = { success: true, extensionVersion: '1.1.2', protocolVersion: 2, buildId: 'he82599d82ba9c2e9' };
  const request = async url => ({ ok: true, json: async () => url.endsWith('/version') ? version :
    url.endsWith('?devenvId=selected-cpu') ? { success: true, data: [{ localPort: 21813, remotePort: 22 }] } : { success: false } });
  assert.equal(await findVscodeForward('selected-cpu', request, () => '123|45678'), true);
  assert.equal(await findVscodeForward('other-cpu', request, () => '123|45678'), false);
  assert.equal(await findVscodeForward('selected-cpu', request, () => '123|65536'), false);
  version.buildId = 'unknown';
  assert.equal(await findVscodeForward('selected-cpu', request, () => '123|45678'), false);
});
function roundtrip(port, data, slow = false) {
  return new Promise((resolve, reject) => {
    const socket = net.connect(port, '127.0.0.1'), chunks = []; let size = 0;
    socket.setTimeout(15000, () => socket.destroy(new Error('Echo timed out')));
    socket.on('error', reject);
    socket.on('connect', () => socket.write(data));
    socket.on('data', chunk => {
      chunks.push(chunk); size += chunk.length;
      if (size >= data.length) { socket.destroy(); resolve(Buffer.concat(chunks)); }
      else if (slow) { socket.pause(); setTimeout(() => socket.resume(), 2); }
    });
  });
}
test('gateway framing rejects malformed packets and preserves unsigned IDs', () => {
  const data = Buffer.from('SSH-2.0-client\r\n');
  const decoded = decode(encode(255, 0, 34022, 22, 0xffffffff, data));
  assert.equal(decoded.identifier, 0xffffffff); assert.deepEqual(decoded.data, data);
  assert.throws(() => decode(Buffer.alloc(15)));
  const broken = encode(255, 0, 34022, 22, 1, data); broken.writeUInt16BE(16, 2); assert.throws(() => decode(broken));
  assert.throws(() => encode(255, 0, 34022, 22, 1, Buffer.alloc(MAX_DATA + 1)));
});
test('multiplexed clients exchange binary data without duplication or channel mixing', { timeout: 25000 }, async t => {
  const { tunnel, received } = await fixture(t);
  const a = crypto.randomBytes(3 * 1024 * 1024), b = crypto.randomBytes(2 * 1024 * 1024);
  const [resultA, resultB] = await Promise.all([roundtrip(tunnel.port, a, true), roundtrip(tunnel.port, b, true)]);
  assert.deepEqual(resultA, a); assert.deepEqual(resultB, b);
  assert.equal(new Set(received.filter(packet => packet.operation === 255).map(packet => packet.identifier)).size, 2);
  assert(received.every(packet => packet.srcPort === tunnel.port && packet.dstPort === 22));
  assert(received.every(packet => packet.data.length <= MAX_DATA));
});
test('a dropped gateway reconnects and accepts a new SSH client', { timeout: 10000 }, async t => {
  const { tunnel, server } = await fixture(t);
  const reconnected = once(tunnel, 'reconnected');
  for (const client of server.clients) client.terminate();
  await reconnected;
  assert.deepEqual(await roundtrip(tunnel.port, Buffer.from('new SSH session')), Buffer.from('new SSH session'));
});
test('remote channel-close packet closes only the addressed local socket', { timeout: 10000 }, async t => {
  const { tunnel, server } = await fixture(t);
  const socket = net.connect(tunnel.port, '127.0.0.1'); socket.on('error', () => {}); await once(socket, 'connect');
  const echoed = once(socket, 'data'); socket.write('hello'); await echoed;
  const id = [...tunnel.connections.keys()][0];
  const close = once(socket, 'close');
  for (const client of server.clients) client.send(encode((9 << 24) | 255, 0, 22, tunnel.port, id));
  await close;
  assert.deepEqual(await roundtrip(tunnel.port, Buffer.from('still alive')), Buffer.from('still alive'));
});
test('server-first SSH clients receive the banner before sending client data', { timeout: 10000 }, async t => {
  const { tunnel, server } = await fixture(t);
  for (const gateway of server.clients) {
    gateway.on('message', data => {
      const packet = decode(data);
      if (packet.operation === 255 && packet.data.length === 0) {
        gateway.send(encode(255, 0, packet.dstPort, packet.srcPort, packet.identifier, Buffer.from('SSH-2.0-server_first\r\n')));
      }
    });
  }
  const socket = net.connect(tunnel.port, '127.0.0.1');
  socket.on('error', () => {}); t.after(() => socket.destroy());
  const [banner] = await once(socket, 'data');
  assert.equal(banner.toString(), 'SSH-2.0-server_first\r\n');
});
test('errors hide OAuth tokens and connection URLs', () => {
  const output = redact('connect_code=private access_token=secret wss://example.test/path?connect_code=private');
  assert(!output.includes('private')); assert(!output.includes('secret')); assert(!output.includes('example.test'));
});
test('Windows DPAPI roundtrip and encrypted credential files', { skip: process.platform !== 'win32' }, () => {
  const { dpapi } = require('../../src/backend/store.cjs');
  const plain = Buffer.from(JSON.stringify({ token: 'test-only-not-a-real-token', utf8: '中文' }));
  const encrypted = dpapi('protect', plain);
  assert(!encrypted.includes(plain)); assert.deepEqual(dpapi('unprotect', encrypted), plain);
});
