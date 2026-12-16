import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

export type EditorProvider = "auto" | "akio" | "official" | "both";

export interface BdtoolPluginOptions {
  readonly mcpDllPath?: string;
  readonly cliDllPath?: string;
  readonly skillsDir?: string;
  readonly editorProvider?: string;
  readonly dotnetExecutable?: string;
}

export interface ResolvedSkillFiles {
  readonly overview: string | null;
  readonly unityWork: string | null;
}

export interface ResolvedBdtoolPaths {
  readonly mcpDllPath: string | null;
  readonly cliDllPath: string | null;
  readonly skillsDir: string | null;
  readonly skillFiles: ResolvedSkillFiles;
  readonly editorProvider: EditorProvider;
  readonly dotnetExecutable: string;
  readonly mcpExists: boolean;
  readonly cliExists: boolean;
}

const VALID_EDITOR_PROVIDERS = new Set<EditorProvider>(["auto", "akio", "official", "both"]);

function isDirectory(targetPath: string): boolean {
  try {
    return fs.statSync(targetPath).isDirectory();
  } catch {
    return false;
  }
}

function isFile(targetPath: string): boolean {
  try {
    return fs.statSync(targetPath).isFile();
  } catch {
    return false;
  }
}

function readStringOption(
  options: Record<string, unknown> | undefined,
  key: string,
): string | undefined {
  const value = options?.[key];
  if (typeof value !== "string") {
    return undefined;
  }
  const trimmed = value.trim();
  return trimmed.length > 0 ? trimmed : undefined;
}

function resolveMaybeRelative(baseDir: string, candidate: string): string {
  return path.isAbsolute(candidate) ? path.normalize(candidate) : path.resolve(baseDir, candidate);
}

function normalizeEditorProvider(raw: string | undefined): EditorProvider {
  if (!raw) {
    return "auto";
  }
  const lower = raw.trim().toLowerCase() as EditorProvider;
  return VALID_EDITOR_PROVIDERS.has(lower) ? lower : "auto";
}

function getDefaultPackageRoot(): string {
  // This module lives at <packageRoot>/src/unity-detect.ts
  const currentDir = path.dirname(fileURLToPath(import.meta.url));
  return path.resolve(currentDir, "..");
}

function candidateRoots(pluginDir: string): string[] {
  const normalized = path.resolve(pluginDir);
  // Support callers passing either <packageRoot> (packages/unity-workbench)
  // or <packageRoot>/src.
  const roots = [path.resolve(normalized, "../../../..")];
  const parent = path.resolve(normalized, "../../../../..");
  if (!roots.includes(parent)) {
    roots.push(parent);
  }
  return roots;
}

function findFirstExistingFile(candidates: readonly string[]): string | null {
  for (const candidate of candidates) {
    if (isFile(candidate)) {
      return candidate;
    }
  }
  return null;
}

function findFirstExistingDir(candidates: readonly string[]): string | null {
  for (const candidate of candidates) {
    if (isDirectory(candidate)) {
      return candidate;
    }
  }
  return null;
}

/**
 * Returns true if and only if `directory` looks like a Unity project root
 * (both `Assets/` and `ProjectSettings/` exist as directories).
 */
export function isUnityProject(directory: string): boolean {
  if (!directory || typeof directory !== "string") {
    return false;
  }
  const trimmed = directory.trim();
  if (!trimmed) {
    return false;
  }
  return (
    isDirectory(path.join(trimmed, "Assets")) &&
    isDirectory(path.join(trimmed, "ProjectSettings"))
  );
}

/**
 * Reads `m_EditorVersion` from `ProjectSettings/ProjectVersion.txt` if present.
 */
export function readUnityProjectVersion(directory: string): string | null {
  if (!directory) {
    return null;
  }
  const versionFile = path.join(directory, "ProjectSettings", "ProjectVersion.txt");
  if (!isFile(versionFile)) {
    return null;
  }
  try {
    const content = fs.readFileSync(versionFile, "utf8");
    const match = content.match(/^m_EditorVersion:\s*(.+)$/m);
    const version = match?.[1]?.trim();
    return version && version.length > 0 ? version : null;
  } catch {
    return null;
  }
}

