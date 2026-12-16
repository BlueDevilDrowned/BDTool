import { For, Show, createMemo, createSignal, onCleanup } from "solid-js";
import { createStore } from "solid-js/store";
import {
  Command,
  ComposerPill,
  Panel,
  Plugin,
  Style,
  createKeyed,
  type ComposerPillTone,
  type Context,
  type MountedSession,
  type PanelProps,
  type PanelTab,
} from "@opencode/plugin/gui";
import {
  UnityRpc,
  type CompileDiagnosticItem,
  type DiagnoseMode,
  type TestCaseFailure,
  type UnityProjectState,
  type UnityTestMode,
} from "./rpc.js";

type PanelSubTab = "diagnose" | "tests" | "gate";

const PANEL_CSS = `
.bdu-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  color: var(--text-base, #e5e7eb);
  background: var(--background-base, transparent);
  font-size: 12.5px;
  line-height: 1.45;
}
.bdu-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 10px 12px;
  border-bottom: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.2));
}
.bdu-header-info {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}
.bdu-title-row {
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 600;
  color: var(--text-strong, inherit);
}
.bdu-subtitle {
  font-size: 11px;
  color: var(--text-weak, rgba(156, 163, 175, 0.9));
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.bdu-dot {
  width: 7px;
  height: 7px;
  border-radius: 999px;
  flex-shrink: 0;
  background: var(--text-weak, #9ca3af);
}
.bdu-dot[data-state="online"] {
  background: var(--icon-success-base, #22c55e);
}
.bdu-dot[data-state="offline"] {
  background: var(--icon-warning-base, #f59e0b);
}
.bdu-dot[data-state="error"] {
  background: var(--icon-critical-base, #ef4444);
}
.bdu-tabs {
  display: flex;
  gap: 4px;
  padding: 8px 12px 0;
  border-bottom: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.2));
}
.bdu-tab {
  appearance: none;
  border: none;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--text-weak, #9ca3af);
  padding: 6px 10px 8px;
  font-size: 12px;
  font-weight: 500;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  gap: 5px;
}
.bdu-tab:hover {
  color: var(--text-base, #e5e7eb);
}
.bdu-tab[data-active="true"] {
  color: var(--text-strong, #ffffff);
  border-bottom-color: var(--border-interactive-base, #3b82f6);
}
.bdu-tab-count {
  font-size: 10.5px;
  padding: 0 5px;
  border-radius: 999px;
  background: var(--surface-raised-base, rgba(128, 128, 128, 0.18));
}
.bdu-tab-count[data-tone="danger"] {
  background: rgba(239, 68, 68, 0.18);
  color: var(--text-critical-base, #f87171);
}
.bdu-tab-count[data-tone="success"] {
  background: rgba(34, 197, 94, 0.16);
  color: var(--text-success-base, #4ade80);
}
.bdu-body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 12px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.bdu-toolbar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}
.bdu-segmented {
  display: inline-flex;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.25));
  border-radius: 6px;
  overflow: hidden;
}
.bdu-seg-btn {
  appearance: none;
  border: none;
  background: transparent;
  color: var(--text-weak, #9ca3af);
  padding: 4px 8px;
  font-size: 11.5px;
  cursor: pointer;
}
.bdu-seg-btn[data-active="true"] {
  background: var(--surface-raised-base, rgba(128, 128, 128, 0.22));
  color: var(--text-strong, #ffffff);
  font-weight: 500;
}
.bdu-input {
  flex: 1;
  min-width: 120px;
  height: 28px;
  padding: 0 8px;
  border-radius: 6px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.28));
  background: var(--surface-base, rgba(128, 128, 128, 0.08));
  color: var(--text-base, inherit);
  font-size: 12px;
  outline: none;
}
.bdu-input:focus {
  border-color: var(--border-interactive-base, #3b82f6);
}
.bdu-badges {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.bdu-badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 500;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.22));
  background: var(--surface-base, rgba(128, 128, 128, 0.1));
  color: var(--text-base, inherit);
}
.bdu-badge[data-tone="danger"] {
  border-color: rgba(239, 68, 68, 0.35);
  background: rgba(239, 68, 68, 0.14);
  color: var(--text-critical-base, #f87171);
}
.bdu-badge[data-tone="warning"] {
  border-color: rgba(245, 158, 11, 0.35);
  background: rgba(245, 158, 11, 0.14);
  color: var(--text-warning-base, #fbbf24);
}
.bdu-badge[data-tone="success"] {
  border-color: rgba(34, 197, 94, 0.35);
  background: rgba(34, 197, 94, 0.14);
  color: var(--text-success-base, #4ade80);
}
.bdu-summary {
  padding: 8px 10px;
  border-radius: 6px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.22));
  background: var(--surface-base, rgba(128, 128, 128, 0.08));
  font-size: 12px;
  word-break: break-word;
}
.bdu-summary[data-tone="danger"] {
  border-color: rgba(239, 68, 68, 0.35);
  background: rgba(239, 68, 68, 0.09);
}
.bdu-summary[data-tone="success"] {
  border-color: rgba(34, 197, 94, 0.35);
  background: rgba(34, 197, 94, 0.09);
}
.bdu-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.bdu-card {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 9px 10px;
  border-radius: 7px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.22));
  background: var(--surface-base, rgba(128, 128, 128, 0.06));
}
.bdu-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}
.bdu-card-meta {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  flex-wrap: wrap;
}
.bdu-code {
  font-family: var(--font-family-mono, ui-monospace, SFMono-Regular, Menlo, monospace);
  font-size: 11px;
  font-weight: 600;
}
.bdu-loc {
  font-family: var(--font-family-mono, ui-monospace, SFMono-Regular, Menlo, monospace);
  font-size: 11px;
  color: var(--text-weak, #9ca3af);
  word-break: break-all;
}
.bdu-msg {
  font-size: 12px;
  color: var(--text-base, inherit);
  word-break: break-word;
}
.bdu-trace {
  margin: 0;
  padding: 6px 8px;
  border-radius: 5px;
  background: var(--background-weak, rgba(0, 0, 0, 0.2));
  font-family: var(--font-family-mono, ui-monospace, SFMono-Regular, Menlo, monospace);
  font-size: 11px;
  color: var(--text-weak, #9ca3af);
  white-space: pre-wrap;
  word-break: break-word;
  max-height: 150px;
  overflow-y: auto;
}
.bdu-step {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 8px;
  border-radius: 6px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.18));
}
.bdu-empty {
  padding: 20px 12px;
  text-align: center;
  color: var(--text-weak, #9ca3af);
  font-size: 12px;
}
`;

