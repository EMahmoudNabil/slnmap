#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
import { extract, TsConfigError } from './index.js';

function printUsage(): void {
  console.error('Usage: slnmap-ts extract <project-root> --tsconfig <path> --out <file>.json [--exclude <glob>]... [--no-structure]');
}

function main(argv: string[]): void {
  const [command, ...rest] = argv;
  if (command !== 'extract') {
    printUsage();
    process.exit(1);
  }

  let tsconfigPath: string | undefined;
  let outPath: string | undefined;
  const exclude: string[] = [];
  let structure = true;
  const positionals: string[] = [];

  for (let i = 0; i < rest.length; i++) {
    const arg = rest[i]!;
    if (arg === '--tsconfig') {
      tsconfigPath = rest[++i];
    } else if (arg === '--out') {
      outPath = rest[++i];
    } else if (arg === '--exclude') {
      const glob = rest[++i];
      if (glob === undefined || glob.trim().length === 0) {
        console.error('slnmap-ts: --exclude needs a glob, e.g. --exclude "**/__tests__/**".');
        printUsage();
        process.exit(1);
      }
      exclude.push(glob);
    } else if (arg === '--no-structure') {
      structure = false;
    } else if (!arg.startsWith('-')) {
      positionals.push(arg);
    } else {
      console.error(`slnmap-ts: unknown option '${arg}'`);
      printUsage();
      process.exit(1);
    }
  }

  const projectRoot = positionals[0];
  if (!projectRoot) {
    console.error('slnmap-ts: missing <project-root>.');
    printUsage();
    process.exit(1);
  }
  if (!outPath) {
    console.error('slnmap-ts: missing required --out <file>.json.');
    printUsage();
    process.exit(1);
  }

  try {
    const artifact = extract({ projectRoot, tsconfigPath, exclude, structure });
    const resolvedOut = path.resolve(outPath);
    fs.mkdirSync(path.dirname(resolvedOut), { recursive: true });
    fs.writeFileSync(resolvedOut, `${JSON.stringify(artifact, null, 2)}\n`, 'utf8');
    const excluded =
      artifact.exclusions.patterns.length > 0 ? `, ${artifact.exclusions.excludedFileCount} file(s) excluded` : '';
    console.error(
      `slnmap-ts: ${artifact.stats.resolvedCount} resolved, ${artifact.stats.unresolvedCount} unresolved ` +
        `(${artifact.stats.coveragePercent}% coverage)${excluded} -> ${resolvedOut}`,
    );
    if (artifact.structure) {
      const s = artifact.structure.stats;
      console.error(
        `slnmap-ts: structure: ${s.modules} modules, ${s.components} components, ${s.hooks} hooks, ` +
          `${s.edges.imports + s.edges.reExports} import / ${s.edges.renders} render / ${s.edges.usesHook} hook edges, ` +
          `${s.unresolvedCount} unresolved`,
      );
    }
    for (const pattern of artifact.exclusions.unmatchedPatterns) {
      console.error(`slnmap-ts: note: --exclude '${pattern}' matched no files.`);
    }
  } catch (error) {
    if (error instanceof TsConfigError) {
      console.error(`slnmap-ts: ${error.message}`);
      process.exit(1);
    }
    throw error;
  }
}

main(process.argv.slice(2));
