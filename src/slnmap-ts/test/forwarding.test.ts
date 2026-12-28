import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { extract } from '../src/index.js';
import { createTempProject, removeTempProject } from './helpers.js';

/** A URL that reaches the HTTP call through a function's parameter (forwarding.ts). */

const roots: string[] = [];
after(() => roots.forEach(removeTempProject));

const CLIENT = `
import axios from 'axios';
const apiClient = axios.create({ baseURL: '/api/proxy' });
export default apiClient;
`;

/** `file:line VERB template`, or `file:line VERB ?` for a call that stays unresolved. */
function sites(files: Record<string, string>): string[] {
  const root = createTempProject({ 'src/client.ts': CLIENT, ...files });
  roots.push(root);
  return extract({ projectRoot: root }).callSites.map((site) =>
    `${site.file.replace('src/', '')}:${site.line} ${site.verb} ${site.kind === 'FrontendCallSite' ? site.template : '?'}`);
}

const DOWNLOAD = `import api from './client';
export async function download(url: string, name: string) {
  const response = await api.get(url, { responseType: 'blob' });
  if (!response) throw new Error(name);
}`;

test('each caller of a helper is a call site, and the call inside the helper is not', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': DOWNLOAD,
      'src/b.ts': `import { download } from './a';
import { download as get } from './a';
export const file = (id: number) => download(\`/Orders/\${id}/file\`, 'x');
export const logo = () => get('/Logo', 'x');`,
    }),
    ['b.ts:3 GET /Orders/{*}/file', 'b.ts:4 GET /Logo'],
  );
});

test('a caller whose URL is a runtime value is unresolved where it is called', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': DOWNLOAD,
      'src/b.ts': `import { download } from './a';
export const logo = () => download('/Logo', 'x');
export const any = (file: { url: string }) => download(file.url, 'x');`,
    }),
    ['b.ts:2 GET /Logo', 'b.ts:3 GET ?'],
  );
});

test('a helper nobody calls, or only with runtime values, stays one unresolved call', () => {
  assert.deepEqual(sites({ 'src/a.ts': DOWNLOAD }), ['a.ts:3 GET ?']);
  assert.deepEqual(
    sites({ 'src/a.ts': DOWNLOAD, 'src/b.ts': `import { download } from './a';\nexport const any = (file: { url: string }) => download(file.url, 'x');` }),
    ['a.ts:3 GET ?'],
  );
});

test('a helper that is also passed around keeps its own unresolved record: it has callers nobody can list', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': DOWNLOAD,
      'src/b.ts': `import { download } from './a';
export const logo = () => download('/Logo', 'x');
export const actions = { onClick: download };`,
    }),
    ['a.ts:3 GET ?', 'b.ts:2 GET /Logo'],
  );
});

test('an id is not a URL: a function that builds its own path stays one call site', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
export const order = (id: number) => api.get(\`/Orders/\${id}\`);
export const first = () => order(1);`,
    }),
    ['a.ts:2 GET /Orders/{*}'],
  );
});

test('helpers that hand the URL on are followed to the first call that names it, defaults included', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
async function run(url: string, open: boolean) {
  const first = open ? await api.get(url) : undefined;
  return first ?? api.get(url, { params: { open } });
}
export const files = {
  async fromUrl(url: string) { return run(url, true); },
  async policy(id: number) { return run(\`/Policies/\${id}/file\`, false); },
};
export async function vendors(search: string, endpoint = '/Vendors') {
  const found = await api.get(endpoint, { params: { search } });
  return found.data;
}`,
      'src/b.ts': `import { files, vendors } from './a';
export const logo = () => files.fromUrl('/Logo');
export const all = () => vendors('x');
export const risky = () => vendors('x', '/Risks/vendors');`,
    }),
    ['a.ts:8 GET /Policies/{*}/file', 'b.ts:2 GET /Logo', 'b.ts:3 GET /Vendors', 'b.ts:4 GET /Risks/vendors'],
  );
});

