import ts from 'typescript';
import type { ResolutionTier, UnresolvedCategory } from './types.js';

/**
 * Constant folding (investigation §Q3.2) and the declared-unresolvable classifier (§Q3.3).
 * Every failure returns a specific category — nothing falls through uncategorized. Uses checker
 * symbol/declaration facts throughout; never AST-text guessing.
 */

/** Mirrors EndpointFacts.MaxResolutionDepth = 8 (src/Slnmap.Analysis/EndpointFacts.cs) — a
 * self-imposed bound against pathological/adversarial nesting, not a guess. */
const MAX_RESOLUTION_DEPTH = 8;

/**
 * Written behind a `{*}` whose value is a number, while a URL is being folded. It is part of the text, so that it
 * comes along wherever the text goes: through a URL helper, or into a function that is given the URL.
 * `readNumberHoles` takes it out again, before anything is reported.
 */
const NUMBER_MARK = '\u0001';

/** The template without its marks, and which of its holes, counted from 0, had one. */
export function readNumberHoles(marked: string): { template: string; numberHoles: number[] } {
  const afterHole = marked.split('{*}').slice(1);
  return {
    template: marked.split(NUMBER_MARK).join(''),
    numberHoles: afterHole.flatMap((text, i) => (text.startsWith(NUMBER_MARK) ? [i] : [])),
  };
}

function isNumber(expr: ts.Expression, checker: ts.TypeChecker): boolean {
  const type = checker.getNonNullableType(checker.getTypeAtLocation(expr));
  return (type.isUnion() ? type.types : [type]).every((part) => (part.flags & (ts.TypeFlags.NumberLike | ts.TypeFlags.BigIntLike)) !== 0);
}

export interface FoldFailure {
  category: UnresolvedCategory;
  detail: string;
}

export type FoldResult = { ok: true; value: string } | { ok: false; failure: FoldFailure };

export type UrlFoldResult =
  | { ok: true; value: string; resolutionTier: ResolutionTier }
  | { ok: false; failure: FoldFailure };

function truncate(text: string, max = 60): string {
  const collapsed = text.replace(/\s+/g, ' ').trim();
  return collapsed.length <= max ? collapsed : `${collapsed.slice(0, max)}…`;
}

/**
 * v0.12.2 (foreign-patterns-trial finding #3): a `+`-built URL argument whose failing operand is
 * one of the two GENERIC "just a normal runtime value" categories is a recognizable SHAPE —
 * string concatenation — worth naming specifically rather than reporting the operand's own
 * generic reason. A MORE SPECIFIC failure (dynamic-base-url, dynamic-import-or-indirection,
 * resolution-depth-exceeded) is a qualitatively more informative diagnosis and always wins,
 * unchanged — the same "specific beats generic" precedent `foldUrlArgument`'s template-hole
 * handling already applies below.
 */
const GENERIC_RUNTIME_CATEGORIES: ReadonlySet<UnresolvedCategory> = new Set([
  'runtime-computed-segment',
  'non-constant-identifier',
]);

function asConcatenationFailure(failure: FoldFailure, node: ts.BinaryExpression): FoldFailure {
  if (!GENERIC_RUNTIME_CATEGORIES.has(failure.category)) {
    return failure;
  }
  return {
    category: 'string-concatenation',
    detail: `URL is built via string concatenation with a non-constant part: '${truncate(node.getText())}'`,
  };
}

export function unwrap(expr: ts.Expression): ts.Expression {
  for (;;) {
    if (ts.isParenthesizedExpression(expr)) {
      expr = expr.expression;
      continue;
    }
    if (ts.isAsExpression(expr) || ts.isSatisfiesExpression(expr)) {
      expr = expr.expression;
      continue;
    }
    if (ts.isNonNullExpression(expr)) {
      expr = expr.expression;
      continue;
    }
    return expr;
  }
}

/** True for a dynamic `import(...)` call or a `require(...)` call, optionally behind `await`. */
function isDynamicImportOrRequire(expr: ts.Expression): boolean {
  const e = unwrap(expr);
  if (ts.isAwaitExpression(e)) {
    return isDynamicImportOrRequire(e.expression);
  }
  if (ts.isCallExpression(e)) {
    if (e.expression.kind === ts.SyntaxKind.ImportKeyword) {
      return true; // dynamic import()
    }
    if (ts.isIdentifier(e.expression) && e.expression.text === 'require') {
      return true;
    }
  }
  return false;
}

