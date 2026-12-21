/** A key a reference page documents, as the manifest's `yamlKeys` lists it (`build_manifest.py` reads it from the page's
 * `yamlPath`): its path, `<name>` for a key the document names itself and `[]` after a list, and the kinds it is
 * documented for (none: every kind). */
export interface DocumentedKey {
    path: string;
    flowTypes?: string[];
    documentTypes?: string[];
    sourceTypes?: string[];
}

/** What the document a key is looked up from says it is: its `flowType` or `documentType`, and a file flow's
 * `source.type`. The MCP server's `get_doc_by_yaml_path` takes the page documenting the key for that kind. */
export interface KeyContext {
    flowType?: string;
    documentType?: string;
    sourceType?: string;
}

/** The id of the page a doc tool answered with: its answer's second paragraph reads `_id: <id> · type: ...`. Undefined
 * for an answer that is no page, such as "No reference page documents ...". */
export function pageIdOf(answer: string): string | undefined {
    return /^_id: (\S+) · /m.exec(answer)?.[1];
}

/**
 * The page documenting a key, read from the manifests alone, for when the MCP server cannot be reached: the page whose key
 * is the path, else the one whose key is the path's longest documented prefix, a key documented for every kind before
 * one documented for a few. It does not know the document's kind; the server's lookup, which does, is the one used
 * whenever the server answers.
 */
export function pageForKeyOffline(pages: readonly { id: string; yamlKeys?: DocumentedKey[] }[], keyPath: string): string | undefined {
    const wanted = segments(keyPath);
    let best: { rank: number[]; id: string } | undefined;
    for (const page of pages) {
        for (const key of page.yamlKeys ?? []) {
            const own = segments(key.path);
            if (own.length === 0 || own.length > wanted.length || !own.every((segment, at) => matches(segment, wanted[at]))) {
                continue;
            }
            const everyKind = !key.flowTypes?.length && !key.documentTypes?.length && !key.sourceTypes?.length;
            const rank = [own.length === wanted.length ? 1 : 0, own.length, everyKind ? 1 : 0];
            if (!best || isHigher(rank, best.rank)) {
                best = { rank, id: page.id };
            }
        }
    }
    return best?.id;
}

function segments(path: string): string[] {
    return path
        .split('.')
        .map((segment) => segment.replace(/\[.*$/, '').trim())
        .filter((segment) => segment !== '');
}

function matches(own: string, wanted: string): boolean {
    return (own.startsWith('<') && own.endsWith('>')) || own.toLowerCase() === wanted.toLowerCase();
}

function isHigher(rank: number[], than: number[]): boolean {
    for (let at = 0; at < rank.length; at++) {
        if (rank[at] !== than[at]) {
            return rank[at] > than[at];
        }
    }
    return false;
}