test('a fetch helper: the caller decides the verb, and a constant condition the path', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `const ROOT = String(Date.now());
export async function backend(path: string, init?: RequestInit) {
  const url = \`\${ROOT}\${path.startsWith('/') ? path : \`/\${path}\`}\`;
  return fetch(url, { ...init, headers: { a: 'b' } });
}
export const me = () => backend('/me');
export const login = () => backend('login', { method: 'post' });
export const any = (init: RequestInit) => backend('/any', init);`,
    }),
    ['a.ts:6 GET {*}/me', 'a.ts:7 POST {*}/login', 'a.ts:8 UNKNOWN {*}/any'],
  );
});

test('a URL passed in an object, and a hook that may get none', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
export function save({ url, name = 'x' }: { url: string; name?: string }) {
  void name;
  return api.get(url);
}
export function useBlob(url: string | null) {
  const load = () => { if (url) void api.get(url); };
  return load;
}
export const one = () => save({ url: '/One' });
export const blob = (on: boolean) => useBlob(on ? '/Blob' : null);`,
    }),
    ['a.ts:10 GET /One', 'a.ts:11 GET /Blob'],
  );
});

test('a helper that calls itself ends', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
export async function retry(url: string, left: number): Promise<unknown> {
  if (left === 0) return api.get(url);
  return retry(url, left - 1);
}
export const logo = () => retry('/Logo', 3);`,
    }),
    ['a.ts:6 GET /Logo'],
  );
});

test('a private URL builder with a const and a choice the caller settles', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
export class Imports {
  private url(id: number, action: 'preview' | 'import'): string {
    const base = \`/Orders/\${id}/import\`;

    return action === 'import' ? base : \`\${base}/\${action}\`;
  }
  preview(id: number) { return api.post(this.url(id, 'preview')); }
  import(id: number) { return api.post(this.url(id, 'import')); }
}`,
    }),
    ['a.ts:8 POST /Orders/{*}/import/preview', 'a.ts:9 POST /Orders/{*}/import'],
  );
});

test('the verb of a plain fetch: options that may hold a method are not called a GET', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `declare function auth(): { headers: Record<string, string> };
const METHOD = 'PUT';
export const a = (on: boolean) => fetch('/a', { method: 'POST', ...(on ? { body: 'x' } : {}) });
export const b = () => fetch('/b', { ...auth() });
export const c = (init: RequestInit) => fetch('/c', init);
export const d = (method: string) => fetch('/d', { method });
export const e = () => fetch('/e', { method: METHOD });
export const f = () => fetch('/f');`,
    }),
    ['a.ts:3 POST /a', 'a.ts:4 GET /b', 'a.ts:5 UNKNOWN /c', 'a.ts:6 UNKNOWN /d', 'a.ts:7 PUT /e', 'a.ts:8 GET /f'],
  );
});

test('a hand-written client over fetch: verb, optional query string and base URL', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `type Options = { method?: string; body?: unknown; params?: Record<string, string> };
function withParams(url: string, params?: Options['params']): string {
  if (!params) return url;
  const query = new URLSearchParams(params).toString();
  return \`\${url}?\${query}\`;
}
const env = { API_URL: String(Date.now()) };
async function send<T>(url: string, options: Options = {}): Promise<T> {
  const { method = 'GET', body, params } = options;
  const full = withParams(\`\${env.API_URL}\${url}\`, params);
  const response = await fetch(full, { method, body: JSON.stringify(body) });
  return response.json();
}
export const api = {
  get<T>(url: string, options?: Options): Promise<T> { return send<T>(url, { ...options, method: 'GET' }); },
  post<T>(url: string, body?: unknown, options?: Options): Promise<T> { return send<T>(url, { ...options, method: 'POST', body }); },
};
export const ping = () => send('/ping');`,
      'src/b.ts': `import { api } from './a';
export const all = () => api.get('/Orders', { params: { page: '1' } });
export const add = (id: number) => api.post(\`/Orders/\${id}/lines\`, {});`,
    }),
    ['a.ts:18 GET {*}/ping?{*}', 'b.ts:2 GET {*}/Orders?{*}', 'b.ts:3 POST {*}/Orders/{*}/lines?{*}'],
  );
});

