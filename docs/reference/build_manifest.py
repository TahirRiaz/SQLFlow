"""Regenerate docs/reference/manifest.json from the frontmatter of every indexed page.

Two corpora feed one manifest, because one manifest is what the MCP server embeds and searches:

  reference  docs/reference/**   WHAT the surface does, verified against code (cli-command,
                                 flow-reference, source-type, concept, guide, table).
  wiki       docs/wiki/**        WHY it is that way and HOW the pieces fit, plus the production
                                 pattern catalog (narrative, decision, incident, map, pattern).

Each entry carries a "corpus" field naming which root its "path" is relative to; tools/sqlflow-mcp
resolves the two roots when it embeds the bodies. Consumers that predate the field can ignore it and
still resolve reference pages, which are emitted with corpus "reference".

A page's `yamlPath` is the text a reader sees; the entry also carries the keys it names as "yamlKeys"
(parse_yaml_path), which is what leads a key to its page. A `yamlPath` the grammar cannot read, or a key two
pages document for the same kinds, stops the build.

Run after adding, removing, or renaming a page in either tree, or after editing any page's
frontmatter (id, title, type, summary, keywords, yamlPath, cliCommand, related, sourceRefs).
Usage: python docs/reference/build_manifest.py

A product that extends SQLFlow and keeps a corpus of its own in the same format builds its manifest
with the same script, naming its trees and its name. Its pages may name SQLFlow's pages in `related`,
so the manifests whose ids are known as well are given with --known:

  python docs/reference/build_manifest.py --reference <dir> [--wiki <dir>] --product <name>
                                          [--known <manifest.json>]... [--out <manifest.json>]
"""

import argparse
import glob
import json
import os
import re
import sys

import yaml

DOCS_ROOT = os.path.dirname(os.path.abspath(__file__))
REPO_ROOT = os.path.abspath(os.path.join(DOCS_ROOT, "..", ".."))
WIKI_ROOT = os.path.join(REPO_ROOT, "docs", "wiki")

# corpus name -> root directory holding that corpus's pages. SQLFlow's own trees unless the command
# line names others (main).
CORPORA = (("reference", DOCS_ROOT), ("wiki", WIKI_ROOT))
PRODUCT = "SQLFlow V3"
OUT_PATH = os.path.join(DOCS_ROOT, "manifest.json")
# Ids of pages in other manifests (--known) that a page of this corpus may name in `related`.
KNOWN_IDS = set()
# The keys the pages of other manifests (--known) document, by identity (key_identity), with the page that documents each:
# a key documented for the same kinds by two pages of one index leads nowhere certain, so a page of this corpus may not
# claim one of them.
KNOWN_KEYS = {}

# `table` is one page per table a database holds, as `source-type` is one page per source format; a
# product's corpus documents its own database with it.
REFERENCE_TYPES = {"cli-command", "flow-reference", "source-type", "concept", "guide", "table"}
WIKI_TYPES = {"narrative", "decision", "incident", "map", "pattern"}
DOC_TYPES = REFERENCE_TYPES | WIKI_TYPES

# Files in an indexed tree that are deliberately not manifest pages: navigational or log surfaces
# that carry no frontmatter. Skipped silently rather than reported as missing frontmatter.
NOT_PAGES = {"README.md", "index.md", "log.md"}

FM_RE = re.compile(r"^---\s*\n(.*?\n)---\s*\n", re.DOTALL)

# A key a page documents, as its `yamlPath` names it: the dotted path from the document's root, each segment a key, a
# `$` key of a mapping, or a `<name>` placeholder for a key the document names itself, with `[]` after a list.
KEY_SEGMENT = r"(?:\$?[A-Za-z_][A-Za-z0-9_-]*|<[A-Za-z][A-Za-z0-9]*>)(?:\[\])?"
KEY_PATH_RE = re.compile(r"^{0}(?:\.{0})*$".format(KEY_SEGMENT))
KIND_VALUE_RE = re.compile(r"^[A-Za-z0-9_-]+$")
# What a qualifier names, and the field of a key it fills: the document kinds and source types a key is documented for.
QUALIFIERS = (("flowType", "flowTypes"), ("documentType", "documentTypes"), ("type", "sourceTypes"))


