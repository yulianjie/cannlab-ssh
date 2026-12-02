'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { isPairedNpu, selectRunningCpuEnvironment } = require('../../src/backend/environment.cjs');
const { sshDiagnostic, validatePrivateKey, ensureAuthorizedIdentity } = require('../../src/backend/identity.cjs');

function pair() {
  return [
    { id: 'cpu-id', devstage_id: 'cpu-stage', pair_id: 'split-pair', status: 2,
      content: JSON.stringify({ conditions: { npu: false } }) },
    { id: 'npu-id', devstage_id: 'npu-stage', pair_id: 'split-pair', status: 2,
      content: JSON.stringify({ conditions: { npu: {} } }) }
  ];
}

test('CPU and paired NPU entries are distinguished; only the running CPU is selectable', () => {
  const [cpu, npu] = pair();
  assert.equal(isPairedNpu(cpu), false);
  assert.equal(isPairedNpu(npu), true);
  assert.deepEqual(selectRunningCpuEnvironment([cpu, npu], { instanceId: 'cpu-id' }), cpu);
  assert.throws(() => selectRunningCpuEnvironment([cpu, npu], { instanceId: 'npu-id' }), /CPU SSH environment/);
  assert.throws(() => selectRunningCpuEnvironment([{ ...cpu, status: 4 }], { instanceId: 'cpu-id' }), /not running/);
  assert.equal(isPairedNpu({ id: 'legacy-id', status: 2, content: { conditions: { npu: true } } }), false);
});

test('only an explicit public-key rejection authorizes fetching a replacement key', () => {
  assert.equal(sshDiagnostic('developer@127.0.0.1: Permission denied (publickey,password).').code, 'SSH_PUBLICKEY_REJECTED');
  assert.equal(sshDiagnostic('Permission denied (publickey).').code, 'SSH_PUBLICKEY_REJECTED');
  assert.equal(sshDiagnostic('Load key "cpu-key": No such file or directory').code, 'SSH_IDENTITY_MISSING');
  assert.equal(sshDiagnostic('Host key verification failed.').code, 'SSH_HOSTKEY_ERROR');
  assert.equal(sshDiagnostic('Connection timed out').code, 'SSH_TRANSPORT_ERROR');
});

test('the cloud OpenSSH private-key format is validated before the SSH probe', () => {
  const u32 = value => { const buffer = Buffer.alloc(4); buffer.writeUInt32BE(value); return buffer; };
  const str = value => { const data = Buffer.isBuffer(value) ? value : Buffer.from(value); return Buffer.concat([u32(data.length), data]); };
  const publicBlob = Buffer.concat([str('ssh-ed25519'), str(Buffer.alloc(32, 7))]);
  const encoded = Buffer.concat([Buffer.from('openssh-key-v1\0'), str('none'), str('none'), str(''), u32(1), str(publicBlob), str(Buffer.alloc(48, 3))]);
  validatePrivateKey('-----BEGIN OPENSSH PRIVATE KEY-----\n' + encoded.toString('base64') + '\n-----END OPENSSH PRIVATE KEY-----');
  assert.throws(() => validatePrivateKey('-----BEGIN OPENSSH PRIVATE KEY-----\n!!!\n-----END OPENSSH PRIVATE KEY-----'), /unreadable/);
});

test('a working cached identity is retained without fetching or rotating credentials', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cannlab-identity-'));
  try {
    const file = path.join(dir, 'cpu-key'); fs.writeFileSync(file, 'cached-key'); let fetches = 0;
    const result = await ensureAuthorizedIdentity({ identityPath: file, fetchCurrentKey: async () => { fetches++; return 'new-key'; },
      verify: async candidate => { assert.equal(candidate, file); } });
    assert.deepEqual(result, { refreshed: false }); assert.equal(fetches, 0); assert.equal(fs.readFileSync(file, 'utf8'), 'cached-key');
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

test('a stale key is replaced only after the current CPU key passes SSH authentication', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cannlab-identity-'));
  try {
    const file = path.join(dir, 'cpu-key'); fs.writeFileSync(file, 'stale-key');
    const fresh = crypto.generateKeyPairSync('ed25519').privateKey.export({ format: 'pem', type: 'pkcs8' });
    let fetches = 0, attempts = 0;
    const result = await ensureAuthorizedIdentity({ identityPath: file,
      fetchCurrentKey: async () => { fetches++; return fresh; },
      verify: async candidate => { attempts++; if (candidate === file) throw Object.assign(new Error('public key rejected'), { code: 'SSH_PUBLICKEY_REJECTED' });
        assert.equal(crypto.createPrivateKey(fs.readFileSync(candidate)).asymmetricKeyType, 'ed25519'); }
    });
    assert.deepEqual(result, { refreshed: true }); assert.equal(fetches, 1); assert.equal(attempts, 2);
    assert.equal(crypto.createPrivateKey(fs.readFileSync(file)).asymmetricKeyType, 'ed25519');
    assert.deepEqual(fs.readdirSync(dir), ['cpu-key']);
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

test('a replacement key that fails authentication leaves the working directory intact', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cannlab-identity-'));
  try {
    const file = path.join(dir, 'cpu-key'); fs.writeFileSync(file, 'cached-key');
    const fresh = crypto.generateKeyPairSync('ed25519').privateKey.export({ format: 'pem', type: 'pkcs8' });
    await assert.rejects(ensureAuthorizedIdentity({ identityPath: file, fetchCurrentKey: async () => fresh,
      verify: async candidate => { if (candidate === file) throw Object.assign(new Error('public key rejected'), { code: 'SSH_PUBLICKEY_REJECTED' });
        throw Object.assign(new Error('public key rejected'), { code: 'SSH_PUBLICKEY_REJECTED' }); }
    }), { code: 'SSH_PUBLICKEY_REJECTED' });
    assert.equal(fs.readFileSync(file, 'utf8'), 'cached-key'); assert.deepEqual(fs.readdirSync(dir), ['cpu-key']);
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

test('a host-key error never overwrites the identity or fetches a replacement key', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'cannlab-identity-'));
  try {
    const file = path.join(dir, 'cpu-key'); fs.writeFileSync(file, 'cached-key'); let fetches = 0;
    await assert.rejects(ensureAuthorizedIdentity({ identityPath: file, fetchCurrentKey: async () => { fetches++; return 'fresh-key'; },
      verify: async () => { throw Object.assign(new Error('host key mismatch'), { code: 'SSH_HOSTKEY_ERROR' }); }
    }), { code: 'SSH_HOSTKEY_ERROR' });
    assert.equal(fetches, 0); assert.equal(fs.readFileSync(file, 'utf8'), 'cached-key'); assert.deepEqual(fs.readdirSync(dir), ['cpu-key']);
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});
