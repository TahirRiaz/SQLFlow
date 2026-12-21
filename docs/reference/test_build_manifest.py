"""Tests of build_manifest.py: its page types (a reference corpus may hold `table` pages, one per table a database holds,
and the wiki corpus may not), and the keys it reads from a page's `yamlPath`, which lead a key to its page.

Usage: python -m unittest discover -s docs/reference -p "test_*.py"
"""

import contextlib
import io
import json
import os
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import build_manifest  # noqa: E402  (imported from this folder, which the line above puts on the path)


def page(page_id, page_type, yaml_path=None):
    return "\n".join([
        "---",
        "id: {0}".format(page_id),
        'title: "A page"',
        "type: {0}".format(page_type),
        'summary: "What the page answers."',
        "keywords:",
        "  - one",
        "  - two",
    ] + (['yamlPath: "{0}"'.format(yaml_path)] if yaml_path else []) + [
        "---",
        "",
        "# A page",
        "",
    ])


class YamlPathTests(unittest.TestCase):
    """The grammar of a page's `yamlPath`: what it names, and what it refuses."""

    def keys(self, text):
        return build_manifest.parse_yaml_path(text)

    def test_a_plain_path_is_one_key_documented_for_every_kind(self):
        self.assertEqual([{"path": "load"}], self.keys("load"))
        self.assertEqual([{"path": "writes[].columns"}], self.keys("writes[].columns"))

    def test_items_are_separated_by_commas_or_slashes(self):
        self.assertEqual([{"path": "preProcess"}, {"path": "postProcess"}, {"path": "desiredIndexes"}],
                         self.keys("preProcess / postProcess, desiredIndexes"))

    def test_a_qualifier_names_the_kinds_of_its_clause_wherever_it_stands(self):
        expected = [{"path": "load", "flowTypes": ["ing"]},
                    {"path": "matchKeys.thresholdPercent", "flowTypes": ["ing"]}]
        self.assertEqual(expected, self.keys("load, matchKeys.thresholdPercent (flowType: ing)"))
        self.assertEqual(expected, self.keys("(flowType: ing) load, matchKeys.thresholdPercent"))
        self.assertEqual([{"path": "source.options", "sourceTypes": ["json", "jsonl", "ndjson"]}],
                         self.keys("source.options (type: json|jsonl|ndjson)"))
        self.assertEqual([{"path": "terms", "documentTypes": ["glossary"]}], self.keys("terms (documentType: glossary)"))

    def test_root_is_the_document_itself(self):
        self.assertEqual([{"path": "", "flowTypes": ["ing"]}], self.keys("(root, flowType: ing)"))
        self.assertEqual([{"path": "", "flowTypes": ["inv"]}, {"path": "invokes", "flowTypes": ["inv"]}],
                         self.keys("(root, flowType: inv) / invokes"))

    def test_alternatives_replace_the_last_segment(self):
        self.assertEqual(
            [{"path": "terms.<term>.$text", "documentTypes": ["glossary"]},
             {"path": "terms.<term>.$see", "documentTypes": ["glossary"]},
             {"path": "terms.<term>.$note", "documentTypes": ["glossary"]}],
            self.keys("terms.<term>.$text | $see | $note (documentType: glossary)"))

    def test_a_clause_that_names_no_kind_takes_the_kinds_of_the_one_before(self):
        self.assertEqual(
            [{"path": "terms.<term>", "documentTypes": ["glossary"]},
             {"path": "queries.<query>.show", "flowTypes": ["rpt"]},
             {"path": "subscribers", "flowTypes": ["rpt"]}],
            self.keys("terms.<term> (documentType: glossary); queries.<query>.show (flowType: rpt); "
                      "subscribers"))

    def test_prose_is_refused_with_what_does_not_parse(self):
        for text, said in [
            ("schema.columns (table)", "the qualifier 'table'"),
            ("matchKeys and matchKeys.thresholdPercent", "'matchKeys and matchKeys.thresholdPercent'"),
            ("(the root of a flowType: ing)", "the qualifier"),
            ("source.options (type: json", "does not close"),
            ("load; ", "names no key"),
            ("terms.<term>.$text | when it applies", "'terms.<term>.when it applies'"),
        ]:
            with self.assertRaises(ValueError, msg=text) as raised:
                self.keys(text)
            self.assertIn(said, str(raised.exception))


