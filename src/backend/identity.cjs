'use strict';

const fs = require('node:fs');
const crypto = require('node:crypto');

function isPublicKeyRejection(error) {
  return error?.code === 'SSH_PUBLICKEY_REJECTED';
}

function sshDiagnostic(stderr) {
  const message = String(stderr || '');
  if (/REMOTE HOST IDENTIFICATION HAS CHANGED|Host key verification failed|No .* host key is known|Host key .* not cached/i.test(message)) {
    return { code: 'SSH_HOSTKEY_ERROR', message: 'SSH host identity could not be verified. Confirm the environment and review its saved host key.' };
  }
  if (/No such file or directory/i.test(message) && /Identity file|Load key/i.test(message)) {
    return { code: 'SSH_IDENTITY_MISSING', message: 'The cached SSH identity is missing; fetching the current CPU environment key.' };
  }
  if (/Permission denied\s*\([^)]*publickey[^)]*\)/i.test(message) || /Server refused our key/i.test(message)) {
    return { code: 'SSH_PUBLICKEY_REJECTED', message: 'The cached SSH key was rejected; fetching the current key for the selected CPU environment.' };
  }
  return { code: 'SSH_TRANSPORT_ERROR', message: 'SSH public-key verification could not complete. Check the tunnel and connection.' };
}

function validatePrivateKey(privateKey) {
  if (typeof privateKey !== 'string') {
    throw new Error('Cloud API did not return a valid SSH private key.');
  }
  if (privateKey.includes('-----BEGIN ') && privateKey.includes('PRIVATE KEY-----')) {
    try { crypto.createPrivateKey(privateKey); return; } catch { /* OpenSSH's private-key envelope needs its own reader. */ }
  }
  const match = privateKey.trim().match(/^-----BEGIN OPENSSH PRIVATE KEY-----\s*([A-Za-z0-9+/=\r\n]+)\s*-----END OPENSSH PRIVATE KEY-----$/);
  if (!match) throw new Error('Cloud API returned an unreadable SSH private key.');
  let blob;
  try { blob = Buffer.from(match[1].replace(/\s/g, ''), 'base64'); }
  catch { throw new Error('Cloud API returned an unreadable SSH private key.'); }
  const magic = Buffer.from('openssh-key-v1\0'); let offset = magic.length;
  const readString = () => {
    if (offset + 4 > blob.length) throw new Error('Invalid OpenSSH key');
    const size = blob.readUInt32BE(offset); offset += 4;
    if (size > blob.length - offset) throw new Error('Invalid OpenSSH key');
    const value = blob.subarray(offset, offset + size); offset += size; return value;
  };
  try {
    if (blob.length < magic.length || !blob.subarray(0, magic.length).equals(magic)) throw new Error('Invalid key');
    if (readString().toString() !== 'none' || readString().toString() !== 'none') throw new Error('Unattended public-key login requires an unencrypted key.');
    readString();
    const count = blob.readUInt32BE(offset); offset += 4;
    if (count !== 1) throw new Error('Invalid key count');
    const publicBlob = readString(); readString();
    if (publicBlob.length < 4) throw new Error('Invalid public key');
    const typeLength = publicBlob.readUInt32BE(0);
    if (typeLength === 0 || typeLength > publicBlob.length - 4) throw new Error('Invalid public key type');
    const type = publicBlob.subarray(4, 4 + typeLength).toString();
    if (!['ssh-ed25519', 'ssh-rsa', 'ecdsa-sha2-nistp256', 'ecdsa-sha2-nistp384', 'ecdsa-sha2-nistp521'].includes(type)) throw new Error('Unsupported SSH key type');
  } catch (error) {
    if (error.message === 'Unattended public-key login requires an unencrypted key.') throw error;
    throw new Error('Cloud API returned an unreadable SSH private key.');
  }
}

function atomicWrite(file, contents) {
  const temp = `${file}.${process.pid}.${crypto.randomBytes(8).toString('hex')}.tmp`;
  try {
    fs.writeFileSync(temp, contents, { flag: 'wx', mode: 0o600 });
    fs.renameSync(temp, file);
  } finally {
    try { fs.rmSync(temp, { force: true }); } catch {}
  }
}

async function ensureAuthorizedIdentity({ identityPath, fetchCurrentKey, verify }) {
  try {
    await verify(identityPath);
    return { refreshed: false };
  } catch (error) {
    if (!isPublicKeyRejection(error) && error?.code !== 'SSH_IDENTITY_MISSING') throw error;
  }

  const privateKey = await fetchCurrentKey();
  validatePrivateKey(privateKey);
  const candidate = `${identityPath}.${process.pid}.${crypto.randomBytes(8).toString('hex')}.candidate`;
  try {
    fs.writeFileSync(candidate, privateKey, { flag: 'wx', mode: 0o600 });
    await verify(candidate);
    // Replace only after the cloud-issued key has passed a public-key-only login.
    fs.renameSync(candidate, identityPath);
  } finally {
    try { fs.rmSync(candidate, { force: true }); } catch {}
  }
  return { refreshed: true };
}

module.exports = { isPublicKeyRejection, sshDiagnostic, validatePrivateKey, atomicWrite, ensureAuthorizedIdentity };