function normalizeSlashes(value: string): string {
  return value.replace(/\\/g, "/");
}

function toWorkspaceRelativePath(filePath: string, projectDir: string): string | null {
  const raw = filePath.trim();
  if (!raw) {
    return null;
  }
  const normalizedFile = normalizeSlashes(raw);
  const normalizedDir = normalizeSlashes(projectDir).replace(/\/+$/, "");

  if (normalizedDir && normalizedFile.toLowerCase().startsWith(`${normalizedDir.toLowerCase()}/`)) {
    return normalizedFile.slice(normalizedDir.length + 1);
  }
  if (/^(Assets|Packages|ProjectSettings)\//i.test(normalizedFile)) {
    return normalizedFile;
  }
  if (!/^[a-zA-Z]:\//.test(normalizedFile) && !normalizedFile.startsWith("/")) {
    return normalizedFile;
  }
  return null;
}

function formatShortUnityVersion(version: string | null): string {
  if (!version) {
    return "";
  }
  const parts = version.split(".");
  return parts.length >= 2 ? `${parts[0]}.${parts[1]}` : version;
}

function formatDiagnosticLocation(item: CompileDiagnosticItem): string {
  if (!item.file) {
    return "(未知文件)";
  }
  return item.line > 0
    ? `${item.file}:${item.line}${item.column > 0 ? `:${item.column}` : ""}`
    : item.file;
}

function isUnityProjectState(value: unknown): value is UnityProjectState {
  return (
    value !== null &&
    typeof value === "object" &&
    "isUnityProject" in value &&
    "directory" in value
  );
}

function parseStatusChangedEvent(
  data: Readonly<Record<string, unknown>>,
): { directory: string; state: UnityProjectState } | null {
  const dir = typeof data.directory === "string" ? data.directory : "";
  const state = data.state;
  if (!dir || !isUnityProjectState(state)) {
    return null;
  }
  return { directory: dir, state };
}

function computePillPresentation(state: UnityProjectState): {
  label: string;
  tone: ComposerPillTone;
} {
  if (state.busyAction === "diagnose") {
    return { label: "Unity · 诊断中...", tone: "warning" };
  }
  if (state.busyAction === "tests") {
    return { label: "Unity · 测试中...", tone: "warning" };
  }
  if (state.busyAction === "gate") {
    return { label: "Unity · 门禁校验中...", tone: "warning" };
  }
  if (state.busyAction === "refresh") {
    return { label: "Unity · 刷新中...", tone: "warning" };
  }

  const errorCount = state.lastDiagnose?.errorCount ?? state.consoleErrors ?? 0;
  const warningCount = state.lastDiagnose?.warningCount ?? state.consoleWarnings ?? 0;
  const shortVer = formatShortUnityVersion(state.editorVersion);

  if (errorCount > 0) {
    return {
      label: `Unity · ${errorCount} 编译错误`,
      tone: "danger",
    };
  }

  if (state.editorConnected) {
    return {
      label: shortVer ? `Unity ${shortVer} · 在线` : "Unity · 在线",
      tone: warningCount > 0 ? "warning" : "success",
    };
  }

  return {
    label: `Unity · 离线 · ${errorCount} 错`,
    tone: "warning",
  };
}

