import { execFile } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import type {
  CompileDiagnoseResult,
  CompileDiagnosticItem,
  ConsoleErrorEntry,
  DiagnoseMode,
  TestCaseFailure,
  TestsRunResult,
  UnityTestMode,
  VerifyGateResult,
  VerifyGateStep,
} from "./rpc.js";
import { readUnityProjectVersion, type EditorProvider } from "./unity-detect.js";

export interface BdtoolRunnerConfig {
  readonly cliDllPath: string | null;
  readonly dotnetExecutable?: string;
  readonly editorProvider?: EditorProvider | string;
  readonly signal?: AbortSignal;
}

export interface BdtoolErrorItem {
  readonly code?: string;
  readonly stage?: string;
  readonly message?: string;
  readonly retryable?: boolean;
}

export interface BdtoolEnvelope {
  readonly status?: string;
  readonly data?: Record<string, unknown>;
  readonly errors?: readonly BdtoolErrorItem[];
  readonly warnings?: readonly Record<string, unknown>[];
}

export interface RawCliExecResult {
  readonly exitCode: number | null;
  readonly timedOut: boolean;
  readonly aborted: boolean;
  readonly stdout: string;
  readonly stderr: string;
  readonly envelope: BdtoolEnvelope | null;
  readonly errorMessage?: string;
}

export interface ProjectStatusResult {
  readonly bdtoolAvailable: boolean;
  readonly editorConnected: boolean;
  readonly editorVersion: string | null;
  readonly editorProvider: string;
  readonly editorPid: number | null;
  readonly consoleErrors: number | null;
  readonly consoleWarnings: number | null;
  readonly consoleLogs: number | null;
  readonly compilationFailed: boolean | null;
  readonly message: string;
}

const DEFAULT_TIMEOUT_MS = 30_000;
const DIAGNOSE_TIMEOUT_MS = 130_000;
const TESTS_TIMEOUT_MS = 300_000;
const GATE_TIMEOUT_MS = 180_000;
const MAX_BUFFER_BYTES = 16 * 1024 * 1024;

function asRecord(value: unknown): Record<string, unknown> | null {
  if (value !== null && typeof value === "object" && !Array.isArray(value)) {
    return value as Record<string, unknown>;
  }
  return null;
}

function asArray(value: unknown): readonly unknown[] {
  return Array.isArray(value) ? value : [];
}

function asString(value: unknown, fallback = ""): string {
  return typeof value === "string" ? value : fallback;
}

function asNullableString(value: unknown): string | null {
  if (typeof value !== "string") {
    return null;
  }
  const trimmed = value.trim();
  return trimmed.length > 0 ? trimmed : null;
}

function asNumber(value: unknown, fallback = 0): number {
  return typeof value === "number" && Number.isFinite(value) ? value : fallback;
}

function asNullableNumber(value: unknown): number | null {
  return typeof value === "number" && Number.isFinite(value) ? value : null;
}

function asBoolean(value: unknown, fallback = false): boolean {
  return typeof value === "boolean" ? value : fallback;
}

function asNullableBoolean(value: unknown): boolean | null {
  return typeof value === "boolean" ? value : null;
}

function asStringArray(value: unknown): string[] {
  return asArray(value)
    .filter((item): item is string => typeof item === "string")
    .map((item) => item.trim())
    .filter((item) => item.length > 0);
}

function asNumberRecord(value: unknown): Record<string, number> {
  const rec = asRecord(value);
  if (!rec) {
    return {};
  }
  const out: Record<string, number> = {};
  for (const [key, val] of Object.entries(rec)) {
    if (typeof val === "number" && Number.isFinite(val)) {
      out[key] = val;
    }
  }
  return out;
}

function firstErrorMessage(envelope: BdtoolEnvelope | null, fallback?: string): string | undefined {
  const errs = envelope?.errors;
  if (Array.isArray(errs) && errs.length > 0) {
    const first = errs[0];
    if (first?.message) {
      return first.code ? `[${first.code}] ${first.message}` : first.message;
    }
    if (first?.code) {
      return first.code;
    }
  }
  return fallback && fallback.trim().length > 0 ? fallback.trim() : undefined;
}

