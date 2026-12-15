import { describe, expect, it } from "vitest";
import { parseAccess, serializeDraft } from "../features/api-keys/access-grants";
import type { ProviderModelCatalogEntry } from "../lib/api/types";

const catalog: ProviderModelCatalogEntry[] = [
  {
    name: "deepinfra-sosys",
    kind: "cloud",
    models: ["deepseek-ai/DeepSeek-V4.1-Flash-1214", "Qwen/Qwen3-Next-80B-A3B"],
  },
  {
    name: "llama-server",
    kind: "local",
    models: ["llama-7b"],
  },
];

const fullCloudId = "cloud/deepinfra-sosys/deepseek-ai/DeepSeek-V4.1-Flash-1214";

describe("API key access grant serialization", () => {
  it("serializes cloud model selections with the cloud/<provider>/ prefix", () => {
    const draft = parseAccess({ providers: [], models: [] }, catalog);
    draft.fullAccess = false;
    draft.providers.get("deepinfra-sosys")!.models.add(
      "deepseek-ai/DeepSeek-V4.1-Flash-1214",
    );

    expect(serializeDraft(draft)).toEqual({
      providers: [],
      models: [fullCloudId],
    });
  });

  it("round-trips full cloud model grants into the provider's selection", () => {
    const draft = parseAccess({ providers: [], models: [fullCloudId] }, catalog);

    expect(
      [...draft.providers.get("deepinfra-sosys")!.models],
    ).toEqual(["deepseek-ai/DeepSeek-V4.1-Flash-1214"]);
    expect(draft.unmatchedModels).toEqual([]);
    expect(serializeDraft(draft)).toEqual({
      providers: [],
      models: [fullCloudId],
    });
  });

  it("recognizes legacy bare cloud model grants and upgrades them on save", () => {
    const draft = parseAccess(
      {
        providers: [],
        models: ["deepseek-ai/DeepSeek-V4.1-Flash-1214"],
      },
      catalog,
    );

    expect(
      [...draft.providers.get("deepinfra-sosys")!.models],
    ).toEqual(["deepseek-ai/DeepSeek-V4.1-Flash-1214"]);
    expect(draft.unmatchedModels).toEqual([]);
    expect(serializeDraft(draft)).toEqual({
      providers: [],
      models: [fullCloudId],
    });
  });
});
