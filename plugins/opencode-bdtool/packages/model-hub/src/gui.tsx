import { For, Show, createMemo, createSignal, onCleanup, onMount } from "solid-js";
import { Command, Plugin, SettingsPage, Style, usePlugin } from "@opencode/plugin/gui";
import css from "./gui.css?inline";
import { ModelHubRpc } from "./rpc.js";
import {
  isValidProviderId,
  normalizeBaseURL,
  PLUGIN_ID,
  type DiscoveredModel,
  type FetchModelsResult,
  type KeyHealthSummary,
  type ModelHubKeyStrategy,
  type ModelHubListResult,
  type ModelHubModelEntry,
  type ModelHubProtocol,
  type ModelHubProviderDto,
  type ModelHubProviderInput,
  type TestConnectionResult,
} from "./types.js";

interface KeyDraft {
  id: string;
  label: string;
  apiKey: string;
  maskedKey: string;
  hasKey: boolean;
  keepExisting: boolean;
  enabled: boolean;
  health?: KeyHealthSummary;
}

interface HeaderDraft {
  id: string;
  key: string;
  value: string;
}

interface ProviderDraft {
  isNew: boolean;
  id: string;
  name: string;
  enabled: boolean;
  protocol: ModelHubProtocol;
  baseURL: string;
  keyStrategy: ModelHubKeyStrategy;
  keys: KeyDraft[];
  headers: HeaderDraft[];
  models: ModelHubModelEntry[];
}

const PROTOCOL_OPTIONS: readonly { value: ModelHubProtocol; label: string }[] = [
  { value: "openai-compatible", label: "OpenAI Compatible（中转 / 聚合）" },
  { value: "openai", label: "OpenAI 官方" },
  { value: "anthropic", label: "Anthropic (Claude)" },
  { value: "google", label: "Google (Gemini)" },
];

const STRATEGY_OPTIONS: readonly { value: ModelHubKeyStrategy; label: string }[] = [
  { value: "failover", label: "故障转移（优先主 Key，异常自动切备用）" },
  { value: "round-robin", label: "轮询负载均衡（Round-Robin）" },
];

const PROTOCOL_PLACEHOLDERS: Readonly<Record<ModelHubProtocol, string>> = {
  "openai-compatible": "https://api.example.com/v1",
  openai: "https://api.openai.com/v1",
  anthropic: "https://api.anthropic.com",
  google: "https://generativelanguage.googleapis.com",
};

function createKeyId(): string {
  return `key-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 6)}`;
}

function createEmptyDraft(): ProviderDraft {
  return {
    isNew: true,
    id: "",
    name: "",
    enabled: true,
    protocol: "openai-compatible",
    baseURL: "",
    keyStrategy: "failover",
    keys: [
      {
        id: createKeyId(),
        label: "主 Key",
        apiKey: "",
        maskedKey: "",
        hasKey: false,
        keepExisting: false,
        enabled: true,
      },
    ],
    headers: [],
    models: [],
  };
}

function draftFromDto(dto: ModelHubProviderDto): ProviderDraft {
  const healthMap = new Map(dto.keyHealth.map((h) => [h.keyId, h]));
  return {
    isNew: false,
    id: dto.id,
    name: dto.name,
    enabled: dto.enabled,
    protocol: dto.protocol,
    baseURL: dto.baseURL,
    keyStrategy: dto.keyStrategy,
    keys: dto.keys.map((k) => ({
      id: k.id,
      label: k.label,
      apiKey: "",
      maskedKey: k.maskedKey,
      hasKey: k.hasKey,
      keepExisting: k.hasKey,
      enabled: k.enabled,
      health: k.health ?? healthMap.get(k.id),
    })),
    headers: Object.entries(dto.headers ?? {}).map(([key, value], idx) => ({
      id: `hdr-${idx}-${key}`,
      key,
      value,
    })),
    models: dto.models.map((m) => ({ ...m })),
  };
}

function draftHeadersToRecord(headers: readonly HeaderDraft[]): Record<string, string> | undefined {
  const out: Record<string, string> = {};
  for (const h of headers) {
    const k = h.key.trim();
    if (!k) continue;
    out[k] = h.value;
  }
  return Object.keys(out).length > 0 ? out : undefined;
}

function formatCooldownText(health?: KeyHealthSummary): string {
  if (!health) return "就绪";
  if (health.status === "disabled") return "已停用";
  if (health.status === "cooldown") {
    const sec = Math.max(1, Math.ceil((health.cooldownRemainingMs ?? 0) / 1000));
    const statusText = health.lastStatus ? `HTTP ${health.lastStatus}` : "异常";
    return `冷却中 ${sec}s (${statusText})`;
  }
  return "可用";
}