def parse_yaml_path(text):
    """The keys a page's `yamlPath` names, each as {path, flowTypes?, documentTypes?, sourceTypes?}.

    The grammar, so that a key leads to its page (get_doc_by_yaml_path, the editor's Open Docs for Key):

      yamlPath  := clause (";" clause)*
      clause    := items with qualifiers anywhere in it, in parentheses
      items     := item (("," | " / ") item)*
      item      := path ("|" segment)*        alternatives of the path's last segment
      qualifier := "(" part ("," part)* ")"
      part      := "root"                     the clause documents the document's root as well
                 | "flowType: " kind ("|" kind)*
                 | "documentType: " kind ("|" kind)*
                 | "type: " kind ("|" kind)*  a file source's `source.type`

    A clause that names no kind takes the kinds of the clause before it. Raises ValueError naming what does not parse.
    """
    keys = []
    inherited = {}
    for clause in text.split(";"):
        qualifiers = {}
        root = False
        rest = re.sub(r"\([^()]*\)", " ", clause)
        if "(" in rest or ")" in rest:
            raise ValueError("has a parenthesis that does not close: {0!r}".format(clause.strip()))
        for group in re.findall(r"\(([^()]*)\)", clause):
            for part in (p.strip() for p in group.split(",")):
                if part == "root":
                    root = True
                    continue
                name, colon, values = part.partition(":")
                field = dict(QUALIFIERS).get(name.strip())
                kinds = [v.strip() for v in values.split("|")]
                if not colon or field is None or not all(KIND_VALUE_RE.match(k) for k in kinds):
                    raise ValueError(
                        "has the qualifier {0!r}, which is not root, flowType: <kind>, documentType: <kind> or "
                        "type: <source type>".format(part))
                qualifiers.setdefault(field, [])
                qualifiers[field].extend(k for k in kinds if k not in qualifiers[field])
        if qualifiers:
            inherited = qualifiers
        else:
            qualifiers = inherited
        items = [item.strip() for item in re.split(r",| / ", rest) if item.strip()]
        if not items and not root:
            raise ValueError("has a clause that names no key: {0!r}".format(clause.strip()))
        paths = [""] if root else []
        for item in items:
            alternatives = [a.strip() for a in item.split("|")]
            first = alternatives[0]
            stem = first.rsplit(".", 1)[0] + "." if "." in first else ""
            paths.append(first)
            paths.extend(stem + a for a in alternatives[1:])
        for path in paths:
            if path and not KEY_PATH_RE.match(path):
                raise ValueError(
                    "names {0!r}, which is not a key path (keys joined by '.', a list's key followed by [], a key the "
                    "document names itself written <name>)".format(path))
            key = {"path": path}
            for _, field in QUALIFIERS:
                if qualifiers.get(field):
                    key[field] = list(qualifiers[field])
            if key not in keys:
                keys.append(key)
    return keys


def key_identity(key):
    """What makes two documented keys the same key: the path as the editor writes it (no [], any case) and its kinds."""
    path = key["path"].replace("[]", "").lower()
    return (path,) + tuple(tuple(sorted(key.get(field, []))) for _, field in QUALIFIERS)


def describe_key(key):
    kinds = ", ".join("{0}: {1}".format(name, "|".join(key[field])) for name, field in QUALIFIERS if key.get(field))
    return "{0}{1}".format(key["path"] or "(root)", " ({0})".format(kinds) if kinds else "")


def find_pages():
    """Every candidate page across both corpora, as (abspath, rel, corpus), stable-sorted."""
    found = []
    for corpus, root in CORPORA:
        if not os.path.isdir(root):
            continue
        for p in glob.glob(os.path.join(root, "**", "*.md"), recursive=True):
            rel = os.path.relpath(p, root).replace(os.sep, "/")
            if os.path.basename(rel) in NOT_PAGES:
                continue
            found.append((p, rel, corpus))
    return sorted(found, key=lambda t: (t[2], t[1]))


def parse_frontmatter(path):
    with open(path, "r", encoding="utf-8") as f:
        text = f.read()
    m = FM_RE.match(text)
    if not m:
        return None, text
    try:
        fm = yaml.safe_load(m.group(1)) or {}
    except yaml.YAMLError as e:
        return {"__parse_error__": str(e)}, text
    return fm, text