function hasErrorCode(envelope: BdtoolEnvelope | null, codes: readonly string[]): boolean {
  if (!envelope?.errors) {
    return false;
  }
  return envelope.errors.some((err) => {
    const code = (err.code ?? "").toUpperCase();
    return codes.some((needle) => code.includes(needle));
  });
}

function normalizePathForCompare(filePath: string): string {
  return path.resolve(filePath).replace(/\\/g, "/").replace(/\/+$/, "").toLowerCase();
}

function killProcessTree(pid: number | undefined): void {
  if (!pid || pid <= 0) {
    return;
  }
  if (process.platform === "win32") {
    try {
      execFile(
        "taskkill",
        ["/PID", String(pid), "/T", "/F"],
        { windowsHide: true, timeout: 5_000 },
        () => {
          // Ignore taskkill errors when process already exited.
        },
      );
    } catch {
      // Ignore fallback errors.
    }
    return;
  }

  try {
    process.kill(pid, "SIGKILL");
  } catch {
    // Ignore when already terminated.
  }
}

/**
 * Extracts and parses a single JSON envelope from `bdtool` stdout.
 * Tolerates stray non-JSON preamble/postscript lines if any exist.
 */
export function parseEnvelope(stdout: string): BdtoolEnvelope | null {
  if (!stdout || typeof stdout !== "string") {
    return null;
  }
  const trimmed = stdout.trim();
  if (!trimmed) {
    return null;
  }

  const tryParse = (candidate: string): BdtoolEnvelope | null => {
    try {
      const parsed = JSON.parse(candidate);
      const rec = asRecord(parsed);
      return rec ? (rec as BdtoolEnvelope) : null;
    } catch {
      return null;
    }
  };

  const direct = tryParse(trimmed);
  if (direct) {
    return direct;
  }

  const firstBrace = trimmed.indexOf("{");
  const lastBrace = trimmed.lastIndexOf("}");
  if (firstBrace >= 0 && lastBrace > firstBrace) {
    return tryParse(trimmed.slice(firstBrace, lastBrace + 1));
  }

  return null;
}

/**
 * Builds the exact CLI arguments for `dotnet <cliDllPath> run <operationId> ...`.
 * Note: `bdtool.dll` only accepts `akio` or `official` for `--editor-provider`.
 */
export function buildCliArgs(
  cliDllPath: string,
  operationId: string,
  projectPath: string,
  inputPayload: Record<string, unknown>,
  editorProvider?: string,
): string[] {
  const args = [
    cliDllPath,
    "run",
    operationId,
    "--project",
    projectPath,
    "--input-json",
    JSON.stringify(inputPayload),
    "--json",
  ];
  const normalizedProvider = editorProvider?.trim().toLowerCase();
  if (normalizedProvider === "akio" || normalizedProvider === "official") {
    args.push("--editor-provider", normalizedProvider);
  }
  return args;
}

/**
 * Executes a single BDTool CLI operation via `child_process.execFile` (no shell).
 */