/**
 * Whether `expr`'s resolution chain (property-access base, or one hop through a const
 * identifier's initializer) touches a dynamic `import()`/`require()` — used both for the URL
 * argument and for an HTTP-verb-call receiver (e.g. `(await import('./client')).default.get(...)`).
 */
export function tracesThroughDynamicImportOrRequire(
  expr: ts.Expression,
  checker: ts.TypeChecker,
  depth = MAX_RESOLUTION_DEPTH,
): boolean {
  if (depth <= 0) {
    return false;
  }
  const e = unwrap(expr);
  if (isDynamicImportOrRequire(e)) {
    return true;
  }
  if (ts.isPropertyAccessExpression(e)) {
    return tracesThroughDynamicImportOrRequire(e.expression, checker, depth - 1);
  }
  if (ts.isIdentifier(e)) {
    const symbol = checker.getSymbolAtLocation(e);
    const decl = symbol?.valueDeclaration ?? symbol?.declarations?.[0];
    if (!decl) {
      return false;
    }
    if (ts.isVariableDeclaration(decl) && decl.initializer) {
      return isDynamicImportOrRequire(decl.initializer);
    }
    if (ts.isBindingElement(decl)) {
      // `const { default: apiClient } = await import('./apiClient')` — a very common real-world
      // shape (seen in production React code). The binding element
      // itself has no initializer; the relevant expression is the ENCLOSING variable
      // declaration's initializer, since that is what the whole destructuring pulls from.
      let ancestor: ts.Node = decl.parent;
      while (!ts.isVariableDeclaration(ancestor) && ancestor.parent) {
        ancestor = ancestor.parent;
      }
      if (ts.isVariableDeclaration(ancestor) && ancestor.initializer) {
        return isDynamicImportOrRequire(ancestor.initializer);
      }
    }
  }
  return false;
}

/**
 * True for `process.env.X` / `process.env['X']`. Deliberately a NAME check on `process`, not a
 * symbol-resolved one (contrast `isAmbientGlobalFetch` in detection.ts, which resolves through
 * the checker): verifying `process` resolves to `@types/node`'s ambient declaration turned out to
 * depend on `ts.sys.getCurrentDirectory()` (Node's own type-roots acquisition walks up from the
 * process's CWD, not just the analyzed project's directory) — a real, empirically-found
 * non-determinism risk for a tool invoked via `npx` from an arbitrary working directory (it
 * could pick up `slnmap-ts`'s OWN `node_modules/@types/node` depending on where the caller's
 * shell happens to be). `process` is, in practice, essentially never locally shadowed the way
 * `fetch` commonly is (as an injected/mockable HTTP client parameter) — a name check is an
 * acceptable, deterministic trade-off for this one narrow, well-known global.
 */
function isProcessEnvAccess(expr: ts.Expression): boolean {
  if (!ts.isPropertyAccessExpression(expr) && !ts.isElementAccessExpression(expr)) {
    return false;
  }
  const base = expr.expression;
  if (!ts.isPropertyAccessExpression(base) || base.name.text !== 'env') {
    return false;
  }
  const root = base.expression;
  return ts.isIdentifier(root) && root.text === 'process';
}

/** Follows a symbol through any number of alias hops (imports, re-exports, barrel renames) to
 * its original declaring symbol. */
export function resolveAlias(symbol: ts.Symbol, checker: ts.TypeChecker): ts.Symbol {
  let current = symbol;
  for (let hops = 0; hops < 32 && (current.flags & ts.SymbolFlags.Alias) !== 0; hops++) {
    let next: ts.Symbol;
    try {
      next = checker.getAliasedSymbol(current);
    } catch {
      break; // unresolved external (e.g. an untyped module) — stop where we are
    }
    if (next === current) {
      break;
    }
    current = next;
  }
  return current;
}

/** The symbol an identifier stands for; in `{ url }`, the variable and not the property it fills. */
export function symbolOf(node: ts.Node, checker: ts.TypeChecker): ts.Symbol | undefined {
  return ts.isShorthandPropertyAssignment(node.parent) && node.parent.name === node
    ? checker.getShorthandAssignmentValueSymbol(node.parent)
    : checker.getSymbolAtLocation(node);
}

/** A function whose single returned expression can stand for a call to it. */
export type FunctionWithBody = ts.ArrowFunction | ts.FunctionExpression | ts.MethodDeclaration | ts.FunctionDeclaration;

