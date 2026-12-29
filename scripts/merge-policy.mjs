// Offline model only. There is no GitHub collector, approval or merge operation.
// Evidence must come from complete GitHub responses for the same head, not PR text.
const paths = {
  npm: ['cdk/package.json', 'cdk/package-lock.json'],
  nuget: [
    'Directory.Packages.props',
    'cdk/packages.lock.json',
    'src/ChatApp/packages.lock.json',
    'tests/Cdk.Tests/packages.lock.json',
    'tests/ChatApp.Tests/packages.lock.json',
  ],
};

const requiredChecks = [
  'Verify', 'Dependency review', 'CodeQL (csharp)', 'CodeQL (actions)', 'Publish CodeQL',
];

function isPatch(from, to) {
  const version = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
  const before = typeof from === 'string' && version.exec(from);
  const after = typeof to === 'string' && version.exec(to);
  return Boolean(before && after && before[1] === after[1] && before[2] === after[2]
    && Number(after[3]) > Number(before[3]));
}

export function eligible(evidence) {
  const { author, repository, headRepository, base, head, currentHead,
    files, updates, advisories, checks } = evidence ?? {};
  if (author?.login !== 'dependabot[bot]' || author.id !== 49699333 || author.type !== 'Bot'
    || !repository || repository !== headRepository || base !== 'main'
    || typeof head !== 'string' || !/^[a-f0-9]{40}$/.test(head) || head !== currentHead
    || !Array.isArray(updates) || updates.length !== 1
    || !Array.isArray(advisories) || advisories.length !== 1
    || !Array.isArray(files) || !Array.isArray(checks)) return false;

  const update = updates[0];
  const advisory = advisories[0];
  if (!update?.name || !Object.hasOwn(paths, update.ecosystem)
    || !isPatch(update.from, update.to)
    || !/^GHSA-[23456789cfghjmpqrvwx]{4}(-[23456789cfghjmpqrvwx]{4}){2}$/.test(advisory?.ghsaId)
    || advisory.ecosystem !== update.ecosystem || advisory.name !== update.name
    || advisory.affectedVersion !== update.from || advisory.fixedVersion !== update.to) return false;

  const allowed = paths[update.ecosystem];
  if (!files.includes(allowed[0]) || !files.some(file => allowed.slice(1).includes(file))
    || !files.every(file => allowed.includes(file))) return false;

  return requiredChecks.every(name => {
    const matches = checks.filter(check => check?.name === name);
    return matches.length === 1 && matches[0].head === head
      && matches[0].status === 'completed' && matches[0].conclusion === 'success';
  });
}
