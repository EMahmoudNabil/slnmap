# Slnmap

*Slnmap (sln-map) — a semantic map of your .sln for AI coding agents.*

**Open source under the [MIT license](LICENSE).**

[![CI](https://github.com/EMahmoudNabil/slnmap/actions/workflows/ci.yml/badge.svg)](https://github.com/EMahmoudNabil/slnmap/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Slnmap.svg)](https://www.nuget.org/packages/Slnmap)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**Your AI agent can't refactor .NET code it can't see.** Ask an agent *"what breaks if I change this
interface?"* and it guesses from the files in its context — missing callers in other projects and
files it never opened. Slnmap gives the agent a precise, compiler-accurate map of your whole solution,
so it answers correctly: every caller, every implementation, across every project. Fewer broken
changes, no hallucinated dependencies. It runs locally and serves the map to your agent or editor over
[MCP](https://modelcontextprotocol.io).

## Quickstart (3 steps)

**1. Install** the global tool (requires the [.NET SDK](https://dotnet.microsoft.com/download) 9.0+):

```console
dotnet tool install --global Slnmap
```

If this is the first .NET global tool ever installed on the machine, the tools directory
(`~/.dotnet/tools`) may not be on your `PATH` yet — open a new terminal before running `slnmap`.

**2. Analyze** your solution (or a single `.csproj`) — this builds `slnmap.db` in the current folder:

```console
slnmap analyze path/to/YourSolution.sln
```

**3. Connect** your MCP client. For Claude Code, add this to `.mcp.json` in your project. Use an
**absolute** path to the `slnmap.db` you just built — an MCP client's working directory is usually not
your project folder, so a relative path can silently resolve to the wrong (or a missing) file:

```json
{
  "mcpServers": {
    "slnmap": {
      "command": "slnmap",
      "args": ["serve", "--db", "C:/path/to/your/project/slnmap.db"]
    }
  }
}
```

On macOS/Linux, use a POSIX absolute path instead, e.g. `/home/you/project/slnmap.db`.

Or register it from the command line:

```console
claude mcp add slnmap -- slnmap serve --db C:/path/to/your/project/slnmap.db
```

> **Restart your MCP client after registering.** Fully quit and relaunch it — starting a new
> conversation or reconnecting mid-session is not enough; a running session will not see the new
> tools until the client process restarts.

That's it. Ask your agent an architecture question and it will call Slnmap.
(Run `slnmap doctor` first if anything looks off — see [Troubleshooting](#troubleshooting).)

## What you can ask

The server has twenty-one read-only tools. It offers the seven for daily work; `slnmap serve --tools all` offers every one. A fully qualified name always works; a shorter one
(`Repo.Get`, `Order`) works when it can only mean one symbol. Results are paged and counts-first. (A note the tools also carry: an FQN does not reveal whether a member is an explicit
interface implementation.)

| Tool | Example question |
|---|---|
| `find_symbol` | "Find the `IBasketService` interface." |
| `explain` | "How does `PUT /api/basket/{id}` work, from the page to the handler's code?" "Which endpoints under `/api/basket/*` have no permission?" "How is `Order` stored?" |
| `get_dependencies` | "What does `CartController.Index` depend on?" |
| `impact_analysis` | "What breaks if I change `IBasketService`?" |
| `changes` | "What do my edits reach, and which tests should I run?" "What does this branch touch since it left `main`?" |
| `get_architecture_overview` | "Show me the projects and how they depend on each other." |
| `find_usages` | "Where is `BasketService.GetBasket` used?" |
| `find_implementations` | "Who implements `IBasketService` / overrides this virtual member?" |
| `get_type_hierarchy` | "Show the base and derived type tree for `BaseEntity`." |
| `find_tests_for_symbol` | "Which tests exercise `BasketService.AddItemToBasket`?" |
| `get_project_dependencies` | "How do the projects reference each other, and where is the coupling worst?" |
| `find_circular_dependencies` | "Are there dependency cycles between projects or namespaces?" |
| `get_symbol_source` | "Show me the actual source of `IBasketService`." |
| `list_endpoints` | "List every HTTP endpoint, or just the `POST`s under `/api/basket`." |
| `find_endpoint` | "Which endpoint serves `/api/basket/42/items`, and which method handles it?" |
| `find_orphan_calls` | "Which frontend API calls don't hit any real endpoint?" (after `slnmap link`) |
| `list_frontend_callsites` | "List every frontend HTTP call site and what it links to." (after `slnmap link`) |
| `find_unused_symbols` | "Which public classes in `Infrastructure` does nothing reference?" |
| `get_attribute_usages` | "Where is `[Authorize]` applied?" |
| `get_di_registrations` | "What is `IBasketService` registered as, and with which lifetime?" |
| `find_callers_of_external` | "Where do we call EF Core directly?" |

For an interface (or interface member), `impact_analysis` follows both the interface's callers **and**
its concrete implementations/overrides — so the answer includes code that only touches the interface,
across projects, in files nobody has open.

HTTP endpoints are first-class graph nodes — from **ASP.NET Core Minimal APIs** (v0.7.0) *and*
**attribute-routed controllers** (v0.8.0): each `MapGet`/`MapPost`/… registration (and each verb
of a `MapMethods(pattern, new[] { "GET", "POST" }, handler)` one) and each
`[Route]`/`[HttpGet("…")]` action appears as `VERB /route/template` linked to its handler method,
so `impact_analysis` and `find_usages` on a handler surface the actual routes that break. Route
templates are resolved statically — `MapGroup` prefixes, `const` patterns, the common
CleanArchitecture registration conventions, class-level `[Route]` (including inherited ones and
`[controller]`/`[action]` tokens), and controller base classes reached through packages
(Ardalis.ApiEndpoints works out of the box). A helper of your own that hands a
route and a handler to `Map*` is followed too, whatever its name, also as a method of an object that
holds the group. Anything that can't be resolved statically is counted
and reported, never guessed — controllers routed *conventionally* (`MapControllerRoute`, no route
attributes) are detected and disclosed rather than silently absent, and so are **Razor Pages**
(`PageModel`-derived classes with `OnGet`/`OnPost`/… handlers — they route by file location, a
different routing system `analyze` counts and notes rather than modeling). **Blazor `.razor`
markup is not analyzed** — `analyze` detects and reports how many `.razor` files exist in the
solution rather than silently excluding them from the document count; component-usage edges
aren't modeled yet ([#30](https://github.com/EMahmoudNabil/slnmap/issues/30) tracks that).

**Route conventions.** An MVC model convention (`IApplicationModelConvention`,
`IControllerModelConvention`, `IActionModelConvention`, registered in code or applied as an
attribute) can rewrite routes at startup, which static analysis can't see. `analyze` counts every
registration, and the endpoint tools note that served routes may differ. Conventions are never
interpreted. If your app adds a route prefix that way, state it:
`slnmap analyze YourSolution.sln --route-prefix /api`. The prefix is applied to controller
endpoints only, and each affected endpoint is marked `[prefix: user-supplied]`. (A template
declared absolute, `/x` or `~/x`, is prefixed too, even though ASP.NET would not combine it.) When a
`RouteTokenTransformerConvention` is registered, `find_endpoint` and `link` fall back to matching
`[controller]`/`[action]` segments while ignoring `-`/`_`, always marked as a tolerant match.

## MCP tools reference

The exact parameter names, for clients that call the tools directly. Most tools take `fqn` — the
symbol's name, fully qualified or shorter when that is unique (several matches are listed, none is
picked) — not `symbol`, `name`, or `type`; a wrong parameter name fails the call.

Answers print paths relative to the solution's directory, or the frontend's repository (the last line
names them), and parameter types without their namespace. The rows of `find_usages` and `impact_analysis` carry the line
of code they point at, and tests are listed (or counted) apart from production code.
`slnmap serve --full` prints names and paths in full and leaves the code out, for scripts that read the answers.

Every tool definition is sent with every request an agent makes, used or not. So the server offers seven unless asked:
`find_symbol`, `find_usages`, `impact_analysis`, `changes`, `find_implementations`, `find_endpoint`, `explain`. For the others
register it with `slnmap serve --tools all`. With `--full`, which is for scripts, every tool is offered.
Claude Code (2.1.285 or later) has `explain`, `find_usages` and `impact_analysis` from the start and finds the others by a search.

Wherever a tool takes the name of a symbol (`fqn`, `target`), a unique short name does (`Repo.Get`), in any case, and so does a
signature copied from the code or a place in a file (`src/Repo.cs:42`). When several symbols fit, they are listed and none is picked.

| Tool | Parameters | Description |
|---|---|---|
| `find_symbol` | `query` *(required)*, `kind` *(optional)*, `offset` *(optional, default 0)* | Search symbols by part of the name or FQN in any case, by several words of it in any order (`cancel order`), or by a path (what the file declares); returns kind, FQN, and file — 20 per call (50 with a `kind` filter), with the exact total and the `offset` of the next page. |
| `explain` | `target` *(required)* | Code by what it does instead of by file. **An endpoint** (`PUT /api/basket/{id}`, or the name of its command, query, handler or action): the registration, the frontend calls with the hooks, components and route pages they come from, the request with its attributes, its FluentValidation validator, the handler, the code of the methods it calls that are at most 30 lines (longer ones by name and length, with the first eight statements that refuse, check or filter), the database rules of the entities it writes (unique indexes, row version, check constraints, query filter), the HTTP status each exception it throws goes out with, the constants, the mediator pipeline steps around it, up to three methods that do much the same (they share most of what they use), and the tests. Over 15,000 characters the longest of the methods it calls are shown the way the longer ones are, without their code; the code of the endpoint itself stays whole. **A feature** (`/api/basket/*`, or the class that maps its endpoints): every endpoint with its attributes and, for up to 25 endpoints, every statement of its handler that refuses, checks or filters, whole and with the condition it stands under (the first six for an endpoint that only reads); then once for all of them the code of the methods they leave a check to, the constants, and what the pipeline does with their attributes. Those statements are picked by how they are written: read one endpoint before calling a check missing. **An entity**: its class, its `IEntityTypeConfiguration`, its database rules on one line, the entities that point to it with what a delete does to each (from the last EF Core migration when there is one, else from the configurations), the `DbSet` it is read through, and the members that change it, each with the properties it sets. **A frontend function**: its code, the request it sends with the endpoint behind it, the short functions, types and constants it uses, every place that uses it with the pages that is on, and up to three others that do much the same. **A property**: who changes it. **Any other member**: its code (of an interface member, the implementation's), what it calls and the tests. |
| `get_architecture_overview` | *(none)* | Projects, project-to-project dependencies, node/edge counts by kind, and top-level namespaces. |
| `get_symbol_source` | `fqn` *(required)*, `context_lines` *(optional, 0–20, default 5)* | Print a symbol's source, body included, up to 120 lines. A longer type comes as an outline: the line each member starts on. |
| `find_usages` | `fqn` *(required)*, `includeImplementations` *(optional, default false)*, `offset` *(optional, default 0)*, `context` *(optional, 0-25, default 0)* | Where a symbol is called or referenced — containing member, and the file and every line where it refers to the symbol (base lists and primary-constructor parameters included); 50 per call, with the `offset` of the next page. `context` shows that many lines of code around each usage, 15 members per call. Callers that name the interface or base member this one implements or overrides count too, tagged `[via interface]` / `[via base]`. A type naming the symbol as its direct base is tagged `[inherits]` / `[implements]`; a member that never writes the name (`var`, target-typed `new()`, an argument at its position) is tagged `[implicit]`. On a property or field, the members that change it (assign it, or add to or remove from the collection or `DbSet` it holds) come first, tagged `[writes]`, also when they pass it to the constructor of a positional record; one set by a mapper is not among them. The first page also adds a separate, clearly labelled section of DTO members a Mapster / AutoMapper mapping may fill by name. |
| `get_dependencies` | `fqn` *(required)*, `direction` *(optional: `outgoing`/`incoming`, default `outgoing`)*, `depth` *(optional, 1–3, default 1)* | A symbol's dependencies grouped by relationship kind (Calls, Implements, Inherits, References); a type includes those of its members. |
| `find_implementations` | `fqn` *(required)*, `offset` *(optional, default 0)* | Concrete types implementing an interface / deriving from a base, or members overriding a virtual/interface member — 100 per call, with the exact total and the `offset` of the next page. Also accepts an external type (from a package or the framework) by FQN, with or without its type arguments (`Mediator.IPipelineBehavior`). |
| `get_type_hierarchy` | `fqn` *(required)*, `direction` *(optional: `up`/`down`/`both`, default `both`)*, `depth` *(optional, 1–10, default 5)*, `offset` *(optional, default 0)* | Base and/or derived type tree as an indented text tree. Going up, base types and interfaces from packages or the framework appear as `[external]` lines (`[unresolved]` when the project isn't restored). |
| `get_project_dependencies` | `project` *(optional, default `all`)* | Project-to-project reference map with cross-project reference counts and a hotspot line. |
| `impact_analysis` | `fqn` *(required)*, `offset` *(optional, default 0)* | Every symbol that transitively depends on the given one (depth 5; 30 for a React component or hook) — counts first, then nearest-first, 100 per call. A type includes the callers of its members. Continues through the interface member a method implements and from a mediator handler to the senders of its request; endpoints (on a long answer) and Next.js route pages get their own list. On a property or field, a separate section (never counted as dependents) lists DTO members a Mapster / AutoMapper mapping may fill by name. |
| `changes` | `base` *(optional: a branch, tag or commit)* | What the edits of the work tree reach. Git tells which lines differ (uncommitted and untracked files included), the graph which symbols they are in, and from those come the endpoints, the frontend calls, the route pages and the test files, nearest first, through interfaces, base members and mediator requests. With `base`: everything since the branch left it (`git merge-base`). A changed attribute counts for what it stands on, a changed constructor for its type; comments and blank lines count for nothing. A changed test is marked, a changed test helper gives the tests that use it, a symbol that was deleted is followed from where it was, and every file that could not be followed is named with the reason. Works over two repositories when the frontend has its own. |
| `find_tests_for_symbol` | `fqn` *(required)*, `offset` *(optional, default 0)* | Test methods (`[Fact]`/`[Theory]`, `[Test]`/`[TestCase]`/`[TestCaseSource]`, `[TestMethod]`/`[DataTestMethod]`) that transitively exercise a symbol (up to 5 hops), nearest first: each with its hop count, file:line and the helpers it goes through (`via …`) — helpers and test-class constructors are never listed as tests. On a type, tests that call its members or read a field/property of that type count. 60 per call, with the exact total, a count per distance and the `offset` of the next page. A graph with no test attributes falls back to every member of a project whose name contains "Test", and says so. |
| `find_circular_dependencies` | `scope` *(optional: `project`/`namespace`, default `project`)* | Dependency cycles reported as path chains, worst offenders first. |
| `list_endpoints` | `verb` *(optional: `GET`/`POST`/`PUT`/`DELETE`/`PATCH`)*, `prefix` *(optional route prefix, e.g. `/api/sellers`)*, `offset` *(optional, default 0)* | HTTP endpoints (Minimal APIs + attribute-routed controllers) grouped by project: `VERB /route → handler — file:line`; 100 per call, with the exact total and the `offset` of the next page; unresolved registrations and conventionally-routed controllers disclosed in trailing notes. |
| `find_endpoint` | `route` *(required: a template or a concrete path)*, `verb` *(optional)* | Endpoints matching a route — case-insensitive, `{param}` holes bind concrete segments the parameter's route constraint accepts (`/api/orders/status-options` does not bind `{id:int}`), optional `{id?}` segments may be absent and a catch-all `{*path}` takes the rest of the path. A hole in a template query binds only a literal its own constraint accepts (`/api/orders/{id:int}` does not match `/api/orders/status-options`); for an unconstrained hole, when a parameter route matches, literal sibling routes are listed in a separate, labelled group. A miss suggests near matches and names endpoints a constraint rejected. After `slnmap link`, also lists its frontend callers. |
| `find_orphan_calls` | `category` *(optional: `no-match`/`verb-mismatch`/`verb-unknown`)* | Frontend call sites with no matching endpoint, the ones a page gets to first, with the way to the page; calls in tests are a number. What the frontend answers itself (a Next.js route handler, a file in `public/`) is counted apart. Computed live, always current even if `slnmap link` hasn't run since the last change. |
| `list_frontend_callsites` | `verb` *(optional)*, `prefix` *(optional)*, `unresolved` *(optional, default false)*, `reason` *(optional)*, `offset` *(optional, default 0)* | Every frontend HTTP call site with its live linking status — the endpoint(s) it hits, or why it doesn't; paged. With `unresolved` (or a `reason`), the call sites the extractor could not resolve, grouped by reason with a count per reason. |
| `find_unused_symbols` | `scope` *(optional: a project name or `all`, default `all`)*, `kind` *(optional: `Class`/`Interface`/`Struct`/`Record`/`Enum`/`Delegate`/`Method`/`Property`/`Field`/`Event`)*, `offset` *(optional, default 0)* | Public/internal symbols with zero incoming references, types and methods first; properties are a number unless `kind` is `Property`. Leads with a caveat (zero static references is not dead code); overrides, interface implementations, entry points, tests and generated files are excluded and counted. |
| `get_attribute_usages` | `attribute` *(required: short or fully qualified name)*, `offset` *(optional, default 0)* | Where an attribute is applied — types, members, parameters/return values (attributed to their member), assembly-level (to the project) — grouped by project with file:line. |
| `get_di_registrations` | `project` *(optional, default `all`)*, `type` *(optional: substring of the service or implementation FQN)*, `offset` *(optional, default 0)* | DI registrations as `service -> implementation [lifetime]`, grouped by project with file:line; registrations that can't be read statically are listed separately. |
| `find_callers_of_external` | `target` *(required: a namespace prefix, a type, a member or an assembly name)*, `project` *(optional, default `all`)*, `offset` *(optional, default 0)* | Calls from this solution into a package or the framework — counts first, then callers by project and what each calls. |

A malformed call never returns an opaque error: failures come back as a normal result carrying a
small JSON payload — `status`/`code`/`message`/`hint` plus the offending parameter and the valid
parameter list — so an agent can self-correct (`invalid_parameter`/`missing_parameter` → fix the
call; `internal_error` → retry). "Not found" is a normal prose answer with suggestions, never an
error. Stack traces and file paths never appear in a payload.

## CLI

```console
slnmap analyze <solution>        # build or update the code graph (incremental on re-run)
slnmap update                    # bring the graph up to the edited C# files, in seconds
slnmap analyze-ts <frontend>     # add TypeScript/React frontend HTTP call sites to the same graph
slnmap link                      # join frontend call sites to the C# endpoints they hit
slnmap check                     # CI gate: fail on new orphan frontend calls, project cycles, unrestored projects
slnmap changes                   # what your edits (or, with --base main, the whole branch) reach, and which tests to run
slnmap watch <solution>          # analyze once, then keep a warm workspace and re-analyze on save
slnmap serve                     # serve the graph to MCP clients over stdio (--tools all: every tool, not only the seven for daily work; --auto-update: run 'update' by itself; --full: absolute paths, qualified parameter types)
slnmap status                    # show node/edge counts, when it was last analyzed, and the commit it was built from
slnmap viz                       # export the graph as a self-contained interactive HTML file
slnmap doctor                    # check the environment can run Slnmap
```

These eleven verbs are the whole CLI. Apart from `changes`, querying is MCP-only — there is no
`find`/`usages`/`impact` command; connect an MCP client to `slnmap serve` to query the graph.

`--db <path>` selects the database file (default `slnmap.db`). `analyze` and `watch` also take
`--route-prefix <prefix>` (see [route conventions](#what-you-can-ask)). `-v`/`--verbose` prints per-document
progress on its own line per update — useful in an interactive terminal, but it floods piped or
redirected output (logs, CI), so omit it there.

### Files edited after the graph was built

An agent asks about code while it is changing it, so every MCP answer compares the files with the ones
the graph was built from (their time and size, then their content; about 65 ms for 11,000 files):

- **Places are those of the files now.** Lines added above a method do not make the answer print another
  method under its name. A reference whose code was deleted is left out, and a symbol that is no longer
  written in its file is said to be gone.
- **The answer starts with a note** that names the changed, new and deleted files, and lists the changed
  lines that name the symbol you asked about. A graph that was built before a call was written cannot
  have it, and used to answer "no usages found".
- **`impact_analysis` goes on through the changed lines.** They are matched by name, not compiled: the answer
  lists them, and leaves out a name that members of many types have (`Id`) unless the file names the type too.
  With every reference of 6 files taken out of the graph of a large private solution, it found 73% of the 1,748
  lost dependents that way, and 9 that were not true. More than 5,000 changed lines are not followed.
- What was written since is *in* the graph, bound by the compiler, when `slnmap update` has run, or `analyze`
  (for the frontend `analyze-ts` and `link`).

For this the graph keeps the length and a 32-bit hash of every line, not the text (about 5% of its size).
A graph from an older version is answered as before, with the note but without the correction, until the
next `analyze`.

#### `slnmap update` and `slnmap serve --auto-update`

`slnmap update` reads the changed C# files and the files whose meaning can depend on them, and writes only the
rows that differ. It opens no MSBuild workspace, runs no source generator and does not load the graph: on 4,209 C# files of a large
private solution, 12 of them edited, it took 10 seconds and 473 MB; `analyze` took 52 seconds and 1.2 GB. A new method
with the name of a library method that many files call takes longer, because each of those calls may mean the new one
now: 28 seconds and 816 MB for one named `Where`.
`slnmap serve --auto-update` runs it in the background, in a process that ends afterwards, once the edited files
have been left alone for four seconds and 1.5 GB of memory is free. Answers do not wait for it.

The result is the graph that `analyze` would build from the same files, row for row; the tests check that after each
of their edits. (What a source generator wrote stays as the last `analyze` found it.) Where that cannot be told, it changes nothing, says why, and exits with code 2:

- a project file, a props file or a package changed;
- a file with a `global using` changed;
- a new file in a project that does not take every file in its folder;
- a declaration changed that a source generator reads (`[GeneratedRegex]`, `[LoggerMessage]` ...);
- a project was analyzed without its packages, or another version of slnmap built the graph.

Then run `slnmap analyze`. The frontend's calls are linked again when an endpoint came or went.

`analyze` and `analyze-ts` also record the git commit, branch and dirty state of the repository they
read (nothing is recorded without git, and an analysis never fails because of it). `status` shows
them. Where the files themselves cannot be compared, a HEAD that has moved on since is what makes every
answer start with a warning that the graph may be stale.

## Frontend call sites (`analyze-ts`)

**Requires [Node.js](https://nodejs.org) 18+** — checked explicitly, with a clean error if
missing, the same way the .NET SDK is checked for `analyze`. Nothing else to install by hand:
the extractor itself ([`slnmap-ts`](https://www.npmjs.com/package/slnmap-ts) on npm) is fetched
automatically via `npx` the first time you run the verb.

```console
slnmap analyze-ts path/to/your-frontend --db slnmap.db
```

```
Frontend:  187 call sites resolved, 9 unresolved (95.4% coverage)
Saved:     slnmap.db
```

Point it at a TypeScript/React project root (add `--tsconfig` if it isn't at the project root)
and the same database `analyze` writes to gets two new node kinds: `FrontendCallSite` for every
HTTP call the extractor could resolve to a route template — including through const-through-
barrel re-exports and template literals with a mix of folded and runtime-only segments — and
`UnresolvedCallSite` for every one it honestly can't, each labeled with one of seven specific
reasons (including `string-concatenation`, for a `+`-built URL argument with a non-constant part,
such as `axios.get(base + '/users')` — disclosed, never silently dropped) rather than silently
dropped or guessed at. A fluent method chain (two HTTP-verb-named calls registered on one
statement, e.g. an Express `app.use(...).get(A).get(B)` shape) is disambiguated per link, never
collapsed. Ask your agent to find a frontend call site by route the same way it already finds C#
symbols.

The recognised clients are an `axios.create(...)` instance, `axios` itself, the global `fetch`, and an
object whose methods wrap `axios` or `superagent`. The verb is a method (`client.get(url)`) or in the
options (`client.request({ method, url })`, `client({ url })`, `fetch(url, { method })`).

A function that takes the URL as a parameter (`downloadFile(url)`, `backendFetch(path, init)`, also when
a hook or a class hands it out) is followed to its callers: each of them is the call site, with the URL
and the verb it passes. A caller that passes a runtime value is an `UnresolvedCallSite` where it
stands. When nobody in the project calls the function, or only with runtime values, the HTTP call
inside it stays the one unresolved record.

Leave files out of the walk with `--exclude <glob>` (repeatable; `*`, `?`, `**`, `{a,b}`; a folder
name excludes everything under it), or add the common test conventions with `--exclude-tests`
(`**/__tests__/**`, `**/__mocks__/**`, `**/*.test.*`, `**/*.spec.*`, `**/*.cy.*`, `**/e2e/**`,
`**/cypress/**`). Test code is walked by default: an API call in a spec really does use the
endpoint. Excluded files still resolve imports; only their own call sites are skipped. The summary
says how many files were excluded and names a glob that matched nothing.

**Known limits:** a fully-constant `+`-built URL (every operand a literal or `const`, e.g.
`'/api' + '/users'`) still folds to a real route template, same as always — but the moment any
operand isn't statically constant (a mutable binding, a computed value), the whole
call site is disclosed as `string-concatenation` rather than partially folded the way a template
literal's holes are. Deliberate, not a gap: partial concatenation folding would need the same
per-segment machinery template-literal holes already have, and this hasn't been built yet.

### React structure: imports, hooks, renders

The same run also maps the frontend's structure, resolved by the TypeScript type checker (the
project's own `tsconfig` paths aliases included), so "who renders this component?", "who uses this
hook?" and "who imports this file?" no longer need a grep:

- `FrontendModule` — a source file; FQN = its project-relative path (`src/features/orders/index.ts`).
- `FrontendComponent` / `FrontendHook` — a component (function, arrow, class, `memo`/`forwardRef`-
  wrapped) or a `useXxx` hook declared at a module's top level; FQN = `src/path/File.tsx#Name`
  (`#default` for an anonymous default export).
- `FrontendFunction` / `FrontendType` / `FrontendValue` — anything else a module declares at its top level:
  a function (also through a wrapper, `guarded(async () => …)`), a method of a class or of an object
  (`src/orders/service.ts#orderService.save`), a class, interface, type alias or enum, and any other
  variable: a constant, a schema, a route map.
- Edges `Imports` and `ReExports` (module to module; a barrel's `export * from` / `export { x } from`),
  `Renders` (a JSX tag, resolved to the component's declaration — through a barrel, an alias, `lazy()`
  or `next/dynamic` — never to the barrel) and `UsesHook` (a `useXxx()` call, resolved to its declaration).
  `Uses` is every other mention of a declaration — a call, a type, a value handed over — and runs from a
  function, hook or component to the HTTP calls written in it.
- `UnresolvedReference` — an import, tag or hook call it cannot pin to a declaration (a component
  picked from a map at run time, a prop used as a tag, `import(variable)`), each with its category
  and reason, the way `UnresolvedCallSite` works. Packages (React itself, MUI, ...) are not nodes.

No new tools: `find_symbol` (kinds as above),
`find_usages` (file:line of the JSX tag, call or import, tagged `[renders]`, `[uses-hook]`,
`[imports]`, `[re-exports]`), `get_dependencies` and `impact_analysis` (a hook's components and
their parents; a file's importers through any barrel) work on them as they do on C# symbols.
`--no-structure` skips it. Rendering or hook use inside a component defined within another function
counts for the declaration around it; `React.createElement(Foo)` / `component={Foo}` (a component
passed, not rendered) is a `Uses` edge, not `Renders`. Like call sites, structure is dropped by the next `analyze`; re-run
`analyze-ts`. On a large app the structure roughly doubles the extractor's time; `--exclude-tests`
leaves test helpers out of the component list. The extractor is stopped after 15 minutes; a machine that needs longer gets
`--timeout <minutes>`.

## Cross-stack linking (`link`)

Joins every frontend call site to the C# `Endpoint` it actually hits — the reason both halves of
the graph exist. Run it after `analyze` and `analyze-ts`:

```console
slnmap analyze YourSolution.sln --db slnmap.db
slnmap analyze-ts path/to/your-frontend --db slnmap.db
slnmap link --db slnmap.db
```

```
Linked:    121/128 call sites (98 unique, 14 via precedence, 9 set-edge)
Disclosed: 7 (5 no match, 2 verb mismatch)
```

Matching is deterministic: exact verb equality (an honestly-unresolvable verb is disclosed, never
guessed), and route-precedence tie-breaking only where it's actually knowable — a literal call
site beats a parameterized sibling endpoint, the same way ASP.NET's own router would. A call site
that can genuinely reach more than one endpoint (real runtime fan-out, or an ambiguity nothing
can resolve statically) gets a truthful edge to every one of them, never a guessed single link.
Everything that doesn't link is individually disclosed by exact reason — nothing is silently
dropped.

A call site whose base is computed at runtime (`` `${apiUrl}/api/sellers` ``, arriving as
`{*}/api/sellers`) is linked by the rest of its path and marked `via dynamic-base path` wherever
links are listed — an inferred link, never shown like a literal one. A template that is holes
only (a Next.js catch-all forwarder's `{*}/{*}`) is not linked: it is a proxy forwarding whatever
it is given, not a call site, and stays a disclosed no-match.

Where such a forwarder sends a path is not in the code of the calls, so say it once: with a catch-all handler that serves
`/bff/orders` from the backend's `/api/orders`,

```console
slnmap link --db slnmap.db --proxy "/bff=/api"
```

links those calls and marks them `via proxy route /bff`. The option is repeatable, and `check` and the MCP tools use what the
last `link` was given. (Git Bash on Windows makes a file path of an argument with a leading slash; write `--proxy "bff=api"` there.)

A hole that holds a number is not taken for the name of a route: `` `/orders/${id}` `` with `id: number` is `/orders/{id}` and
not `/orders/summary` beside it.

Once linked, `impact_analysis` and `find_usages` continue straight through a C# handler into its
frontend callers, with no separate query:

```
impact_analysis("BasketController.UpdateQuantities"):
  [Endpoint] PUT /api/basket/{id}/items @depth 1
  [FrontendCallSite] PUT src/services/basketService.ts:42:10 @depth 2
```

Change the handler, see the exact React call sites that break — one graph, zero guessing.
Re-run `slnmap link` after `analyze` or `analyze-ts` changes the graph — a one-line note appears
on both when the stored links may be stale.

## What a change reaches (`changes`)

`slnmap changes` starts from git instead of from a name: it takes the lines that differ, finds the symbols they are in, and
follows those to the endpoints, the route pages and the test files, nearest first. The same answer is an MCP tool.

```console
slnmap changes                  # the uncommitted changes, untracked files included
slnmap changes --base main      # everything since the branch left main, uncommitted changes included
slnmap changes --base main --json   # for a script: every list in full, absolute paths
```

```
Changes since the branch left 'main' (shop at 5fc3e7bb816f), uncommitted ones included: 2 file(s), 2 symbol(s) of the graph.
Changed symbols (2):
  src/Basket/BasketService.cs:48 BasketService.AddItemToBasket
  src/Basket/BasketRules.cs:12 BasketRules
Endpoints reached, nearest first (1):
  PUT /api/basket/{id}
Frontend calls reached: 1.
Route pages reached, nearest first (1):
  src/app/basket/page.tsx
Test files, nearest first (2):
  tests/Shop.Tests/BasketServiceTests.cs (6 test(s), 1 hop)
  tests/Shop.Tests/BasketRulesTests.cs (3 test(s), 1 hop) [changed]
```

It needs no new graph after each edit: places are moved to where they are in the files now. A file that is newer than the graph is
named as not followed. The list of tests is those that call or refer to the change, up to 5 steps away. A test that reads a
changed text or configuration file, or talks to the code over HTTP only, is not in it, so it does not replace the full run before a
release. Exit 0 = answered, 2 = it could not be told (no graph, no repository, no such base).

## CI gate (`check`)

`slnmap check` turns the graph into a pull-request check. It fails (exit 1) on anything **new**
compared with a baseline you commit, so an existing codebase adopts it as it is:

```console
slnmap analyze YourSolution.sln --db slnmap.db
slnmap analyze-ts path/to/your-frontend --db slnmap.db
slnmap check --update-baseline     # accept today's findings into slnmap-baseline.json (commit it)
slnmap check                       # from now on: exit 1 only for a NEW finding
```

```
Orphan calls:  1 found, 1 in baseline, 0 new
Cycles:        0 project-level, 0 in baseline, 0 new
Not restored:  0 project(s)
Baseline:      slnmap-baseline.json (1 orphan call(s), 0 cycle(s))
Result:        PASS
```

It reports three things: frontend HTTP calls no endpoint answers (`/api/orders` renamed on one side
only, a `POST` to a `GET`-only route), project-level dependency cycles, and projects analyzed without
a restore (whose results would be incomplete). `--fail-on orphans,cycles,unrestored` picks which of
them fail the build; the others are still reported. A baseline entry is `VERB file template` with
no line number, so moving code never creates a new finding; entries that no longer occur are
listed, never failed, and `--update-baseline` prunes them. Exit 2 means the graph could not be
checked at all (no database, older schema), so a job can tell "new problem" from "the gate did not
run". Under GitHub Actions, each new finding is also emitted as an annotation on the changed file.
A call that a Next.js route handler (`app/api/auth/login/route.ts`) or a file in `public/` answers is no
orphan. Other calls are orphans by design: a route behind a catch-all handler, another server's. Rather
than carrying those in the baseline as "known orphans", list them under `"ignore"` in `slnmap-baseline.json`; `*` matches any run of characters and an
optional leading verb narrows the entry to one method:

```json
{
  "schemaVersion": 1,
  "orphans": ["POST src/components/ReportsDialog.tsx /api/reports"],
  "cycles": [],
  "ignore": ["/api/auth/*", "POST /api/seller-portal/*", "GET /file/*"]
}
```

Ignored calls are counted (`1 found, 1 ignored, 0 in baseline, 0 new`) but never new, and
`--update-baseline` keeps the list and leaves the calls it covers out of `orphans`.

Orphans are computed live from the current graph, so `check` does not need `slnmap link` first.

## Visualizing the graph

```console
slnmap viz --output graph.html      # export the whole graph
slnmap viz --project YourProject    # export one project's subtree; others render as collapsed stubs
```

Opens as a single HTML file — double-click it, no server or internet connection required. It starts
collapsed to one node per project; click a project, namespace, or class to drill into it. Like the
rest of Slnmap, the export is self-contained: the graph library is embedded in the file, so nothing is
fetched from a CDN and it works fully offline.

## Updating

.NET tools do not update themselves, and Slnmap never checks for updates — so it will not nag you
about (or check for) new versions. To update:

```console
dotnet tool update -g Slnmap
```

**On Windows, close your MCP clients first.** Every running `slnmap serve` (one per open MCP
client — Claude Code, Cursor, …) keeps `slnmap.exe` and its DLLs open, and Windows does not let an
open file be replaced, so the update fails while any of them is running. Quit the clients (or stop
the `serve` processes), update, then start them again. If the tools don't come back in a client
that stayed open, reconnect the server from the client (for example `/mcp` in Claude Code). When
you are already on the latest version, `dotnet tool update` changes nothing.

To hear about releases, watch the GitHub repo (**Watch → Custom → Releases**); each release ships
with notes in the [changelog](CHANGELOG.md). After a major-version update, re-run
`slnmap analyze` if the tool asks for it — release notes call out when a graph rebuild is needed.
(0.14.0 is one: its graph schema changed, and the next `analyze` rebuilds the graph by itself.)

## Build from source

Slnmap is a standard .NET solution — clone, build, and test it with the SDK:

```console
git clone https://github.com/EMahmoudNabil/slnmap.git
cd slnmap
dotnet build -c Release
dotnet test  -c Release
```

To run the CLI without installing the global tool:

```console
dotnet run --project src/Slnmap.Cli -- analyze path/to/YourSolution.sln
```

## Compatibility

Analyzes C# solutions targeting .NET 8 and .NET 9 (earlier targets are untested — feedback welcome);
runs on Windows, macOS, and Linux; works with any MCP client (tested with Claude Code).
`analyze-ts` additionally requires Node.js 18+ and analyzes TypeScript/React frontends (single,
flat `tsconfig.json` setups field-verified; monorepo/project-references tsconfigs are not yet).

## Privacy

**100% local — and now you can verify it.** Slnmap runs on your machine, reads your source with
Roslyn, and writes a single local SQLite file. The MCP server reads only that local file and your source files. There is no
telemetry, no cloud service, and `analyze`/`watch`/`serve`/`viz`/`status`/`doctor` make no network
calls at all — analysis works fully offline. Now that the CLI and MCP server are open source, that
claim is auditable: read the code, or watch the process — nothing leaves your machine.

**One documented exception**: `analyze-ts` fetches the `slnmap-ts` extractor from the public npm
registry via `npx` (a local or globally-installed copy is used instead if one already exists — no
network needed once you've installed it that way). No source code is ever sent anywhere; the only
network activity is npm's own package download. Skip `analyze-ts` entirely to keep the tool fully
offline.

## Performance

Measured on [`eShopOnWeb`](https://github.com/dotnet-architecture/eShopOnWeb) (10 projects, `net8.0`),
.NET 9 SDK, on a 2-core laptop. Each timing is the median of 3 runs; full methodology, machine spec,
and pinned commit are in [BENCHMARKS.md](BENCHMARKS.md).

| Metric | Result |
|---|---|
| Graph size | 1,332 nodes / 3,014 edges |
| Cold analyze (10 projects) | ~20.9 s (median of 3) |
| Re-analyze after a one-file change | ~18.7 s (median of 3 — see note) |
| `impact_analysis` on `IBasketService` (29 dependents, last measured v0.5.0) | ~240–290 ms (end-to-end MCP round-trip) |

Numbers are for v0.6.0: fully-qualified type references (no `using` shortcut) now produce edges,
and events are modeled as graph nodes (see the [changelog](CHANGELOG.md)) — the fully-qualified-
reference fix accounts for nearly all of this release's edge growth (89 of 92 new edges) versus
v0.5.0 (1,311 / 2,922 edges). Timings are flat within normal run-to-run noise; the analyzer's
per-document work is otherwise unchanged. Full before/after detail, including the v0.5.0 and
v0.3.0 baselines, is in [BENCHMARKS.md](BENCHMARKS.md).

v0.14.0's new facts (external calls, DI registrations, attribute usages) cost about +6.5% cold
analyze time and +41% database size on eShopOnWeb (+0.6 MB), with incremental runs unchanged;
see [BENCHMARKS.md](BENCHMARKS.md).

To estimate your own solution's cold analyze time, scale by size rather than anchoring on any single
number above: field measurements on real-world solutions (antivirus real-time protection on, no
exclusions) come out at roughly **55–60 seconds per 1,000 analyzed documents**. Treat it as
approximate — hardware and antivirus overhead move it either way.

**Incremental re-analysis.** Re-analysis re-walks only the changed file and its dependents. A
run-and-exit `slnmap analyze` still pays a full workspace load each time — so a re-run is about as
fast as a cold run. **`slnmap watch`** (new in 0.10.0) pays that load once and then applies file
saves to the warm workspace: on this same eShopOnWeb setup, a one-file semantic change re-analyzed
in **0.93 s** and saved in **0.17 s** — about a second end to end, versus the ~19 s re-run above.
On very large graphs (100k+ edges) the database save dominates instead (~7 s measured), so a change
lands in a few seconds rather than minutes. Run `slnmap serve` beside it — the server reads the
same file and survives the atomic swap mid-query, so your agent's answers stay fresh while you
type. Note: the resident workspace holds compilations in memory: hundreds of MB on a mid-size solution,
about 4 GB on one of 6,400 C# files, where an edit then took 8 s to analyze and 24 s to save. Without it,
answers still [follow your edits](#files-edited-after-the-graph-was-built), except for what is new.

## Troubleshooting

Run **`slnmap doctor`** first — it checks what actually blocks analysis (SDK, MSBuild, graph directory, project restore) and prints a
fix for each:

```console
$ slnmap doctor
[ok] .NET SDK: 1 SDK(s) installed; newest: 9.0.314 …
[ok] MSBuild workspace: Roslyn MSBuild workspace initialized …
[ok] Graph directory: Writable: /path/to/cwd
[ok] Projects restored: 10 project(s) in YourSolution.sln restored.
```

Pass the solution path (`slnmap doctor YourSolution.sln`) so the restore check knows what to look
at.

- **"No .NET SDKs are installed" / MSBuild fails to load projects.** Slnmap analyzes via
  `MSBuildWorkspace`, which runs design-time builds using your installed .NET SDK. Install the SDK
  (not just the runtime) from <https://dotnet.microsoft.com/download>. On **Windows**, if projects
  still fail to load, install the **Visual Studio Build Tools** (or Visual Studio) so MSBuild and the
  targeting packs resolve.
- **"analyzed with missing dependencies".** A project whose `dotnet restore` never ran, failed,
  or predates a package you added still loads, but without those NuGet packages (and, on newer
  SDKs, without the framework either), so those types don't resolve and
  its endpoints, DI registrations, attributes and calls are incomplete. Slnmap reports it in the
  `analyze` summary, in `status`, and at the top of every MCP answer. Run `dotnet restore` (and fix
  any restore errors), then `slnmap analyze`; the next run rebuilds the graph automatically.
- **Analysis reports warnings but finishes.** That is expected and safe: a project that can't be loaded
  (e.g. a missing SDK or targeting pack) is reported as a warning and skipped — Slnmap indexes everything
  that *did* load rather than failing the whole run (a *partial load*). By default these are condensed
  into a single `Warnings: N (M unique)` summary line; run `slnmap analyze --verbose` for the full,
  grouped detail.
- **The first analysis of a large solution takes a while.** Cold analysis compiles every project once;
  as a rough guide from field measurements, expect around **55–60 seconds per 1,000 analyzed
  documents** (approximate). Re-runs are faster on graph work but still reload the workspace — see
  the performance note above. This is normal; the graph is cached in `slnmap.db` between runs.
- **Windows Defender (or other antivirus) slows analysis.** Real-time protection scans every file
  Roslyn reads while compiling your solution. Adding an exclusion for your repository folder can
  speed analysis up, but changing exclusions requires local admin rights — corporate users without
  them may need an IT ticket. No exclusion is required for correctness: analysis completes fine
  without one, and the ~55–60 s per 1,000 documents guide above was measured with real-time
  protection on and no exclusions in place.
- **`slnmap: command not found` after install.** Ensure the .NET global tools directory
  (`~/.dotnet/tools`) is on your `PATH`, then open a new shell.

## How it works

Slnmap uses the Roslyn compiler platform to build a precise semantic graph of your solution — every
type and member, and the relationships between them (calls, implementations, inheritance, references).
The graph is stored locally and served to your AI agent or editor over MCP. Updates are incremental
and crash-safe: an interrupted run never corrupts your existing graph.

## License & support

Slnmap is open source under the [MIT license](LICENSE).

The CLI and MCP server are MIT-licensed and will stay that way. Future hosted or team-oriented
features may be commercial.

For questions or to report an issue, open a [GitHub issue](https://github.com/EMahmoudNabil/slnmap/issues)
or contact **hello@slnmap.dev**. Contributions are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md).
