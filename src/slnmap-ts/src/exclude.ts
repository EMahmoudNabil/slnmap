/**
 * `--exclude <glob>` support (new after slnmap-ts 0.3.1): files whose project-root-relative path matches
 * an exclude glob are not walked, so their call sites never reach the artifact. Excluded files
 * stay in the TypeScript program — an included file importing a client or a constant from an
 * excluded one still resolves through it exactly as before; only the excluded file's OWN call
 * sites are left out.
 *
 * Dependency-free on purpose (the package's only runtime dependency is TypeScript, and Node 18
 * has no built-in glob matcher). The dialect is the common subset every glob user expects:
 *   - `*`  any run of characters within one path segment
 *   - `?`  one character within a path segment
 *   - `**` as a whole segment: zero or more segments (`**\/__tests__/**`, `e2e/**`)
 *   - `{a,b}` alternatives, nestable (`**\/*.{test,spec}.ts`)
 * Patterns are matched against the forward-slash path relative to the project root (the same
 * path the artifact's `file` field carries), case-sensitively. A pattern also matches every file
 * under a DIRECTORY it matches, so `e2e`, `e2e/` and `e2e/**` all exclude the `e2e` folder.
 * Backslashes are read as path separators (a Windows user's `src\legacy`), not as escapes.
 */

export interface ExcludeMatcher {
  /** The patterns as given — trimmed, empty ones dropped, duplicates removed, order kept. */
  readonly patterns: readonly string[];
  /** The patterns `path` matches (empty when it is not excluded). */
  matchingPatterns(relativePath: string): string[];
}

/** Guard against a pathological `{a,b}{c,d}{e,f}...` pattern expanding without bound. */
const MAX_BRACE_EXPANSIONS = 256;

function normalizePattern(pattern: string): string {
  let p = pattern.trim().replace(/\\/g, '/');
  while (p.startsWith('./')) {
    p = p.slice(2);
  }
  // A leading '/' anchors at the project root — which every pattern already is.
  p = p.replace(/^\/+/, '');
  // A trailing '/' marks a directory; directory matching applies to every pattern anyway.
  p = p.replace(/\/+$/, '');
  return p;
}

/** Finds the `}` closing the `{` at `open`, or -1 when it is unbalanced. */
function findClosingBrace(pattern: string, open: number): number {
  let depth = 0;
  for (let i = open; i < pattern.length; i++) {
    if (pattern[i] === '{') {
      depth++;
    } else if (pattern[i] === '}') {
      depth--;
      if (depth === 0) {
        return i;
      }
    }
  }
  return -1;
}

/** Splits a brace body on its top-level commas (`a,{b,c}` -> `a`, `{b,c}`). */
function splitTopLevelCommas(body: string): string[] {
  const parts: string[] = [];
  let depth = 0;
  let start = 0;
  for (let i = 0; i < body.length; i++) {
    const c = body[i];
    if (c === '{') {
      depth++;
    } else if (c === '}') {
      depth--;
    } else if (c === ',' && depth === 0) {
      parts.push(body.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(body.slice(start));
  return parts;
}

/** `src/*.{test,spec}.ts` -> [`src/*.test.ts`, `src/*.spec.ts`]. A `{` with no matching `}` or
 * no top-level comma is literal text, as in other glob dialects. */
export function expandBraces(pattern: string): string[] {
  for (let open = pattern.indexOf('{'); open !== -1; open = pattern.indexOf('{', open + 1)) {
    const close = findClosingBrace(pattern, open);
    if (close === -1) {
      return [pattern];
    }
    const alternatives = splitTopLevelCommas(pattern.slice(open + 1, close));
    if (alternatives.length < 2) {
      continue;
    }
    const head = pattern.slice(0, open);
    const tail = pattern.slice(close + 1);
    const expanded: string[] = [];
    for (const alternative of alternatives) {
      for (const result of expandBraces(head + alternative + tail)) {
        expanded.push(result);
        if (expanded.length >= MAX_BRACE_EXPANSIONS) {
          return expanded;
        }
      }
    }
    return expanded;
  }
  return [pattern];
}

function escapeRegExp(c: string): string {
  return /[.+^${}()|[\]\\]/.test(c) ? `\\${c}` : c;
}

/** Compiles one brace-free, normalized glob to an anchored RegExp over relative paths. */
function compileGlob(glob: string): RegExp {
  let source = '';
  let i = 0;
  while (i < glob.length) {
    const c = glob[i]!;
    if (c === '*') {
      let end = i;
      while (glob[end] === '*') {
        end++;
      }
      const wholeSegment = end - i >= 2 && (i === 0 || glob[i - 1] === '/') && (end === glob.length || glob[end] === '/');
      if (!wholeSegment) {
        source += '[^/]*';
      } else if (end === glob.length) {
        source += '.*';
      } else {
        // `**/` — zero or more whole segments; the slash is consumed with it.
        source += '(?:[^/]*/)*';
        end++;
      }
      i = end;
      continue;
    }
    source += c === '?' ? '[^/]' : escapeRegExp(c);
    i++;
  }
  return new RegExp(`^${source}$`);
}

/** Every directory prefix of a relative path, then the path itself: `a/b/c.ts` ->
 * [`a`, `a/b`, `a/b/c.ts`] — so a pattern naming a directory excludes everything in it. */
function pathAndAncestors(relativePath: string): string[] {
  const segments = relativePath.split('/');
  const result: string[] = [];
  for (let i = 1; i <= segments.length; i++) {
    result.push(segments.slice(0, i).join('/'));
  }
  return result;
}

export function createExcludeMatcher(patterns: readonly string[]): ExcludeMatcher {
  const kept: string[] = [];
  const compiled: Array<{ pattern: string; regexes: RegExp[] }> = [];
  for (const raw of patterns) {
    const pattern = raw.trim();
    const normalized = normalizePattern(pattern);
    if (normalized.length === 0 || kept.includes(pattern)) {
      continue;
    }
    kept.push(pattern);
    compiled.push({ pattern, regexes: expandBraces(normalized).map(compileGlob) });
  }

  return {
    patterns: kept,
    matchingPatterns(relativePath: string): string[] {
      if (compiled.length === 0) {
        return [];
      }
      const candidates = pathAndAncestors(relativePath.replace(/\\/g, '/'));
      return compiled
        .filter(({ regexes }) => regexes.some((regex) => candidates.some((candidate) => regex.test(candidate))))
        .map(({ pattern }) => pattern);
    },
  };
}
