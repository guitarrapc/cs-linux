// The Web Function's entry file (the nodejs24.x runtime runs index.js): it starts the NativeAOT
// binary next to it, which serves on AWS_LAMBDA_HTTP_ENDPOINT, and passes Lambda's signals on.
// The environment of a Web Function has no HOME; /tmp is its only writable place.
import { spawn } from 'node:child_process';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const child = spawn(resolve(here, 'main'), {
  stdio: 'inherit',
  env: { HOME: '/tmp', CSLINUX_CACHE: '/tmp/cslinux', ...process.env },
});
child.on('exit', (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
for (const sig of ['SIGINT', 'SIGTERM']) process.on(sig, () => child.kill(sig));
