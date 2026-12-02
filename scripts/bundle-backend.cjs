'use strict';
const path = require('node:path');
const esbuild = require('esbuild');
const root = path.resolve(__dirname, '..');
esbuild.buildSync({
  entryPoints: [path.join(root, 'src/backend/cli.cjs')],
  outfile: path.join(root, 'build/tunnel.cjs'),
  bundle: true, platform: 'node', target: 'node24', format: 'cjs',
  external: ['bufferutil', 'utf-8-validate'], legalComments: 'eof'
});
