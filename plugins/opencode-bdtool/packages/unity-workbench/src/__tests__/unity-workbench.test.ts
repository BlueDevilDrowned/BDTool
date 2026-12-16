import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Mcp, Plugin, Skill } from "@opencode/plugin";
import {
  buildCliArgs,
  parseCompileDiagnoseEnvelope,
  parseEnvelope,
  parseProjectStatusEnvelopes,
  parseTestsRunEnvelope,
  parseVerifyGateEnvelope,
} from "../bdtool-cli.js";
import { createUnityWorkbenchPlugin, parseSkillMarkdown } from "../index.js";
import { UnityRpc, type UnityProjectState } from "../rpc.js";
import {
  isUnityProject,
  readUnityProjectVersion,
  resolveBdtoolPaths,
} from "../unity-detect.js";

const tempDirs: string[] = [];

function makeTempDir(prefix: string): string {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), prefix));
  tempDirs.push(dir);
  return dir;
}

function createFakeUnityProject(rootDir: string, unityVersion?: string): string {
  fs.mkdirSync(path.join(rootDir, "Assets"), { recursive: true });
  fs.mkdirSync(path.join(rootDir, "ProjectSettings"), { recursive: true });
  if (unityVersion) {
    fs.writeFileSync(
      path.join(rootDir, "ProjectSettings", "ProjectVersion.txt"),
      `m_EditorVersion: ${unityVersion}\nm_EditorVersionWithRevision: ${unityVersion} (abc123)\n`,
      "utf8",
    );
  }
  return rootDir;
}

afterEach(() => {
  while (tempDirs.length > 0) {
    const dir = tempDirs.pop()!;
    fs.rmSync(dir, { recursive: true, force: true, maxRetries: 3, retryDelay: 50 });
  }
});

describe("isUnityProject", () => {
  it("returns true only when both Assets/ and ProjectSettings/ exist as directories", () => {
    const unityDir = createFakeUnityProject(makeTempDir("bdu-unity-"), "6000.6.0f1");
    expect(isUnityProject(unityDir)).toBe(true);
    expect(readUnityProjectVersion(unityDir)).toBe("6000.6.0f1");

    const assetsOnly = makeTempDir("bdu-assets-only-");
    fs.mkdirSync(path.join(assetsOnly, "Assets"));
    expect(isUnityProject(assetsOnly)).toBe(false);

    const settingsOnly = makeTempDir("bdu-settings-only-");
    fs.mkdirSync(path.join(settingsOnly, "ProjectSettings"));
    expect(isUnityProject(settingsOnly)).toBe(false);

    const fileNotDir = makeTempDir("bdu-file-not-dir-");
    fs.writeFileSync(path.join(fileNotDir, "Assets"), "not a dir", "utf8");
    fs.mkdirSync(path.join(fileNotDir, "ProjectSettings"));
    expect(isUnityProject(fileNotDir)).toBe(false);

    expect(isUnityProject(path.join(unityDir, "does-not-exist"))).toBe(false);
    expect(isUnityProject("")).toBe(false);
  });
});

