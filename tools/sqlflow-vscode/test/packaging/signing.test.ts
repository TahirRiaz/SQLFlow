import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import JSZip from 'jszip';
import {
    heldPlatforms,
    marketplacePlatforms,
    openPackage,
    packagedPrograms,
    putPrograms,
    windowsProgramEntries,
    writePackage,
} from '../../signing/windows.mts';

// Signing the Windows programs of a release (signing/windows.mts): each one the package ships, found by its header,
// signed once and put back where it was, with the rest of the package as the packager left it.

const scratch = mkdtempSync(join(tmpdir(), 'sqlflow-signing-'));
after(() => rmSync(scratch, { recursive: true, force: true }));

/** Bytes a Windows program starts with, then some of its own. */
function program(size = 4096): Buffer {
    return Buffer.concat([Buffer.from('MZ'), randomBytes(size)]);
}

/** A program as signing leaves it: its bytes, then a signature. */
function signedFrom(unsigned: Buffer): Buffer {
    return Buffer.concat([unsigned, Buffer.from('signature')]);
}

/** A package holding the given entries, in order, as the packager writes one. */
async function packageOf(entries: [string, Buffer | string][]): Promise<Buffer> {
    const zip = new JSZip();
    for (const [name, bytes] of entries) {
        zip.file(name, bytes, { binary: true, createFolders: false, date: new Date(Date.UTC(2026, 11, 21, 1, 2, 4)), unixPermissions: 0o100755 });
    }
    return zip.generateAsync({ type: 'nodebuffer', compression: 'DEFLATE', platform: 'UNIX' });
}

const lsp = program();
const mcp = program();
const cli = program();

/** A Windows package as the packager makes one: its manifest, its code and the three programs. */
function windowsPackage(): Promise<Buffer> {
    return packageOf([
        ['extension.vsixmanifest', '<PackageManifest/>'],
        ['[Content_Types].xml', '<Types/>'],
        ['extension/package.json', '{"name":"sqlflow"}'],
        ['extension/bin/sqlflow-lsp.exe', lsp],
        ['extension/dist/extension.js', 'module.exports = {};'],
        ['extension/bin/sqlflow-mcp.exe', mcp],
        ['extension/bin/sqlflow.exe', cli],
        ['extension/THIRD-PARTY-NOTICES.txt', 'notices'],
    ]);
}

const sha256 = (bytes: Buffer): string => createHash('sha256').update(bytes).digest('hex');

test('a Windows package ships three programs, the ones the packager builds', () => {
    assert.deepEqual(windowsProgramEntries(), ['extension/bin/sqlflow-lsp.exe', 'extension/bin/sqlflow-mcp.exe', 'extension/bin/sqlflow.exe']);
});

test("a package's programs are found with the hash of their bytes", async () => {
    const programs = await packagedPrograms(await openPackage(await windowsPackage()));
    assert.deepEqual(
        programs.map((found) => [found.entry, found.file, found.sha256]).sort(),
        [
            ['extension/bin/sqlflow-lsp.exe', 'sqlflow-lsp.exe', sha256(lsp)],
            ['extension/bin/sqlflow-mcp.exe', 'sqlflow-mcp.exe', sha256(mcp)],
            ['extension/bin/sqlflow.exe', 'sqlflow.exe', sha256(cli)],
        ],
    );
});

test('a program under any other name is found by its header, and the package is refused before anything is signed', async () => {
    const bytes = await packageOf([
        ['extension/bin/sqlflow-lsp.exe', lsp],
        ['extension/bin/sqlflow-mcp.exe', mcp],
        ['extension/bin/sqlflow.exe', cli],
        ['extension/node_modules/native/addon.node', program()],
    ]);
    await assert.rejects(packagedPrograms(await openPackage(bytes)), /also holds extension\/node_modules\/native\/addon\.node\. Nothing was signed/);
});

test('a package that lacks a program is refused', async () => {
    const bytes = await packageOf([
        ['extension/bin/sqlflow-lsp.exe', lsp],
        ['extension/bin/sqlflow-mcp.exe', mcp],
        ['extension/bin/sqlflow.exe', 'not a program'],
    ]);
    await assert.rejects(packagedPrograms(await openPackage(bytes)), /lacks extension\/bin\/sqlflow\.exe/);
});

test('a package whose bytes do not match their checksums is refused', async () => {
    const bytes = await windowsPackage();
    const at = bytes.indexOf(Buffer.from('extension/package.json')) + 'extension/package.json'.length + 2;
    bytes[at] ^= 0xff;
    await assert.rejects(async () => packagedPrograms(await openPackage(bytes)));
});

test('the signed programs go back into their entries, and every other entry keeps its bytes and its place', async () => {
    const original = await openPackage(await windowsPackage());
    const names = Object.keys(original.files);
    const zip = await openPackage(await windowsPackage());
    const signed = new Map([
        ['sqlflow-lsp.exe', signedFrom(lsp)],
        ['sqlflow-mcp.exe', signedFrom(mcp)],
        ['sqlflow.exe', signedFrom(cli)],
    ]);
    await putPrograms(zip, signed);
    const written = await openPackage(await writePackage(zip));

    assert.deepEqual(Object.keys(written.files), names);
    for (const name of names) {
        const bytes = await written.files[name].async('nodebuffer');
        const file = name.slice('extension/bin/'.length);
        if (signed.has(file) && name.startsWith('extension/bin/')) {
            assert.ok(bytes.equals(signed.get(file) as Buffer), `${name} holds the signed program`);
        } else {
            assert.ok(bytes.equals(await original.files[name].async('nodebuffer')), `${name} is as it was`);
        }
        assert.equal(written.files[name].date.getTime(), original.files[name].date.getTime(), `${name} keeps its date`);
        assert.equal(written.files[name].unixPermissions, original.files[name].unixPermissions, `${name} keeps its permissions`);
    }
});

