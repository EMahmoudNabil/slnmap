import ts from 'typescript';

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

export function calleeName(expr: ts.Expression): string | undefined {
  if (ts.isIdentifier(expr)) {
    return expr.text;
  }
  if (ts.isPropertyAccessExpression(expr)) {
    return expr.name.text;
  }
  return undefined;
}
