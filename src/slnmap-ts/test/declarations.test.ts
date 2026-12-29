import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { extract } from '../src/index.js';
import type { StructureSection } from '../src/types.js';
import { createTempProject, removeTempProject } from './helpers.js';

/** Functions, types and values of a module, and who uses them: what connects a page to the service
 * function that makes the HTTP call. */

const cleanups: string[] = [];
after(() => {
  for (const root of cleanups) {
    removeTempProject(root);
  }
});

const SERVICE = `
import { limits } from './limits';
export interface Order { id: number }
export type OrderId = Order['id'];
export enum OrderState { Open, Closed }
export const NOTE_MIN = 10;
const secret = 'x';
function url(id: OrderId) { return '/orders/' + id + secret; }
export function getOrder(id: OrderId): Order { return http.get(url(id)); }
export const deleteOrder = guarded('orders.delete', async (id: OrderId) => http.delete(url(id)));
export const orderApi = { getOrder, remove: deleteOrder, async archive(id: OrderId) { return this.touch(id); }, touch(id: OrderId) { return limits.max; } };
export class OrderClient { save(order: Order) { return this.send(order); } private send(order: Order) { return order; } }
export const orderClient = new OrderClient();
`;

function structureOf(files: Record<string, string>): StructureSection {
  const root = createTempProject({
    'src/globals.d.ts': 'declare const http: { get(u: string): any; delete(u: string): any }; declare function guarded<T>(p: string, f: T): T;',
    'src/limits.ts': 'export const limits = { max: 5 };',
    'src/orders.ts': SERVICE,
    'src/index.ts': "export * from './orders';",
    ...files,
  });
  cleanups.push(root);
  const { structure } = extract({ projectRoot: root });
  assert.ok(structure);
  return structure;
}

const usesFrom = (s: StructureSection, from: string): string[] => s.uses.filter((u) => u.from === from).map((u) => u.to);

test('functions, types and values are declared with their kind, methods behind their owner', () => {
  const s = structureOf({});
  const kinds = Object.fromEntries(s.declarations.filter((d) => d.file === 'src/orders.ts').map((d) => [d.fqn.split('#')[1], d.kind]));
  assert.deepEqual(kinds, {
    Order: 'type',
    OrderId: 'type',
    OrderState: 'type',
    OrderClient: 'type',
    'OrderClient.save': 'function',
    'OrderClient.send': 'function',
    NOTE_MIN: 'value',
    secret: 'value',
    url: 'function',
    getOrder: 'function',
    deleteOrder: 'function',
    orderApi: 'value',
    'orderApi.archive': 'function',
    'orderApi.touch': 'function',
    orderClient: 'value',
  });
  const byFqn = new Map(s.declarations.map((d) => [d.fqn, d]));
  assert.equal(byFqn.get('src/orders.ts#getOrder')!.exported, true);
  assert.equal(byFqn.get('src/orders.ts#secret')!.exported, false);
  assert.equal(byFqn.get('src/orders.ts#OrderClient.save')!.name, 'save');
  // The span is the declaration: what a reader prints.
  const { spanStart, spanEnd } = byFqn.get('src/orders.ts#getOrder')!;
  assert.match(SERVICE.slice(spanStart, spanEnd), /^export function getOrder[\s\S]*\}$/);
});

test('a use comes from the innermost declaration, through barrels, renames and wrappers', () => {
  const s = structureOf({
    'src/useOrder.ts': "import { getOrder as load, type Order } from './index';\nexport function useOrder(id: number): Order { return load(id); }",
    'src/page.ts': "import * as orders from './index';\nexport const open = () => orders.deleteOrder(1);\norders.getOrder(2);",
  });
  assert.deepEqual(usesFrom(s, 'src/useOrder.ts#useOrder'), ['src/orders.ts#Order', 'src/orders.ts#getOrder']);
  assert.deepEqual(usesFrom(s, 'src/page.ts#open'), ['src/orders.ts#deleteOrder']);
  assert.deepEqual(usesFrom(s, 'src/page.ts'), ['src/orders.ts#getOrder'], 'outside any declaration the module is the user');
  assert.deepEqual(usesFrom(s, 'src/orders.ts#deleteOrder'), ['src/orders.ts#OrderId', 'src/orders.ts#url']);
  assert.ok(!s.uses.some((u) => u.from === 'src/index.ts'), 'a re-export uses nothing');
});

