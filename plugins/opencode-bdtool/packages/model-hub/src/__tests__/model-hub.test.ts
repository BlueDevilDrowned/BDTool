import { mkdtemp, readFile, rm } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Model, Provider } from "@opencode/plugin";
import type { ProviderEditor, ProviderRecord } from "@opencode/plugin/promise/provider";
import {
  applyAuthHeaders,
  applyProvidersToEditor,
  fetchRemoteModels,
  KeyPoolManager,
  maskApiKey,
  ModelHubStore,
  resolveConfigPath,
  testRemoteConnection,
  type ModelHubConfig,
  type ModelHubProviderEntry,
} from "../index.js";

const tempDirs: string[] = [];

async function makeTempConfigPath(): Promise<string> {
  const dir = await mkdtemp(path.join(os.tmpdir(), "bdtool-model-hub-test-"));
  tempDirs.push(dir);
  return path.join(dir, "bdtool-model-hub.json");
}

afterEach(async () => {
  while (tempDirs.length > 0) {
    const dir = tempDirs.pop();
    if (dir) {
      await rm(dir, { recursive: true, force: true });
    }
  }
});

function createMockEditor(): ProviderEditor & {
  records: Map<string, { info: Provider.Info; models: Map<string, Model.Info> }>;
} {
  const records = new Map<string, { info: Provider.Info; models: Map<string, Model.Info> }>();

  const toRecord = (entry: { info: Provider.Info; models: Map<string, Model.Info> }): ProviderRecord => ({
    provider: entry.info,
    models: entry.models,
  });

  return {
    records,
    list: () => Array.from(records.values()).map(toRecord),
    get: (providerID: string) => {
      const found = records.get(providerID);
      return found ? toRecord(found) : undefined;
    },
    add: ({ info, models }) => {
      const modelMap = new Map<string, Model.Info>();
      for (const m of models) {
        modelMap.set(m.id, m);
      }
      records.set(info.id, { info, models: modelMap });
    },
    update: (providerID, updater) => {
      const found = records.get(providerID);
      if (!found) return;
      updater(found.info as never);
    },
    remove: (providerID: string) => {
      records.delete(providerID);
    },
    models: {
      set: (providerID, models) => {
        const found = records.get(providerID);
        if (!found) return;
        found.models = new Map(models.map((m) => [m.id, m]));
      },
      update: (providerID, modelID, updater) => {
        const found = records.get(providerID)?.models.get(modelID);
        if (!found) return;
        updater(found as never);
      },
      remove: (providerID, modelID) => {
        records.get(providerID)?.models.delete(modelID);
      },
    },
  };
}