test('a helper that changes the URL it got is not followed', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
export async function load(url: string) {
  if (!url.startsWith('/v2')) url = '/v2' + url;
  return api.get(url);
}
export const logo = () => load('/Logo');`,
    }),
    ['a.ts:4 GET ?'],
  );
});

test('the axios forms with a config object, direct and in an upload helper', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import axios from 'axios';
import api from './client';
type Config = { timeout?: number };
export async function upload(method: 'post' | 'put', url: string, data: FormData, config?: Config) {
  const response = await api.request({ method, url, data, ...config });
  return response.data;
}
export const one = (form: FormData) => upload('put', '/Files/one', form);
export const two = (id: number, form: FormData) => upload('post', \`/Files/\${id}\`, form);
export const three = () => api.request({ url: '/three', method: 'delete' });
export const four = () => api({ url: '/four' });
export const five = () => api('/five', { method: 'patch' });
export const again = (request: { url: string; method: string }) => api(request);
export const plain = () => axios.get('/plain');
export const raw = () => axios({ method: 'post', url: '/raw' });`,
    }),
    [
      'a.ts:8 PUT /Files/one', 'a.ts:9 POST /Files/{*}', 'a.ts:10 DELETE /three', 'a.ts:11 GET /four', 'a.ts:12 PATCH /five',
      'a.ts:13 UNKNOWN ?', 'a.ts:14 GET /plain', 'a.ts:15 POST /raw',
    ],
  );
});

test('an object is handed on by its shorthand properties too', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
const send = ({ url }: { url: string }) => { void api.get(url); };
const pass = (url: string) => { send({ url }); };
export const logo = () => pass('/Logo');`,
    }),
    ['a.ts:4 GET /Logo'],
  );
});

test('a helper that a hook or a class hands out through an interface', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
declare function useCallback<T>(fn: T, deps: unknown[]): T;
export interface Downloads { busy: boolean; download: (url: string) => Promise<void>; }
export function useDownloads(): Downloads {
  const download = useCallback(async (url: string) => { await api.get(url); }, []);
  return { busy: false, download };
}
export interface Sender { send(url: string): void; }
export class HttpSender implements Sender {
  send(url: string) { void api.post(url); }
}`,
      'src/b.ts': `import { useDownloads, type Sender } from './a';
export function Page(sender: Sender) {
  const { download } = useDownloads();
  sender.send('/Orders/export');
  return () => download('/Orders/file');
}`,
    }),
    ['b.ts:4 POST /Orders/export', 'b.ts:5 GET /Orders/file'],
  );
});

test('a public URL builder is read unless a class in the project extends its class', () => {
  const files = {
    'src/a.ts': `import api from './client';
export class Orders { fileUrl(id: number): string { return \`/Orders/\${id}/file\`; } }
const orders = new Orders();
export const file = (id: number) => api.get(orders.fileUrl(id));`,
  };
  assert.deepEqual(sites(files), ['a.ts:4 GET /Orders/{*}/file']);
  assert.deepEqual(
    sites({ ...files, 'src/b.ts': `import { Orders } from './a';\nexport class Archived extends Orders { fileUrl(id: number) { return \`/Archive/\${id}\`; } }` }),
    ['a.ts:4 GET ?'],
  );
});

/* ------------------------------------------------------ the beginning of the URL (0.7.0) */

const FACTORY = `import api from './client';
export function createCalls<T>(base: string) {
  return {
    async list() { return api.get<T[]>(\`\${base}/items\`); },
    async one(id: number) { return api.get<T>(\`\${base}/items/\${id}\`); },
    async add(body: T) { return api.post(\`\${base}/items\`, body); },
  };
}
export function createService<T>(base: string) {
  return { ...createCalls<T>(base), async sync(id: number) { await api.post(\`\${base}/items/\${id}/sync\`); } };
}
export type Service = ReturnType<typeof createService>;`;