def type_errors(entry):
    """Every value in a manifest entry that the MCP server could not deserialize, as messages.

    tools/sqlflow-mcp/src/docs.rs reads these fields as strings and lists of strings and refuses to start on
    anything else. YAML silently turns unquoted null, ~, true, false, yes, no and bare numbers into non-strings,
    so a keyword written as `- null` would otherwise yield a manifest that builds into a server that cannot boot.
    """
    errors = []
    for key in ("id", "path", "title", "type", "summary", "yamlPath", "cliCommand"):
        if key in entry and not isinstance(entry[key], str):
            errors.append(f"'{key}' must be a string, got {entry[key]!r}; quote it in the frontmatter")
    for key in ("keywords", "related", "sourceRefs"):
        value = entry[key]
        if not isinstance(value, list):
            errors.append(f"'{key}' must be a list, got {value!r}")
            continue
        for item in value:
            if not isinstance(item, str):
                errors.append(f"'{key}' entry {item!r} is not a string; quote it in the frontmatter")
    return errors


def derive_summary(body_text):
    after_fm = FM_RE.sub("", body_text, count=1)
    lines = [l.strip() for l in after_fm.splitlines()]
    for l in lines:
        if not l or l.startswith("#"):
            continue
        return (l[:157] + "...") if len(l) > 160 else l
    return ""


def configure(argv):
    """Points the run at the trees, product and output the command line names; SQLFlow's own without arguments."""
    global CORPORA, PRODUCT, OUT_PATH, KNOWN_IDS, KNOWN_KEYS
    parser = argparse.ArgumentParser(description="Regenerate a documentation corpus's manifest.json.")
    parser.add_argument("--reference", help="the reference tree (default: this script's folder)")
    parser.add_argument("--wiki", help="the wiki tree (default: docs/wiki beside SQLFlow's reference tree, "
                                       "or none when --reference names another tree)")
    parser.add_argument("--product", help="the product the manifest names (default: SQLFlow V3)")
    parser.add_argument("--known", action="append", default=[],
                        help="another manifest whose ids pages may name in `related`; repeatable")
    parser.add_argument("--out", help="where to write the manifest (default: manifest.json in the reference tree)")
    args = parser.parse_args(argv)

    reference = os.path.abspath(args.reference) if args.reference else DOCS_ROOT
    if not os.path.isdir(reference):
        parser.error(f"--reference {reference} is not a folder")
    if args.wiki:
        wiki = os.path.abspath(args.wiki)
        if not os.path.isdir(wiki):
            parser.error(f"--wiki {wiki} is not a folder")
    else:
        wiki = WIKI_ROOT if reference == DOCS_ROOT else None
    CORPORA = (("reference", reference),) + ((("wiki", wiki),) if wiki else ())
    PRODUCT = args.product or PRODUCT
    OUT_PATH = os.path.abspath(args.out) if args.out else os.path.join(reference, "manifest.json")

    known = set()
    known_keys = {}
    for path in args.known:
        try:
            with open(path, "r", encoding="utf-8") as f:
                other = json.load(f)
        except (OSError, json.JSONDecodeError) as e:
            parser.error(f"--known {path} could not be read as a manifest: {e}")
        docs = other.get("docs") if isinstance(other, dict) else None
        if not isinstance(docs, list):
            parser.error(f"--known {path} has no 'docs' list")
        for d in docs:
            if not isinstance(d, dict) or not isinstance(d.get("id"), str):
                continue
            known.add(d["id"])
            for key in d.get("yamlKeys") or []:
                if isinstance(key, dict) and isinstance(key.get("path"), str):
                    known_keys.setdefault(key_identity(key), d["id"])
    KNOWN_IDS = known
    KNOWN_KEYS = known_keys


