import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { extract } from '../src/index.js';
import type { StructureSection } from '../src/types.js';
import { createTempProject, removeTempProject } from './helpers.js';

/** The structural graph: imports (barrels, tsconfig aliases), hook usage, component renders —
 * resolved by the type checker, with what it cannot resolve counted and given a reason. */

const here = path.dirname(fileURLToPath(import.meta.url));
// dist-test/test/ -> repo root: ../../../../ ; run from source (ts-node style) is not supported.
const FIXTURE = path.resolve(here, '../../../../tests/fixtures-ts/react-fixture');

const cleanups: string[] = [];
after(() => {
  for (const root of cleanups) {
    removeTempProject(root);
  }
});

function fixtureStructure(): StructureSection {
  const artifact = extract({ projectRoot: FIXTURE });
  assert.ok(artifact.structure, 'the artifact carries a structure section');
  return artifact.structure;
}

function edgeSet(s: StructureSection, kind: string): string[] {
  return s.edges.filter((e) => e.kind === kind).map((e) => `${e.from} -> ${e.to}`).sort();
}

test('modules are every source file, identified by project-relative path', () => {
  const s = fixtureStructure();
  assert.ok(s.modules.includes('src/App.tsx'));
  assert.ok(s.modules.includes('src/hooks/index.ts'));
  assert.equal(s.modules.length, 11);
});

test('components and hooks are detected, with exported flag and file#Name identity', () => {
  const s = fixtureStructure();
  const byFqn = new Map(s.symbols.map((x) => [x.fqn, x]));
  for (const fqn of [
    'src/App.tsx#App',
    'src/pages/OrdersPage.tsx#OrdersPage',
    'src/features/orders/OrderList.tsx#OrderList',
    'src/features/orders/OrderRow.tsx#OrderRow',
    'src/components/Layout.tsx#Layout',
    'src/components/shell.tsx#Header',
    'src/pages/DynamicPage.tsx#DynamicHost',
  ]) {
    assert.equal(byFqn.get(fqn)?.kind, 'component', fqn);
  }
  for (const fqn of ['src/hooks/useOrders.ts#useOrders', 'src/hooks/useCustomers.ts#useCustomers']) {
    assert.equal(byFqn.get(fqn)?.kind, 'hook', fqn);
  }
  assert.equal(byFqn.get('src/pages/OrdersPage.tsx#OrdersPage')?.exported, true);
  assert.equal(s.symbols.length, 9);
  const row = byFqn.get('src/features/orders/OrderRow.tsx#OrderRow')!;
  assert.ok(row.line >= 1 && row.spanEnd > row.spanStart);
});

test('imports resolve through relative paths and the tsconfig alias; barrels are reExports', () => {
  const s = fixtureStructure();
  assert.deepEqual(edgeSet(s, 'imports'), [
    'src/App.tsx -> src/components/shell.tsx',
    'src/App.tsx -> src/pages/OrdersPage.tsx',
    'src/features/orders/OrderList.tsx -> src/features/orders/OrderRow.tsx',
    'src/features/orders/OrderList.tsx -> src/hooks/index.ts',
    'src/hooks/useOrders.ts -> src/hooks/useCustomers.ts',
    'src/pages/OrdersPage.tsx -> src/components/Layout.tsx',
    'src/pages/OrdersPage.tsx -> src/features/orders/index.ts',
    'src/pages/OrdersPage.tsx -> src/hooks/index.ts',
  ]);
  assert.deepEqual(edgeSet(s, 'reExports'), [
    'src/features/orders/index.ts -> src/features/orders/OrderList.tsx',
    'src/features/orders/index.ts -> src/features/orders/OrderRow.tsx',
    'src/hooks/index.ts -> src/hooks/useCustomers.ts',
    'src/hooks/index.ts -> src/hooks/useOrders.ts',
  ]);
});

test('a render through a barrel and an alias lands on the declaring component, not the barrel', () => {
  const s = fixtureStructure();
  assert.deepEqual(edgeSet(s, 'renders'), [
    'src/App.tsx#App -> src/components/shell.tsx#Header',
    'src/App.tsx#App -> src/pages/OrdersPage.tsx#OrdersPage',
    'src/features/orders/OrderList.tsx#OrderList -> src/features/orders/OrderRow.tsx#OrderRow',
    'src/pages/OrdersPage.tsx#OrdersPage -> src/components/Layout.tsx#Layout',
    'src/pages/OrdersPage.tsx#OrdersPage -> src/features/orders/OrderList.tsx#OrderList',
  ]);
});

