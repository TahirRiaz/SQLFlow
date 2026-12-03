import * as vscode from 'vscode';
import * as path from 'path';
import * as fs from 'fs';
import {
    LanguageClient,
    LanguageClientOptions,
    ServerOptions,
    TransportKind,
} from 'vscode-languageclient/node';

let client: LanguageClient | undefined;

/** A program that answers for the loader of the host that runs a document: the language server keeps it running and
 * shows what it says about each open file beside its own checks. */
export interface LspChecker {
    command: string;
    args: string[];
}

/** Where the language server runs from, and what a host adds to what it knows. */
export interface LspOptions {
    /** Folders that may hold a build, beside the setting and `bin/`. */
    searchPaths: string[];
    /** The key census files of the flow kinds and documents the host's modules add. */
    censusDirectories: string[];
    /** The loader's checks of open files, when the host's command line is at hand. */
    checker?: LspChecker;
}

/**
 * Resolve the sqlflow-lsp binary: the `sqlflow.lspBinaryPath` setting first,
 * then the bundled `bin/` copy, then the host's build folders (so the extension
 * works from a checkout without a packaging step).
 */
function findLspBinary(context: vscode.ExtensionContext, options: LspOptions): string | null {
    const explicit = vscode.workspace.getConfiguration('sqlflow').get<string>('lspBinaryPath', '');
    if (explicit && fs.existsSync(explicit)) {
        return explicit;
    }
    const exe = process.platform === 'win32' ? 'sqlflow-lsp.exe' : 'sqlflow-lsp';
    const candidates = [
        path.join(context.extensionPath, 'bin', exe),
        ...options.searchPaths.map((folder) => path.join(folder, exe)),
    ];
    return candidates.find((p) => fs.existsSync(p)) ?? null;
}

/**
 * Start the language server as a stdio child process. Returns false (with a
 * logged reason) when the binary is missing; the rest of the extension keeps
 * working without language intelligence.
 */
export async function startLspClient(
    context: vscode.ExtensionContext,
    output: vscode.LogOutputChannel,
    options: LspOptions
): Promise<boolean> {
    const binary = findLspBinary(context, options);
    if (!binary) {
        output.warn('[lsp] sqlflow-lsp binary not found; language features disabled. Build with: cargo build -p sqlflow-lsp');
        return false;
    }
    output.info(`[lsp] using ${binary}`);

    if (process.platform !== 'win32') {
        try {
            fs.chmodSync(binary, 0o755);
        } catch (err) {
            output.warn(`[lsp] could not set +x on ${binary}: ${err}`);
        }
    }

    const serverOptions: ServerOptions = {
        run: { command: binary, transport: TransportKind.stdio },
        debug: { command: binary, transport: TransportKind.stdio },
    };
    const clientOptions: LanguageClientOptions = {
        documentSelector: [
            { scheme: 'file', language: 'sqlflow-flow' },
            { scheme: 'untitled', language: 'sqlflow-flow' },
        ],
        initializationOptions: { censusDirectories: options.censusDirectories, checker: options.checker ?? null },
        outputChannel: output,
    };
    if (options.checker) {
        output.info(`[lsp] the loader's checks of open files run through ${options.checker.command} ${options.checker.args.join(' ')}`);
    }

    client = new LanguageClient('sqlflowLsp', 'SQLFlow Language Server', serverOptions, clientOptions);
    try {
        await client.start();
        context.subscriptions.push(client);
        output.info('[lsp] language server started');
        return true;
    } catch (err) {
        output.error(`[lsp] failed to start: ${err}`);
        client = undefined;
        return false;
    }
}

export async function stopLspClient(): Promise<void> {
    if (client) {
        await client.stop();
        client = undefined;
    }
}

/** Starts the language server again with `options`: a program it runs was changed in the settings. */
export async function restartLspClient(
    context: vscode.ExtensionContext,
    output: vscode.LogOutputChannel,
    options: LspOptions
): Promise<boolean> {
    try {
        await stopLspClient();
    } catch (err) {
        // A server that has stopped on its own cannot be stopped again; the new one starts all the same.
        output.warn(`[lsp] the running language server did not stop cleanly: ${err}`);
        client = undefined;
    }
    return startLspClient(context, output, options);
}