interface WorkbenchPanelViewProps {
  readonly ctx: Context;
  readonly panelProps: PanelProps;
  readonly getState: (directory: string) => UnityProjectState | undefined;
  readonly onRefresh: (session: MountedSession) => Promise<void>;
  readonly onDiagnose: (session: MountedSession, mode: DiagnoseMode) => Promise<void>;
  readonly onRunTests: (
    session: MountedSession,
    mode: UnityTestMode,
    filter: string,
  ) => Promise<void>;
  readonly onRunGate: (session: MountedSession) => Promise<void>;
}

function UnityWorkbenchPanelView(viewProps: WorkbenchPanelViewProps) {
  const { ctx } = viewProps;
  const [activeTab, setActiveTab] = createSignal<PanelSubTab>("diagnose");
  const [diagnoseMode, setDiagnoseMode] = createSignal<DiagnoseMode>("auto");
  const [testMode, setTestMode] = createSignal<UnityTestMode>("EditMode");
  const [testFilter, setTestFilter] = createSignal("");

  const state = createMemo(() => viewProps.getState(viewProps.panelProps.session.directory));
  const isBusy = createMemo(() => Boolean(state()?.busyAction));

  const errorDiagnostics = createMemo(() => {
    const diags = state()?.lastDiagnose?.diagnostics ?? [];
    return diags.filter((item) => item.severity.toLowerCase() === "error");
  });

  const sendDiagnosticToAI = (item: CompileDiagnosticItem) => {
    const session = viewProps.panelProps.session;
    const screen = viewProps.panelProps.screen;
    const relPath = toWorkspaceRelativePath(item.file, session.directory);
    if (relPath) {
      screen.composer.attach({
        type: "file",
        path: relPath,
        ...(item.line > 0
          ? {
              selection: {
                startLine: item.line,
                endLine: item.line,
                startChar: Math.max(0, item.column - 1),
                endChar: Math.max(0, item.column),
              },
            }
          : {}),
      });
    }
    const loc = formatDiagnosticLocation(item);
    const codePart = item.code ? `[${item.code}] ` : "";
    screen.composer.insert(
      `请修复以下 Unity C# 编译错误，并在修复后通过 BDTool 验证编译通过：\n- 位置: ${loc}\n- 错误: ${codePart}${item.message}\n`,
    );
    screen.composer.focus();
    ctx.toast.show({ title: "已将错误发送到 AI 输入框", variant: "success" });
  };

  const sendAllErrorsToAI = () => {
    const errors = errorDiagnostics();
    if (errors.length === 0) {
      return;
    }
    const session = viewProps.panelProps.session;
    const screen = viewProps.panelProps.screen;
    const attached = new Set<string>();
    for (const item of errors) {
      if (attached.size >= 5) {
        break;
      }
      const relPath = toWorkspaceRelativePath(item.file, session.directory);
      if (relPath && !attached.has(relPath)) {
        attached.add(relPath);
        screen.composer.attach({ type: "file", path: relPath });
      }
    }
    const lines = errors.slice(0, 20).map((item, idx) => {
      const codePart = item.code ? `[${item.code}] ` : "";
      return `${idx + 1}. ${formatDiagnosticLocation(item)} — ${codePart}${item.message}`;
    });
    const extra = errors.length > 20 ? `\n（其余 ${errors.length - 20} 条错误已省略）` : "";
    screen.composer.insert(
      `请分析并修复以下 ${errors.length} 个 Unity 编译错误，完成后用 BDTool 编译诊断确认清零：\n${lines.join("\n")}${extra}\n`,
    );
    screen.composer.focus();
    ctx.toast.show({ title: `已将 ${errors.length} 条错误发送到 AI 输入框`, variant: "success" });
  };

  const sendTestFailureToAI = (failure: TestCaseFailure) => {
    const screen = viewProps.panelProps.screen;
    const traceSnippet = failure.stackTrace
      ? `\n堆栈:\n\`\`\`\n${failure.stackTrace.slice(0, 1200)}\n\`\`\``
      : "";
    screen.composer.insert(
      `请修复以下失败的 Unity 测试用例，并在修复后重新运行验证：\n- 用例: ${failure.fullName || failure.name}\n- 错误: ${failure.message || "(无详细错误)"}${traceSnippet}\n`,
    );
    screen.composer.focus();
    ctx.toast.show({ title: "已将失败用例发送到 AI 输入框", variant: "success" });
  };

  const sendGateFailureToAI = () => {
    const gate = state()?.lastGate;
    if (!gate) {
      return;
    }
    const screen = viewProps.panelProps.screen;
    const details: string[] = [
      `Unity 代码变更门禁校验未通过，请排查并修复：`,
      `- 摘要: ${gate.summary}`,
    ];
    if (gate.failedStage) {
      details.push(`- 失败阶段: ${gate.failedStage}`);
    }
    for (const err of gate.consoleErrors.slice(0, 10)) {
      const loc = err.file ? `${err.file}${err.line > 0 ? `:${err.line}` : ""} ` : "";
      const code = err.errorCode ? `[${err.errorCode}] ` : "";
      details.push(`- Console: ${loc}${code}${err.message}`);
    }
    if (gate.compileDiagnose && gate.compileDiagnose.diagnostics.length > 0) {
      for (const diag of gate.compileDiagnose.diagnostics.slice(0, 10)) {
        const code = diag.code ? `[${diag.code}] ` : "";
        details.push(`- Compile: ${formatDiagnosticLocation(diag)} ${code}${diag.message}`);
      }
    }
    screen.composer.insert(`${details.join("\n")}\n`);
    screen.composer.focus();
    ctx.toast.show({ title: "已将门禁失败详情发送到 AI 输入框", variant: "success" });
  };

  const dotState = createMemo(() => {
    const s = state();
    if (!s || !s.isUnityProject) return "offline";
    if ((s.lastDiagnose?.errorCount ?? s.consoleErrors ?? 0) > 0) return "error";
    return s.editorConnected ? "online" : "offline";
  });

  return (
    <div class="bdu-panel">
      <div class="bdu-header">
        <div class="bdu-header-info">
          <div class="bdu-title-row">
            <span class="bdu-dot" data-state={dotState()} />
            <span>BDTool Unity</span>
            <Show when={state()?.editorVersion}>
              {(ver) => <span class="bdu-badge">{ver()}</span>}
            </Show>
          </div>
          <div class="bdu-subtitle">
            <Show
              when={state()?.isUnityProject}
              fallback="当前目录不是 Unity 项目（未检测到 Assets/ 与 ProjectSettings/）"
            >
              {state()?.editorConnected ? "Editor 已连接" : "Editor 离线"}
              {" · "}
              Provider: {state()?.editorProvider ?? "auto"}
              {state()?.bdtoolAvailable ? "" : " · 未找到 bdtool.dll"}
            </Show>
          </div>
        </div>
        <ctx.ui.IconButton
          icon="refresh"
          label="刷新 Unity Editor 连接"
          busy={state()?.busyAction === "refresh"}
          disabled={!state()?.isUnityProject || isBusy()}
          onClick={() => void viewProps.onRefresh(viewProps.panelProps.session)}
        />
      </div>

      <Show
        when={state()?.isUnityProject}
        fallback={
          <div class="bdu-empty">
            打开包含 <code>Assets/</code> 与 <code>ProjectSettings/</code> 的 Unity 项目后，
            将自动启用 BDTool MCP、Unity Skills 与工程诊断面板。
          </div>
        }
      >
        <div class="bdu-tabs" role="tablist">
          <button
            type="button"
            class="bdu-tab"
            role="tab"
            data-active={activeTab() === "diagnose"}
            onClick={() => setActiveTab("diagnose")}
          >
            <span>编译 &amp; Console</span>
            <Show when={state()?.lastDiagnose}>
              {(diag) => (
                <span
                  class="bdu-tab-count"
                  data-tone={diag().errorCount > 0 ? "danger" : "success"}
                >
                  {diag().errorCount}
                </span>
              )}
            </Show>
          </button>
          <button
            type="button"
            class="bdu-tab"
            role="tab"
            data-active={activeTab() === "tests"}
            onClick={() => setActiveTab("tests")}
          >
            <span>测试</span>
            <Show when={state()?.lastTests}>
              {(tests) => (
                <span
                  class="bdu-tab-count"
                  data-tone={tests().failed > 0 ? "danger" : tests().allPassed ? "success" : undefined}
                >
                  {tests().passed}/{tests().total}
                </span>
              )}
            </Show>
          </button>
          <button
            type="button"
            class="bdu-tab"
            role="tab"
            data-active={activeTab() === "gate"}
            onClick={() => setActiveTab("gate")}
          >
            <span>门禁校验 (Gate)</span>
            <Show when={state()?.lastGate}>
              {(gate) => (
                <span
                  class="bdu-tab-count"
                  data-tone={gate().passed ? "success" : "danger"}
                >
                  {gate().passed ? "PASS" : "FAIL"}
                </span>
              )}
            </Show>
          </button>
        </div>

        <div class="bdu-body">
          <Show when={state()?.lastError}>
            {(err) => (
              <div class="bdu-summary" data-tone="danger">
                {err()}
              </div>
            )}
          </Show>

          {/* Tab 1: 编译 & Console */}
          <Show when={activeTab() === "diagnose"}>
            <div class="bdu-toolbar">
              <div class="bdu-segmented" role="group" aria-label="诊断模式">
                <For each={["auto", "dotnet", "editor-log"] as const}>
                  {(mode) => (
                    <button
                      type="button"
                      class="bdu-seg-btn"
                      data-active={diagnoseMode() === mode}
                      onClick={() => setDiagnoseMode(mode)}
                    >
                      {mode}
                    </button>
                  )}
                </For>
              </div>
              <ctx.ui.Button
                variant="contrast"
                size="small"
                icon="console"
                busy={state()?.busyAction === "diagnose"}
                disabled={isBusy()}
                onClick={() =>
                  void viewProps.onDiagnose(viewProps.panelProps.session, diagnoseMode())
                }
              >
                运行诊断
              </ctx.ui.Button>
              <Show when={errorDiagnostics().length > 0}>
                <ctx.ui.Button
                  variant="neutral"
                  size="small"
                  icon="prompt"
                  onClick={sendAllErrorsToAI}
                >
                  全部错误发给 AI ({errorDiagnostics().length})
                </ctx.ui.Button>
              </Show>
            </div>

            <Show
              when={state()?.lastDiagnose}
              fallback={
                <div class="bdu-empty">
                  点击“运行诊断”检查 Unity C# 编译错误（支持 Editor 离线时的 dotnet 诊断）。
                </div>
              }
            >
              {(diag) => (
                <>
                  <div class="bdu-badges">
                    <span
                      class="bdu-badge"
                      data-tone={diag().assetsErrorCount > 0 ? "danger" : "success"}
                    >
                      Assets 错误: {diag().assetsErrorCount}
                    </span>
                    <span
                      class="bdu-badge"
                      data-tone={diag().packagesErrorCount > 0 ? "warning" : undefined}
                    >
                      Packages 错误: {diag().packagesErrorCount}
                    </span>
                    <span
                      class="bdu-badge"
                      data-tone={diag().warningCount > 0 ? "warning" : undefined}
                    >
                      警告: {diag().warningCount}
                    </span>
                    <span class="bdu-badge">
                      临时注入脚本数: {diag().untrackedAssetScripts.length}
                    </span>
                    <span class="bdu-badge">模式: {diag().modeUsed}</span>
                  </div>

                  <div
                    class="bdu-summary"
                    data-tone={diag().hasErrors ? "danger" : "success"}
                  >
                    {diag().summary}
                  </div>

                  <Show
                    when={diag().diagnostics.length > 0}
                    fallback={
                      <div class="bdu-empty">当前没有编译错误或警告条目。</div>
                    }
                  >
                    <div class="bdu-list">
                      <For each={diag().diagnostics}>
                        {(item) => {
                          const isErr = item.severity.toLowerCase() === "error";
                          return (
                            <div class="bdu-card">
                              <div class="bdu-card-head">
                                <div class="bdu-card-meta">
                                  <span
                                    class="bdu-badge"
                                    data-tone={isErr ? "danger" : "warning"}
                                  >
                                    {item.code || item.severity}
                                  </span>
                                  <Show when={item.category}>
                                    <span class="bdu-badge">{item.category}</span>
                                  </Show>
                                </div>
                                <ctx.ui.Button
                                  variant="ghost"
                                  size="small"
                                  icon="prompt"
                                  onClick={() => sendDiagnosticToAI(item)}
                                >
                                  发给 AI 修复
                                </ctx.ui.Button>
                              </div>
                              <div class="bdu-loc">{formatDiagnosticLocation(item)}</div>
                              <div class="bdu-msg">{item.message}</div>
                            </div>
                          );
                        }}
                      </For>
                    </div>
                  </Show>
                </>
              )}
            </Show>
          </Show>

          {/* Tab 2: 测试 */}
          <Show when={activeTab() === "tests"}>
            <div class="bdu-toolbar">
              <div class="bdu-segmented" role="group" aria-label="测试模式">
                <For each={["EditMode", "PlayMode"] as const}>
                  {(mode) => (
                    <button
                      type="button"
                      class="bdu-seg-btn"
                      data-active={testMode() === mode}
                      onClick={() => setTestMode(mode)}
                    >
                      {mode}
                    </button>
                  )}
                </For>
              </div>
              <input
                type="text"
                class="bdu-input"
                placeholder="可选过滤词（如测试类名）"
                value={testFilter()}
                onInput={(event) => setTestFilter(event.currentTarget.value)}
              />
              <ctx.ui.Button
                variant="contrast"
                size="small"
                icon="flask"
                busy={state()?.busyAction === "tests"}
                disabled={isBusy()}
                onClick={() =>
                  void viewProps.onRunTests(
                    viewProps.panelProps.session,
                    testMode(),
                    testFilter(),
                  )
                }
              >
                运行测试
              </ctx.ui.Button>
            </div>

            <Show
              when={state()?.lastTests}
              fallback={
                <div class="bdu-empty">
                  选择 EditMode 或 PlayMode 并点击“运行测试”（需要 Unity Editor 在线）。
                </div>
              }
            >
              {(tests) => (
                <>
                  <div class="bdu-badges">
                    <span class="bdu-badge" data-tone="success">
                      通过: {tests().passed}
                    </span>
                    <span
                      class="bdu-badge"
                      data-tone={tests().failed > 0 ? "danger" : undefined}
                    >
                      失败: {tests().failed}
                    </span>
                    <span class="bdu-badge">跳过: {tests().skipped}</span>
                    <span class="bdu-badge">总计: {tests().total}</span>
                    <Show when={tests().durationSeconds > 0}>
                      <span class="bdu-badge">
                        耗时: {tests().durationSeconds.toFixed(1)}s
                      </span>
                    </Show>
                  </div>

                  <div
                    class="bdu-summary"
                    data-tone={tests().allPassed ? "success" : "danger"}
                  >
                    {tests().message}
                  </div>

                  <Show when={tests().failures.length > 0}>
                    <div class="bdu-list">
                      <For each={tests().failures}>
                        {(failure) => (
                          <div class="bdu-card">
                            <div class="bdu-card-head">
                              <span class="bdu-code">
                                {failure.name || failure.fullName}
                              </span>
                              <ctx.ui.Button
                                variant="ghost"
                                size="small"
                                icon="prompt"
                                onClick={() => sendTestFailureToAI(failure)}
                              >
                                发给 AI 修复
                              </ctx.ui.Button>
                            </div>
                            <Show when={failure.fullName && failure.fullName !== failure.name}>
                              <div class="bdu-loc">{failure.fullName}</div>
                            </Show>
                            <Show when={failure.message}>
                              <div class="bdu-msg">{failure.message}</div>
                            </Show>
                            <Show when={failure.stackTrace}>
                              <pre class="bdu-trace">{failure.stackTrace}</pre>
                            </Show>
                          </div>
                        )}
                      </For>
                    </div>
                  </Show>
                </>
              )}
            </Show>
          </Show>

          {/* Tab 3: 门禁校验 (Gate) */}
          <Show when={activeTab() === "gate"}>
            <div class="bdu-toolbar">
              <ctx.ui.Button
                variant="contrast"
                size="small"
                icon="shield"
                busy={state()?.busyAction === "gate"}
                disabled={isBusy()}
                onClick={() => void viewProps.onRunGate(viewProps.panelProps.session)}
              >
                运行代码变更校验
              </ctx.ui.Button>
              <Show when={state()?.lastGate && !state()?.lastGate?.passed}>
                <ctx.ui.Button
                  variant="neutral"
                  size="small"
                  icon="prompt"
                  onClick={sendGateFailureToAI}
                >
                  发给 AI 修复
                </ctx.ui.Button>
              </Show>
            </div>

            <Show
              when={state()?.lastGate}
              fallback={
                <div class="bdu-empty">
                  运行 <code>workflow.verify-code-change</code> 门禁校验（Unity 离线时自动回退至离线 dotnet 编译校验）。
                </div>
              }
            >
              {(gate) => (
                <>
                  <div class="bdu-badges">
                    <span
                      class="bdu-badge"
                      data-tone={gate().passed ? "success" : "danger"}
                    >
                      {gate().passed ? "门禁通过 (PASS)" : "门禁未通过 (FAIL)"}
                    </span>
                    <Show when={gate().fallbackUsed}>
                      <span class="bdu-badge" data-tone="warning">
                        离线 dotnet 回退
                      </span>
                    </Show>
                    <Show when={gate().failedStage}>
                      {(stage) => (
                        <span class="bdu-badge" data-tone="danger">
                          失败阶段: {stage()}
                        </span>
                      )}
                    </Show>
                  </div>

                  <div
                    class="bdu-summary"
                    data-tone={gate().passed ? "success" : "danger"}
                  >
                    {gate().summary}
                  </div>

                  <Show when={gate().steps.length > 0}>
                    <div class="bdu-list">
                      <For each={gate().steps}>
                        {(step) => (
                          <div class="bdu-step">
                            <div>
                              <div class="bdu-code">{step.step}</div>
                              <Show when={step.detail}>
                                <div class="bdu-msg">{step.detail}</div>
                              </Show>
                            </div>
                            <span
                              class="bdu-badge"
                              data-tone={
                                step.status === "completed"
                                  ? "success"
                                  : step.status === "failed"
                                    ? "danger"
                                    : "warning"
                              }
                            >
                              {step.status}
                            </span>
                          </div>
                        )}
                      </For>
                    </div>
                  </Show>

                  <Show when={gate().consoleErrors.length > 0}>
                    <div class="bdu-list">
                      <For each={gate().consoleErrors}>
                        {(entry) => (
                          <div class="bdu-card">
                            <div class="bdu-loc">
                              {entry.file || "Console"}
                              {entry.line > 0 ? `:${entry.line}` : ""}
                              {entry.errorCode ? ` [${entry.errorCode}]` : ""}
                            </div>
                            <div class="bdu-msg">{entry.message}</div>
                          </div>
                        )}
                      </For>
                    </div>
                  </Show>
                </>
              )}
            </Show>
          </Show>
        </div>
      </Show>
    </div>
  );
}

