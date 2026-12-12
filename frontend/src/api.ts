import type {
  Report, RunRecord, SpecDocument, SpecSummary,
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
  saveSpec: (doc: SpecDocument) =>
    request<SpecDocument>(`/api/v1/specifications/${encodeURIComponent(doc.id)}`, {
      method: "PUT",
      body: JSON.stringify({ title: doc.title, description: doc.description ?? "", nodes: doc.nodes }),
    }),
  deleteSpec: (id: string) =>
    request<void>(`/api/v1/specifications/${encodeURIComponent(id)}`, { method: "DELETE" }),
  report: () => request<Report>("/api/v1/report"),
  runTests: () => request<RunRecord>("/api/v1/runs", { method: "POST", body: "{}" }),
  getRun: (id: string) => request<RunRecord>(`/api/v1/runs/${encodeURIComponent(id)}`),
  confirmManual: (specId: string, requirementId: string, confirmed: boolean) =>
    request<SpecDocument>(
      `/api/v1/specifications/${encodeURIComponent(specId)}/requirements/${encodeURIComponent(requirementId)}/manual-confirmation`,
      { method: "POST", body: JSON.stringify({ confirmed }) },
    ),
};