export async function execBdtoolOperation(
  config: BdtoolRunnerConfig,
  operationId: string,
  projectPath: string,
  inputPayload: Record<string, unknown> = {},
  timeoutMs = DEFAULT_TIMEOUT_MS,
): Promise<RawCliExecResult> {
  if (!config.cliDllPath) {
    return {
      exitCode: null,
      timedOut: false,
      aborted: false,
      stdout: "",
      stderr: "",
      envelope: null,
      errorMessage: "未找到 bdtool.dll，请先构建 BDTool.Cli 或在插件 options 中配置 cliDllPath。",
    };
  }

  if (!fs.existsSync(config.cliDllPath)) {
    return {
      exitCode: null,
      timedOut: false,
      aborted: false,
      stdout: "",
      stderr: "",
      envelope: null,
      errorMessage: `bdtool.dll 不存在: ${config.cliDllPath}`,
    };
  }

  const dotnetExe = config.dotnetExecutable?.trim() || "dotnet";
  const args = buildCliArgs(
    config.cliDllPath,
    operationId,
    projectPath,
    inputPayload,
    config.editorProvider,
  );

  return new Promise<RawCliExecResult>((resolve) => {
    let settled = false;
    let timedOut = false;
    let aborted = false;

    const child = execFile(
      dotnetExe,
      args,
      {
        cwd: projectPath,
        encoding: "utf8",
        maxBuffer: MAX_BUFFER_BYTES,
        windowsHide: true,
        env: {
          ...process.env,
          DOTNET_CLI_TELEMETRY_OPTOUT: "1",
          DOTNET_NOLOGO: "1",
        },
      },
      (error, stdout, stderr) => {
        if (settled) {
          return;
        }
        settled = true;
        cleanup();

        const outText = typeof stdout === "string" ? stdout : "";
        const errText = typeof stderr === "string" ? stderr : "";
        const envelope = parseEnvelope(outText);
        const exitCode =
          error && typeof (error as NodeJS.ErrnoException & { code?: unknown }).code === "number"
            ? ((error as unknown as { code: number }).code)
            : error
              ? (child.exitCode ?? 1)
              : 0;

        let errorMessage: string | undefined;
        if (timedOut) {
          errorMessage = `执行 ${operationId} 超时（>${Math.round(timeoutMs / 1000)}s）。`;
        } else if (aborted) {
          errorMessage = `执行 ${operationId} 已取消。`;
        } else if (error && !envelope) {
          errorMessage = errText.trim() || error.message;
        }

        resolve({
          exitCode,
          timedOut,
          aborted,
          stdout: outText,
          stderr: errText,
          envelope,
          errorMessage,
        });
      },
    );

    const timer = setTimeout(() => {
      if (settled) {
        return;
      }
      timedOut = true;
      killProcessTree(child.pid);
      try {
        child.kill();
      } catch {
        // Ignore kill error.
      }
    }, timeoutMs);

    const onAbort = () => {
      if (settled) {
        return;
      }
      aborted = true;
      killProcessTree(child.pid);
      try {
        child.kill();
      } catch {
        // Ignore kill error.
      }
    };

    if (config.signal) {
      if (config.signal.aborted) {
        onAbort();
      } else {
        config.signal.addEventListener("abort", onAbort, { once: true });
      }
    }

    const cleanup = () => {
      clearTimeout(timer);
      if (config.signal) {
        config.signal.removeEventListener("abort", onAbort);
      }
    };
  });
}

function parseDiagnosticItem(raw: unknown): CompileDiagnosticItem | null {
  const rec = asRecord(raw);
  if (!rec) {
    return null;
  }
  return {
    severity: asString(rec.severity, "error"),
    code: asString(rec.code, ""),
    file: asString(rec.file, ""),
    line: asNumber(rec.line, 0),
    column: asNumber(rec.column, 0),
    message: asString(rec.message, ""),
    source: asString(rec.source, ""),
    category: asString(rec.category, ""),
  };
}

function parseConsoleErrorEntry(raw: unknown): ConsoleErrorEntry | null {
  const rec = asRecord(raw);
  if (!rec) {
    return null;
  }
  return {
    level: asString(rec.level, "error"),
    message: asString(rec.message, ""),
    file: asString(rec.file, ""),
    line: asNumber(rec.line, 0),
    errorCode: asString(rec.errorCode, ""),
  };
}

function parseCompileDiagnoseDataRecord(
  data: Record<string, unknown>,
  status: string,
  ok: boolean,
  rawError?: string,
): CompileDiagnoseResult {
  const diagnostics = asArray(data.diagnostics)
    .map(parseDiagnosticItem)
    .filter((item): item is CompileDiagnosticItem => item !== null);

  const errorCount = asNumber(
    data.errorCount,
    diagnostics.filter((d) => d.severity.toLowerCase() === "error").length,
  );
  const warningCount = asNumber(
    data.warningCount,
    diagnostics.filter((d) => d.severity.toLowerCase().startsWith("warn")).length,
  );
  const hasErrors = asBoolean(data.hasErrors, errorCount > 0);
  const assetsErrorCount = asNumber(data.assetsErrorCount, 0);
  const packagesErrorCount = asNumber(data.packagesErrorCount, 0);
  const otherErrorCount = asNumber(data.otherErrorCount, 0);
  const untrackedAssetScripts = asStringArray(data.untrackedAssetScripts);
  const summary =
    asString(data.summary) ||
    (hasErrors ? `发现 ${errorCount} 个编译错误，${warningCount} 个警告。` : "编译检查零错误。");

  return {
    ok,
    status,
    modeUsed: asString(data.modeUsed, "unknown"),
    hasErrors,
    editorCompilationFailed: asNullableBoolean(data.editorCompilationFailed),
    errorCount,
    warningCount,
    assetsErrorCount,
    packagesErrorCount,
    otherErrorCount,
    errorCountsByScope: asNumberRecord(data.errorCountsByScope),
    editorLogPath: asString(data.editorLogPath, ""),
    buildCommandRan: asString(data.buildCommandRan, ""),
    exitCode: asNullableNumber(data.exitCode),
    untrackedAssetScripts,
    summary,
    diagnostics,
    ...(rawError ? { rawError } : {}),
  };
}

