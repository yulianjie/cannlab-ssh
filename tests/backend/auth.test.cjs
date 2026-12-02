'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const store = require('../../src/backend/store.cjs');
const apiPath = require.resolve('../../src/backend/api.cjs');
async function withAuth(initial, request, run) {
  const originalLoad = store.loadSecret, originalSave = store.saveSecret, originalFetch = global.fetch;
  let value = structuredClone(initial), saved = 0;
  store.loadSecret = () => structuredClone(value);
  store.saveSecret = (file, next) => { assert.equal(file, 'auth.dpapi'); value = structuredClone(next); saved++; };
  global.fetch = request; delete require.cache[apiPath];
  const cloud = require(apiPath);
  try { await run(cloud, () => ({ value, saved })); }
  finally { store.loadSecret = originalLoad; store.saveSecret = originalSave; global.fetch = originalFetch; delete require.cache[apiPath]; }
}
const response = (body, status = 200) => ({ ok: status === 200, status, json: async () => body });
test('near-expiry token is refreshed, rotating the refresh token and encrypted record', async () => {
  let requests = 0;
  await withAuth({ oauth_access_token: 'test-old', oauth_refresh_token: 'test-refresh', oauth_expires_at: Date.now() + 300000 },
    async (url, options) => {
      requests++; assert.equal(options.method, 'POST'); assert.equal(url.searchParams.get('grant_type'), 'refresh_token');
      return response({ access_token: 'test-new', refresh_token: 'test-rotated', expires_in: 3600 });
    }, async (cloud, state) => {
      assert.equal(await cloud.accessToken(), 'test-new'); assert.equal(requests, 1);
      assert.equal(state().saved, 1); assert.equal(state().value.oauth_refresh_token, 'test-rotated');
      assert(state().value.oauth_expires_at > Date.now() + 3500000);
    });
});
test('valid token does not trigger an unnecessary refresh', async () => {
  await withAuth({ oauth_access_token: 'test-valid', oauth_refresh_token: 'test-refresh', oauth_expires_at: Date.now() + 7200000 },
    async () => { throw new Error('unexpected request'); }, async (cloud, state) => {
      assert.equal(await cloud.accessToken(), 'test-valid'); assert.equal(state().saved, 0);
    });
});
test('simultaneous timer and API requests perform one refresh', async () => {
  let requests = 0;
  await withAuth({ oauth_access_token: 'test-old', oauth_refresh_token: 'test-refresh', oauth_expires_at: 1 },
    async () => { requests++; await new Promise(resolve => setTimeout(resolve, 20)); return response({ access_token: 'test-new', expires_in: 3600 }); },
    async (cloud, state) => {
      const tokens = await Promise.all([cloud.accessToken(), cloud.accessToken()]);
      assert.deepEqual(tokens, ['test-new', 'test-new']); assert.equal(requests, 1); assert.equal(state().saved, 1);
    });
});
test('HTTP 401 forces token refresh and retries the API once', async () => {
  let requests = 0;
  await withAuth({ oauth_access_token: 'test-old', oauth_refresh_token: 'test-refresh', oauth_expires_at: Date.now() + 7200000 },
    async (url, options) => {
      requests++;
      if (requests === 1) { assert.equal(options.headers['access-token'], 'test-old'); return response({}, 401); }
      if (requests === 2) return response({ access_token: 'test-new', expires_in: 3600 });
      assert.equal(options.headers['access-token'], 'test-new'); return response({ error_code: '0000', result: { ready: true } });
    }, async (cloud) => { assert.deepEqual(await cloud.api('/instances?devenv_type=1'), { ready: true }); assert.equal(requests, 3); });
});
