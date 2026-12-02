'use strict';

function isPairedNpu(environment) {
  if (!environment || !String(environment.pair_id || '').trim()) return false;
  let content = environment.content;
  if (typeof content === 'string') {
    try { content = JSON.parse(content); } catch { return false; }
  }
  // The extension checks presence/truthiness; the API can send NPU details as an object.
  return Boolean(content?.conditions?.npu);
}

function selectRunningCpuEnvironment(environments, profile = {}) {
  const eligible = environments.filter(environment => !isPairedNpu(environment));
  const id = profile.instanceId || profile.devEnvId;
  const selected = eligible.find(environment => environment.id === id || environment.devstage_id === id);
  if (!selected) throw new Error('Selected environment is unavailable as a CPU SSH environment. Refresh the environment list and select its CPU entry.');
  if (selected.status !== 2) throw new Error('Selected CPU environment is not running.');
  return selected;
}

module.exports = { isPairedNpu, selectRunningCpuEnvironment };