class YamlKeyManifestTests(unittest.TestCase):
    """The manifest carries each page's keys, and refuses a key two pages of one index document for the same kinds."""

    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="build-manifest-")
        self.addCleanup(shutil.rmtree, self.root)
        self.reference = os.path.join(self.root, "reference")
        self.out = os.path.join(self.root, "manifest.json")
        self.known = os.path.join(self.root, "known.json")
        os.makedirs(os.path.join(self.reference, "flow"))

    def write(self, name, text):
        with open(os.path.join(self.reference, "flow", name), "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)

    def build(self, *extra):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            status = build_manifest.main(["--reference", self.reference, "--product", "A product", "--out", self.out]
                                         + list(extra))
        return status, out.getvalue()

    def test_the_manifest_carries_the_keys_a_page_documents(self):
        self.write("ing.md", page("product-flow-ing", "flow-reference", "(root, flowType: ing) / load"))
        status, out = self.build()
        self.assertIsNone(status, out)
        with open(self.out, encoding="utf-8") as handle:
            entry = json.load(handle)["docs"][0]
        self.assertEqual("(root, flowType: ing) / load", entry["yamlPath"])
        self.assertEqual([{"path": "", "flowTypes": ["ing"]}, {"path": "load", "flowTypes": ["ing"]}],
                         entry["yamlKeys"])

    def test_a_key_two_pages_document_for_the_same_kinds_is_refused(self):
        self.write("a.md", page("product-flow-a", "flow-reference", "writes[] (flowType: lin)"))
        self.write("b.md", page("product-flow-b", "flow-reference", "writes (flowType: lin)"))
        status, out = self.build()
        self.assertEqual(1, status)
        self.assertIn("product-flow-b: 'yamlPath' documents writes (flowType: lin), which the page product-flow-a "
                      "documents too", out)
        self.assertFalse(os.path.exists(self.out))

    def test_one_key_documented_for_different_kinds_is_two_keys(self):
        self.write("a.md", page("product-flow-a", "flow-reference", "incremental"))
        self.write("b.md", page("product-flow-b", "flow-reference", "incremental (flowType: ing)"))
        status, out = self.build()
        self.assertIsNone(status, out)

    def test_a_key_another_manifest_documents_is_refused(self):
        with open(self.known, "w", encoding="utf-8", newline="\n") as handle:
            json.dump({"docs": [{"id": "flow-incremental", "yamlKeys": [{"path": "incremental"}]}]}, handle)
        self.write("a.md", page("product-flow-a", "flow-reference", "incremental"))
        status, out = self.build("--known", self.known)
        self.assertEqual(1, status)
        self.assertIn("which the page flow-incremental of another manifest documents too", out)

    def test_a_yaml_path_the_grammar_refuses_stops_the_build(self):
        self.write("a.md", page("product-flow-a", "flow-reference", "schema.columns (table)"))
        status, out = self.build()
        self.assertEqual(1, status)
        self.assertIn("reference:flow/a.md: 'yamlPath' has the qualifier 'table'", out)


class TableTypeTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="build-manifest-")
        self.addCleanup(shutil.rmtree, self.root)
        self.reference = os.path.join(self.root, "reference")
        self.wiki = os.path.join(self.root, "wiki")
        self.out = os.path.join(self.root, "manifest.json")
        os.makedirs(os.path.join(self.reference, "tables"))
        os.makedirs(os.path.join(self.reference, "concepts"))
        os.makedirs(os.path.join(self.wiki, "maps"))

    def write(self, relative, text):
        path = os.path.join(self.root, relative.replace("/", os.sep))
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)

    def build(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            status = build_manifest.main(["--reference", self.reference, "--wiki", self.wiki,
                                          "--product", "A product", "--out", self.out])
        return status, out.getvalue()

    def test_a_reference_corpus_indexes_a_table_page_as_a_table(self):
        self.write("reference/tables/ledger.md", page("product-table-ledger", "table"))
        self.write("reference/concepts/ledger.md", page("product-concept-ledger", "concept"))
        status, out = self.build()
        self.assertIsNone(status, out)
        self.assertIn("issues_count=0", out)
        with open(self.out, encoding="utf-8") as handle:
            docs = dict((d["id"], d) for d in json.load(handle)["docs"])
        self.assertEqual("table", docs["product-table-ledger"]["type"])
        self.assertEqual("reference", docs["product-table-ledger"]["corpus"])

    def test_a_table_page_in_the_wiki_is_reported(self):
        self.write("wiki/maps/ledger.md", page("product-wiki-ledger", "table"))
        _, out = self.build()
        self.assertIn("'table' is a reference type but the page lives in the wiki corpus", out)

    def test_a_type_that_is_not_one_of_the_corpus_types_stops_the_build(self):
        self.write("reference/tables/ledger.md", page("product-table-ledger", "tables"))
        status, out = self.build()
        self.assertEqual(1, status)
        self.assertIn("missing or invalid 'type' ('tables')", out)
        self.assertFalse(os.path.exists(self.out))


if __name__ == "__main__":
    unittest.main()
