import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import JSZip from 'jszip';
import { shippedPrograms } from '../programs.mts';

// The Windows half of a release's signing (.github/workflows/vscode-build.yml). DigiCert KeyLocker counts one signature
// for every file it signs, against an allowance that is paid for, so the release signs the Windows programs in a job of
// its own, after every platform has built, tested and packaged: whatever fails before it costs no signature. The job
// takes the programs out of the finished Windows package, signs each once, and puts the signed ones back in their places.
//
//   node signing/windows.mts take <package.vsix> <folder>        writes each program into the folder, one line each:
//                                                                `<sha256 of its bytes> <file>`
//   node signing/windows.mts put <package.vsix> <folder> <out>   writes the package again, with the folder's programs
//   node signing/windows.mts held <target>                       fails when the Marketplace already holds this version
//                                                                of the extension for the target platform

const here = dirname(fileURLToPath(import.meta.url));
const extension = join(here, '..');

/** Where a package keeps its programs. */
const BIN = 'extension/bin/';

/** The Marketplace's public query, which VS Code itself reads. */
const GALLERY = 'https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery';

/** A Windows program inside a package. */
export interface PackagedProgram {
    /** Its entry in the package. */
    entry: string;
    /** Its file name. */
    file: string;
    /** The SHA-256 of its bytes, in hex. */
    sha256: string;
    /** Its bytes. */
    bytes: Buffer;
}

/** The entries a Windows package keeps its programs in: the ones the packager ships, nothing else. */
export function windowsProgramEntries(): string[] {
    return shippedPrograms({ production: true, platform: 'win32' }).map((program) => `${BIN}${program.file}`).sort();
}

/** Whether bytes are a Windows program: a PE image, which starts with the DOS header's "MZ", whatever its name. */
export function isWindowsProgram(bytes: Uint8Array): boolean {
    return bytes.length >= 2 && bytes[0] === 0x4d && bytes[1] === 0x5a;
}

/** Opens a package, checking every entry's CRC as it is read. */
export async function openPackage(bytes: Buffer): Promise<JSZip> {
    return JSZip.loadAsync(bytes, { checkCRC32: true, createFolders: false });
}

/**
 * The Windows programs of a package. Every entry is read and a program is known by its header, so a program under
 * another name or in another folder is found too. A package whose programs are not exactly the ones the packager ships
 * is refused: a release signs only what it means to, and each of those once.
 */
export async function packagedPrograms(zip: JSZip): Promise<PackagedProgram[]> {
    const programs: PackagedProgram[] = [];
    for (const entry of Object.values(zip.files)) {
        if (entry.dir) {
            continue;
        }
        const bytes = await entry.async('nodebuffer');
        if (isWindowsProgram(bytes)) {
            programs.push({ entry: entry.name, file: basename(entry.name), sha256: createHash('sha256').update(bytes).digest('hex'), bytes });
        }
    }
    const found = programs.map((program) => program.entry).sort();
    const expected = windowsProgramEntries();
    const unexpected = found.filter((entry) => !expected.includes(entry));
    const missing = expected.filter((entry) => !found.includes(entry));
    if (unexpected.length > 0 || missing.length > 0) {
        throw new Error(
            `[signing] The package's Windows programs are not the ${expected.length} it ships (${expected.join(', ')}):`
            + (unexpected.length > 0 ? ` it also holds ${unexpected.join(', ')}` : '')
            + (unexpected.length > 0 && missing.length > 0 ? ';' : '')
            + (missing.length > 0 ? ` it lacks ${missing.join(', ')}` : '')
            + '. Nothing was signed: a program a package ships is signed, so add it to programs.mts first.'
        );
    }
    return programs;
}

/**
 * Puts signed programs into a package, each in its own entry, with that entry's date and permissions. Every other entry
 * keeps its bytes and its place. A signed program must still be a Windows program, and differ from the one it replaces.
 */
export async function putPrograms(zip: JSZip, signed: ReadonlyMap<string, Buffer>): Promise<void> {
    const programs = await packagedPrograms(zip);
    const files = programs.map((program) => program.file).sort();
    const given = [...signed.keys()].sort();
    if (files.join('\n') !== given.join('\n')) {
        throw new Error(`[signing] The package's programs are ${files.join(', ')}; the signed ones given are ${given.join(', ') || 'none'}.`);
    }
    for (const program of programs) {
        const bytes = signed.get(program.file) as Buffer;
        if (!isWindowsProgram(bytes)) {
            throw new Error(`[signing] The signed ${program.file} is not a Windows program.`);
        }
        if (bytes.equals(program.bytes)) {
            throw new Error(`[signing] The signed ${program.file} is the unsigned one: it was not signed.`);
        }
        const original = zip.files[program.entry];
        zip.file(program.entry, bytes, {
            binary: true,
            createFolders: false,
            date: original.date,
            unixPermissions: original.unixPermissions,
            dosPermissions: original.dosPermissions,
        });
    }
}

