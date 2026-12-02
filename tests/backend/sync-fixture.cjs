'use strict';
const command = process.argv[2];
const data = command?.match(/printf '%s' '([A-Za-z0-9+/=]+)' \| base64 -d/);
if (command !== process.env.CANNLAB_SYNC_FIXTURE_ARG) process.exitCode = 43;
else if (!data || Buffer.from(data[1], 'base64').toString('utf8') !== 'sync_1 /mnt/workspace/project/ /mnt/workspace/project-copy/ yes\n') process.exitCode = 42;
else if (process.env.CANNLAB_SYNC_FIXTURE_FAIL === '1') process.exitCode = 44;
else console.log('[STAGE_SYNC_PUSH_DONE]');