test('a render nested inside a callback is attributed to the enclosing component', () => {
  const s = fixtureStructure();
  const row = s.edges.find((e) => e.kind === 'renders' && e.to.endsWith('#OrderRow'));
  assert.equal(row?.from, 'src/features/orders/OrderList.tsx#OrderList');
  assert.equal(row?.file, 'src/features/orders/OrderList.tsx');
  assert.equal(row?.line, 11, 'the line of <OrderRow />');
});

test('hook calls resolve through a barrel to the hook declaration; React built-ins are external', () => {
  const s = fixtureStructure();
  assert.deepEqual(edgeSet(s, 'usesHook'), [
    'src/features/orders/OrderList.tsx#OrderList -> src/hooks/useOrders.ts#useOrders',
    'src/hooks/useOrders.ts#useOrders -> src/hooks/useCustomers.ts#useCustomers',
    'src/pages/OrdersPage.tsx#OrdersPage -> src/hooks/useCustomers.ts#useCustomers',
  ]);
  assert.equal(s.stats.external.hookCalls, 1, 'useState');
});

test('intrinsic tags are ignored, packages are external, not unresolved', () => {
  const s = fixtureStructure();
  assert.equal(s.edges.some((e) => e.kind === 'renders' && /#(div|ul|li|main|p|header)$/.test(e.to)), false);
  assert.ok(s.stats.external.imports >= 3, 'react imports');
  assert.equal(s.unresolved.some((u) => u.reason.includes("'react'")), false);
});

test('what cannot be resolved is counted with a reason and a category', () => {
  const s = fixtureStructure();
  const by = (category: string) => s.unresolved.filter((u) => u.category === category);
  assert.equal(by('unresolved-module').length, 1);
  assert.match(by('unresolved-module')[0]!.reason, /missing-module/);
  assert.equal(by('dynamic-import').length, 1);
  assert.equal(by('dynamic-component').length, 2, '<Icon /> (a prop) and <Picked /> (picked at run time)');
  assert.deepEqual(s.stats.byCategory, { 'unresolved-module': 1, 'dynamic-import': 1, 'dynamic-component': 2 });
  assert.equal(s.stats.unresolvedCount, 4);
  for (const u of s.unresolved) {
    assert.ok(u.file && u.line > 0 && u.reason.length > 0);
  }
});

test('--no-structure (structure: false) leaves the section out entirely', () => {
  const artifact = extract({ projectRoot: FIXTURE, structure: false });
  assert.equal('structure' in artifact, false);
  assert.equal(artifact.schemaVersion, 2);
});

test('excluded files get no node and no edge, and are not unresolved', () => {
  const artifact = extract({ projectRoot: FIXTURE, exclude: ['src/hooks/**'] });
  const s = artifact.structure!;
  assert.equal(s.modules.some((m) => m.startsWith('src/hooks/')), false);
  assert.equal(s.edges.some((e) => e.to.startsWith('src/hooks/') || e.from.startsWith('src/hooks/')), false);
  assert.equal(s.unresolved.length, 4);
});

test('class components, default-exported arrows, lazy and HOC-wrapped components are found', () => {
  const root = createTempProject({
    'src/Legacy.tsx': `export class Legacy extends React.Component { render() { return <section />; } }`,
    'src/Anon.tsx': `export default () => <div />;`,
    'src/wrapped.tsx': `declare function withAuth<T>(c: T): T;\nfunction Inner() { return null; }\nexport const Guarded = withAuth(Inner);\nexport function Outer() { return <Guarded />; }`,
    'src/use.tsx': `import Anon from './Anon';\nimport { Legacy } from './Legacy';\nexport function Page() { return <><Anon /><Legacy /></>; }`,
    'src/useStore.ts': `declare function create(): () => number;\nexport const useStore = create();\nexport function useThing() { return useStore(); }`,
  }, { jsx: 'react-jsx' });
  cleanups.push(root);
  const s = extract({ projectRoot: root }).structure!;
  const kinds = Object.fromEntries(s.symbols.map((x) => [x.fqn, x.kind]));
  assert.equal(kinds['src/Legacy.tsx#Legacy'], 'component');
  assert.equal(kinds['src/Anon.tsx#default'], 'component');
  assert.equal(kinds['src/wrapped.tsx#Guarded'], 'component', 'promoted because it is rendered');
  assert.equal(kinds['src/useStore.ts#useStore'], 'hook', 'a hook built by a factory call');
  assert.deepEqual(edgeSet(s, 'renders'), [
    'src/use.tsx#Page -> src/Anon.tsx#default',
    'src/use.tsx#Page -> src/Legacy.tsx#Legacy',
    'src/wrapped.tsx#Outer -> src/wrapped.tsx#Guarded',
  ]);
  assert.deepEqual(edgeSet(s, 'usesHook'), ['src/useStore.ts#useThing -> src/useStore.ts#useStore']);
});

test('lazy() / dynamic() wrappers render the component they load, default or picked by .then', () => {
  const root = createTempProject({
    'src/Chart.tsx': `export default function Chart() { return <svg />; }`,
    'src/Table.tsx': `export function Table() { return <table />; }`,
    'src/Page.tsx': [
      `declare function lazy<T>(f: () => Promise<T>): T;`,
      `declare function dynamic<T>(f: () => Promise<T>): T;`,
      `const Chart = lazy(() => import('./Chart'));`,
      `const Grid = dynamic(() => import('./Table').then((m) => m.Table));`,
      `export function Page() { return <><Chart /><Grid /></>; }`,
    ].join('\n'),
  }, { jsx: 'react-jsx' });
  cleanups.push(root);
  const s = extract({ projectRoot: root }).structure!;
  assert.deepEqual(edgeSet(s, 'renders'), [
    'src/Page.tsx#Page -> src/Chart.tsx#Chart',
    'src/Page.tsx#Page -> src/Table.tsx#Table',
  ]);
  assert.equal(s.unresolved.length, 0);
});

test('a hook or component loaded through a helper is followed to the export it loads', () => {
  const root = createTempProject({
    'src/useThing.ts': `export function useThing() { return 1; }`,
    'src/Card.tsx': `export function Card() { return <div />; }`,
    'src/check.tsx': [
      `const load = () => import('./useThing');`,
      `export async function check() {`,
      `  const { useThing } = await load();`,
      `  const [{ Card: Renamed }] = await Promise.all([import('./Card')]);`,
      `  useThing();`,
      `  return <Renamed />;`,
      `}`,
    ].join('\n'),
  }, { jsx: 'react-jsx' });
  cleanups.push(root);
  const s = extract({ projectRoot: root }).structure!;
  assert.deepEqual(edgeSet(s, 'usesHook'), ['src/check.tsx -> src/useThing.ts#useThing']);
  assert.deepEqual(edgeSet(s, 'renders'), ['src/check.tsx -> src/Card.tsx#Card']);
  assert.equal(s.unresolved.length, 0);
});

test('a name destructured from await import() is followed to the export it loads', () => {
  const root = createTempProject({
    'src/useThing.ts': `export function useThing() { return 1; }`,
    'src/Card.tsx': `export function Card() { return <div />; }`,
    'src/check.tsx': [
      `export async function check() {`,
      `  const { useThing } = await import('./useThing');`,
      `  const { Card: Renamed } = await import('./Card');`,
      `  const { useRouter } = await import('next/navigation');`,
      `  useRouter();`,
      `  useThing();`,
      `  return <Renamed />;`,
      `}`,
    ].join('\n'),
  }, { jsx: 'react-jsx' });
  cleanups.push(root);
  const s = extract({ projectRoot: root }).structure!;
  assert.deepEqual(edgeSet(s, 'usesHook'), ['src/check.tsx -> src/useThing.ts#useThing']);
  assert.deepEqual(edgeSet(s, 'renders'), ['src/check.tsx -> src/Card.tsx#Card']);
  assert.equal(s.unresolved.length, 0);
  assert.equal(s.stats.external.hookCalls, 1, 'useRouter from a package');
});

test('a member of an uninstalled package (<motion.svg />) is external, not unresolved', () => {
  const root = createTempProject({
    'src/Spinner.tsx': `import { motion } from 'framer-motion';\nexport function Spinner() { return <motion.svg />; }`,
  }, { jsx: 'react-jsx' });
  cleanups.push(root);
  const s = extract({ projectRoot: root }).structure!;
  assert.equal(s.unresolved.length, 0);
  assert.equal(s.stats.external.renders, 1);
});

test('a component defined inside another function is not a node and is not unresolved', () => {
  const root = createTempProject({
    'src/Outer.tsx': `export function Outer() { const Row = () => <li />; return <ul><Row /></ul>; }`,
  }, { jsx: 'react-jsx' });
  cleanups.push(root);
  const s = extract({ projectRoot: root }).structure!;
  assert.deepEqual(s.symbols.map((x) => x.fqn), ['src/Outer.tsx#Outer']);
  assert.equal(s.stats.skippedLocal, 1);
  assert.equal(s.unresolved.length, 0);
});
