// Checks that the Arabic (ar) and English (en) dictionaries in frontend/src/i18n.ts
// have the same top-level keys. Prints keys present in one but missing in the other.
// Exit code 1 if anything is missing; 0 when parity is OK.
//
// Usage:  node scripts/check-i18n.mjs   (also wired as `npm run check-i18n` in frontend/)
// Runs on Node >=22.5; supported repo toolchain floor is >=22.13 (24 LTS
// recommended — pinned eslint/vitest require ^22.13+). No external dependencies; reads the
// TypeScript source without executing it.

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const [nodeMajor, nodeMinor] = process.versions.node.split('.').map(Number);
if (nodeMajor < 22 || (nodeMajor === 22 && nodeMinor < 5)) {
  console.error(`Node >=22.5 required (24 LTS recommended); found ${process.versions.node}`);
  process.exit(1);
}
const here = path.dirname(fileURLToPath(import.meta.url));
const file = path.resolve(here, '..', 'frontend', 'src', 'i18n.ts');
if (!fs.existsSync(file)) {
  console.error(`i18n file not found: ${file}`);
  process.exit(1);
}
const src = fs.readFileSync(file, 'utf8');

/** Returns the text between the matching braces of `const <name>... = { ... }`. */
function objectBody(name) {
  const re = new RegExp('const\\s+' + name + '\\b[^=]*=\\s*\\{');
  const m = re.exec(src);
  if (!m) return null;
  let i = m.index + m[0].length - 1; // position of the opening '{'
  let depth = 0;
  let quote = null;
  let esc = false;
  const start = i + 1;
  for (; i < src.length; i++) {
    const c = src[i];
    if (quote) {
      if (esc) { esc = false; continue; }
      if (c === '\\') { esc = true; continue; }
      if (c === quote) quote = null;
      continue;
    }
    if (c === "'" || c === '"' || c === '`') { quote = c; continue; }
    if (c === '/' && src[i + 1] === '/') { while (i < src.length && src[i] !== '\n') i++; continue; }
    if (c === '/' && src[i + 1] === '*') { i = src.indexOf('*/', i + 2) + 1; continue; }
    if (c === '{') depth++;
    else if (c === '}') {
      depth--;
      if (depth === 0) return src.slice(start, i);
    }
  }
  return null;
}

/** Top-level property names at brace depth 0, skipping strings and comments. */
function keysOf(body) {
  const keys = [];
  let depth = 0;
  let quote = null;
  let esc = false;
  for (let i = 0; i < body.length; i++) {
    const c = body[i];
    if (quote) {
      if (esc) { esc = false; continue; }
      if (c === '\\') { esc = true; continue; }
      if (c === quote) quote = null;
      continue;
    }
    if (c === "'" || c === '"' || c === '`') { quote = c; continue; }
    if (c === '/' && body[i + 1] === '/') { while (i < body.length && body[i] !== '\n') i++; continue; }
    if (c === '/' && body[i + 1] === '*') { const end = body.indexOf('*/', i + 2); i = end < 0 ? body.length : end + 1; continue; }
    if (c === '{' || c === '[' || c === '(') { depth++; continue; }
    if (c === '}' || c === ']' || c === ')') { depth--; continue; }
    if (depth === 0 && /[A-Za-z_$]/.test(c) && (i === 0 || !/[A-Za-z0-9_$]/.test(body[i - 1]))) {
      let j = i;
      while (j < body.length && /[A-Za-z0-9_$]/.test(body[j])) j++;
      const id = body.slice(i, j);
      let k = j;
      while (k < body.length && /[ \t\r\n]/.test(body[k])) k++;
      if (body[k] === ':') {
        if (!keys.includes(id)) keys.push(id);
        i = j - 1;
        continue;
      }
      i = j - 1;
    }
  }
  return keys;
}

const arBody = objectBody('ar');
const enBody = objectBody('en');
if (!arBody || !enBody) {
  console.error('Could not locate the ar / en dictionaries in frontend/src/i18n.ts');
  process.exit(1);
}

const arKeys = keysOf(arBody);
const enKeys = keysOf(enBody);
const arSet = new Set(arKeys);
const enSet = new Set(enKeys);

const missingInEn = arKeys.filter((k) => !enSet.has(k));
const missingInAr = enKeys.filter((k) => !arSet.has(k));

console.log(`i18n parity check: ar=${arKeys.length} keys, en=${enKeys.length} keys`);
if (missingInEn.length === 0 && missingInAr.length === 0) {
  console.log('parity OK');
  process.exit(0);
}
if (missingInEn.length > 0) {
  console.log(`\nMissing in en (${missingInEn.length}): ${missingInEn.slice(0, 50).join(', ')}${missingInEn.length > 50 ? ', ...' : ''}`);
}
if (missingInAr.length > 0) {
  console.log(`\nMissing in ar (${missingInAr.length}): ${missingInAr.slice(0, 50).join(', ')}${missingInAr.length > 50 ? ', ...' : ''}`);
}
console.log('\nresult: MISSING KEYS');
process.exit(1);
