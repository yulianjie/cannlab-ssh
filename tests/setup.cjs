'use strict';
const path = require('node:path');
const os = require('node:os');
// Tests never use the real Documents/CANNLabTunnel account or SSH profiles.
process.env.CANNLAB_TUNNEL_DIR = path.resolve(__dirname, '../resources');
process.env.CANNLAB_STATE_DIR = path.join(os.tmpdir(), 'cannlab-ssh-unit-' + process.pid);
