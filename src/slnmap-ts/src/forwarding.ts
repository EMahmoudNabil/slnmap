import ts from 'typescript';
import { mayHold } from './detection.js';
import type { LoadedProgram } from './program.js';
import { constInitializer, foldUrlArgument, isReassigned, resolveAlias, resolveConstantExpression, symbolOf, unwrap, type UrlFoldResult } from './resolve.js';

/**
 * v0.5.0: a function that takes the URL as a parameter - `downloadFile(url)`, `useBlob(url)`,
 * `backendFetch(path, init)` - holds one HTTP call whose URL nobody can read there. The URLs are where
 * it is called, and until now those calls were in no answer at all: an endpoint reached only through
 * such a helper looked unused. Each call of the helper is reported as a call site of its own instead.
 */

/** How many helpers may hand the same URL on: a page's own `run(url)`, a hook, a service and its private
 * function are four. */
const MAX_LEVELS = 5;

type FunctionNode = ts.SignatureDeclaration;

/** What a call passes for each parameter; `null` when it passes nothing and there is no default. */
type Bound = Map<ts.Symbol, ts.Expression | null>;

export interface ForwardedSite {
  call: ts.CallExpression;
  url: UrlFoldResult;
  /** Every parameter between this call and the HTTP call, for reading the verb of a `fetch`. */
  bound: Bound;
  /** `call` does not send the request: it makes an object that has the request as a member. */
  fromFactory: boolean;
}

export interface Forwarding {
  sites: ForwardedSite[];
  /** The helper is also used as a value, so it can have callers that are not among `sites`. */
  escapes: boolean;
}

/** Whether a fold produced a path with at least one written segment: `{*}/{*}` says nothing. */
export function namesAPath(url: UrlFoldResult): boolean {
  return url.ok && /\w/.test(url.value.split('?')[0]!);
}

/** Whether it is also known what the path hangs on: `{*}/connections` could be under any prefix. */
export function isRooted(url: UrlFoldResult): boolean {
  return namesAPath(url) && url.ok && !url.value.startsWith('{*}');
}

interface Uses {
  calls: ts.CallExpression[];
  values: ts.Identifier[];
}

export class UrlForwarding {
  private readonly checker: ts.TypeChecker;
  private readonly files: ts.SourceFile[];
  private readonly usesByName = new Map<string, Uses>();

  constructor({ program, checker, inProject }: LoadedProgram) {
    this.checker = checker;
    this.files = program.getSourceFiles().filter((file) => inProject(file.fileName));
  }

  /**
   * The calls that decide `url`, the argument of an HTTP call. `undefined` when it is not a parameter,
   * or when no caller in the project settles it: the HTTP call then stays the one (unresolved) record.
   */
  trace(url: ts.Expression): Forwarding | undefined {
    const forwarding = this.expand(url, [url], [], MAX_LEVELS, url);
    return forwarding?.sites.some((site) => namesAPath(site.url)) ? forwarding : undefined;
  }

  /**
   * v0.7.0: the calls that decide what `${base}/connections` hangs on. The path is written at the HTTP
   * call and only its beginning comes through a parameter, most often that of a factory:
   * `createOrderService('/Orders')` makes every call of the service, and each call of the factory is a set of
   * call sites of its own. `undefined` when no caller names the beginning.
   */
  traceBase(url: ts.Expression): Forwarding | undefined {
    const base = this.beginningOf(url);
    const forwarding = base && this.expand(url, [base], [], MAX_LEVELS, url);
    return forwarding?.sites.some((site) => isRooted(site.url)) ? forwarding : undefined;
  }

  /**
   * The beginnings `${BASE_OF[source]}/services` can have: the values of a `const` object that is written
   * out. `undefined` when it is no such lookup, or when one of the values is not a constant.
   */
  basesInTable(url: ts.Expression): string[] | undefined {
    const base = this.beginningOf(url);
    if (!base || !ts.isElementAccessExpression(base) || !ts.isIdentifier(base.expression)) {
      return undefined;
    }
    const initializer = constInitializer(base.expression, this.checker);
    const table = initializer && unwrap(initializer);
    if (!table || !ts.isObjectLiteralExpression(table) || table.properties.length === 0) {
      return undefined;
    }
    const values = table.properties.map((property) => {
      const value = ts.isPropertyAssignment(property) ? foldUrlArgument(property.initializer, this.checker) : undefined;
      return value?.ok && value.value.startsWith('/') && !value.value.includes('{*}') ? value.value : undefined;
    });
    return values.every((value) => value !== undefined) ? [...new Set(values)] : undefined;
  }