/**
 * The one expression a function returns: an arrow's concise body, or a block that is one
 * `return <expr>;` statement, with only `const` declarations before it. Anything else (an `if`/`else`,
 * no return) gives `undefined`: what a call evaluates to is then not readable from the source, and it
 * is never guessed.
 */
export function returnedExpression(fn: FunctionWithBody): ts.Expression | undefined {
  const body = fn.body;
  if (!body) {
    return undefined;
  }
  if (!ts.isBlock(body)) {
    return body; // arrow concise body: `url => expr`
  }
  const statement = body.statements.at(-1);
  const consts = body.statements.slice(0, -1);
  return statement && ts.isReturnStatement(statement) && consts.every(isConstStatement) ? statement.expression : undefined;
}

/** Every expression a function can return, or `undefined` when a `return` has none. */
export function returnedExpressions(fn: FunctionWithBody): ts.Expression[] | undefined {
  const only = returnedExpression(fn);
  if (only) {
    return [only];
  }
  const returned: (ts.Expression | undefined)[] = [];
  const visit = (node: ts.Node): void => {
    if (ts.isReturnStatement(node)) {
      returned.push(node.expression);
    } else if (!ts.isFunctionLike(node)) {
      ts.forEachChild(node, visit);
    }
  };
  if (fn.body) {
    visit(fn.body);
  }
  return returned.length > 0 && returned.every((expression) => expression !== undefined) ? returned : undefined;
}

/** Whether a function assigns to its own parameter (`url = normalize(url)`): what the caller passed is
 * then not what the function uses. */
export function isReassigned(parameter: ts.Symbol, fn: ts.Node, checker: ts.TypeChecker): boolean {
  let found = false;
  const visit = (node: ts.Node): void => {
    if (
      ts.isBinaryExpression(node) &&
      node.operatorToken.kind >= ts.SyntaxKind.FirstAssignment &&
      node.operatorToken.kind <= ts.SyntaxKind.LastAssignment &&
      ts.isIdentifier(node.left) &&
      checker.getSymbolAtLocation(node.left) === parameter
    ) {
      found = true;
    }
    if (!found) {
      ts.forEachChild(node, visit);
    }
  };
  visit(fn);
  return found;
}

function isConstStatement(statement: ts.Statement): boolean {
  return ts.isVariableStatement(statement) && (statement.declarationList.flags & ts.NodeFlags.Const) !== 0;
}

/** Whether the (simple-identifier) root of a property-access chain is itself `const`-declared —
 * an object's literal property is only trustworthy if the binding holding the object can't be
 * reassigned wholesale. Non-identifier roots (a nested call, etc.) are not blocked by this check;
 * they fail resolution on their own terms further down the recursion. Exported for reuse by
 * detection.ts's HTTP-wrapper resolution (a wrapper's receiver must be as const-rooted as any
 * other object-literal property access). */
export function isConstRootedOrNotApplicable(expr: ts.Expression, checker: ts.TypeChecker): boolean {
  const e = unwrap(expr);
  if (!ts.isIdentifier(e)) {
    return true;
  }
  const symbol = checker.getSymbolAtLocation(e);
  const decl = symbol?.valueDeclaration ?? symbol?.declarations?.[0];
  if (!decl || !ts.isVariableDeclaration(decl)) {
    return true;
  }
  const declList = decl.parent;
  return ts.isVariableDeclarationList(declList) && (declList.flags & ts.NodeFlags.Const) !== 0;
}

/**
 * Resolves an expression to a compile-time string constant, or a specific declared-unresolvable
 * category. Handles: string/numeric literals, `+` concatenation, const identifiers (through
 * their initializer), and object-literal property access (API_ROUTES-style, §Q3.2 row 3), all
 * recursively up to MAX_RESOLUTION_DEPTH hops.
 *
 * `substitutions`, when supplied, is checked before any other identifier handling: if an
 * identifier's symbol is a key, its already-folded text is used verbatim instead of resolving
 * the identifier's own declaration. This is how the HTTP-wrapper resolution path (detection.ts's
 * `resolveHttpWrapper`) splices an original call site's folded URL argument into the wrapper
 * function's OWN parameter reference — e.g. `requests.get: url => superagent.get(\`${API_ROOT}${url}\`)`
 * — without reimplementing template/constant folding: the wrapper's own template is folded
 * normally, and only the one identifier that IS the wrapper's parameter resolves differently.
 */
