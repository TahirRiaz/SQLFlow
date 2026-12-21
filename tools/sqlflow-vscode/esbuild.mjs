import { build, context } from 'esbuild';
import { execSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, rmSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { shippedPrograms } from './programs.mts';

const here = dirname(fileURLToPath(import.meta.url));
const repoRoot = join(here, '..', '..');
const watch = process.argv.includes('--watch');
const production = process.argv.includes('--production');

/** Copies the documentation into dist so the docs browser works offline: the reference pages into dist/reference and
 * the wiki beside them into dist/wiki, where the docs browser looks for a wiki page (src/docs/docs.ts). A package has to
 * hold the reference pages, so one without them stops. */
function copyDocs() {
    for (const corpus of ['reference', 'wiki']) {
        const src = join(repoRoot, 'docs', corpus);
        const dst = join(here, 'dist', corpus);
        rmSync(dst, { recursive: true, force: true });
        if (!existsSync(src)) {
            if (production && corpus === 'reference') {
                throw new Error(`[esbuild] docs/reference is not at ${src}, and a package has to carry it.`);
            }
            console.warn(`[esbuild] docs/${corpus} not found at ${src}; the docs browser will not show it.`);
            continue;
        }
        mkdirSync(dst, { recursive: true });
        cpSync(src, dst, { recursive: true });
        console.log(`[esbuild] copied docs/${corpus} -> dist/${corpus}`);
    }
}

/** Stages the built programs into bin/ when they exist. A checkout finds them in their target folders; a package has to
 * hold them, and holds release builds only (programs.mts). */
function copyBinaries() {
    const bin = join(here, 'bin');
    mkdirSync(bin, { recursive: true });
    for (const program of shippedPrograms({ production })) {
        if (program.built) {
            cpSync(program.built, join(bin, program.file));
            console.log(`[esbuild] staged ${program.built}`);
        } else if (production) {
            throw new Error(`[esbuild] ${program.name} has no release build, and a package has to hold it: node package.mjs builds it. Looked in ${program.candidates.join(', ')}.`);
        }
    }
}

/**
 * Builds the pages and the side bar the extension shows: the GUI's hosted build (`npm run build:hosted` in gui/),
 * which writes into dist/hosted. A package always builds them anew; a checkout builds them when it has none, and
 * `npm run bundle:hosted` builds them again after the GUI changed.
 */
function buildHostedPages() {
    if (!production && existsSync(join(here, 'dist', 'hosted', '.vite', 'manifest.json'))) {
        return;
    }
    const gui = join(repoRoot, 'gui');
    if (!existsSync(join(gui, 'node_modules'))) {
        throw new Error(`[esbuild] the pages are built from ${gui}, which has no packages installed: run npm ci there first.`);
    }
    console.log('[esbuild] building the hosted pages');
    execSync('npm run build:hosted', { cwd: gui, stdio: 'inherit' });
}

const options = {
    entryPoints: [join(here, 'src', 'extension.ts')],
    bundle: true,
    outfile: join(here, 'dist', 'extension.js'),
    platform: 'node',
    target: 'node18',
    format: 'cjs',
    external: ['vscode'],
    sourcemap: !production,
    minify: production,
    logLevel: 'info',
};

copyDocs();
copyBinaries();
buildHostedPages();
// A package carries the licence the repository is under, from the one file that states it.
cpSync(join(repoRoot, 'LICENSE'), join(here, 'LICENSE'));

if (watch) {
    const ctx = await context(options);
    await ctx.watch();
    console.log('[esbuild] watching…');
} else {
    await build(options);
    console.log('[esbuild] build complete');
}