  /** `base` in `${base}/orders` and in `base + '/orders'`, also when the URL is a `const` made before the call. */
  private beginningOf(url: ts.Expression, hops = 4): ts.Expression | undefined {
    const e = unwrap(url);
    if (ts.isTemplateExpression(e)) {
      return e.head.text === '' ? unwrap(e.templateSpans[0]!.expression) : undefined;
    }
    if (ts.isBinaryExpression(e) && e.operatorToken.kind === ts.SyntaxKind.PlusToken) {
      return this.beginningOf(e.left, hops) ?? unwrap(e.left);
    }
    const initializer = ts.isIdentifier(e) && hops > 0 ? constInitializer(e, this.checker) : undefined;
    return initializer && this.beginningOf(initializer, hops - 1);
  }

  /** `chain` holds what each call passes, outermost call first; `at` is where the request is, or the last call towards it. */
  private expand(url: ts.Expression, expressions: ts.Expression[], chain: Bound[], levels: number, at: ts.Node, made = false): Forwarding | undefined {
    if (levels <= 0) {
      return undefined;
    }
    for (const [fn, parameters] of this.parametersIn(expressions)) {
      const { calls, escapes } = this.callersOf(fn);
      if (calls.length === 0) {
        continue;
      }
      const sites: ForwardedSite[] = [];
      const fromFactory = made || isMemberMadeBy(fn, at);
      for (const call of calls) {
        const bound = this.bind(fn, call);
        const all = [bound, ...chain];
        const folded = foldUrlArgument(url, this.checker, this.substitutions(all));
        const passed = [...parameters].map((parameter) => bound.get(parameter)).filter((value) => value != null);
        const site = { call, url: namesAPath(folded) ? folded : notReadable(passed), bound: new Map(all.flatMap((level) => [...level])), fromFactory };
        const further = isRooted(folded) ? undefined : this.expand(url, passed, all, levels - 1, call, fromFactory);
        // `{*}/file` is a better answer than callers further out who say nothing either.
        const outer = !namesAPath(folded) || further?.sites.some((s) => isRooted(s.url)) ? further : undefined;
        if (outer) {
          sites.push(...outer.sites);
        }
        if (!outer || outer.escapes) {
          sites.push(site);
        }
      }
      return { sites, escapes };
    }
    return undefined;
  }

  /** The parameters the expressions read, by function: directly, or through a `const` made from one. */
  private parametersIn(expressions: ts.Expression[]): Map<FunctionNode, Set<ts.Symbol>> {
    const found = new Map<FunctionNode, Set<ts.Symbol>>();
    const visit = (node: ts.Node, hops: number): void => {
      if (ts.isPropertyAccessExpression(node) || ts.isFunctionLike(node)) {
        return; // `file.url`: an object's member, which no argument text can stand for
      }
      if (!ts.isIdentifier(node)) {
        ts.forEachChild(node, (child) => visit(child, hops));
        return;
      }
      const symbol = symbolOf(node, this.checker);
      const fn = symbol && functionOfParameter(symbol);
      if (fn) {
        if (!isReassigned(symbol, fn, this.checker)) {
          found.set(fn, (found.get(fn) ?? new Set()).add(symbol));
        }
        return;
      }
      const initializer = hops > 0 ? constInitializer(node, this.checker) : undefined;
      if (initializer) {
        visit(initializer, hops - 1);
      }
    };
    expressions.forEach((expression) => visit(expression, 4));
    return found;
  }

  private callersOf(fn: FunctionNode): { calls: ts.CallExpression[]; escapes: boolean } {
    const name = nameOf(fn);
    if (!name) {
      return { calls: [], escapes: true };
    }
    const uses = this.usesOf(name.text);
    const declarations = new Set<ts.Node>([fn, ...this.contractsOf(name.parent, name.text)]);
    let escapes = isDefaultExport(fn);
    for (const value of uses.values.filter((v) => this.names(v, name))) {
      const property = ts.isPropertyAssignment(value.parent) || ts.isShorthandPropertyAssignment(value.parent) ? value.parent : undefined;
      const contracts = property ? this.contractsOf(property, name.text) : [];
      contracts.forEach((contract) => declarations.add(contract));
      escapes ||= contracts.length === 0;
    }
    return {
      calls: uses.calls.filter((call) => declarations.has(calledDeclaration(this.checker, call)!) && !isInside(call, fn)),
      escapes,
    };
  }

