import { existsSync, watch, type FSWatcher } from "node:fs";
import path from "node:path";
import { Plugin } from "@opencode/plugin";
import { fetchRemoteModels, testRemoteConnection } from "./discovery.js";
import { isCooldownStatus, KeyPoolManager } from "./key-pool.js";
import { applyAuthHeaders, applyProvidersToEditor } from "./provider-mapper.js";
import { ModelHubRpc } from "./rpc.js";
import { ModelHubStore, resolveConfigPath } from "./store.js";
import {
  normalizeBaseURL,
  PLUGIN_ID,
  type FetchModelsInput,
  type ModelHubProviderInput,
  type TestConnectionInput,
} from "./types.js";

export * from "./types.js";
export { ModelHubStore, resolveConfigPath } from "./store.js";
export {
  AUTH_COOLDOWN_MS,
  TRANSIENT_COOLDOWN_MS,
  isCooldownStatus,
  getCooldownDurationMs,
  KeyPoolManager,
} from "./key-pool.js";
export {
  buildModelsEndpoint,
  buildDiscoveryHeaders,
  parseDiscoveredModels,
  fetchRemoteModels,
  testRemoteConnection,
} from "./discovery.js";
export {
  getProtocolPackage,
  buildAuthHeaders,
  applyAuthHeaders,
  applyProvidersToEditor,
} from "./provider-mapper.js";
export { ModelHubRpc } from "./rpc.js";

const FAST_FAILOVER_DELAY_MS = 250;
const SELF_WRITE_IGNORE_WINDOW_MS = 1_500;
const WATCH_DEBOUNCE_MS = 200;

function resolveApiKeyForDiscovery(
  store: ModelHubStore,
  input: { apiKey?: string; providerId?: string },
): string | undefined {
  const direct = input.apiKey?.trim();
  if (direct) return direct;
  if (!input.providerId) return undefined;
  const stored = store.getProvider(input.providerId);
  if (!stored) return undefined;
  return stored.keys.find((k) => k.enabled && k.apiKey.trim().length > 0)?.apiKey.trim();
}