test('a member of an object or a class is found through the value that holds it', () => {
  const s = structureOf({
    'src/a.ts': "import { orderApi, orderClient } from './orders';\nexport const run = () => { orderApi.getOrder(1); orderApi.remove(1); orderApi.archive(1); orderClient.save({ id: 1 }); };",
  });
  assert.deepEqual(usesFrom(s, 'src/a.ts#run'), [
    'src/orders.ts#OrderClient.save',
    'src/orders.ts#deleteOrder',
    'src/orders.ts#getOrder',
    'src/orders.ts#orderApi',
    'src/orders.ts#orderApi.archive',
    'src/orders.ts#orderClient',
  ]);
  assert.ok(usesFrom(s, 'src/orders.ts#OrderClient.save').includes('src/orders.ts#OrderClient.send'), 'through this');
});

test('naming an object to reach a function of it is told apart from using the object', () => {
  const s = structureOf({
    'src/a.ts': "import { orderApi } from './orders';\nexport const one = () => orderApi.archive(1);\nexport const both = () => { orderApi.archive(1); return Object.keys(orderApi); };\nexport const dynamic = (k: 'touch') => orderApi[k](1);",
    'src/again.ts': "import { orderApi } from './orders';\nexport { orderApi };\nexport default orderApi;",
  });
  const held = new Map(s.uses.filter((u) => u.to === 'src/orders.ts#orderApi').map((u) => [u.from.split('#')[1], u.memberOnly ?? false]));
  assert.deepEqual([...held], [['both', false], ['dynamic', false], ['one', true]], 'and handing it on, also as the default export, uses nothing');
});

test('a module loaded on demand is followed like an import', () => {
  const s = structureOf({
    'src/lazy.ts': "export async function later() { const { orderApi, deleteOrder: del } = await import('./orders'); await orderApi.archive(1); return del(1); }",
  });
  assert.deepEqual(usesFrom(s, 'src/lazy.ts#later'), ['src/orders.ts#deleteOrder', 'src/orders.ts#orderApi', 'src/orders.ts#orderApi.archive']);
});

test('a module loaded through a helper, or several at once, is followed too', () => {
  const s = structureOf({
    'src/helper.ts': [
      "const load = () => import('./orders');",
      "async function loadWith(flag: boolean) { return flag ? import('./orders') : load(); }",
      'export async function one() { const { getOrder } = await load(); return getOrder(1); }',
      'export async function two() { const { deleteOrder: del } = await loadWith(true); return del(1); }',
      "export async function many() { const [{ orderApi }, { other }] = await Promise.all([import('./orders'), import('./other')]); return [orderApi.archive(1), other]; }",
      'export async function held() { const orders = await load(); const { NOTE_MIN } = orders; return NOTE_MIN; }',
      "export async function whole() { const orders = await import('./orders'); return orders.getOrder(1); }",
    ].join('\n'),
    'src/other.ts': 'export const other = 1;',
  });
  assert.deepEqual(usesFrom(s, 'src/helper.ts#one').filter((u) => u.startsWith('src/orders')), ['src/orders.ts#getOrder']);
  assert.deepEqual(usesFrom(s, 'src/helper.ts#two').filter((u) => u.startsWith('src/orders')), ['src/orders.ts#deleteOrder']);
  assert.deepEqual(usesFrom(s, 'src/helper.ts#many'), ['src/orders.ts#orderApi', 'src/orders.ts#orderApi.archive', 'src/other.ts#other']);
  assert.deepEqual(usesFrom(s, 'src/helper.ts#held').filter((u) => u.startsWith('src/orders')), ['src/orders.ts#NOTE_MIN']);
  assert.deepEqual(usesFrom(s, 'src/helper.ts#whole'), ['src/orders.ts#getOrder']);
});

test('a name taken out of an ordinary object is not a use of an export', () => {
  const s = structureOf({
    'src/plain.ts': "const make = () => ({ getOrder: () => 1 });\nexport async function plain() { const { getOrder } = await Promise.resolve(make()); return getOrder(); }",
  });
  assert.deepEqual(usesFrom(s, 'src/plain.ts#plain').filter((u) => u.startsWith('src/orders')), []);
});

