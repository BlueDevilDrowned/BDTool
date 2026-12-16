import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { Mcp, Plugin, Skill } from "@opencode/plugin";
import {
  getProjectStatus,
  runCompileDiagnose,
  runTests,
  runVerifyGate,
  type BdtoolRunnerConfig,
} from "./bdtool-cli.js";
import {
  UnityRpc,
  type DiagnoseMode,
  type UnityBusyAction,
  type UnityDirectoryInput,
  type UnityProjectState,
  type UnityRunDiagnoseInput,
  type UnityRunGateInput,
  type UnityRunTestsInput,
  type UnityTestMode,
} from "./rpc.js";
import {
  isUnityProject,
  readUnityProjectVersion,
  resolveBdtoolPaths,
  type ResolvedBdtoolPaths,
} from "./unity-detect.js";

export interface ParsedSkillDocument {
  readonly name: string;
  readonly description?: string;
  readonly body: string;
}

export interface UnityWorkbenchCliOperations {
  readonly getProjectStatus: typeof getProjectStatus;
  readonly runCompileDiagnose: typeof runCompileDiagnose;
  readonly runTests: typeof runTests;
  readonly runVerifyGate: typeof runVerifyGate;
}

const DEFAULT_CLI_OPS: UnityWorkbenchCliOperations = {
  getProjectStatus,
  runCompileDiagnose,
  runTests,
  runVerifyGate,
};

/**
 * Parses a SKILL.md document with optional YAML frontmatter (`--- ... ---`),
 * returning its `name`, optional `description`, and clean markdown body.
 */
