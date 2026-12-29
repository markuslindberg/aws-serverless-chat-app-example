import assert from 'node:assert/strict';
import test from 'node:test';
import { eligible } from './merge-policy.mjs';

const head = 'a'.repeat(40);
const stale = 'b'.repeat(40);
const repository = 'owner/example';
const fix = {
  author: { login: 'dependabot[bot]', id: 49699333, type: 'Bot' },
  repository, headRepository: repository, base: 'main', head, currentHead: head,
  files: ['cdk/package.json', 'cdk/package-lock.json'],
  updates: [{ ecosystem: 'npm', name: 'aws-cdk', from: '2.1152.0', to: '2.1152.1' }],
  advisories: [{
    ghsaId: 'GHSA-2345-6789-cfgh', ecosystem: 'npm', name: 'aws-cdk',
    affectedVersion: '2.1152.0', fixedVersion: '2.1152.1',
  }],
  checks: ['Verify', 'Dependency review', 'CodeQL (csharp)', 'CodeQL (actions)', 'Publish CodeQL']
    .map(name => ({ name, head, status: 'completed', conclusion: 'success' })),
};

test('single npm security patch', () => assert.equal(eligible(fix), true));
test('single NuGet security patch', () => {
  const packageInfo = { ecosystem: 'nuget', name: 'Example' };
  assert.equal(eligible({
    ...fix,
    files: ['Directory.Packages.props', 'src/ChatApp/packages.lock.json'],
    updates: [{ ...fix.updates[0], ...packageInfo }],
    advisories: [{ ...fix.advisories[0], ...packageInfo }],
  }), true);
});

for (const [scenario, change] of Object.entries({
  'routine bump with security label': { advisories: [], labels: ['security'] },
  'spoofed author': { author: { ...fix.author, id: 123 } },
  'different repository': { headRepository: 'fork/example' },
  'different base': { base: 'release' },
  'changed head': { currentHead: stale },
  'missing evidence': { advisories: undefined },
  'unrelated advisory': { advisories: [{ ...fix.advisories[0], name: 'other' }] },
  'mixed updates': { updates: [...fix.updates, { name: 'other' }] },
  'mixed files': { files: [...fix.files, 'cdk/Program.cs'] },
  'workflow edit': { files: [...fix.files, '.github/workflows/ci.yml'] },
  'missing lock': { files: ['cdk/package.json'] },
  'missing check': { checks: fix.checks.slice(1) },
  'duplicate check': { checks: [...fix.checks, fix.checks[0]] },
  'failed check': { checks: [{ ...fix.checks[0], conclusion: 'failure' }, ...fix.checks.slice(1)] },
  'stale check': { checks: [{ ...fix.checks[0], head: stale }, ...fix.checks.slice(1)] },
})) {
  test(`reject ${scenario}`, () => assert.equal(eligible({ ...fix, ...change }), false));
}

for (const to of ['3.0.0', '2.1153.0', '2.1152.1-beta', '2.1152.0']) {
  test(`reject non-patch ${to}`, () => assert.equal(eligible({
    ...fix,
    updates: [{ ...fix.updates[0], to }],
    advisories: [{ ...fix.advisories[0], fixedVersion: to }],
  }), false));
}
