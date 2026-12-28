import ts from 'typescript';
import type { LoadedProgram } from './program.js';
import { constInitializer, exportTakenOut, holdsModule, returnedExpressions, unwrap, type FunctionWithBody } from './resolve.js';
import { calleeName, isFunctionLike, unwrapInitializer } from './syntax.js';
import type { StructureDeclaration, StructureDeclarationKind, StructureUse } from './types.js';

/**
 * What a module declares besides components and hooks — functions, types and values — and who uses
 * each of them, components and hooks included. A service function, a schema or a type is neither a
 * component nor a hook, so without these the way from a page to an HTTP call has a gap in the middle.
 *
 * Declarations: module-scope functions, classes, interfaces, type aliases, enums and variables, plus
 * the methods of a module-scope class or object literal (`orderService.save`), one level deep, and the
 * functions a hook returns (`useOrders.cancel`): a page that takes one of them does not run the others.
 * Uses: any mention of one of them that the type checker binds to its declaration, from the innermost
 * declaration around it (or the module). JSX tags and hook calls are left to `renders` / `usesHook`.
 */

export interface KnownSymbol {
  fqn: string;
  kind: 'component' | 'hook';
}

export interface DeclarationsResult {
  declarations: StructureDeclaration[];
  uses: StructureUse[];
}

// `const Page = lazy(() => import('./Page'))` is a way to load a component, not a function.
const LOADERS = new Set(['lazy', 'dynamic']);

const HOOK_NAME = /^use[A-Z0-9]/;

interface Declared {
  fqn: string;
  known?: 'component' | 'hook';
}

