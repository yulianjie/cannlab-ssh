'use strict';
const net = require('node:net');
const crypto = require('node:crypto');
const { EventEmitter } = require('node:events');
const WebSocket = require('ws');
const { CONFLICT, gatewayConflict, preempted } = require('./conflict.cjs');

const HEADER = 16, MAX_DATA = 65471, MAX_QUEUE = 32 * 1024 * 1024;
const HIGH = 8 * 1024 * 1024, LOW = 2 * 1024 * 1024;
function encode(operation, source, srcPort, dstPort, identifier, data = Buffer.alloc(0)) {
  if (data.length > MAX_DATA) throw new Error('Gateway packet too large');
  const packet = Buffer.alloc(HEADER + data.length);
  packet.writeUInt8(4, 0); packet.writeUInt8(source, 1);
  packet.writeUInt16BE(packet.length, 2); packet.writeUInt32BE(operation >>> 0, 4);
  packet.writeUInt16BE(srcPort, 8); packet.writeUInt16BE(dstPort, 10);
  packet.writeUInt32BE(identifier >>> 0, 12); data.copy(packet, HEADER);
  return packet;
}
function decode(packet) {
  if (!Buffer.isBuffer(packet) || packet.length < HEADER) throw new Error('Invalid gateway packet');
  const offset = packet[0] * 4, length = packet.readUInt16BE(2);
  if (offset < HEADER || offset > packet.length || length !== packet.length) throw new Error('Invalid gateway packet length');
  return { operation: packet.readUInt32BE(4), source: packet[1], srcPort: packet.readUInt16BE(8),
    dstPort: packet.readUInt16BE(10), identifier: packet.readUInt32BE(12), data: packet.subarray(offset) };
}
function redact(value) {
  return String(value).replace(/https?:\/\/[^\s"'<>]+|wss?:\/\/[^\s"'<>]+/gi, '[remote URL omitted]')
    .replace(/(access[_-]?token|refresh[_-]?token|connect_code|code)\s*[=:]\s*[^\s&,"}]+/gi, '$1=[redacted]');
}

class Tunnel extends EventEmitter {
  constructor({ getUrl, port = 34022, remotePort = 22, source = 0, reconnectMs = 1500 }) {
    super(); this.getUrl = getUrl; this.port = port; this.remotePort = remotePort;
    this.source = source; this.reconnectMs = reconnectMs; this.connections = new Map();
    this.ws = null; this.closed = false; this.connected = false; this.generation = 0;
    this.authRejections = [];
    this.server = net.createServer(socket => this.accept(socket));
    this.server.on('error', e => this.emit('warning', redact(e.message)));
  }
  async start() {
    try {
      await new Promise((resolve, reject) => {
        this.server.once('error', reject);
        this.server.listen(this.port, '127.0.0.1', () => { this.server.off('error', reject); resolve(); });
      });
      this.port = this.server.address().port;
      await this.connect();
      this.flushTimer = setInterval(() => this.flush(), 40);
      this.emit('ready', { port: this.port });
    } catch (e) { await this.stop(); throw e; }
  }
  async connect() {
    const generation = ++this.generation;
    const address = await this.getUrl();
    const url = new URL(address);
    if (url.protocol !== 'wss:' && !(process.env.CANNLAB_TEST === '1' && url.protocol === 'ws:' && url.hostname === '127.0.0.1')) {
      throw new Error('Cloud gateway must use wss://');
    }
    if (this.closed) return;
    const ws = this.ws = new WebSocket(address, 'devenv', {
      perMessageDeflate: false, handshakeTimeout: 15000, rejectUnauthorized: true, maxPayload: 1024 * 1024
    });
    ws.on('error', () => {}); // Raw errors can include credential-bearing URLs.
    await new Promise((resolve, reject) => {
      const fail = () => reject(new Error('Cloud gateway connection failed. Refresh login/connection code and check network.'));
      const closed = (code, reason) => preempted(code, reason) ? reject(gatewayConflict()) : fail();
      ws.once('error', fail); ws.once('close', closed);
      ws.once('open', () => { ws.off('error', fail); ws.off('close', closed); resolve(); });
    });
    if (this.closed || generation !== this.generation || ws.readyState !== WebSocket.OPEN) { ws.terminate(); return; }
    this.connected = true;
    let alive = true, missed = 0;
    ws.on('pong', () => { alive = true; missed = 0; });
    ws.on('message', data => {
      alive = true; missed = 0;
      try { this.receive(decode(data)); } catch { this.emit('warning', 'Ignored invalid gateway packet'); }
    });
    clearInterval(this.pingTimer);
    this.pingTimer = setInterval(() => {
      if (!alive && ++missed >= 3) { ws.terminate(); return; }
      alive = false;
      if (ws.readyState === WebSocket.OPEN) ws.ping();
    }, 15000);
    ws.once('close', (code, reason) => {
      if (this.closed || generation !== this.generation) return;
      this.connected = false; clearInterval(this.pingTimer);
      // A fresh gateway may lose channel state. Let SSH reconnect cleanly.
      for (const entry of this.connections.values()) entry.socket.destroy();
      if (preempted(code, reason)) {
        this.connectionFailure = gatewayConflict();
        this.emit('fatal', this.connectionFailure.message, this.connectionFailure);
        return;
      }
      if (code === 4401) {
        this.authRejections = this.authRejections.filter(time => Date.now() - time < 60000);
        this.authRejections.push(Date.now());
        if (this.authRejections.length >= 2) {
          this.emit('fatal', 'Connection code repeatedly rejected (4401). Stop the other CANNLab/VS Code tunnel or refresh independent login.');
          return;
        }
      }
      this.emit('warning', `Gateway disconnected (code ${code}); reconnecting. Existing SSH sessions must reconnect.`);
      this.scheduleReconnect();
    });
  }
  scheduleReconnect() {
    if (this.closed || this.reconnectTimer) return;
    this.reconnectTimer = setTimeout(async () => {
      this.reconnectTimer = null;
      try { await this.connect(); if (!this.closed) this.emit('reconnected'); }
      catch (e) {
        if (e.code === CONFLICT) {
          this.connectionFailure = e;
          this.emit('fatal', e.message, e);
          return;
        }
        this.emit('warning', redact(e.message)); this.scheduleReconnect();
      }
    }, this.reconnectMs);
  }
  accept(socket) {
    if (!this.connected) { socket.destroy(); return; }
    let id;
    do { id = crypto.randomBytes(4).readUInt32BE(); } while (this.connections.has(id));
    const entry = { socket, up: [], upBytes: 0, down: [], downBytes: 0, downPaused: false };
    this.connections.set(id, entry); socket.setNoDelay(true);
    socket.on('data', data => {
      if (!this.connected || entry.upBytes + data.length > MAX_QUEUE) { socket.destroy(); return; }
      entry.up.push(data); entry.upBytes += data.length; this.flushEntry(id, entry);
    });
    socket.on('drain', () => {
      entry.downPaused = false;
      while (entry.down.length) {
        const data = entry.down.shift(); entry.downBytes -= data.length;
        if (!socket.write(data)) { entry.downPaused = true; break; }
      }
    });
    socket.on('error', () => {});
    socket.once('close', () => {
      this.connections.delete(id);
      if (this.connected && this.ws?.readyState === WebSocket.OPEN) {
        this.ws.send(encode((9 << 24) | 255, this.source, this.port, this.remotePort, id));
      }
    });
    // Open the remote TCP channel immediately. Some SSH clients wait for the
    // server identification before sending their own identification string.
    // A zero-length data packet creates the gateway channel without injecting
    // any bytes into the SSH stream.
    try { this.ws.send(encode(255, this.source, this.port, this.remotePort, id)); }
    catch { socket.destroy(); }
  }
  flushEntry(id, entry) {
    if (!this.connected || this.ws.readyState !== WebSocket.OPEN) return;
    while (entry.up.length && this.ws.bufferedAmount < HIGH) {
      const data = entry.up.shift(); entry.upBytes -= data.length;
      for (let i = 0; i < data.length; i += MAX_DATA) {
        this.ws.send(encode(255, this.source, this.port, this.remotePort, id, data.subarray(i, i + MAX_DATA)));
      }
    }
    if (entry.up.length || this.ws.bufferedAmount >= HIGH) entry.socket.pause();
    else if (this.ws.bufferedAmount < LOW) entry.socket.resume();
  }
  flush() { for (const [id, entry] of this.connections) this.flushEntry(id, entry); }
  receive(packet) {
    if (packet.srcPort !== this.remotePort || packet.dstPort !== this.port) return;
    const entry = this.connections.get(packet.identifier);
    if (!entry) return;
    if ((packet.operation & 0xff000000) !== 0) { entry.socket.destroy(); return; }
    if (packet.operation !== 255 || !packet.data.length) return;
    if (entry.downPaused) {
      if (entry.downBytes + packet.data.length > MAX_QUEUE) { entry.socket.destroy(); return; }
      entry.down.push(packet.data); entry.downBytes += packet.data.length;
    } else if (!entry.socket.write(packet.data)) {
      // write(false) already queued the data; never enqueue it twice.
      entry.downPaused = true;
    }
  }
  async stop() {
    this.closed = true; this.connected = false;
    clearInterval(this.flushTimer); clearInterval(this.pingTimer); clearTimeout(this.reconnectTimer);
    for (const entry of this.connections.values()) entry.socket.destroy();
    this.ws?.terminate();
    if (this.server.listening) await new Promise(resolve => this.server.close(resolve));
  }
}
module.exports = { Tunnel, encode, decode, redact, MAX_DATA };