  /**
   * The interface members a function is called through: the one its object literal is typed by
   * (`return { download }` in a hook that returns `UseDownload`), or those its class implements.
   */
  private contractsOf(member: ts.Node, name: string): ts.Node[] {
    const types: (ts.Type | undefined)[] =
      ts.isObjectLiteralExpression(member.parent) ? [this.checker.getContextualType(member.parent)]
      : ts.isClassLike(member.parent) ?
        (member.parent.heritageClauses ?? [])
          .filter((clause) => clause.token === ts.SyntaxKind.ImplementsKeyword)
          .flatMap((clause) => clause.types.map((type) => this.checker.getTypeAtLocation(type)))
      : [];
    return types.flatMap((type) => type?.getProperty(name)?.declarations ?? []).filter((d) => d !== member);
  }

  private names(value: ts.Identifier, name: ts.Node): boolean {
    const symbol = symbolOf(value, this.checker);
    const declaration = symbol && resolveAlias(symbol, this.checker).valueDeclaration;
    return declaration !== undefined && ts.getNameOfDeclaration(declaration) === name;
  }

  /** Every place a name is called or used as a value, also under the name a file imports it as. */
  private usesOf(name: string): Uses {
    const known = this.usesByName.get(name);
    if (known) {
      return known;
    }
    const uses: Uses = { calls: [], values: [] };
    this.usesByName.set(name, uses);
    for (const file of this.files) {
      if (!file.text.includes(name)) {
        continue;
      }
      const names = new Set([name, ...importedAs(file, name)]);
      const visit = (node: ts.Node): void => {
        if (ts.isIdentifier(node) && names.has(node.text)) {
          const access = ts.isPropertyAccessExpression(node.parent) && node.parent.name === node ? node.parent : node;
          if (ts.isCallExpression(access.parent) && access.parent.expression === access) {
            uses.calls.push(access.parent);
          } else if (!isDeclarationName(node) && !ts.isTypeQueryNode(access.parent)) {
            uses.values.push(node);
          }
        }
        ts.forEachChild(node, visit);
      };
      ts.forEachChild(file, visit);
    }
    return uses;
  }

  private bind(fn: FunctionNode, call: ts.CallExpression): Bound {
    const bound: Bound = new Map();
    const set = (name: ts.BindingName, value: ts.Expression | null): void => {
      const symbol = ts.isIdentifier(name) ? this.checker.getSymbolAtLocation(name) : undefined;
      if (symbol) {
        bound.set(symbol, value);
      }
    };
    const spread = call.arguments.findIndex(ts.isSpreadElement);
    fn.parameters.forEach((parameter, i) => {
      if (parameter.dotDotDotToken || (spread >= 0 && i >= spread)) {
        return; // what lands here is not readable from the call
      }
      const passed = call.arguments[i];
      const value = passed && !isUndefined(passed) ? passed : parameter.initializer ?? null;
      if (!ts.isObjectBindingPattern(parameter.name)) {
        set(parameter.name, value);
        return;
      }
      // `download({ url: '/Orders/1/file' })` into `({ url, name }) => ...`
      const object = value && unwrap(value);
      if (!object || !ts.isObjectLiteralExpression(object) || object.properties.some(ts.isSpreadAssignment)) {
        return;
      }
      for (const element of parameter.name.elements) {
        const key = element.propertyName ?? element.name;
        const property = ts.isIdentifier(key) ? object.properties.find((p) => p.name && ts.isIdentifier(p.name) && p.name.text === key.text) : undefined;
        if (!element.dotDotDotToken && property && ts.isPropertyAssignment(property)) {
          set(element.name, property.initializer);
        } else if (!element.dotDotDotToken && property && ts.isShorthandPropertyAssignment(property)) {
          set(element.name, property.name);
        } else if (!element.dotDotDotToken && !property) {
          set(element.name, element.initializer ?? null);
        }
      }
    });
    return bound;
  }

  private substitutions(chain: Bound[]): Map<ts.Symbol, string> {
    const text = new Map<ts.Symbol, string>();
    for (const bound of chain) {
      for (const [parameter, value] of bound) {
        const folded = value && foldUrlArgument(value, this.checker, text);
        if (folded?.ok) {
          text.set(parameter, folded.value);
        }
      }
    }
    return text;
  }