export function resolveConstantExpression(
  expr: ts.Expression,
  checker: ts.TypeChecker,
  depth = MAX_RESOLUTION_DEPTH,
  substitutions?: ReadonlyMap<ts.Symbol, string>,
): FoldResult {
  const e = unwrap(expr);

  if (substitutions && ts.isIdentifier(e)) {
    const symbol = symbolOf(e, checker);
    if (symbol && substitutions.has(symbol)) {
      return { ok: true, value: substitutions.get(symbol)! };
    }
  }

  if (depth <= 0) {
    return {
      ok: false,
      failure: {
        category: 'resolution-depth-exceeded',
        detail: `resolution exceeded ${MAX_RESOLUTION_DEPTH} hops at '${truncate(e.getText())}'`,
      },
    };
  }

  if (ts.isStringLiteralLike(e)) {
    return { ok: true, value: e.text };
  }
  if (ts.isNumericLiteral(e)) {
    return { ok: true, value: e.text };
  }

  if (isDynamicImportOrRequire(e)) {
    return {
      ok: false,
      failure: {
        category: 'dynamic-import-or-indirection',
        detail: `value flows through a dynamic import/require: '${truncate(e.getText())}'`,
      },
    };
  }

  if (isProcessEnvAccess(e)) {
    return {
      ok: false,
      failure: {
        category: 'dynamic-base-url',
        detail: `value is read from '${truncate(e.getText())}', an environment/runtime-configured value`,
      },
    };
  }

  if (ts.isBinaryExpression(e) && e.operatorToken.kind === ts.SyntaxKind.PlusToken) {
    const left = resolveConstantExpression(e.left, checker, depth - 1, substitutions);
    if (!left.ok) {
      return { ok: false, failure: asConcatenationFailure(left.failure, e) };
    }
    const right = resolveConstantExpression(e.right, checker, depth - 1, substitutions);
    if (!right.ok) {
      return { ok: false, failure: asConcatenationFailure(right.failure, e) };
    }
    return { ok: true, value: left.value + right.value };
  }

  if (ts.isIdentifier(e) || ts.isPropertyAccessExpression(e)) {
    const local = symbolOf(e, checker);
    // An imported name is an alias of the const it was exported as: read that declaration.
    const symbol = local && resolveAlias(local, checker);
    if (!symbol) {
      return {
        ok: false,
        failure: {
          category: 'runtime-computed-segment',
          detail: `'${truncate(e.getText())}' does not resolve to a symbol`,
        },
      };
    }

    const decl = symbol.valueDeclaration ?? symbol.declarations?.[0];

    if (decl && ts.isVariableDeclaration(decl) && decl.initializer) {
      const declList = decl.parent;
      const isConst = ts.isVariableDeclarationList(declList) && (declList.flags & ts.NodeFlags.Const) !== 0;
      if (!isConst) {
        return {
          ok: false,
          failure: {
            category: 'non-constant-identifier',
            detail: `'${symbol.getName()}' is not declared 'const' — a mutable binding is never treated as a compile-time constant`,
          },
        };
      }
      if (isDynamicImportOrRequire(unwrap(decl.initializer))) {
        return {
          ok: false,
          failure: {
            category: 'dynamic-import-or-indirection',
            detail: `'${symbol.getName()}' is initialized from a dynamic import/require`,
          },
        };
      }
      return resolveConstantExpression(decl.initializer, checker, depth - 1, substitutions);
    }

    if (decl && ts.isPropertyAssignment(decl) && decl.initializer && ts.isPropertyAccessExpression(e)) {
      if (!isConstRootedOrNotApplicable(e.expression, checker)) {
        return {
          ok: false,
          failure: {
            category: 'non-constant-identifier',
            detail: `the object holding '${symbol.getName()}' is not const-rooted`,
          },
        };
      }
      return resolveConstantExpression(decl.initializer, checker, depth - 1, substitutions);
    }

    return {
      ok: false,
      failure: {
        category: 'runtime-computed-segment',
        detail: `'${truncate(e.getText())}' does not resolve to a literal-holding declaration`,
      },
    };
  }

  return {
    ok: false,
    failure: {
      category: 'runtime-computed-segment',
      detail: `'${truncate(e.getText())}' is not a compile-time-resolvable expression`,
    },
  };
}

