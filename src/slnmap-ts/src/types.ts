/**
 * The JSON artifact schema this package emits. Node/edge identity (fqn, span offsets, ingestion
 * into the slnmap graph) is Task B's concern — this package never touches SQLite (investigation
 * §Q1: JSON artifact architecture). Schema per reports/ts-extractor-investigation.md §Q1/§Q2,
 * extended here with a `stats.byCategory` breakdown (Task A Part 2.6).
 */

/** The seven closed unresolved categories — investigation §Q3.3, plus `string-concatenation`
 * (v0.12.2, foreign-patterns-trial finding #3: a `+`-built URL with a non-constant operand was
 * previously silently dropped instead of disclosed — see resolve.ts). Nothing falls through
 * uncategorized. */
export type UnresolvedCategory =
  | 'dynamic-base-url'
  | 'runtime-computed-segment'
  | 'non-constant-identifier'
  | 'unrecognized-callee'
  | 'dynamic-import-or-indirection'
  | 'resolution-depth-exceeded'
  | 'string-concatenation';

/** The four resolution tiers from the spike's classification (§Q3.2) — derivable from the
 * template string alone (presence/count of `{*}`), but recorded for readability and for the
 * acceptance-run breakdown in Part 4. */
export type ResolutionTier = 'literal' | 'const-resolved' | 'template-folded' | 'template-param-holes';

export interface ResolvedCallSite {
  kind: 'FrontendCallSite';
  verb: string;
  template: string;
  resolutionTier: ResolutionTier;
  /** Since 0.7.0: the call is a member of an object that a factory made here (`createOrderService('/Orders')`).
   * It is there to be sent; whether a page does is not known from this place. */
  fromFactory?: true;
  /** Since 0.8.0: which `{*}` of the template, counted from 0, hold a number. `/Orders/{*}` with a number is
   * never `/Orders/summary`. */
  numberHoles?: number[];
  file: string;
  line: number;
  column: number;
  /** Character offsets from `ts.Node.getStart()`/`.getEnd()` — the same units as Roslyn's
   * `TextSpan`, so ingestion needs no reinterpretation for the `span_start`/`span_end` DB columns
   * (schemaVersion 2, Task B Part 0). */
  spanStart: number;
  spanEnd: number;
}

export interface UnresolvedCallSiteRecord {
  kind: 'UnresolvedCallSite';
  verb: string;
  category: UnresolvedCategory;
  reason: string;
  file: string;
  line: number;
  column: number;
  spanStart: number;
  spanEnd: number;
}

export type CallSiteRecord = ResolvedCallSite | UnresolvedCallSiteRecord;

export interface ExtractionStats {
  resolvedCount: number;
  unresolvedCount: number;
  coveragePercent: number;
  byCategory: Record<string, number>;
}

/** What `--exclude` left out of the walk (new after 0.3.1). Always present — empty `patterns` and a 0
 * count when nothing was excluded. Additive: schemaVersion stays 2, and a consumer that predates
 * the field ignores it (System.Text.Json skips unknown properties by default). */
export interface ExtractionExclusions {
  /** The exclude globs as given (trimmed, empty ones dropped, de-duplicated, order kept). */
  patterns: string[];
  /** In-project source files at least one pattern matched — present in the program, not walked. */
  excludedFileCount: number;
  /** Patterns that matched no in-project file — most often a typo or a wrong root. */
  unmatchedPatterns: string[];
}

/** The structural React/TypeScript graph (new after 0.3.1; additive, schemaVersion stays 2 — a
 * consumer that predates it ignores the field, and an artifact without it still loads).
 * Identity: a module's `fqn` is its project-root-relative file path; a component's or hook's is
 * `<file>#<Name>` (`default` for an anonymous default export). */
export type StructureEdgeKind = 'imports' | 'reExports' | 'renders' | 'usesHook';

/** Closed set, like the call-site categories: nothing the structure walk could not resolve is
 * dropped without being counted under one of these. */
export type StructureUnresolvedCategory =
  | 'unresolved-module'
  | 'dynamic-import'
  | 'unresolved-symbol'
  | 'dynamic-component'
  | 'dynamic-hook';

export interface StructureSymbol {
  kind: 'component' | 'hook';
  name: string;
  fqn: string;
  file: string;
  line: number;
  column: number;
  spanStart: number;
  spanEnd: number;
  /** True when the module exports it (directly, as default, or through `export { x }`). */
  exported: boolean;
}

/** A module-scope declaration that is neither a component nor a hook, or a method of a module-scope
 * class or object literal (`fqn` = `<file>#orderService.save`). `function` also covers a variable
 * that holds one, directly or through a wrapper (`guarded(async () => …)`); `type` is a class,
 * interface, type alias or enum; `value` is every other variable. */
export type StructureDeclarationKind = 'function' | 'type' | 'value';

export interface StructureDeclaration extends Omit<StructureSymbol, 'kind'> {
  kind: StructureDeclarationKind;
}

/** A mention of a declaration, a component or a hook, bound by the type checker: the FIRST one inside
 * `from`, which is the innermost declaration around it or the module. A JSX tag and a hook call are
 * `renders` / `usesHook` edges instead. */
export interface StructureUse extends Omit<StructureEdge, 'kind'> {
  /** Named only to reach a member that has a use of its own: `orderService` in `orderService.save()`. */
  memberOnly?: boolean;
}

export interface StructureEdge {
  kind: StructureEdgeKind;
  /** fqn of the importing module / the rendering or hook-calling component, hook or module. */
  from: string;
  /** fqn of the imported module / the rendered component / the hook. */
  to: string;
  /** Where the reference is written (the FIRST one in the file, when there are several). */
  file: string;
  line: number;
  spanStart: number;
  /** Where the other references are, in document order. Since 0.10.0; absent when there is one. */
  moreSpanStarts?: number[];
}

export interface StructureUnresolved {
  category: StructureUnresolvedCategory;
  reason: string;
  file: string;
  line: number;
  column: number;
  spanStart: number;
  spanEnd: number;
}

export interface StructureStats {
  modules: number;
  components: number;
  hooks: number;
  edges: { imports: number; reExports: number; renders: number; usesHook: number };
  unresolvedCount: number;
  byCategory: Record<string, number>;
  /** References that resolved to code outside the analyzed source (packages, excluded files,
   * declaration files) — counted, not unresolved, never edges. */
  external: { imports: number; renders: number; hookCalls: number };
  /** Tags/calls resolved to a declaration nested inside another function — no node for those. */
  skippedLocal: number;
  declarations: { functions: number; types: number; values: number };
  uses: number;
}

export interface StructureSection {
  modules: string[];
  symbols: StructureSymbol[];
  edges: StructureEdge[];
  /** Since 0.6.0; additive, like the section itself. */
  declarations: StructureDeclaration[];
  uses: StructureUse[];
  unresolved: StructureUnresolved[];
  stats: StructureStats;
}

export interface ExtractionArtifact {
  schemaVersion: 2;
  producer: 'slnmap-ts';
  producerVersion: string;
  project: {
    root: string;
    tsconfig: string;
  };
  exclusions: ExtractionExclusions;
  stats: ExtractionStats;
  callSites: CallSiteRecord[];
  /** Absent when extraction ran with `--no-structure`. */
  structure?: StructureSection;
}