test('a local variable or a property of the same name is not a use', () => {
  const s = structureOf({
    'src/b.ts': "import { getOrder } from './orders';\nexport function shadow(getOrder: () => void) { getOrder(); }\nexport const labels = { getOrder: 'x' };\nexport const keep = getOrder;",
  });
  assert.deepEqual(usesFrom(s, 'src/b.ts#shadow'), []);
  assert.deepEqual(usesFrom(s, 'src/b.ts#labels'), []);
  assert.deepEqual(usesFrom(s, 'src/b.ts#keep'), ['src/orders.ts#getOrder']);
});

test('JSX tags and hook calls keep their own edges; a component handed over is a use', () => {
  const s = structureOf({
    'src/Row.tsx': "import { getOrder } from './orders';\nexport function Row() { getOrder(1); return <b />; }",
    'src/useRow.ts': 'export function useRow() { return 1; }',
    'src/Table.tsx': "import { Row } from './Row';\nimport { useRow } from './useRow';\nexport function Table() { useRow(); return <Row />; }\nexport const columns = { cell: Row };",
  });
  assert.deepEqual(usesFrom(s, 'src/Row.tsx#Row'), ['src/orders.ts#getOrder']);
  assert.deepEqual(usesFrom(s, 'src/Table.tsx#Table'), []);
  assert.deepEqual(usesFrom(s, 'src/Table.tsx#columns'), ['src/Row.tsx#Row']);
  assert.ok(!s.declarations.some((d) => d.name === 'Row' || d.name === 'useRow'), 'a component or hook is declared once, as such');
});

test('a component loader is no function of its own', () => {
  const s = structureOf({
    'src/Page.tsx': 'export default function Page() { return <b />; }',
    'src/routes.tsx': "declare function lazy<T>(f: () => Promise<T>): any;\nconst Page = lazy(() => import('./Page'));\nexport function App() { return <Page />; }",
  });
  assert.ok(!s.declarations.some((d) => d.fqn === 'src/routes.tsx#Page'));
});

const FILES_HOOK = `
import { useCallback, useEffect, useMemo, useState } from 'react';
import { getOrder, deleteOrder, orderApi } from './orders';
interface Files { show: (id: number) => void; remove: (id: number) => void; both: () => void; busy: boolean }
export function useFiles(): Files {
  const [busy] = useState(false);
  const show = useCallback((id: number) => { getOrder(id); }, []);
  const remove = (id: number) => { deleteOrder(id); };
  function both() { show(1); remove(1); }
  useEffect(() => { orderApi.archive(1); }, [show]);
  return { show, remove, both, busy };
}
`;
const REACT = "declare module 'react' { export function useCallback<T>(f: T, d: unknown[]): T; export function useMemo<T>(f: () => T, d: unknown[]): T; export function useEffect(f: () => void, d: unknown[]): void; export function useState<T>(v: T): [T, (v: T) => void] }";

test('0.8.0: a function that a hook returns is a declaration of its own, used by who takes it', () => {
  const s = structureOf({
    'src/react.d.ts': REACT,
    'src/useFiles.ts': FILES_HOOK,
    'src/taker.ts': "import { useFiles } from './useFiles'; export function useShow() { const { show: open, busy } = useFiles(); return busy ? null : open; }",
    'src/member.ts': "import { useFiles } from './useFiles'; export function useRemove() { const files = useFiles(); files.remove(2); }",
    'src/direct.ts': "import { useFiles } from './useFiles'; export function useDirect() { useFiles().remove(3); }",
    'src/whole.ts': "import { useFiles } from './useFiles'; export function useWhole() { const files = useFiles(); return files; }",
    'src/rest.ts': "import { useFiles } from './useFiles'; export function useRest() { const { busy, ...others } = useFiles(); return others; }",
    'src/none.ts': "import { useFiles } from './useFiles'; export function useBusy() { const { busy } = useFiles(); return busy; }",
  });
  const members = ['both', 'remove', 'show'].map((name) => `src/useFiles.ts#useFiles.${name}`);
  assert.deepEqual(s.declarations.filter((d) => d.fqn.startsWith('src/useFiles.ts#useFiles')).map((d) => [d.fqn, d.kind]), members.map((fqn) => [fqn, 'function']));

  // What each function does is its own, what the hook does by itself is the hook's.
  assert.deepEqual(usesFrom(s, members[2]!), ['src/orders.ts#getOrder']);
  assert.deepEqual(usesFrom(s, members[1]!), ['src/orders.ts#deleteOrder']);
  assert.deepEqual(usesFrom(s, members[0]!), [members[1], members[2]]);
  assert.deepEqual(usesFrom(s, 'src/useFiles.ts#useFiles').filter((to) => !to.endsWith('#Files')), ['src/orders.ts#orderApi', 'src/orders.ts#orderApi.archive']);

  assert.deepEqual(usesFrom(s, 'src/taker.ts#useShow'), [members[2]]);
  assert.deepEqual(usesFrom(s, 'src/member.ts#useRemove'), [members[1]]);
  assert.deepEqual(usesFrom(s, 'src/direct.ts#useDirect'), [members[1]]);
  assert.deepEqual(usesFrom(s, 'src/whole.ts#useWhole'), members);
  assert.deepEqual(usesFrom(s, 'src/rest.ts#useRest'), members);
  assert.deepEqual(usesFrom(s, 'src/none.ts#useBusy'), []);
});

