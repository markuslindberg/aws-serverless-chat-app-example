import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { checkLinks } from './check-links.mjs';

function fixture(t, links) {
  const root = mkdtempSync(join(tmpdir(), 'chat-links-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  writeFileSync(join(root, 'README.md'), `# Local heading\n\n${links}`);
  writeFileSync(join(root, 'Guide.md'), '# Release: Ready?\n\n## Repeat\n\n## Repeat\n\n```\n# Not a heading\n```\n');
  return root;
}

test('accepts local, cross-file, and duplicate-heading anchors', t => {
  checkLinks(fixture(t, '[local](#local-heading) [guide](Guide.md#release-ready) [second](Guide.md#repeat-1)'));
});

test('rejects a missing fragment even when the file exists', t => {
  assert.throws(() => checkLinks(fixture(t, '[wrong](Guide.md#not-a-heading)')), /Missing heading in README.md/);
});

test('rejects a dangling Markdown file link', t => {
  assert.throws(() => checkLinks(fixture(t, '[missing](Missing.md)')), /Broken link in README.md/);
});
