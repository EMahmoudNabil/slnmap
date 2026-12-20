import path from 'node:path';
import ts from 'typescript';
import type { LoadedProgram } from './program.js';
import type {
  StructureEdge,
  StructureEdgeKind,
  StructureSection,
  StructureSymbol,
  StructureUnresolved,
  StructureUnresolvedCategory,
} from './types.js';

/**
 * The structural React/TypeScript graph: module imports (barrels and tsconfig path aliases
 * included), hook usage and component renders, all resolved with the program's own type checker —
 * the same resolution `tsc` does, never a textual guess. What the checker cannot pin to a
 * declaration is counted as unresolved with a reason, never dropped (the call-site walk's rule).
 *
 * Nodes: a module per source file, and a component or hook per module-scope declaration that is
 * one. Edges: `imports` / `reExports` (module to module), `renders` (component or module to
 * component), `usesHook` (component, hook or module to hook).
 */

const SOURCE_FILE = /\.(?:[cm]?[jt]sx?)$/;
// Imports of these are never code, so they are neither edges nor unresolved.
const ASSET_FILE =
  /\.(?:css|scss|sass|less|styl|svg|png|jpe?g|gif|webp|avif|ico|bmp|woff2?|ttf|eot|otf|mp4|webm|mp3|wav|md|mdx|txt|ya?ml)$/i;
const HOOK_NAME = /^use[A-Z0-9]/;
const COMPONENT_NAME = /^[A-Z][A-Za-z0-9]*$/;
// Call wrappers that return the component they were given: `memo(function Row() {...})`.
const COMPONENT_WRAPPERS = new Set(['memo', 'forwardRef', 'observer']);

type Scope = 'module' | 'local' | 'other';

interface DeclInfo {
  scope: Scope;
  name: string;
  /** The node whose span is reported (the whole statement for a variable). */
  span: ts.Node;
  /** The node the position is anchored to. */
  anchor: ts.Node;
}

interface Position {
  line: number;
  column: number;
  spanStart: number;
  spanEnd: number;
}

function isFunctionLike(node: ts.Node): boolean {
  return ts.isArrowFunction(node) || ts.isFunctionExpression(node) || ts.isFunctionDeclaration(node);
}

/** Strips parentheses, `as`/`satisfies`/`!`, and component wrappers (`memo`, `forwardRef`). */
function unwrapInitializer(expr: ts.Expression | undefined): ts.Expression | undefined {
  let current = expr;
  for (let depth = 0; current && depth < 8; depth++) {
    if (ts.isParenthesizedExpression(current) || ts.isAsExpression(current) || ts.isNonNullExpression(current) || ts.isSatisfiesExpression(current)) {
      current = current.expression;
    } else if (ts.isCallExpression(current) && current.arguments.length > 0 && COMPONENT_WRAPPERS.has(calleeName(current.expression) ?? '')) {
      current = current.arguments[0];
    } else {
      break;
    }
  }
  return current;
}

function calleeName(expr: ts.Expression): string | undefined {
  if (ts.isIdentifier(expr)) {
    return expr.text;
  }
  if (ts.isPropertyAccessExpression(expr)) {
    return expr.name.text;
  }
  return undefined;
}

function containsJsx(node: ts.Node): boolean {
  let found = false;
  const visit = (n: ts.Node): void => {
    if (found) {
      return;
    }
    if (ts.isJsxElement(n) || ts.isJsxSelfClosingElement(n) || ts.isJsxFragment(n)) {
      found = true;
      return;
    }
    if (ts.isCallExpression(n) && calleeName(n.expression) === 'createElement') {
      found = true;
      return;
    }
    ts.forEachChild(n, visit);
  };
  visit(node);
  return found;
}

function extendsReactComponent(cls: ts.ClassLikeDeclaration): boolean {
  for (const clause of cls.heritageClauses ?? []) {
    if (clause.token === ts.SyntaxKind.ExtendsKeyword) {
      return clause.types.some((t) => /(?:^|\.)(?:Pure)?Component$/.test(t.expression.getText()));
    }
  }
  return false;
}