test('0.8.0: a hook that returns its functions through useMemo or a const is read too, another shape is left whole', () => {
  const s = structureOf({
    'src/react.d.ts': REACT,
    'src/useMemoed.ts': `
      import { useMemo } from 'react';
      import { getOrder } from './orders';
      export const useMemoed = () => { const show = () => getOrder(1); return useMemo(() => ({ show }), [show]); };
      export const useConst = () => { const api = { show: () => getOrder(1) }; return api; };
      export const usePair = () => { const show = () => getOrder(1); return [show]; };
      export const useQueried = () => { const order = run(() => getOrder(1)); return { order }; };
      declare function run<T>(f: () => T): T;
    `,
  });
  const at = 'src/useMemoed.ts#';
  assert.deepEqual(usesFrom(s, `${at}useMemoed.show`), ['src/orders.ts#getOrder']);
  assert.deepEqual(usesFrom(s, `${at}useMemoed`), []);
  assert.deepEqual(usesFrom(s, `${at}useConst.show`), ['src/orders.ts#getOrder']);
  assert.deepEqual(usesFrom(s, `${at}usePair`), ['src/orders.ts#getOrder']);
  // Whatever `run` does with the function, it does when the hook runs: that is the hook's own call.
  assert.deepEqual(usesFrom(s, `${at}useQueried`), ['src/orders.ts#getOrder', `${at}run`]);
});

test('a function, a component and a hook used several times in one place keep every place', () => {
  const page = `
import { getOrder } from './orders';
import { useOrders } from './useOrders';
const Row = () => <i />;
export function Page() {
  const first = getOrder(1);
  useOrders();
  const second = getOrder(2); getOrder(3);
  useOrders();
  return <div><Row /><Row />
    <Row /></div>;
}
`;
  const s = structureOf({ 'src/useOrders.ts': 'export function useOrders() { return 1; }', 'src/Page.tsx': page });
  const written = (at: number[], name: string): void => {
    for (const start of at) {
      assert.ok(page.slice(start).startsWith(name), page.slice(start, start + 20));
    }
  };
  const places = (e: { spanStart: number; moreSpanStarts?: number[] }): number[] => [e.spanStart, ...(e.moreSpanStarts ?? [])];

  const use = s.uses.find((u) => u.from === 'src/Page.tsx#Page' && u.to === 'src/orders.ts#getOrder')!;
  assert.equal(places(use).length, 3);
  assert.equal(use.line, 6);
  written(places(use), 'getOrder(');
  assert.deepEqual(places(use), [...places(use)].sort((a, b) => a - b));

  const hook = s.edges.find((e) => e.kind === 'usesHook' && e.from === 'src/Page.tsx#Page')!;
  assert.equal(places(hook).length, 2);
  const renders = s.edges.find((e) => e.kind === 'renders' && e.to === 'src/Page.tsx#Row')!;
  assert.equal(places(renders).length, 3);
  assert.equal(s.uses.find((u) => u.to === 'src/limits.ts#limits' && u.from.endsWith('.touch'))!.moreSpanStarts, undefined);
});
