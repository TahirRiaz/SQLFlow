import * as path from 'path';
import * as vscode from 'vscode';
import { checkingCli, cliCommand, offerCliInTerminals } from './cli';
import { Docs } from './docs/docs';
import { DocumentIndex, IndexedDocument, recogniseOpenedDocuments } from './documents/documentIndex';
import { pagePathOf, recogniseDocument } from './documents/recognition';
import { keyPathAtLine, scalarKeys } from './documents/yamlPath';
import {
    cliTaskProvider,
    CliVerb,
    compareWithSynced,
    DocumentLenses,
    DocumentSkeleton,
    newDocument,
    RepositoryValidation,
    runCliVerb,
    SYNCED_SCHEME,
    SyncedDefinitions,
    TASK_TYPE,
} from './editor/documentActions';
import { builtInReferences, References } from './editor/references';
import { sameControlPlane, STAGE_WORDS } from '../../../gui/src/embed/environments';
import { Environments } from './gui/environments';
import { HostedBuild, readHostedBuild } from './gui/hostedFiles';
import { HostedSurroundings } from './gui/hostedLink';
import { HostedPages, OpenPage } from './gui/hostedPages';
import { HostedSession } from './gui/hostedSession';
import { HostedSideBar, SIDE_BAR_VIEW } from './gui/hostedSideBar';
import { LspOptions, restartLspClient, startLspClient, stopLspClient } from './lsp/lspClient';
import { Estate, Pipeline } from './mcp/estate';
import { connectAssistant, registerWithEditor } from './mcp/mcpSetup';
import { McpServer } from './mcp/mcpServer';
import { SignIn } from './mcp/signIn';
import { SignInNeeded } from './mcp/toolAnswer';
import { OtherTools } from './otherTools';

const DOCUMENT_SELECTOR: vscode.DocumentSelector = [{ language: 'sqlflow-flow' }];

/**
 * What a product built on SQLFlow gives this extension, as it gives the control plane, the CLI, the GUI and the MCP
 * server: its names, its own server, and modules. The extension here is that composition: SQLFlow's own extension is this
 * host with no modules, and a product's is a package of its own that activates with its host.
 */
export interface VscodeHost {
    /** The product's name, as people read it in notifications and views. */
    product: string;
    /** The MCP server the product composes. */
    mcp: {
        /** Its program. */
        program: string;
        /** The id of the manifest's `mcpServerDefinitionProviders`. */
        providerId: string;
        /** Build folders to look in when running from a checkout. */
        searchPaths(extensionPath: string): string[];
    };
    /** Build folders of the language server when running from a checkout. */
    lspSearchPaths(extensionPath: string): string[];
    /** The folders of the key census files its modules add. */
    censusDirectories(extensionPath: string): string[];
    /** The reference corpora it ships, each a folder holding a `manifest.json`. */
    docCorpora(extensionPath: string): string[];
    /** The skeletons `New Document` offers. */
    skeletons: DocumentSkeleton[];
    /** The verbs its command line takes on a document. */
    cliVerbs: CliVerb[];
    modules?: VscodeModule[];
}

/** A module's part of the extension: what it adds when the host activates. */
export interface VscodeModule {
    activate(context: ModuleContext): void;
}

/** The GUI's pages, as the extension opens them: each in a tab of the editor, read with the person's sign-in. */
export interface Pages {
    /** Shows a page by its path in the GUI (`/runs`, `/pipelines/<id>`), in the tab already on it or a new one. */
    open(path: string, where?: OpenPage): void;
}

/** What a module adds to, and what it reads through. */
export interface ModuleContext {
    extension: vscode.ExtensionContext;
    product: string;
    estate: Estate;
    documents: DocumentIndex;
    /** The GUI's pages, the module's own among them: what a module shows instead of drawing a view of its own. */
    pages: Pages;
    output: vscode.LogOutputChannel;
    /** What keys refer to: a module adds a provider per key it owns. */
    references: References;
    lenses: DocumentLenses;
    /** Registers a command that reads the estate: a failure is shown, and a missing sign-in offers one. */
    command(id: string, action: (...args: unknown[]) => Promise<void>): void;
    /** Everything read from the estate changed: read it again. */
    refreshed: vscode.Event<void>;
}