describe("resolveBdtoolPaths", () => {
  it("resolves explicit options, env overrides, and sibling repo paths (Release + Debug fallback)", () => {
    const fakeRepo = makeTempDir("bdu-repo-");
    const fakePluginDir = path.join(
      fakeRepo,
      "plugins",
      "opencode-bdtool",
      "packages",
      "unity-workbench",
    );
    fs.mkdirSync(fakePluginDir, { recursive: true });

    const releaseMcp = path.join(
      fakeRepo,
      "src",
      "BDTool.Mcp",
      "bin",
      "Release",
      "net10.0",
      "bdtool-mcp.dll",
    );
    const debugCli = path.join(
      fakeRepo,
      "src",
      "BDTool.Cli",
      "bin",
      "Debug",
      "net10.0",
      "bdtool.dll",
    );
    const overviewSkill = path.join(fakeRepo, "skills", "bdtool-overview", "SKILL.md");
    const unityWorkSkill = path.join(fakeRepo, "skills", "bdtool-unity-work", "SKILL.md");

    fs.mkdirSync(path.dirname(releaseMcp), { recursive: true });
    fs.writeFileSync(releaseMcp, "", "utf8");
    fs.mkdirSync(path.dirname(debugCli), { recursive: true });
    fs.writeFileSync(debugCli, "", "utf8");
    fs.mkdirSync(path.dirname(overviewSkill), { recursive: true });
    fs.writeFileSync(overviewSkill, "---\nname: bdtool-overview\n---\n# Overview\n", "utf8");
    fs.mkdirSync(path.dirname(unityWorkSkill), { recursive: true });
    fs.writeFileSync(unityWorkSkill, "---\nname: bdtool-unity-work\n---\n# Work\n", "utf8");

    // 1) Sibling repo fallback (Release MCP + Debug CLI fallback + skills/)
    const fromSibling = resolveBdtoolPaths({}, fakePluginDir, {});
    expect(fromSibling.mcpDllPath).toBe(releaseMcp);
    expect(fromSibling.cliDllPath).toBe(debugCli);
    expect(fromSibling.skillsDir).toBe(path.join(fakeRepo, "skills"));
    expect(fromSibling.skillFiles.overview).toBe(overviewSkill);
    expect(fromSibling.skillFiles.unityWork).toBe(unityWorkSkill);
    expect(fromSibling.mcpExists).toBe(true);
    expect(fromSibling.cliExists).toBe(true);
    expect(fromSibling.editorProvider).toBe("auto");

    // 2) Environment overrides take precedence over sibling paths
    const envMcp = path.join(fakeRepo, "custom-env", "bdtool-mcp.dll");
    const envCli = path.join(fakeRepo, "custom-env", "bdtool.dll");
    const fromEnv = resolveBdtoolPaths({}, fakePluginDir, {
      BDTOOL_MCP_DLL: envMcp,
      BDTOOL_CLI_DLL: envCli,
      BDTOOL_EDITOR_PROVIDER: "official",
    });
    expect(fromEnv.mcpDllPath).toBe(envMcp);
    expect(fromEnv.cliDllPath).toBe(envCli);
    expect(fromEnv.editorProvider).toBe("official");

    // 3) Explicit plugin options take highest precedence over env vars
    const optMcp = path.join(fakeRepo, "opt", "bdtool-mcp.dll");
    const optCli = path.join(fakeRepo, "opt", "bdtool.dll");
    const optSkills = path.join(fakeRepo, "opt", "skills");
    const fromOptions = resolveBdtoolPaths(
      {
        mcpDllPath: optMcp,
        cliDllPath: optCli,
        skillsDir: optSkills,
        editorProvider: "akio",
      },
      fakePluginDir,
      {
        BDTOOL_MCP_DLL: envMcp,
        BDTOOL_CLI_DLL: envCli,
        BDTOOL_EDITOR_PROVIDER: "official",
      },
    );
    expect(fromOptions.mcpDllPath).toBe(optMcp);
    expect(fromOptions.cliDllPath).toBe(optCli);
    expect(fromOptions.skillsDir).toBe(optSkills);
    expect(fromOptions.editorProvider).toBe("akio");
  });

  it("discovers real sibling BDTool/skills directory from this package root", () => {
    const resolved = resolveBdtoolPaths({}, undefined, {});
    expect(resolved.skillsDir).not.toBeNull();
    expect(resolved.skillFiles.overview).not.toBeNull();
    expect(resolved.skillFiles.unityWork).not.toBeNull();
  });
});

