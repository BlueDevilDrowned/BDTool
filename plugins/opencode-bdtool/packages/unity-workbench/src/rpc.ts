import { Rpc } from "@opencode/plugin/rpc";

export type UnityBusyAction = "refresh" | "diagnose" | "tests" | "gate";

export type DiagnoseMode = "auto" | "dotnet" | "editor-log";

export type UnityTestMode = "EditMode" | "PlayMode";

export interface CompileDiagnosticItem {
  readonly severity: string;
  readonly code: string;
  readonly file: string;
  readonly line: number;
  readonly column: number;
  readonly message: string;
  readonly source: string;
  readonly category: string;
}

export interface CompileDiagnoseResult {
  readonly ok: boolean;
  readonly status: string;
  readonly modeUsed: string;
  readonly hasErrors: boolean;
  readonly editorCompilationFailed: boolean | null;
  readonly errorCount: number;
  readonly warningCount: number;
  readonly assetsErrorCount: number;
  readonly packagesErrorCount: number;
  readonly otherErrorCount: number;
  readonly errorCountsByScope: Record<string, number>;
  readonly editorLogPath: string;
  readonly buildCommandRan: string;
  readonly exitCode: number | null;
  readonly untrackedAssetScripts: readonly string[];
  readonly summary: string;
  readonly diagnostics: readonly CompileDiagnosticItem[];
  readonly rawError?: string;
}

export interface TestCaseFailure {
  readonly name: string;
  readonly fullName: string;
  readonly status: string;
  readonly durationSeconds: number;
  readonly message: string;
  readonly stackTrace: string;
  readonly output: string;
}

export interface TestsRunResult {
  readonly ok: boolean;
  readonly status: string;
  readonly jobId: string;
  readonly mode: string;
  readonly filter: string | null;
  readonly runState: string;
  readonly isTerminal: boolean;
  readonly allPassed: boolean;
  readonly total: number;
  readonly passed: number;
  readonly failed: number;
  readonly skipped: number;
  readonly inconclusive: number;
  readonly durationSeconds: number;
  readonly failures: readonly TestCaseFailure[];
  readonly message: string;
  readonly rawError?: string;
}

export interface VerifyGateStep {
  readonly step: string;
  readonly status: string;
  readonly detail: string;
}

export interface ConsoleErrorEntry {
  readonly level: string;
  readonly message: string;
  readonly file: string;
  readonly line: number;
  readonly errorCode: string;
}

export interface VerifyGateResult {
  readonly ok: boolean;
  readonly passed: boolean;
  readonly status: string;
  readonly fallbackUsed: boolean;
  readonly compiled: boolean;
  readonly compilationFailed: boolean;
  readonly consoleCleared: boolean;
  readonly testsPassed: boolean | null;
  readonly testTotalCount: number;
  readonly testPassedCount: number;
  readonly testFailedCount: number;
  readonly failedStage: string | null;
  readonly summary: string;
  readonly steps: readonly VerifyGateStep[];
  readonly consoleErrors: readonly ConsoleErrorEntry[];
  readonly compileDiagnose: CompileDiagnoseResult | null;
  readonly targetFiles: readonly string[];
  readonly rawError?: string;
}

export interface UnityProjectState {
  readonly isUnityProject: boolean;
  readonly directory: string;
  readonly bdtoolAvailable: boolean;
  readonly editorConnected: boolean;
  readonly editorVersion: string | null;
  readonly editorProvider: string;
  readonly consoleErrors: number | null;
  readonly consoleWarnings: number | null;
  readonly busyAction: UnityBusyAction | null;
  readonly lastDiagnose: CompileDiagnoseResult | null;
  readonly lastTests: TestsRunResult | null;
  readonly lastGate: VerifyGateResult | null;
  readonly lastError: string | null;
  readonly updatedAt: string;
}

export interface UnityDirectoryInput {
  readonly directory?: string;
}

export interface UnityRunDiagnoseInput extends UnityDirectoryInput {
  readonly mode?: DiagnoseMode;
  readonly maxDiagnostics?: number;
}

export interface UnityRunTestsInput extends UnityDirectoryInput {
  readonly testMode?: UnityTestMode;
  readonly filter?: string;
}

export interface UnityRunGateInput extends UnityDirectoryInput {
  readonly targetFiles?: readonly string[];
}

export interface UnityStatusChangedEventData {
  readonly directory: string;
  readonly state: UnityProjectState;
}

const directoryInputSchema = {
  type: "object",
  properties: {
    directory: { type: "string" },
  },
  additionalProperties: false,
} as const;

const stateOutputSchema = {
  type: "object",
  properties: {
    isUnityProject: { type: "boolean" },
    directory: { type: "string" },
    bdtoolAvailable: { type: "boolean" },
    editorConnected: { type: "boolean" },
    editorVersion: { type: ["string", "null"] },
    editorProvider: { type: "string" },
    consoleErrors: { type: ["integer", "null"] },
    consoleWarnings: { type: ["integer", "null"] },
    busyAction: {
      type: ["string", "null"],
      enum: ["refresh", "diagnose", "tests", "gate", null],
    },
    lastDiagnose: { type: ["object", "null"] },
    lastTests: { type: ["object", "null"] },
    lastGate: { type: ["object", "null"] },
    lastError: { type: ["string", "null"] },
    updatedAt: { type: "string" },
  },
  required: [
    "isUnityProject",
    "directory",
    "bdtoolAvailable",
    "editorConnected",
    "editorVersion",
    "editorProvider",
    "busyAction",
    "lastDiagnose",
    "lastTests",
    "lastGate",
    "lastError",
    "updatedAt",
  ],
  additionalProperties: true,
} as const;

export const UnityRpc = Rpc.define({
  id: "bdtool-unity",
  methods: {
    getState: {
      input: directoryInputSchema,
      output: stateOutputSchema,
    },
    refreshEditor: {
      input: directoryInputSchema,
      output: stateOutputSchema,
    },
    runDiagnose: {
      input: {
        type: "object",
        properties: {
          directory: { type: "string" },
          mode: { type: "string", enum: ["auto", "dotnet", "editor-log"] },
          maxDiagnostics: { type: "integer", minimum: 1, maximum: 500 },
        },
        additionalProperties: false,
      } as const,
      output: stateOutputSchema,
    },
    runTests: {
      input: {
        type: "object",
        properties: {
          directory: { type: "string" },
          testMode: { type: "string", enum: ["EditMode", "PlayMode"] },
          filter: { type: "string" },
        },
        additionalProperties: false,
      } as const,
      output: stateOutputSchema,
    },
    runGate: {
      input: {
        type: "object",
        properties: {
          directory: { type: "string" },
          targetFiles: {
            type: "array",
            items: { type: "string" },
          },
        },
        additionalProperties: false,
      } as const,
      output: stateOutputSchema,
    },
  },
  events: {
    statusChanged: {
      schema: {
        type: "object",
        properties: {
          directory: { type: "string" },
          state: stateOutputSchema,
        },
        required: ["directory", "state"],
        additionalProperties: true,
      } as const,
    },
  },
});