export function parseSkillMarkdown(
  rawMarkdown: string,
  fallbackName: string,
): ParsedSkillDocument {
  const normalized = rawMarkdown.replace(/\r\n/g, "\n");
  const match = normalized.match(/^---\n([\s\S]*?)\n---\n?([\s\S]*)$/);
  if (!match) {
    return {
      name: fallbackName,
      body: normalized.trim(),
    };
  }

  const frontmatter = match[1] ?? "";
  const body = (match[2] ?? "").trim();

  let name = fallbackName;
  let description: string | undefined;

  for (const line of frontmatter.split("\n")) {
    const sep = line.indexOf(":");
    if (sep <= 0) {
      continue;
    }
    const key = line.slice(0, sep).trim().toLowerCase();
    const rawValue = line.slice(sep + 1).trim();
    const value = rawValue.replace(/^["'](.*)["']$/, "$1").trim();
    if (!value) {
      continue;
    }
    if (key === "name") {
      name = value;
    } else if (key === "description") {
      description = value;
    }
  }

  return {
    name,
    ...(description ? { description } : {}),
    body,
  };
}

function loadSkillEntries(paths: ResolvedBdtoolPaths): Skill.Info[] {
  const candidates: Array<{ filePath: string | null; fallbackName: string }> = [
    { filePath: paths.skillFiles.overview, fallbackName: "bdtool-overview" },
    { filePath: paths.skillFiles.unityWork, fallbackName: "bdtool-unity-work" },
  ];

  const entries: Skill.Info[] = [];
  for (const item of candidates) {
    if (!item.filePath) {
      continue;
    }
    try {
      const raw = fs.readFileSync(item.filePath, "utf8");
      const parsed = parseSkillMarkdown(raw, item.fallbackName);
      entries.push({
        id: parsed.name as Skill.ID,
        name: parsed.name as Skill.Name,
        ...(parsed.description ? { description: parsed.description } : {}),
        path: item.filePath as Skill.Info["path"],
        content: parsed.body,
      });
    } catch {
      // Skip unreadable skill files gracefully rather than breaking plugin startup.
    }
  }
  return entries;
}

function makeInitialState(
  directory: string,
  paths: ResolvedBdtoolPaths,
): UnityProjectState {
  const unity = isUnityProject(directory);
  return {
    isUnityProject: unity,
    directory,
    bdtoolAvailable: paths.cliExists,
    editorConnected: false,
    editorVersion: unity ? readUnityProjectVersion(directory) : null,
    editorProvider: paths.editorProvider,
    consoleErrors: null,
    consoleWarnings: null,
    busyAction: null,
    lastDiagnose: null,
    lastTests: null,
    lastGate: null,
    lastError: null,
    updatedAt: new Date().toISOString(),
  };
}

function getPackageRootDir(): string {
  const currentDir = path.dirname(fileURLToPath(import.meta.url));
  return path.resolve(currentDir, "..");
}

function resolveTargetDirectory(
  input: unknown,
  defaultDirectory: string,
): string {
  if (input && typeof input === "object" && "directory" in input) {
    const raw = (input as UnityDirectoryInput).directory;
    if (typeof raw === "string" && raw.trim().length > 0) {
      return path.resolve(raw.trim());
    }
  }
  return path.resolve(defaultDirectory);
}

export function createUnityWorkbenchPlugin(
  cliOps: UnityWorkbenchCliOperations = DEFAULT_CLI_OPS,
  pluginDir?: string,
): Plugin.Plugin {
  return Plugin.define({
    id: "bdtool-unity",
    async setup(ctx) {
      const defaultDirectory = ctx.location.directory;
      const paths = resolveBdtoolPaths(
        ctx.options as Record<string, unknown>,
        pluginDir ?? getPackageRootDir(),
      );
      const isDefaultUnity = isUnityProject(defaultDirectory);

      const runnerConfig: BdtoolRunnerConfig = {
        cliDllPath: paths.cliDllPath,
        dotnetExecutable: paths.dotnetExecutable,
        editorProvider: paths.editorProvider,
      };

      const stateCache = new Map<string, UnityProjectState>();
      const inFlightRefresh = new Set<string>();
      const pluginAbort = new AbortController();
      const disposers: Array<() => Promise<void>> = [];

      const getOrInitState = (directory: string): UnityProjectState => {
        const existing = stateCache.get(directory);
        if (existing) {
          return existing;
        }
        const initial = makeInitialState(directory, paths);
        stateCache.set(directory, initial);
        return initial;
      };

      let emitStatusChanged: ((directory: string, state: UnityProjectState) => Promise<void>) | null =
        null;

      const setStateAndEmit = async (
        directory: string,
        patch: Partial<UnityProjectState>,
      ): Promise<UnityProjectState> => {
        const current = getOrInitState(directory);
        const next: UnityProjectState = {
          ...current,
          ...patch,
          directory,
          updatedAt: new Date().toISOString(),
        };
        stateCache.set(directory, next);
        if (emitStatusChanged) {
          try {
            await emitStatusChanged(directory, next);
          } catch {
            // Event delivery errors should never break RPC method completion.
          }
        }
        return next;
      };

      const runWithBusy = async (
        directory: string,
        action: UnityBusyAction,
        task: (current: UnityProjectState) => Promise<Partial<UnityProjectState>>,
      ): Promise<UnityProjectState> => {
        const base = getOrInitState(directory);
        if (!base.isUnityProject) {
          return base;
        }
        await setStateAndEmit(directory, { busyAction: action, lastError: null });
        try {
          const patch = await task(getOrInitState(directory));
          return await setStateAndEmit(directory, {
            ...patch,
            busyAction: null,
          });
        } catch (error) {
          const message = error instanceof Error ? error.message : String(error);
          return await setStateAndEmit(directory, {
            busyAction: null,
            lastError: message,
          });
        }
      };

      const performRefresh = async (
        directory: string,
        signal?: AbortSignal,
      ): Promise<UnityProjectState> => {
        return runWithBusy(directory, "refresh", async () => {
          const status = await cliOps.getProjectStatus(directory, {
            ...runnerConfig,
            signal,
          });
          return {
            bdtoolAvailable: status.bdtoolAvailable,
            editorConnected: status.editorConnected,
            editorVersion: status.editorVersion,
            editorProvider: status.editorProvider,
            consoleErrors: status.consoleErrors,
            consoleWarnings: status.consoleWarnings,
            lastError: null,
          };
        });
      };

      const performDiagnose = async (
        directory: string,
        mode: DiagnoseMode = "auto",
        maxDiagnostics = 50,
        signal?: AbortSignal,
      ): Promise<UnityProjectState> => {
        return runWithBusy(directory, "diagnose", async () => {
          const result = await cliOps.runCompileDiagnose(directory, mode, maxDiagnostics, {
            ...runnerConfig,
            signal,
          });
          return {
            lastDiagnose: result,
            lastError: result.ok ? null : (result.rawError ?? result.summary),
          };
        });
      };

      const performTests = async (
        directory: string,
        testMode: UnityTestMode = "EditMode",
        filter?: string,
        signal?: AbortSignal,
      ): Promise<UnityProjectState> => {
        return runWithBusy(directory, "tests", async () => {
          const result = await cliOps.runTests(directory, testMode, filter, {
            ...runnerConfig,
            signal,
          });
          return {
            lastTests: result,
            lastError: result.ok ? null : (result.rawError ?? result.message),
          };
        });
      };

      const performGate = async (
        directory: string,
        targetFiles?: readonly string[],
        signal?: AbortSignal,
      ): Promise<UnityProjectState> => {
        return runWithBusy(directory, "gate", async () => {
          const result = await cliOps.runVerifyGate(directory, targetFiles, {
            ...runnerConfig,
            signal,
          });
          return {
            lastGate: result,
            ...(result.compileDiagnose ? { lastDiagnose: result.compileDiagnose } : {}),
            lastError: result.ok || result.passed ? null : (result.rawError ?? result.summary),
          };
        });
      };

      // Always register UnityRpc so GUI queries on non-Unity directories cleanly return { isUnityProject: false }.
      const rpcReg = await ctx.rpc.register(UnityRpc, {
        async getState(rawInput) {
          const directory = resolveTargetDirectory(rawInput, defaultDirectory);
          const hadCache = stateCache.has(directory);
          const state = getOrInitState(directory);

          // Kick off one non-blocking editor probe on first read for Unity projects when CLI is present.
          if (
            !hadCache &&
            state.isUnityProject &&
            state.bdtoolAvailable &&
            !pluginAbort.signal.aborted &&
            !inFlightRefresh.has(directory)
          ) {
            inFlightRefresh.add(directory);
            void performRefresh(directory, pluginAbort.signal).finally(() => {
              inFlightRefresh.delete(directory);
            });
          }

          return state;
        },
        async refreshEditor(rawInput, callCtx) {
          const directory = resolveTargetDirectory(rawInput, defaultDirectory);
          return performRefresh(directory, callCtx.signal);
        },
        async runDiagnose(rawInput, callCtx) {
          const input = (rawInput ?? {}) as UnityRunDiagnoseInput;
          const directory = resolveTargetDirectory(input, defaultDirectory);
          const mode: DiagnoseMode =
            input.mode === "dotnet" || input.mode === "editor-log" ? input.mode : "auto";
          const maxDiagnostics =
            typeof input.maxDiagnostics === "number" ? input.maxDiagnostics : 50;
          return performDiagnose(directory, mode, maxDiagnostics, callCtx.signal);
        },
        async runTests(rawInput, callCtx) {
          const input = (rawInput ?? {}) as UnityRunTestsInput;
          const directory = resolveTargetDirectory(input, defaultDirectory);
          const testMode: UnityTestMode = input.testMode === "PlayMode" ? "PlayMode" : "EditMode";
          return performTests(directory, testMode, input.filter, callCtx.signal);
        },
        async runGate(rawInput, callCtx) {
          const input = (rawInput ?? {}) as UnityRunGateInput;
          const directory = resolveTargetDirectory(input, defaultDirectory);
          return performGate(directory, input.targetFiles, callCtx.signal);
        },
      });

      emitStatusChanged = async (directory, state) => {
        await rpcReg.events.emit("statusChanged", {
          directory,
          state,
        });
      };
      disposers.push(() => rpcReg.dispose());

      // Only mount bdtool-mcp, inject skills, and register slash commands for Unity projects.
      if (isDefaultUnity) {
        if (paths.mcpDllPath) {
          const mcpDllPath = paths.mcpDllPath;
          const mcpReg = await ctx.mcp.transform((editor) => {
            editor.set(
              "bdtool-unity",
              new Mcp.LocalConfig({
                type: "local",
                command: [
                  paths.dotnetExecutable,
                  mcpDllPath,
                  "serve",
                  "--project",
                  defaultDirectory,
                  "--editor-provider",
                  paths.editorProvider,
                  "--disable-workbench-tools",
                ],
                cwd: defaultDirectory,
                timeout: new Mcp.TimeoutConfig({
                  startup: 30_000,
                  catalog: 30_000,
                  execution: 180_000,
                }),
              }),
            );
          });
          disposers.push(() => mcpReg.dispose());
        }

        const skills = loadSkillEntries(paths);
        if (skills.length > 0) {
          const skillReg = await ctx.skill.transform((editor) => {
            for (const skill of skills) {
              if (!editor.get(skill.id)) {
                editor.add(skill);
              }
            }
          });
          disposers.push(() => skillReg.dispose());
        }

        if (ctx.command?.transform) {
          const commandReg = await ctx.command.transform((editor) => {
            editor.add({
              name: "unity-diagnose",
              description: "运行 BDTool Unity 编译诊断 (unity.compile.diagnose)",
              async execute() {
                await performDiagnose(defaultDirectory, "auto", 50);
              },
            });
            editor.add({
              name: "unity-gate",
              description: "运行 BDTool 代码变更门禁校验 (workflow.verify-code-change)",
              async execute() {
                await performGate(defaultDirectory);
              },
            });
          });
          disposers.push(() => commandReg.dispose());
        }
      }

      return async () => {
        pluginAbort.abort();
        emitStatusChanged = null;
        await Promise.allSettled(disposers.map((dispose) => dispose()));
      };
    },
  });
}

const plugin = createUnityWorkbenchPlugin();
export default plugin;