/**
 * Parses a `unity.compile.diagnose` CLI JSON envelope into a strongly-typed result.
 */
export function parseCompileDiagnoseEnvelope(
  envelope: BdtoolEnvelope | null,
  fallbackError?: string,
): CompileDiagnoseResult {
  const status = asString(envelope?.status, "failed");
  const rawError = firstErrorMessage(envelope, fallbackError);
  const data = asRecord(envelope?.data);

  if (!data || Object.keys(data).length === 0) {
    return {
      ok: false,
      status,
      modeUsed: "unavailable",
      hasErrors: false,
      editorCompilationFailed: null,
      errorCount: 0,
      warningCount: 0,
      assetsErrorCount: 0,
      packagesErrorCount: 0,
      otherErrorCount: 0,
      errorCountsByScope: {},
      editorLogPath: "",
      buildCommandRan: "",
      exitCode: null,
      untrackedAssetScripts: [],
      summary: rawError ?? "编译诊断未能返回结果。",
      diagnostics: [],
      ...(rawError ? { rawError } : {}),
    };
  }

  const ok = status === "completed";
  return parseCompileDiagnoseDataRecord(data, status, ok, ok ? undefined : rawError);
}

function parseTestCaseFailure(raw: unknown): TestCaseFailure | null {
  const rec = asRecord(raw);
  if (!rec) {
    return null;
  }
  return {
    name: asString(rec.name, ""),
    fullName: asString(rec.fullName, asString(rec.name, "")),
    status: asString(rec.status, "failed"),
    durationSeconds: asNumber(rec.durationSeconds, 0),
    message: asString(rec.message, ""),
    stackTrace: asString(rec.stackTrace, ""),
    output: asString(rec.output, ""),
  };
}

/**
 * Parses a `unity.tests.run` CLI JSON envelope into a strongly-typed result.
 */
export function parseTestsRunEnvelope(
  envelope: BdtoolEnvelope | null,
  requestedMode: string = "EditMode",
  requestedFilter?: string,
  fallbackError?: string,
): TestsRunResult {
  const status = asString(envelope?.status, "failed");
  const rawError = firstErrorMessage(envelope, fallbackError);
  const data = asRecord(envelope?.data);

  if (!data || Object.keys(data).length === 0) {
    return {
      ok: false,
      status,
      jobId: "",
      mode: requestedMode,
      filter: requestedFilter ?? null,
      runState: "failed",
      isTerminal: true,
      allPassed: false,
      total: 0,
      passed: 0,
      failed: 0,
      skipped: 0,
      inconclusive: 0,
      durationSeconds: 0,
      failures: [],
      message: rawError ?? "Unity 测试运行失败（未返回测试数据）。",
      ...(rawError ? { rawError } : {}),
    };
  }

  const failures = asArray(data.failures)
    .map(parseTestCaseFailure)
    .filter((item): item is TestCaseFailure => item !== null);
  const total = asNumber(data.total, 0);
  const passed = asNumber(data.passed, 0);
  const failed = asNumber(data.failed, failures.length);
  const skipped = asNumber(data.skipped, 0);
  const inconclusive = asNumber(data.inconclusive, 0);
  const allPassed = asBoolean(data.allPassed, failed === 0 && status === "completed");
  const ok = status === "completed";

  return {
    ok,
    status,
    jobId: asString(data.jobId, ""),
    mode: asString(data.mode, requestedMode),
    filter: asNullableString(data.filter) ?? (requestedFilter ?? null),
    runState: asString(data.runState, ok ? "finished" : "failed"),
    isTerminal: asBoolean(data.isTerminal, true),
    allPassed,
    total,
    passed,
    failed,
    skipped,
    inconclusive,
    durationSeconds: asNumber(data.durationSeconds, 0),
    failures,
    message:
      asString(data.message) ||
      rawError ||
      (allPassed
        ? `测试全部通过 (${passed}/${total})。`
        : `测试失败：${failed} 项失败 / 共 ${total} 项。`),
    ...(ok || !rawError ? {} : { rawError }),
  };
}

