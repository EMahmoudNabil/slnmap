import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { extract } from '../src/index.js';
import { createTempProject, removeTempProject } from './helpers.js';

/**
 * The constant-folding matrix — investigation §Q3.2. Each row is the spike's own real case,
 * exercised end-to-end through the public `extract()` entry point against a real ts.Program.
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

const AXIOS_CLIENT = `
import axios from 'axios';
const apiClient = axios.create({ baseURL: '/api/proxy' });
export default apiClient;
`;

test('row 1: literal string argument resolves at resolutionTier "literal"', () => {
  const root = project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/call.ts': `
      import apiClient from './apiClient';
      export function call() { return apiClient.get('/Sellers'); }
    `,
  });

  const artifact = extract({ projectRoot: root });
  assert.equal(artifact.callSites.length, 1);
  const site = artifact.callSites[0]!;
  assert.equal(site.kind, 'FrontendCallSite');
  assert.equal((site as { template: string }).template, '/Sellers');
  assert.equal((site as { resolutionTier: string }).resolutionTier, 'literal');
});

test('row 2: const identifier referenced at the call site resolves at "const-resolved"', () => {
  const root = project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/call.ts': `
      import apiClient from './apiClient';
      const SELLERS = '/Sellers';
      export function call() { return apiClient.get(SELLERS); }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const site = artifact.callSites[0]!;
  assert.equal(site.kind, 'FrontendCallSite');
  assert.equal((site as { template: string }).template, '/Sellers');
  assert.equal((site as { resolutionTier: string }).resolutionTier, 'const-resolved');
});

test('row 3: property access into a literal-typed const object (API_ROUTES-style) folds', () => {
  const root = project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/routes.ts': `
      export const API_ROUTES = { pickerTasksSummary: '/PickerTasks/assigned-picks-with-summary' };
    `,
    'src/call.ts': `
      import apiClient from './apiClient';
      import { API_ROUTES } from './routes';
      export function call() { return apiClient.get(API_ROUTES.pickerTasksSummary); }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const site = artifact.callSites[0]!;
  assert.equal(site.kind, 'FrontendCallSite');
  assert.equal((site as { template: string }).template, '/PickerTasks/assigned-picks-with-summary');
  assert.equal((site as { resolutionTier: string }).resolutionTier, 'const-resolved');
});

test('row 4: const-through-barrel (default->named rename) folds through the re-export chain', () => {
  const root = project({
    'src/services/apiClient.ts': AXIOS_CLIENT,
    'src/services/stockCountsService.ts': `
      import apiClient from './apiClient';
      const WAREHOUSES = '/Warehouses';
      export const stockCountsService = { getWarehouses: () => apiClient.get(WAREHOUSES) };
    `,
    'src/services/index.ts': `
      export { default as apiClient } from './apiClient';
      export { stockCountsService } from './stockCountsService';
    `,
    'src/call.ts': `
      import { stockCountsService } from './services';
      export function call() { return stockCountsService.getWarehouses(); }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const site = artifact.callSites[0]!;
  assert.equal(site.kind, 'FrontendCallSite');
  assert.equal((site as { template: string }).template, '/Warehouses');
});

test('row 5: template literal with every hole resolved folds at "template-folded"', () => {
  const root = project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/call.ts': `
      import apiClient from './apiClient';
      const BASE = '/Sellers';
      const ID = '42';
      export function call() { return apiClient.get(\`\${BASE}/\${ID}/notes\`); }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const site = artifact.callSites[0]!;
  assert.equal(site.kind, 'FrontendCallSite');
  assert.equal((site as { template: string }).template, '/Sellers/42/notes');
  assert.equal((site as { resolutionTier: string }).resolutionTier, 'template-folded');
});

test('row 6: template literal with a genuinely runtime hole folds to an anonymous {*} token', () => {
  const root = project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/call.ts': `
      import apiClient from './apiClient';
      const moduleMap: Record<string, string> = { pickup: 'pickups' };
      export function call(taskModule: string, taskId: string) {
        const resolvedModule = moduleMap[taskModule] || taskModule;
        return apiClient.post(\`/OrderQueue/\${resolvedModule}/\${taskId}/reminder\`, {});
      }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const site = artifact.callSites[0]!;
  assert.equal(site.kind, 'FrontendCallSite');
  assert.equal((site as { template: string }).template, '/OrderQueue/{*}/{*}/reminder');
  assert.equal((site as { resolutionTier: string }).resolutionTier, 'template-param-holes');
});

test('v0.15.0: an optional-query-string hole becomes ?{*}, leaving the path intact', () => {
  // Seen in a production frontend: was the orphan '/Promotions/{*}/linked-carts{*}'.
  const root = project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/call.ts': `
      import apiClient from './apiClient';
      export function linkedCarts(id: number, search?: string) {
        const qs = new URLSearchParams();
        if (search) qs.set('search', search);
        const query = qs.toString();
        return apiClient.get(\`/Promotions/\${id}/linked-carts\${query ? \`?\${query}\` : ''}\`);
      }
      export function sellers(filter?: string) {
        return apiClient.get(\`/Sellers\${filter ? '?filter=' + filter : ''}\`);
      }
      export function items(qs: string) {
        const query = qs ? \`?\${qs}\` : '';
        return apiClient.get(\`/Items\${query}\`);
      }
      export function orders(qs: string) {
        return apiClient.get(\`/Orders\${qs && '?' + qs}\`);
      }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const templates = artifact.callSites.map((c) => (c as { template: string }).template).sort();
  assert.deepEqual(templates, ['/Items?{*}', '/Orders?{*}', '/Promotions/{*}/linked-carts?{*}', '/Sellers?{*}']);
  for (const site of artifact.callSites) {
    assert.equal((site as { resolutionTier: string }).resolutionTier, 'template-param-holes');
  }
});

test('v0.15.0: a hole that is not query-shaped stays an honest {*} segment', () => {
  const root = project({
    'src/apiClient.ts': AXIOS_CLIENT,
    'src/call.ts': `
      import apiClient from './apiClient';
      export function a(suffix: string) { return apiClient.get(\`/Sellers\${suffix}\`); }
      export function b(flag: boolean, id: string) { return apiClient.get(\`/Sellers\${flag ? '/' + id : ''}\`); }
      function build(id: string) { return '?x=' + id; }
      export function c(id: string) { return apiClient.get(\`/Sellers\${build(id)}\`); }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const templates = artifact.callSites.map((c) => (c as { template: string }).template).sort();
  assert.deepEqual(templates, ['/Sellers{*}', '/Sellers{*}', '/Sellers{*}']);
});

test('5 distinct import spellings of the same axios instance all resolve to one identity', () => {
  const root = project({
    'src/shared/services/apiClient.ts': AXIOS_CLIENT,
    'src/shared/services/index.ts': `export { default as apiClient } from './apiClient';`,
    'src/callA.ts': `
      import { apiClient } from '@/shared/services';
      export function a() { return apiClient.get('/A'); }
    `,
    'src/callB.ts': `
      import { apiClient } from './shared/services';
      export function b() { return apiClient.get('/B'); }
    `,
    'src/callC.ts': `
      import { apiClient } from './shared/services/index';
      export function c() { return apiClient.get('/C'); }
    `,
    'src/nested/callD.ts': `
      import apiClient from '../shared/services/apiClient';
      export function d() { return apiClient.get('/D'); }
    `,
    'src/nested/deeper/callE.ts': `
      import { apiClient } from '../../shared/services';
      export function e() { return apiClient.get('/E'); }
    `,
  });

  const artifact = extract({ projectRoot: root });
  const resolved = artifact.callSites.filter((c) => c.kind === 'FrontendCallSite');
  assert.equal(resolved.length, 5, `all 5 import spellings should resolve; got: ${JSON.stringify(artifact.callSites, null, 2)}`);
  const templates = resolved.map((c) => (c as { template: string }).template).sort();
  assert.deepEqual(templates, ['/A', '/B', '/C', '/D', '/E']);
});

/** The one call site of a project whose `src/call.ts` is `body`, as "VERB template" or its category. */
function only(body: string, files: Record<string, string> = {}): string {
  const root = project({ 'src/apiClient.ts': AXIOS_CLIENT, 'src/call.ts': `import apiClient from './apiClient';\n${body}`, ...files });
  const sites = extract({ projectRoot: root }).callSites;
  assert.equal(sites.length, 1);
  const site = sites[0]! as { kind: string; template?: string; category?: string; verb: string };
  return site.kind === 'FrontendCallSite' ? `${site.verb} ${site.template}` : site.category!;
}

