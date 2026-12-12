import type {
  AiDraftRequirement, AiStatus, AiTestSuggestion, ProjectRules, Report, RunRecord, SavoSkillInfo, SculptModule, SpecDocument, SpecSummary,
} from "./types";

interface ProblemDetails {
  title?: string;
  detail?: string;
  errors?: Record<string, string[]>;
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(path, {
    ...init,
    headers: { "Content-Type": "application/json", ...(init?.headers ?? {}) },
  });
  if (!res.ok) {
    let message = `Request failed (${res.status})`;
    try {
      const problem = (await res.json()) as ProblemDetails;
      const fieldErrors = problem.errors
        ? Object.values(problem.errors).flat().join(" ")
        : "";
      message = [problem.detail, fieldErrors].filter(Boolean).join(" ") || problem.title || message;
    } catch { /* keep default message */ }
    throw new Error(message);
  }
  if (res.status === 204) return undefined as T;
  return (await res.json()) as T;
}

export const api = {
  workspace: () => request<{ root: string; initialised: boolean; name: string }>("/api/v1/workspace"),
  listSpecs: () => request<SpecSummary[]>("/api/v1/specifications"),
  createSpec: (title: string) =>
    request<SpecSummary>("/api/v1/specifications", {
      method: "POST",
      body: JSON.stringify({ title, description: "" }),
    }),
  getSpec: (id: string) => request<SpecDocument>(`/api/v1/specifications/${encodeURIComponent(id)}`),
  saveSpec: (doc: SpecDocument, clientSeq?: number) =>
    request<SpecDocument>(`/api/v1/specifications/${encodeURIComponent(doc.id)}`, {
      method: "PUT",
      body: JSON.stringify({
        title: doc.title, description: doc.description ?? "", nodes: doc.nodes, clientSeq,
        projectRules: doc.projectRules ?? { runtimes: [], libraries: [], tools: [], skills: [], notes: "" },
      }),
    }),
  deleteSpec: (id: string) =>
    request<void>(`/api/v1/specifications/${encodeURIComponent(id)}`, { method: "DELETE" }),
  report: () => request<Report>("/api/v1/report"),
  runTests: () => request<RunRecord>("/api/v1/runs", { method: "POST", body: "{}" }),
  getRun: (id: string) => request<RunRecord>(`/api/v1/runs/${encodeURIComponent(id)}`),
  aiStatus: () => request<AiStatus>("/api/v1/ai/status"),
  opencodeSignin: () =>
    request<{ launched: boolean; browserOpened: boolean; instructions: string }>("/api/v1/ai/opencode-signin", { method: "POST", body: "{}" }),
  aiModels: () => request<string[]>("/api/v1/ai/models"),
  saveAiConfig: (cfg: { enabled: boolean; provider: string; model?: string | null; baseUrl?: string | null; apiKeyEnv?: string | null; apiKey?: string | null }) =>
    request<unknown>("/api/v1/ai/config", { method: "PUT", body: JSON.stringify(cfg) }),
  aiChat: (messages: { role: string; content: string }[]) =>
    request<{ reply: string }>("/api/v1/ai/chat", { method: "POST", body: JSON.stringify({ messages }) }),
  aiSuggestCriteria: (specId: string, requirementId: string) =>
    request<{ criteria: string[] }>("/api/v1/ai/suggest-criteria", {
      method: "POST", body: JSON.stringify({ specId, requirementId }),
    }),
  aiDraftRequirement: (prompt: string, specId?: string) =>
    request<AiDraftRequirement>("/api/v1/ai/draft-requirement", {
      method: "POST", body: JSON.stringify({ prompt, specId }),
    }),
  aiSuggestTests: (specId: string, requirementId: string) =>
    request<AiTestSuggestion>("/api/v1/ai/suggest-tests", {
      method: "POST", body: JSON.stringify({ specId, requirementId }),
    }),
  aiExplainFailures: () =>
    request<{ explanation: string }>("/api/v1/ai/explain-failures", { method: "POST", body: "{}" }),
  aiSuggestProjectRules: (specId: string) =>
    request<ProjectRules>("/api/v1/ai/suggest-project-rules", {
      method: "POST", body: JSON.stringify({ specId }),
    }),
  aiSuggestRequirements: (specId: string, groupId: string) =>
    request<{ requirements: AiDraftRequirement[] }>("/api/v1/ai/suggest-requirements", {
      method: "POST", body: JSON.stringify({ specId, groupId }),
    }),
  aiSuggestGroups: (specId: string, groupId: string) =>
    request<{ groups: AiDraftRequirement[] }>("/api/v1/ai/suggest-groups", {
      method: "POST", body: JSON.stringify({ specId, groupId }),
    }),
  aiSuggestText: (prompt: string, specId?: string) =>
    request<{ text: string }>("/api/v1/ai/suggest-text", {
      method: "POST", body: JSON.stringify({ prompt, specId }),
    }),
  savoSkills: () => request<SavoSkillInfo[]>("/api/v1/savo/skills"),
  aiSculpt: (overview: string, signal?: AbortSignal) =>
    request<{ modules: SculptModule[] }>("/api/v1/ai/sculpt", {
      method: "POST", body: JSON.stringify({ overview }), signal,
    }),
  /** Streaming sculpt: progress events as planner/module agents complete, then the result. */
  aiSculptStream: async (
    overview: string,
    signal: AbortSignal,
    onProgress: (ev: { type: string; index?: number | null; total?: number | null; title?: string | null; failed?: boolean; titles?: string[] | null }) => void,
  ): Promise<SculptModule[]> => {
    const res = await fetch(`/api/v1/ai/sculpt/stream?overview=${encodeURIComponent(overview)}`, { signal });
    if (!res.ok || !res.body) {
      let msg = `Request failed (${res.status})`;
      try { const p = await res.json() as { detail?: string; title?: string }; msg = p.detail ?? p.title ?? msg; } catch { /* keep default */ }
      throw new Error(msg);
    }
    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    let buffer = "";
    let pending = "";
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      buffer += decoder.decode(value, { stream: true });
      const lines = buffer.split("\n");
      buffer = lines.pop() ?? "";
      for (const line of lines) {
        if (!line.trim() && !pending) continue;
        pending = pending ? `${pending}\n${line}` : line;
        let ev: { type: string; modules?: SculptModule[]; message?: string };
        try {
          ev = JSON.parse(pending) as { type: string; modules?: SculptModule[]; message?: string };
        } catch {
          continue; // incomplete JSON chunk — wait for the rest of the line
        }
        pending = "";
        if (ev.type === "result") return ev.modules ?? [];
        if (ev.type === "error") throw new Error(ev.message ?? "Sculpt failed.");
        onProgress(ev);
      }
    }
    throw new Error("Sculpting ended without a result — try again.");
  },
  aiImprove: (currentText: string, instruction: string, context?: string) =>
    request<{ suggestedText: string }>("/api/v1/ai/improve", {
      method: "POST", body: JSON.stringify({ currentText, instruction, context }),
    }),
  confirmManual: (specId: string, requirementId: string, confirmed: boolean) =>
    request<SpecDocument>(
      `/api/v1/specifications/${encodeURIComponent(specId)}/requirements/${encodeURIComponent(requirementId)}/manual-confirmation`,
      { method: "POST", body: JSON.stringify({ confirmed }) },
    ),
};
