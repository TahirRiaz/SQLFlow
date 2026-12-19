// Prints the Content-Security-Policy source of each inline script a built index.html holds, one per line
// ('sha256-<base64 digest>'), so the policy the container writes at start allows those scripts and no other inline
// script. The digest is of the script's text exactly as the built file holds it, which is what a browser hashes.
//
//   node docker/csp-script-hashes.mjs dist/index.html > csp-script-hashes
//
// It fails, naming the file, when the file cannot be read; a page with no inline script prints nothing.
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";

const file = process.argv[2];
if (!file) {
  console.error("usage: node csp-script-hashes.mjs <built index.html>");
  process.exit(2);
}

let html;
try {
  html = readFileSync(file, "utf8");
} catch (error) {
  console.error(`csp-script-hashes: cannot read ${file}: ${error.message}`);
  process.exit(1);
}

// A script element without a src attribute is inline; its text runs to the first closing tag, as an HTML parser reads it.
const inline = /<script\b(?![^>]*\bsrc\s*=)[^>]*>([\s\S]*?)<\/script\s*>/gi;
for (const match of html.matchAll(inline)) {
  const digest = createHash("sha256").update(match[1], "utf8").digest("base64");
  console.log(`'sha256-${digest}'`);
}