  /**
   * The verb a `fetch(url, options)`, or an axios call with a config object, sends: `undefined` when
   * nothing sets a method (a GET), `UNKNOWN` when something might. `bound` is what the parameters stand for when the options came through one.
   */
  // A spot-check on a production frontend found `fetch()` calls reported as GET whose options said POST.
  fetchMethod(options: ts.Expression | undefined, bound: Bound, hops = 6): string | undefined {
    if (!options || isUndefined(options)) {
      return undefined;
    }
    const e = unwrap(options);
    if (hops <= 0) {
      return 'UNKNOWN';
    }
    if (ts.isIdentifier(e)) {
      const symbol = symbolOf(e, this.checker);
      const passed = symbol && bound.get(symbol);
      if (passed !== undefined) {
        return passed ? this.fetchMethod(passed, bound, hops - 1) : undefined;
      }
      const initializer = constInitializer(e, this.checker);
      return initializer ? this.fetchMethod(initializer, bound, hops - 1) : mayHold(e, 'method', this.checker) ? 'UNKNOWN' : undefined;
    }
    const either = (a: ts.Expression, b: ts.Expression): string | undefined => {
      const method = this.fetchMethod(a, bound, hops - 1);
      return method === this.fetchMethod(b, bound, hops - 1) ? method : 'UNKNOWN';
    };
    if (ts.isConditionalExpression(e)) {
      return either(e.whenTrue, e.whenFalse);
    }
    if (ts.isBinaryExpression(e) && (e.operatorToken.kind === ts.SyntaxKind.QuestionQuestionToken || e.operatorToken.kind === ts.SyntaxKind.BarBarToken)) {
      return either(e.left, e.right);
    }
    if (!ts.isObjectLiteralExpression(e)) {
      return mayHold(e, 'method', this.checker) ? 'UNKNOWN' : undefined;
    }
    for (const property of [...e.properties].reverse()) {
      if (ts.isSpreadAssignment(property)) {
        const method = this.fetchMethod(property.expression, bound, hops - 1);
        if (method) {
          return method;
        }
      } else if (property.name && ts.isIdentifier(property.name) && property.name.text === 'method') {
        const taken = this.methodTakenFrom(property, bound, hops);
        if (taken) {
          return taken;
        }
        const value =
          ts.isPropertyAssignment(property) ? property.initializer
          : ts.isShorthandPropertyAssignment(property) ? property.name
          : undefined;
        const text = value && resolveConstantExpression(value, this.checker, undefined, this.substitutions([bound]));
        return text?.ok ? text.value.toUpperCase() : 'UNKNOWN';
      }
    }
    return undefined;
  }

  /** The verb of `{ method }` after `const { method = 'GET' } = options`: what `options` says, or the default. */
  private methodTakenFrom(property: ts.ObjectLiteralElementLike, bound: Bound, hops: number): string | undefined {
    const name = ts.isShorthandPropertyAssignment(property) ? property.name : ts.isPropertyAssignment(property) ? property.initializer : undefined;
    const symbol = name && ts.isIdentifier(name) ? symbolOf(name, this.checker) : undefined;
    const element = symbol?.valueDeclaration;
    const source = element && ts.isBindingElement(element) && ts.isObjectBindingPattern(element.parent) ? element.parent.parent : undefined;
    if (!source || !ts.isVariableDeclaration(source) || !source.initializer || (ts.getCombinedNodeFlags(source) & ts.NodeFlags.Const) === 0) {
      return undefined;
    }
    const { propertyName, name: local, initializer } = element as ts.BindingElement;
    const key = propertyName ?? local;
    if (!ts.isIdentifier(key) || key.text !== 'method') {
      return undefined;
    }
    const given = this.fetchMethod(source.initializer, bound, hops - 1);
    return given ?? (initializer && ts.isStringLiteralLike(initializer) ? initializer.text.toUpperCase() : initializer ? 'UNKNOWN' : 'GET');
  }
}

/** The declaration a call resolves to; for a member typed `(url: string) => void`, that member. */
function calledDeclaration(checker: ts.TypeChecker, call: ts.CallExpression): ts.Node | undefined {
  let node: ts.Node | undefined = checker.getResolvedSignature(call)?.declaration;
  if (node && ts.isFunctionTypeNode(node)) {
    do {
      node = node.parent;
    } while (ts.isParenthesizedTypeNode(node) || ts.isUnionTypeNode(node));
  }
  return node;
}

