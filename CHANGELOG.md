# Changelog

All notable changes to Slnmap are documented here. Versions follow [SemVer](https://semver.org).

## 0.28.0

From a diff to what it reaches. Works with slnmap-ts 0.10.0 and with a graph of 0.27.0: no new `analyze` is needed.

### Added

- **`slnmap changes`, and the MCP tool `changes`**: what the edits of the work tree reach, without naming a symbol. Git tells which
  lines differ, the graph which symbols they are in, and from those come the endpoints, the frontend calls, the route pages and the
  test files, nearest first. Without a base it is the uncommitted changes, untracked files included; with `--base main` everything
  since the branch left it. `--json` gives a script every list in full.
  - A changed line counts for the member it is in, an attribute (over several lines too) for what it stands on, what is chained to a
    registration for the endpoint, a constructor for its type. Comments and blank lines count for nothing.
  - A changed test is marked, a changed test helper gives the tests that use it, and a symbol that was deleted since the graph was
    built is followed from where it was.
  - A file that could not be followed is named with the reason: not source code, not in the graph, changed only outside every symbol.
  - A solution and a frontend in two repositories are compared each with its own base.

  Measured on the last 60 commits of the two repositories of a large private solution, against the tests those commits changed
  themselves: in the commits whose files are still as the commit left them it lists 33 of 34 test files of the backend and 31 of 32 of
  the frontend. Half of the answers take less than half a second, the slowest took 3 seconds.

### Changed

- `slnmap serve` offers seven tools by default instead of six: `changes` is one of them.

## 0.27.0

The caller lists name every line, not only the first of each member. Ships with slnmap-ts 0.10.0. The graph's schema is version 5: run
`slnmap analyze`, `analyze-ts` and `link` once.

### Fixed

- **A member that uses a symbol on several lines shows all of them**: `Details.cs:148,183,218 Handler.Handle`, in `find_usages`,
  `impact_analysis` and `explain`. Until now the row had the first line only and did not say that there were more, while the answer
  called itself complete. An agent that changed the callers from the list left the other calls of the same method as they were. In a
  large private solution 18% of the caller rows hid at least one line.
- `find_usages` with `context` shows the code around every one of those lines, and a member that both changes and reads a value says
  which lines only read it: `:25,27 Orders.Close [writes] [reads at 23,26]`.
- After an edit that removes one of the calls, the other ones keep their lines.
- **`find_tests_for_symbol` finds tests that share their steps in a base class**: the test calls a method of the base, and that one
  calls the member the test class overrides. Nothing pointed at the override, so neither it nor the code it calls had a test. Only the
  tests that run with that override are listed, not those of the classes next to it.

## 0.26.0

Right answers at the first call, in half the time and with less text. Ships with slnmap-ts 0.9.0. No graph schema change, but two of the
fixes are in how the graph is built: run `slnmap analyze`, `analyze-ts` and `link` once. A script that calls a tool other than the six
for daily work starts the server with `--full` or `--tools all`.

### Added

- **A name is found the way it is at hand.** Every tool that takes a symbol now also takes it in another case (`iorder.total`), as a
  signature copied from the code (`Repo.Get(int id, string? name = null)`), with `::`, and as a place: `src/Repo.cs:42`,
  `Repo.cs:42`, `Repo.cs#L42`, `Repo.cs(42)` or the path alone. The case that is written still counts first, and when several symbols
  fit they are listed, as before.
- **`find_symbol` takes several words**, in any order: `cancel order` finds `OrderStore.CancelAsync`. It takes a path too, and lists
  what the file declares.

### Changed

- **`slnmap serve` offers the six tools for daily work by default** (`find_symbol`, `find_usages`, `impact_analysis`,
  `find_implementations`, `find_endpoint`, `explain`), what `--tools core` did before. An agent pays for every tool definition
  on every request, and the measurements of 0.21.0 and 0.22.0 were made with these six. **If you use one of the other fourteen,
  register the server with `slnmap serve --tools all`.** The server's instructions say what they answer and how to get them.
  `slnmap serve --full`, for scripts, still offers every tool.
- **A long `explain` is shorter.** Over 15,000 characters the methods a handler calls are shown by what they refuse, check and
  filter instead of their code, the longest first and no more of them than it takes; `explain` with the name of one shows its code.
  The code of the endpoint itself stays whole, so an answer can still be longer than that. On 120 endpoints of a large private
  solution, 41 of them that long: every `throw` and every tenant condition of those 41 answers is still there, and all answers
  together are 11% shorter. The answer for a whole feature is not shortened, and neither is one of `serve --full`.
- "Around every request" is in every `explain` of a request, so it is now the names of the steps, without their files: 1.4% of
  the text instead of 5.3%.
- **`explain`, `find_usages` and `impact_analysis` are there from the start in Claude Code** (2.1.285 or later). It keeps the tools of
  a server behind a search until one is asked for; these three ask not to be (`anthropic/alwaysLoad`). About 1,400 tokens.
- **`find_orphan_calls` starts with the calls a page gets to.** Then come those with a base address known only at run time and those
  nothing uses; calls in tests are one line. The reason (`no-match`, `verb-mismatch`, ...) is counted in the first line and is still a filter.
- **A call that the frontend answers itself is no orphan**: a route handler of a Next.js app (`app/api/session/route.ts` with a `GET`;
  not a catch-all, which hands on what it gets) or a file in `public/`. `list_frontend_callsites` names what answers it, `slnmap link`
  counts them, and `slnmap check` does not report them, so such an entry in a baseline or an ignore list can go.
- **`find_unused_symbols` starts with types and methods**, and gives the properties as a number unless `kind` asks for them: most are
  read by name.
- `find_symbol` lists a symbol whose own name matches before one that has the text only in its namespace.
- **Answers that need many small reads come up to twelve times faster.** Each read opened the database again, with an empty
  cache, up to hundreds of times for one answer. An answer now keeps one connection until it is given. On a large private solution
  (131,000 nodes, 713,000 edges): `explain` of an endpoint 1.2 s to 0.3 s, `get_type_hierarchy` of a base class 2.6 s to 0.2 s,
  `find_orphan_calls` 1.6 s to 0.5 s. The answers are the same, character for character.
- `find_unused_symbols`, `get_architecture_overview`, `find_circular_dependencies` and `get_project_dependencies` read less and, where
  they can, at the same time.
- **`slnmap update` says within seconds that only `analyze` can do it.** After a merge of 692 files it read all of them first and
  refused after 41 seconds, because a source generator reads one of them. It looks at those files first: 2.5 seconds.

### Fixed

- **`find_usages` of a record's property names the calls that pass it to the constructor.** For `record CloseOrder(int Id, bool Urgent)`,
  `new CloseOrder(id, true)` sets `Urgent` without writing its name, so only the code that reads it was listed. Every argument is now
  a use of its property, tagged `[writes]`, at the line of the argument; `explain` and `impact_analysis` have it too. A parameter
  that a call leaves out is not a use. Needs the graph to be built again.
- **`impact_analysis` no longer takes a member that only names a request for one that sends it.** `ImportOrders.MaxRows` or
  `ImportOrders.ParseNumber(text)` in another handler led to that handler's endpoints. The analyzer now tells such a mention apart from
  creating the request, taking it or passing it on (needs the graph to be built again). Nor does it go on from a request to who uses
  its handler or its validator class: both name the request in their base list, and neither sends it.
- **slnmap-ts follows a module that is loaded through a helper.** `const load = () => import('../route')` and then
  `const { GET } = await load()`, several modules in one `Promise.all`, and `const route = await import('../route')` with `route.GET()`
  are uses of `GET` like any other, which matters most in tests.
- **An analysis no longer fails because somebody reads the graph at the moment it ends.** Windows does not replace a file that is
  open, so `analyze` threw its result away when a running server was answering just then. It waits for the answer now, up to 30 seconds.

## 0.25.1

`analyze-ts` on a busy machine: it gets the time it needs, and a run that is stopped leaves nothing behind. Ships with the same
slnmap-ts 0.8.0. No graph schema change, and the answers are those of 0.25.0.

### Added

- **`slnmap analyze-ts --timeout <minutes>`**: how long the extractor may take before it is stopped.

### Fixed

- **A busy machine no longer fails `analyze-ts` after five minutes.** The limit was fixed at five, and a large private frontend that
  takes one minute on an idle machine passed it on a busy one. It is 15 minutes now. When it is reached, the message says so, names
  the option and shows what npm or the extractor had written until then, which was thrown away before.
- **On Windows, an extractor that is stopped is really stopped.** Only npx was; the extractor it had started went on to its end, with
  2 GB of memory on a large frontend, and left its result in the temp folder. It now also ends when slnmap itself is killed.

## 0.25.0

A frontend call is linked to the endpoint it means: through a route the frontend serves itself, and by the type of what its
URL is filled with. Ships with slnmap-ts 0.8.0, which `analyze-ts` pins. No graph schema change: an existing database keeps
working; run `slnmap analyze-ts` and `link` once to get the new answers.

### Added

- **`slnmap link --proxy "/bff=/api"`**, for a route the frontend serves itself and hands on to the backend (a catch-all route
  handler, a BFF, a dev server's proxy). A call of `/bff/orders` is the endpoint `/api/orders` then, marked
  `via proxy route /bff` wherever links are listed. Repeatable; the longest route wins. Where such a handler sends a path is
  code that runs, so it is said and not guessed. The graph remembers it for the tools and for `slnmap check`, which also takes
  the option itself.
- **A tool takes another name for the thing it asks about.** `find_usages {"symbol": "Order"}` was refused because the parameter
  is `fqn`. Now `fqn`, `symbol`, `name`, `target` and `query` stand for each other where the tool requires one of them and no
  other reading is possible. Every other unknown parameter is refused as before.

### Fixed

- **A number is not the name of a sibling route.** ``client.get(`/orders/${orderId}`)`` with `orderId: number` was linked to
  `/orders/{id}` and to `/orders/open`, `/orders/summary` and every other literal route beside it. In a large private frontend 52 calls
  had more than one endpoint, one of them 14; 23 have now, and no call lost the one it means.
- **A hook that returns functions is not one thing.** A page that takes `show` from `const { show } = useFiles()` was a user of all
  the hook returns, so a call in `remove` was "on" that page. Each function in the object a hook returns is a declaration of its own
  now (`src/useFiles.ts#useFiles.remove`), and only who takes it uses it.
- **A layout counts as a page.** `find_orphan_calls`, `impact_analysis` and `explain` left out what a Next.js `layout` or `template`
  reaches, so a call that is on every page looked like one of the not-found page. It is listed as
  `src/app/shop/layout.tsx (every page under it)`.
- **`explain "GET /orders/open"` answers for that endpoint** and no longer asks back whether `/orders/{id}` is meant.
- **More clients are recognised**: one loaded with `await import('./apiClient')`, one that is only known by its type (a parameter or
  a return value of type `AxiosInstance`), and Playwright's `request` and `page.request`.

### Changed

- **A mocked request of `msw` is no request.** `http.get('/orders', () => ...)` defines an answer; it is no longer an unresolved call.
  With the clients above, the unresolved calls of a large private frontend went from 107 to 40, nearly all of them URLs that are
  only known at run time.
- **`slnmap check` can find orphans in tests that it did not see before**, because their client is recognised now: a unit test
  that calls a made-up URL on a mocked client. `--update-baseline`, an entry under `ignore` or `analyze-ts --exclude-tests`
  settles them.

## 0.24.0

Frontend calls that a factory makes are linked to their endpoints, and an orphan call says which page gets to it. Ships
with slnmap-ts 0.7.0, which `analyze-ts` pins. No graph schema change: an existing database keeps working; run
`slnmap analyze-ts` and `link` once to get the new calls.

### Fixed

- **Frontend calls whose URL begins with a parameter are linked.** ``apiClient.get(`${base}/items`)`` was one call site with
  an open beginning and, as a rule, an orphan. Now it is followed to who names the beginning:
  - a factory: `createOrderService('/Orders')` is every call of the service it makes, reported where the factory is called;
  - a function that appends to the route it gets: `checkImport('/Orders/import')`;
  - a constant table: `${BASE_OF[source]}/options` is one call for each value of the table.

  In a large private frontend 23 such call sites became 150 with their whole URL, 139 of them linked. "Who calls this endpoint"
  had no answer for seven services that one factory makes.

### Added

- **`explain` takes `"code": false`**: an outline without the code, 31 to 55% of the length for the four endpoints and one entity
  measured. The attributes stay, because they hold the permission. A whole feature (`/api/orders/*`) hardly gets shorter: it has little code.

- **An orphan call says whether a page gets to it.** `find_orphan_calls` gives the function it is in, who uses that and the route
  pages, or "nothing uses" it: a failure a user can meet, or dead code. In a large private frontend 8 calls with no endpoint
  turned out to be 5 on pages and 3 that nothing uses.

### Changed

- **A call that a factory makes is marked.** It is there to be sent, and whether a page does is not known from there. Without an
  endpoint it is not an orphan: `find_orphan_calls` lists it in a note of its own, and `slnmap check` does not fail on it.
- `explain` names the file of several constants once.

## 0.23.0

Endpoints registered through a helper of your own are in the graph, and an answer names the registrations it does not
hold. Uses slnmap-ts 0.6.0 as before. No graph schema change: an existing database keeps working; run `slnmap analyze`,
`analyze-ts` and `link` once to get the endpoints that were missing.

### Fixed

- **Endpoints registered through a helper were missing.** Only an extension named `MapGet`, `MapPost` and so on was
  followed. Now a method of any name that hands its route and handler to a `Map*` call is, and each call of it is a
  registration: `routes.Get(List, "items")`, `group.Read("items", List)`, a local function. The route group is found
  - through the object the helper is called on, back to the constructor argument it was created with;
  - through a parameter of a private method, at each call of that method: one that maps the same routes for two groups
    (`MapRoutes(v1); MapRoutes(v2);`) registers each route twice.

  In a large private solution one file did both: its 60 routes were missing, and the 27 frontend calls to them were
  reported as orphans. With this version the 60 are there, and nothing else in its graph of 99,000 nodes changed.
- **A helper class with a method named `MapGet` lost its group**: `table.MapPut("{id}", ...)` on a table made for
  `/api/orders` was listed as `PUT /{id}`. It is `PUT /api/orders/{id}`.

### Changed

- **An answer that finds no endpoint says which registrations the graph does not hold**, with file, line and reason:
  `list_endpoints` (also when nothing matches its filter), `find_endpoint` on a miss, `explain` of an unknown route and
  `find_orphan_calls`. Before, "0 endpoints match" said nothing about them, and the full list gave only a number.
  `slnmap check` gives the number next to the orphans.
- A helper of another project that cannot be read is counted where it is called.

## 0.22.0

Answers follow the files as they are being edited, the graph brings itself up to date, and `explain` knows the rules
that stand in another file. Uses slnmap-ts 0.6.0 as before. No graph schema change: an existing database keeps working;
run `slnmap analyze` and `analyze-ts` once to get the new facts.

### Added

- **Answers follow the files you are editing.** Every answer compares the files on disk with the ones the graph
  was built from, committed or not:
  - Line numbers and code are those of the files now. Before, an edit above a method made `get_symbol_source`,
    `explain` and `find_usages` print other lines under its name, without a word.
  - A note names the changed, new and deleted files, and lists the changed lines that name the symbol asked
    about: a call written a minute ago is no longer answered with "no usages found".
  - A deleted reference is left out, and a removed or renamed symbol is said to be gone.
  - `impact_analysis` goes on through the changed lines, by name: the member a new call is in, what depends on it,
    and the lines that name a new member. It lists those lines and says that they are not compiled.
  - Needs one run of `analyze` (and `analyze-ts`) with this version. No schema change.
- **`slnmap update`** brings the graph up to the edited C# files without a new analysis: it reads the changed files
  and what depends on them, and writes only the rows that differ. On 4,209 C# files of a large
  private solution, 12 of them edited, it took 10 seconds and 473 MB; `analyze` took 52 seconds and 1.2 GB.
  A new method with the name of a library method that many files call takes longer: 28 seconds for one named `Where`.
  The result is the graph `analyze` would build, row for row; where that cannot be told (a project file or a `global using` changed,
  a source generator is involved) it changes nothing, says why and exits with code 2.
- **`slnmap serve --auto-update`** runs it in the background after an edit, when enough memory is free. Off by default.
- **`explain` says what the database refuses, and what a delete does** (EF Core):
  - For an entity: its unique indexes with their columns and filter, the row version, the check constraints and the
    filter of every query, on one line; and for each entity that points to it what a delete does to that one
    (`OrderLine: OrderId, Order -> Cascade`), a rule that is written in the configuration of the other entity.
  - For an endpoint or a feature that writes: the same line for each entity it writes.
  - The keys and indexes are those of the last migration (the model snapshot), so the ones EF Core adds by convention
    and the ones from attributes are there; what is written in the code but in no migration yet says so. Without
    migrations the configuration classes are read alone.
- **`explain` says which HTTP status an exception becomes**: for everything the handler, its short methods and the pipeline
  steps throw, from the class that decides it (an `IExceptionHandler`, an exception filter, a middleware). An exception it has no case for is
  named as such; no status is guessed.
- **`explain` names the code that does much the same** as the method, component or hook asked about, by the methods, types,
  properties and components they share: what to copy from for a new one, and the second place where a fix or a new rule is due. No call leads there, so `impact_analysis` does not list it.
- A method too long to show in `explain` comes with the first eight statements that refuse, check or filter. Before, only its name and length were given.

### Changed

- **`analyze` leaves out the model that EF Core writes into every migration** (`BuildTargetModel` in `*.Designer.cs`,
  `BuildModel` in the model snapshot): methods that nothing calls and that name entities only in strings. In a large
  private solution they are 290 MB of 335 MB of C#. With 40 of its 452 migrations, the same nodes and edges took
  1.6 GB instead of 2.5 GB, and 72 seconds instead of 84. The library calls inside those methods are no longer in the
  count of calls in generated files that `find_callers_of_external` gives.
- The warning that the repository's HEAD moved is given only when the files themselves cannot be compared. A commit
  that changed no source file is not a stale graph.
- **`explain` of a feature** (`/api/orders/*`) answers "who may do what" for all of its endpoints at once:
  - Every check is the whole statement on one line, with the condition it stands under
    (`if (order.Status == Closed) throw new ConflictException(...)`), not the lines that look like one.
    All of them for an endpoint that writes, the first six for one that reads.
  - The methods the handlers leave a check to are shown once, with their code, and so are the values of the
    permissions and other constants.
  - A handler without a check says so, and names the request or method it hands the work to.
  - The pipeline step that reads an attribute of the requests (`[Authorize]`) comes with its checks.

- `explain` asks the graph each question once per answer, which pays for the additions above: on a large solution an
  endpoint or a feature takes as long as before (0.4 to 2 seconds), an entity up to 0.15 seconds longer.

### Fixed

- "Entities that point to it" went by names: a key `CategoryId` that belongs to another `ShopCategory` was listed under
  `Category`, and so was the other side of a one-to-one. With a migration in the solution the real foreign keys decide.
- Where a call fits none of several methods, the graph names the one whose file sorts first, not the one that was
  compiled first.
- A partial type is placed in the file whose path sorts first, not in the one MSBuild listed first: that differed
  between systems. A part written by a source generator comes last.
- `watch` dropped what `analyze-ts` and `link` had recorded about their runs, and the git commit, on every save.

## 0.21.0

Answers now carry the code around each result, not only its place, and the graph knows the functions of
the frontend and who changes a value.

Ships with **slnmap-ts 0.6.0**, which `analyze-ts` now pins. No graph schema change: an existing database
keeps working and is answered as before. Run `slnmap analyze`, `analyze-ts` and `link` once to get the new facts.

What it saves, measured with a coding agent on a large private solution against searching by hand, every
answer checked: 7 direct questions ("who calls this", "which pages does it reach"; two runs each, with 0.20.0,
five of its tools and a short usage note) cost 56% less. Whole tasks (change plan, security, impact and code
review; 4 tasks not used while building, three runs each, with this version) cost 9% less, which misses the
10% limit for chance set beforehand. Expect better answers, not a smaller bill.

### Added

- **`explain`**: code by what it does instead of by file.
  - An endpoint, by its route or any name in its chain: the registration, the frontend calls with the
    hooks, components and route pages they come from, the request with its attributes, the validator, the
    handler, the code of the short methods it calls and of what those leave to their own class, the
    constants, the pipeline steps around it, the tests.
  - A feature (`/api/orders/*`, or the class that maps its endpoints): every endpoint with its attributes
    and the lines of its handler that refuse, check or filter.
  - An entity: its class, its EF Core configuration, the entities that point to it, and the
    `DbSet` it is read through.
- **The functions, types and values of the frontend are symbols** (`FrontendFunction`, `FrontendType`,
  `FrontendValue`), with an edge from each declaration to every other one it mentions (`Uses`), through
  barrels, renames, namespace imports, service objects and `await import()`. The way from an endpoint to the
  page is now a chain of edges: HTTP call, the function it is in, the hook or component that calls it, the
  route page, also through a Next.js route handler. Needs a run of `analyze-ts`; a graph without them is
  answered as before.
- **Who changes a value**: a member that assigns a property or field, or adds to or removes from the
  collection or `DbSet` it holds, has a `Writes` edge next to its `References` edge. `find_usages` puts
  those rows first, tagged `[writes]`, at the line that writes; `explain` lists them for a property, and
  for an entity with the properties each one sets. Needs a run of `analyze`.
- **`slnmap serve --tools core`** offers the six tools for daily work instead of all twenty. An agent
  pays for every tool definition on every request. The default is still `all`.
- **`find_usages` takes `context`**: lines of code around each usage, with the signature of the method it is
  in and the values of the constants it names, to review every caller of a method in one call.
- A name that fits only the overloads of one member is answered for each overload, instead of asking to
  call again with one of them.
- The server sends instructions: which tool answers what, and that text belongs to text search.

### Changed

- **`find_usages`** rows are `path:line Type.Member | the line of code`, and tests come last as one short list.
- **`impact_analysis`** names the endpoints (with file and line), the frontend calls and the route pages
  (each with the components on the way to it) first, then the direct dependents with their line of code, then one row per file further out. Test
  code is counted, not listed.
- **`impact_analysis`** goes on from the frontend calls to the route pages, past the depth of the C# side.
- `analyze-ts` takes about a third longer on a large frontend (52 s instead of 40 s for 4,800 modules).
- `slnmap serve --full` answers both as before, for scripts that read them.

## 0.20.0

Every tool was asked about a large private solution (99k symbols, 1,419 endpoints, a Next.js frontend)
and its answers were checked against the source. This release fixes the ones that were wrong without
saying so, and makes the rest shorter and complete.

Ships with **slnmap-ts 0.5.0**, which `analyze-ts` now pins.

No graph schema change: an existing database keeps working. Re-run `slnmap analyze` once: whole method
bodies in `get_symbol_source` and the project-cycle fix come from facts written at analysis time.

### Fixed

- **`find_usages` missed the callers that hold the interface.** On a method that implements an
  interface member (or overrides a base member) it answered "no usages" when every caller goes through
  the interface. Those callers now count, tagged `[via interface]` / `[via base]`. When there really are
  none it says why, and for a mediator handler it names the request type to look up.
- **`impact_analysis` on a method that implements an interface** answered "nothing else in the graph
  depends on it" when every caller holds the interface. It now includes the callers of the interface
  member, also when the implementing method is met in the middle of the chain.
- **`impact_analysis` on a class** left out callers of its members that never name the class: extension
  methods, and members called through an interface or a base.
- **`impact_analysis` stopped at a mediator handler.** A handler is called through its request type,
  never directly, so a service or a handler never reached an endpoint. The walk now continues from the
  handler to its request and to whatever sends it. The request is read from the handler's generic base
  (`IRequestHandler<TRequest, …>` and the command / query / stream / notification variants), not from
  a naming convention.
- **`impact_analysis` on a React component or hook missed most route pages.** A shared component is
  often 8 to 11 renders away from its page and the walk stopped at 5 without saying so. It now walks
  30 levels for components and hooks, and says when any answer stops at the depth limit.
- **`get_dependencies` on a type** listed only what its declaration names, not what its methods call.
  It now includes its members' dependencies. Its transitive reach is no longer cut at 200 in silence.
- **`get_symbol_source` returned the line with the name and a few lines around it**, not the body. It
  prints the whole declaration; a type longer than 120 lines comes as an outline of its members.
- **A project cycle that does not exist.** A type that a source generator (or a linked file) puts in
  several projects belonged to whichever project was analyzed last, so two projects could appear to
  depend on each other, and not in every run. Such a type now belongs to the same project every time
  and is left out of project-level counts, with a note.
- **`find_callers_of_external` found nothing for a type or a member** (`System.IO.File.Delete`), only
  for a namespace or an assembly. All four work.
- **A call whose whole path is a runtime value** (`${path}/${route}`) was linked to every endpoint with
  as many segments, so one shared helper looked like a caller of dozens of routes. It is an orphan now,
  with the reason.
- **Frontend calls made through a helper were in no answer.** A function that takes the URL
  (`downloadFile(url)`, `useBlob(url)`, `backendFetch(path, init)`) was one unresolved call, and the
  places that name the URL were missing, so their endpoints looked unused. slnmap-ts 0.5.0 reports each
  call of such a helper as a call site, through up to five helpers and the interface a hook or a class
  hands them out by, with the verb the caller gives a `fetch`. On the solution above, 99 endpoints that
  listed no frontend caller list one, 42 of them through a path that fits three endpoints. A hand-written client over `fetch`
  (`api.get(url)` calling `send(url, options)`) is read the same way: on the Next.js app of
  bulletproof-react, 16 of 17 call sites resolve instead of none.
- **`client.request({ method, url })`, `client({ url })` and `client(url, config)`** were not counted at
  all, not even as unresolved, and `axios.get(url)` on the plain import was an unknown client. All four
  are read.
- **`fetch(url, init)` was always a GET** when `init` was not written at the call. It is `UNKNOWN` when
  the options may hold a method, and never linked by guess.
- `find_endpoint` and `impact_analysis` list a call whose path has a runtime segment (`/export/{*}`)
  under every endpoint it fits. It says so now: "(its path fits 3 endpoints)".
- **`find_orphan_calls`** printed a wrong "...and N more" count.
- **Generated frontend files were in the graph.** Next.js writes route types that import every page
  (`.next/types`), so each page had a dependent nobody wrote. `.next`, `.nuxt`, `.svelte-kit`, `.astro`
  and `.vercel` are skipped.
- An empty path argument (`slnmap analyze ""`) is reported by name instead of crashing.

### Added

- **Names no longer have to be fully qualified.** `Repo.Get`, `Order` or a method without its parameter
  list work when they can only mean one symbol; otherwise the candidates are listed and none is picked.
- **Paging where a list used to stop**: `impact_analysis`, `get_type_hierarchy`,
  `get_di_registrations`, `find_unused_symbols`, `get_attribute_usages` and
  `find_callers_of_external` take an `offset`, and always print the exact total.
- `impact_analysis` lists the Next.js route pages it reaches (`app/**/page.tsx`), and the endpoints
  when there are more dependents than the list shows.
- **slnmap-ts 0.5.0 resolves URLs that are built before the call**: a `const` holding a template, a
  choice between one path with and without a query string, an imported constant, and a helper that only
  returns the URL (a function, a `const` arrow, or a method, unless a class in
  the project extends its class), including a choice the
  caller's constant decides (`action === 'import' ? base : ...`).

### Changed

- **Shorter answers.** Paths are relative to the solution's directory, frontend ones to the frontend's
  repository (the last line names them), and parameter types are printed without their namespace; both
  are accepted as input. A React symbol is named by its file, so the file is not printed a second time. A script that reads
  the answers can keep the old form with **`slnmap serve --full`**.
- Shorter tool descriptions, which an agent pays for in every session.
- `get_architecture_overview`, `get_project_dependencies` and `find_circular_dependencies` count in
  SQL instead of loading the whole graph.

### Known limits

- A member that only uses a static member or a constant declared on a request type is taken for a
  sender: the graph has the same reference edge for both.
- A URL handed to an element (`<video src>`, `<a href>`), to a component's prop, or to a helper wrapped
  by another function (`withGuard(async url => ...)`) is not a call site, and a URL the server sends is
  unresolved. "No frontend caller" is a hint to search, not a proof.

## 0.19.0

Ships with **slnmap-ts 0.4.0**, which `analyze-ts` now pins: the React structure below and
`--exclude` / `--exclude-tests` (added in 0.17.0) both need it.

No graph schema change (kinds are stored as text): an existing database keeps working, and an
artifact from an older `slnmap-ts` (no `structure` section) still loads.

### Added

- **React/TypeScript structure in the graph.** `analyze-ts` now also maps module imports, hook use
  and component renders, resolved by the type checker with the project's tsconfig paths aliases.
  New node kinds `FrontendModule` (fqn = relative path), `FrontendComponent` and `FrontendHook`
  (fqn = `src/path/File.tsx#Name`), `UnresolvedReference`; new edge kinds `Imports`, `ReExports`
  (a barrel's `export * from` / `export { x } from`), `Renders` and `UsesHook`. A JSX tag or hook
  call resolves to the declaration through barrels, aliases, `lazy()`/`dynamic()` and
  `await import()`, never to the barrel. What cannot be resolved (a component taken from a map, a
  prop used as a tag, `import(variable)`, an import that does not resolve) is an
  `UnresolvedReference` with its category and reason; packages are not nodes.
- **No new tools — the existing ones answer.** `find_symbol` finds components, hooks and files
  (kind filter `FrontendComponent`, `FrontendHook`, `FrontendModule`); `find_usages` lists the
  rendering/hook-using/importing members with file:line, tagged `[renders]`, `[uses-hook]`,
  `[imports]`, `[re-exports]`; `get_dependencies` and `impact_analysis` follow the new edges
  (impact groups them under `(frontend)`).
- **`slnmap-ts extract --no-structure`** and **`analyze-ts --no-structure`** skip the structure.
  An artifact without it (or a run with the flag) leaves the structure already in the graph alone.
- `slnmap-ts`: the artifact's additive `structure` section (`schemaVersion` stays 2).

### Known limits

- Not edges in this version: `React.createElement(Foo)` and a component passed as a prop
  (`component={Foo}`) — a reference, not a render; a component or hook declared inside another
  function (counted as `skippedLocal`); a hook defined as an object member.
- `slnmap viz` does not draw the frontend structure.

## 0.18.0

**Graph schema v3 → v4** (`edges.is_implicit`): the next `analyze` rebuilds the graph once; until
then `link` and `analyze-ts` refuse a v3 graph, and a server pointed at a v3 graph keeps working
without the new data (no `[implicit]` marks, no base-list, primary-constructor or field-type usages,
no `MapMethods` endpoints).

### Fixed

- **`MapMethods` registrations are extracted.** `group.MapMethods("files/{fileId:int}/preview",
  new[] { HttpMethods.Get, HttpMethods.Head }, Preview)` was skipped, so the route was missing from
  `list_endpoints`, `find_endpoint` and the linker. Each method in the modeled verb set
  (GET/POST/PUT/DELETE/PATCH) now becomes its own endpoint with the same handler, location and
  group prefix as `MapGet`. The methods may be string literals (any case), constants or
  `HttpMethods.*` fields, in an array, a collection expression or a local. A method outside the set
  (HEAD, OPTIONS, …) is counted as unresolved with that reason, as `[HttpHead]` on a controller is;
  so is a method list that is not known at compile time.
- **`find_endpoint` with a template applies the query's own constraints.**
  `/api/assignments/{assignmentId:int}` also returned `/api/assignments/user-options`: the query's
  `:int` hole bound any literal. It now binds only a literal the constraint accepts (`42` matches,
  `user-options` does not); a hole against a hole matches as before, and concrete paths are
  unchanged.
- **`find_endpoint` with an unconstrained hole lists literal siblings apart.** For
  `/api/orders/{id}`, when some endpoint has a parameter wherever the query has one, those are the
  matches; an endpoint whose literal segment fills a query hole (`/api/orders/status-options`) is
  listed after them under a label — it is a different route, and ASP.NET sends that literal path
  to it first. The header counts both (`3 endpoint(s) match '/api/orders/{id}' (+1 literal route(s)
  listed separately)`). When no endpoint has a parameter there, the literal routes are the matches,
  as before.
- **`find_tests_for_symbol` lists tests only.** A result is a method marked `[Fact]`/`[Theory]`
  (xUnit), `[Test]`/`[TestCase]`/`[TestCaseSource]` (NUnit) or `[TestMethod]`/`[DataTestMethod]`
  (MSTest) — or an attribute named like them (`[SkippableFact]`, `[UITestMethod]`), unresolved
  ones included — in a project of any name. Helpers (`ListAsync(...)`) and test-class constructors
  were listed as tests; they now appear only as the path a test takes (`— via
  OrderServiceTests.ArrangeAsync() → OrderServiceTests.AssignAsync(int, string)`). A graph that
  records no test attribute falls back to the old rule (every member of a project whose name
  contains "Test") and says so.
- **`find_tests_for_symbol` is nearest first, with the exact total and paging.** Results are
  ordered by hops, then name, each with its hop count (`[1 hop]`, `[3 hops]`), after a count per
  distance. Over 60, the header said "70 test member(s)" and the cap kept the first 60 by project
  and name — a test calling the symbol directly could be dropped while tests three calls away
  were shown. It now pages 60 at a time with an `offset` parameter, like `find_usages`.
- **`find_tests_for_symbol` on a type finds tests that use it through a field.** A test class
  holding `private readonly PlaceOrderValidator _validator;` (assigned in the constructor) and
  calling `_validator.TestValidateAsync(...)` in its tests returned only the constructor. The
  analyzer attributed a field's declared type to the containing class, not to the field, so
  nothing reading the field reached the type; it is now an edge from the field (from each field,
  for `private A _a, _b;`). `find_usages` and `get_dependencies` on a type list such a field as the
  user instead of its class. The walk also starts from the type's members, so a test that only
  calls a member reaches the type (`— via OrderBook.Place(string)`), in one query for all of them.
- **`find_implementations` pages.** It stopped at "100+ implementation(s) … refine" with no way to
  see the rest (an external interface can have hundreds of implementers). It now states the exact
  total and takes an `offset`, 100 per page, for solution and external types alike.
- **`find_usages` sees references in base lists.** A type argument of a base —
  `PlaceOrderResultDto` in `record PlaceOrderCommand(...) : IRequest<PlaceOrderResultDto>`, `Order` in
  `class OrderConfiguration : IEntityTypeConfiguration<Order>`, also nested
  (`IComparer<IReadOnlyList<Order>>`) and inside a framework base — is now a usage by the deriving
  type, at the base-list line. So is a type-parameter constraint (`where TRequest : IRequest<TResponse>`)
  and a delegate's signature. The analyzer used to drop them: the position has no enclosing member,
  and Roslyn answers with what contains the type. `impact_analysis` reaches these types too.
- **`find_usages` lists a direct base.** `class AppDbContext : DbContext, IAppDbContext` is a usage of
  `IAppDbContext` (tagged `[implements]`) and of `DbContext` (`[inherits]`), at the base-list line.
  Inherits/Implements edges now carry that location. With `includeImplementations` such a type is
  still counted as an implementation, not as a usage. `find_implementations` and
  `get_type_hierarchy` are unchanged.
- **`find_usages` sees primary-constructor parameters.** `class OrderExport(IAppDbContext context,
  IClock clock)`, a record's positional parameters and a nested type's primary constructor are usages
  by that type, at the parameter's line. A nested type's parameter used to be pinned on the outer
  type, and a top-level one was dropped.

### Added

- **Paging for `list_endpoints`.** An `offset` parameter, like `find_usages` and `find_symbol`:
  endpoint 101 onwards was unreachable without a narrower filter. The header gives the exact total
  and `showing 101-200 of 230`; the footer names the offset of the next page.
- **`find_usages` marks implicit usages.** A member that reaches a type only through `var` (a local,
  a `foreach` variable, an element read from a collection) or a target-typed `new()` is still listed,
  tagged `[implicit]`, with a legend line: the name is not written on the line shown. When the member
  also writes the name, that line is printed instead and the row is not tagged. Stored per edge
  (`edges.is_implicit`).

### Changed

- `IGraphStore`: new `TraverseAsync` overload taking several start ids (one recursive walk, each
  node at its shortest depth from any start). Code outside this repository implementing the
  interface needs updating.


## 0.17.0

Fixes and requests from running the tools on a large real codebase. **Graph schema v2 → v3**: the
next `analyze` rebuilds the graph once; until then `link` and `analyze-ts` refuse a v2 graph, and a
server pointed at a v2 graph keeps working without the new data.

`analyze-ts` still uses slnmap-ts 0.3.1 in this release: `--exclude` / `--exclude-tests` need the
next slnmap-ts and arrive with it (until then the extractor answers with an update hint).

### Fixed

- **`find_endpoint` and the linker apply route constraints.** A concrete segment no longer binds a
  parameter whose constraint rejects it: `/api/orders/status-options` used to return the
  `GET|PUT|DELETE /api/orders/{orderId:int}` routes too. Supported: `int`, `long`, `bool`, `guid`,
  `datetime`, `decimal`, `double`, `float`, `alpha`, `min`, `max`, `range`, `minlength`,
  `maxlength`, `length`, `regex(...)`, `required`; unknown or custom constraints keep matching. A
  miss names the same-shape endpoints a constraint rejected. In the linker, a constant frontend
  segment no longer links to such a route — that call can become an orphan (it was a wrong link),
  and some `PrecedenceResolved` outcomes become `Unique` with the same endpoint.
- **Optional, defaulted and catch-all route parameters.** Templates were cut at the first `?` or
  `#`, so `{id?}`, `{id:int?}` and regexes containing `?`, `#` or `{{ }}` never matched a concrete
  path and those endpoints were never linked. A trailing optional or defaulted segment may now be
  absent, and a last-segment `{*path}` takes zero or more segments, in `find_endpoint` and the
  linker. Some orphan calls become linked.
- **Route precedence follows ASP.NET.** In the linker, literal > complex segment or constrained
  parameter > parameter > catch-all, so `/api/orders/{orderId:int}` now beats
  `/api/orders/{slug}` for `/orders/42` (it was a set edge to both). A parameter ranks as
  constrained only when every constraint is a known one checked against the call's value; an
  unknown constraint keeps the pair a set edge.
- **Complex segments** (`{name}.{ext}`, `{name}.{ext?}`, `v{version}`, `{from}-{to}`) match a
  concrete segment right to left, as ASP.NET does, with their inline constraints applied
  (`v{version:int}` rejects `vnext`). Shapes that are not modelled keep the old answer.
- **`list_endpoints` prefixes with a hole** (`/api/files/{path}`) match parameters of any kind,
  including `{id?}` and `{*path}`; a catch-all endpoint matches every longer prefix.
- **Controller token positions** (`[controller]`, `[action]`) no longer shift when a parameter before
  them contains a `/` (a regex): analysis and queries split templates with one shared helper.
- **`find_usages` prints the line of the reference**, not the line where the containing member
  starts (a call, a field's type, a constructor parameter). Edges without a stored position (an
  older graph) print the member's line as before.
- **`get_type_hierarchy` shows base types and interfaces from packages and the framework.** A class
  implementing only an external interface read as "no base"; going up, external bases now appear as
  `[external] Namespace.IType<…> — from Assembly` (`[unresolved]` when the project isn't restored).
  `find_implementations` also accepts an external type's FQN, with or without its type arguments.
- **Generated files are recognised by their `// <auto-generated>` header**, as the C# compiler does,
  in `find_callers_of_external` and `find_unused_symbols` — not only by file name. An EF Core model
  snapshot (`Migrations/<Context>ModelSnapshot.cs`, written with a byte order mark) used to count as
  source and topped "Most-called targets". The file-name rules now match the compiler's too
  (`.generated.cs`, `.g.i.cs`, `TemporaryGeneratedFile_*`). Checked at query time: no re-analyze.
- **`invalid_parameter` / `missing_parameter` list the tool's real parameters.** `valid_parameters`
  now comes from each tool's advertised input schema instead of hand-written lists —
  `get_dependencies` kept answering `["fqn","direction","depth"]` after it gained `offset`.
- **`slnmap link` and `analyze-ts` update the graph in place** in one transaction instead of loading
  and rewriting the whole database through a full-size temp copy. On a 190 MB graph `link` went from
  about 18 s to under 1 s and `analyze-ts` storage from about 18 s to about 2 s; peak extra disk
  from about 380 MB to the WAL only. Results are identical. `link`'s "Elapsed" now covers the whole
  command.

### Added

- **The graph records the commit it was built from.** `analyze` and `analyze-ts` store the git
  commit, branch and dirty state (`git_*` / `frontend_git_*` meta keys; nothing without git).
  `slnmap status` shows `Backend commit: <sha> on <branch>`, and MCP answers start with a one-line
  stale-graph warning when HEAD has moved since.
- **Paging for `find_usages` and `find_symbol`.** An `offset` parameter, like `get_dependencies`
  (usages 51+ were unreachable). `find_symbol` reports the exact total instead of "20+ matches"; its
  description no longer says "up to 20".
- **By-convention mappings in `impact_analysis` and `find_usages`.** On a property or field, a
  separate section — never counted as dependents — lists DTO members a Mapster (`NewConfig`,
  `ForType`, `Adapt`, `ProjectToType`) or AutoMapper (`CreateMap`, `ReverseMap`) mapping may fill
  by name; members the mapping configures explicitly (`Map`, `Ignore`, `ForMember`) are named as
  such. Recognised by symbol, not by text.
- **`analyze-ts --exclude <glob>`** (repeatable) and an opt-in **`--exclude-tests`**; the summary
  reports excluded files and globs that matched nothing. Needs the matching `slnmap-ts` release.
- **`list_frontend_callsites` lists unresolved call sites by reason** (`unresolved`, `reason`,
  `offset`), with a count per reason. The resolved listing pages too (100 per page).

### Changed

- `IGraphStore`: `FindNodesAsync` gains an `offset` parameter; new `CountNodesAsync`,
  `ReplaceEdgesAsync` and `ReplaceNodesAsync` (in-place partial writes that can also remove meta
  keys). Code outside this repository implementing the interface needs updating.
- README: on Windows, close MCP clients before `dotnet tool update` — a running `slnmap serve` keeps
  the tool's files open.

## 0.16.0

Three requests from using the tools on a large real codebase. No schema change; the next `analyze`
does a full rebuild once, because the version changed.

### Added

- **`check`: an `ignore` list in the baseline file.** Some orphan calls are orphans by design: a BFF
  route the frontend framework serves itself, a static file. Listing them under `"ignore"` in
  `slnmap-baseline.json` (`"/api/auth/*"`, `"POST /api/seller-portal/*"`; `*` matches any run of
  characters, an optional leading verb narrows the entry) keeps them out of the baseline and out of
  the counts, which now read like `1 found, 1 ignored, 0 in baseline, 0 new`. `--update-baseline`
  keeps the list and leaves the calls it covers out of `orphans`. An empty entry is an error (exit 2).
- **`get_dependencies` pages instead of truncating.** A new `offset` parameter (default 0) walks a
  large result 50 items at a time; the header says `showing 51-100 of 230` and the footer names the
  offset of the next page. Items within a group are ordered by name so pages are stable.
- **`find_usages` can include implementations.** `includeImplementations` (default false) also
  counts usages of the types that implement or derive from the symbol, or of the matching member on
  each of them; a usage found only that way says `via <implementation>`. The default answer is
  unchanged.

### Changed

- CI and release workflows run on `ubuntu-24.04` explicitly (the `ubuntu-latest` label moves to
  Ubuntu 26.04 in November 2026), on Node 22, with `actions/checkout@v7`, `setup-dotnet@v6`,
  `setup-node@v7` and `upload-artifact@v7`.

## 0.15.1

Two correctness fixes found while evaluating slnmap against a large production solution. No schema
change; the next `analyze` does a full rebuild once, because the version changed.

### Fixed

- **Schema-v2 node facts were dropped on most read paths.** `GetNodesByFqnAsync`,
  `GetNodesByIdsAsync`, `GetNodesByKindAsync` and `FindNodesAsync` never selected the
  `accessibility` and `member_flags` columns, so every node they returned had both `null` whatever
  the database held. Only the startup load and the `find_unused_symbols` query read them. All node
  queries now read both columns when the v2 schema is present; a v1 database still gets the old
  7-column query.
- **`get_type_hierarchy` "up" no longer claims a type has no base when its base is external.** A
  type flagged `external-base` at analysis time (it derives from or implements something outside the
  solution, such as MediatR's `IPipelineBehavior<T,R>` or `ControllerBase`) used to print
  `(no base types or interfaces)`, the same line as a genuine root type. It now says the base is an
  external or framework type the graph does not model, and points at the source.
- **`find_symbol` with a `kind` filter capped at 20 like an unfiltered search.** A kind filter
  narrows the search at the source, so it cannot explode the way a bare substring search can. It
  now caps at 50; unfiltered searches keep the 20 cap and the same "refine your query" note.

## 0.15.0

A CI gate, and two linking gaps found by tracing every orphan call on a real codebase. No schema
change; the next `analyze` does a full rebuild once, because the version changed.

### Added

- **`slnmap check`** — a pull-request gate. It fails (exit 1) on anything **new** compared with a
  baseline you commit (`slnmap-baseline.json`): frontend HTTP calls no endpoint answers,
  project-level dependency cycles, and projects analyzed without a restore. `--update-baseline`
  accepts the current state, so an existing codebase adopts the gate as it is; `--fail-on` picks
  the enforced categories; a baseline entry is `VERB file template` (no line number), so moving
  code never creates a finding; entries that no longer occur are reported, never failed. Exit 2
  means the graph could not be checked (no database, older schema), distinct from "new problem".
  Under GitHub Actions each new finding is also an annotation on the changed file. Orphans are
  computed live, so `check` does not need `slnmap link` first.

### Fixed

- **An optional query string was folded into the path** (slnmap-ts 0.3.1). A template hole whose
  every value is empty or starts with `?` — `` `/items${q ? `?${q}` : ''}` `` and the like — became
  `/items{*}`, which matched nothing. It now folds to `/items?{*}` and links by its path.
- **A call site with a runtime-computed base URL never linked.** `` `${apiUrl}/api/sellers` ``
  arrives as `{*}/api/sellers`; the rest of the path is now linked like a relative call site and
  the link is marked `via dynamic-base path` wherever links are listed (`list_frontend_callsites`,
  `find_endpoint`, `impact_analysis`, `slnmap link --verbose`). A no-match stays an unmarked
  orphan; a holes-only template (`{*}/{*}`, a catch-all proxy) is still never linked.

## 0.14.2

A performance fix for a regression in 0.14.1. No schema change; the next `analyze` does a full
rebuild once, because the version changed.

### Fixed

- **`find_endpoint` and `impact_analysis` were much slower in 0.14.1** when the answer listed a
  frontend caller. To mark inferred links (`via prefix-stripped path` / `via
  token-transformer-tolerant match`), every call site in the graph was relinked on each call, a cost
  that grew with the number of call sites. Only the call sites shown are
  linked now, and nothing is linked when no inferred link is possible (no absolute-URL call site
  and no token transformer registered). Answers are byte-identical to 0.14.1.

### Changed

- The linker prepares each endpoint's route once instead of once per call site, so
  `list_frontend_callsites`, `find_orphan_calls` and `slnmap link` are about 2–3× faster on large
  graphs, with identical results.

## 0.14.1

Honesty and polish follow-ups to 0.14.0. There is no schema change; the next `analyze` does a full
rebuild once, because the version changed.

### Fixed

- **`slnmap watch` never saw a save on macOS.** The `Watching:` line was printed before the file
  watcher had started. FSEvents takes a moment to start on macOS, so a save made right after the
  line was lost. The line now appears only once the watcher is live. The watcher also follows a
  symlinked solution directory to its real path (macOS temp folders are under `/var` →
  `/private/var`). Found by the new macOS CI leg.
- **Controllers whose route attributes don't resolve were called "conventionally routed".** A
  controller with `[Route]`/`[Http*]` written on it whose attribute types don't bind (usually an
  unrestored project) is now reported as "route attributes present but unresolved". It is counted
  in the `analyze` summary and noted by `list_endpoints`, and is never described as a different
  routing system.
- **Two identical refusals on one action counted once.** Two `[HttpHead]` attributes are two
  unmodeled routes again, as in 0.13.x.
- **`find_unused_symbols` with a project `scope`** silently skipped symbols it couldn't attribute
  to a project (no source file, or a file outside every project directory, such as a linked
  file). It now reports how many it couldn't attribute.

### Added

- **Stale restores are detected.** A package declared in the project file that
  `project.assets.json` doesn't list (added since the last restore) is reported as "restore is out
  of date", in `analyze`, `status`, every MCP answer and `slnmap doctor`. Only unconditional,
  literal `PackageReference` items count, so the check never guesses. It found zero false
  positives across every restored solution it was tried on.
- **Inferred frontend links are marked everywhere.** `impact_analysis` and `find_endpoint` now show
  `via prefix-stripped path` / `via token-transformer-tolerant match` on a link the linker
  inferred, as `list_frontend_callsites` already did. They also note when the stored links may be
  older than the graph.
- **CI runs on macOS** too (Ubuntu, Windows, macOS).

### Changed

- **`find_circular_dependencies(scope: namespace)` is much faster** on large graphs, with
  identical output.
- Equal counts in `impact_analysis` and `get_architecture_overview` are now listed in a fixed
  order.

## 0.14.0

Four new MCP tools (15 -> **19**), honest handling of route conventions, and a fix for projects
that were analyzed silently without their dependencies. **The graph schema changes (v1 -> v2):**
the next `slnmap analyze` rebuilds an existing graph automatically. No other action is needed.

### Added

- **`find_unused_symbols`**: public and internal types and members that nothing in the solution
  references. The output leads with a caveat: zero static references is not dead code
  (reflection, serialization, DI-only, framework-invoked, external consumers). Overrides,
  interface implementations, entry points, test projects and generated files are excluded and
  counted. Types deriving from a framework base are listed separately, as lower confidence.
  `scope` takes a project name or `all`; `kind` is an optional filter.
- **`get_attribute_usages`**: where an attribute is applied (types, members, parameters and return
  values attributed to their member, assembly-level attributes to the project), grouped by project
  with file:line. Accepts a short or fully qualified name, with or without the `Attribute` suffix
  or brackets. A short name matching several attribute types lists them instead of guessing.
  Works for framework attributes (`[Authorize]`, `[Obsolete]`, `[HttpPost]`).
- **`get_di_registrations`**: what the DI container is wired with, as `service -> implementation
  [lifetime]`, read from `Microsoft.Extensions.DependencyInjection` calls in your source. Covers
  `AddScoped`/`AddSingleton`/`AddTransient`, including `TryAdd*` and keyed forms (the key is
  shown), `typeof` and open-generic forms, factories, instances, `AddDbContext`/
  `AddDbContextFactory` and `AddHostedService`. A registration whose types can't be read
  statically (a `ServiceDescriptor`, `Replace`, `TryAddEnumerable`, a runtime `Type`) is listed
  separately as unrecognized, never dropped.
- **`find_callers_of_external`**: where the solution calls into a package or the framework.
  Matches by namespace prefix (`Microsoft.EntityFrameworkCore`) or assembly name. Counts come
  first (call sites, callers, most-called targets), then callers by project with what each calls.
  It is the only tool that looks outside the solution. Calls from generated files are counted but
  not listed.
- **`slnmap analyze --route-prefix <prefix>`** (also on `watch`): states a route prefix your app
  adds to every attribute-routed controller at startup in a way static analysis can't see
  (typically an `IApplicationModelConvention`). It is applied to controller endpoints only,
  recorded in the graph, shown by `status`, and every affected endpoint is marked
  `[prefix: user-supplied]` in tool output. Changing or removing it forces a full re-analysis.
- **Token-transformer-tolerant route matching.** When the solution registers a
  `RouteTokenTransformerConvention` (for example one that slugifies `[controller]`/`[action]`),
  `find_endpoint` and `slnmap link` fall back to comparing only the token-derived segments while
  ignoring `-`/`_`. It is tried last, never preferred over a literal match, and always marked
  (`via token-transformer-tolerant match`).
- **Projects analyzed without their dependencies are now disclosed.** A project whose restore
  never ran or failed used to load with no references and no warning, so every framework type was
  unresolved and its results were silently wrong (one real solution showed 0 endpoints before
  `dotnet restore` and 6 after). Each project is now checked on every run. It is reported when it
  has no resolved references (SDK 10), when it is SDK-style and has no `project.assets.json`
  (SDK 9 still resolves the framework, but every NuGet package is missing), or when its restore
  recorded errors. A restored `UseArtifactsOutput` layout is recognized. You see it
  as a warning, in the `Projects:` line of `analyze`, in `status`, and in a one-line warning at the
  top of **every MCP answer**. `slnmap doctor` gains a **Projects restored** check. Restoring
  changes no source file, so a change in restore state now forces a full re-analysis.

### Changed

- **Route-convention disclosure is wider and persistent.** v0.13.1 warned about
  `MvcOptions.Conventions.Add(IApplicationModelConvention)` only. Now the
  `IControllerModelConvention`/`IActionModelConvention` overloads, `Insert`, and conventions
  applied as attributes are also detected. They are counted in the `analyze` summary, stored in
  the graph, and noted by the endpoint tools (`list_endpoints`, `find_endpoint`, linker
  disclosures): served routes may differ. Conventions are never interpreted.
- **Graph schema v2.** New per-file fact tables (external calls, DI registrations, attribute
  usages, disclosures), plus symbol accessibility and member flags. An existing v1 graph is
  rebuilt on the next `analyze`. `link` and `analyze-ts` refuse a v1 graph and ask you to re-run
  `analyze` first. `serve` still answers from a v1 graph, but the four new tools ask for a rebuild
  rather than answer from missing data.
- **Graph size and analysis time.** The new facts make the database larger: +41% on eShopOnWeb
  (1.55 -> 2.18 MB), and cold analyze on eShopOnWeb is +6.5%. Incremental re-analysis is unchanged. See [BENCHMARKS.md](BENCHMARKS.md).
- **A constructor that calls only external code is now a graph node.** Before, a constructor became a
  node only by calling something in the solution. Recording its external calls needs a caller, so
  such constructors now appear (one extra node and edge on the RealWorld sample, for example).

### Fixed

- **Disclosure counters reset to zero on every incremental run.** The unresolved-endpoint,
  conventional-controller, Razor Pages and controller-like counts were summed over only the
  documents a run re-walked, so any incremental `analyze` (and every `watch` save) overwrote them
  with zero. They are now derived from the whole merged graph.

### Notes

- `--route-prefix` is added to every controller template, including one declared absolute (`/x`
  or `~/x`), which ASP.NET would not combine with a convention prefix. slnmap does not keep that
  distinction in stored templates yet.
- A restore that is merely stale (a package added since the last restore) is not detected: the
  framework resolves, and only that package's types are missing.

## 0.13.1

### Fixed

- **The cross-stack linker never tried a base-path-stripped fallback for absolute-URL call
  sites**, so a backend that mounts its controllers WITHOUT the conventional `/api` prefix (the
  real `gothinkster/aspnetcore-realworld-example-app` shape — `[Route("user")]`, not
  `[Route("api/user")]`) linked 0/22 real call sites even though the identical dev build linked
  22/22 against a synthetic endpoint set. `CrossStackLinker` now also tries the call site's path
  with the configured `--base-path` prefix (default `/api`) stripped from its front, but only as a
  **sequential fallback** — never preferred over a match the as-authored path already found. Any
  link made this way is visibly marked, never indistinguishable from a literal one: `slnmap link`'s
  summary and `--verbose` per-call-site lines, and `list_frontend_callsites`'s per-row status, all
  show `via prefix-stripped path`. If BOTH the as-authored and the stripped path independently
  match, that's disclosed as a `SetEdge` with an `AmbiguityReason` (reusing the existing
  prefix-ambiguous shape from v0.12.3) rather than silently preferring one. `--base-path ""`
  disables the fallback entirely, matching the existing relative-path opt-out contract. Verified
  against the real `gothinkster` pair: 18/22 after this fix alone (see next item for the remaining
  4).
- **Controller-action extraction silently skipped real ASP.NET Core "POCO controllers"** — a
  controller class with NO `ControllerBase` inheritance at all, discovered by ASP.NET's own
  name/attribute convention instead (`gothinkster/aspnetcore-realworld-example-app`'s actual
  `UserController`/`UsersController`, backing the last 4 of the 22 real call sites above). The
  existing syntactic prefilter (`the containing type declares a base list`) was sound as a cost
  optimization but excluded this real, supported shape entirely — not even counted as unresolved.
  Widened: a base-list-less class is now also checked for cheap syntactic controller-ish signals
  (name ends in `Controller`, or an `[ApiController]`/`[Route]`/`[Controller]` attribute on the
  class, or an `[Http*]` attribute on any member); if any apply, the existing semantic
  `ControllerEndpointFacts.IsController` check now also recognizes ASP.NET's real POCO-controller
  convention (public, concrete, non-generic, name/attribute-based, respects `[NonController]`).
  Checked against a large production solution to confirm zero added false-positive
  risk. A class that looks controller-ish syntactically but still fails the semantic check (e.g.
  it isn't `public`) is now disclosed — a new counted `ControllerLikeClassesUnrecognized`
  category, surfaced in `slnmap analyze`'s summary and in MCP query results — never silently
  invisible. Verified against the real corpus: **22/22 call sites now linked, all 22 carrying the
  prefix-stripped/host marker.**

### Added

- **Honesty warning for `MvcOptions.Conventions.Add(...)`**: a call registering an
  `IApplicationModelConvention` (checked by the real parameter type, never receiver name) now
  emits a disclosed warning — route templates can be mutated by such a convention at runtime, in a
  way static analysis can't see, and slnmap does not interpret convention implementations. Purely a
  type check; nothing about the convention's actual behavior is inferred or guessed.
- **`ControllerLikeClassesUnrecognized`** stat, threaded through `AnalysisStats`, the CLI's
  `analyze` summary, and `list_endpoints`/MCP no-endpoints disclosures.

### Notes

- `CallSiteLinkResult.ViaPrefixStripped` is new API surface for anything consuming
  `CrossStackLinker.Link` results directly.

## 0.13.0

### Fixed

- **slnmap-ts 0.3.0: a verb-named call through a locally-declared wrapper function was always
  reported `unrecognized-callee`**, even when the wrapper cleanly forwarded its own parameter into
  a real HTTP client call one level down (``requests.get: url => superagent.get(`${API_ROOT}${url}`)``)
  — the dominant real-world shape for any non-toy React codebase, and arguably more common than
  calling `fetch`/`axios` inline at every call site. Confirmed against
  `gothinkster/react-redux-realworld-example-app`'s actual, unmodified `agent.js`: **0/22 real
  call sites resolved before this fix.** `resolveHttpWrapper` (detection.ts) now traces exactly
  one level of such indirection, but only when it can be proven safe: the wrapper is const-rooted,
  its body is a single clean forwarding expression (no branches, no reassignment), and its own
  parameter is provably referenced inside the recognized inner call's URL argument
  (`fetch`/`axios.*`/an `axios.create()` instance/a bare `axios` or `superagent` import, including
  the real-world `superagent-promise` promisification wrapper). Anything less clear-cut — a
  branch, an unrelated URL, a destructured parameter, no parameter forwarding at all — still falls
  back to the existing disclosed `unrecognized-callee`, never a guess. **After: 22/22 resolved,
  100% coverage**, verified via `git stash` before/after on the identical checkout, through the
  real `slnmap analyze-ts` CLI.
- **slnmap-ts 0.3.0: a wrapper's own internal HTTP-client call was independently double-counted as
  a spurious second call site** — found while building the fix above. The whole-file walk visits
  every call expression in a source file, including the ones living inside a wrapper's own
  implementation; without care, the `superagent.get(...)` call inside `requests.get`'s own body
  got classified on its own terms too (its bare parameter never resolves alone), producing an
  unrelated extra `unrecognized-callee`/`runtime-computed-segment` record for what is really
  wrapper-internal plumbing. Fixed with an upfront discovery pass
  (`collectWrapperInternalCalls`) that identifies every confirmed wrapper's inner call and
  excludes it from independent classification.
- **The cross-stack linker never recognized an absolute-URL call-site template**, so a resolved
  frontend call site built from an `API_ROOT`-style base URL (`https://host/api/...` — the real
  `gothinkster/react-redux-realworld-example-app` shape, resolvable at all only once slnmap-ts
  0.3.0's fix above lands) could never link to a relative backend endpoint.
  `RouteTemplate.Normalize` collapsed a leading `//` to `/` but never recognized or stripped the
  `scheme://host` prefix ahead of it, leaving a segment-count mismatch `RouteTemplate.Matches` always rejects
  before any string comparison happens. Fixed: `RouteTemplate.TrySplitAbsoluteUrl` cleanly
  separates `scheme://host` from the path — anchored to strings that START with a scheme, so an
  ordinary relative call site that happens to carry an embedded absolute URL inside its OWN query
  string (`fetch('/redirect?to=' + encodeURIComponent(url))`) is completely unaffected, verified
  with an explicit regression test. An absolute-URL call site is now matched by path only (no
  base-path-prefix guessing — an absolute URL already specifies its own root). A host that can't
  be cleanly isolated (an empty host, `https:///foo`) is disclosed via a new outcome rather than
  guessed at either way.

### Added

- **`CallSiteLinkResult` now carries `Host`** — populated whenever a call site's template is a
  well-formed absolute URL, regardless of link outcome. A call site to a genuinely different,
  external API still links purely by path when its path skeleton-matches; its (mismatched) host
  is surfaced rather than silently hidden — visible in `slnmap link --verbose`'s per-call-site
  lines, the `find_orphan_calls` MCP tool (new `ambiguous-host` category), and
  `list_frontend_callsites`'s `[host: ...]` annotation.

### Verified

- The absolute-URL fix confirmed against the real corpus: all 22 resolved call-site templates
  from `gothinkster/react-redux-realworld-example-app`'s actual `agent.js` (slnmap-ts 0.3.0) link
  (22/22, all carrying `Host`) against a synthetic endpoint set built from their own paths. The
  real backend (`gothinkster/aspnetcore-realworld-example-app`) still cannot be built in this
  environment (pins .NET SDK 10.0.302; a pre-existing, independently-reproduced constraint,
  unrelated to this fix) — the real end-to-end `analyze` → `analyze-ts` → `link` chain against the
  true backend remains unverified pending that SDK becoming available.

### Notes

- **slnmap-ts 0.3.0: only one level of wrapper indirection is traced** — a wrapper calling a
  wrapper calling a wrapper is not resolved (falls back to `unrecognized-callee`, same as before
  this release), a known and declared limitation, not attempted here.
- **Protocol-relative URLs (`//host/path`, no explicit scheme) are not recognized as absolute** by
  the linker fix above — only an explicit `scheme://` prefix is detected. Not observed in the real
  corpus checked so far.

## 0.12.3

### Fixed

- **The cross-stack linker double-prefixed call sites whose own path already included the base
  path**, reporting `NoSkeletonMatch` on every one — including byte-identical literal paths (a
  frontend `fetch('/api/orders')` against a real `/api/orders` endpoint). The linker
  unconditionally prepended its `/api` base-path prefix before matching; a call site that already
  carried the prefix (any codebase that doesn't route it through an axios `baseURL` — a bare
  `fetch()`/`XMLHttpRequest` call, or any client without base-URL config) got matched as
  `/api/api/orders`, which can never skeleton-match `/api/orders` — different segment count,
  rejected before any string comparison happens. Confirmed present, unchanged, in every published
  version through 0.12.2, and not caught by prior field trials because their codebase's own
  convention (axios `baseURL` absorbs the prefix, call sites never carry it literally) never
  exercised the failing shape. Fixed by trying both the call site's raw path and its
  prefixed path as independent match candidates: if exactly one matches, link through it as
  before (no change for the already-working case); if both independently match a real endpoint,
  that's disclosed as a set edge with its own reason rather than silently guessing; if neither
  matches, `NoSkeletonMatch` as before.

### Added

- **`slnmap link --base-path <prefix>`** — the base path is now configurable (default `/api`,
  matching prior behavior). Pass `--base-path ""` to disable it entirely for a codebase whose
  call sites already carry their full path.

## 0.12.2

### Fixed

- **Two real cross-stack-linker/TS-extractor bugs, caught by the same pre-launch discipline that
  found v0.12.1's linker bug** — a foreign-pattern trial deliberately outside the tool's usual
  React+.NET test corpus. Neither reaches the published RealWorld sample or a production frontend;
  both are confirmed exact-match (reported == persisted) on both before and after this fix.
  - A fluent method chain (two HTTP-verb-named calls on one statement, e.g. an Express
    `app.use(...).get(A).get(B)` route-registration idiom) reported byte-identical position data
    for every link, silently collapsing the second call site into the first downstream. Fixed by
    anchoring each link's position to its own callee name instead of the whole chain's start.
  - A `+`-built URL argument on an unrecognized HTTP-client receiver (e.g. Angular's
    `this.http.post('/x/' + id + '/y', ...)`) was silently dropped instead of disclosed whenever
    it didn't fully constant-fold — the same free pass a template literal already got, now
    extended to string concatenation. A new `string-concatenation` unresolved category covers the
    equivalent case on a recognized client (`axios.get(base + '/users')`). Disclosure only, by
    design — a non-constant concatenation operand is still never resolved to a template.

### Added

- **`analyze` now detects and discloses two previously-silent gaps** instead of reporting a clean
  "0 skipped": `.razor` files present on disk (Blazor component markup is not analyzed — a
  file-system-level check, since Roslyn's own document set unreliably excludes them) and Razor
  Pages (`PageModel`-derived classes with `OnGet`/`OnPost`/... handlers — route by file location,
  a different routing system, disclosed the same way conventionally-routed MVC controllers
  already are). Neither is modeled; both are now honestly counted, with a note on `analyze`'s
  summary and the same disclosure `find_endpoint`/`list_endpoints` give conventional routing.

## 0.12.1

### Fixed

- **The cross-stack linker no longer reports false ambiguity between unrelated,
  literal-anchored routes.** Caught by a pre-launch field trial on a second, larger codebase:
  cross-position literal absorption produced false ambiguity edges, and `impact_analysis`
  over-reported blast radius on the affected sites. `RouteTemplate.Matches` treated a hole
  absorbing the other side's literal as independently excusable at each segment position,
  regardless of direction — so two completely unrelated routes could coincidentally
  skeleton-match when a call site's hole absorbed one endpoint's literal at one position while
  that same endpoint's hole absorbed a different call-site literal at another position. Absorption
  is now required to run in one direction per comparison; genuine fan-out and route-precedence
  shapes are unaffected. Re-measured on the field-trial pair: the false set-edges
  resolve to their one correct endpoint; linked/disclosed totals are unchanged either
  way — this corrects **how** call sites resolve, not whether they do.

## 0.12.0

### Added

- **`slnmap link`** — the cross-stack linker, the final piece of the frontend-analysis project.
  Joins every `FrontendCallSite` (0.11.0) to the C# `Endpoint` (0.7.0/0.8.0) it actually hits, via
  a new `CallsEndpoint` edge: exact verb matching (an honestly-unresolvable verb is disclosed,
  never guessed), route-precedence tie-breaking scoped to the one case it's actually knowable (a
  literal call site beats a parameterized sibling endpoint — the same way ASP.NET's own router
  would, not a general precedence engine), and a truthful set edge for real runtime fan-out and
  irreducible ambiguity alike — never a guessed single link. Full recompute every run (drops and
  rebuilds every `CallsEndpoint` edge), cheap even at real scale. Every call site lands in exactly
  one of six disclosed outcomes; nothing is ever silently dropped.
- **`impact_analysis` and `find_usages` now continue through a C# handler's endpoint to its
  frontend callers** once `slnmap link` has run — "what breaks in the React app if I change this
  handler?" is a real, checkable answer from the same tool, not a separate query. `find_endpoint`
  gained a "Called from the frontend by:" line for the same reason.
- **`find_orphan_calls`** and **`list_frontend_callsites`** — two new MCP tools (13 → 15).
  `find_orphan_calls` groups unlinked call sites by exact reason: no endpoint resembles this path
  at any verb, an endpoint shares the exact route under a different verb (named in the message,
  e.g. `"no POST registered; GET /api/Customers exists"`), or the extractor genuinely
  couldn't determine the verb. Both tools compute live against the current graph, so they're
  never stale even between `slnmap link` runs.
- **A staleness note on `analyze`/`analyze-ts`** when stored `CallsEndpoint` edges may now be
  older than the graph — one line, informational, pointing at `slnmap link`.

### Field-trial results

Re-measured on public code with Slnmap 0.16.0, so anyone can reproduce them:

- **RealWorld** (gothinkster's ASP.NET Core backend and React/Redux frontend): 22 of 22 frontend
  call sites link; none is disclosed.
- **OrderTracker** (slnmap's demo app): 6 of 7 call sites link. The seventh is disclosed under
  `verb-mismatch`: `ReportsDialog.tsx` sends `POST /api/reports`, and the backend registers only
  `GET /api/reports`. The message names that `GET` registration, so the fix is obvious.

### Notes

- **`slnmap link` requires both `slnmap analyze` and `slnmap analyze-ts` to have run first**, and
  should be re-run after either one changes the graph — a re-analyze wipes and rebuilds the
  Endpoint/FrontendCallSite populations it draws edges between, so previously-computed links no
  longer describe the current graph until `link` runs again.
- **The route-precedence rule is deliberately narrow**: literal-beats-parameter only when the
  call site's own segment is a known, concrete value. When it's genuinely unknown (a
  runtime-chosen value), every matching endpoint gets a truthful set edge rather than a guess —
  the same treatment as real fan-out, by design; the linker does not distinguish the two.
- **No general ASP.NET route-precedence engine** (constraint-type ranking beyond literal-vs-hole,
  catch-all routes, custom `IRouteConstraint`s) — the field-trial data never needed one.

## 0.11.0

### Added

- **`slnmap analyze-ts <frontend-root>`** — frontend HTTP call sites now land in the same code
  graph as your C# code. Walks a TypeScript/React project with the TypeScript Compiler API (via
  the companion [`slnmap-ts`](https://www.npmjs.com/package/slnmap-ts) npm package) and resolves
  each call site to a route template, deterministically: literal strings, `const`-through-barrel
  re-exports, `API_ROUTES`-style object properties, and template literals with a mix of
  const-folded segments and genuinely runtime holes (rendered as an anonymous `{*}`). Detection
  covers axios instances (`axios.create()`, tracked by declaration through however many
  re-export/rename hops) and the ambient global `fetch` (never a locally shadowed one). Two new
  node kinds, `FrontendCallSite` and `UnresolvedCallSite` — zero database schema changes (`kind`
  is a plain `TEXT` column; an older `slnmap` binary reading a newer graph degrades unknown kinds
  to `Unknown` instead of crashing, the same forward-compatibility contract `Endpoint` shipped
  under in 0.7.0).
- **The unresolved bucket is disclosed, not hidden**, across six named categories
  (`dynamic-base-url`, `runtime-computed-segment`, `non-constant-identifier`,
  `unrecognized-callee`, `dynamic-import-or-indirection`, `resolution-depth-exceeded`) — every
  call site the extractor can't resolve statically is counted and labeled with why, never
  silently dropped and never guessed. `analyze-ts --verbose` prints the per-category breakdown
  alongside the resolved/unresolved summary line.
- **Node 18+ required for `analyze-ts`** — checked explicitly, with a clean, actionable message
  (not a stack trace) if missing. The `slnmap-ts` package itself is fetched automatically via
  `npx` on first use (a local/global install is preferred first if one exists, for
  air-gapped/CI setups) — nothing to install by hand beyond Node itself.

### Field-trial results

Verified across 4 codebases before shipping — two independent, real production snapshots of the
same application (~2 weeks/one refactor apart), a frontend-only static site, and a deliberately
foreign public sample (plain JavaScript, no TypeScript at all, a third HTTP client library):
**zero false positives anywhere.** 95.0% and 95.5% of call sites resolved on the two real-app
snapshots respectively — consistent across time, not a one-snapshot fluke. One real gap found and
fixed pre-release: `superagent`'s official `.del()` method name for DELETE was not in the
recognized verb set, silently invisible rather than merely unresolved.

### Notes

- **This is the extraction half only — cross-stack linking (matching a frontend call site to the
  backend `Endpoint` it hits) is not in this release.** Both node populations now live in one
  graph, and the route-template normalizer needed for the eventual join (`RouteTemplate`,
  shipped under `find_endpoint` since 0.7.0) is already verified byte-compatible between the two
  producers — but nothing today draws the edge between them. That's next.
- **Monorepo / TypeScript project-references tsconfigs are not yet field-verified.** Every
  project exercised so far uses a single, flat `tsconfig.json`. The loader understands
  `references` in principle (`ts.parseJsonConfigFileContent`), but this has not been run against
  an Nx/Turborepo-style setup.
- **A URL built from a helper function's own parameter is correctly counted unresolved, not
  guessed from its callers** — resolution is call-site-local by design; tracing every call site
  of a shared helper to see what its callers pass is a different, larger feature (interprocedural
  analysis), not attempted here.

## 0.10.0

### Added

- **`slnmap watch <solution>`** — the roadmap's top item, shipped. Analyzes once, keeps the
  Roslyn `MSBuildWorkspace` resident, and re-analyzes on every file save. The expensive part of a
  re-run was never the analysis — it was reopening the workspace (~90% of the cost, measured) —
  so watch pays it once: a one-file semantic change on a 10-project solution (eShopOnWeb) lands
  in the database in ~1 s (`re-analyzed 1 file(s) in 0.93s … saved in 0.17s`), versus a full
  workspace reload for run-and-exit `analyze`. Each batch prints one line with the re-analysis
  time, graph size, and save time; Ctrl+C exits cleanly.
- **Designed to run beside `slnmap serve`** — the server reads the same database file and
  survives the atomic save swap mid-query (pinned by test before watch existed), so a connected
  agent's answers stay fresh while you type.
- **Honest fallbacks, no guessing**: `.cs` content edits ride the warm path; structural changes
  (`.csproj`/`.sln`/`.slnx`/`.props`/`.targets`/`global.json`) and brand-new files trigger an
  *announced* full workspace reload — csproj glob semantics make in-snapshot document membership
  a guess, and Slnmap doesn't guess. The reload itself stays hash-incremental. Editor save storms
  are debounced (400 ms) and coalesced; a failed batch warns and keeps watching; saves are
  skipped entirely when the graph is unchanged (a whitespace-only save costs milliseconds).

### Changed

- The analysis core is now shared between the cold path (`analyze`) and the resident path
  (`watch`) — one implementation, two entry points. Cold-path behavior is unchanged (same graph,
  same incremental planner, same warnings).

### Notes

- The resident workspace holds compilations in memory — expect hundreds of MB on very large
  solutions. Watch is an opt-in dev-loop verb; `analyze` remains the CI/one-shot path.
- On very large graphs (100k+ edges) the database save dominates the loop (~7 s measured);
  a delta-save is the documented fast-follow.

### Upgrading

Nothing required — existing databases keep working, and `watch` picks up an existing
same-version database exactly like `analyze` does.

## 0.9.0

### Added

- **Enum members are first-class graph nodes** (#13) — new kind `EnumMember`. Every member
  materializes via the declaration walk, referenced or not (the census-consistency concern that
  kept them unmodeled), and usage sites produce `References` edges to the member itself — so
  `find_usages`/`impact_analysis` answer at `MyEnum.Value` granularity, the same "who uses this
  domain value" question v0.6.1 answered for consts. The enum-TYPE edge is unchanged; member
  granularity is additive. Enumerants are deliberately NOT labeled `Field`, keeping field
  censuses honest.
- **Event usage is tracked** (#8) — `+=`/`-=` subscription sites and `Event?.Invoke(...)` raising
  sites now produce `References` edges to the event node. `find_usages` on an event finds its
  subscribers and raisers (previously: "No usages found" for every event, as observed on
  eShopOnWeb's `RefreshBroadcast.RefreshRequested` — now returns its two subscription sites and
  the raiser exactly). Both fold into `References`, consistent with the field/const precedent.
- **`typeof()` inside assembly-level attributes produces a reference** (#11) — attributed to the
  project node (the assembly IS the project), so
  `[assembly: HostingStartup(typeof(MyStartup))]` makes `impact_analysis(MyStartup)` answer
  honestly instead of "nothing depends on it".

### Verified, no change needed

- Generic type arguments to **external** framework methods (`UseMiddleware<T>()`, #9) already
  produce edges — the issue's reconstructed repro does not reproduce on current code; a pinning
  test now guards the behavior permanently.

### Known limits

- Removing an assembly-level attribute leaves its project-sourced reference edge until the next
  full re-analysis (project nodes have no file for incremental eviction to key on). Adding one is
  incrementally correct.

### Upgrading

Just re-run `slnmap analyze` — the tool-version check forces the one-time full rebuild; enum
members and event edges appear after it.

## 0.8.2

### Fixed

- **`analyze` progress no longer floods redirected/CI output** (#16). The single-line progress
  display relies on carriage-return rewrites that only work on a live terminal — captured output
  (logs, CI, `Tee-Object`) got one line per analyzed document, thousands per run. Redirected
  stderr now prints milestone lines only: the first report of each stage plus every 10%.
  Interactive terminals are unchanged.
- **`viz` no longer stacks edge-count labels between the same node pair** (#17). Multiple edge
  kinds between two projects (either direction) drew straight overlapping lines with unreadable
  overlapping counts at the collapsed level; parallel bundles now curve apart so both the lines
  and their labels are legible.

## 0.8.1

### Changed — MCP failures are now machine-checkable (#15)

Production feedback from MCP-server operators (the r/mcp launch thread) reshaped how tool
failures reach the model. Success payloads are untouched — correct calls see zero difference.

- **Failures return as normal tool results, never protocol-level `isError`** (clients render
  isError inconsistently; a plain result always reaches the model). The payload is a small JSON
  object with `status`/`code`/`message`/`hint`, the offending parameter, and the valid parameter
  list — state a model can act on, not an exception string. Codes: `invalid_parameter` /
  `missing_parameter` (hint `fix_call`) and `internal_error` (hint `retry`, with the
  re-run-analyze remediation). "Not found" deliberately stays a normal prose answer with
  suggestions — zero results is an answer, not a malfunction.
- **Wrong-parameter calls are corrective now**: `find_usages(symbol: …)` used to return the
  opaque `"An error occurred invoking 'find_usages'"` with the real cause visible only in the
  server's stderr; it now returns
  `unknown parameter 'symbol' — this tool takes fqn (required, string)` plus the machine fields.
- **Unknown arguments are no longer silently dropped.** Previously, a wrong parameter name on a
  tool whose parameters are all optional (e.g. `get_project_dependencies(projekt: …)`) ran with
  defaults and returned the full unfiltered result — a failure shaped exactly like a success.
  Now a hard, corrective failure.
- **Sanitization is structural**: every tool call flows through one wrapper; stack traces, file
  paths, and internal type names can never reach a payload (full detail still goes to stderr for
  humans). Validation runs against each tool's own advertised schema, so messages can't drift
  from the contract.
- **Every tool description now carries one concrete example invocation** (`Example: {…}`), and
  the test suite executes each example against a real analyzed graph — an example can never rot.
- Fixed: `slnmap serve` against a corrupt/non-Slnmap database file now fails with the same clean
  two-line message `status`/`viz` use, instead of crashing with a raw unhandled exception.

### Upgrading

No action needed — the graph format is unchanged; only tool-failure payloads and descriptions
changed. Re-analysis is forced by the version check as usual on your next `slnmap analyze`.

## 0.8.0

### Added

- **Attribute-routed ASP.NET Core controllers now produce `Endpoint` nodes.** Public ordinary
  actions on non-abstract `ControllerBase`-derived classes — including base classes reached
  through package metadata (Ardalis.ApiEndpoints works out of the box) — become
  `VERB /route/template` nodes with the same shape, edges, MCP tools, and incremental behavior as
  Minimal-API endpoints (v0.7.0). Composition follows MVC's own selector semantics: class-level
  `[Route]` (nearest declared or inherited; multiple = one route each), templated
  `[HttpGet("…")]`/`[Route("…")]` attributes each yield a route, bare verb attributes constrain
  them or ride the class template, absolute (`/…`) templates override, and
  `[controller]`/`[action]`/`[area]` tokens substitute with MVC's conventions (`Controller`/
  `Async` suffix stripping). Duplicate verb+template collapses onto one node across both
  extractors.
- **Conventionally-routed controllers are detected and disclosed, never silently absent**: a
  controller with no route attributes anywhere in its inheritance chain is a different routing
  system (`MapControllerRoute`), not an extraction failure — the analyze summary, a per-class
  warning, and a `list_endpoints` note all say so, so "0 endpoints" on an MVC codebase is never
  a mystery.
- Deterministic-or-declared, as always: verb-less attribute-routed actions, actions declared on
  abstract controllers, unknown route tokens, and verbs outside the modeled set
  (`HEAD`/`OPTIONS`/`AcceptVerbs`) are counted and reported with reasons.

### Known limits

- A route registered with an identical verb+template in two **different files** can lose one of
  its `HandledBy` edges under *incremental* re-analysis (full analysis is unaffected). ASP.NET
  itself rejects such duplicates at request time, so real codebases don't ship them; documented
  for completeness.
- Conventional routing (`MapControllerRoute` patterns) and Razor Pages remain unmodeled —
  detected and disclosed where applicable, as above.

### Upgrading

Just re-run `slnmap analyze` — the tool-version check forces the one-time full rebuild
automatically; controller endpoints appear in the graph after it.

## 0.7.0

### Added

- **HTTP endpoints are first-class graph nodes.** Every ASP.NET Core Minimal-API registration
  (`MapGet`/`MapPost`/`MapPut`/`MapDelete`/`MapPatch`) becomes an `Endpoint` node whose identity
  is the composed route template as authored (`GET /api/sellers/{id:int}` — parameter names and
  constraints preserved), located at the registration call site and linked to its handler method
  by a new `HandledBy` edge. `impact_analysis` and `find_usages` on a handler now surface the
  actual HTTP routes that break — the chain `command → handler → endpoint` resolves end to end.
- **Two new MCP tools** (eleven → thirteen):
  - `list_endpoints(verb?, prefix?)` — all endpoints grouped by project as
    `VERB /route → handler — file:line`, optionally filtered by HTTP verb and/or route prefix.
  - `find_endpoint(route, verb?)` — matches an exact template *or* a concrete request path
    (`/api/sellers/42` finds `GET /api/sellers/{id}`), with the framework's own semantics:
    case-insensitive, `{param}`/`{param:constraint}` holes bind concrete segments. A miss
    suggests near matches.
- **Route templates resolve statically through real-world registration shapes**, decided by
  overload resolution (never argument position): string literals; `const` patterns;
  `string.Empty`; omitted patterns (overload defaults); literal and nested `MapGroup` prefixes;
  single-hop in-source forwarders (custom reversed-argument `Map*(handler, pattern)` extensions);
  and the CleanArchitecture-template convention (`MapGroup(this)` → `$"/api/{GetType().Name}"`),
  guarded by the receiver type having no in-solution subtypes.
- **Deterministic-or-declared:** every registration that cannot be resolved statically is counted
  and reported with a reason (analyze summary line, warnings, and a disclosure note in
  `list_endpoints`) — never guessed. Lambda/local-function handlers yield an endpoint node
  without a `HandledBy` edge, declared as such.
- **Forward-compatible graph reading:** a database written by a newer Slnmap whose node/edge
  kinds this binary does not know now degrades gracefully (kinds map to `Unknown`, one warning)
  instead of crashing older readers — `Endpoint`/`HandledBy` are the first kinds to cross that
  line, but the hardening covers all future ones.
- `slnmap viz` renders Endpoint nodes (own color, legend entry) and `HandledBy` edges.

### Known limits

- **Attribute-routed controllers (`[Route]`/`[HttpGet]`) are not modeled yet** — planned as a
  follow-up with the same node shape (separate extractor). Conventional routing
  (`MapControllerRoute`), `MapFallback`/`MapHub`/health-check/gRPC surfaces, and middleware-served
  paths are also out of scope for now.
- A `Map*` forwarder declared in a *different project* than its call site cannot be verified from
  the caller's compilation — such registrations are counted unresolved, never guessed.

### Upgrading

Just re-run `slnmap analyze` — the tool-version check forces the one-time full rebuild
automatically; endpoints appear in the graph after it.

## 0.6.1

### Fixed

- **`find_usages`/`impact_analysis` on fields and constants now return real usage edges.**
  Fields and consts had nodes (v0.5.0) and outgoing references (v0.6.0), but no INCOMING usage
  edge was ever recorded — so `find_usages` on any field or const confidently answered
  "No usages found" and `impact_analysis` answered "nothing else depends on it", even with real
  usages across many files. On codebases that use const classes for domain values instead of
  enums, that was a repo-wide false "safe to change". Reads, writes, compound assignments,
  argument/interpolation positions, `nameof(...)` sites, and reads from other fields'
  initializers all now produce `References` edges attributed to the correct enclosing member.
  Field evidence that drove the fix: a production evaluation found a const with real usages in
  several files reported as unused.
- **Structurally identical anonymous types no longer collapse into one node.** Anonymous types
  render structural FQNs (`<anonymous type: int Id, string Label>`), and FQN is node identity —
  so identical shapes declared in *different projects* merged into a single node pinned to
  whichever file was analyzed first, fabricating cross-project dependency rows in
  `get_architecture_overview` (the eval saw false rows make a clean-architecture solution look
  layering-violating). Anonymous types (and their properties) now produce no nodes at all: they
  are unnameable and unqueryable, and their only observed graph effect was these false edges plus
  census inflation.
- **Also guarded: named tuple elements.** The field-edge fix above would have recreated the same
  collapse defect under a different type kind — named tuple elements are in-source field symbols
  whose FQNs (`(string From, string To).From`) are identical across files, and their containing
  tuple type never gets a node, so they'd also float disconnected. Caught by the pre-ship
  benchmark gate's node-diff; excluded by the same guard.

### Known remaining limits

- **Enum members are still not modeled as nodes** — `find_usages` at enum-member granularity
  (`MyEnum.Value`) is not available; the usage is visible at enum-type granularity only. This was
  deliberately kept out of this release: enabling it via the new field-edge path produced an
  inconsistent census (only *referenced* members would materialize as nodes), so it needs its own
  declaration-walk feature. Tracked in #13.

**Upgrade note:** just update and re-run `slnmap analyze` — the v0.6.0 tool-version check detects
the upgrade and forces the full rebuild automatically; no flags, no manual `slnmap.db` deletion.

## 0.6.0

### Fixed

- **Fully-qualified type references (no `using` shortcut) now produce `References` edges.**
  Closes the exact gap the previous release's own "known remaining limits" flagged: a parameter,
  field, or return type spelled out fully (e.g. `Fixture.Lib.SomeType` with no
  `using Fixture.Lib;` in scope) was invisible to `find_usages`/`impact_analysis`, caught by the
  same syntax-exclusion rule that (correctly) ignores `using` directives themselves — that
  exclusion has been narrowed to no longer swallow this valid reference shape too. This is the
  single largest contributor to this release's edge growth (see Benchmarks below). (Fixes #4)
- **Incremental re-analysis no longer silently drops edges owned by a re-walked dependent file's
  own declarations.** A whitespace-only touch to a file that other files depend on could
  previously cause a subsequent incremental `analyze` to produce *fewer* edges than a cold
  analyze of the identical state — a silent correctness bug, not a performance one. Verified via
  two real-world repro points on eShopOnWeb (a single-dependency touch and a 20-file fan-in
  touch): incremental edge count now matches cold edge count exactly in both cases. (Fixes #6)
- **`analyze` now detects a `slnmap` tool-version change and forces a full rebuild automatically.**
  Re-analyzing an existing `slnmap.db` written by a different tool version no longer risks mixing
  graph output from two different analyzer behaviors — a version mismatch is treated the same as
  an empty/missing database, with a warning printed to `stderr` (`serve` still starts; the warning
  is advisory, not a hard failure). No action needed on your part; this triggers automatically the
  next time you upgrade and re-run `analyze`.

### Added

- **Events are now modeled as graph nodes.** `public event EventHandler Foo;` (field-style) and
  explicit-accessor (`event` with `add`/`remove`) declarations are both first-class `Event` nodes,
  findable via `find_symbol` and `find_symbol(kind: "Event")` — the same visibility fields got in
  v0.5.0. **Event subscription and invocation are not yet tracked as usage edges** (the same
  limitation fields have — see "Known remaining limits" below): a `+=`/`-=` subscription site or
  an `?.Invoke()` raise site produces no edge to the event itself today. Node visibility is real
  and useful on its own (an agent can now find an event by name at all, which it couldn't
  before); don't read this as full usage-tracking parity with methods/classes yet. Tracked as a
  follow-up in #8. (Partially addresses #5)

### Benchmarks

Measured on the `eShopOnWeb` benchmark target (10 projects, 279 files; see
[BENCHMARKS.md](BENCHMARKS.md) for full methodology), before/after this release, same machine,
same session:

| Metric | v0.5.0 | v0.6.0 |
|---|---|---|
| Graph size | 1,311 nodes / 2,922 edges | 1,332 nodes / 3,014 edges (**+1.6% / +3.1%**) |
| Cold analyze (median of 3) | 22.0 s | 20.9 s (flat, within run-to-run noise) |
| Incremental analyze (median of 3) | 18.9 s | 18.7 s (flat) |

The fully-qualified-reference fix (above) accounts for 89 of the 92 new edges; the event-node fix
contributes the remaining 3 (structural containment edges for the 3 new `Event` nodes — consistent
with it not yet producing usage edges, see above). Edge growth is well under the 2.5x threshold
that would call for gating this behind a flag.

**Upgrade note:** re-run `slnmap analyze` on your existing `slnmap.db` to pick up the new edges
and event nodes — **this now happens automatically** the moment `analyze` detects it was last
written by a different tool version (see the tool-version-check fix above), so a normal upgrade-
and-reanalyze needs no extra flag or manual `slnmap.db` deletion.

**Known remaining limits** (not fixed by this release):
- **Event subscription/invocation is not yet tracked as usage edges** — `find_usages` on an event
  currently returns no results even when real subscribers exist in your code. Node visibility
  (`find_symbol`) works; usage tracking doesn't yet. (#8)
- A generic type argument passed to an **external** (framework/library) generic method — e.g.
  `app.UseMiddleware<T>()` — still doesn't produce an edge, even though the v0.5.0/v0.6.0 fixes
  cover the same shape for first-party generic methods. (#9)
- A fully-qualified `typeof()` reference inside an **assembly-level attribute**
  (`[assembly: SomeAttribute(typeof(X))]`) produces no edge — there's no containing member for the
  analyzer to attribute the reference to. Architecturally explainable, low priority. (#11)
- NuGet package references and `Directory.Packages.props` version pins remain out of the graph
  by design — a deliberate model boundary, not a gap.

## 0.5.0

### Fixed

- **Type references reachable only through a generic type argument, `typeof()`, or an attribute
  constructor argument were invisible to `find_usages` and `impact_analysis`.** Found by
  dogfooding Slnmap against a real production ASP.NET solution: a middleware class
  registered only via `app.UseMiddleware<T>()`, a Hangfire job type passed only as
  `RecurringJob.AddOrUpdate<T>(...)`, or a class named only in `typeof(X)` inside a lookup table
  all reported **zero usages and zero impact** — even though each was genuinely load-bearing.
  That's not merely incomplete: an agent asking "is it safe to delete/rename this?" got an
  actively wrong "yes." Generic type arguments, bare `typeof(X)`, and attribute arguments
  (`[Foo(typeof(X))]`) now all produce `References` edges, same as any other type mention.
  (Fixes #1)
- **Fields were not modeled as graph nodes.** `find_symbol` couldn't find a field by name at all
  — the only workaround was `get_symbol_source` on the containing class and reading the body as
  text. This hit exactly the symbols agents ask about most: version constants, feature-flag sets,
  `typeof`-keyed lookup tables (e.g. `private static readonly HashSet<Type> KnownTypes = { ... }`).
  Fields are now first-class `Field` nodes, findable via `find_symbol` and `find_symbol(kind:
  "Field")`; a field's initializer expressions (including the `typeof(...)` fix above) now
  attribute their `References` edges to the field itself, not to the containing class. Additive
  only — no schema migration (`nodes.kind` is stored as free-form text, not a constrained/int
  column). (Fixes #2)

Measured on Slnmap's own solution (6 projects, 81 documents): **+13.9% nodes, +32.1% edges**
(nearly all of the edge growth is the new `References` edges — `Calls` didn't move), analyze time
unchanged within run-to-run noise, `slnmap.db` size +27%. Well under the 2.5x-edge-growth /
30%-time-regression thresholds that would have called for gating this behind a flag — ships
as-is, no opt-out needed.

**Upgrade note:** the new edges are produced at analysis time — **re-run `slnmap analyze`** (no
flag needed) to pick them up on an existing `slnmap.db`; no schema migration, delete, or
`--full` re-analysis is required.

**Known remaining limits** (not fixed by this release):
- A **fully-qualified** type reference without a `using` shortcut (e.g. a parameter typed
  `Fixture.Lib.SomeType` with no `using Fixture.Lib;` in scope) is still invisible — it's caught
  by the same syntax-exclusion rule that (correctly) ignores `using` directives themselves. Rare
  in idiomatic C#, tracked as a follow-up.
- **Events** (`public event EventHandler Foo;`) are still not modeled — a distinct symbol kind
  from fields (`IEventSymbol`, not `IFieldSymbol`) despite the similar declaration syntax.
- NuGet package references and `Directory.Packages.props` version pins remain out of the graph
  by design — a deliberate model boundary, not a gap.

## 0.4.0

### Added

- **`slnmap viz`** — exports the code graph as a single self-contained, interactive HTML file. No
  server, no CDN dependency, works fully offline; the graph rendering library is embedded in the
  output. Starts collapsed to one node per project; click a project, namespace, or class to drill
  into it and see its members and dependency edges. `--output <path>` sets the file to write;
  `--project <name>` exports just one project's subtree, with the rest shown as collapsed stubs.

### Fixed

- `viz` now shows a clean error ("The graph file is corrupted or not a Slnmap database...") instead
  of a raw stack trace when pointed at a stale or corrupted `slnmap.db`.
- Clicking a node to expand or collapse it now re-frames the camera on the result, matching the
  search and reset-view behavior — previously the expanded subgraph could end up outside the
  visible viewport.
- Node labels are now truncated for display (full name still shown in the detail panel). A small
  number of compiler-synthesized names (e.g. anonymous types from EF Core migration lambdas) could
  run into the thousands of characters, which defeated the viewer's auto-fit framing.

## 0.3.0

### Added

Six new read-only MCP tools (5 → 11), all counts-first, capped, with honest truncation notes:

- `find_implementations` — the concrete types that implement an interface or derive from a base type,
  and the members that implement/override an interface or virtual member; transitive, grouped by
  project with file:line.
- `get_type_hierarchy` — the base and/or derived type tree as an indented view (`up`, `down`, or
  `both`), depth-capped.
- `find_tests_for_symbol` — test members that transitively exercise a symbol, grouped by test
  project (detection is name-based — the output says so).
- `get_project_dependencies` — the project-to-project reference map with cross-project reference
  counts and a hotspot line for the most-coupled pair.
- `find_circular_dependencies` — dependency cycles between projects or namespaces, worst offenders
  first; an acyclic solution reports `0 cycles` explicitly.
- `get_symbol_source` — the actual source of a symbol, read from its stored span with configurable
  context lines.

### Fixed

- **Silent incremental edge loss when a solution contains multiple top-level-statements projects.**
  Every project's top-level entry point (and its `Program` class, synthesized or an explicit
  `partial class Program`) rendered the same fully qualified name. FQNs are node identity, so those
  nodes merged across projects — and on every incremental re-analysis the planner attributed one
  project's edges to another project's file and silently dropped them. The corruption was permanent
  and compounding: each changed-file run lost more edges (on eShopOnWeb, 12 edges per run). Entry
  points and top-level `Program` classes are now qualified per assembly
  (e.g. `Web.<top-level-statements-entry-point>`), which also makes reference graph counts slightly
  larger and more accurate (eShopOnWeb: 1,107 → 1,111 nodes, 2,168 → 2,175 edges — previously merged
  nodes and collapsed edges are now correctly distinct). **If you ran incremental analyses with an
  earlier version on a solution with more than one top-level-statements project, your graph may be
  missing edges: delete `slnmap.db` and re-run `slnmap analyze` once to rebuild it fully.**

## 0.2.1
- Open-sourced under the MIT license. No functional changes.

## 0.2.0
- Colored CLI output with a plain-ANSI theme; expanded test suite. MCP output unchanged.

## 0.1.9
- Output honesty and diagnostics: clearer capped-result wording, and cleaner error messages (full
  stack trace only under `--verbose`).

## 0.1.8
- First-run polish: fixed a crash when `global.json` pins an uninstalled SDK; added a `serve` readiness
  line; clearer empty `get_dependencies` output.

## 0.1.7
- Corrected the support contact address in the README.

## 0.1.5
- README repositioning and package metadata polish. No source changes.

## 0.1.3
- Warnings UX: quiet by default with a single `Warnings: N (M unique)` summary line and grouped detail
  under `--verbose`; non-language projects are skipped silently.

## 0.1.2
- Renamed the project to **Slnmap**.

## 0.1.1
- Fixes from v0.1.0 field testing.
