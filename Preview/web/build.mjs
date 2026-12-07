import { copyFile, mkdir } from 'node:fs/promises';
import { build } from 'esbuild';

await mkdir('dist', { recursive: true });
await Promise.all([
  copyFile('index.html', 'dist/index.html'),
  copyFile('../../Assets/zapret-manager.ico', 'dist/favicon.ico'),
  build({
    entryPoints: ['src/main.tsx'],
    outdir: 'dist',
    bundle: true,
    minify: true,
    target: 'chrome132',
    define: { 'process.env.NODE_ENV': '"production"' },
    legalComments: 'inline',
  }),
]);
