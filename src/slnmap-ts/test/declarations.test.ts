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
