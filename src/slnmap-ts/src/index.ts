import path from 'node:path';
import { loadProgram, type LoadedProgram } from './program.js';
import { extractCallSites } from './walk.js';
import { extractStructure } from './structure.js';
import { buildArtifact } from './artifact.js';
import { createExcludeMatcher } from './exclude.js';
import type { ExtractionArtifact, ExtractionExclusions } from './types.js';

export { TsConfigError } from './program.js';
export type {
  CallSiteRecord,
  ExtractionArtifact,
  ExtractionExclusions,
  ResolutionTier,
  StructureSection,
  UnresolvedCategory,
} from './types.js';

export interface ExtractOptions {
  /** The frontend project's root directory. */
  projectRoot: string;
  /** Defaults to `<projectRoot>/tsconfig.json`. */
  tsconfigPath?: string;
  /** Globs (relative to `projectRoot`) whose matching files are not walked — see exclude.ts for
   * the dialect. Excluded files stay in the program, so imports through them still resolve. */
  exclude?: readonly string[];
  /** Emit the structural React/TypeScript graph (imports, hook usage, component renders).
   * Default true; `false` (CLI: `--no-structure`) leaves the `structure` section out. */
  structure?: boolean;
}

/**
 * Narrows the walk to the in-project files no exclude glob matches, and counts what was left
 * out — per pattern, so a pattern that matched nothing (usually a typo) can be reported instead
 * of silently doing nothing.
 */
function applyExclusions(
  loaded: LoadedProgram,
  patterns: readonly string[],
): { walked: LoadedProgram; exclusions: ExtractionExclusions } {
  const matcher = createExcludeMatcher(patterns);
  const excludedFiles = new Set<string>();
  const hits = new Set<string>();

  if (matcher.patterns.length > 0) {
    for (const sourceFile of loaded.program.getSourceFiles()) {
      if (!loaded.inProject(sourceFile.fileName)) {
        continue;
      }
      const matched = matcher.matchingPatterns(loaded.relativePath(sourceFile.fileName));
      if (matched.length > 0) {
        excludedFiles.add(sourceFile.fileName);
        for (const pattern of matched) {
          hits.add(pattern);
        }
      }
    }
  }

  const walked: LoadedProgram = {
    ...loaded,
    inProject: (fileName: string) => loaded.inProject(fileName) && !excludedFiles.has(fileName),
  };
  const exclusions: ExtractionExclusions = {
    patterns: [...matcher.patterns],
    excludedFileCount: excludedFiles.size,
    unmatchedPatterns: matcher.patterns.filter((pattern) => !hits.has(pattern)),
  };
  return { walked, exclusions };
}

/** Programmatic entry point: loads the program, walks it, and returns the JSON artifact object
 * (the CLI is a thin wrapper that serializes this to a file — investigation §Q1). */
export function extract(options: ExtractOptions): ExtractionArtifact {
  const tsconfigPath = options.tsconfigPath ?? path.join(options.projectRoot, 'tsconfig.json');
  const loaded = loadProgram(options.projectRoot, tsconfigPath);
  const { walked, exclusions } = applyExclusions(loaded, options.exclude ?? []);
  const callSites = extractCallSites(walked);
  const tsconfigRelative =
    path.relative(loaded.projectRoot, path.resolve(tsconfigPath)).replace(/\\/g, '/') || 'tsconfig.json';
  const structure = options.structure === false ? undefined : extractStructure(walked);
  return buildArtifact(tsconfigRelative, callSites, exclusions, structure);
}