function parseVerifyStep(raw: unknown): VerifyGateStep | null {
  const rec = asRecord(raw);
  if (!rec) {
    return null;
  }
  return {
    step: asString(rec.step, ""),
    status: asString(rec.status, ""),
    detail: asString(rec.detail, ""),
  };
}

/**
 * Parses a `workflow.verify-code-change` CLI JSON envelope into a strongly-typed Gate result.
 */
export function parseVerifyGateEnvelope(
  envelope: BdtoolEnvelope | null,
  targetFiles: readonly string[] = [],
  fallbackError?: string,
): VerifyGateResult {
  const status = asString(envelope?.status, "failed");
  const rawError = firstErrorMessage(envelope, fallbackError);
  const data = asRecord(envelope?.data);

  if (!data || Object.keys(data).length === 0) {
    return {
      ok: false,
      passed: false,
      status,
      fallbackUsed: false,
      compiled: false,
      compilationFailed: false,
      consoleCleared: false,
      testsPassed: null,
      testTotalCount: 0,
      testPassedCount: 0,
      testFailedCount: 0,
      failedStage: "cli",
      summary: rawError ?? "门禁校验执行失败。",
      steps: [],
      consoleErrors: [],
      compileDiagnose: null,
      targetFiles: [...targetFiles],
      ...(rawError ? { rawError } : {}),
    };
  }

  const compiled = asBoolean(data.compiled, false);
  const compilationFailed = asBoolean(data.compilationFailed, !compiled);
  const testsPassed = asNullableBoolean(data.testsPassed);
  const failedStage = asNullableString(data.failedStage);
  const steps = asArray(data.steps)
    .map(parseVerifyStep)
    .filter((item): item is VerifyGateStep => item !== null);
  const consoleErrors = asArray(data.consoleErrors)
    .map(parseConsoleErrorEntry)
    .filter((item): item is ConsoleErrorEntry => item !== null);

  const diagRecord = asRecord(data.compileDiagnose);
  const compileDiagnose = diagRecord
    ? parseCompileDiagnoseDataRecord(diagRecord, "completed", true)
    : null;

  const ok = status === "completed";
  const passed =
    ok && compiled && !compilationFailed && (testsPassed === null || testsPassed === true);

  return {
    ok,
    passed,
    status,
    fallbackUsed: false,
    compiled,
    compilationFailed,
    consoleCleared: asBoolean(data.consoleCleared, false),
    testsPassed,
    testTotalCount: asNumber(data.testTotalCount, 0),
    testPassedCount: asNumber(data.testPassedCount, 0),
    testFailedCount: asNumber(data.testFailedCount, 0),
    failedStage,
    summary:
      asString(data.summary) ||
      rawError ||
      (passed ? "代码变更门禁校验通过。" : "代码变更门禁校验未通过。"),
    steps,
    consoleErrors,
    compileDiagnose,
    targetFiles: [...targetFiles],
    ...(passed || !rawError ? {} : { rawError }),
  };
}

/**
 * Combines `unity.editor.discover`, `project.context`, and `project.console-status`
 * envelopes into a single resilient `ProjectStatusResult`.
 */
