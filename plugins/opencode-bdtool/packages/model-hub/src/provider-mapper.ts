import { Model, Provider } from "@opencode/plugin";
import type { ProviderEditor } from "@opencode/plugin/promise/provider";
import {
  normalizeBaseURL,
  PROTOCOL_PACKAGES,
  type ModelHubConfig,
  type ModelHubProtocol,
} from "./types.js";

export function getProtocolPackage(protocol: ModelHubProtocol): string {
  return PROTOCOL_PACKAGES[protocol] ?? PROTOCOL_PACKAGES["openai-compatible"];
}

export function buildAuthHeaders(
  protocol: ModelHubProtocol,
  apiKey: string,
): Record<string, string> {
  const trimmed = apiKey.trim();
  if (!trimmed) return {};
  if (protocol === "anthropic") {
    return { "x-api-key": trimmed };
  }
  if (protocol === "google") {
    return { "x-goog-api-key": trimmed };
  }
  return { Authorization: `Bearer ${trimmed}` };
}

export function applyAuthHeaders(
  target: Record<string, string>,
  protocol: ModelHubProtocol,
  apiKey: string,
): void {
  const authHeaders = buildAuthHeaders(protocol, apiKey);
  const authNames = new Set(Object.keys(authHeaders).map((k) => k.toLowerCase()));
  for (const existingKey of Object.keys(target)) {
    if (authNames.has(existingKey.toLowerCase())) {
      delete target[existingKey];
    }
  }
  Object.assign(target, authHeaders);
}

export function applyProvidersToEditor(
  editor: ProviderEditor,
  config: ModelHubConfig,
  managedProviderIds?: Set<string>,
): void {
  const activeIds = new Set<string>();

  for (const provider of config.providers) {
    if (!provider.enabled) {
      if (managedProviderIds?.has(provider.id) || editor.get(provider.id)) {
        editor.remove(provider.id);
      }
      continue;
    }

    const enabledModels = provider.models.filter((m) => m.enabled);
    const providerID = Provider.ID.make(provider.id);
    const baseProvider = Provider.Info.empty(providerID);

    const firstUsableKey = provider.keys.find((k) => k.enabled && k.apiKey.trim().length > 0)?.apiKey.trim();
    const baseURL = normalizeBaseURL(provider.baseURL);

    const settings: Record<string, unknown> = {};
    if (baseURL) settings.baseURL = baseURL;
    if (firstUsableKey) settings.apiKey = firstUsableKey;

    const info: Provider.Info = {
      ...baseProvider,
      name: provider.name || provider.id,
      activation: "enabled",
      package: getProtocolPackage(provider.protocol),
      ...(Object.keys(settings).length > 0 ? { settings } : {}),
      ...(provider.headers && Object.keys(provider.headers).length > 0
        ? { headers: { ...provider.headers } }
        : {}),
    };

    const models: Model.Info[] = enabledModels.map((entry) => {
      const baseModel = Model.Info.default(providerID, Model.ID.make(entry.id));
      const context =
        entry.contextLimit && entry.contextLimit > 0
          ? Math.floor(entry.contextLimit)
          : baseModel.limit.context;
      const output =
        entry.outputLimit && entry.outputLimit > 0
          ? Math.floor(entry.outputLimit)
          : baseModel.limit.output;

      return {
        ...baseModel,
        name: entry.name || entry.id,
        enabled: true,
        limit: {
          ...baseModel.limit,
          context,
          output,
        },
        ...(entry.reasoning
          ? {
              compatibility: {
                reasoningField: "reasoning_content",
              },
            }
          : {}),
      };
    });

    if (editor.get(provider.id)) {
      editor.remove(provider.id);
    }

    editor.add({ info, models });
    activeIds.add(provider.id);
  }

  if (managedProviderIds) {
    for (const prevId of managedProviderIds) {
      if (!activeIds.has(prevId)) {
        editor.remove(prevId);
      }
    }
    managedProviderIds.clear();
    for (const id of activeIds) {
      managedProviderIds.add(id);
    }
  }
}