describe("bdtool-cli JSON parsers", () => {
  it("parses unity.compile.diagnose including untrackedAssetScripts and assetsErrorCount", () => {
    const rawStdout = JSON.stringify({
      status: "completed",
      data: {
        projectPath: "E:/Projects/MyGame",
        modeUsed: "dotnet",
        hasErrors: true,
        editorCompilationFailed: null,
        errorCount: 3,
        warningCount: 1,
        assetsErrorCount: 2,
        packagesErrorCount: 1,
        otherErrorCount: 0,
        errorCountsByScope: { assets: 2, packages: 1 },
        buildCommandRan: "dotnet build Assembly-CSharp.csproj --no-restore",
        exitCode: 1,
        untrackedAssetScripts: [
          "Assets/Scripts/NewFeature.cs",
          "Assets/Scripts/Helper.cs",
        ],
        summary: "dotnet 离线编译发现 3 个错误（Assets=2, Packages=1），临时注入 2 个未登记脚本。",
        diagnostics: [
          {
            severity: "error",
            code: "CS1002",
            file: "Assets/Scripts/NewFeature.cs",
            line: 42,
            column: 18,
            message: "; expected",
            source: "dotnet",
            category: "assets",
          },
          {
            severity: "error",
            code: "CS0246",
            file: "Assets/Scripts/Helper.cs",
            line: 10,
            column: 5,
            message: "The type or namespace name 'Foo' could not be found",
            source: "dotnet",
            category: "assets",
          },
          {
            severity: "warning",
            code: "CS0168",
            file: "Assets/Scripts/Helper.cs",
            line: 12,
            column: 13,
            message: "The variable 'x' is declared but never used",
            source: "dotnet",
            category: "assets",
          },
        ],
      },
      errors: [],
      warnings: [],
    });

    const envelope = parseEnvelope(rawStdout);
    const parsed = parseCompileDiagnoseEnvelope(envelope);

    expect(parsed.ok).toBe(true);
    expect(parsed.modeUsed).toBe("dotnet");
    expect(parsed.hasErrors).toBe(true);
    expect(parsed.errorCount).toBe(3);
    expect(parsed.warningCount).toBe(1);
    expect(parsed.assetsErrorCount).toBe(2);
    expect(parsed.packagesErrorCount).toBe(1);
    expect(parsed.otherErrorCount).toBe(0);
    expect(parsed.untrackedAssetScripts).toEqual([
      "Assets/Scripts/NewFeature.cs",
      "Assets/Scripts/Helper.cs",
    ]);
    expect(parsed.diagnostics).toHaveLength(3);
    expect(parsed.diagnostics[0]?.code).toBe("CS1002");
    expect(parsed.diagnostics[0]?.line).toBe(42);
  });

  it("parses unity.tests.run summary and failed test cases", () => {
    const rawStdout = JSON.stringify({
      status: "completed",
      data: {
        jobId: "job-123",
        mode: "EditMode",
        filter: "InventoryTests",
        runState: "finished",
        isTerminal: true,
        allPassed: false,
        total: 5,
        passed: 4,
        failed: 1,
        skipped: 0,
        inconclusive: 0,
        durationSeconds: 3.45,
        message: "EditMode 测试 4/5 通过，1 项失败。",
        failures: [
          {
            name: "ShouldStackItems",
            fullName: "Game.Tests.InventoryTests.ShouldStackItems",
            status: "failed",
            durationSeconds: 0.12,
            message: "Expected: 10\n  But was: 9",
            stackTrace: "at Game.Tests.InventoryTests.ShouldStackItems () in Assets/Tests/InventoryTests.cs:55",
            output: "",
          },
        ],
      },
    });

    const parsed = parseTestsRunEnvelope(parseEnvelope(rawStdout), "EditMode", "InventoryTests");
    expect(parsed.ok).toBe(true);
    expect(parsed.allPassed).toBe(false);
    expect(parsed.total).toBe(5);
    expect(parsed.passed).toBe(4);
    expect(parsed.failed).toBe(1);
    expect(parsed.failures).toHaveLength(1);
    expect(parsed.failures[0]?.name).toBe("ShouldStackItems");
    expect(parsed.failures[0]?.stackTrace).toContain("InventoryTests.cs:55");
  });

  it("parses workflow.verify-code-change pass and failure payloads", () => {
    const passEnvelope = parseEnvelope(
      JSON.stringify({
        status: "completed",
        data: {
          consoleCleared: true,
          compiled: true,
          compilationFailed: false,
          testsPassed: true,
          testTotalCount: 12,
          testPassedCount: 12,
          testFailedCount: 0,
          summary: "代码变更验证通过：编译零报错，Unity EditMode 测试 12/12 通过。",
          steps: [
            { step: "console-clear", status: "completed", detail: "已清空 Console。" },
            { step: "script-recompile", status: "completed", detail: "编译零报错。" },
          ],
          consoleErrors: [],
        },
      }),
    );

    const passedGate = parseVerifyGateEnvelope(passEnvelope, ["Assets/Scripts/Player.cs"]);
    expect(passedGate.ok).toBe(true);
    expect(passedGate.passed).toBe(true);
    expect(passedGate.compiled).toBe(true);
    expect(passedGate.steps).toHaveLength(2);
    expect(passedGate.targetFiles).toEqual(["Assets/Scripts/Player.cs"]);

    const failEnvelope = parseEnvelope(
      JSON.stringify({
        status: "failed",
        data: {
          consoleCleared: true,
          compiled: false,
          compilationFailed: true,
          failedStage: "script-recompile",
          summary: "编译失败：存在 1 条错误。",
          steps: [{ step: "script-recompile", status: "failed", detail: "编译报错。" }],
          consoleErrors: [
            {
              level: "error",
              file: "Assets/Scripts/Player.cs",
              line: 18,
              errorCode: "CS0103",
              message: "The name 'speed' does not exist in the current context",
            },
          ],
          compileDiagnose: {
            modeUsed: "editor-log",
            hasErrors: true,
            errorCount: 1,
            warningCount: 0,
            assetsErrorCount: 1,
            packagesErrorCount: 0,
            otherErrorCount: 0,
            summary: "1 error",
            diagnostics: [
              {
                severity: "error",
                code: "CS0103",
                file: "Assets/Scripts/Player.cs",
                line: 18,
                column: 9,
                message: "The name 'speed' does not exist in the current context",
                source: "editor-log",
                category: "assets",
              },
            ],
          },
        },
        errors: [{ code: "EXECUTION_FAILED", stage: "workflow.verify-code-change", message: "编译失败" }],
      }),
    );

    const failedGate = parseVerifyGateEnvelope(failEnvelope);
    expect(failedGate.passed).toBe(false);
    expect(failedGate.compilationFailed).toBe(true);
    expect(failedGate.failedStage).toBe("script-recompile");
    expect(failedGate.consoleErrors).toHaveLength(1);
    expect(failedGate.compileDiagnose?.errorCount).toBe(1);
  });

  it("builds CLI args safely and omits unsupported --editor-provider values", () => {
    const autoArgs = buildCliArgs("C:/bdtool.dll", "unity.compile.diagnose", "E:/Game", { mode: "dotnet" }, "auto");
    expect(autoArgs).toEqual([
      "C:/bdtool.dll",
      "run",
      "unity.compile.diagnose",
      "--project",
      "E:/Game",
      "--input-json",
      '{"mode":"dotnet"}',
      "--json",
    ]);

    const officialArgs = buildCliArgs("C:/bdtool.dll", "project.context", "E:/Game", {}, "official");
    expect(officialArgs).toContain("--editor-provider");
    expect(officialArgs).toContain("official");

    const status = parseProjectStatusEnvelopes(null, null, null, "E:/NonExistent", false, "auto");
    expect(status.bdtoolAvailable).toBe(false);
    expect(status.editorConnected).toBe(false);
  });
});

