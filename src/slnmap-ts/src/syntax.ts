import ts from 'typescript';
import type { StructureEdge } from './types.js';

// Call wrappers that return the component they were given: `memo(function Row() {...})`.
const COMPONENT_WRAPPERS = new Set(['memo', 'forwardRef', 'observer']);

export function isFunctionLike(node: ts.Node): boolean {
  return ts.isArrowFunction(node) || ts.isFunctionExpression(node) || ts.isFunctionDeclaration(node);
}

/** Strips parentheses, `as`/`satisfies`/`!`, and component wrappers (`memo`, `forwardRef`). */
export function unwrapInitializer(expr: ts.Expression | undefined): ts.Expression | undefined {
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

/** One more place of a reference that is known already: the first one stays the edge's own, the others are behind it. */
export function addPlace(kept: Pick<StructureEdge, 'line' | 'spanStart' | 'moreSpanStarts'>, start: number, sf: ts.SourceFile): void {
  const all = [...new Set([kept.spanStart, ...(kept.moreSpanStarts ?? []), start])].sort((a, b) => a - b);
  const [first, ...more] = all;
  kept.spanStart = first!;
  kept.line = sf.getLineAndCharacterOfPosition(first!).line + 1;
  if (more.length > 0) {
    kept.moreSpanStarts = more;
  }
}

export function calleeName(expr: ts.Expression): string | undefined {
  if (ts.isIdentifier(expr)) {
    return expr.text;
  }
  if (ts.isPropertyAccessExpression(expr)) {
    return expr.name.text;
  }
  return undefined;
}