test('0.5.0: a URL held in a const template resolves like the template itself', () => {
  assert.equal(only('export function f(id: number) { const url = `/Orders/${id}/lines`; return apiClient.get(url); }'), 'GET /Orders/{*}/lines');
});

test('0.5.0: a mutable URL variable is still not trusted', () => {
  assert.equal(only('export function f(id: number) { let url = `/Orders/${id}`; url += "/x"; return apiClient.get(url); }'), 'non-constant-identifier');
});

test('0.5.0: a choice between one path with and without a query string is that path', () => {
  assert.equal(
    only('export function f(q: URLSearchParams) { const base = "/Orders"; const url = q.size ? `${base}?${q.toString()}` : base; return apiClient.get(url); }'),
    'GET /Orders?{*}',
  );
});

test('0.5.0: a choice between two paths stays unresolved', () => {
  assert.equal(only('export function f(a: boolean) { return apiClient.get(a ? "/Orders" : "/Carts"); }'), 'runtime-computed-segment');
});

test('0.5.0: a helper that only returns the URL is read, constant arguments included', () => {
  assert.equal(
    only('function url(id: number, action: string): string { return `/Orders/${id}/import/${action}`; }\nexport const f = (id: number) => apiClient.post(url(id, "preview"));'),
    'POST /Orders/{*}/import/preview',
  );
});