test('a program that was not signed is refused, so an unsigned program is never put back as a signed one', async () => {
    const zip = await openPackage(await windowsPackage());
    const signed = new Map([
        ['sqlflow-lsp.exe', signedFrom(lsp)],
        ['sqlflow-mcp.exe', mcp],
        ['sqlflow.exe', signedFrom(cli)],
    ]);
    await assert.rejects(putPrograms(zip, signed), /The signed sqlflow-mcp\.exe is the unsigned one/);
});

test('a signed file that is not a program is refused', async () => {
    const zip = await openPackage(await windowsPackage());
    const signed = new Map([
        ['sqlflow-lsp.exe', signedFrom(lsp)],
        ['sqlflow-mcp.exe', Buffer.from('an error page')],
        ['sqlflow.exe', signedFrom(cli)],
    ]);
    await assert.rejects(putPrograms(zip, signed), /The signed sqlflow-mcp\.exe is not a Windows program/);
});

test('signed programs that are not the package\'s own are refused', async () => {
    const zip = await openPackage(await windowsPackage());
    const signed = new Map([
        ['sqlflow-lsp.exe', signedFrom(lsp)],
        ['sqlflow.exe', signedFrom(cli)],
    ]);
    await assert.rejects(putPrograms(zip, signed), /the signed ones given are sqlflow-lsp\.exe, sqlflow\.exe/);
});

test('the command line takes the programs out of a package and puts signed ones back', async () => {
    const script = fileURLToPath(new URL('../../signing/windows.mts', import.meta.url));
    const unsigned = join(scratch, 'unsigned.vsix');
    const folder = join(scratch, 'programs');
    const out = join(scratch, 'signed.vsix');
    writeFileSync(unsigned, await windowsPackage());

    const taken = execFileSync(process.execPath, [script, 'take', unsigned, folder], { encoding: 'utf8' });
    assert.deepEqual(taken.trim().split(/\r?\n/).sort(), [
        `${sha256(lsp)} sqlflow-lsp.exe`,
        `${sha256(mcp)} sqlflow-mcp.exe`,
        `${sha256(cli)} sqlflow.exe`,
    ].sort());
    for (const [file, bytes] of [['sqlflow-lsp.exe', lsp], ['sqlflow-mcp.exe', mcp], ['sqlflow.exe', cli]] as const) {
        assert.ok(readFileSync(join(folder, file)).equals(bytes), file);
        writeFileSync(join(folder, file), signedFrom(bytes));
    }

    execFileSync(process.execPath, [script, 'put', unsigned, folder, out], { encoding: 'utf8' });
    const programs = await packagedPrograms(await openPackage(readFileSync(out)));
    assert.deepEqual(
        programs.map((found) => [found.file, found.sha256]).sort(),
        [
            ['sqlflow-lsp.exe', sha256(signedFrom(lsp))],
            ['sqlflow-mcp.exe', sha256(signedFrom(mcp))],
            ['sqlflow.exe', sha256(signedFrom(cli))],
        ],
    );
});

/** The Marketplace's answer to an extension query, holding a version for the given platforms. */
function answer(versions: [string, string | undefined][]): unknown {
    return {
        results: [{
            extensions: [{
                extensionName: 'sqlflow',
                versions: versions.map(([version, targetPlatform]) => ({ version, targetPlatform, flags: 'validated' })),
            }],
        }],
    };
}

test('the platforms the Marketplace holds a version for are read from its answer', () => {
    const held = answer([['3.0.1', 'linux-x64'], ['3.0.1', 'win32-x64'], ['3.0.0', 'darwin-arm64'], ['3.0.1', undefined]]);
    assert.deepEqual(heldPlatforms(held, '3.0.1'), ['linux-x64', 'win32-x64', 'universal']);
    assert.deepEqual(heldPlatforms(held, '3.0.2'), []);
});

test('an extension the Marketplace does not hold holds no platform', () => {
    assert.deepEqual(heldPlatforms({ results: [{ extensions: [] }] }, '3.0.1'), []);
});

test('an answer without results is refused, never read as holding nothing', () => {
    assert.throws(() => heldPlatforms({ message: 'rate limited' }, '3.0.1'), /answered without results/);
});

test('the Marketplace is asked for every version of the extension', async () => {
    let asked: { url: string; body: unknown } | undefined;
    const fetcher = (async (url: string | URL | Request, init?: RequestInit) => {
        asked = { url: String(url), body: JSON.parse(String(init?.body)) };
        return new Response(JSON.stringify(answer([['3.0.1', 'win32-x64']])), { status: 200 });
    }) as typeof fetch;
    assert.deepEqual(await marketplacePlatforms('delta-forge.sqlflow', '3.0.1', fetcher), ['win32-x64']);
    assert.equal(asked?.url, 'https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery');
    assert.deepEqual(asked?.body, {
        filters: [{ criteria: [{ filterType: 7, value: 'delta-forge.sqlflow' }, { filterType: 8, value: 'Microsoft.VisualStudio.Code' }], pageNumber: 1, pageSize: 1 }],
        flags: 1,
    });
});

test('a Marketplace that does not answer stops the signing', async () => {
    const fetcher = (async () => new Response('busy', { status: 503, statusText: 'Service Unavailable' })) as typeof fetch;
    await assert.rejects(marketplacePlatforms('delta-forge.sqlflow', '3.0.1', fetcher), /answered 503 Service Unavailable/);
});
