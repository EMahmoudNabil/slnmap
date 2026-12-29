# React/TypeScript structure graph — design note (issue S-009, v1)

## Scope

Three questions without a grep: who imports this module, who uses this hook, which components
render this component. Later: who uses this function, type or constant (`declarations` and `uses` below).
Nothing else (no props, no context, no route tree).

## Artifact (slnmap-ts)

`schemaVersion` stays **2**. A new optional top-level `structure` object — the same additive route
`exclusions` took, so an older reader ignores it and an artifact without it still loads:

| field | content |
|---|---|
| `modules` | every walked source file, project-relative path (excluded files and `.d.ts` are not) |
| `symbols` | components and hooks declared at module top level: `kind`, `name`, `fqn` (`file#Name`, `file#default`), position/span, `exported` |
| `edges` | `imports`, `reExports`, `renders`, `usesHook`: `from`/`to` fqns + file/line/spanStart of the first reference, and `moreSpanStarts` with the places of the others |
| `declarations` | every other top-level declaration, in the shape of `symbols`: `function` (also a method of a top-level class or object, `file#owner.name`), `type`, `value` |
| `uses` | `from` (the innermost declaration around the mention, else the module), `to`, file/line/spanStart of the first mention; what `renders` and `usesHook` say already is left out. `memberOnly: true` = named only to reach a member with a use of its own (`orderService` in `orderService.save()`) |
| `unresolved` | category (`unresolved-module`, `dynamic-import`, `unresolved-symbol`, `dynamic-component`, `dynamic-hook`), reason, position |
| `stats` | counts, `byCategory`, `external` (packages — counted, never unresolved), `skippedLocal` |

`declarations` and `uses` are arrays of their own because a reader up to 0.20.0 refuses a symbol kind it does
not know, and ignores a property it does not know.

`--no-structure` omits it. Everything is resolved with the program's type checker
(`resolveModuleName`, alias resolution, `getExportsOfModule`), so tsconfig `paths`, barrels and
re-exports behave as in `tsc`.

Detection: a component is a module-scope function/arrow/class (PascalCase, or an anonymous default
export) containing JSX, a class extending `Component`/`PureComponent`, optionally wrapped in
`memo`/`forwardRef`/`observer`; a hook is a module-scope `useXxx`. A declaration that is rendered
or called but not detected (HOC result, hook built by a factory such as a store) is promoted on
demand. A JSX tag or `use*` call attributes to the nearest enclosing detected symbol, else to its
module. `lazy()`/`dynamic()` wrappers and `const { X } = await import('./x')` are followed to the
exported declaration, also when a helper returns the module or `Promise.all` loads several.

## Graph (C#)

- **No schema bump.** `nodes.kind` / `edges.kind` are TEXT and readers fall back to `Unknown` for
  a name they do not know; kinds are only appended. New `NodeKind`: `FrontendModule` (18),
  `FrontendComponent` (19), `FrontendHook` (20), `UnresolvedReference` (21). New `RelationshipKind`:
  `Imports` (8), `ReExports` (9), `Renders` (10), `UsesHook` (11). Later `FrontendFunction` (22),
  `FrontendType` (23), `FrontendValue` (24) and `Uses` (12), which also runs from the innermost declaration
  around an HTTP call to its call site: that edge is built here, from the spans. A `memberOnly` use is a
  `UsesMember` (14) edge, which a walk takes only as its first step: from `save` the way must not lead through
  the object that holds it to everyone who uses another function of that object. A call whose path is the
  route of a Next.js route handler (`app/api/orders/route.ts`) has a `Uses` edge to that handler.
- **What a hook returns.** The functions in the one object literal a hook returns (also through `useMemo` or a `const`) are
  declarations `file#useHook.member`. Who destructures or reads a member uses that member; who passes the whole object on, or takes
  the rest of it, uses them all. What the hook itself does with them (its return statement, a dependency array) is no use.
- **No `IGraphStore` change.** Nodes go through `ReplaceNodesAsync` (the structure kinds join the
  call-site kinds only when the artifact has a `structure` section), edges through
  `ReplaceEdgesAsync` per kind. No `Contains` edges are written (that kind is shared with C#, and
  its replace would clobber it); module-to-symbol is derivable from the fqn.
- Edge location = the reference (`EdgeLocation`, absolute file + offset), the same mechanism
  `find_usages` already uses for C#.
- `analyze` still rebuilds the graph from Roslyn alone, so the next `analyze` drops the structure
  exactly as it drops call sites; re-run `analyze-ts` (the existing ordering note applies).

## Tools

No new tool. `find_symbol` and the kind filter work by name/fqn; `find_usages` adds the four edge
kinds to its usage kinds and tags the row (`[renders]`, `[uses-hook]`, `[imports]`,
`[re-exports]`); `get_dependencies` and `impact_analysis` already traverse every non-`Contains`
edge, so hook → components → parents and file → barrel → importers fall out. `impact_analysis`
groups frontend nodes under `(frontend)`. A short name means the C# symbol or the component before a
frontend function, type or value: a frontend type is often named like the entity it mirrors. `slnmap viz` skips these nodes (no project to sit under).

## Known gaps / follow-ups

- `createElement(Foo)` and a component passed as a prop (`component={Foo}`) are `Uses` edges, not renders.
- Components/hooks declared inside another function are skipped (`skippedLocal`).
- A method reached through a value whose type is written out (`const api: OrderApi = createApi()`) is an edge
  to that type's declaration, not to the function that runs.
- In a graph without `Uses` edges `explain` falls back to text: for a call inside a service function it looks
  for that function by name in the files that import its file. A renamed or destructured one is not found.
- `viz` does not draw the structure; no per-folder/feature roll-up.
- Name collisions (two components named `Table`) are distinct nodes; tools take the fqn.
