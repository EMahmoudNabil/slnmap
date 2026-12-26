import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import fs from 'node:fs';
import path from 'node:path';
import { extract } from '../src/index.js';
import { TsConfigError } from '../src/program.js';
import { createTempProject, removeTempProject } from './helpers.js';

/** Program-load failure modes (Task A Part 2.1): clean, actionable, no raw TS diagnostic dumps
 * or stack traces bubbling to a caller that only wants a message. */

const cleanups: string[] = [];
after(() => {
  for (const root of cleanups) {
    removeTempProject(root);
  }
});

test('missing tsconfig throws TsConfigError with an actionable message', () => {
  const root = createTempProject({ 'src/index.ts': 'export {};' });
  cleanups.push(root);

  assert.throws(
    () => extract({ projectRoot: root, tsconfigPath: path.join(root, 'does-not-exist.json') }),
    (error: unknown) => error instanceof TsConfigError && /tsconfig not found/.test(error.message),
  );
});

test('broken tsconfig JSON throws TsConfigError, not a raw parse exception', () => {
  const root = createTempProject({ 'src/index.ts': 'export {};' });
  cleanups.push(root);
  fs.writeFileSync(path.join(root, 'tsconfig.json'), '{ this is not valid json');

  assert.throws(
    () => extract({ projectRoot: root }),
    (error: unknown) => error instanceof TsConfigError,
  );
});

test('a project root that does not exist throws TsConfigError', () => {
  assert.throws(
    () => extract({ projectRoot: '/definitely/does/not/exist/anywhere' }),
    (error: unknown) => error instanceof TsConfigError && /not found/.test(error.message),
  );
});

test('0.5.0: generated directories are not walked, even when the tsconfig includes them', () => {
  const root = createTempProject(
    {
      'src/a.ts': "export const a = 1;\nfetch('/api/a');",
      'src/.next/types/validator.ts': "import { a } from '../../a';\nfetch(`/api/${a}`);",
    },
  );
  cleanups.push(root);
  const config = JSON.parse(fs.readFileSync(path.join(root, 'tsconfig.json'), 'utf8')) as Record<string, unknown>;
  fs.writeFileSync(path.join(root, 'tsconfig.json'), JSON.stringify({ ...config, include: ['src/**/*', 'src/.next/types/**/*.ts'] }));

  const artifact = extract({ projectRoot: root });

  assert.equal(artifact.callSites.length, 1);
  assert.deepEqual(artifact.structure!.modules, ['src/a.ts']);
});