describe("ModelHubStore", () => {
  it("saves, loads, masks keys, and preserves existing raw apiKey when keepExisting is true", async () => {
    const configPath = await makeTempConfigPath();
    const store = new ModelHubStore(configPath);
    store.load();

    expect(maskApiKey("sk-1234567890abcd")).toBe("sk-...abcd");

    await store.upsertProvider({
      id: "my-relay",
      name: "My Relay",
      enabled: true,
      protocol: "openai-compatible",
      baseURL: "https://relay.example.com/v1/",
      keyStrategy: "round-robin",
      headers: { "X-Team": "alpha" },
      keys: [
        { id: "k1", label: "Primary", apiKey: "sk-secret-primary-1111", enabled: true },
        { id: "k2", label: "Backup", apiKey: "sk-secret-backup-2222", enabled: true },
      ],
      models: [
        { id: "gpt-4.1", name: "GPT-4.1", enabled: true, contextLimit: 128000, outputLimit: 16384 },
      ],
    });

    // Reload from disk in a fresh store instance
    const reloadedStore = new ModelHubStore(configPath);
    const loaded = reloadedStore.load();
    expect(loaded.providers).toHaveLength(1);
    expect(loaded.providers[0].baseURL).toBe("https://relay.example.com/v1");
    expect(loaded.providers[0].keys[0].apiKey).toBe("sk-secret-primary-1111");

    // Masked DTO never leaks raw apiKey
    const maskedList = reloadedStore.toMaskedList();
    expect(maskedList.configPath).toBe(configPath);
    expect(maskedList.providers[0].keys[0].maskedKey).toBe("sk-...1111");
    expect("apiKey" in maskedList.providers[0].keys[0]).toBe(false);

    // Update with keepExisting: true on k1 and a replacement apiKey on k2
    await reloadedStore.upsertProvider({
      id: "my-relay",
      name: "My Relay Updated",
      enabled: true,
      protocol: "openai-compatible",
      baseURL: "https://relay.example.com/v1",
      keyStrategy: "failover",
      keys: [
        { id: "k1", label: "Primary Renamed", keepExisting: true, enabled: true },
        { id: "k2", label: "Backup Rotated", apiKey: "sk-rotated-9999", enabled: true },
      ],
      models: [
        { id: "gpt-4.1", name: "GPT-4.1", enabled: true },
      ],
    });

    const afterUpdate = reloadedStore.getProvider("my-relay");
    expect(afterUpdate?.name).toBe("My Relay Updated");
    expect(afterUpdate?.keys[0].apiKey).toBe("sk-secret-primary-1111");
    expect(afterUpdate?.keys[0].label).toBe("Primary Renamed");
    expect(afterUpdate?.keys[1].apiKey).toBe("sk-rotated-9999");

    // Verify JSON persisted cleanly on disk
    const rawDisk = JSON.parse(await readFile(configPath, "utf8")) as ModelHubConfig;
    expect(rawDisk.providers[0].keys[0].apiKey).toBe("sk-secret-primary-1111");
  });
});

describe("KeyPoolManager", () => {
  const baseProvider: ModelHubProviderEntry = {
    id: "pool-1",
    name: "Pool 1",
    enabled: true,
    protocol: "openai-compatible",
    baseURL: "https://relay.example.com/v1",
    keyStrategy: "round-robin",
    keys: [
      { id: "k1", label: "K1", apiKey: "sk-key-1111", enabled: true },
      { id: "k2", label: "K2", apiKey: "sk-key-2222", enabled: true },
      { id: "k3", label: "K3", apiKey: "sk-key-3333", enabled: true },
    ],
    models: [],
  };

  it("rotates keys in round-robin order", () => {
    let now = 1_000_000;
    const pool = new KeyPoolManager({ now: () => now });

    expect(pool.selectKey(baseProvider)?.id).toBe("k1");
    expect(pool.selectKey(baseProvider)?.id).toBe("k2");
    expect(pool.selectKey(baseProvider)?.id).toBe("k3");
    expect(pool.selectKey(baseProvider)?.id).toBe("k1");
  });

  it("fails over on 429 and 401 cooldowns and recovers when all keys are cooling down", () => {
    let now = 1_000_000;
    const pool = new KeyPoolManager({ now: () => now });
    const failoverProvider: ModelHubProviderEntry = {
      ...baseProvider,
      keyStrategy: "failover",
    };

    // Failover prefers k1
    expect(pool.selectKey(failoverProvider)?.id).toBe("k1");

    // 429 cools k1 down for 60s -> selects k2
    pool.reportError(failoverProvider.id, "k1", 429);
    expect(pool.selectKey(failoverProvider)?.id).toBe("k2");

    // 401 cools k2 down for 300s -> selects k3
    now += 1_000;
    pool.reportError(failoverProvider.id, "k2", 401);
    expect(pool.selectKey(failoverProvider)?.id).toBe("k3");

    // Check health summary reflects cooldown states
    const summary = pool.getHealthSummary(failoverProvider);
    expect(summary.find((s) => s.keyId === "k1")?.status).toBe("cooldown");
    expect(summary.find((s) => s.keyId === "k2")?.status).toBe("cooldown");
    expect(summary.find((s) => s.keyId === "k3")?.status).toBe("active");

    // 503 cools k3 down for 60s -> ALL keys are now in cooldown
    now += 1_000;
    pool.reportError(failoverProvider.id, "k3", 503);
    expect(pool.hasHealthyKey(failoverProvider)).toBe(false);

    // Graceful recovery: picks k1 because its 60s cooldown (from t=1_000_000) expires earliest
    expect(pool.selectKey(failoverProvider)?.id).toBe("k1");

    // Once 60s elapse from k1's failure, k1 becomes healthy again while k2 (300s) is still cooling down
    now = 1_061_000;
    expect(pool.hasHealthyKey(failoverProvider)).toBe(true);
    expect(pool.isKeyInCooldown(failoverProvider.id, "k1")).toBe(false);
    expect(pool.isKeyInCooldown(failoverProvider.id, "k2")).toBe(true);
    expect(pool.selectKey(failoverProvider)?.id).toBe("k1");
  });
});

