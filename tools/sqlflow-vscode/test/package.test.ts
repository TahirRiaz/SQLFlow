import assert from 'node:assert/strict';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

// What the Marketplace shows of the extension and how it is released: the listing, the files a package carries, and
// the two workflows that build and publish it (.github/workflows/vscode-build.yml and vscode-publish.yml).

const here = dirname(fileURLToPath(import.meta.url));
const folder = join(here, '..');
const repository = join(folder, '..', '..');
const workflows = join(repository, '.github', 'workflows');
const manifest = JSON.parse(readFileSync(join(folder, 'package.json'), 'utf8'));

test('the package says what the Marketplace shows of it', () => {
    // DeltaForge's publisher, whose token the release workflow publishes with: an extension's id never changes.
    assert.equal(`${manifest.publisher}.${manifest.name}`, 'delta-forge.sqlflow');
    assert.match(manifest.version, /^\d+\.\d+\.\d+$/);
    assert.ok(manifest.displayName && manifest.description.length <= 250, 'a name and a description that fits a listing');
    assert.ok(manifest.repository?.url && manifest.bugs?.url && manifest.homepage && manifest.license);
    assert.ok(Array.isArray(manifest.keywords) && manifest.keywords.length > 0 && manifest.keywords.length <= 30, 'at most thirty keywords');
    assert.equal(new Set(manifest.keywords).size, manifest.keywords.length, 'no keyword twice');
    assert.match(manifest.galleryBanner.color, /^#[0-9a-f]{6}$/i);
    const categories = ['Programming Languages', 'Snippets', 'Linters', 'Themes', 'Debuggers', 'Formatters', 'Keymaps', 'SCM Providers', 'Other',
        'Extension Packs', 'Language Packs', 'Data Science', 'Machine Learning', 'Visualization', 'Notebooks', 'Education', 'Testing', 'AI', 'Chat'];
    for (const category of manifest.categories) {
        assert.ok(categories.includes(category), category);
    }
});

test('the extension carries SQLFlow\'s version, which its crates and its GUI state too', () => {
    const crates = readFileSync(join(repository, 'tools', 'Cargo.toml'), 'utf8');
    const gui = JSON.parse(readFileSync(join(repository, 'gui', 'package.json'), 'utf8'));
    const assemblies = readFileSync(join(repository, 'Directory.Build.props'), 'utf8');
    assert.match(crates, new RegExp(`^\\[workspace\\.package\\]\\r?\\nversion = "${manifest.version.replaceAll('.', '\\.')}"`, 'm'));
    assert.equal(gui.version, manifest.version);
    // SQLFlow's own, unless a product that builds SQLFlow's projects states its version, which it keeps apart.
    assert.ok(assemblies.includes(`<Version Condition="'$(Version)' == ''">${manifest.version}</Version>`), 'Directory.Build.props');
    assert.match(assemblies, /<Import Project="\$\(MSBuildThisFileDirectory\)\.\.\\SqlFlow\.Product\.props"/);
});

test('the icon is a PNG of at least 128 pixels a side, which the Marketplace asks for', () => {
    assert.match(manifest.icon, /\.png$/);
    const icon = readFileSync(join(folder, manifest.icon));
    assert.equal(icon.subarray(1, 4).toString('latin1'), 'PNG');
    const [width, height] = [icon.readUInt32BE(16), icon.readUInt32BE(20)];
    assert.equal(width, height, 'square');
    assert.ok(width >= 128, `${width} pixels`);
});

test('the activity bar and the side bar carry SQLFlow\'s mark, not the glyph a flow\'s file carries', () => {
    const container = manifest.contributes.viewsContainers.activitybar[0];
    const view = manifest.contributes.views.sqlflow[0];
    const flowGlyph = manifest.contributes.languages.find((language: { id: string }) => language.id === 'sqlflow-flow').icon.dark;
    for (const icon of [container.icon, view.icon]) {
        assert.equal(icon, './resources/sqlflow.svg');
        assert.notEqual(icon, flowGlyph);
        const mark = readFileSync(join(folder, icon), 'utf8');
        // The editor draws an activity bar icon as a mask in the theme's colour: one colour, in a box of 24, with no
        // picture or page of its own to fetch.
        assert.match(mark, /^<svg [^>]*viewBox="0 0 24 24"[^>]*fill="currentColor"/);
        assert.doesNotMatch(mark, /<image|href=|#[0-9a-f]{3,6}\b/i);
    }
});

test('the package carries a readme and a change log with the version\'s notes', () => {
    for (const file of ['README.md', 'CHANGELOG.md']) {
        assert.ok(existsSync(join(folder, file)), file);
    }
    const readme = readFileSync(join(folder, 'README.md'), 'utf8');
    // The Marketplace shows a picture only from an https address; a path into the repository would show nothing there.
    for (const [, source] of readme.matchAll(/!\[[^\]]*\]\(([^)\s]+)/g)) {
        assert.match(source, /^https:\/\/.+\.(png|gif|jpg)$/, source);
    }
    for (const walkthrough of manifest.contributes.walkthroughs ?? []) {
        for (const step of walkthrough.steps) {
            assert.ok(existsSync(join(folder, step.media.markdown)), step.media.markdown);
        }
    }
    const heading = `## [${manifest.version}]`;
    const changelogLines = readFileSync(join(folder, 'CHANGELOG.md'), 'utf8').split(/\r?\n/);
    assert.ok(changelogLines.some((line) => line.startsWith(heading)), `CHANGELOG.md has no '${heading}' line`);
});

// Publishing is a person's decision, taken per release. Nothing builds or publishes the extension on a push, a merge,
// a tag, a release or a schedule, and no other workflow starts the two that do.
test('the extension is built and published only when a person starts the workflow', () => {
    /** The events a workflow starts on: the keys under its top-level `on:`. */
    const startsOn = (file: string): string[] => {
        const lines = readFileSync(join(workflows, file), 'utf8').split(/\r?\n/);
        const from = lines.findIndex((line) => /^on:\s*$/.test(line));
        assert.ok(from >= 0, `${file} names what starts it under a top-level 'on:'`);
        const events: string[] = [];
        for (const line of lines.slice(from + 1)) {
            if (/^\S/.test(line)) {
                break;
            }
            const event = /^ {2}([a-z_]+):/.exec(line);
            if (event) {
                events.push(event[1]);
            }
        }
        return events;
    };
    for (const file of ['vscode-build.yml', 'vscode-publish.yml']) {
        assert.deepEqual(startsOn(file), ['workflow_dispatch'], file);
    }
    for (const file of readdirSync(workflows).filter((name) => /\.ya?ml$/.test(name))) {
        const text = readFileSync(join(workflows, file), 'utf8');
        if (file !== 'vscode-publish.yml') {
            assert.doesNotMatch(text, /\b(vsce|ovsx)\b[^\n]*\bpublish\b/, `${file} publishes nothing to a marketplace`);
        }
        assert.doesNotMatch(text, /gh\s+workflow\s+run\s+\S*vscode-(build|publish)/, `${file} starts neither release workflow`);
        assert.doesNotMatch(text, /vscode-(build|publish)\.yml\/dispatches/, `${file} starts neither release workflow`);
        assert.doesNotMatch(text, /uses:\s*\.\/\.github\/workflows\/vscode-(build|publish)\.yml/, `${file} calls neither release workflow`);
    }
});

// DigiCert KeyLocker counts one signature for every file it signs, against an allowance that is paid for. So the Windows
// programs are signed in one job that starts once every platform has packaged, signs the programs of the finished package
// once each, and keeps what it signs for a run's later attempts; and that job is the only one given the KeyLocker secrets.
test('the Windows programs are signed in a job of their own, once every platform has packaged', () => {
    const lines = readFileSync(join(workflows, 'vscode-build.yml'), 'utf8').split(/\r?\n/);
    const from = lines.findIndex((line) => /^jobs:\s*$/.test(line));
    assert.ok(from >= 0, "vscode-build.yml has a top-level 'jobs:'");
    /** Each job's lines, by its name. */
    const jobs = new Map<string, string>();
    let current: string | undefined;
    for (const line of lines.slice(from + 1)) {
        if (/^\S/.test(line)) {
            break;
        }
        const job = /^ {2}([a-z][a-z0-9-]*):\s*$/.exec(line);
        if (job) {
            current = job[1];
            jobs.set(current, '');
        } else if (current !== undefined) {
            jobs.set(current, `${jobs.get(current)}${line}\n`);
        }
    }
    assert.deepEqual([...jobs.keys()], ['package', 'sign-windows']);
    const signing = [...jobs].filter(([, body]) => /\bsmctl\b|secrets\.SM_/.test(body)).map(([name]) => name);
    assert.deepEqual(signing, ['sign-windows'], 'only sign-windows holds the KeyLocker secrets or runs smctl');

    const sign = jobs.get('sign-windows') ?? '';
    assert.match(sign, /^ {4}needs: package$/m, 'it starts once every platform has packaged');
    assert.match(sign, /^ {4}if: inputs\.sign$/m);
    assert.match(sign, /signing\/windows\.mts take /, 'it signs the programs of the finished package');
    assert.match(sign, /signing\/windows\.mts held win32-x64/, 'it never signs a version the Marketplace holds');
    assert.match(sign, /signing\/windows\.mts put /, 'it puts the signed programs back into that package');
    assert.match(sign, /name: signed-win32-x64-\$\{\{ github\.run_attempt \}\}/, 'it keeps what it signs');
    assert.match(sign, /startswith\("signed-win32-x64-"\)/, 'it takes what an earlier attempt signed');
    assert.match(sign, /name: vsix-win32-x64$/m, 'it keeps the signed package as the one a publish takes');

    const packaging = jobs.get('package') ?? '';
    assert.match(packaging, /'unsigned-win32-x64'/, 'the Windows package is kept unsigned under a name a publish never takes');
});

test('a package leaves out its sources and what a hosted page never loads, and keeps what it runs', () => {
    const ignored = readFileSync(join(folder, '.vscodeignore'), 'utf8').split(/\r?\n/).filter((line) => line !== '');
    for (const pattern of ['src/**', 'test/**', 'node_modules/**', 'dist/hosted/assets/*.wasm', 'dist/hosted/assets/*.worker-*.js']) {
        assert.ok(ignored.includes(pattern), pattern);
    }
    assert.ok(ignored.includes('!dist/hosted/.vite/manifest.json'), 'the list of the hosted build\'s files, which the extension reads');
    for (const kept of ['dist/**', 'bin/**', 'resources/**', 'dist/hosted/**', 'THIRD-PARTY-NOTICES.txt', 'LICENSE', 'README.md', 'CHANGELOG.md']) {
        assert.ok(!ignored.includes(kept), kept);
    }
    // The packager's own scripts and the signing configuration are a release's, not the extension's.
    for (const script of ['package.mjs', 'notices.mts', 'programs.mts', 'signing/**', 'publish/**']) {
        assert.ok(ignored.includes(script), script);
    }
});