function ModelHubSettingsView() {
  const ctx = usePlugin();

  const [providers, setProviders] = createSignal<ModelHubProviderDto[]>([]);
  const [configPath, setConfigPath] = createSignal("");
  const [loading, setLoading] = createSignal(true);
  const [loadError, setLoadError] = createSignal<string | undefined>(undefined);
  const [testingProviderId, setTestingProviderId] = createSignal<string | undefined>(undefined);

  const [draft, setDraft] = createSignal<ProviderDraft | undefined>(undefined);
  const [saving, setSaving] = createSignal(false);
  const [fetchingModels, setFetchingModels] = createSignal(false);
  const [testingDraft, setTestingDraft] = createSignal(false);
  const [modelSearch, setModelSearch] = createSignal("");
  const [customModelId, setCustomModelId] = createSignal("");
  const [customModelName, setCustomModelName] = createSignal("");
  const [customReasoning, setCustomReasoning] = createSignal(false);
  const [validationError, setValidationError] = createSignal<string | undefined>(undefined);

  const callRpc = () => ctx.client.rpc(ModelHubRpc);

  const refresh = async (silent = false) => {
    if (!silent) setLoading(true);
    setLoadError(undefined);
    try {
      const result = (await callRpc().list({}, { signal: ctx.signal })) as ModelHubListResult;
      if (ctx.signal.aborted) return;
      setProviders(result.providers ?? []);
      setConfigPath(result.configPath ?? "");
    } catch (error) {
      if (ctx.signal.aborted) return;
      const message = error instanceof Error ? error.message : String(error);
      setLoadError(`无法读取模型池配置：${message}`);
    } finally {
      if (!ctx.signal.aborted) setLoading(false);
    }
  };

  onMount(() => {
    void refresh();
    let unsubscribe: (() => void) | undefined;
    try {
      unsubscribe = callRpc().events.on(
        "updated",
        () => {
          void refresh(true);
        },
        { signal: ctx.signal },
      );
    } catch {
      // Server may not be connected yet; manual refresh remains available.
    }
    onCleanup(() => {
      unsubscribe?.();
    });
  });

  const updateDraft = (updater: (prev: ProviderDraft) => ProviderDraft) => {
    setDraft((prev) => (prev ? updater(prev) : prev));
    setValidationError(undefined);
  };

  const openNewProvider = () => {
    setDraft(createEmptyDraft());
    setModelSearch("");
    setCustomModelId("");
    setCustomModelName("");
    setCustomReasoning(false);
    setValidationError(undefined);
  };

  const openEditProvider = (dto: ModelHubProviderDto) => {
    setDraft(draftFromDto(dto));
    setModelSearch("");
    setCustomModelId("");
    setCustomModelName("");
    setCustomReasoning(false);
    setValidationError(undefined);
  };

  const handleToggleProvider = async (dto: ModelHubProviderDto, enabled: boolean) => {
    try {
      await callRpc().toggleProvider({ id: dto.id, enabled }, { signal: ctx.signal });
      ctx.toast.show({
        title: enabled ? `已启用 ${dto.name}` : `已停用 ${dto.name}`,
        description: "模型列表已热更新",
        variant: "success",
      });
      await refresh(true);
    } catch (error) {
      ctx.toast.show({
        title: "切换提供商状态失败",
        description: error instanceof Error ? error.message : String(error),
        variant: "error",
      });
    }
  };

  const handleDeleteProvider = async (dto: ModelHubProviderDto) => {
    const confirmed = await ctx.dialogs.confirm({
      title: `删除提供商「${dto.name}」？`,
      description: `将移除提供商 ${dto.id} 及其所有 API Key 和模型配置，并立即从模型选择器生效。`,
      confirm: "确认删除",
      cancel: "取消",
      danger: true,
    });
    if (!confirmed) return;

    try {
      await callRpc().deleteProvider({ id: dto.id }, { signal: ctx.signal });
      if (draft()?.id === dto.id) {
        setDraft(undefined);
      }
      ctx.toast.show({
        title: `已删除 ${dto.name}`,
        description: "配置已保存并热生效",
        variant: "success",
      });
      await refresh(true);
    } catch (error) {
      ctx.toast.show({
        title: "删除失败",
        description: error instanceof Error ? error.message : String(error),
        variant: "error",
      });
    }
  };

  const handleTestProvider = async (dto: ModelHubProviderDto) => {
    setTestingProviderId(dto.id);
    try {
      const result = (await callRpc().testConnection(
        {
          protocol: dto.protocol,
          baseURL: dto.baseURL,
          providerId: dto.id,
          ...(dto.headers ? { headers: dto.headers } : {}),
        },
        { signal: ctx.signal },
      )) as TestConnectionResult;

      ctx.toast.show({
        title: result.ok ? `${dto.name} 连接正常` : `${dto.name} 连接失败`,
        description: `${result.message}${result.status ? ` (HTTP ${result.status})` : ""}`,
        variant: result.ok ? "success" : "error",
      });
    } catch (error) {
      ctx.toast.show({
        title: `${dto.name} 测试异常`,
        description: error instanceof Error ? error.message : String(error),
        variant: "error",
      });
    } finally {
      setTestingProviderId(undefined);
    }
  };

  const getFirstRawApiKeyFromDraft = (d: ProviderDraft): string | undefined => {
    const enabledRaw = d.keys.find((k) => k.enabled && k.apiKey.trim().length > 0)?.apiKey.trim();
    if (enabledRaw) return enabledRaw;
    return d.keys.find((k) => k.apiKey.trim().length > 0)?.apiKey.trim();
  };

  const handleTestDraft = async () => {
    const current = draft();
    if (!current) return;
    const baseURL = normalizeBaseURL(current.baseURL);
    if (!baseURL) {
      setValidationError("请先填写 Base URL 再测试连接。");
      return;
    }

    setTestingDraft(true);
    try {
      const rawKey = getFirstRawApiKeyFromDraft(current);
      const headers = draftHeadersToRecord(current.headers);
      const result = (await callRpc().testConnection(
        {
          protocol: current.protocol,
          baseURL,
          ...(rawKey ? { apiKey: rawKey } : {}),
          ...(!current.isNew && current.id ? { providerId: current.id } : {}),
          ...(headers ? { headers } : {}),
        },
        { signal: ctx.signal },
      )) as TestConnectionResult;

      ctx.toast.show({
        title: result.ok ? "连接测试通过" : "连接测试失败",
        description: `${result.message}${result.status ? ` · HTTP ${result.status}` : ""}`,
        variant: result.ok ? "success" : "error",
      });
    } catch (error) {
      ctx.toast.show({
        title: "测试连接失败",
        description: error instanceof Error ? error.message : String(error),
        variant: "error",
      });
    } finally {
      setTestingDraft(false);
    }
  };

  const handleFetchModels = async () => {
    const current = draft();
    if (!current) return;
    const baseURL = normalizeBaseURL(current.baseURL);
    if (!baseURL) {
      setValidationError("请先填写 Base URL 再拉取模型列表。");
      return;
    }

    setFetchingModels(true);
    try {
      const rawKey = getFirstRawApiKeyFromDraft(current);
      const headers = draftHeadersToRecord(current.headers);
      const result = (await callRpc().fetchModels(
        {
          protocol: current.protocol,
          baseURL,
          ...(rawKey ? { apiKey: rawKey } : {}),
          ...(!current.isNew && current.id ? { providerId: current.id } : {}),
          ...(headers ? { headers } : {}),
        },
        { signal: ctx.signal },
      )) as FetchModelsResult;

      const discovered: DiscoveredModel[] = result.models ?? [];
      updateDraft((prev) => {
        const existingById = new Map(prev.models.map((m) => [m.id, m]));
        const merged: ModelHubModelEntry[] = [...prev.models];
        let added = 0;

        for (const item of discovered) {
          if (existingById.has(item.id)) continue;
          merged.push({
            id: item.id,
            name: item.name || item.id,
            enabled: prev.models.length === 0 && added < 5,
          });
          added += 1;
        }

        return { ...prev, models: merged };
      });

      ctx.toast.show({
        title: `已拉取 ${discovered.length} 个远程模型`,
        description: `耗时 ${result.latencyMs}ms，请在下方勾选要启用的模型`,
        variant: "success",
      });
    } catch (error) {
      ctx.toast.show({
        title: "拉取模型列表失败",
        description: error instanceof Error ? error.message : String(error),
        variant: "error",
      });
    } finally {
      setFetchingModels(false);
    }
  };

  const handleAddCustomModel = () => {
    const id = customModelId().trim();
    if (!id) return;
    const name = customModelName().trim() || id;
    const reasoning = customReasoning();

    updateDraft((prev) => {
      if (prev.models.some((m) => m.id === id)) {
        return {
          ...prev,
          models: prev.models.map((m) => (m.id === id ? { ...m, name, enabled: true, reasoning } : m)),
        };
      }
      return {
        ...prev,
        models: [{ id, name, enabled: true, ...(reasoning ? { reasoning: true } : {}) }, ...prev.models],
      };
    });

    setCustomModelId("");
    setCustomModelName("");
    setCustomReasoning(false);
  };

  const handleSaveDraft = async () => {
    const current = draft();
    if (!current) return;

    const id = current.id.trim();
    if (!isValidProviderId(id)) {
      setValidationError("提供商 ID 仅支持小写字母、数字、连字符和下划线，且须以字母或数字开头（如 my-relay）。");
      return;
    }

    const baseURL = normalizeBaseURL(current.baseURL);
    if (!baseURL) {
      setValidationError("请填写有效的 Base URL。");
      return;
    }

    const validKeys = current.keys.filter(
      (k) => k.apiKey.trim().length > 0 || (k.keepExisting && k.hasKey),
    );
    if (validKeys.length === 0) {
      setValidationError("请至少配置一个有效的 API Key。");
      return;
    }

    const headers = draftHeadersToRecord(current.headers);
    const payload: ModelHubProviderInput = {
      id,
      name: current.name.trim() || id,
      enabled: current.enabled,
      protocol: current.protocol,
      baseURL,
      keyStrategy: current.keyStrategy,
      ...(headers ? { headers } : {}),
      keys: validKeys.map((k, idx) => ({
        id: k.id.trim() || `key-${idx + 1}`,
        label: k.label.trim() || `Key ${idx + 1}`,
        ...(k.apiKey.trim() ? { apiKey: k.apiKey.trim(), keepExisting: false } : { keepExisting: true }),
        enabled: k.enabled,
      })),
      models: current.models.map((m) => ({ ...m })),
    };

    setSaving(true);
    try {
      await callRpc().upsertProvider(payload, { signal: ctx.signal });
      ctx.toast.show({
        title: `已保存「${payload.name}」并热生效`,
        description: `共 ${payload.keys.length} 个 Key，${payload.models.filter((m) => m.enabled).length} 个模型已立即可用`,
        variant: "success",
      });
      setDraft(undefined);
      await refresh(true);
    } catch (error) {
      const msg = error instanceof Error ? error.message : String(error);
      setValidationError(msg);
      ctx.toast.show({
        title: "保存失败",
        description: msg,
        variant: "error",
      });
    } finally {
      setSaving(false);
    }
  };

  const filteredModels = createMemo(() => {
    const current = draft();
    if (!current) return [];
    const q = modelSearch().trim().toLowerCase();
    if (!q) return current.models;
    return current.models.filter(
      (m) => m.id.toLowerCase().includes(q) || m.name.toLowerCase().includes(q),
    );
  });

  const enabledModelCount = createMemo(() => {
    const current = draft();
    if (!current) return 0;
    return current.models.filter((m) => m.enabled).length;
  });

  return (
    <ctx.ui.SettingsLayout
      title="多 Key 模型池"
      description="统一管理自定义中转站与多 API Key 轮询 / 故障转移，保存后立即热生效，无需重启 OpenCode。"
      actions={
        <div class="mh-header-actions">
          <ctx.ui.Button
            icon="refresh"
            size="small"
            busy={loading()}
            onClick={() => void refresh()}
          >
            刷新
          </ctx.ui.Button>
          <ctx.ui.Button
            variant="contrast"
            icon="plus"
            size="small"
            onClick={openNewProvider}
          >
            新建提供商
          </ctx.ui.Button>
        </div>
      }
    >
      <Show when={loadError()}>
        {(err) => (
          <ctx.ui.SettingsSection>
            <div class="mh-empty">
              <div class="mh-error-text">{err()}</div>
              <ctx.ui.Button size="small" onClick={() => void refresh()}>
                重试加载
              </ctx.ui.Button>
            </div>
          </ctx.ui.SettingsSection>
        )}
      </Show>

      <Show when={draft()}>
        {(currentDraft) => (
          <>
            <ctx.ui.SettingsSection
              title={currentDraft().isNew ? "新建提供商" : `编辑提供商：${currentDraft().name || currentDraft().id}`}
              footer={
                <Show when={validationError()}>
                  {(msg) => <div class="mh-error-text">{msg()}</div>}
                </Show>
              }
            >
              <ctx.ui.SettingsRow
                id="bdtool-model-hub-editor"
                title="提供商 ID"
                description="唯一标识（小写字母、数字、- 或 _），模型将显示为 provider/model"
              >
                <ctx.ui.TextInput
                  label="提供商 ID"
                  class="mh-field-medium"
                  value={currentDraft().id}
                  disabled={!currentDraft().isNew}
                  placeholder="my-relay"
                  onInput={(value) => updateDraft((p) => ({ ...p, id: value.toLowerCase() }))}
                />
              </ctx.ui.SettingsRow>

              <ctx.ui.SettingsRow title="显示名称" description="在模型选择器中展示的友好名称">
                <ctx.ui.TextInput
                  label="显示名称"
                  class="mh-field-medium"
                  value={currentDraft().name}
                  placeholder="我的中转模型池"
                  onInput={(value) => updateDraft((p) => ({ ...p, name: value }))}
                />
              </ctx.ui.SettingsRow>

              <ctx.ui.SettingsRow title="协议类型" description="决定请求路径、鉴权头与底层 OpenCode 驱动">
                <ctx.ui.Select
                  label="协议类型"
                  class="mh-field-wide"
                  options={PROTOCOL_OPTIONS}
                  value={currentDraft().protocol}
                  onChange={(protocol) => updateDraft((p) => ({ ...p, protocol }))}
                />
              </ctx.ui.SettingsRow>

              <ctx.ui.SettingsRow title="Base URL" description="API 根地址，例如 https://api.example.com/v1">
                <ctx.ui.TextInput
                  label="Base URL"
                  type="url"
                  class="mh-field-wide"
                  value={currentDraft().baseURL}
                  placeholder={PROTOCOL_PLACEHOLDERS[currentDraft().protocol]}
                  onInput={(baseURL) => updateDraft((p) => ({ ...p, baseURL }))}
                />
              </ctx.ui.SettingsRow>

              <ctx.ui.SettingsRow
                title="多 Key 调度策略"
                description="遇到 401/403/429/5xx 时自动冷却异常 Key 并快速切换至健康 Key"
              >
                <ctx.ui.Select
                  label="多 Key 调度策略"
                  class="mh-field-wide"
                  options={STRATEGY_OPTIONS}
                  value={currentDraft().keyStrategy}
                  onChange={(keyStrategy) => updateDraft((p) => ({ ...p, keyStrategy }))}
                />
              </ctx.ui.SettingsRow>

              <ctx.ui.SettingsRow title="启用提供商" description="关闭后将从模型选择器移除，但保留配置">
                <ctx.ui.Switch
                  label="启用提供商"
                  hideLabel
                  checked={currentDraft().enabled}
                  onChange={(enabled) => updateDraft((p) => ({ ...p, enabled }))}
                />
              </ctx.ui.SettingsRow>
            </ctx.ui.SettingsSection>

            <ctx.ui.SettingsSection
              title={`API Key 池 (${currentDraft().keys.length})`}
              footer={
                <div class="mh-footer-note">
                  <ctx.ui.Icon name="key" size="small" />
                  <span>已保存的 Key 默认脱敏显示；留空则保留原 Key，输入新值即可替换。</span>
                </div>
              }
            >
              <div class="mh-toolbar">
                <span class="mh-meta-line">
                  支持添加多个 API Key，配合故障转移或轮询提升并发与稳定性
                </span>
                <ctx.ui.Button
                  size="small"
                  icon="plus"
                  onClick={() =>
                    updateDraft((p) => ({
                      ...p,
                      keys: [
                        ...p.keys,
                        {
                          id: createKeyId(),
                          label: `Key ${p.keys.length + 1}`,
                          apiKey: "",
                          maskedKey: "",
                          hasKey: false,
                          keepExisting: false,
                          enabled: true,
                        },
                      ],
                    }))
                  }
                >
                  添加 Key
                </ctx.ui.Button>
              </div>

              <For each={currentDraft().keys}>
                {(keyItem, idx) => {
                  const status = () => keyItem.health?.status;
                  const badgeClass = () =>
                    status() === "cooldown"
                      ? "mh-badge mh-badge-warn"
                      : keyItem.enabled
                        ? "mh-badge mh-badge-ok"
                        : "mh-badge mh-badge-muted";

                  return (
                    <div class="mh-key-row">
                      <div class="mh-key-top">
                        <ctx.ui.TextInput
                          label={`Key 备注 #${idx() + 1}`}
                          class="mh-field-medium"
                          value={keyItem.label}
                          placeholder={`Key ${idx() + 1}`}
                          onInput={(label) =>
                            updateDraft((p) => ({
                              ...p,
                              keys: p.keys.map((k) => (k.id === keyItem.id ? { ...k, label } : k)),
                            }))
                          }
                        />
                        <span class={badgeClass()}>{formatCooldownText(keyItem.health)}</span>
                        <Show when={keyItem.hasKey && keyItem.maskedKey}>
                          <span class="mh-badge mh-mono">{keyItem.maskedKey}</span>
                        </Show>
                        <ctx.ui.Switch
                          label={`启用 ${keyItem.label || keyItem.id}`}
                          checked={keyItem.enabled}
                          onChange={(enabled) =>
                            updateDraft((p) => ({
                              ...p,
                              keys: p.keys.map((k) => (k.id === keyItem.id ? { ...k, enabled } : k)),
                            }))
                          }
                        />
                        <ctx.ui.Button
                          variant="danger"
                          size="small"
                          icon="trash"
                          disabled={currentDraft().keys.length <= 1}
                          onClick={() =>
                            updateDraft((p) => ({
                              ...p,
                              keys: p.keys.filter((k) => k.id !== keyItem.id),
                            }))
                          }
                        >
                          移除
                        </ctx.ui.Button>
                      </div>
                      <div class="mh-key-bottom">
                        <ctx.ui.TextInput
                          label={`API Key #${idx() + 1}`}
                          type="password"
                          class="mh-key-input"
                          value={keyItem.apiKey}
                          placeholder={
                            keyItem.hasKey && keyItem.keepExisting
                              ? `已保存 (${keyItem.maskedKey})，留空保持不变，输入新值可覆盖`
                              : "输入 API Key，例如 sk-..."
                          }
                          onInput={(apiKey) =>
                            updateDraft((p) => ({
                              ...p,
                              keys: p.keys.map((k) =>
                                k.id === keyItem.id
                                  ? {
                                      ...k,
                                      apiKey,
                                      keepExisting: apiKey.trim().length === 0 && k.hasKey,
                                    }
                                  : k,
                              ),
                            }))
                          }
                        />
                      </div>
                    </div>
                  );
                }}
              </For>
            </ctx.ui.SettingsSection>

            <ctx.ui.SettingsSection title={`自定义请求头 (${currentDraft().headers.length})`}>
              <div class="mh-toolbar">
                <span class="mh-meta-line">可选：为网关或中转站附加自定义 HTTP Header</span>
                <ctx.ui.Button
                  size="small"
                  icon="plus"
                  onClick={() =>
                    updateDraft((p) => ({
                      ...p,
                      headers: [
                        ...p.headers,
                        { id: `hdr-${Date.now().toString(36)}`, key: "", value: "" },
                      ],
                    }))
                  }
                >
                  添加 Header
                </ctx.ui.Button>
              </div>

              <For each={currentDraft().headers}>
                {(hdr) => (
                  <div class="mh-key-row">
                    <div class="mh-key-top">
                      <ctx.ui.TextInput
                        label="Header 名称"
                        class="mh-field-medium"
                        value={hdr.key}
                        placeholder="X-Custom-Header"
                        onInput={(key) =>
                          updateDraft((p) => ({
                            ...p,
                            headers: p.headers.map((h) => (h.id === hdr.id ? { ...h, key } : h)),
                          }))
                        }
                      />
                      <ctx.ui.TextInput
                        label="Header 值"
                        class="mh-key-input"
                        value={hdr.value}
                        placeholder="Header Value"
                        onInput={(value) =>
                          updateDraft((p) => ({
                            ...p,
                            headers: p.headers.map((h) => (h.id === hdr.id ? { ...h, value } : h)),
                          }))
                        }
                      />
                      <ctx.ui.Button
                        variant="ghost-muted"
                        size="small"
                        icon="trash"
                        onClick={() =>
                          updateDraft((p) => ({
                            ...p,
                            headers: p.headers.filter((h) => h.id !== hdr.id),
                          }))
                        }
                      >
                        删除
                      </ctx.ui.Button>
                    </div>
                  </div>
                )}
              </For>
            </ctx.ui.SettingsSection>

            <ctx.ui.SettingsSection
              title={`模型管理（已启用 ${enabledModelCount()} / 共 ${currentDraft().models.length}）`}
            >
              <div class="mh-toolbar">
                <div class="mh-toolbar-group">
                  <ctx.ui.Button
                    size="small"
                    icon="download"
                    busy={fetchingModels()}
                    onClick={() => void handleFetchModels()}
                  >
                    拉取模型列表
                  </ctx.ui.Button>
                  <ctx.ui.Button
                    size="small"
                    variant="ghost"
                    disabled={filteredModels().length === 0}
                    onClick={() => {
                      const visibleIds = new Set(filteredModels().map((m) => m.id));
                      updateDraft((p) => ({
                        ...p,
                        models: p.models.map((m) => (visibleIds.has(m.id) ? { ...m, enabled: true } : m)),
                      }));
                    }}
                  >
                    全部启用
                  </ctx.ui.Button>
                  <ctx.ui.Button
                    size="small"
                    variant="ghost"
                    disabled={filteredModels().length === 0}
                    onClick={() => {
                      const visibleIds = new Set(filteredModels().map((m) => m.id));
                      updateDraft((p) => ({
                        ...p,
                        models: p.models.map((m) => (visibleIds.has(m.id) ? { ...m, enabled: false } : m)),
                      }));
                    }}
                  >
                    全部停用
                  </ctx.ui.Button>
                </div>

                <ctx.ui.TextInput
                  label="筛选模型"
                  type="search"
                  class="mh-field-medium"
                  value={modelSearch()}
                  placeholder="搜索模型 ID 或名称..."
                  onInput={setModelSearch}
                />
              </div>

              <Show
                when={filteredModels().length > 0}
                fallback={
                  <div class="mh-empty">
                    <span>
                      {currentDraft().models.length === 0
                        ? "尚未添加模型。可点击上方「拉取模型列表」自动发现，或在下方手动添加自定义模型 ID。"
                        : "没有匹配的模型。"}
                    </span>
                  </div>
                }
              >
                <div class="mh-model-list">
                  <For each={filteredModels()}>
                    {(model) => (
                      <div class="mh-model-item">
                        <div class="mh-model-info">
                          <div class="mh-title-line">
                            <span class="mh-model-name">{model.name}</span>
                            <Show when={model.reasoning}>
                              <span class="mh-badge">推理</span>
                            </Show>
                          </div>
                          <span class="mh-model-id mh-mono">{model.id}</span>
                        </div>
                        <div class="mh-model-controls">
                          <ctx.ui.Switch
                            label={`启用模型 ${model.id}`}
                            hideLabel
                            checked={model.enabled}
                            onChange={(enabled) =>
                              updateDraft((p) => ({
                                ...p,
                                models: p.models.map((m) =>
                                  m.id === model.id ? { ...m, enabled } : m,
                                ),
                              }))
                            }
                          />
                          <ctx.ui.IconButton
                            icon="trash"
                            size="small"
                            label={`移除模型 ${model.id}`}
                            onClick={() =>
                              updateDraft((p) => ({
                                ...p,
                                models: p.models.filter((m) => m.id !== model.id),
                              }))
                            }
                          />
                        </div>
                      </div>
                    )}
                  </For>
                </div>
              </Show>

              <div class="mh-custom-model-bar">
                <ctx.ui.TextInput
                  label="自定义模型 ID"
                  class="mh-field-medium"
                  value={customModelId()}
                  placeholder="输入自定义模型 ID，如 gpt-4.1"
                  onInput={setCustomModelId}
                  onSubmit={handleAddCustomModel}
                />
                <ctx.ui.TextInput
                  label="模型显示名称"
                  class="mh-field-medium"
                  value={customModelName()}
                  placeholder="显示名称（可选）"
                  onInput={setCustomModelName}
                  onSubmit={handleAddCustomModel}
                />
                <ctx.ui.Switch
                  label="推理模型"
                  checked={customReasoning()}
                  onChange={setCustomReasoning}
                />
                <ctx.ui.Button
                  size="small"
                  icon="plus"
                  disabled={!customModelId().trim()}
                  onClick={handleAddCustomModel}
                >
                  添加自定义模型 ID
                </ctx.ui.Button>
              </div>
            </ctx.ui.SettingsSection>

            <div class="mh-editor-footer">
              <ctx.ui.Button
                icon="speed-test"
                busy={testingDraft()}
                onClick={() => void handleTestDraft()}
              >
                测试连接
              </ctx.ui.Button>
              <div class="mh-row-actions">
                <ctx.ui.Button variant="ghost" onClick={() => setDraft(undefined)}>
                  取消
                </ctx.ui.Button>
                <ctx.ui.Button
                  variant="contrast"
                  icon="check"
                  busy={saving()}
                  onClick={() => void handleSaveDraft()}
                >
                  保存并热生效
                </ctx.ui.Button>
              </div>
            </div>
          </>
        )}
      </Show>

      <ctx.ui.SettingsSection
        title={`已配置提供商 (${providers().length})`}
        footer={
          <Show when={configPath()}>
            {(pathText) => (
              <div class="mh-footer-note">
                <ctx.ui.Icon name="file-document" size="small" />
                <span>配置文件：</span>
                <span class="mh-mono">{pathText()}</span>
              </div>
            )}
          </Show>
        }
      >
        <Show
          when={providers().length > 0}
          fallback={
            <div class="mh-empty">
              <span>{loading() ? "正在加载模型池配置..." : "暂无自定义提供商。点击「新建提供商」添加多 Key 模型池。"}</span>
              <Show when={!loading() && !draft()}>
                <ctx.ui.Button variant="contrast" icon="plus" size="small" onClick={openNewProvider}>
                  新建第一个提供商
                </ctx.ui.Button>
              </Show>
            </div>
          }
        >
          <For each={providers()}>
            {(provider) => {
              const activeKeyCount = () =>
                provider.keyHealth.filter((h) => h.status === "active").length;
              const cooldownKeyCount = () =>
                provider.keyHealth.filter((h) => h.status === "cooldown").length;
              const enabledModels = () => provider.models.filter((m) => m.enabled).length;

              return (
                <ctx.ui.SettingsRow
                  id={`bdtool-model-hub-provider-${provider.id}`}
                  title={
                    <span class="mh-title-line">
                      <span>{provider.name}</span>
                      <span class="mh-badge mh-mono">{provider.id}</span>
                      <span class="mh-badge">{provider.protocol}</span>
                      <span class="mh-badge mh-badge-muted">
                        {provider.keyStrategy === "round-robin" ? "轮询" : "故障转移"}
                      </span>
                      <Show when={cooldownKeyCount() > 0}>
                        <span class="mh-badge mh-badge-warn">
                          {cooldownKeyCount()} 个 Key 冷却中
                        </span>
                      </Show>
                    </span>
                  }
                  description={
                    <div class="mh-desc-stack">
                      <span class="mh-mono">{provider.baseURL || "默认端点"}</span>
                      <div class="mh-meta-line">
                        <span>
                          Keys：{activeKeyCount()}/{provider.keys.length} 可用
                        </span>
                        <span>
                          模型：{enabledModels()}/{provider.models.length} 已启用
                        </span>
                      </div>
                    </div>
                  }
                >
                  <div class="mh-row-actions">
                    <ctx.ui.Switch
                      label={`启用 ${provider.name}`}
                      hideLabel
                      checked={provider.enabled}
                      onChange={(enabled) => void handleToggleProvider(provider, enabled)}
                    />
                    <ctx.ui.Button
                      size="small"
                      icon="speed-test"
                      busy={testingProviderId() === provider.id}
                      onClick={() => void handleTestProvider(provider)}
                    >
                      测试
                    </ctx.ui.Button>
                    <ctx.ui.Button
                      size="small"
                      icon="edit"
                      onClick={() => openEditProvider(provider)}
                    >
                      编辑
                    </ctx.ui.Button>
                    <ctx.ui.Button
                      size="small"
                      variant="danger"
                      icon="trash"
                      onClick={() => void handleDeleteProvider(provider)}
                    >
                      删除
                    </ctx.ui.Button>
                  </div>
                </ctx.ui.SettingsRow>
              );
            }}
          </For>
        </Show>
      </ctx.ui.SettingsSection>
    </ctx.ui.SettingsLayout>
  );
}

export default Plugin.define({
  setup(ctx) {
    ctx.add(Style, css);

    ctx.add(SettingsPage, {
      id: PLUGIN_ID,
      icon: "providers",
      title: "多 Key 模型池",
      entries: [
        {
          id: PLUGIN_ID,
          title: "多 Key 模型池",
          description: "管理自定义 AI 提供商、多 API Key 轮询与故障转移，保存后立即热生效",
          keywords: "model hub provider key pool relay openai anthropic google 模型池 多key 中转",
        },
        {
          id: "bdtool-model-hub-editor",
          title: "自定义提供商与 API Key 池",
          description: "配置 Base URL、多 Key 策略、模型拉取与自定义模型 ID",
          keywords: "api key failover round-robin fetch models 拉取模型 故障转移 轮询",
        },
      ],
      render: () => <ModelHubSettingsView />,
    });

    ctx.add(Command, {
      id: "open-settings",
      title: "打开多 Key 模型池设置",
      description: "管理自定义 AI 提供商、多 API Key 轮询与故障转移",
      keywords: "model hub provider key pool 模型池 多key 设置",
      section: "model",
      run: () => ctx.layout.settings(PLUGIN_ID),
    });
  },
});
