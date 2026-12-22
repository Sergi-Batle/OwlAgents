import { createAssistantMessageEventStream } from "@earendil-works/pi-ai";
import type { ExtensionAPI } from "@earendil-works/pi-coding-agent";

// A local deterministic provider: no network, credentials, tools or model charges.
export default function (pi: ExtensionAPI) {
  pi.registerProvider("owl-busy-smoke", {
    baseUrl: "http://127.0.0.1",
    apiKey: "local-test-only",
    api: "owl-busy-smoke",
    models: [{ id: "deterministic", name: "Deterministic", reasoning: false,
      input: ["text"], cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 },
      contextWindow: 8192, maxTokens: 128 }],
    streamSimple(model, context) {
      const stream = createAssistantMessageEventStream();
      const user = [...context.messages].reverse().find(message => message.role === "user");
      const text = typeof user?.content === "string" ? user.content
        : user?.content.filter(block => block.type === "text").map(block => block.text).join("");
      const output: any = { role: "assistant", content: [], api: model.api,
        provider: model.provider, model: model.id, stopReason: "pending", timestamp: Date.now(),
        usage: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0,
          cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } } };
      queueMicrotask(async () => {
        stream.push({ type: "start", partial: output });
        await new Promise(resolve => setTimeout(resolve, 300));
        output.content = [{ type: "text", text: `accepted:${text}` }];
        output.stopReason = "stop";
        stream.push({ type: "done", reason: "stop", message: output });
        stream.end();
      });
      return stream;
    },
  });
}
