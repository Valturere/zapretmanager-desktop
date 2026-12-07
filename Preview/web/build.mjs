import { copyFile, mkdir, readFile, writeFile } from 'node:fs/promises';
import { build } from 'esbuild';

const desktop = process.argv.includes('--desktop');
const output = process.argv.find(argument => argument.startsWith('--output-dir='));
const outdir = output?.slice('--output-dir='.length) || (desktop ? 'dist-desktop' : 'dist');
await mkdir(outdir, { recursive: true });
const html = await readFile('index.html', 'utf8');
await Promise.all([
  writeFile(outdir + '/index.html', desktop ? html.replace('ZapretManager · Preview', 'ZapretManager') : html),
  copyFile('../../Assets/zapret-manager.ico', outdir + '/favicon.ico'),
  build({
    entryPoints: { main: desktop ? 'src/desktop.tsx' : 'src/main.tsx' },
    outdir,
    bundle: true,
    minify: true,
    target: 'chrome132',
    define: { 'process.env.NODE_ENV': '"production"' },
    legalComments: 'inline',
  }),
]);