/**
 * v0.15.0: whether every value `expr` can take is empty or starts with `?` — the shape of an
 * optional query string appended to a path: `${query ? \`?${query}\` : ''}`, `${qs && '?' + qs}`,
 * or a const holding one of those. Such a hole is not a path segment, and folding it to `{*}`
 * made `/Promotions/${id}/linked-carts${query ? ...}` the orphan `/Promotions/{*}/linked-carts{*}`
 * in a production frontend, while the endpoint `/Promotions/{id}/linked-carts` existed. Anything else — a bare
 * `${suffix}` whose values are unknown — stays an honest `{*}` hole.
 */
function isQueryStringShaped(expr: ts.Expression, checker: ts.TypeChecker, depth = MAX_RESOLUTION_DEPTH): boolean {
  if (depth <= 0) {
    return false;
  }
  const e = unwrap(expr);
  if (ts.isStringLiteralLike(e)) {
    return e.text === '' || e.text.startsWith('?');
  }
  if (ts.isTemplateExpression(e)) {
    return e.head.text.startsWith('?');
  }
  if (ts.isConditionalExpression(e)) {
    return isQueryStringShaped(e.whenTrue, checker, depth - 1) && isQueryStringShaped(e.whenFalse, checker, depth - 1);
  }
  if (ts.isBinaryExpression(e)) {
    switch (e.operatorToken.kind) {
      case ts.SyntaxKind.PlusToken:
        return isQueryStringShaped(e.left, checker, depth - 1);
      case ts.SyntaxKind.AmpersandAmpersandToken:
        // `qs && '?' + qs`: the value is either the (falsy) left operand or the right one.
        return isQueryStringShaped(e.right, checker, depth - 1);
      case ts.SyntaxKind.BarBarToken:
      case ts.SyntaxKind.QuestionQuestionToken:
        return isQueryStringShaped(e.left, checker, depth - 1) && isQueryStringShaped(e.right, checker, depth - 1);
      default:
        return false;
    }
  }
  if (ts.isIdentifier(e)) {
    // `const query = qs ? \`?${qs}\` : ''` one hop away — the same const-only rule
    // resolveConstantExpression applies: a mutable binding is never trusted.
    const symbol = checker.getSymbolAtLocation(e);
    const decl = symbol?.valueDeclaration ?? symbol?.declarations?.[0];
    if (decl && ts.isVariableDeclaration(decl) && decl.initializer) {
      const declList = decl.parent;
      const isConst = ts.isVariableDeclarationList(declList) && (declList.flags & ts.NodeFlags.Const) !== 0;
      return isConst && isQueryStringShaped(decl.initializer, checker, depth - 1);
    }
  }
  return false;
}

/** The initializer of the `const` an identifier names (through an import); a mutable binding has none. */
export function constInitializer(e: ts.Identifier, checker: ts.TypeChecker): ts.Expression | undefined {
  const local = symbolOf(e, checker);
  const symbol = local && resolveAlias(local, checker);
  const decl = symbol?.valueDeclaration ?? symbol?.declarations?.[0];
  if (!decl || !ts.isVariableDeclaration(decl) || !decl.initializer || !ts.isVariableDeclarationList(decl.parent)) {
    return undefined;
  }
  return (decl.parent.flags & ts.NodeFlags.Const) !== 0 ? decl.initializer : undefined;
}

/** The classes that others in the project extend, by program: see `noteExtendedClasses`. */
const extendedClasses = new WeakMap<ts.TypeChecker, Set<ts.Node>>();

