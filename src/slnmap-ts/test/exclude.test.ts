import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { after, test } from 'node:test';
import { extract } from '../src/index.js';
import { createExcludeMatcher, expandBraces } from '../src/exclude.js';
import { createTempProject, removeTempProject } from './helpers.js';

/**
 * `--exclude <glob>`: files matching an exclude glob are not walked, the artifact says
 * how many were left out, and a pattern that matched nothing is named rather than silently
 * ignored. Motivated by a real frontend where most unresolved call sites sat in test code
 * (`__tests__` mocks, Playwright `request` calls in e2e specs) with no way to leave it out.
 */

const cleanups: string[] = [];
after(() => {
  for (const root of cleanups) {
    removeTempProject(root);
  }
});

function project(files: Record<string, string>): string {
  const root = createTempProject(files);
  cleanups.push(root);
  return root;
}

function excluded(patterns: string[], relativePath: string): boolean {
  return createExcludeMatcher(patterns).matchingPatterns(relativePath).length > 0;
}

// ---- the glob dialect ------------------------------------------------------------------------

test('**/__tests__/** matches a __tests__ folder at any depth, and nothing that merely resembles it', () => {
  const patterns = ['**/__tests__/**'];
  assert.ok(excluded(patterns, 'src/features/orders/__tests__/OrdersPage.test.tsx'));
  assert.ok(excluded(patterns, '__tests__/smoke.ts'));
  assert.ok(!excluded(patterns, 'src/tests/orders.ts'));
  assert.ok(!excluded(patterns, 'src/__tests__helpers.ts'));
});

test('**/*.test.* and **/*.spec.* match by file name at any depth, never by a substring of a segment', () => {
  assert.ok(excluded(['**/*.test.*'], 'src/api/orders.test.ts'));
  assert.ok(excluded(['**/*.test.*'], 'orders.test.tsx'));
  assert.ok(!excluded(['**/*.test.*'], 'src/api/attest.ts'));
  assert.ok(excluded(['**/*.spec.*'], 'e2e/orders.spec.ts'));
  assert.ok(!excluded(['**/*.spec.*'], 'src/specs/orders.ts'));
});

test('a directory pattern excludes everything under it, however it is spelled', () => {
  for (const pattern of ['e2e/**', 'e2e', 'e2e/', './e2e', '/e2e']) {
    assert.ok(excluded([pattern], 'e2e/orders.spec.ts'), `${pattern} should exclude e2e/orders.spec.ts`);
    assert.ok(excluded([pattern], 'e2e/fixtures/deep/seed.ts'), `${pattern} should exclude a nested file`);
    assert.ok(!excluded([pattern], 'src/e2e-helpers.ts'), `${pattern} must not exclude src/e2e-helpers.ts`);
    assert.ok(!excluded([pattern], 'src/e2e/orders.ts'), `${pattern} is anchored at the project root`);
  }
});

test('* and ? stay within one path segment', () => {
  assert.ok(excluded(['src/*.ts'], 'src/orders.ts'));
  assert.ok(!excluded(['src/*.ts'], 'src/api/orders.ts'));
  assert.ok(excluded(['src/order?.ts'], 'src/orders.ts'));
  assert.ok(!excluded(['src/order?.ts'], 'src/order/s.ts'));
});

test('**/ in the middle of a pattern matches zero or more segments', () => {
  assert.ok(excluded(['src/**/mocks/*.ts'], 'src/mocks/handlers.ts'));
  assert.ok(excluded(['src/**/mocks/*.ts'], 'src/features/orders/mocks/handlers.ts'));
  assert.ok(!excluded(['src/**/mocks/*.ts'], 'lib/mocks/handlers.ts'));
});

test('{a,b} alternatives expand, nested ones too; an unbalanced brace is literal text', () => {
  assert.deepEqual(expandBraces('**/*.{test,spec}.ts'), ['**/*.test.ts', '**/*.spec.ts']);
  assert.deepEqual(expandBraces('src/{a,{b,c}}.ts'), ['src/a.ts', 'src/b.ts', 'src/c.ts']);
  assert.deepEqual(expandBraces('src/{a.ts'), ['src/{a.ts']);
  assert.deepEqual(expandBraces('src/{only}.ts'), ['src/{only}.ts']);
  assert.ok(excluded(['**/*.{test,spec}.ts'], 'src/orders.spec.ts'));
  assert.ok(!excluded(['**/*.{test,spec}.ts'], 'src/orders.ts'));
});

test('regex metacharacters are literal — Next.js route groups and dynamic segments work as written', () => {
  assert.ok(excluded(['src/app/(marketing)/**'], 'src/app/(marketing)/page.tsx'));
  assert.ok(excluded(['src/app/orders/[id]/page.tsx'], 'src/app/orders/[id]/page.tsx'));
  assert.ok(!excluded(['src/app/orders/[id]/page.tsx'], 'src/app/orders/i/page.tsx'));
  assert.ok(!excluded(['src/app.ts'], 'src/appxts'));
});

test('a Windows-style pattern reads backslashes as separators', () => {
  assert.ok(excluded(['src\\legacy'], 'src/legacy/orders.ts'));
});

test('patterns are trimmed and de-duplicated, empty ones dropped, order kept', () => {
  const matcher = createExcludeMatcher(['  e2e/**  ', '', '   ', 'e2e/**', '**/*.test.*']);
  assert.deepEqual(matcher.patterns, ['e2e/**', '**/*.test.*']);
  assert.deepEqual(matcher.matchingPatterns('e2e/a.test.ts'), ['e2e/**', '**/*.test.*']);
});

