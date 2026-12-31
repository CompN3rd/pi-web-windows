// Load the native binding from the installed PI WEB tree, not the build checkout.
const { createRequire } = require('node:module');
const { join } = require('node:path');
const [packageRoot, bash] = process.argv.slice(2);
const pty = createRequire(join(packageRoot, 'package.json'))('node-pty');
const terminal = pty.spawn(bash, ['--noprofile', '--norc', '-c', 'printf PI_WEB_PTY_OK'], {
  cwd: packageRoot,
  env: { ...process.env, BASH_ENV: '', SHELL: bash },
});
let output = '';
const timeout = setTimeout(() => {
  terminal.kill();
  throw new Error('Git Bash terminal timed out');
}, 15000);
terminal.onData(data => { output += data; });
terminal.onExit(({ exitCode }) => {
  clearTimeout(timeout);
  if (exitCode !== 0 || !output.includes('PI_WEB_PTY_OK')) {
    throw new Error(`Unexpected terminal result (${exitCode}): ${JSON.stringify(output)}`);
  }
});