describe("applyProvidersToEditor", () => {
  it("maps enabled providers and enabled models while omitting disabled providers and models", () => {
    const editor = createMockEditor();
    const managed = new Set<string>();

    const config: ModelHubConfig = {
      version: 1,
      providers: [
        {
          id: "relay-a",
          name: "Relay A",
          enabled: true,
          protocol: "anthropic",
          baseURL: "https://anthropic-relay.example.com/",
          keyStrategy: "failover",
          headers: { "X-Source": "bdtool" },
          keys: [
            { id: "k-off", label: "Off", apiKey: "sk-off", enabled: false },
            { id: "k-on", label: "On", apiKey: "sk-ant-1234", enabled: true },
          ],
          models: [
            {
              id: "claude-sonnet-4-6",
              name: "Claude Sonnet 4.6",
              enabled: true,
              contextLimit: 200000,
              outputLimit: 16000,
              reasoning: true,
            },
            {
              id: "claude-disabled",
              name: "Disabled Claude",
              enabled: false,
            },
          ],
        },
        {
          id: "relay-disabled",
          name: "Disabled Provider",
          enabled: false,
          protocol: "openai-compatible",
          baseURL: "https://disabled.example.com/v1",
          keyStrategy: "round-robin",
          keys: [{ id: "k1", label: "K1", apiKey: "sk-1", enabled: true }],
          models: [{ id: "m1", name: "M1", enabled: true }],
        },
      ],
    };

    applyProvidersToEditor(editor, config, managed);

    expect(editor.get("relay-disabled")).toBeUndefined();
    const record = editor.get("relay-a");
    expect(record).toBeDefined();
    expect(record?.provider.name).toBe("Relay A");
    expect(record?.provider.package).toBe("@opencode/ai/providers/anthropic");
    expect(record?.provider.settings?.baseURL).toBe("https://anthropic-relay.example.com");
    expect(record?.provider.settings?.apiKey).toBe("sk-ant-1234");
    expect(record?.provider.headers).toEqual({ "X-Source": "bdtool" });

    expect(record?.models.size).toBe(1);
    const sonnet = record?.models.get("claude-sonnet-4-6");
    expect(sonnet?.name).toBe("Claude Sonnet 4.6");
    expect(sonnet?.limit.context).toBe(200000);
    expect(sonnet?.limit.output).toBe(16000);
    expect(sonnet?.compatibility?.reasoningField).toBe("reasoning_content");
    expect(record?.models.get("claude-disabled")).toBeUndefined();

    // Disabling relay-a later removes it cleanly from the editor
    config.providers[0].enabled = false;
    applyProvidersToEditor(editor, config, managed);
    expect(editor.get("relay-a")).toBeUndefined();
  });
});