// ---- extraction ------------------------------------------------------------------------------

const AXIOS_CLIENT = `
import axios from 'axios';
const apiClient = axios.create({ baseURL: '/api/proxy' });
export default apiClient;
`;

/** A small app with real call sites plus the two kinds of test code found dominating a real
 * frontend's unresolved list: a `__tests__` mock (unrecognized-callee) and a spec file. */
function appWithTests(): string {
  return project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/orders.ts': `
      import apiClient from './apiClient';
      export const listOrders = () => apiClient.get('/orders');
      export const getOrder = (id: string) => apiClient.get(\`/orders/\${id}\`);
    `,
    'src/__tests__/orders.test.ts': `
      const mockClient = { get: (_url: string) => Promise.resolve(null) };
      export const run = () => mockClient.get('/orders');
    `,
    'src/orders.spec.ts': `
      import apiClient from './apiClient';
      export const smoke = () => apiClient.get('/orders/smoke');
    `,
  });
}

test('without --exclude every file is walked and the artifact records an empty exclusion', () => {
  const artifact = extract({ projectRoot: appWithTests() });

  assert.deepEqual(artifact.exclusions, { patterns: [], excludedFileCount: 0, unmatchedPatterns: [] });
  const files = new Set(artifact.callSites.map((c) => c.file));
  assert.ok(files.has('src/__tests__/orders.test.ts'));
  assert.ok(files.has('src/orders.spec.ts'));
  assert.equal(artifact.stats.unresolvedCount, 1); // the __tests__ mock
});

test('excluded files are not walked: their call sites leave the artifact and the stats', () => {
  const artifact = extract({ projectRoot: appWithTests(), exclude: ['**/__tests__/**', '**/*.spec.*'] });

  assert.deepEqual(artifact.exclusions, {
    patterns: ['**/__tests__/**', '**/*.spec.*'],
    excludedFileCount: 2,
    unmatchedPatterns: [],
  });
  assert.deepEqual(
    artifact.callSites.map((c) => `${c.kind} ${c.file}:${c.line}`),
    ['FrontendCallSite src/orders.ts:3', 'FrontendCallSite src/orders.ts:4'],
  );
  assert.equal(artifact.stats.resolvedCount, 2);
  assert.equal(artifact.stats.unresolvedCount, 0);
  assert.deepEqual(artifact.stats.byCategory, {});
});

test('a pattern that matches no file is reported as unmatched, and changes nothing', () => {
  const root = appWithTests();
  const baseline = extract({ projectRoot: root });
  const artifact = extract({ projectRoot: root, exclude: ['e2e/**', '**/__tests__/**'] });

  assert.deepEqual(artifact.exclusions.unmatchedPatterns, ['e2e/**']);
  assert.equal(artifact.exclusions.excludedFileCount, 1);
  assert.equal(artifact.callSites.length, baseline.callSites.length - 1);
});

test('an excluded file stays in the program: a client declared in it still resolves for included callers', () => {
  const root = project({
    'src/lib/apiClient.ts': AXIOS_CLIENT,
    'src/orders.ts': `
      import apiClient from './lib/apiClient';
      export const listOrders = () => apiClient.get('/orders');
    `,
  });
  const artifact = extract({ projectRoot: root, exclude: ['src/lib'] });

  assert.equal(artifact.exclusions.excludedFileCount, 1);
  const [site] = artifact.callSites;
  assert.equal(artifact.callSites.length, 1);
  assert.equal(site!.kind, 'FrontendCallSite');
  assert.equal((site as { template: string }).template, '/orders');
});

// ---- the CLI ---------------------------------------------------------------------------------

// Node 18 has no import.meta.dirname; derive it the portable way. Tests run from dist-test/test/,
// next to the compiled dist-test/src/cli.js.
const here = path.dirname(fileURLToPath(import.meta.url));
const CLI = path.resolve(here, '..', 'src', 'cli.js');

function runCli(args: string[]) {
  return spawnSync(process.execPath, [CLI, ...args], { encoding: 'utf8' });
}

test('the CLI passes repeated --exclude flags through and names an unmatched one', () => {
  const root = appWithTests();
  const outDir = fs.mkdtempSync(path.join(os.tmpdir(), 'slnmap-ts-cli-'));
  cleanups.push(outDir);
  const out = path.join(outDir, 'artifact.json');

  const result = runCli(['extract', root, '--out', out, '--exclude', '**/__tests__/**', '--exclude', 'cypress/**']);

  assert.equal(result.status, 0, result.stderr);
  const artifact = JSON.parse(fs.readFileSync(out, 'utf8'));
  assert.deepEqual(artifact.exclusions, {
    patterns: ['**/__tests__/**', 'cypress/**'],
    excludedFileCount: 1,
    unmatchedPatterns: ['cypress/**'],
  });
  assert.match(result.stderr, /1 file\(s\) excluded/);
  assert.match(result.stderr, /--exclude 'cypress\/\*\*' matched no files/);
});

test('the CLI rejects --exclude with no glob instead of excluding nothing', () => {
  const root = appWithTests();
  const result = runCli(['extract', root, '--out', path.join(root, 'out.json'), '--exclude']);

  assert.equal(result.status, 1);
  assert.match(result.stderr, /--exclude needs a glob/);
});