export function parseProjectStatusEnvelopes(
  discoverEnv: BdtoolEnvelope | null,
  contextEnv: BdtoolEnvelope | null,
  consoleEnv: BdtoolEnvelope | null,
  projectPath: string,
  bdtoolAvailable: boolean,
  defaultProvider = "auto",
): ProjectStatusResult {
  let editorConnected = false;
  let editorVersion: string | null = readUnityProjectVersion(projectPath);
  let editorProvider = defaultProvider;
  let editorPid: number | null = null;
  let message = "Unity Editor 离线";

  const contextData = asRecord(contextEnv?.data);
  if (contextData) {
    editorVersion = asNullableString(contextData.unityVersion) ?? editorVersion;
    const editorRec = asRecord(contextData.editor);
    if (editorRec) {
      editorConnected = asBoolean(editorRec.connected, false);
      editorVersion = asNullableString(editorRec.unityVersion) ?? editorVersion;
      editorProvider = asNullableString(editorRec.providerId) ?? editorProvider;
      editorPid = asNullableNumber(editorRec.processId);
      const editorMsg = asNullableString(editorRec.message);
      if (editorMsg) {
        message = editorMsg;
      } else if (editorConnected) {
        message = "Unity Editor 已连接";
      }
    }
  }

  const discoverData = asRecord(discoverEnv?.data);
  if (discoverData) {
    editorVersion = asNullableString(discoverData.currentProjectUnityVersion) ?? editorVersion;
    const runningEditors = asArray(discoverData.runningEditors)
      .map(asRecord)
      .filter((item): item is Record<string, unknown> => item !== null);
    const normalizedTarget = normalizePathForCompare(projectPath);
    const matched = runningEditors.find((entry) => {
      const entryPath = asString(entry.projectPath);
      return entryPath.length > 0 && normalizePathForCompare(entryPath) === normalizedTarget;
    });
    if (matched) {
      editorVersion = asNullableString(matched.unityVersion) ?? editorVersion;
      editorPid = asNullableNumber(matched.processId) ?? editorPid;
      const officialConnected = asBoolean(matched.officialPipelineConnected, false);
      const akioConnected = asBoolean(matched.akioBridgeConnected, false);
      if (officialConnected || akioConnected) {
        editorConnected = true;
        if (editorProvider === "auto") {
          editorProvider = officialConnected ? "official" : "akio";
        }
        message = "Unity Editor 已连接";
      }
    }
  }

  let consoleErrors: number | null = null;
  let consoleWarnings: number | null = null;
  let consoleLogs: number | null = null;
  let compilationFailed: boolean | null = null;

  const consoleData = asRecord(consoleEnv?.data);
  if (consoleEnv?.status === "completed" && consoleData) {
    consoleErrors = asNullableNumber(consoleData.errors);
    consoleWarnings = asNullableNumber(consoleData.warnings);
    consoleLogs = asNullableNumber(consoleData.logs);
    compilationFailed = asNullableBoolean(consoleData.compilationFailed);
  }

  return {
    bdtoolAvailable,
    editorConnected,
    editorVersion,
    editorProvider,
    editorPid,
    consoleErrors,
    consoleWarnings,
    consoleLogs,
    compilationFailed,
    message,
  };
}

/**
 * Probes Unity Editor connection & console counters for `projectPath`.
 * Never throws when Unity Editor is offline or `bdtool.dll` is missing.
 */
export async function getProjectStatus(
  projectPath: string,
  config: BdtoolRunnerConfig,
): Promise<ProjectStatusResult> {
  const defaultProvider = config.editorProvider?.trim() || "auto";
  const cliExists = Boolean(config.cliDllPath && fs.existsSync(config.cliDllPath));
  if (!cliExists) {
    return {
      bdtoolAvailable: false,
      editorConnected: false,
      editorVersion: readUnityProjectVersion(projectPath),
      editorProvider: defaultProvider,
      editorPid: null,
      consoleErrors: null,
      consoleWarnings: null,
      consoleLogs: null,
      compilationFailed: null,
      message: "未找到 bdtool.dll（离线模式）",
    };
  }

  const [discoverRes, contextRes] = await Promise.all([
    execBdtoolOperation(config, "unity.editor.discover", projectPath, {}, 15_000),
    execBdtoolOperation(config, "project.context", projectPath, {}, 15_000),
  ]);

  const preliminary = parseProjectStatusEnvelopes(
    discoverRes.envelope,
    contextRes.envelope,
    null,
    projectPath,
    true,
    defaultProvider,
  );

  if (!preliminary.editorConnected) {
    return preliminary;
  }

  const consoleRes = await execBdtoolOperation(
    config,
    "project.console-status",
    projectPath,
    {},
    10_000,
  );

  return parseProjectStatusEnvelopes(
    discoverRes.envelope,
    contextRes.envelope,
    consoleRes.envelope,
    projectPath,
    true,
    defaultProvider,
  );
}

/**
 * Runs `unity.compile.diagnose` (timeout 130s).
 */
