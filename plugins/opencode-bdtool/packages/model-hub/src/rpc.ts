import { Rpc } from "@opencode/plugin/rpc";
import { PLUGIN_ID } from "./types.js";

const protocolSchema = {
  type: "string",
  enum: ["openai-compatible", "openai", "anthropic", "google"],
} as const;

const keyStrategySchema = {
  type: "string",
  enum: ["round-robin", "failover"],
} as const;

const headersSchema = {
  type: "object",
  additionalProperties: { type: "string" },
} as const;

const keyHealthSchema = {
  type: "object",
  properties: {
    keyId: { type: "string" },
    status: { type: "string", enum: ["active", "cooldown", "disabled"] },
    cooldownUntil: { type: "number" },
    cooldownRemainingMs: { type: "number" },
    lastStatus: { type: "number" },
    failureCount: { type: "number" },
    lastUsedAt: { type: "number" },
  },
  required: ["keyId", "status", "failureCount"],
} as const;

const maskedKeySchema = {
  type: "object",
  properties: {
    id: { type: "string" },
    label: { type: "string" },
    maskedKey: { type: "string" },
    hasKey: { type: "boolean" },
    enabled: { type: "boolean" },
    health: keyHealthSchema,
  },
  required: ["id", "label", "maskedKey", "hasKey", "enabled"],
} as const;

const keyInputSchema = {
  type: "object",
  properties: {
    id: { type: "string" },
    label: { type: "string" },
    apiKey: { type: "string" },
    keepExisting: { type: "boolean" },
    enabled: { type: "boolean" },
  },
  required: ["id", "label", "enabled"],
} as const;

const modelEntrySchema = {
  type: "object",
  properties: {
    id: { type: "string" },
    name: { type: "string" },
    enabled: { type: "boolean" },
    contextLimit: { type: "number" },
    outputLimit: { type: "number" },
    reasoning: { type: "boolean" },
  },
  required: ["id", "name", "enabled"],
} as const;

const providerDtoSchema = {
  type: "object",
  properties: {
    id: { type: "string" },
    name: { type: "string" },
    enabled: { type: "boolean" },
    protocol: protocolSchema,
    baseURL: { type: "string" },
    keys: { type: "array", items: maskedKeySchema },
    keyStrategy: keyStrategySchema,
    headers: headersSchema,
    models: { type: "array", items: modelEntrySchema },
    keyHealth: { type: "array", items: keyHealthSchema },
  },
  required: ["id", "name", "enabled", "protocol", "baseURL", "keys", "keyStrategy", "models", "keyHealth"],
} as const;

const providerInputSchema = {
  type: "object",
  properties: {
    id: { type: "string" },
    name: { type: "string" },
    enabled: { type: "boolean" },
    protocol: protocolSchema,
    baseURL: { type: "string" },
    keys: { type: "array", items: keyInputSchema },
    keyStrategy: keyStrategySchema,
    headers: headersSchema,
    models: { type: "array", items: modelEntrySchema },
  },
  required: ["id", "name", "enabled", "protocol", "baseURL", "keys", "keyStrategy", "models"],
} as const;

const discoveredModelSchema = {
  type: "object",
  properties: {
    id: { type: "string" },
    name: { type: "string" },
    ownedBy: { type: "string" },
  },
  required: ["id", "name"],
} as const;

export const ModelHubRpc = Rpc.define({
  id: PLUGIN_ID,
  methods: {
    list: {
      input: {
        type: "object",
        properties: {},
      },
      output: {
        type: "object",
        properties: {
          configPath: { type: "string" },
          providers: { type: "array", items: providerDtoSchema },
        },
        required: ["configPath", "providers"],
      },
    },
    getProvider: {
      input: {
        type: "object",
        properties: {
          id: { type: "string" },
        },
        required: ["id"],
      },
      output: {
        type: "object",
        properties: {
          provider: {
            anyOf: [providerDtoSchema, { type: "null" }],
          },
        },
        required: ["provider"],
      },
    },
    upsertProvider: {
      input: providerInputSchema,
      output: {
        type: "object",
        properties: {
          provider: providerDtoSchema,
        },
        required: ["provider"],
      },
    },
    deleteProvider: {
      input: {
        type: "object",
        properties: {
          id: { type: "string" },
        },
        required: ["id"],
      },
      output: {
        type: "object",
        properties: {
          deleted: { type: "boolean" },
        },
        required: ["deleted"],
      },
    },
    toggleProvider: {
      input: {
        type: "object",
        properties: {
          id: { type: "string" },
          enabled: { type: "boolean" },
        },
        required: ["id", "enabled"],
      },
      output: {
        type: "object",
        properties: {
          provider: {
            anyOf: [providerDtoSchema, { type: "null" }],
          },
        },
        required: ["provider"],
      },
    },
    fetchModels: {
      input: {
        type: "object",
        properties: {
          protocol: protocolSchema,
          baseURL: { type: "string" },
          apiKey: { type: "string" },
          providerId: { type: "string" },
          headers: headersSchema,
        },
        required: ["protocol", "baseURL"],
      },
      output: {
        type: "object",
        properties: {
          models: { type: "array", items: discoveredModelSchema },
          status: { type: "number" },
          latencyMs: { type: "number" },
        },
        required: ["models", "status", "latencyMs"],
      },
    },
    testConnection: {
      input: {
        type: "object",
        properties: {
          protocol: protocolSchema,
          baseURL: { type: "string" },
          apiKey: { type: "string" },
          providerId: { type: "string" },
          headers: headersSchema,
        },
        required: ["protocol", "baseURL"],
      },
      output: {
        type: "object",
        properties: {
          ok: { type: "boolean" },
          status: { type: "number" },
          latencyMs: { type: "number" },
          modelCount: { type: "number" },
          message: { type: "string" },
        },
        required: ["ok", "status", "latencyMs", "modelCount", "message"],
      },
    },
  },
  events: {
    updated: {
      schema: {
        type: "object",
        properties: {
          reason: { type: "string" },
          providerId: { type: "string" },
          timestamp: { type: "number" },
        },
        required: ["reason", "timestamp"],
      },
    },
  },
});