export default Plugin.define({
  setup(ctx) {
    ctx.add(Style, PANEL_CSS);

    const [states, setStates] = createStore<Record<string, UnityProjectState>>({});
    const loadedDirs = new Set<string>();

    const rpcFor = (session?: MountedSession) =>
      (session?.server.client ?? ctx.client).rpc(UnityRpc);

    const rpcOptions = (session?: MountedSession, signal?: AbortSignal) => ({
      ...(session?.location ? { location: session.location } : {}),
      ...(signal ? { signal } : {}),
    });

    const loadDirectoryState = async (session: MountedSession, signal?: AbortSignal) => {
      const directory = session.directory;
      if (!directory) {
        return;
      }
      try {
        const result = await rpcFor(session).getState(
          { directory },
          rpcOptions(session, signal),
        );
        if (signal?.aborted || ctx.signal.aborted) {
          return;
        }
        if (isUnityProjectState(result)) {
          setStates(directory, result);
        }
      } catch {
        // Server may not have loaded the plugin yet or directory switched; ignore quietly.
      }
    };

    const ensureDirectoryLoaded = (session: MountedSession) => {
      const key = `${session.server.id}\n${session.directory}`;
      if (loadedDirs.has(key)) {
        return;
      }
      loadedDirs.add(key);
      void loadDirectoryState(session, ctx.signal);
    };

    // Reactive sync with current session directory + live statusChanged RPC events.
    createKeyed(
      () => {
        const session = ctx.sessions.current();
        if (!session) {
          return undefined;
        }
        return {
          directory: session.directory,
          serverId: session.server.id,
          session,
        };
      },
      (key) => {
        const ac = new AbortController();
        onCleanup(() => ac.abort());

        void loadDirectoryState(key.session, ac.signal);

        const rpc = rpcFor(key.session);
        const unsubscribe = rpc.events.on(
          "statusChanged",
          (event) => {
            const parsed = parseStatusChangedEvent(event.data);
            if (parsed) {
              setStates(parsed.directory, parsed.state);
            }
          },
          { signal: ac.signal },
        );
        onCleanup(() => unsubscribe());
      },
      {
        equals: (prev, next) =>
          prev.directory === next.directory && prev.serverId === next.serverId,
      },
    );

    const triggerRefresh = async (session: MountedSession) => {
      const directory = session.directory;
      const loadingToast = ctx.toast.show({
        title: "正在刷新 Unity Editor 状态...",
        variant: "loading",
        persistent: true,
      });
      try {
        const result = await rpcFor(session).refreshEditor(
          { directory },
          rpcOptions(session, ctx.signal),
        );
        loadingToast.dismiss();
        if (isUnityProjectState(result)) {
          setStates(directory, result);
          ctx.toast.show({
            title: result.editorConnected ? "Unity Editor 已连接" : "Unity Editor 离线",
            description: result.editorVersion ? `Unity ${result.editorVersion}` : undefined,
            variant: result.editorConnected ? "success" : "default",
          });
        }
      } catch (error) {
        loadingToast.dismiss();
        ctx.toast.show({
          title: "刷新 Unity 状态失败",
          description: error instanceof Error ? error.message : String(error),
          variant: "error",
        });
      }
    };

    const triggerDiagnose = async (session: MountedSession, mode: DiagnoseMode = "dotnet") => {
      const directory = session.directory;
      const loadingToast = ctx.toast.show({
        title: `正在运行编译诊断 (${mode})...`,
        variant: "loading",
        persistent: true,
      });
      try {
        const result = await rpcFor(session).runDiagnose(
          { directory, mode, maxDiagnostics: 100 },
          rpcOptions(session, ctx.signal),
        );
        loadingToast.dismiss();
        if (isUnityProjectState(result)) {
          setStates(directory, result);
          const diag = result.lastDiagnose;
          const errorCount = diag?.errorCount ?? 0;
          ctx.toast.show({
            title:
              errorCount > 0
                ? `编译诊断发现 ${errorCount} 个错误`
                : "编译诊断通过（0 错误）",
            description: diag?.summary,
            variant: errorCount > 0 ? "error" : "success",
            actions: [
              {
                label: "查看面板",
                run: () => ctx.layout.open(`${ctx.id}:unity`, session),
              },
            ],
          });
        }
      } catch (error) {
        loadingToast.dismiss();
        ctx.toast.show({
          title: "编译诊断失败",
          description: error instanceof Error ? error.message : String(error),
          variant: "error",
        });
      }
    };

    const triggerTests = async (
      session: MountedSession,
      testMode: UnityTestMode = "EditMode",
      filter = "",
    ) => {
      const directory = session.directory;
      const loadingToast = ctx.toast.show({
        title: `正在运行 Unity ${testMode} 测试...`,
        variant: "loading",
        persistent: true,
      });
      try {
        const trimmedFilter = filter.trim();
        const result = await rpcFor(session).runTests(
          {
            directory,
            testMode,
            ...(trimmedFilter ? { filter: trimmedFilter } : {}),
          },
          rpcOptions(session, ctx.signal),
        );
        loadingToast.dismiss();
        if (isUnityProjectState(result)) {
          setStates(directory, result);
          const tests = result.lastTests;
          ctx.toast.show({
            title: tests?.allPassed
              ? `Unity ${testMode} 测试通过 (${tests.passed}/${tests.total})`
              : `Unity ${testMode} 测试未通过`,
            description: tests?.message,
            variant: tests?.allPassed ? "success" : "error",
            actions: [
              {
                label: "查看详情",
                run: () => ctx.layout.open(`${ctx.id}:unity`, session),
              },
            ],
          });
        }
      } catch (error) {
        loadingToast.dismiss();
        ctx.toast.show({
          title: "运行 Unity 测试失败",
          description: error instanceof Error ? error.message : String(error),
          variant: "error",
        });
      }
    };

    const triggerGate = async (session: MountedSession) => {
      const directory = session.directory;
      const loadingToast = ctx.toast.show({
        title: "正在运行门禁校验 (Gate)...",
        variant: "loading",
        persistent: true,
      });
      try {
        const result = await rpcFor(session).runGate(
          { directory },
          rpcOptions(session, ctx.signal),
        );
        loadingToast.dismiss();
        if (isUnityProjectState(result)) {
          setStates(directory, result);
          const gate = result.lastGate;
          ctx.toast.show({
            title: gate?.passed ? "代码变更门禁校验通过" : "代码变更门禁校验未通过",
            description: gate?.summary,
            variant: gate?.passed ? "success" : "error",
            actions: [
              {
                label: "查看详情",
                run: () => ctx.layout.open(`${ctx.id}:unity`, session),
              },
            ],
          });
        }
      } catch (error) {
        loadingToast.dismiss();
        ctx.toast.show({
          title: "门禁校验失败",
          description: error instanceof Error ? error.message : String(error),
          variant: "error",
        });
      }
    };

    // 1. ComposerPill: only renders when the current session directory is a Unity project.
    ctx.add(ComposerPill, {
      id: "unity-status",
      show(input) {
        const session = input.session;
        ensureDirectoryLoaded(session);
        const state = states[session.directory];
        if (!state || !state.isUnityProject) {
          return undefined;
        }
        const { label, tone } = computePillPresentation(state);
        return {
          label,
          icon: "cube",
          tone,
          title: "BDTool Unity 工程状态",
          rows: [
            {
              id: "open-panel",
              label: "打开 BDTool Unity 面板",
              icon: "sidebar",
              run: () => ctx.layout.open(`${ctx.id}:unity`, session),
            },
            {
              id: "diagnose-dotnet",
              label: "离线编译诊断 (dotnet)",
              icon: "console",
              detail: state.lastDiagnose ? `${state.lastDiagnose.errorCount} 错` : undefined,
              run: () => void triggerDiagnose(session, "dotnet"),
            },
            {
              id: "run-editmode-tests",
              label: "运行 EditMode 测试",
              icon: "flask",
              detail: state.lastTests
                ? `${state.lastTests.passed}/${state.lastTests.total}`
                : undefined,
              run: () => void triggerTests(session, "EditMode"),
            },
            {
              id: "run-gate",
              label: "运行门禁校验 (Gate)",
              icon: "shield",
              detail: state.lastGate ? (state.lastGate.passed ? "通过" : "未通过") : undefined,
              run: () => void triggerGate(session),
            },
            {
              id: "refresh-editor",
              label: "刷新 Unity Editor 连接",
              icon: "refresh",
              detail: state.editorConnected ? "在线" : "离线",
              run: () => void triggerRefresh(session),
            },
          ],
        };
      },
    });

    // 2. Side Panel: BDTool Unity Workbench.
    const unityTab: PanelTab = {
      id: "unity",
      title: "BDTool Unity",
      closable: "hover",
    };

    ctx.add(Panel, {
      id: "unity",
      region: "side",
      width: 440,
      list(input) {
        return input.open.includes("unity") ? [unityTab] : [];
      },
      render(props) {
        ensureDirectoryLoaded(props.session);
        return (
          <UnityWorkbenchPanelView
            ctx={ctx}
            panelProps={props}
            getState={(directory) => states[directory]}
            onRefresh={triggerRefresh}
            onDiagnose={triggerDiagnose}
            onRunTests={triggerTests}
            onRunGate={triggerGate}
          />
        );
      },
    });

    // 3. Palette & /unity Slash Command.
    ctx.add(Command, {
      id: "open-panel",
      title: "打开 BDTool Unity 面板",
      description: "查看 Unity 编译诊断、测试与代码变更门禁",
      keywords: "unity bdtool compile diagnose test gate",
      group: "Unity",
      section: "session",
      slash: {
        name: "unity",
      },
      run() {
        const session = ctx.sessions.current();
        if (!session) {
          ctx.toast.show({
            title: "请先打开一个会话再启动 BDTool Unity 面板",
            variant: "default",
          });
          return;
        }
        ctx.layout.open(`${ctx.id}:unity`, session);
      },
    });
  },
});
