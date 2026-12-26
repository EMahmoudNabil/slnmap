# React/TypeScript structure graph — design note (issue S-009, v1)

## Scope

Three questions without a grep: who imports this module, who uses this hook, which components
render this component. Nothing else (no props, no context, no route tree, no call graph inside
functions).

## Artifact (slnmap-ts)

`schemaVersion` stays **2**. A new optional top-level `structure` object — the same additive route
`exclusions` took, so an older reader ignores it and an artifact without it still loads:

| field | content |
|---|---|
| `modules` | every walked source file, project-relative path (excluded files and `.d.ts` are not) |
| `symbols` | components and hooks declared at module top level: `kind`, `name`, `fqn` (`file#Name`, `file#default`), position/span, `exported` |
| `edges` | `imports`, `reExports`, `renders`, `usesHook`: `from`/`to` fqns + file/line/spanStart of the first reference |
| `unresolved` | category (`unresolved-module`, `dynamic-import`, `unresolved-symbol`, `dynamic-component`, `dynamic-hook`), reason, position |
| `stats` | counts, `byCategory`, `external` (packages — counted, never unresolved), `skippedLocal` |

`--no-structure` omits it. Everything is resolved with the program's type checker
(`resolveModuleName`, alias resolution, `getExportsOfModule`), so tsconfig `paths`, barrels and
re-exports behave as in `tsc`.

Detection: a component is a module-scope function/arrow/class (PascalCase, or an anonymous default
export) containing JSX, a class extending `Component`/`PureComponent`, optionally wrapped in
`memo`/`forwardRef`/`observer`; a hook is a module-scope `useXxx`. A declaration that is rendered
or called but not detected (HOC result, hook built by a factory such as a store) is promoted on
demand. A JSX tag or `use*` call attributes to the nearest enclosing detected symbol, else to its
module. `lazy()`/`dynamic()` wrappers and `const { X } = await import('./x')` are followed to the
exported declaration.

## Graph (C#)

- **No schema bump.** `nodes.kind` / `edges.kind` are TEXT and readers fall back to `Unknown` for
  a name they do not know; kinds are only appended. New `NodeKind`: `FrontendModule` (18),
  `FrontendComponent` (19), `FrontendHook` (20), `UnresolvedReference` (21). New `RelationshipKind`:
  `Imports` (8), `ReExports` (9), `Renders` (10), `UsesHook` (11).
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
groups frontend nodes under `(frontend)`. `slnmap viz` skips these nodes (no project to sit under).

## Known gaps / follow-ups

- `createElement(Foo)` and a component passed as a prop (`component={Foo}`) are references, not
  renders; not edges.
- Components/hooks declared inside another function are skipped (`skippedLocal`).
- No edge from a hook/component to the HTTP call sites inside it: that needs a function-level call
  graph, and would let `impact_analysis` run handler → endpoint → call site → hook → component.
  `explain` answers it for one endpoint when it is asked: a call inside a hook or component belongs to
  it; for a call inside a service function it looks for that function by name in the files that import
  its file, called on an object that file exports. A renamed or destructured function is not found.
- `viz` does not draw the structure; no per-folder/feature roll-up.
- Name collisions (two components named `Table`) are distinct nodes; tools take the fqn.
