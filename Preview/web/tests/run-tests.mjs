import { build } from 'esbuild';
import { mkdir, rm } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(__dirname, '..');
const outDir = path.join(__dirname, '.compiled');

await rm(outDir, { recursive: true, force: true });
await mkdir(outDir, { recursive: true });

try {
  await build({
    entryPoints: [
      path.join(webRoot, 'src', 'autosave-core.ts'),
      path.join(webRoot, 'src', 'search-core.ts'),
    ],
    outdir: outDir,
    bundle: true,
    format: 'esm',
    platform: 'node',
    target: 'node20',
    sourcemap: false,
  });

  const result = spawnSync(
    process.execPath,
    ['--test', path.join(__dirname, 'autosave.test.mjs')],
    { cwd: webRoot, stdio: 'inherit' },
  );

  process.exitCode = result.status ?? 1;
} finally {
  await rm(outDir, { recursive: true, force: true });
}