export function extractDeclarations(
  loaded: LoadedProgram,
  files: readonly ts.SourceFile[],
  knownSymbol: (decl: ts.Node) => KnownSymbol | undefined,
): DeclarationsResult {
  const { checker } = loaded;
  const declared = new Map<ts.Node, Declared>();
  const declarations = new Map<string, StructureDeclaration>();
  const uses = new Map<string, StructureUse>();
  /** By hook, the functions it returns: the name each is returned under, and its fqn. */
  const returnedBy = new Map<string, Map<string, string>>();
  /** The names of those functions inside their hook, by file. */
  const namesInHooks = new Map<ts.SourceFile, Set<string>>();
  /** `show` in `return { show }`: the hook hands it on there, it does not use it. */
  const handedOn = new Set<ts.Node>();

  function resolveAlias(symbol: ts.Symbol): ts.Symbol {
    return symbol.flags & ts.SymbolFlags.Alias ? checker.getAliasedSymbol(symbol) : symbol;
  }

  function exportsOf(sf: ts.SourceFile): Set<ts.Symbol> {
    const moduleSymbol = checker.getSymbolAtLocation(sf);
    return new Set(moduleSymbol ? checker.getExportsOfModule(moduleSymbol).map(resolveAlias) : []);
  }

  // ---- Pass A: what each module declares. ----------------------------------------------------
  function declare(
    decl: ts.Node,
    kind: StructureDeclarationKind,
    name: string,
    path: string,
    span: ts.Node,
    anchor: ts.Node,
    sf: ts.SourceFile,
    exported: boolean,
  ): void {
    const file = loaded.relativePath(sf.fileName);
    const fqn = `${file}#${path}`;
    declared.set(decl, { fqn });
    // An overload, or a type and a value of one name: the first one stands for the name.
    if (declarations.has(fqn)) {
      return;
    }
    const start = anchor.getStart(sf);
    const { line, character } = sf.getLineAndCharacterOfPosition(start);
    declarations.set(fqn, {
      kind,
      name,
      fqn,
      file,
      line: line + 1,
      column: character + 1,
      spanStart: span.getStart(sf),
      spanEnd: span.getEnd(),
      exported,
    });
  }

  function detect(sf: ts.SourceFile): void {
    const exportedSymbols = exportsOf(sf);
    const isExported = (name: ts.Node | undefined): boolean => {
      const symbol = name ? checker.getSymbolAtLocation(name) : undefined;
      return symbol !== undefined && exportedSymbols.has(resolveAlias(symbol));
    };

    const claimKnown = (decl: ts.Node): boolean => {
      const known = knownSymbol(decl);
      if (known) {
        declared.set(decl, { fqn: known.fqn, known: known.kind });
        if (known.kind === 'hook') {
          declareReturned(decl, known.fqn, sf, isExported((decl as ts.NamedDeclaration).name));
        }
      }
      return known !== undefined;
    };

    /** The functions of a class or an object literal: `orderService.save`. */
    const declareMembers = (members: Iterable<ts.Node>, owner: string, exported: boolean): void => {
      for (const member of members) {
        const name = (member as ts.NamedDeclaration).name;
        if (!name || !(ts.isIdentifier(name) || ts.isPrivateIdentifier(name) || ts.isStringLiteral(name))) {
          continue;
        }
        const initializer = ts.isPropertyAssignment(member) || ts.isPropertyDeclaration(member) ? member.initializer : undefined;
        if (ts.isMethodDeclaration(member) || ts.isAccessor(member) || (initializer && runsAFunction(initializer))) {
          declare(member, 'function', name.text, `${owner}.${name.text}`, member, name, sf, exported);
        }
      }
    };

    for (const statement of sf.statements) {
      if (ts.isFunctionDeclaration(statement)) {
        if (!claimKnown(statement)) {
          const name = statement.name?.text ?? 'default';
          declare(statement, 'function', name, name, statement, statement.name ?? statement, sf, !statement.name || isExported(statement.name));
        }
      } else if (ts.isClassDeclaration(statement)) {
        const name = statement.name?.text ?? 'default';
        const exported = !statement.name || isExported(statement.name);
        if (!claimKnown(statement)) {
          declare(statement, 'type', name, name, statement, statement.name ?? statement, sf, exported);
          declareMembers(statement.members, name, exported);
        }
      } else if (ts.isInterfaceDeclaration(statement) || ts.isTypeAliasDeclaration(statement) || ts.isEnumDeclaration(statement)) {
        const name = statement.name.text;
        declare(statement, 'type', name, name, statement, statement.name, sf, isExported(statement.name));
      } else if (ts.isVariableStatement(statement)) {
        for (const decl of statement.declarationList.declarations) {
          if (claimKnown(decl) || !ts.isIdentifier(decl.name)) {
            continue;
          }
          const init = unwrapInitializer(decl.initializer);
          if (init && ts.isCallExpression(init) && LOADERS.has(calleeName(init.expression) ?? '')) {
            continue;
          }
          const name = decl.name.text;
          const exported = isExported(decl.name);
          const only = statement.declarationList.declarations.length === 1;
          declare(decl, init && runsAFunction(init) ? 'function' : 'value', name, name, only ? statement : decl, decl.name, sf, exported);
          if (init && ts.isObjectLiteralExpression(init)) {
            declareMembers(init.properties, name, exported);
          }
        }
      } else if (ts.isExportAssignment(statement) && !statement.isExportEquals) {
        // `export default orderService` names something declared above; only a new thing is a declaration.
        const init = unwrapInitializer(statement.expression);
        if (!claimKnown(statement) && init && !ts.isIdentifier(init)) {
          declare(statement, runsAFunction(init) ? 'function' : 'value', 'default', 'default', statement, statement, sf, true);
          if (ts.isObjectLiteralExpression(init)) {
            declareMembers(init.properties, 'default', true);
          }
        }
      }
    }
  }

  /**
   * The functions a hook returns in an object, each a declaration of its own. A hook that returns in more than one
   * place, or something else than an object, is left whole, and so is a function that something else than
   * `useCallback` is given: `useQuery({ queryFn })` runs it when the hook runs, whatever is taken from the hook.
   */
  function declareReturned(hook: ts.Node, hookFqn: string, sf: ts.SourceFile, exported: boolean): void {
    const fn = ts.isVariableDeclaration(hook) ? unwrapInitializer(hook.initializer) : hook;
    const object = fn && isFunctionLike(fn) ? returnedObject(fn as FunctionWithBody) : undefined;
    const members = new Map<string, string>();
    for (const property of object?.properties ?? []) {
      if (!property.name || !(ts.isIdentifier(property.name) || ts.isStringLiteral(property.name))) {
        continue;
      }
      const value = ts.isPropertyAssignment(property) ? unwrap(property.initializer) : ts.isShorthandPropertyAssignment(property) ? property.name : undefined;
      const local = value && ts.isIdentifier(value) ? functionInside(value, fn!) : undefined;
      const node = ts.isMethodDeclaration(property) || (value && isCallback(value)) ? property : local;
      if (!node) {
        continue;
      }
      const name = property.name.text;
      if (local) {
        handedOn.add(value!);
        namesInHooks.set(sf, (namesInHooks.get(sf) ?? new Set()).add((value as ts.Identifier).text));
      }
      if (!declared.has(node)) {
        declare(node, 'function', name, `${hookFqn.slice(hookFqn.indexOf('#') + 1)}.${name}`, node, (node as ts.NamedDeclaration).name ?? node, sf, exported);
      }
      members.set(name, declared.get(node)!.fqn);
    }
    if (members.size > 0) {
      returnedBy.set(hookFqn, members);
    }
  }

  /** The object literal a hook returns: written in its one `return`, or in the `const` or `useMemo` it returns. */
  function returnedObject(fn: FunctionWithBody, hops = 3): ts.ObjectLiteralExpression | undefined {
    const returned = returnedExpressions(fn);
    let e = returned?.length === 1 ? unwrap(returned[0]!) : undefined;
    const initializer = e && ts.isIdentifier(e) ? constInitializer(e, checker) : undefined;
    e = initializer ? unwrap(initializer) : e;
    if (e && hops > 0 && ts.isCallExpression(e) && calleeName(e.expression) === 'useMemo' && e.arguments[0]) {
      const made = unwrap(e.arguments[0]);
      return isFunctionLike(made) ? returnedObject(made as FunctionWithBody, hops - 1) : undefined;
    }
    return e && ts.isObjectLiteralExpression(e) ? e : undefined;
  }

  /** The function a name stands for, when it is declared inside `outer`. */
  function functionInside(name: ts.Identifier, outer: ts.Node): ts.Node | undefined {
    const symbol = ts.isShorthandPropertyAssignment(name.parent) ? checker.getShorthandAssignmentValueSymbol(name.parent) : checker.getSymbolAtLocation(name);
    const decl = symbol?.valueDeclaration;
    if (!decl || decl.getSourceFile() !== outer.getSourceFile() || decl.pos < outer.pos || decl.end > outer.end) {
      return undefined;
    }
    const initializer = ts.isVariableDeclaration(decl) ? constInitializer(name, checker) : undefined;
    return ts.isFunctionDeclaration(decl) || (initializer && isCallback(unwrap(initializer))) ? decl : undefined;
  }

  /** A function, or `useCallback(function)`: neither runs before somebody calls it. */
  function isCallback(expr: ts.Expression): boolean {
    return isFunctionLike(expr) || (ts.isCallExpression(expr) && calleeName(expr.expression) === 'useCallback');
  }

  /** A function, or a call that is given one: `guarded('orders.edit', async (id) => …)`, `cache(async () => …)`. */
  function runsAFunction(expr: ts.Expression): boolean {
    const init = unwrapInitializer(expr);
    return init !== undefined && (isFunctionLike(init) || (ts.isCallExpression(init) && init.arguments.some((a) => isFunctionLike(unwrapInitializer(a) ?? a))));
  }

  // ---- Pass B: who uses them. ----------------------------------------------------------------
  /** The declaration a symbol stands for, through `{ save }` and `save: saveOrder` of an object literal
   * and of a module loaded on demand. */
  function declaredOf(written: ts.Symbol | undefined, depth = 0): Declared | undefined {
    if (!written || depth > 4) {
      return undefined;
    }
    for (const decl of resolveAlias(written).declarations ?? []) {
      const found = declared.get(decl);
      if (found) {
        return found;
      }
      if (ts.isShorthandPropertyAssignment(decl)) {
        return declaredOf(checker.getShorthandAssignmentValueSymbol(decl), depth + 1);
      }
      if (ts.isPropertyAssignment(decl)) {
        const init = unwrapInitializer(decl.initializer);
        if (init && ts.isIdentifier(init)) {
          return declaredOf(checker.getSymbolAtLocation(init), depth + 1);
        }
      }
      if (ts.isBindingElement(decl)) {
        return declaredOf(exportTakenOut(checker, decl), depth + 1);
      }
    }
    return undefined;
  }

  function addUse(from: string, to: string, node: ts.Node, sf: ts.SourceFile, memberOnly = false): void {
    if (from === to) {
      return;
    }
    const key = `${from}|${to}`;
    const start = node.getStart(sf);
    const kept = uses.get(key);
    if (kept && !memberOnly) {
      delete kept.memberOnly;
    }
    if (kept && kept.spanStart <= start) {
      return;
    }
    uses.set(key, { from, to, file: loaded.relativePath(sf.fileName), line: sf.getLineAndCharacterOfPosition(start).line + 1, spanStart: start, ...(memberOnly && (!kept || kept.memberOnly) ? { memberOnly } : {}) });
  }

  /** The names a mention of a module-scope declaration can be written with here: its own ones and the imported ones. */
  function moduleNames(sf: ts.SourceFile): Set<string> {
    const names = new Set<string>();
    for (const statement of sf.statements) {
      if (ts.isImportDeclaration(statement) && statement.importClause) {
        const { name, namedBindings } = statement.importClause;
        if (name) {
          names.add(name.text);
        }
        if (namedBindings && ts.isNamespaceImport(namedBindings)) {
          names.add(namedBindings.name.text);
        } else if (namedBindings) {
          for (const element of namedBindings.elements) {
            names.add(element.name.text);
          }
        }
      } else if (ts.isVariableStatement(statement)) {
        for (const decl of statement.declarationList.declarations) {
          if (ts.isIdentifier(decl.name)) {
            names.add(decl.name.text);
          }
        }
      } else {
        const name = (statement as ts.Node as ts.NamedDeclaration).name;
        if (name && ts.isIdentifier(name)) {
          names.add(name.text);
        }
      }
    }
    return names;
  }

  /** The functions of the hook that `call` runs, when they are known by name. */
  function returnedByCall(call: ts.Node): Map<string, string> | undefined {
    if (!ts.isCallExpression(call) || !HOOK_NAME.test(calleeName(call.expression) ?? '')) {
      return undefined;
    }
    const hook = declaredOf(checker.getSymbolAtLocation(ts.isPropertyAccessExpression(call.expression) ? call.expression.name : call.expression));
    return hook && returnedBy.get(hook.fqn);
  }

  /** The variables of a file that hold what a hook returned: `const files = useFiles()`. */
  function holdersIn(sf: ts.SourceFile): Map<ts.Node, Map<string, string>> {
    const holders = new Map<ts.Node, Map<string, string>>();
    const visit = (node: ts.Node): void => {
      if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name) && node.initializer) {
        const members = returnedByCall(unwrap(node.initializer));
        if (members) {
          holders.set(node, members);
        }
      }
      ts.forEachChild(node, visit);
    };
    visit(sf);
    return holders;
  }

  /**
   * Which functions of a hook the code takes from `e`, the call of the hook or a variable that holds its result, and
   * where: the names in `const { show } = e` and `e.show`. Anything else hands the result on, with all of them.
   */
  function takenFrom(e: ts.Expression, members: Map<string, string>): [fqn: string, at: ts.Node][] {
    let outer: ts.Node = e;
    while (ts.isParenthesizedExpression(outer.parent) || ts.isAsExpression(outer.parent) || ts.isNonNullExpression(outer.parent) || ts.isSatisfiesExpression(outer.parent)) {
      outer = outer.parent;
    }
    const { parent } = outer;
    const all = (): [string, ts.Node][] => [...members.values()].map((fqn) => [fqn, e]);
    const named = (name: string, at: ts.Node): [string, ts.Node][] => (members.has(name) ? [[members.get(name)!, at]] : []);
    if (ts.isExpressionStatement(parent)) {
      return [];
    }
    if (ts.isPropertyAccessExpression(parent)) {
      return named(parent.name.text, parent.name);
    }
    if (ts.isVariableDeclaration(parent) && ts.isObjectBindingPattern(parent.name)) {
      return parent.name.elements.flatMap((element) => {
        const key = element.propertyName ?? element.name;
        return !element.dotDotDotToken && (ts.isIdentifier(key) || ts.isStringLiteral(key)) ? named(key.text, element) : all();
      });
    }
    return ts.isVariableDeclaration(parent) && ts.isCallExpression(e) ? [] : all(); // `const files = useFiles()`: see its mentions
  }

  /** The names a variable declares that stand for a module or for something a module exports. */
  function addLoadedNames(name: ts.BindingName, names: Set<string>): void {
    if (ts.isIdentifier(name)) {
      if (holdsModule(checker, name)) {
        names.add(name.text);
      }
      return;
    }
    for (const element of name.elements) {
      if (!ts.isBindingElement(element)) {
        continue;
      }
      if (ts.isIdentifier(element.name) && exportTakenOut(checker, element)) {
        names.add(element.name.text);
      } else {
        addLoadedNames(element.name, names);
      }
    }
  }

  function walk(sf: ts.SourceFile): void {
    const names = moduleNames(sf);
    namesInHooks.get(sf)?.forEach((name) => names.add(name));
    const holders = returnedBy.size > 0 ? holdersIn(sf) : new Map<ts.Node, Map<string, string>>();
    const holderNames = new Set([...holders.keys()].map((decl) => ((decl as ts.VariableDeclaration).name as ts.Identifier).text));

    const visit = (node: ts.Node, owner: string): void => {
      if (ts.isImportDeclaration(node) || ts.isExportDeclaration(node) || ts.isImportEqualsDeclaration(node)) {
        return;
      }
      if (ts.isExportAssignment(node) && ts.isIdentifier(node.expression)) {
        return; // `export default orderService` hands it on, like `export { orderService }`
      }
      const inside = declared.get(node)?.fqn ?? owner;
      if (ts.isVariableDeclaration(node) && node.initializer) {
        // Loaded here, so it can be mentioned from here on. Only what is awaited or named already is
        // looked at: the type of every variable would take long to work out.
        const init = unwrapInitializer(node.initializer);
        if (init && (ts.isAwaitExpression(init) || (ts.isIdentifier(init) && names.has(init.text)))) {
          addLoadedNames(node.name, names);
        }
      }
      if (ts.isPropertyAccessExpression(node) || ts.isQualifiedName(node)) {
        const [left, right] = ts.isQualifiedName(node) ? [node.left, node.right] : [node.expression, node.name];
        // Only what hangs off a module's own or imported name, or `this`: anything else needs the
        // type of a local variable, and a declaration reached that way is a member of a type.
        if ((ts.isIdentifier(left) && names.has(left.text)) || left.kind === ts.SyntaxKind.ThisKeyword) {
          const member = declaredOf(checker.getSymbolAtLocation(right));
          if (member) {
            addUse(inside, member.fqn, right, sf);
            // `orderService.save()` runs `save`; it names `orderService` only to get there.
            const owner = ts.isIdentifier(left) ? declaredOf(checker.getSymbolAtLocation(left)) : undefined;
            if (owner) {
              addUse(inside, owner.fqn, left, sf, true);
              return;
            }
          }
        }
        visit(left, inside);
        return;
      }
      const members = returnedByCall(node);
      if (members) {
        takenFrom(node as ts.CallExpression, members).forEach(([fqn, at]) => addUse(inside, fqn, at, sf));
      }
      if (ts.isIdentifier(node)) {
        if (holderNames.has(node.text) && !isOwnName(node) && !isDependency(node)) {
          const symbol = ts.isShorthandPropertyAssignment(node.parent) ? checker.getShorthandAssignmentValueSymbol(node.parent) : checker.getSymbolAtLocation(node);
          const held = symbol?.valueDeclaration && holders.get(symbol.valueDeclaration);
          if (held) {
            takenFrom(node, held).forEach(([fqn, at]) => addUse(inside, fqn, at, sf));
            return;
          }
        }
        if (names.has(node.text) && !isOwnName(node) && !handedOn.has(node) && !(namesInHooks.get(sf)?.has(node.text) && isDependency(node))) {
          const symbol = ts.isShorthandPropertyAssignment(node.parent)
            ? checker.getShorthandAssignmentValueSymbol(node.parent)
            : checker.getSymbolAtLocation(node);
          const target = declaredOf(symbol);
          if (target && !(target.known && isStructural(node))) {
            addUse(inside, target.fqn, node, sf);
          }
        }
        return;
      }
      ts.forEachChild(node, (child) => visit(child, inside));
    };

    visit(sf, loaded.relativePath(sf.fileName));
  }

  /** The name in a declaration, a property key or a label, which mentions nothing. */
  function isOwnName(node: ts.Identifier): boolean {
    const parent = node.parent;
    if (ts.isShorthandPropertyAssignment(parent)) {
      return false;
    }
    const { name, propertyName } = parent as ts.Node & { name?: ts.Node; propertyName?: ts.Node };
    return name === node || propertyName === node || ts.isJsxAttribute(parent) || ts.isLabeledStatement(parent);
  }

  /** `show` in `useEffect(() => ..., [show])`: what it is used for is in the function next to it. */
  function isDependency(node: ts.Identifier): boolean {
    const list = node.parent;
    return ts.isArrayLiteralExpression(list) && ts.isCallExpression(list.parent) && list.parent.arguments.indexOf(list) > 0 && HOOK_NAME.test(calleeName(list.parent.expression) ?? '');
  }

  /** `<Orders />` and `useOrders()` have edges of their own. */
  function isStructural(node: ts.Identifier): boolean {
    const parent = node.parent;
    return (
      ts.isJsxOpeningElement(parent) ||
      ts.isJsxSelfClosingElement(parent) ||
      ts.isJsxClosingElement(parent) ||
      (ts.isCallExpression(parent) && parent.expression === node)
    );
  }

  for (const sf of files) {
    detect(sf);
  }
  for (const sf of files) {
    walk(sf);
  }

  const by = <T>(key: (item: T) => string) => (a: T, b: T): number => (key(a) < key(b) ? -1 : key(a) > key(b) ? 1 : 0);
  return {
    declarations: [...declarations.values()].sort(by((d) => d.fqn)),
    uses: [...uses.values()].sort(by((u) => `${u.from}|${u.to}`)),
  };
}