test('a factory that gets the beginning of its URLs: each call of it is every call of the service', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': FACTORY,
      'src/b.ts': `import { createService } from './a';
const BASE = '/Orders';
export const orders = { ...createService<number>(BASE), extra: 1 };`,
      'src/c.ts': `import { createCalls } from './a';
export const carts = createCalls<string>('/Carts');`,
    }),
    [
      'b.ts:3 GET /Orders/items', 'b.ts:3 POST /Orders/items', 'b.ts:3 GET /Orders/items/{*}', 'b.ts:3 POST /Orders/items/{*}/sync',
      'c.ts:2 GET /Carts/items', 'c.ts:2 POST /Carts/items', 'c.ts:2 GET /Carts/items/{*}',
    ],
  );
});

test('what a factory makes is marked, what a helper sends is not', () => {
  const root = createTempProject({
    'src/client.ts': CLIENT,
    'src/a.ts': FACTORY,
    'src/b.ts': `import { createService } from './a';
import { download } from './c';
export const orders = createService<number>('/Orders');
export const logo = () => download('/Logo', 'x');`,
    'src/c.ts': DOWNLOAD,
  });
  roots.push(root);
  const made = extract({ projectRoot: root }).callSites.map((s) => (s.kind === 'FrontendCallSite' ? `${s.template} ${s.fromFactory ?? false}` : '?'));
  assert.deepEqual(made, ['/Orders/items true', '/Orders/items true', '/Orders/items/{*} true', '/Orders/items/{*}/sync true', '/Logo false']);
});

test('a caller that has no constant for the beginning keeps the hole, where it is called', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
export const check = (route: string) => api.post(\`\${route}/check\`);`,
      'src/b.ts': `import { check } from './a';
export const orders = () => check('/Orders/import');
export const any = (page: { route: string }) => check(page.route);`,
    }),
    ['b.ts:2 POST /Orders/import/check', 'b.ts:3 POST {*}/check'],
  );
});

test('a beginning nobody names stays one call site, as written', () => {
  const helper = `import api from './client';
export const check = (route: string) => api.post(\`\${route}/check\`);`;
  assert.deepEqual(sites({ 'src/a.ts': helper }), ['a.ts:2 POST {*}/check']);
  assert.deepEqual(
    sites({ 'src/a.ts': helper, 'src/b.ts': `import { check } from './a';\nexport const any = (page: { route: string }) => check(page.route);` }),
    ['a.ts:2 POST {*}/check'],
  );
});

test('a factory that is also passed around keeps the record at the HTTP call', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
export const make = (base: string) => ({ list: () => api.get(\`\${base}/items\`) });`,
      'src/b.ts': `import { make } from './a';
export const orders = make('/Orders');
export const makers = [make];`,
    }),
    ['a.ts:2 GET {*}/items', 'b.ts:2 GET /Orders/items'],
  );
});

test('a beginning looked up in a constant table is every value of the table', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': `import api from './client';
type Source = 'azure' | 'gcp';
const BASE_OF: Record<Source, string> = { azure: '/Azure', gcp: '/Gcp' };
export const options = (source: Source) => api.get(\`\${BASE_OF[source]}/options\`);
const FROM: Record<string, string> = { a: '/A', b: location.pathname };
export const other = (key: string) => api.get(\`\${FROM[key]}/options\`);`,
    }),
    ['a.ts:4 GET /Azure/options', 'a.ts:4 GET /Gcp/options', 'a.ts:6 GET {*}/options'],
  );
});

test('a URL that a helper gets with an open beginning is followed on to who names it', () => {
  assert.deepEqual(
    sites({
      'src/a.ts': DOWNLOAD,
      'src/b.ts': `import { download } from './a';
export const file = (base: string, id: number) => download(\`\${base}/\${id}/file\`, 'x');
export const order = () => file('/Orders', 1);`,
    }),
    ['b.ts:3 GET /Orders/1/file'],
  );
});