export function extractStructure(loaded: LoadedProgram): StructureSection {
  const { program, checker } = loaded;
  const options = program.getCompilerOptions();
  const resolutionCache = ts.createModuleResolutionCache(loaded.projectRoot, (f) => f, options);

  const files = program
    .getSourceFiles()
    .filter((sf) => loaded.inProject(sf.fileName) && !sf.isDeclarationFile && SOURCE_FILE.test(sf.fileName))
    .sort((a, b) => (loaded.relativePath(a.fileName) < loaded.relativePath(b.fileName) ? -1 : 1));
  const moduleSet = new Set(files.map((sf) => loaded.relativePath(sf.fileName)));

  const symbols = new Map<string, StructureSymbol>();
  const symbolByDecl = new Map<ts.Node, StructureSymbol>();
  // Owners come from detection alone (frozen before any file is walked), so the result does not
  // depend on the order files are visited in.
  const ownerByDecl = new Map<ts.Node, string>();
  const edges = new Map<string, StructureEdge>();
  const unresolved: StructureUnresolved[] = [];
  const external = { imports: 0, renders: 0, hookCalls: 0 };
  let skippedLocal = 0;

  const exportedCache = new Map<ts.SourceFile, Set<ts.Symbol>>();

  function resolveAlias(symbol: ts.Symbol): ts.Symbol {
    return symbol.flags & ts.SymbolFlags.Alias ? checker.getAliasedSymbol(symbol) : symbol;
  }

  function exportedSymbols(sf: ts.SourceFile): Set<ts.Symbol> {
    let set = exportedCache.get(sf);
    if (!set) {
      set = new Set();
      const moduleSymbol = checker.getSymbolAtLocation(sf);
      if (moduleSymbol) {
        for (const exported of checker.getExportsOfModule(moduleSymbol)) {
          set.add(resolveAlias(exported));
        }
      }
      exportedCache.set(sf, set);
    }
    return set;
  }

  function positionOf(node: ts.Node, sf: ts.SourceFile, spanNode: ts.Node = node): Position {
    const start = node.getStart(sf);
    const { line, character } = sf.getLineAndCharacterOfPosition(start);
    return { line: line + 1, column: character + 1, spanStart: spanNode.getStart(sf), spanEnd: spanNode.getEnd() };
  }

  function addUnresolved(
    category: StructureUnresolvedCategory,
    reason: string,
    node: ts.Node,
    sf: ts.SourceFile,
  ): void {
    const p = positionOf(node, sf);
    unresolved.push({
      category,
      reason,
      file: loaded.relativePath(sf.fileName),
      line: p.line,
      column: p.column,
      spanStart: node.getStart(sf),
      spanEnd: node.getEnd(),
    });
  }

  function addEdge(kind: StructureEdgeKind, from: string, to: string, node: ts.Node, sf: ts.SourceFile): void {
    if (from === to) {
      return;
    }
    const key = `${kind}|${from}|${to}`;
    const start = node.getStart(sf);
    const kept = edges.get(key);
    if (kept && kept.spanStart <= start) {
      return;
    }
    edges.set(key, {
      kind,
      from,
      to,
      file: loaded.relativePath(sf.fileName),
      line: sf.getLineAndCharacterOfPosition(start).line + 1,
      spanStart: start,
    });
  }

  /** Classifies a module-scope declaration, or says it is nested (`local`) or not a declaration
   * a component/hook can be (`other`: a parameter, a destructured binding, a property). */
  function declInfo(decl: ts.Node): DeclInfo | undefined {
    if (ts.isFunctionDeclaration(decl) || ts.isClassDeclaration(decl)) {
      const name = decl.name?.text ?? 'default';
      return { scope: ts.isSourceFile(decl.parent) ? 'module' : 'local', name, span: decl, anchor: decl.name ?? decl };
    }
    if (ts.isVariableDeclaration(decl)) {
      if (!ts.isIdentifier(decl.name)) {
        return { scope: 'other', name: decl.name.getText(), span: decl, anchor: decl };
      }
      const statement = decl.parent.parent;
      const atModule = ts.isVariableDeclarationList(decl.parent) && ts.isVariableStatement(statement) && ts.isSourceFile(statement.parent);
      const init = unwrapInitializer(decl.initializer);
      // A variable picked at run time (`registry[name]`, `a ?? b`, no initializer) is not a
      // declaration of anything — resolving a tag or call to it is the dynamic case. A nested
      // function/class/call initializer is a nested declaration, which has no node of its own.
      const isPicked = !init || ts.isElementAccessExpression(init) || ts.isConditionalExpression(init) || ts.isBinaryExpression(init);
      const isNestedDeclaration = init !== undefined && (isFunctionLike(init) || ts.isClassExpression(init) || ts.isCallExpression(init));
      if (isPicked || (!atModule && !isNestedDeclaration)) {
        return { scope: 'other', name: decl.name.text, span: decl, anchor: decl.name };
      }
      return {
        scope: atModule ? 'module' : 'local',
        name: decl.name.text,
        span: atModule ? statement : decl,
        anchor: decl.name,
      };
    }
    if (ts.isExportAssignment(decl) && !decl.isExportEquals) {
      return { scope: 'module', name: 'default', span: decl, anchor: decl };
    }
    return undefined;
  }

  function isExported(info: DeclInfo, decl: ts.Node, sf: ts.SourceFile): boolean {
    if (ts.isExportAssignment(decl)) {
      return true;
    }
    if (ts.canHaveModifiers(info.span)) {
      const modifiers = ts.getModifiers(info.span) ?? [];
      if (modifiers.some((m) => m.kind === ts.SyntaxKind.ExportKeyword)) {
        return true;
      }
    }
    const nameNode = (decl as ts.NamedDeclaration).name;
    const symbol = nameNode ? checker.getSymbolAtLocation(nameNode) : undefined;
    return symbol !== undefined && exportedSymbols(sf).has(resolveAlias(symbol));
  }

  function getOrCreateSymbol(decl: ts.Node, kind: 'component' | 'hook'): StructureSymbol | undefined {
    const existing = symbolByDecl.get(decl);
    if (existing) {
      return existing;
    }
    const info = declInfo(decl);
    if (!info || info.scope !== 'module') {
      return undefined;
    }
    const sf = decl.getSourceFile();
    const file = loaded.relativePath(sf.fileName);
    const fqn = `${file}#${info.name}`;
    const clash = symbols.get(fqn);
    if (clash) {
      symbolByDecl.set(decl, clash);
      return clash;
    }
    const p = positionOf(info.anchor, sf, info.span);
    const symbol: StructureSymbol = {
      kind,
      name: info.name,
      fqn,
      file,
      line: p.line,
      column: p.column,
      spanStart: p.spanStart,
      spanEnd: p.spanEnd,
      exported: isExported(info, decl, sf),
    };
    symbols.set(fqn, symbol);
    symbolByDecl.set(decl, symbol);
    return symbol;
  }

  // ---- Pass A: detect the components and hooks each module declares. -------------------------
  function detect(sf: ts.SourceFile): void {
    for (const statement of sf.statements) {
      if (ts.isFunctionDeclaration(statement)) {
        const name = statement.name?.text ?? 'default';
        if (statement.name && HOOK_NAME.test(name)) {
          claim(statement, 'hook');
        } else if (statement.body && (statement.name ? COMPONENT_NAME.test(name) : true) && containsJsx(statement.body)) {
          claim(statement, 'component');
        }
      } else if (ts.isClassDeclaration(statement)) {
        const name = statement.name?.text ?? 'default';
        if ((statement.name ? COMPONENT_NAME.test(name) : true) && (extendsReactComponent(statement) || containsJsx(statement))) {
          claim(statement, 'component');
        }
      } else if (ts.isVariableStatement(statement)) {
        for (const decl of statement.declarationList.declarations) {
          if (!ts.isIdentifier(decl.name)) {
            continue;
          }
          const name = decl.name.text;
          const init = unwrapInitializer(decl.initializer);
          if (HOOK_NAME.test(name) && init && (isFunctionLike(init) || ts.isCallExpression(init))) {
            claim(decl, 'hook');
          } else if (COMPONENT_NAME.test(name) && init) {
            if ((isFunctionLike(init) && containsJsx(init)) || (ts.isClassExpression(init) && (extendsReactComponent(init) || containsJsx(init)))) {
              claim(decl, 'component');
            }
          }
        }
      } else if (ts.isExportAssignment(statement) && !statement.isExportEquals) {
        const init = unwrapInitializer(statement.expression);
        if (init && (isFunctionLike(init) || ts.isClassExpression(init)) && containsJsx(init)) {
          claim(statement, 'component');
        }
      }
    }
  }

  function claim(decl: ts.Node, kind: 'component' | 'hook'): void {
    const symbol = getOrCreateSymbol(decl, kind);
    if (symbol) {
      ownerByDecl.set(decl, symbol.fqn);
    }
  }

  // ---- Module resolution. --------------------------------------------------------------------
  const pathPatterns = Object.keys(options.paths ?? {});
  function looksProjectLocal(spec: string): boolean {
    if (spec.startsWith('.') || spec.startsWith('/')) {
      return true;
    }
    for (const pattern of pathPatterns) {
      const star = pattern.indexOf('*');
      if (star < 0 ? spec === pattern : spec.startsWith(pattern.slice(0, star)) && spec.endsWith(pattern.slice(star + 1))) {
        return true;
      }
    }
    if (options.baseUrl) {
      const first = spec.split('/')[0] ?? '';
      return ts.sys.directoryExists(path.join(options.baseUrl, first)) || ts.sys.fileExists(path.join(options.baseUrl, `${first}.ts`)) || ts.sys.fileExists(path.join(options.baseUrl, `${first}.tsx`));
    }
    return false;
  }

  type ModuleTarget = { kind: 'module'; fqn: string } | { kind: 'external' } | { kind: 'asset' } | { kind: 'unresolved'; reason: string };
  const targetCache = new Map<string, ModuleTarget>();
  function classifyModule(spec: string, sf: ts.SourceFile, literal: ts.Node): ModuleTarget {
    const cacheKey = `${path.dirname(sf.fileName)}|${spec}`;
    const cached = targetCache.get(cacheKey);
    if (cached) {
      return cached;
    }
    const result = classifyModuleUncached(spec, sf, literal);
    targetCache.set(cacheKey, result);
    return result;
  }
  function classifyModuleUncached(spec: string, sf: ts.SourceFile, literal: ts.Node): ModuleTarget {
    const resolved = ts.resolveModuleName(spec, sf.fileName, options, ts.sys, resolutionCache).resolvedModule;
    if (resolved) {
      if (resolved.isExternalLibraryImport) {
        return { kind: 'external' };
      }
      const rel = loaded.inProject(resolved.resolvedFileName) ? loaded.relativePath(resolved.resolvedFileName) : undefined;
      return rel !== undefined && moduleSet.has(rel) ? { kind: 'module', fqn: rel } : { kind: 'external' };
    }
    if (ASSET_FILE.test(spec)) {
      return { kind: 'asset' };
    }
    // An ambient `declare module 'x'` resolves through the checker, not the file system.
    if (ts.isStringLiteralLike(literal) && checker.getSymbolAtLocation(literal)) {
      return { kind: 'external' };
    }
    return looksProjectLocal(spec)
      ? { kind: 'unresolved', reason: `module '${spec}' could not be resolved to a file` }
      : { kind: 'external' };
  }

  function handleModuleReference(kind: 'imports' | 'reExports', literal: ts.Node, spec: string, from: string, anchor: ts.Node, sf: ts.SourceFile): void {
    const target = classifyModule(spec, sf, literal);
    switch (target.kind) {
      case 'module':
        addEdge(kind, from, target.fqn, anchor, sf);
        break;
      case 'external':
        external.imports++;
        break;
      case 'unresolved':
        addUnresolved('unresolved-module', target.reason, anchor, sf);
        break;
      default:
        break;
    }
  }

  // ---- Reference resolution (JSX tags, hook calls). ------------------------------------------
  type Resolution =
    | { kind: 'symbol'; symbol: StructureSymbol }
    | { kind: 'external' }
    | { kind: 'local' }
    | { kind: 'dynamic'; reason: string }
    | { kind: 'unresolved'; reason: string };

  function importedFromBarePackage(symbol: ts.Symbol): boolean {
    for (const decl of symbol.declarations ?? []) {
      let node: ts.Node | undefined = decl;
      while (node && !ts.isImportDeclaration(node)) {
        node = node.parent;
      }
      if (node && ts.isImportDeclaration(node) && ts.isStringLiteral(node.moduleSpecifier)) {
        return !looksProjectLocal(node.moduleSpecifier.text);
      }
    }
    return false;
  }

  /**
   * For `const X = lazy(() => import('./X'))` / `dynamic(() => import('./X'))` (also with
   * `.then((m) => m.Name)` or `.then((m) => ({ default: m.Name }))`): the declaration the loaded
   * module exports — its default, or the named export the `.then` picks.
   */
  function lazyTargetDeclaration(decl: ts.Node): ts.Declaration | undefined {
    if (!ts.isVariableDeclaration(decl)) {
      return undefined;
    }
    const init = unwrapInitializer(decl.initializer);
    if (!init || !ts.isCallExpression(init) || !['lazy', 'dynamic'].includes(calleeName(init.expression) ?? '')) {
      return undefined;
    }
    const loader = init.arguments[0];
    if (!loader || !(ts.isArrowFunction(loader) || ts.isFunctionExpression(loader))) {
      return undefined;
    }
    let importCall: ts.CallExpression | undefined;
    let exportName = 'default';
    const find = (n: ts.Node): void => {
      if (ts.isCallExpression(n) && n.expression.kind === ts.SyntaxKind.ImportKeyword && !importCall) {
        importCall = n;
      }
      if (ts.isCallExpression(n) && ts.isPropertyAccessExpression(n.expression) && n.expression.name.text === 'then') {
        const callback = n.arguments[0];
        const param = callback && (ts.isArrowFunction(callback) || ts.isFunctionExpression(callback)) ? callback.parameters[0] : undefined;
        if (param && ts.isIdentifier(param.name)) {
          const paramName = param.name.text;
          const pick = (m: ts.Node): void => {
            if (ts.isPropertyAccessExpression(m) && ts.isIdentifier(m.expression) && m.expression.text === paramName && exportName === 'default') {
              exportName = m.name.text;
            }
            ts.forEachChild(m, pick);
          };
          pick(callback!);
        }
      }
      ts.forEachChild(n, find);
    };
    find(loader);
    const literal = importCall?.arguments[0];
    if (!literal || !ts.isStringLiteralLike(literal)) {
      return undefined;
    }
    return exportedDeclaration(literal.text, decl.getSourceFile(), exportName);
  }

  /** The declaration module `spec` (relative to `from`) exports as `exportName`, if it is project code. */
  function exportedDeclaration(spec: string, from: ts.SourceFile, exportName: string): ts.Declaration | undefined {
    const resolved = ts.resolveModuleName(spec, from.fileName, options, ts.sys, resolutionCache).resolvedModule;
    const target = resolved && !resolved.isExternalLibraryImport ? program.getSourceFile(resolved.resolvedFileName) : undefined;
    const moduleSymbol = target ? checker.getSymbolAtLocation(target) : undefined;
    const exported = moduleSymbol ? checker.getExportsOfModule(moduleSymbol).find((e) => e.name === exportName) : undefined;
    return exported ? resolveAlias(exported).declarations?.[0] : undefined;
  }

  /** `const { Name } = await import('./x')` — the declaration `./x` exports as `Name`. */
  function awaitedImportLiteral(element: ts.BindingElement): ts.StringLiteralLike | undefined {
    if (!ts.isObjectBindingPattern(element.parent) || !ts.isVariableDeclaration(element.parent.parent) || !element.parent.parent.initializer) {
      return undefined;
    }
    let init: ts.Expression = element.parent.parent.initializer;
    while (ts.isAwaitExpression(init) || ts.isParenthesizedExpression(init)) {
      init = init.expression;
    }
    const literal = ts.isCallExpression(init) && init.expression.kind === ts.SyntaxKind.ImportKeyword ? init.arguments[0] : undefined;
    return literal && ts.isStringLiteralLike(literal) ? literal : undefined;
  }

  function importBindingTarget(element: ts.BindingElement): ts.Declaration | undefined {
    const literal = awaitedImportLiteral(element);
    if (!literal) {
      return undefined;
    }
    const exportName = element.propertyName && ts.isIdentifier(element.propertyName) ? element.propertyName.text : ts.isIdentifier(element.name) ? element.name.text : undefined;
    return exportName ? exportedDeclaration(literal.text, element.getSourceFile(), exportName) : undefined;
  }

  /** Where a destructured name comes from: a parameter (a prop), `await import()`, or elsewhere. */
  function describeBinding(element: ts.BindingElement): string {
    let node: ts.Node = element;
    while (ts.isBindingElement(node) || ts.isObjectBindingPattern(node) || ts.isArrayBindingPattern(node)) {
      node = node.parent;
    }
    if (ts.isParameter(node)) {
      return 'a destructured parameter (a prop)';
    }
    if (ts.isVariableDeclaration(node) && node.initializer) {
      let init: ts.Expression = node.initializer;
      while (ts.isAwaitExpression(init) || ts.isParenthesizedExpression(init)) {
        init = init.expression;
      }
      if (ts.isCallExpression(init) && init.expression.kind === ts.SyntaxKind.ImportKeyword) {
        return 'destructured from `await import()`';
      }
    }
    return 'a destructured binding';
  }

  /** The leftmost identifier of `a.b.c` — what a member access hangs off (`motion` in `motion.svg`). */
  function rootIdentifier(expr: ts.Node): ts.Node {
    let current = expr;
    while (ts.isPropertyAccessExpression(current)) {
      current = current.expression;
    }
    return current;
  }

  function resolveReference(nameNode: ts.Node, kind: 'component' | 'hook', label: string): Resolution {
    const written = checker.getSymbolAtLocation(nameNode);
    const root = nameNode.parent && ts.isPropertyAccessExpression(nameNode.parent) ? checker.getSymbolAtLocation(rootIdentifier(nameNode.parent)) : undefined;
    if (!written) {
      return root && importedFromBarePackage(root)
        ? { kind: 'external' }
        : { kind: 'unresolved', reason: `no symbol for '${label}'` };
    }
    const symbol = resolveAlias(written);
    const decls = symbol.declarations ?? [];
    if (decls.length === 0) {
      return importedFromBarePackage(written) || (root !== undefined && importedFromBarePackage(root))
        ? { kind: 'external' }
        : { kind: 'unresolved', reason: `'${label}' has no declaration (an import that did not resolve)` };
    }
    let decl = decls.find((d) => loaded.inProject(d.getSourceFile().fileName) && declInfo(d)?.scope === 'module') ?? decls[0]!;
    // `const Page = lazy(() => import('./Page'))` renders the component it loads, not the wrapper.
    const lazyTarget = kind === 'component' ? lazyTargetDeclaration(decl) : undefined;
    if (lazyTarget) {
      decl = lazyTarget;
    }
    // `const { useThing } = await import('./thing')` (common in tests): follow it to the export.
    const importedTarget = ts.isBindingElement(decl) ? importBindingTarget(decl) : undefined;
    if (importedTarget) {
      decl = importedTarget;
    } else if (ts.isBindingElement(decl)) {
      const literal = awaitedImportLiteral(decl);
      if (literal && !looksProjectLocal(literal.text)) {
        return { kind: 'external' }; // a package's export, loaded on demand
      }
    }
    const declFile = decl.getSourceFile();
    if (!loaded.inProject(declFile.fileName) || declFile.isDeclarationFile) {
      return { kind: 'external' };
    }
    const info = declInfo(decl);
    if (!info) {
      const what = ts.isBindingElement(decl) ? describeBinding(decl) : 'a parameter, prop or member';
      return { kind: 'dynamic', reason: `'${label}' is ${what}, not a declared ${kind}` };
    }
    if (info.scope === 'other') {
      return { kind: 'dynamic', reason: `'${label}' is a variable picked at run time or a destructured binding, not a declared ${kind}` };
    }
    if (info.scope === 'local') {
      return { kind: 'local' };
    }
    const target = getOrCreateSymbol(decl, kind);
    return target ? { kind: 'symbol', symbol: target } : { kind: 'local' };
  }

  function handleJsxTag(tagName: ts.JsxTagNameExpression, owner: string, sf: ts.SourceFile): void {
    if (ts.isIdentifier(tagName) && !/^[A-Z_$]/.test(tagName.text)) {
      return; // an intrinsic element: <div>, <svg>
    }
    if (ts.isJsxNamespacedName(tagName)) {
      return;
    }
    const label = tagName.getText(sf);
    if (tagName.kind === ts.SyntaxKind.ThisKeyword) {
      addUnresolved('dynamic-component', "tag 'this' is not a declared component", tagName, sf);
      return;
    }
    const nameNode = ts.isPropertyAccessExpression(tagName) ? tagName.name : tagName;
    const resolution = resolveReference(nameNode, 'component', label);
    applyResolution(resolution, 'renders', 'dynamic-component', owner, tagName, sf, () => external.renders++);
  }

  function handleHookCall(call: ts.CallExpression, owner: string, sf: ts.SourceFile): void {
    const callee = call.expression;
    const nameNode = ts.isIdentifier(callee) ? callee : ts.isPropertyAccessExpression(callee) ? callee.name : undefined;
    if (!nameNode || !HOOK_NAME.test(nameNode.text)) {
      return;
    }
    const label = callee.getText(sf);
    const resolution = resolveReference(nameNode, 'hook', label);
    applyResolution(resolution, 'usesHook', 'dynamic-hook', owner, callee, sf, () => external.hookCalls++);
  }

  function applyResolution(
    resolution: Resolution,
    edgeKind: StructureEdgeKind,
    dynamicCategory: StructureUnresolvedCategory,
    owner: string,
    node: ts.Node,
    sf: ts.SourceFile,
    countExternal: () => void,
  ): void {
    switch (resolution.kind) {
      case 'symbol':
        addEdge(edgeKind, owner, resolution.symbol.fqn, node, sf);
        break;
      case 'external':
        countExternal();
        break;
      case 'local':
        skippedLocal++;
        break;
      case 'dynamic':
        addUnresolved(dynamicCategory, resolution.reason, node, sf);
        break;
      case 'unresolved':
        addUnresolved('unresolved-symbol', resolution.reason, node, sf);
        break;
    }
  }

  // ---- Pass B: walk each file for imports, renders and hook calls. ---------------------------
  function visit(node: ts.Node, owner: string, sf: ts.SourceFile): void {
    const moduleFqn = loaded.relativePath(sf.fileName);
    if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
      handleJsxTag(node.tagName, owner, sf);
    } else if (ts.isCallExpression(node)) {
      const callee = node.expression;
      const arg = node.arguments[0];
      if (callee.kind === ts.SyntaxKind.ImportKeyword || (ts.isIdentifier(callee) && callee.text === 'require' && node.arguments.length === 1)) {
        const isImport = callee.kind === ts.SyntaxKind.ImportKeyword;
        if (arg && ts.isStringLiteralLike(arg)) {
          handleModuleReference('imports', arg, arg.text, moduleFqn, node, sf);
        } else if (isImport || arg) {
          addUnresolved('dynamic-import', `${isImport ? 'import()' : 'require()'} argument is not a string literal`, node, sf);
        }
      } else {
        handleHookCall(node, owner, sf);
      }
    } else if (ts.isImportTypeNode(node) && ts.isLiteralTypeNode(node.argument) && ts.isStringLiteral(node.argument.literal)) {
      handleModuleReference('imports', node.argument.literal, node.argument.literal.text, moduleFqn, node, sf);
    }
    ts.forEachChild(node, (child) => visit(child, owner, sf));
  }

  function walkFile(sf: ts.SourceFile): void {
    const moduleFqn = loaded.relativePath(sf.fileName);
    for (const statement of sf.statements) {
      if (ts.isImportDeclaration(statement) && ts.isStringLiteral(statement.moduleSpecifier)) {
        handleModuleReference('imports', statement.moduleSpecifier, statement.moduleSpecifier.text, moduleFqn, statement, sf);
      } else if (ts.isExportDeclaration(statement) && statement.moduleSpecifier && ts.isStringLiteral(statement.moduleSpecifier)) {
        handleModuleReference('reExports', statement.moduleSpecifier, statement.moduleSpecifier.text, moduleFqn, statement, sf);
      } else if (
        ts.isImportEqualsDeclaration(statement) &&
        ts.isExternalModuleReference(statement.moduleReference) &&
        ts.isStringLiteral(statement.moduleReference.expression)
      ) {
        handleModuleReference('imports', statement.moduleReference.expression, statement.moduleReference.expression.text, moduleFqn, statement, sf);
      }

      if (ts.isVariableStatement(statement)) {
        for (const decl of statement.declarationList.declarations) {
          visit(decl, ownerByDecl.get(decl) ?? moduleFqn, sf);
        }
      } else {
        visit(statement, ownerByDecl.get(statement) ?? moduleFqn, sf);
      }
    }
  }

  for (const sf of files) {
    detect(sf);
  }
  for (const sf of files) {
    walkFile(sf);
  }

  const symbolList = [...symbols.values()].sort((a, b) => (a.fqn < b.fqn ? -1 : a.fqn > b.fqn ? 1 : 0));
  const edgeList = [...edges.values()].sort((a, b) =>
    a.kind !== b.kind ? (a.kind < b.kind ? -1 : 1) : a.from !== b.from ? (a.from < b.from ? -1 : 1) : a.to < b.to ? -1 : a.to > b.to ? 1 : 0,
  );
  const byCategory: Record<string, number> = {};
  for (const u of unresolved) {
    byCategory[u.category] = (byCategory[u.category] ?? 0) + 1;
  }
  const count = (kind: StructureEdgeKind): number => edgeList.filter((e) => e.kind === kind).length;

  return {
    modules: [...moduleSet],
    symbols: symbolList,
    edges: edgeList,
    unresolved,
    stats: {
      modules: moduleSet.size,
      components: symbolList.filter((s) => s.kind === 'component').length,
      hooks: symbolList.filter((s) => s.kind === 'hook').length,
      edges: { imports: count('imports'), reExports: count('reExports'), renders: count('renders'), usesHook: count('usesHook') },
      unresolvedCount: unresolved.length,
      byCategory,
      external,
      skippedLocal,
    },
  };
}