/** The folder of an extension the hosted build is in: the GUI's pages and side bar, built for the editor's webviews. */
function hostedFolder(extensionPath: string): string {
    return path.join(extensionPath, 'dist', 'hosted');
}

/** Composes the extension for a host. */
export async function activateHost(context: vscode.ExtensionContext, host: VscodeHost): Promise<{ estate: Estate; pages: Pages }> {
    // A log channel, since the language client writes its log here too and vscode-languageclient accepts nothing else.
    const output = vscode.window.createOutputChannel(host.product, { log: true });
    context.subscriptions.push(output);

    const { extensionPath } = context;
    const version = String(context.extension.packageJSON.version ?? '0.0.0');
    const mcp = new McpServer({
        program: host.mcp.program,
        searchPaths: host.mcp.searchPaths(extensionPath),
        extensionPath,
        version,
        output,
    });
    const estate = new Estate(mcp);
    const signIn = new SignIn(mcp, host.product);
    const documents = new DocumentIndex(output);
    const docs = new Docs(host.docCorpora(extensionPath), mcp);
    const userAgent = `${host.mcp.program}-vscode/${version}`;
    const environments = new Environments(output, userAgent);
    const session = new HostedSession(mcp, signIn, host.product, environments);
    context.subscriptions.push(mcp, signIn, documents, environments, session);
    // Signed in here is signed in for the person's other tools too: their terminals and Claude Code get the command line
    // and the server.
    const otherTools = new OtherTools(context, host.product, mcp, output);
    // The control plane the settings name is every server's of this product, not only this extension's: one the chat
    // or Claude Code started before it was named follows the server config it is written to, and takes the sign-in
    // held for it, rather than asking the person to sign in again.
    const shareControlPlane = (): void => {
        const url = vscode.workspace.getConfiguration('sqlflow').get<string>('controlPlaneUrl', '').trim();
        if (url === '') {
            return;
        }
        // A test run works against a control plane of its own, which the person's other servers on the machine it runs
        // on must not follow: the server keeps the address it is given in the person's own folder, whatever home the
        // test gives it. This extension's server is started with the address in its environment and needs nothing more.
        if (context.extensionMode === vscode.ExtensionMode.Test) {
            output.info('[mcp] the control plane is not given to the other servers: the extension runs under tests.');
            return;
        }
        mcp.text('set_control_plane_url', { url }).catch((err: unknown) => {
            output.warn(`[mcp] the control plane could not be given to the other servers: ${err instanceof Error ? err.message : String(err)}`);
        });
    };

    const onRefresh = new vscode.EventEmitter<void>();
    const onServerChange = new vscode.EventEmitter<void>();
    context.subscriptions.push(onRefresh, onServerChange);
    const references = new References(documents);
    builtInReferences(documents, estate).forEach((provider) => references.register(provider));
    const lenses = new DocumentLenses(documents, estate);
    const validation = new RepositoryValidation(documents, estate, host.product);
    context.subscriptions.push(validation);

    /** Runs an action that reads the estate: a missing sign-in offers one and tries again, anything else is shown. */
    const guarded = async (action: () => Promise<void>): Promise<void> => {
        try {
            await action();
        } catch (err) {
            if (err instanceof SignInNeeded) {
                const pick = await vscode.window.showWarningMessage(`${host.product}: sign in to do this.`, 'Sign In');
                if (pick === 'Sign In' && (await signIn.signIn())) {
                    await guarded(action);
                }
                return;
            }
            const message = err instanceof Error ? err.message : String(err);
            output.error(message);
            void vscode.window.showErrorMessage(`${host.product}: ${message}`);
        }
    };

    // The hosted build is read when the first surface is shown, and once: a checkout whose pages are not built yet still
    // has its language support, its lenses and its commands.
    let hosted: HostedBuild | undefined;
    const build = (): HostedBuild => (hosted ??= readHostedBuild(hostedFolder(extensionPath)));
    const around = (): HostedSurroundings => ({
        product: host.product,
        folder: vscode.Uri.file(hostedFolder(extensionPath)),
        session,
        environments,
        documents,
        output,
        userAgent,
        openPage: (pagePath) => pages.open(pagePath),
    });
    const icon = context.extension.packageJSON.icon as string | undefined;
    const hostedPages = new HostedPages(build, around, icon ? vscode.Uri.joinPath(context.extensionUri, icon) : undefined);
    const pages: Pages = {
        open: (pagePath, where) => {
            try {
                hostedPages.open(pagePath, where);
            } catch (err) {
                const message = err instanceof Error ? err.message : String(err);
                output.error(message);
                void vscode.window.showErrorMessage(`${host.product}: ${message}`);
            }
        },
    };
    const sideBar = new HostedSideBar(build, around);
    context.subscriptions.push(
        hostedPages,
        sideBar,
        vscode.window.registerWebviewViewProvider(SIDE_BAR_VIEW, sideBar, { webviewOptions: { retainContextWhenHidden: true } })
    );

    /** The control plane the settings name, as last seen: a change to another one closes the pages of the one before. */
    let controlPlaneInUse = vscode.workspace.getConfiguration('sqlflow').get<string>('controlPlaneUrl', '').trim();
    const controlPlaneMoved = (): void => {
        const next = vscode.workspace.getConfiguration('sqlflow').get<string>('controlPlaneUrl', '').trim();
        if (sameControlPlane(next, controlPlaneInUse)) {
            return;
        }
        const before = environments.of(controlPlaneInUse === '' ? null : controlPlaneInUse)?.name
            ?? (controlPlaneInUse === '' ? 'the control plane before' : controlPlaneInUse);
        const after = environments.of(next === '' ? null : next)?.name
            ?? (next === '' ? 'the control plane the server was last given' : next);
        controlPlaneInUse = next;
        // A page's address names its control plane's flows, runs and records by id, and the same ids on another control
        // plane are other objects: the pages of the one before are closed rather than shown on this one.
        const closed = hostedPages.closeAll();
        output.info(`[environments] now working against ${after}; ${closed} page(s) of ${before} closed.`);
        if (closed > 0) {
            const pagesWere = closed === 1 ? 'The page' : `The ${closed} pages`;
            const verb = closed === 1 ? 'was' : 'were';
            void vscode.window.showInformationMessage(
                `${host.product}: now working against ${after}. ${pagesWere} open from ${before} ${verb} closed, `
                + `since a page's address names ${before}'s own flows, runs and records.`
            );
        }
    };

    const refreshAll = (): void => {
        estate.forget();
        lenses.refresh();
        onRefresh.fire();
    };
    context.subscriptions.push(
        signIn.changed(refreshAll),
        // A page tells a person what did not answer; why, in the server's own words, is kept here.
        signIn.changed(() => {
            if (signIn.problem !== undefined) {
                output.warn(`[sign-in] ${signIn.problem}`);
            }
        }),
        signIn.changed(() => onServerChange.fire()),
        signIn.changed(() => {
            if (signIn.identity !== undefined) {
                otherTools.signedIn();
            }
        }),
        vscode.workspace.onDidChangeConfiguration((event) => {
            if (event.affectsConfiguration('sqlflow.controlPlaneUrl')) {
                controlPlaneMoved();
            }
            if (event.affectsConfiguration('sqlflow.controlPlaneUrl') || event.affectsConfiguration('sqlflow.guiUrl')
                || event.affectsConfiguration('sqlflow.mcpBinaryPath')) {
                mcp.restart();
                onServerChange.fire();
                offerCliInTerminals(context, host.product);
                shareControlPlane();
            }
            if (event.affectsConfiguration('sqlflow.controlPlaneUrl') || event.affectsConfiguration('sqlflow.guiUrl')
                || event.affectsConfiguration('sqlflow.mcpBinaryPath') || event.affectsConfiguration('sqlflow.cliPath')) {
                // Claude Code's registration carries these, so a signed-in person's is brought up to date.
                void signIn.check().then((signedIn) => {
                    if (signedIn) {
                        otherTools.signedIn();
                    }
                });
            }
        })
    );

    const register = (id: string, fn: (...args: unknown[]) => unknown): void => {
        context.subscriptions.push(vscode.commands.registerCommand(id, fn));
    };
    const command = (id: string, action: (...args: unknown[]) => Promise<void>): void => {
        register(id, (...args: unknown[]) => guarded(() => action(...args)));
    };

    register('sqlflow.signIn', async () => {
        await signIn.signIn();
    });
    register('sqlflow.signInWithToken', async () => {
        await signIn.signInWithToken();
    });
    register('sqlflow.cancelSignIn', () => signIn.cancel());
    command('sqlflow.signOut', () => signIn.signOut());

    // The environments are switched, added and changed in the side bar, drawn as the rest of it is.
    register('sqlflow.manageEnvironments', async () => {
        sideBar.showEnvironments();
        await vscode.commands.executeCommand(`${SIDE_BAR_VIEW}.focus`);
    });

    register('sqlflow.newFlow', () => newDocument(host.skeletons));

    register('sqlflow.validateFlow', async () => {
        const editor = vscode.window.activeTextEditor;
        if (!editor || editor.document.languageId !== 'sqlflow-flow') {
            void vscode.window.showInformationMessage('Open a pipeline document to validate.');
            return;
        }
        const diags = vscode.languages.getDiagnostics(editor.document.uri);
        const errors = diags.filter((d) => d.severity === vscode.DiagnosticSeverity.Error).length;
        const warnings = diags.filter((d) => d.severity === vscode.DiagnosticSeverity.Warning).length;
        if (diags.length === 0) {
            void vscode.window.showInformationMessage(`${host.product}: no problems found.`);
        } else {
            void vscode.commands.executeCommand('workbench.actions.view.problems');
            void vscode.window.showWarningMessage(`${host.product}: ${errors} error(s), ${warnings} warning(s).`);
        }
    });
    command('sqlflow.validateRepository', () => validation.run());
    command('sqlflow.runVerb', () => runCliVerb(host.cliVerbs, documents, cliCommand(extensionPath)));

    register('sqlflow.searchDocs', () => docs.search());
    register('sqlflow.openDocsForKey', async () => {
        const editor = vscode.window.activeTextEditor;
        if (!editor) {
            return;
        }
        const text = editor.document.getText();
        const lines = text.split(/\r?\n/);
        const key = keyPathAtLine(lines, editor.selection.active.line);
        if (!key) {
            void vscode.window.showInformationMessage('No key at the cursor.');
            return;
        }
        // A key several kinds share opens its own kind's page: the document's kind, and a file flow's source type.
        const document = recogniseDocument(editor.document.uri.fsPath, text);
        const sourceType = scalarKeys(lines).find((scalar) => scalar.path === 'source.type')?.value;
        if (!(await docs.openForYamlPath(key.path, { flowType: document?.flowType, documentType: document?.documentType, sourceType }))) {
            void vscode.window.showInformationMessage(`No reference page documents '${key.path}'.`);
        }
    });

    register('sqlflow.refreshCatalog', refreshAll);
    command('sqlflow.refreshRepository', () => documents.refresh());

    command('sqlflow.syncRepository', async () => {
        const source = await pickSource(estate);
        if (!source) {
            return;
        }
        await estate.syncRepoSource(source.id);
        void vscode.window.showInformationMessage(`${host.product}: syncing ${source.name}.`);
        refreshAll();
    });

    /** The catalog's flow a command is about: the document given, or the one in the editor, or one the person picks. */
    const resolvePipeline = async (arg: unknown): Promise<{ pipeline: Pipeline; document?: IndexedDocument } | undefined> => {
        const uri = arg instanceof vscode.Uri ? arg : vscode.window.activeTextEditor?.document.uri;
        const document = uri ? await documents.at(uri) : undefined;
        if (document?.kind === 'flow' && document.name) {
            const pipeline = await estate.pipelineNamed(document.name, document.relativePath, document.flowType);
            if (pipeline) {
                return { pipeline, document };
            }
            const pick = await vscode.window.showWarningMessage(
                `${host.product}: '${document.name}' is not in the estate. Push it and sync the repository first.`,
                'Sync Repository'
            );
            if (pick === 'Sync Repository') {
                await vscode.commands.executeCommand('sqlflow.syncRepository');
            }
            return undefined;
        }
        const pipelines = await estate.pipelines({ active: true });
        const chosen = await vscode.window.showQuickPick(
            pipelines.map((p) => ({ label: p.name, description: p.kind, pipeline: p })),
            { placeHolder: 'Select a flow' }
        );
        return chosen ? { pipeline: chosen.pipeline } : undefined;
    };

    const openRun = (runId: string, where?: OpenPage): void => pages.open(`/runs/${encodeURIComponent(runId)}`, where);
    const openFlowPage = (pipeline: Pipeline, where?: OpenPage): void => pages.open(pagePathOf(pipeline.id, pipeline.kind), where);

    command('sqlflow.openPipeline', async (arg: unknown) => {
        const resolved = await resolvePipeline(arg);
        if (resolved) {
            openFlowPage(resolved.pipeline, { beside: resolved.document !== undefined });
        }
    });

    command('sqlflow.openRun', async (arg: unknown) => {
        if (typeof arg === 'string' && arg !== '') {
            openRun(arg);
        }
    });

    register('sqlflow.openPage', (arg: unknown) => {
        if (typeof arg === 'string') {
            pages.open(arg);
        }
    });
    register('sqlflow.openHome', () => pages.open('/'));
    register('sqlflow.openRuns', () => pages.open('/runs'));
    register('sqlflow.openReports', () => pages.open('/reports'));
    register('sqlflow.openAccessAudit', () => pages.open('/access-audit'));
    register('sqlflow.showLineage', () => pages.open('/lineage'));

    command('sqlflow.compareWithSynced', async (arg: unknown) => {
        const uri = arg instanceof vscode.Uri ? arg : vscode.window.activeTextEditor?.document.uri;
        if (uri) {
            await compareWithSynced(estate, documents, uri);
        }
    });

    command('sqlflow.openInGui', async (arg: unknown) => {
        const resolved = await resolvePipeline(arg);
        if (!resolved) {
            return;
        }
        const page = resolved.pipeline.links?.page;
        if (!page) {
            void vscode.window.showInformationMessage(`${host.product}: set sqlflow.guiUrl to open the GUI in the browser from here.`);
            return;
        }
        await vscode.env.openExternal(vscode.Uri.parse(page));
    });

    register('sqlflow.setupMcp', () => connectAssistant(
        { providerId: host.mcp.providerId, product: host.product, program: host.mcp.program, version },
        mcp,
        () => otherTools.shareNow()
    ));
    register('sqlflow.shareWithOtherTools', () => otherTools.shareNow());
    register('sqlflow.unshareFromOtherTools', () => otherTools.unshareNow());

    register('sqlflow.showStatus', async () => {
        const signedIn = signIn.who !== undefined;
        const pick = await vscode.window.showQuickPick(
            [
                signedIn
                    ? { label: '$(sign-out) Sign Out', id: 'sqlflow.signOut' }
                    : { label: '$(sign-in) Sign In with the Browser', id: 'sqlflow.signIn' },
                ...(signedIn ? [] : [{ label: '$(key) Sign In with an Access Token', id: 'sqlflow.signInWithToken' }]),
                { label: '$(server-environment) Switch or Add an Environment', id: 'sqlflow.manageEnvironments' },
                { label: '$(hubot) Connect an AI Assistant', id: 'sqlflow.setupMcp' },
                { label: '$(checklist) Validate Repository', id: 'sqlflow.validateRepository' },
                { label: '$(book) Search Docs', id: 'sqlflow.searchDocs' },
            ],
            { placeHolder: signedIn ? `${host.product}: signed in as ${signIn.who}` : `${host.product}: not signed in` }
        );
        if (pick) {
            await vscode.commands.executeCommand(pick.id);
        }
    });

    // The environment the editor works against, in its stage's colour, where the editor says where a window is connected:
    // green and orange in the item's text, and production on the red the editor keeps for what needs attention.
    const status = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
    status.command = 'sqlflow.showStatus';
    let statusAsked = 0;
    const showStatus = async (): Promise<void> => {
        statusAsked += 1;
        const asked = statusAsked;
        const url = await session.controlPlaneUrl().catch(() => null);
        if (asked !== statusAsked) {
            // A later change is being shown: this answer is older than it.
            return;
        }
        const environment = environments.of(url);
        const who = signIn.who;
        if (environment === null) {
            status.text = who ? `$(account) ${host.product}` : `$(sign-in) ${host.product}: sign in`;
            status.tooltip = who ? `Signed in as ${who}` : 'Sign in with the browser';
            status.color = undefined;
            status.backgroundColor = undefined;
        } else {
            const stage = STAGE_WORDS[environment.stage].toLowerCase();
            status.text = who ? `$(server-environment) ${environment.name}` : `$(sign-in) ${environment.name}: sign in`;
            status.tooltip = `${host.product}: working against ${environment.name} (${stage}) at ${environment.url}, `
                + (who ? `signed in as ${who}.` : 'not signed in.');
            status.color = environment.stage === 'production'
                ? new vscode.ThemeColor('statusBarItem.errorForeground')
                : new vscode.ThemeColor(environment.stage === 'development' ? 'charts.green' : 'charts.orange');
            status.backgroundColor = environment.stage === 'production' ? new vscode.ThemeColor('statusBarItem.errorBackground') : undefined;
        }
        status.show();
    };
    context.subscriptions.push(status, session.changed(() => void showStatus()));
    void showStatus();

    context.subscriptions.push(
        recogniseOpenedDocuments(),
        vscode.languages.registerCompletionItemProvider(DOCUMENT_SELECTOR, references, ':', ' '),
        vscode.languages.registerDocumentLinkProvider(DOCUMENT_SELECTOR, references),
        vscode.languages.registerDefinitionProvider(DOCUMENT_SELECTOR, references),
        vscode.languages.registerCodeLensProvider(DOCUMENT_SELECTOR, lenses),
        vscode.workspace.registerTextDocumentContentProvider(SYNCED_SCHEME, new SyncedDefinitions(estate)),
        vscode.tasks.registerTaskProvider(TASK_TYPE, cliTaskProvider(() => cliCommand(extensionPath))),
        registerWithEditor(
            { providerId: host.mcp.providerId, product: host.product, program: host.mcp.program, version },
            mcp,
            onServerChange.event
        )
    );

    const moduleContext: ModuleContext = {
        extension: context,
        product: host.product,
        estate,
        documents,
        pages,
        output,
        references,
        lenses,
        command,
        refreshed: onRefresh.event,
    };
    for (const module of host.modules ?? []) {
        module.activate(moduleContext);
    }

    // Start the language server (optional; every other feature works without it), and again when a program it runs is
    // changed in the settings.
    void startLspClient(context, output, lspOptions(host, extensionPath, output));
    context.subscriptions.push(
        vscode.workspace.onDidChangeConfiguration((event) => {
            if (event.affectsConfiguration('sqlflow.cliPath') || event.affectsConfiguration('sqlflow.lspBinaryPath')) {
                void restartLspClient(context, output, lspOptions(host, extensionPath, output));
            }
        })
    );

    offerCliInTerminals(context, host.product);
    shareControlPlane();
    void signIn.check();
    output.info(`${host.product} extension activated.`);
    return { estate, pages };
}

