import assert from 'node:assert/strict';
import { test } from 'node:test';
import { pageForKeyOffline, pageIdOf } from '../src/docs/keyLookup.ts';

test('the page a doc tool answered with is read from its id line', () => {
    const answer = '# Ingestion flow: load\n\n_id: flow-ing-load · type: flow-reference · path: flow/ing-load.md_\n\n# Load\n';
    assert.equal(pageIdOf(answer), 'flow-ing-load');
    assert.equal(pageIdOf("No reference page documents the YAML path 'nothing'."), undefined);
    assert.equal(pageIdOf('# A page\n\nThe text says _id: not-this · at the start of no line.'), undefined);
});

const pages = [
    { id: 'flow-source', yamlKeys: [{ path: 'source' }] },
    { id: 'source-type-csv', yamlKeys: [{ path: 'source.options', sourceTypes: ['csv'] }] },
    { id: 'flow-load', yamlKeys: [{ path: 'load' }] },
    { id: 'flow-ing-load', yamlKeys: [{ path: '', flowTypes: ['ing'] }, { path: 'load', flowTypes: ['ing'] }] },
    { id: 'flow-lin-columns', yamlKeys: [{ path: 'writes[].columns' }] },
    { id: 'glossary-see', yamlKeys: [{ path: 'terms.<term>.$see', documentTypes: ['glossary'] }] },
    { id: 'no-keys' },
];

test('without the server a key opens the page whose key is it, or its longest documented prefix', () => {
    assert.equal(pageForKeyOffline(pages, 'source.options.header'), 'source-type-csv');
    assert.equal(pageForKeyOffline(pages, 'source.type'), 'flow-source');
    assert.equal(pageForKeyOffline(pages, 'writes.columns'), 'flow-lin-columns');
    assert.equal(pageForKeyOffline(pages, 'writes[0].columns'), 'flow-lin-columns');
    assert.equal(pageForKeyOffline(pages, 'terms.Revenue.$see'), 'glossary-see');
    assert.equal(pageForKeyOffline(pages, 'LOAD.mode'), 'flow-load', 'a key documented for every kind comes first');
    assert.equal(pageForKeyOffline(pages, 'nothing.documents.this'), undefined, 'a root key answers no path');
    assert.equal(pageForKeyOffline(pages, ''), undefined);
    assert.equal(pageForKeyOffline([], 'load'), undefined);
});