/** Records which classes have a subclass, so that `calledFunction` knows which methods are final. */
export function noteExtendedClasses(checker: ts.TypeChecker, files: ts.SourceFile[]): void {
  const extended = new Set<ts.Node>();
  const visit = (node: ts.Node): void => {
    if (ts.isClassLike(node)) {
      const base = node.heritageClauses?.find((clause) => clause.token === ts.SyntaxKind.ExtendsKeyword)?.types[0];
      const symbol = base && checker.getSymbolAtLocation(base.expression);
      (symbol ? resolveAlias(symbol, checker).declarations ?? [] : []).forEach((declaration) => extended.add(declaration));
    }
    ts.forEachChild(node, visit);
  };
  files.filter((file) => /\bclass\b[^{]*\bextends\b/.test(file.text)).forEach(visit);
  extendedClasses.set(checker, extended);
}

/**
 * The function a call runs, when the source settles it: a function declaration, a `const` arrow or
 * function expression, an object literal's member, or a method. An instance method that is not private
 * can be overridden, so it is only read when no class in the project extends its class.
 */
function calledFunction(callee: ts.Expression, checker: ts.TypeChecker): FunctionWithBody | undefined {
  const e = unwrap(callee);
  const name = ts.isPropertyAccessExpression(e) ? e.name : e;
  if (!ts.isIdentifier(name) && !ts.isPrivateIdentifier(name)) {
    return undefined;
  }
  if (ts.isPropertyAccessExpression(e) && !isConstRootedOrNotApplicable(e.expression, checker)) {
    return undefined;
  }
  const local = checker.getSymbolAtLocation(name);
  const symbol = local && resolveAlias(local, checker);
  const decl = symbol?.valueDeclaration ?? symbol?.declarations?.[0];
  if (!decl) {
    return undefined;
  }
  if (ts.isFunctionDeclaration(decl)) {
    return decl.body ? decl : undefined;
  }
  if (ts.isMethodDeclaration(decl)) {
    const fixed =
      ts.isObjectLiteralExpression(decl.parent) ||
      ts.isPrivateIdentifier(decl.name) ||
      (ts.getCombinedModifierFlags(decl) & (ts.ModifierFlags.Private | ts.ModifierFlags.Static)) !== 0 ||
      (ts.isClassLike(decl.parent) && extendedClasses.get(checker)?.has(decl.parent) === false);
    return fixed && decl.body ? decl : undefined;
  }
  const value =
    ts.isPropertyAssignment(decl) ? decl.initializer
    : ts.isVariableDeclaration(decl) && ts.isIdentifier(name) ? constInitializer(name, checker)
    : undefined;
  return value && (ts.isArrowFunction(value) || ts.isFunctionExpression(value)) ? value : undefined;
}

/** The one URL several expressions come to, when they differ at most in their query string. */
function onePath(urls: UrlFoldResult[]): UrlFoldResult | undefined {
  const [first] = urls;
  if (!first || urls.length === 1) {
    return first;
  }
  const values = urls.map((url) => (url.ok ? url.value : undefined));
  if (!first.ok || values.every((value) => value === first.value)) {
    return first.ok ? first : undefined;
  }
  const path = first.value.split('?')[0]!;
  return path !== '' && values.every((value) => value?.split('?')[0] === path)
    ? { ok: true, value: `${path}?{*}`, resolutionTier: 'template-param-holes' }
    : undefined; // different URLs: this call site is not one endpoint
}

/** `null` or `undefined`: no request is sent for it, so a choice between it and a URL is that URL. */
function isNothing(expr: ts.Expression): boolean {
  const e = unwrap(expr);
  return e.kind === ts.SyntaxKind.NullKeyword || (ts.isIdentifier(e) && e.text === 'undefined');
}

/** What a condition comes to when constants settle it: `a === 'x'`, `a !== 'x'`, `path.startsWith('/')`. */
function decide(
  condition: ts.Expression,
  checker: ts.TypeChecker,
  substitutions: ReadonlyMap<ts.Symbol, string> | undefined,
): boolean | undefined {
  const e = unwrap(condition);
  const text = (expr: ts.Expression): string | undefined => {
    const folded = resolveConstantExpression(expr, checker, MAX_RESOLUTION_DEPTH, substitutions);
    return folded.ok ? folded.value : undefined;
  };
  if (ts.isBinaryExpression(e)) {
    const equal = e.operatorToken.kind === ts.SyntaxKind.EqualsEqualsEqualsToken;
    if (!equal && e.operatorToken.kind !== ts.SyntaxKind.ExclamationEqualsEqualsToken) {
      return undefined;
    }
    const left = text(e.left);
    const right = text(e.right);
    return left === undefined || right === undefined || left.includes('{*}') || right.includes('{*}')
      ? undefined
      : (left === right) === equal;
  }
  if (ts.isCallExpression(e) && ts.isPropertyAccessExpression(e.expression) && e.expression.name.text === 'startsWith') {
    const start = e.arguments.length === 1 ? text(e.arguments[0]!) : undefined;
    const written = text(e.expression.expression)?.split('{*}');
    if (start === undefined || !written) {
      return undefined;
    }
    // Past the first hole nothing is known, so a prefix that reaches it is not settled.
    return written.length > 1 && written[0]!.length < start.length ? undefined : written[0]!.startsWith(start);
  }
  return undefined;
}

/** A URL with at least one written segment, or a failure that says more than "some runtime value" (a
 * base URL read from the environment, for one); otherwise nothing, and the call site keeps the reason
 * it already has: `{*}{*}` would match no endpoint and explain nothing. */
function informative(folded: UrlFoldResult): UrlFoldResult | undefined {
  const says = folded.ok ? /\w/.test(folded.value) : !GENERIC_RUNTIME_CATEGORIES.has(folded.failure.category);
  return says ? folded : undefined;
}

/**
 * A URL that is built before the call instead of in its argument (slnmap-ts 0.5.0):
 *   - a `const` holding a template: `const url = \`/Orders/${id}\`; api.get(url)`;
 *   - a choice whose branches are one path, with and without a query string:
 *     `qs ? \`${base}?${qs}\` : base`; one that constants decide (`action === 'import'` where the
 *     caller passed 'import'); or one between a URL and `null`;
 *   - a helper that only returns the URL: `const orderUrl = (id) => \`/Orders/${id}\``, or one path
 *     with and without a query string from several `return`s. Its
 *     parameters are replaced by the arguments that are constants or paths (`this.url(id, 'preview')`);
 *     the others stay `{*}` holes, like any runtime value in a template.
 * `undefined` when `expr` is none of these - the caller keeps its own, more specific failure.
 */
function foldIndirectUrl(
  expr: ts.Expression,
  checker: ts.TypeChecker,
  substitutions: ReadonlyMap<ts.Symbol, string> | undefined,
  depth: number,
): UrlFoldResult | undefined {
  if (depth <= 0) {
    return undefined;
  }
  const e = unwrap(expr);

  if (ts.isIdentifier(e)) {
    const initializer = constInitializer(e, checker);
    return initializer && informative(foldUrlArgument(initializer, checker, substitutions, depth - 1));
  }

  if (ts.isConditionalExpression(e)) {
    const decided = decide(e.condition, checker, substitutions);
    const only =
      decided !== undefined ? (decided ? e.whenTrue : e.whenFalse)
      : isNothing(e.whenFalse) ? e.whenTrue
      : isNothing(e.whenTrue) ? e.whenFalse
      : undefined;
    if (only) {
      return informative(foldUrlArgument(only, checker, substitutions, depth - 1));
    }
    return onePath([e.whenTrue, e.whenFalse].map((branch) => foldUrlArgument(branch, checker, substitutions, depth - 1)));
  }

  if (ts.isCallExpression(e)) {
    const fn = calledFunction(e.expression, checker);
    const returned = fn && returnedExpressions(fn);
    if (!fn || !returned) {
      return undefined;
    }
    const inner = new Map(substitutions ?? []);
    fn.parameters.forEach((parameter, i) => {
      const argument = e.arguments[i];
      const symbol = ts.isIdentifier(parameter.name) ? checker.getSymbolAtLocation(parameter.name) : undefined;
      const constant = argument && symbol && resolveConstantExpression(argument, checker, depth - 1, substitutions);
      // `withParams(\`${BASE}/Orders/${id}\`, params)`: not a constant, but a path all the same.
      const value = !argument || !symbol || constant?.ok ? constant : informative(foldUrlArgument(argument, checker, substitutions, depth - 1));
      if (symbol && value?.ok && (returned.length === 1 || !isReassigned(symbol, fn, checker))) {
        inner.set(symbol, value.value);
      }
    });
    const folded = onePath(returned.map((expression) => foldUrlArgument(expression, checker, inner, depth - 1)));
    return folded && informative(folded);
  }

  return undefined;
}

/**
 * The path a template hole stands for, when it is one built elsewhere (`foldIndirectUrl`) and not a
 * plain value: `/Orders/{*}` for `${orderUrl(id)}`. A value with no slash is an ordinary segment and
 * stays a `{*}` hole; one with a query string can't be followed by more path, so it does too.
 */
function pathInHole(
  expr: ts.Expression,
  checker: ts.TypeChecker,
  substitutions: ReadonlyMap<ts.Symbol, string> | undefined,
  depth: number,
): string | undefined {
  const folded = foldIndirectUrl(expr, checker, substitutions, depth - 1);
  return folded?.ok && folded.value.startsWith('/') && !folded.value.includes('?') ? folded.value : undefined;
}

/**
 * Folds the URL argument of a recognized HTTP call to a route template. A template literal
 * ALWAYS succeeds (investigation §Q3.2 row 6): literal segments are kept verbatim and every
 * unresolvable hole becomes an anonymous `{*}` token — only a bare (non-template) argument that
 * fails to resolve at all pushes the call site to the declared-unresolvable bucket. A hole that
 * can only ever be a query string (see `isQueryStringShaped`) becomes `?{*}` instead, so the path
 * before it stays intact (v0.15.0).
 *
 * An argument that is not itself a URL is followed to where the URL is built (`foldIndirectUrl`).
 *
 * `substitutions` forwards straight through to `resolveConstantExpression` — see its doc comment.
 */
export function foldUrlArgument(
  expr: ts.Expression,
  checker: ts.TypeChecker,
  substitutions?: ReadonlyMap<ts.Symbol, string>,
  depth = MAX_RESOLUTION_DEPTH,
): UrlFoldResult {
  const e = unwrap(expr);

  if (ts.isNoSubstitutionTemplateLiteral(e)) {
    return { ok: true, value: e.text, resolutionTier: 'literal' };
  }

  if (ts.isTemplateExpression(e)) {
    let out = e.head.text;
    let hasHole = false;
    for (const span of e.templateSpans) {
      const hole = resolveConstantExpression(span.expression, checker, MAX_RESOLUTION_DEPTH, substitutions);
      const path =
        hole.ok || hole.failure.category !== 'runtime-computed-segment'
          ? undefined
          : pathInHole(span.expression, checker, substitutions, depth);
      if (hole.ok) {
        out += hole.value;
      } else if (isQueryStringShaped(span.expression, checker)) {
        // An optional query string, not a path segment: the path is complete up to here.
        out += '?{*}';
        hasHole = true;
      } else if (path !== undefined) {
        // `${orderUrl(id)}/lines`: the hole is itself the beginning of the path.
        out += path;
        hasHole ||= path.includes('{*}');
      } else if (hole.failure.category === 'runtime-computed-segment' || hole.failure.category === 'string-concatenation') {
        // The generic "some runtime value flows in" bucket — including a concatenation-shaped
        // one, v0.12.2 — is exactly an ordinary template hole (§Q3.2 row 6 / Case B's
        // `${module}`/`${taskId}`) — becomes an anonymous {*} token and the template still
        // resolves as a whole.
        out += out !== '' && !out.includes('?') && isNumber(span.expression, checker) ? `{*}${NUMBER_MARK}` : '{*}';
        hasHole = true;
      } else {
        // A MORE SPECIFIC failure (dynamic-base-url, non-constant-identifier,
        // dynamic-import-or-indirection, resolution-depth-exceeded) is a qualitatively
        // different, worth-surfacing situation — it propagates and marks the whole call site
        // unresolved under that specific category rather than being silently swallowed into
        // a {*} hole. First such specific failure wins, in left-to-right source order.
        return hole;
      }
      out += span.literal.text;
    }
    return { ok: true, value: out, resolutionTier: hasHole ? 'template-param-holes' : 'template-folded' };
  }

  const result = resolveConstantExpression(e, checker, MAX_RESOLUTION_DEPTH, substitutions);
  if (!result.ok) {
    // Only a generic failure is worth following: a chain of consts past the depth bound, say, has
    // already been followed as far as it will be.
    return (result.failure.category === 'runtime-computed-segment' && foldIndirectUrl(e, checker, substitutions, depth)) || result;
  }
  return { ok: true, value: result.value, resolutionTier: ts.isStringLiteralLike(e) ? 'literal' : 'const-resolved' };
}

/**
 * What `{ save }` takes out of a module that is loaded on demand, however the module got here:
 * `await import('./orders')`, a helper that returns it, one of several in `Promise.all`.
 */
export function exportTakenOut(checker: ts.TypeChecker, element: ts.BindingElement): ts.Symbol | undefined {
  const name = element.propertyName ?? element.name;
  if (!ts.isObjectBindingPattern(element.parent) || !ts.isIdentifier(name) || element.dotDotDotToken) {
    return undefined;
  }
  return holdsModule(checker, element.parent) ? checker.getTypeAtLocation(element.parent).getProperty(name.text) : undefined;
}

/** `const orders = await import('./orders')`: what `node` holds is a module, not a value of one. */
export function holdsModule(checker: ts.TypeChecker, node: ts.Node): boolean {
  return ((checker.getTypeAtLocation(node).symbol?.flags ?? 0) & ts.SymbolFlags.ValueModule) !== 0;
}