/**
 * Resolves `bdtool-mcp.dll`, `bdtool.dll`, and bundled `skills/` in priority order:
 * 1) explicit plugin options (`mcpDllPath`, `cliDllPath`, `skillsDir`, `editorProvider`);
 * 2) environment variables (`BDTOOL_MCP_DLL`, `BDTOOL_CLI_DLL`, `BDTOOL_SKILLS_DIR`, `BDTOOL_EDITOR_PROVIDER`);
 * 3) relative sibling BDTool repo paths (`../../../../src/...` Release first, Debug fallback, `../../../../skills`).
 */
export function resolveBdtoolPaths(
  options?: Record<string, unknown>,
  pluginDir?: string,
  env: NodeJS.ProcessEnv = process.env,
): ResolvedBdtoolPaths {
  const baseDir = pluginDir ? path.resolve(pluginDir) : getDefaultPackageRoot();
  const repoRoots = candidateRoots(baseDir);

  // 1) MCP DLL
  const optMcp = readStringOption(options, "mcpDllPath");
  const envMcp = env.BDTOOL_MCP_DLL?.trim() || undefined;
  let mcpDllPath: string | null = null;
  if (optMcp) {
    mcpDllPath = resolveMaybeRelative(baseDir, optMcp);
  } else if (envMcp) {
    mcpDllPath = resolveMaybeRelative(baseDir, envMcp);
  } else {
    const candidates = repoRoots.flatMap((root) => [
      path.join(root, "src", "BDTool.Mcp", "bin", "Release", "net10.0", "bdtool-mcp.dll"),
      path.join(root, "src", "BDTool.Mcp", "bin", "Debug", "net10.0", "bdtool-mcp.dll"),
    ]);
    mcpDllPath = findFirstExistingFile(candidates);
  }

  // 2) CLI DLL
  const optCli = readStringOption(options, "cliDllPath");
  const envCli = env.BDTOOL_CLI_DLL?.trim() || undefined;
  let cliDllPath: string | null = null;
  if (optCli) {
    cliDllPath = resolveMaybeRelative(baseDir, optCli);
  } else if (envCli) {
    cliDllPath = resolveMaybeRelative(baseDir, envCli);
  } else {
    const candidates = repoRoots.flatMap((root) => [
      path.join(root, "src", "BDTool.Cli", "bin", "Release", "net10.0", "bdtool.dll"),
      path.join(root, "src", "BDTool.Cli", "bin", "Debug", "net10.0", "bdtool.dll"),
    ]);
    cliDllPath = findFirstExistingFile(candidates);
  }

  // 3) Skills directory
  const optSkills = readStringOption(options, "skillsDir");
  const envSkills = env.BDTOOL_SKILLS_DIR?.trim() || undefined;
  let skillsDir: string | null = null;
  if (optSkills) {
    skillsDir = resolveMaybeRelative(baseDir, optSkills);
  } else if (envSkills) {
    skillsDir = resolveMaybeRelative(baseDir, envSkills);
  } else {
    const candidates = repoRoots.map((root) => path.join(root, "skills"));
    skillsDir = findFirstExistingDir(candidates);
  }

  const overviewCandidate = skillsDir
    ? path.join(skillsDir, "bdtool-overview", "SKILL.md")
    : null;
  const unityWorkCandidate = skillsDir
    ? path.join(skillsDir, "bdtool-unity-work", "SKILL.md")
    : null;

  const editorProvider = normalizeEditorProvider(
    readStringOption(options, "editorProvider") ?? env.BDTOOL_EDITOR_PROVIDER,
  );

  const dotnetExecutable =
    readStringOption(options, "dotnetExecutable") ?? env.BDTOOL_DOTNET_EXE?.trim() ?? "dotnet";

  return {
    mcpDllPath,
    cliDllPath,
    skillsDir,
    skillFiles: {
      overview: overviewCandidate && isFile(overviewCandidate) ? overviewCandidate : null,
      unityWork: unityWorkCandidate && isFile(unityWorkCandidate) ? unityWorkCandidate : null,
    },
    editorProvider,
    dotnetExecutable,
    mcpExists: mcpDllPath !== null && isFile(mcpDllPath),
    cliExists: cliDllPath !== null && isFile(cliDllPath),
  };
}