describe("fetchRemoteModels", () => {
  it("parses OpenAI-style { data: [{ id }] } responses with mocked fetch", async () => {
    const mockFetch = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(
        JSON.stringify({
          object: "list",
          data: [
            { id: "gpt-4.1-mini", owned_by: "openai" },
            { id: "deepseek-r1", name: "DeepSeek R1", owned_by: "deepseek" },
          ],
        }),
        { status: 200, headers: { "Content-Type": "application/json" } },
      ),
    );

    const result = await fetchRemoteModels({
      protocol: "openai-compatible",
      baseURL: "https://relay.example.com/v1/",
      apiKey: "sk-test-token",
      fetchImpl: mockFetch,
    });

    expect(mockFetch).toHaveBeenCalledTimes(1);
    const [url, init] = mockFetch.mock.calls[0];
    expect(url).toBe("https://relay.example.com/v1/models");
    expect((init?.headers as Record<string, string>).Authorization).toBe("Bearer sk-test-token");

    expect(result.status).toBe(200);
    expect(result.models).toEqual([
      { id: "deepseek-r1", name: "DeepSeek R1", ownedBy: "deepseek" },
      { id: "gpt-4.1-mini", name: "gpt-4.1-mini", ownedBy: "openai" },
    ]);
  });

  it("supports Anthropic /v1/models headers and returns structured error from testRemoteConnection", async () => {
    const mockFetch = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(
        JSON.stringify({
          data: [{ id: "claude-sonnet-4-6", display_name: "Claude Sonnet 4.6" }],
        }),
        { status: 200, headers: { "Content-Type": "application/json" } },
      ),
    );

    const result = await fetchRemoteModels({
      protocol: "anthropic",
      baseURL: "https://api.anthropic.com",
      apiKey: "sk-ant-test",
      fetchImpl: mockFetch,
    });

    const [url, init] = mockFetch.mock.calls[0];
    expect(url).toBe("https://api.anthropic.com/v1/models");
    const headers = init?.headers as Record<string, string>;
    expect(headers["x-api-key"]).toBe("sk-ant-test");
    expect(headers["anthropic-version"]).toBe("2023-06-01");
    expect(result.models).toEqual([{ id: "claude-sonnet-4-6", name: "Claude Sonnet 4.6" }]);

    const failingFetch = vi.fn<typeof fetch>().mockResolvedValue(
      new Response("Unauthorized", { status: 401, statusText: "Unauthorized" }),
    );
    const conn = await testRemoteConnection({
      protocol: "openai-compatible",
      baseURL: "https://relay.example.com/v1",
      apiKey: "sk-bad",
      fetchImpl: failingFetch,
    });
    expect(conn.ok).toBe(false);
    expect(conn.status).toBe(401);
    expect(conn.modelCount).toBe(0);
    expect(conn.message).toContain("401");
  });
});

describe("protocol auth headers and config path resolution", () => {
  it("injects protocol-specific auth headers and normalizes header casing", () => {
    const openaiHeaders: Record<string, string> = { authorization: "Bearer old" };
    applyAuthHeaders(openaiHeaders, "openai-compatible", "sk-new");
    expect(openaiHeaders).toEqual({ Authorization: "Bearer sk-new" });

    const anthropicHeaders: Record<string, string> = { "X-Api-Key": "old" };
    applyAuthHeaders(anthropicHeaders, "anthropic", "sk-ant-new");
    expect(anthropicHeaders).toEqual({ "x-api-key": "sk-ant-new" });

    const googleHeaders: Record<string, string> = {};
    applyAuthHeaders(googleHeaders, "google", "AIza-test");
    expect(googleHeaders).toEqual({ "x-goog-api-key": "AIza-test" });
  });

  it("resolves config path from options and BDTOOL_MODEL_HUB_CONFIG env", () => {
    const prevEnv = process.env.BDTOOL_MODEL_HUB_CONFIG;
    try {
      process.env.BDTOOL_MODEL_HUB_CONFIG = path.join(os.tmpdir(), "env-model-hub.json");
      expect(resolveConfigPath()).toBe(path.resolve(process.env.BDTOOL_MODEL_HUB_CONFIG));
      const explicit = path.join(os.tmpdir(), "explicit-model-hub.json");
      expect(resolveConfigPath(explicit)).toBe(path.resolve(explicit));
    } finally {
      if (prevEnv === undefined) {
        delete process.env.BDTOOL_MODEL_HUB_CONFIG;
      } else {
        process.env.BDTOOL_MODEL_HUB_CONFIG = prevEnv;
      }
    }
  });
});