test('0.5.0: a private method is read, and a public one unless a subclass can override it', () => {
  const service = (modifier: string) =>
    `export class S { ${modifier} url(id: number) { return \`/Orders/\${id}\`; } load(id: number) { return apiClient.get(this.url(id)); } }`;
  assert.equal(only(service('private')), 'GET /Orders/{*}');
  assert.equal(only(service('')), 'GET /Orders/{*}');
  assert.equal(only(`${service('')}\nexport class T extends S {}`), 'runtime-computed-segment');
});

test('0.5.0: a helper that returns different paths is not read', () => {
  assert.equal(
    only('function url(id: number) { if (id > 1) { return "/a"; } return "/b"; }\nexport const f = (id: number) => apiClient.get(url(id));'),
    'runtime-computed-segment',
  );
});

test('0.5.0: a path helper inside a template keeps its path; a plain value stays one hole', () => {
  assert.equal(
    only('const orderPath = (id: number) => `/Orders/${encodeURIComponent(id)}/closure`;\nexport const f = (id: number) => apiClient.put(`${orderPath(id)}/withdraw`);'),
    'PUT /Orders/{*}/closure/withdraw',
  );
  assert.equal(
    only('export function f(a: number, b: number) { const key = `${a}-${b}`; return apiClient.get(`/Orders/${key}`); }'),
    'GET /Orders/{*}',
  );
});

test('0.5.0: a const imported from another file resolves', () => {
  assert.equal(
    only("import { ORDERS } from './routes';\nexport const f = () => apiClient.get(`${ORDERS}/open`);", { 'src/routes.ts': "export const ORDERS = '/Orders';" }),
    'GET /Orders/open',
  );
});

test('0.5.0: helpers that call each other end, unresolved', () => {
  assert.equal(
    only('const a = (id: number): string => b(id);\nconst b = (id: number): string => a(id);\nexport const f = (id: number) => apiClient.get(a(id));'),
    'runtime-computed-segment',
  );
});

test('0.5.0: a helper whose URL is all runtime values stays unresolved', () => {
  assert.equal(
    only('export function f(base: string, path: string) { const url = `${base}${path}`; return apiClient.get(url); }'),
    'runtime-computed-segment',
  );
});

const numberHolesOf = (files: Record<string, string>): Record<string, number[] | undefined> =>
  Object.fromEntries(
    extract({ projectRoot: project({ 'src/apiClient.ts': AXIOS_CLIENT, ...files }) }).callSites.map((c) =>
      c.kind === 'FrontendCallSite' ? [c.template, c.numberHoles] : [c.reason, undefined],
    ),
  );

test('0.8.0: a hole that holds a number is said to, by its place among the holes of the path', () => {
  const holes = numberHolesOf({
    'src/call.ts': `
      import apiClient from './apiClient';
      type Id = number;
      export const byNumber = (id: number) => apiClient.get(\`/a/\${id}\`);
      export const byAlias = (id: Id | undefined) => apiClient.get(\`/b/\${id}\`);
      export const byText = (id: string) => apiClient.get(\`/c/\${id}\`);
      export const byEither = (id: number | string) => apiClient.get(\`/d/\${id}\`);
      export const byAnything = (id: any) => apiClient.get(\`/e/\${id}\`);
      export const second = (kind: string, id: number, page: number) => apiClient.get(\`/f/\${kind}/\${id}?page=\${page}\`);
    `,
  });
  assert.deepEqual(holes, {
    '/a/{*}': [0],
    '/b/{*}': [0],
    '/c/{*}': undefined,
    '/d/{*}': undefined,
    '/e/{*}': undefined,
    '/f/{*}/{*}?page={*}': [1],
  });
});

test('0.8.0: a number stays one through a URL helper and through a function that is given the URL', () => {
  const holes = numberHolesOf({
    'src/call.ts': `
      import apiClient from './apiClient';
      const orderUrl = (id: number) => \`/Orders/\${id}\`;
      export const lines = (id: number) => apiClient.get(\`\${orderUrl(id)}/lines\`);
      const load = (url: string) => apiClient.get(url);
      export const items = (kind: string, id: number) => load(\`/Items/\${kind}/\${id}\`);
    `,
  });
  assert.deepEqual(holes, { '/Orders/{*}/lines': [0], '/Items/{*}/{*}': [1] });
});