describe("Server plugin registration behavior", () => {
  interface MockContextHarness {
    readonly ctx: Plugin.Context;
    readonly mcpServers: Map<string, Mcp.ServerConfig>;
    readonly skills: Map<string, Skill.Info>;
    readonly commands: Map<string, { name: string; description?: string }>;
    readonly rpcHandlers: Record<string, (input: unknown, ctx: { signal: AbortSignal }) => Promise<unknown>>;
    readonly mcpTransformSpy: ReturnType<typeof vi.fn>;
    readonly skillTransformSpy: ReturnType<typeof vi.fn>;
    readonly rpcRegisterSpy: ReturnType<typeof vi.fn>;
    readonly emittedEvents: Array<{ name: string; data: unknown }>;
    readonly disposeSpies: Array<ReturnType<typeof vi.fn>>;
  }

  function createMockContext(
    directory: string,
    options: Record<string, unknown> = {},
  ): MockContextHarness {
    const mcpServers = new Map<string, Mcp.ServerConfig>();
    const skills = new Map<string, Skill.Info>();
    const commands = new Map<string, { name: string; description?: string }>();
    const emittedEvents: Array<{ name: string; data: unknown }> = [];
    const disposeSpies: Array<ReturnType<typeof vi.fn>> = [];
    let rpcHandlers: Record<string, (input: unknown, ctx: { signal: AbortSignal }) => Promise<unknown>> = {};

    const makeReg = () => {
      const dispose = vi.fn(async () => {});
      disposeSpies.push(dispose);
      return { dispose };
    };

    const mcpTransformSpy = vi.fn(async (cb: (editor: unknown) => void) => {
      cb({
        list: () => [...mcpServers.entries()],
        get: (name: string) => mcpServers.get(name),
        set: (name: string, config: Mcp.ServerConfig) => {
          mcpServers.set(name, config);
        },
        update: () => {},
        remove: (name: string) => {
          mcpServers.delete(name);
        },
      });
      return makeReg();
    });

    const skillTransformSpy = vi.fn(async (cb: (editor: unknown) => void) => {
      cb({
        list: () => [...skills.values()],
        get: (id: string) => skills.get(id),
        add: (skill: Skill.Info) => {
          skills.set(skill.id, skill);
        },
        update: () => {},
        remove: (id: string) => {
          skills.delete(id);
        },
      });
      return makeReg();
    });

    const commandTransformSpy = vi.fn(async (cb: (editor: unknown) => void) => {
      cb({
        add: (def: { name: string; description?: string }) => {
          commands.set(def.name, def);
        },
      });
      return makeReg();
    });

    const rpcRegisterSpy = vi.fn(
      async (
        _def: typeof UnityRpc,
        handlers: Record<string, (input: unknown, ctx: { signal: AbortSignal }) => Promise<unknown>>,
      ) => {
        rpcHandlers = handlers;
        const reg = makeReg();
        return {
          ...reg,
          events: {
            emit: vi.fn(async (name: string, data: unknown) => {
              emittedEvents.push({ name, data });
            }),
          },
        };
      },
    );

    const ctx = {
      location: { directory },
      options,
      mcp: { transform: mcpTransformSpy },
      skill: { transform: skillTransformSpy },
      command: { transform: commandTransformSpy },
      rpc: { register: rpcRegisterSpy },
    } as unknown as Plugin.Context;

    return {
      ctx,
      mcpServers,
      skills,
      commands,
      get rpcHandlers() {
        return rpcHandlers;
      },
      mcpTransformSpy,
      skillTransformSpy,
      rpcRegisterSpy,
      emittedEvents,
      disposeSpies,
    };
  }

  it("skips MCP & Skill registration on non-Unity directories while keeping UnityRpc active", async () => {
    const nonUnityDir = makeTempDir("bdu-non-unity-");
    const harness = createMockContext(nonUnityDir, {
      mcpDllPath: path.join(nonUnityDir, "bdtool-mcp.dll"),
    });
    const plugin = createUnityWorkbenchPlugin();

    const cleanup = await plugin.setup(harness.ctx);

    expect(harness.mcpTransformSpy).not.toHaveBeenCalled();
    expect(harness.skillTransformSpy).not.toHaveBeenCalled();
    expect(harness.mcpServers.size).toBe(0);
    expect(harness.skills.size).toBe(0);
    expect(harness.rpcRegisterSpy).toHaveBeenCalledTimes(1);

    const state = (await harness.rpcHandlers.getState(
      { directory: nonUnityDir },
      { signal: new AbortController().signal },
    )) as UnityProjectState;
    expect(state.isUnityProject).toBe(false);
    expect(state.directory).toBe(path.resolve(nonUnityDir));

    if (typeof cleanup === "function") {
      await cleanup();
    }
    expect(harness.disposeSpies.every((spy) => spy.mock.calls.length === 1)).toBe(true);
  });

  it("mounts bdtool-unity MCP and injects both Unity skills on Unity directories", async () => {
    const unityDir = createFakeUnityProject(makeTempDir("bdu-unity-srv-"), "6000.6.0f1");
    const fakeMcpDll = path.join(unityDir, "bdtool-mcp.dll");
    fs.writeFileSync(fakeMcpDll, "", "utf8");

    const skillsRoot = makeTempDir("bdu-skills-");
    const overviewDir = path.join(skillsRoot, "bdtool-overview");
    const workDir = path.join(skillsRoot, "bdtool-unity-work");
    fs.mkdirSync(overviewDir, { recursive: true });
    fs.mkdirSync(workDir, { recursive: true });
    fs.writeFileSync(
      path.join(overviewDir, "SKILL.md"),
      "---\nname: bdtool-overview\ndescription: Overview skill\n---\n# BDTool Overview Body\n",
      "utf8",
    );
    fs.writeFileSync(
      path.join(workDir, "SKILL.md"),
      "---\nname: bdtool-unity-work\ndescription: Unity work skill\n---\n# BDTool Unity Work Body\n",
      "utf8",
    );

    const harness = createMockContext(unityDir, {
      mcpDllPath: fakeMcpDll,
      skillsDir: skillsRoot,
      editorProvider: "auto",
    });

    const mockCliOps = {
      getProjectStatus: vi.fn(async () => ({
        bdtoolAvailable: true,
        editorConnected: true,
        editorVersion: "6000.6.0f1",
        editorProvider: "official",
        editorPid: 12345,
        consoleErrors: 0,
        consoleWarnings: 2,
        consoleLogs: 10,
        compilationFailed: false,
        message: "Unity Editor 已连接",
      })),
      runCompileDiagnose: vi.fn(async () => ({
        ok: true,
        status: "completed",
        modeUsed: "dotnet",
        hasErrors: false,
        editorCompilationFailed: false,
        errorCount: 0,
        warningCount: 0,
        assetsErrorCount: 0,
        packagesErrorCount: 0,
        otherErrorCount: 0,
        errorCountsByScope: {},
        editorLogPath: "",
        buildCommandRan: "dotnet build",
        exitCode: 0,
        untrackedAssetScripts: [],
        summary: "编译零错误",
        diagnostics: [],
      })),
      runTests: vi.fn(async () => ({
        ok: true,
        status: "completed",
        jobId: "job-1",
        mode: "EditMode",
        filter: null,
        runState: "finished",
        isTerminal: true,
        allPassed: true,
        total: 3,
        passed: 3,
        failed: 0,
        skipped: 0,
        inconclusive: 0,
        durationSeconds: 1.2,
        failures: [],
        message: "3/3 通过",
      })),
      runVerifyGate: vi.fn(async () => ({
        ok: true,
        passed: true,
        status: "completed",
        fallbackUsed: false,
        compiled: true,
        compilationFailed: false,
        consoleCleared: true,
        testsPassed: null,
        testTotalCount: 0,
        testPassedCount: 0,
        testFailedCount: 0,
        failedStage: null,
        summary: "门禁通过",
        steps: [],
        consoleErrors: [],
        compileDiagnose: null,
        targetFiles: [],
      })),
    };

    const plugin = createUnityWorkbenchPlugin(mockCliOps);
    expect(plugin.id).toBe("bdtool-unity");

    const cleanup = await plugin.setup(harness.ctx);

    expect(harness.mcpTransformSpy).toHaveBeenCalledTimes(1);
    expect(harness.skillTransformSpy).toHaveBeenCalledTimes(1);
    expect(harness.rpcRegisterSpy).toHaveBeenCalledTimes(1);

    const mcpConfig = harness.mcpServers.get("bdtool-unity");
    expect(mcpConfig).toBeDefined();
    expect(mcpConfig?.type).toBe("local");
    if (mcpConfig?.type === "local") {
      expect(mcpConfig.command).toEqual([
        "dotnet",
        fakeMcpDll,
        "serve",
        "--project",
        unityDir,
        "--editor-provider",
        "auto",
        "--disable-workbench-tools",
      ]);
      expect(mcpConfig.cwd).toBe(unityDir);
    }

    expect(harness.skills.has("bdtool-overview" as Skill.ID)).toBe(true);
    expect(harness.skills.has("bdtool-unity-work" as Skill.ID)).toBe(true);
    expect(harness.skills.get("bdtool-overview" as Skill.ID)?.description).toBe("Overview skill");
    expect(harness.skills.get("bdtool-overview" as Skill.ID)?.content).toBe("# BDTool Overview Body");
    expect(harness.skills.get("bdtool-unity-work" as Skill.ID)?.content).toBe(
      "# BDTool Unity Work Body",
    );

    const state = (await harness.rpcHandlers.getState(
      { directory: unityDir },
      { signal: new AbortController().signal },
    )) as UnityProjectState;
    expect(state.isUnityProject).toBe(true);
    expect(state.editorVersion).toBe("6000.6.0f1");

    const afterDiagnose = (await harness.rpcHandlers.runDiagnose(
      { directory: unityDir, mode: "dotnet" },
      { signal: new AbortController().signal },
    )) as UnityProjectState;
    expect(afterDiagnose.lastDiagnose?.modeUsed).toBe("dotnet");
    expect(afterDiagnose.lastDiagnose?.errorCount).toBe(0);
    expect(harness.emittedEvents.some((ev) => ev.name === "statusChanged")).toBe(true);

    if (typeof cleanup === "function") {
      await cleanup();
    }
    expect(harness.disposeSpies.every((spy) => spy.mock.calls.length === 1)).toBe(true);
  });

  it("parses SKILL.md frontmatter cleanly", () => {
    const parsed = parseSkillMarkdown(
      "---\nname: sample-skill\ndescription: A sample\n---\n\n# Body\nLine 2\n",
      "fallback",
    );
    expect(parsed.name).toBe("sample-skill");
    expect(parsed.description).toBe("A sample");
    expect(parsed.body).toBe("# Body\nLine 2");
  });
});