export async function runCompileDiagnose(
  projectPath: string,
  mode: DiagnoseMode = "auto",
  maxDiagnostics = 50,
  config: BdtoolRunnerConfig,
): Promise<CompileDiagnoseResult> {
  const clampedMax = Math.max(1, Math.min(500, Math.floor(maxDiagnostics)));
  const res = await execBdtoolOperation(
    config,
    "unity.compile.diagnose",
    projectPath,
    { mode, maxDiagnostics: clampedMax },
    DIAGNOSE_TIMEOUT_MS,
  );
  return parseCompileDiagnoseEnvelope(res.envelope, res.errorMessage ?? res.stderr);
}

/**
 * Runs `unity.tests.run` (timeout 300s).
 */
export async function runTests(
  projectPath: string,
  testMode: UnityTestMode = "EditMode",
  filter: string | undefined,
  config: BdtoolRunnerConfig,
): Promise<TestsRunResult> {
  const input: Record<string, unknown> = {
    mode: testMode,
    waitForCompletion: true,
  };
  const trimmedFilter = filter?.trim();
  if (trimmedFilter) {
    input.filter = trimmedFilter;
  }
  const res = await execBdtoolOperation(
    config,
    "unity.tests.run",
    projectPath,
    input,
    TESTS_TIMEOUT_MS,
  );
  return parseTestsRunEnvelope(res.envelope, testMode, trimmedFilter, res.errorMessage ?? res.stderr);
}

function shouldFallbackGateToOfflineDotnet(res: RawCliExecResult): boolean {
  if (res.timedOut || res.aborted) {
    return false;
  }
  if (!res.envelope) {
    return false;
  }
  if (res.envelope.status === "completed") {
    return false;
  }
  // If workflow.verify-code-change already ran compileDiagnose or compiled, don't discard it.
  const data = asRecord(res.envelope.data);
  if (data && (data.compileDiagnose || asArray(data.consoleErrors).length > 0)) {
    return false;
  }
  // Editor offline / capability unsupported / project not ready (exit code 3 or 4).
  if (res.exitCode === 3 || res.exitCode === 4) {
    return true;
  }
  return hasErrorCode(res.envelope, [
    "EDITOR",
    "CAPABILITY",
    "NOT_READY",
    "UNAVAILABLE",
    "NOT_CONNECTED",
  ]);
}

/**
 * Runs `workflow.verify-code-change` (falls back cleanly to offline `unity.compile.diagnose(mode="dotnet")`
 * when Unity Editor is offline).
 */
export async function runVerifyGate(
  projectPath: string,
  targetFiles: readonly string[] | undefined,
  config: BdtoolRunnerConfig,
): Promise<VerifyGateResult> {
  const files = targetFiles ? [...targetFiles] : [];
  const res = await execBdtoolOperation(
    config,
    "workflow.verify-code-change",
    projectPath,
    {
      clearConsole: true,
      diagnoseOnFailure: true,
      diagnoseMode: "auto",
      runTests: false,
    },
    GATE_TIMEOUT_MS,
  );

  if (shouldFallbackGateToOfflineDotnet(res)) {
    const diag = await runCompileDiagnose(projectPath, "dotnet", 100, config);
    const passed = diag.ok && !diag.hasErrors;
    return {
      ok: diag.ok,
      passed,
      status: passed ? "completed" : "failed",
      fallbackUsed: true,
      compiled: passed,
      compilationFailed: diag.hasErrors,
      consoleCleared: false,
      testsPassed: null,
      testTotalCount: 0,
      testPassedCount: 0,
      testFailedCount: 0,
      failedStage: passed ? null : "offline-dotnet-diagnose",
      summary: passed
        ? `离线门禁校验通过（Unity Editor 离线，已回退 dotnet 编译检查）：${diag.summary}`
        : `离线门禁校验未通过（Unity Editor 离线，已回退 dotnet 编译检查）：${diag.summary}`,
      steps: [
        {
          step: "workflow.verify-code-change",
          status: "skipped",
          detail: "Unity Editor 离线，自动回退至离线 dotnet 编译诊断。",
        },
        {
          step: "unity.compile.diagnose (dotnet)",
          status: passed ? "completed" : "failed",
          detail: diag.summary,
        },
      ],
      consoleErrors: [],
      compileDiagnose: diag,
      targetFiles: files,
      ...(passed || !diag.rawError ? {} : { rawError: diag.rawError }),
    };
  }

  return parseVerifyGateEnvelope(res.envelope, files, res.errorMessage ?? res.stderr);
}