export async function deactivateHost(): Promise<void> {
    await stopLspClient();
}

/**
 * What the language server runs with: the host's builds and census files, and the host's command line answering for the
 * loader (`validate --stdio`), so an open file shows what a run would refuse it for, on the line it is about.
 */
function lspOptions(host: VscodeHost, extensionPath: string, output: vscode.LogOutputChannel): LspOptions {
    const cli = checkingCli(extensionPath);
    if (!cli) {
        output.info(
            "[lsp] the loader's checks of open files are off: no command line is packaged with this build, and sqlflow.cliPath "
            + 'is not set. The editor still checks keys and values as they are typed.'
        );
    }
    return {
        searchPaths: host.lspSearchPaths(extensionPath),
        censusDirectories: host.censusDirectories(extensionPath),
        checker: cli ? { command: cli, args: ['validate', '--stdio'] } : undefined,
    };
}

async function pickSource(estate: Estate): Promise<{ id: string; name: string } | undefined> {
    const sources = await estate.repoSources();
    if (sources.length === 1) {
        return sources[0];
    }
    const chosen = await vscode.window.showQuickPick(
        sources.map((source) => ({ label: source.name, description: source.lastSyncedSha?.slice(0, 8), source })),
        { placeHolder: 'Sync which repository?' }
    );
    return chosen?.source;
}