/** The failure to report at a call whose own argument is a runtime value, in the words of that call. */
function notReadable(passed: ts.Expression[]): UrlFoldResult {
  const text = passed.map((expression) => expression.getText().replace(/\s+/g, ' ')).join(', ');
  const detail = passed.length > 0 ? `the URL is passed in as '${text.length > 60 ? `${text.slice(0, 60)}…` : text}', a runtime value` : 'the call passes no URL';
  return { ok: false, failure: { category: 'runtime-computed-segment', detail } };
}

/** The function a symbol is a parameter of, also when it is destructured from one. */
function functionOfParameter(symbol: ts.Symbol): FunctionNode | undefined {
  let declaration: ts.Node | undefined = symbol.valueDeclaration;
  while (declaration && (ts.isBindingElement(declaration) || ts.isObjectBindingPattern(declaration))) {
    declaration = declaration.parent;
  }
  return declaration && ts.isParameter(declaration) ? declaration.parent : undefined;
}

/** The name a function is called by: its own, or that of the variable or member that holds it. */
function nameOf(fn: FunctionNode): ts.Identifier | ts.PrivateIdentifier | undefined {
  let holder: ts.Node = fn;
  if (ts.isArrowFunction(fn) || ts.isFunctionExpression(fn)) {
    holder = fn.parent;
    // `useCallback(url => ..., [])` gives back the function it got; the signature check settles the rest.
    while (ts.isParenthesizedExpression(holder) || ts.isAsExpression(holder) || ts.isSatisfiesExpression(holder) || ts.isCallExpression(holder)) {
      holder = holder.parent;
    }
  }
  const name =
    ts.isFunctionDeclaration(holder) || ts.isFunctionExpression(holder) || ts.isMethodDeclaration(holder) ||
    ts.isVariableDeclaration(holder) || ts.isPropertyAssignment(holder) || ts.isPropertyDeclaration(holder)
      ? holder.name
      : undefined;
  return name && (ts.isIdentifier(name) || ts.isPrivateIdentifier(name)) ? name : undefined;
}

/** Whether `node` is inside a member of an object literal that `fn` writes: `list` in `return { list: () => api.get(…) }`. */
function isMemberMadeBy(fn: FunctionNode, node: ts.Node): boolean {
  let within = false;
  for (let e: ts.Node = node; e !== fn && e.parent; e = e.parent) {
    within ||= ts.isFunctionLike(e);
    if (within && ts.isObjectLiteralElementLike(e) && ts.isObjectLiteralExpression(e.parent)) {
      return true;
    }
  }
  return false;
}

function isDefaultExport(fn: FunctionNode): boolean {
  return ts.isFunctionDeclaration(fn) && (ts.getCombinedModifierFlags(fn) & ts.ModifierFlags.Default) !== 0;
}

function isInside(node: ts.Node, ancestor: ts.Node): boolean {
  return node.pos >= ancestor.pos && node.end <= ancestor.end && node.getSourceFile() === ancestor.getSourceFile();
}

function isUndefined(expr: ts.Expression): boolean {
  const e = unwrap(expr);
  return ts.isIdentifier(e) && e.text === 'undefined';
}

/** The names a file gives an import: `b` for `import { a as b }`. */
function importedAs(file: ts.SourceFile, name: string): string[] {
  return file.statements.flatMap((statement) => {
    const bindings = ts.isImportDeclaration(statement) ? statement.importClause?.namedBindings : undefined;
    return bindings && ts.isNamedImports(bindings)
      ? bindings.elements.filter((element) => element.propertyName?.text === name).map((element) => element.name.text)
      : [];
  });
}

/** A name being declared, imported or re-exported, which is not a use of what it names. */
function isDeclarationName(node: ts.Identifier): boolean {
  const parent = node.parent;
  if (ts.isImportSpecifier(parent) || ts.isExportSpecifier(parent) || ts.isImportClause(parent)) {
    return true;
  }
  if (ts.isBindingElement(parent)) {
    return parent.name === node || parent.propertyName === node;
  }
  return !ts.isShorthandPropertyAssignment(parent) && !ts.isExpression(parent) && (parent as ts.NamedDeclaration).name === node;
}
