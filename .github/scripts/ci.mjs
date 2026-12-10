import { pathToFileURL } from 'node:url';

export function validationMode({ eventName, ref, stableRelease = false }) {
  if (eventName === 'pull_request') return 'local';
  if (stableRelease === true && ref === 'refs/heads/main' && ['push', 'workflow_dispatch'].includes(eventName)) {
    return 'stable';
  }
  throw new Error('Full hosted validation is reserved for stable releases on main.');
}

export function requireReleaseValidation({ ref, result }) {
  if (typeof ref !== 'string' || !/^refs\/(heads|tags)\/.+/.test(ref)) {
    throw new Error('Release validation requires a fully qualified branch or tag ref.');
  }
  const expected = ref === 'refs/heads/main' ? 'success' : 'skipped';
  if (result !== expected) {
    throw new Error(`Release validation must be ${expected} for ${ref}; got ${result}.`);
  }
}

// Each group excludes every preceding group, so new tests always run exactly once.
export function testShards() {
  const groups = [
    { name: 'demo', terms: ['Demo'] },
    { name: 'migrations', terms: ['Migration', 'Upgrade'] },
    { name: 'reports', terms: ['Copilot', 'Licence', 'License'] },
    { name: 'core', terms: [] },
  ];
  const excluded = [];
  return groups.map(({ name, terms }) => {
    const predicates = excluded.map(term => `FullyQualifiedName!~${term}`);
    if (terms.length) {
      predicates.push(`(${terms.map(term => `FullyQualifiedName~${term}`).join('|')})`);
    }
    excluded.push(...terms);
    return { name, filter: predicates.join('&') };
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  if (process.argv[2] === 'validation') {
    const mode = validationMode({
      eventName: process.env.CI_EVENT,
      ref: process.env.CI_REF,
      stableRelease: process.env.STABLE_RELEASE === 'true',
    });
    console.log(`full_suite=${mode === 'stable'}`);
  } else if (process.argv[2] === 'release') {
    requireReleaseValidation({ ref: process.env.CI_REF, result: process.env.TEST_RESULT });
  } else {
    console.log(JSON.stringify({ include: testShards() }));
  }
}