export default Plugin.define({
  id: PLUGIN_ID,
  async setup(ctx) {
    const optionConfigPath =
      typeof ctx.options?.configPath === "string" ? ctx.options.configPath : undefined;
    const store = new ModelHubStore(resolveConfigPath(optionConfigPath));
    store.load();

    const keyPool = new KeyPoolManager();
    const managedProviderIds = new Set<string>();
    const activeKeyBySessionProvider = new Map<string, string>();
    const pendingFailoverBySessionProvider = new Set<string>();

    const transformReg = await ctx.provider.transform((editor) => {
      applyProvidersToEditor(editor, store.getConfig(), managedProviderIds);
    });

    const modelRequestReg = await ctx.session.hook("model.request", (input) => {
      const provider = store.getProvider(input.model.providerID);
      if (!provider || !provider.enabled) return;

      const baseURL = normalizeBaseURL(provider.baseURL);
      if (baseURL) {
        input.baseURL = baseURL;
      }

      if (provider.headers) {
        for (const [k, v] of Object.entries(provider.headers)) {
          input.headers[k] = v;
        }
      }

      const selectedKey = keyPool.selectKey(provider);
      if (!selectedKey) return;

      applyAuthHeaders(input.headers, provider.protocol, selectedKey.apiKey);
      const sessionKey = `${input.sessionID}::${provider.id}`;
      activeKeyBySessionProvider.set(sessionKey, selectedKey.id);
    });

    const httpResponseReg = await ctx.session.hook("http.response", (input) => {
      const provider = store.getProvider(input.model.providerID);
      if (!provider || !provider.enabled) return;

      const sessionKey = `${input.sessionID}::${provider.id}`;
      const usedKeyId = activeKeyBySessionProvider.get(sessionKey);
      if (!usedKeyId) return;

      const status = input.response.status;
      if (status >= 200 && status < 300) {
        keyPool.reportSuccess(provider.id, usedKeyId, status);
        pendingFailoverBySessionProvider.delete(sessionKey);
        return;
      }

      if (isCooldownStatus(status) && keyPool.hasOtherHealthyKey(provider, usedKeyId)) {
        keyPool.reportError(provider.id, usedKeyId, status);
        pendingFailoverBySessionProvider.add(sessionKey);
      }
    });

    const retryReg = await ctx.session.hook("retry", (input) => {
      const provider = store.getProvider(input.model.providerID);
      if (!provider || !provider.enabled) return;

      const sessionKey = `${input.sessionID}::${provider.id}`;

      if (pendingFailoverBySessionProvider.has(sessionKey)) {
        pendingFailoverBySessionProvider.delete(sessionKey);
        if (keyPool.hasHealthyKey(provider)) {
          input.decision = { retry: true, delay: FAST_FAILOVER_DELAY_MS };
        }
        return;
      }

      const status = input.error.status;
      const usedKeyId = activeKeyBySessionProvider.get(sessionKey);
      if (
        usedKeyId &&
        typeof status === "number" &&
        isCooldownStatus(status) &&
        keyPool.hasOtherHealthyKey(provider, usedKeyId)
      ) {
        keyPool.reportError(provider.id, usedKeyId, status);
        input.decision = { retry: true, delay: FAST_FAILOVER_DELAY_MS };
      }
    });

    const rpcReg = await ctx.rpc.register(ModelHubRpc, {
      async list() {
        return store.toMaskedList((provider) => keyPool.getHealthSummary(provider));
      },

      async getProvider(rawInput) {
        const input = rawInput as { id: string };
        const provider = store.getProvider(input.id);
        if (!provider) {
          return { provider: null };
        }
        return {
          provider: store.toMaskedProvider(provider, keyPool.getHealthSummary(provider)),
        };
      },

      async upsertProvider(rawInput) {
        const input = rawInput as ModelHubProviderInput;
        const saved = await store.upsertProvider(input);
        keyPool.pruneProvider(saved.id, new Set(saved.keys.map((k) => k.id)));
        await ctx.provider.reload();
        await rpcReg.events.emit("updated", {
          reason: "upsert",
          providerId: saved.id,
          timestamp: Date.now(),
        });
        return {
          provider: store.toMaskedProvider(saved, keyPool.getHealthSummary(saved)),
        };
      },

      async deleteProvider(rawInput) {
        const input = rawInput as { id: string };
        const deleted = await store.deleteProvider(input.id);
        if (deleted) {
          keyPool.pruneProvider(input.id);
          await ctx.provider.reload();
          await rpcReg.events.emit("updated", {
            reason: "delete",
            providerId: input.id,
            timestamp: Date.now(),
          });
        }
        return { deleted };
      },

      async toggleProvider(rawInput) {
        const input = rawInput as { id: string; enabled: boolean };
        const updated = await store.toggleProvider(input.id, input.enabled);
        if (!updated) {
          return { provider: null };
        }
        await ctx.provider.reload();
        await rpcReg.events.emit("updated", {
          reason: "toggle",
          providerId: updated.id,
          timestamp: Date.now(),
        });
        return {
          provider: store.toMaskedProvider(updated, keyPool.getHealthSummary(updated)),
        };
      },

      async fetchModels(rawInput, callCtx) {
        const input = rawInput as FetchModelsInput;
        const apiKey = resolveApiKeyForDiscovery(store, input);
        const storedHeaders = input.providerId ? store.getProvider(input.providerId)?.headers : undefined;
        return await fetchRemoteModels({
          protocol: input.protocol,
          baseURL: input.baseURL,
          apiKey,
          headers: input.headers ?? storedHeaders,
          signal: callCtx.signal,
        });
      },

      async testConnection(rawInput, callCtx) {
        const input = rawInput as TestConnectionInput;
        const apiKey = resolveApiKeyForDiscovery(store, input);
        const storedHeaders = input.providerId ? store.getProvider(input.providerId)?.headers : undefined;
        return await testRemoteConnection({
          protocol: input.protocol,
          baseURL: input.baseURL,
          apiKey,
          headers: input.headers ?? storedHeaders,
          signal: callCtx.signal,
        });
      },
    });

    // Optional file watcher so external edits to bdtool-model-hub.json also hot-reload cleanly.
    let watcher: FSWatcher | undefined;
    let watchTimer: ReturnType<typeof setTimeout> | undefined;
    const configDir = path.dirname(store.configPath);
    const configBase = path.basename(store.configPath);

    if (existsSync(configDir)) {
      try {
        watcher = watch(configDir, (_eventType, filename) => {
          if (filename && filename.toString() !== configBase) return;
          if (Date.now() - store.getLastWriteTimestamp() < SELF_WRITE_IGNORE_WINDOW_MS) return;

          if (watchTimer) clearTimeout(watchTimer);
          watchTimer = setTimeout(() => {
            store.load();
            void ctx.provider
              .reload()
              .then(() =>
                rpcReg.events.emit("updated", {
                  reason: "file-watch",
                  timestamp: Date.now(),
                }),
              )
              .catch(() => {});
          }, WATCH_DEBOUNCE_MS);
        });
      } catch {
        watcher = undefined;
      }
    }

    // Trigger an initial reload if configured providers exist so they appear immediately.
    if (store.getConfig().providers.length > 0) {
      await ctx.provider.reload().catch(() => {});
    }

    return async () => {
      if (watchTimer) clearTimeout(watchTimer);
      watcher?.close();
      activeKeyBySessionProvider.clear();
      pendingFailoverBySessionProvider.clear();
      await Promise.allSettled([
        rpcReg.dispose(),
        retryReg.dispose(),
        httpResponseReg.dispose(),
        modelRequestReg.dispose(),
        transformReg.dispose(),
      ]);
    };
  },
});