def main(argv=None):
    configure(sys.argv[1:] if argv is None else argv)
    pages = find_pages()
    docs = []
    issues = []
    errors = []
    seen_ids = {}

    parsed = []
    for abspath, rel, corpus in pages:
        fm, text = parse_frontmatter(abspath)
        label = "{0}:{1}".format(corpus, rel)
        if fm is None:
            issues.append(f"{label}: no frontmatter block found; skipped from manifest")
            continue
        if "__parse_error__" in fm:
            issues.append(f"{label}: frontmatter YAML parse error: {fm['__parse_error__']}; skipped from manifest")
            continue
        parsed.append((rel, corpus, label, fm, text))

    all_ids = set()
    for rel, corpus, label, fm, _ in parsed:
        doc_id = fm.get("id")
        if not doc_id:
            issues.append(f"{label}: missing 'id' in frontmatter; skipped from manifest")
            continue
        if doc_id in seen_ids:
            issues.append(f"{label}: duplicate id '{doc_id}' (also used by {seen_ids[doc_id]}); kept first occurrence only")
            continue
        if doc_id in KNOWN_IDS:
            errors.append(f"{label}: id '{doc_id}' is already a page of a --known manifest; one index cannot hold both")
            continue
        seen_ids[doc_id] = label
        all_ids.add(doc_id)

    for rel, corpus, label, fm, text in parsed:
        doc_id = fm.get("id")
        if not doc_id or seen_ids.get(doc_id) != label:
            continue

        title = fm.get("title")
        doc_type = fm.get("type")
        summary = fm.get("summary")
        keywords = fm.get("keywords") or []

        if not title:
            issues.append(f"{label}: missing 'title'; used filename as fallback")
            title = os.path.splitext(os.path.basename(rel))[0]
        if doc_type not in DOC_TYPES:
            # The MCP server weighs a page by its type's kind (tools/sqlflow-mcp/src/docs.rs, DOC_TYPES), and refuses to
            # start on a type it has no kind for.
            errors.append(f"{label}: missing or invalid 'type' ({doc_type!r}); one of {', '.join(sorted(DOC_TYPES))}")
            continue
        if corpus == "wiki" and doc_type not in WIKI_TYPES:
            issues.append(f"{label}: '{doc_type}' is a reference type but the page lives in the wiki corpus")
        elif corpus == "reference" and doc_type not in REFERENCE_TYPES:
            issues.append(f"{label}: '{doc_type}' is a wiki type but the page lives in the reference corpus")
        if not summary:
            derived = derive_summary(text)
            issues.append(f"{label}: missing 'summary'; derived one from body text")
            summary = derived
        elif isinstance(summary, str) and len(summary) > 160:
            issues.append(f"{label}: 'summary' exceeds 160 chars; truncated for manifest only (source file left untouched)")
            summary = summary[:157] + "..."
        if not keywords:
            issues.append(f"{label}: missing/empty 'keywords'")

        related = fm.get("related") or []
        pruned_related = [r for r in related if r in all_ids or r in KNOWN_IDS]
        dropped = [r for r in related if r not in all_ids and r not in KNOWN_IDS]
        if dropped:
            issues.append(f"{label}: pruned {len(dropped)} dangling related id(s) from manifest entry: {dropped}")

        entry = {
            "id": doc_id,
            "corpus": corpus,
            "path": rel,
            "title": title,
            "type": doc_type,
            "summary": summary,
            "keywords": keywords,
        }
        if fm.get("yamlPath"):
            entry["yamlPath"] = fm["yamlPath"]
            if isinstance(fm["yamlPath"], str):
                try:
                    entry["yamlKeys"] = parse_yaml_path(fm["yamlPath"])
                except ValueError as e:
                    errors.append(f"{label}: 'yamlPath' {e}; write it as build_manifest.parse_yaml_path reads it")
                    continue
        if fm.get("cliCommand"):
            entry["cliCommand"] = fm["cliCommand"]
        entry["related"] = pruned_related
        entry["sourceRefs"] = fm.get("sourceRefs") or []

        entry_errors = type_errors(entry)
        if entry_errors:
            errors.extend(f"{label}: {e}" for e in entry_errors)
            continue
        docs.append(entry)

    claimed = dict((identity, f"the page {doc_id} of another manifest") for identity, doc_id in KNOWN_KEYS.items())
    for entry in sorted(docs, key=lambda d: d["id"]):
        for key in entry.get("yamlKeys", []):
            identity = key_identity(key)
            if identity in claimed:
                errors.append(f"{entry['id']}: 'yamlPath' documents {describe_key(key)}, which {claimed[identity]} "
                              "documents too; one page documents a key, so narrow one of them with a qualifier or a "
                              "longer path")
            else:
                claimed[identity] = f"the page {entry['id']}"

    if errors:
        for e in errors:
            print(f"ERROR: {e}")
        print("manifest.json NOT written: the MCP server cannot load a manifest carrying these values.")
        return 1

    docs.sort(key=lambda d: d["id"])

    manifest = {
        "version": 1,
        "product": PRODUCT,
        "docs": docs,
    }

    out_path = OUT_PATH
    with open(out_path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(manifest, f, indent=2, ensure_ascii=False)
        f.write("\n")

    by_corpus = {}
    for d in docs:
        by_corpus[d["corpus"]] = by_corpus.get(d["corpus"], 0) + 1

    print(f"pages_found={len(pages)}")
    print(f"docs_indexed={len(docs)} ({', '.join(f'{k}={v}' for k, v in sorted(by_corpus.items()))})")
    print(f"issues_count={len(issues)}")
    for i in issues:
        print(f"ISSUE: {i}")
    print(f"written={out_path}")


if __name__ == "__main__":
    sys.exit(main())
