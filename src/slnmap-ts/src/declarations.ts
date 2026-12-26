import ts from 'typescript';
import type { LoadedProgram } from './program.js';
import { calleeName, isFunctionLike, unwrapInitializer } from './syntax.js';
import type { StructureDeclaration, StructureDeclarationKind, StructureUse } from './types.js';

/**
 * What a module declares besides components and hooks — functions, types and values — and who uses
 * each of them, components and hooks included. A service function, a schema or a type is neither a
 * component nor a hook, so without these the way from a page to an HTTP call has a gap in the middle.
 *
 * Declarations: module-scope functions, classes, interfaces, type aliases, enums and variables, plus
 * the methods of a module-scope class or object literal (`orderService.save`), one level deep.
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

  /** A function, or a call that is given one: `guarded('orders.edit', async (id) => …)`, `cache(async () => …)`. */
  function runsAFunction(expr: ts.Expression): boolean {
    const init = unwrapInitializer(expr);
    return init !== undefined && (isFunctionLike(init) || (ts.isCallExpression(init) && init.arguments.some((a) => isFunctionLike(unwrapInitializer(a) ?? a))));
  }

  // ---- Pass B: who uses them. ----------------------------------------------------------------
  /** The declaration a symbol stands for, through `{ save }` and `save: saveOrder` of an object literal
   * and `const { save } = await import('./orders')`. */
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
      if (ts.isBindingElement(decl) && isLoadedOnDemand(decl)) {
        const exportName = decl.propertyName ?? decl.name;
        return ts.isIdentifier(exportName) ? declaredOf(checker.getTypeAtLocation(decl.parent).getProperty(exportName.text), depth + 1) : undefined;
      }
    }
    return undefined;
  }

  /** `const { save } = await import('./orders')`. */
  function isLoadedOnDemand(element: ts.BindingElement): boolean {
    const variable = element.parent.parent;
    if (!ts.isObjectBindingPattern(element.parent) || !ts.isVariableDeclaration(variable) || !variable.initializer || !ts.isAwaitExpression(variable.initializer)) {
      return false;
    }
    const call = variable.initializer.expression;
    return ts.isCallExpression(call) && call.expression.kind === ts.SyntaxKind.ImportKeyword;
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

  function walk(sf: ts.SourceFile): void {
    const names = moduleNames(sf);

    const visit = (node: ts.Node, owner: string): void => {
      if (ts.isImportDeclaration(node) || ts.isExportDeclaration(node) || ts.isImportEqualsDeclaration(node)) {
        return;
      }
      if (ts.isExportAssignment(node) && ts.isIdentifier(node.expression)) {
        return; // `export default orderService` hands it on, like `export { orderService }`
      }
      const inside = declared.get(node)?.fqn ?? owner;
      if (ts.isBindingElement(node) && ts.isIdentifier(node.name) && isLoadedOnDemand(node)) {
        names.add(node.name.text); // imported here, so it can be mentioned from here on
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
      if (ts.isIdentifier(node)) {
        if (names.has(node.text) && !isOwnName(node)) {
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