/** Writes a package: entries keep their order, and an entry left as it was keeps its compressed bytes. */
export async function writePackage(zip: JSZip): Promise<Buffer> {
    return zip.generateAsync({ type: 'nodebuffer', compression: 'DEFLATE', compressionOptions: { level: 9 }, platform: 'UNIX' });
}

/** The platforms the Marketplace holds a version of an extension for, from its answer to an extension query. */
export function heldPlatforms(answer: unknown, version: string): string[] {
    const results = (answer as { results?: { extensions?: { versions?: { version?: string; targetPlatform?: string }[] }[] }[] })?.results;
    if (!Array.isArray(results)) {
        throw new Error('[signing] The Marketplace answered without results.');
    }
    const versions = results.flatMap((result) => result.extensions ?? []).flatMap((found) => found.versions ?? []);
    return versions.filter((held) => held.version === version).map((held) => held.targetPlatform ?? 'universal');
}

/** Asks the Marketplace which platforms it holds a version of an extension (`publisher.name`) for. */
export async function marketplacePlatforms(id: string, version: string, fetcher: typeof fetch = fetch): Promise<string[]> {
    const query = {
        filters: [{ criteria: [{ filterType: 7, value: id }, { filterType: 8, value: 'Microsoft.VisualStudio.Code' }], pageNumber: 1, pageSize: 1 }],
        // Every version, with its target platform.
        flags: 1,
    };
    const response = await fetcher(GALLERY, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Accept: 'application/json;api-version=7.2-preview.1' },
        body: JSON.stringify(query),
        signal: AbortSignal.timeout(60_000),
    });
    if (!response.ok) {
        throw new Error(`[signing] The Marketplace answered ${response.status} ${response.statusText} to the query for ${id}.`);
    }
    return heldPlatforms(await response.json(), version);
}

async function main(args: string[]): Promise<void> {
    const [command, ...rest] = args;
    if (command === 'take' && rest.length === 2) {
        const [packagePath, folder] = rest;
        const programs = await packagedPrograms(await openPackage(readFileSync(packagePath)));
        mkdirSync(folder, { recursive: true });
        for (const program of programs) {
            writeFileSync(join(folder, program.file), program.bytes);
            console.log(`${program.sha256} ${program.file}`);
        }
        return;
    }
    if (command === 'put' && rest.length === 3) {
        const [packagePath, folder, out] = rest;
        const zip = await openPackage(readFileSync(packagePath));
        const signed = new Map(windowsProgramEntries().map((entry) => {
            const file = basename(entry);
            return [file, readFileSync(join(folder, file))] as const;
        }));
        await putPrograms(zip, signed);
        writeFileSync(out, await writePackage(zip));
        console.log(`[signing] ${out}: ${[...signed.keys()].join(', ')} signed`);
        return;
    }
    if (command === 'held' && rest.length === 1) {
        const [target] = rest;
        const manifest = JSON.parse(readFileSync(join(extension, 'package.json'), 'utf8')) as { publisher: string; name: string; version: string };
        const id = `${manifest.publisher}.${manifest.name}`;
        const platforms = await marketplacePlatforms(id, manifest.version);
        if (platforms.includes(target)) {
            throw new Error(`[signing] The Marketplace already holds ${id} ${manifest.version} for ${target}, and takes a version once: signing it again would spend signatures on a package nobody can publish. Raise the version first.`);
        }
        console.log(`[signing] The Marketplace holds ${id} ${manifest.version} for ${platforms.length > 0 ? platforms.join(', ') : 'no platform'}; ${target} may be signed.`);
        return;
    }
    throw new Error('Usage: node signing/windows.mts take <package.vsix> <folder> | put <package.vsix> <folder> <out.vsix> | held <target>');
}

if (process.argv[1] !== undefined && fileURLToPath(import.meta.url) === process.argv[1]) {
    main(process.argv.slice(2)).catch((error: unknown) => {
        console.error(error instanceof Error ? error.message : String(error));
        process.exit(1);
    });
}
