import type { ExtensionAPI } from "@earendil-works/pi-coding-agent";

type JsonObject = Record<string, unknown>;

const OWL_GUARD = `Owl delegated-session guard:
- Never encode edit.edits as a JSON string; pass the schema array directly.
- A failed edit or write means no mutation was applied.
- Before reporting implementation complete, verify the intended files with read or git diff and only claim changes visible on disk.`;

function isObject(value: unknown): value is JsonObject {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function strictEditSchema(schema: unknown): unknown {
  if (!isObject(schema)) return schema;

  const copy: JsonObject = { ...schema };
  if (isObject(copy.properties)) {
    const properties = Object.fromEntries(
      Object.entries(copy.properties).map(([name, value]) => [name, strictEditSchema(value)]),
    );
    copy.properties = properties;
    copy.required = Object.keys(properties);
  }
  if (copy.items !== undefined) copy.items = strictEditSchema(copy.items);
  if (copy.type === "object") copy.additionalProperties = false;
  return copy;
}

function textContent(content: unknown): string {
  if (!Array.isArray(content)) return "";
  return content
    .filter(isObject)
    .filter((item) => item.type === "text" && typeof item.text === "string")
    .map((item) => item.text as string)
    .join("\n");
}

function safeErrorMessage(value: string): string {
  return value
    .replace(/https?:\/\/[^\s"'<>]+/gi, (url) => {
      try { return new URL(url).origin; } catch { return "[url]"; }
    })
    .replace(/\bBearer\s+[^\s,;]+/gi, "Bearer [redacted]")
    .replace(/\bsk-[\w-]+/g, "[redacted]")
    .replace(/\b(token|api[_-]?key|authorization|password)\s*[:=]\s*[^\s,;]+/gi, "$1=[redacted]")
    .slice(0, 500);
}

export function providerFailureDetails(error: unknown): JsonObject[] {
  const details: JsonObject[] = [];
  const visited = new Set<unknown>();
  function visit(value: unknown) {
    if (!isObject(value) || visited.has(value) || details.length >= 6) return;
    visited.add(value);
    const detail: JsonObject = {};
    for (const field of ["name", "code", "message"])
      if (typeof value[field] === "string") detail[field] = safeErrorMessage(value[field] as string);
    details.push(detail);
    visit(value.cause);
    if (Array.isArray(value.errors)) value.errors.forEach(visit);
  }
  visit(error);
  return details;
}

export function installFetchDiagnostics(report = (line: string) => process.stderr.write(`${line}\n`)) {
  const original = globalThis.fetch;
  if ((original as typeof fetch & { owlDiagnostics?: boolean }).owlDiagnostics) return;
  const wrapped: typeof fetch = async (...args) => {
    try { return await original(...args); }
    catch (error) {
      let host: string | undefined;
      try {
        const input = args[0];
        host = new URL(typeof input === "string" ? input : input instanceof URL ? input.href : input.url).hostname;
      } catch { /* Diagnostic only: preserve the original failure. */ }
      try { report(`OWL_PI_PROVIDER_ERROR ${JSON.stringify({ host, errors: providerFailureDetails(error) })}`); }
      catch { /* Logging must never replace the network error. */ }
      throw error;
    }
  };
  Object.defineProperty(wrapped, "owlDiagnostics", { value: true });
  globalThis.fetch = wrapped;
}

export default function (pi: ExtensionAPI) {
  installFetchDiagnostics();
  pi.on("before_agent_start", (event, ctx) => {
    if (ctx.model?.provider !== "xai") return;
    return { systemPrompt: `${event.systemPrompt}\n\n${OWL_GUARD}` };
  });

  pi.on("before_provider_request", (event, ctx) => {
    if (ctx.model?.provider !== "xai" || ctx.model.api !== "openai-responses") return;
    if (!isObject(event.payload) || !Array.isArray(event.payload.tools)) return;

    let changed = false;
    const tools = event.payload.tools.map((tool) => {
      if (!isObject(tool) || tool.type !== "function" || tool.name !== "edit") return tool;
      changed = true;
      return {
        ...tool,
        strict: true,
        parameters: strictEditSchema(tool.parameters),
      };
    });

    return changed ? { ...event.payload, tools } : undefined;
  });

  pi.on("tool_result", (event) => {
    if (event.toolName !== "edit" || !event.isError) return;
    const error = textContent(event.content);
    if (!/validation failed|edits(?:\.|\s)|json/i.test(error)) return;

    return {
      content: [
        ...event.content,
        {
          type: "text" as const,
          text: "Owl runtime validation: this edit changed no file. Retry with a schema-valid edits array or use write, then verify the resulting file before claiming completion.",
        },
      ],
      isError: true,
    };
  });
}
