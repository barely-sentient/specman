import { useCallback, useEffect, useRef, useState } from "react";
import type { AiDraftRequirement, ProjectRules, Report, SpecDocument, SpecSummary } from "../types";
import { api } from "../api";
import { Editor } from "../features/editor/Editor";
import { ReportView } from "../features/report/ReportView";
import { KICKOFF_PROMPT, OPENCODE_MCP_SNIPPET } from "../agentPrompt";

/** Simple model picker: text input with a dropdown list anchored directly beneath it. */
function ModelPicker({ value, models, onChange }: {
  value: string;
  models: string[];
  onChange: (v: string) => void;
}) {
  const [open, setOpen] = useState(false);
  // Match loosely: ignore opencode/ and opencode-go/ prefixes on either side,
  // since the CLI form ("opencode/muse-ember-1.1-free") differs from bare API ids.
  const norm = (s: string) => s.trim().toLowerCase().replace(/^opencode(-go)?\//, "");
  const query = norm(value);
  const filtered = query
    ? models.filter((m) => norm(m).includes(query) || m.toLowerCase().includes(query))
    : models;
  return (
    <div className="ai-combo">
      <input
        className="ai-input"
        value={value}
        placeholder="Model — e.g. muse-ember-1.1-free, kimi-k3, llama3.1"
        aria-label="AI model"
        autoComplete="off"
        onChange={(e) => { onChange(e.target.value); setOpen(true); }}
        onFocus={() => setOpen(true)}
        onBlur={() => setOpen(false)}
      />
      <span className="ai-combo-caret" aria-hidden>▾</span>
      {open && filtered.length > 0 && (
        <ul className="ai-combo-list" role="listbox">
          {filtered.map((m) => (
            <li key={m}>
              <button
                type="button"
                role="option"
                aria-selected={m === value}
                className="ai-combo-item"
                onMouseDown={(e) => { e.preventDefault(); onChange(m); setOpen(false); }}
              >
                {m}
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

const AI_PROVIDERS = [
  { value: "opencode-cli", label: "OpenCode CLI — sign in once, no API key" },
  { value: "opencode-go", label: "OpenCode Go (API key)" },
  { value: "opencode-zen", label: "OpenCode Zen (API key)" },
  { value: "ollama", label: "Ollama (on my computer)" },
  { value: "openai", label: "OpenAI (API key)" },
  { value: "openai-compatible", label: "Other AI service (custom address)" },
];

function nextRequirementId(doc: SpecDocument): string {
  const words = doc.id.split("-").filter(Boolean);
  const prefix = words.length <= 1
    ? (words[0] ?? "SPEC").slice(0, 4).toUpperCase()
    : words.map((w) => (w[0] ?? "").toUpperCase()).join("");
  let max = 0;
  const walk = (nodes: SpecDocument["nodes"]) => {
    for (const n of nodes) {
      if (n.type === "requirement") {
        const m = new RegExp(`^${prefix}-(\\d+)$`, "i").exec(n.id);
        if (m) max = Math.max(max, parseInt(m[1] ?? "0", 10));
      } else walk(n.children);
    }
  };
  walk(doc.nodes);
  return `${prefix}-${String(max + 1).padStart(3, "0")}`;
}

function nextCriterionId(reqId: string, existing: string[]): string {
  const used = new Set(existing.map((id) => id.slice(reqId.length + 1).toUpperCase()));
  for (let code = 65; code <= 90; code++) {
    const ch = String.fromCharCode(code);
    if (!used.has(ch)) return `${reqId}-${ch}`;
  }
  return `${reqId}-${existing.length + 1}`;
}

type View = "document" | "report";
type SaveState = "idle" | "saving" | "saved" | "error";

export function App() {
  const [projectName, setProjectName] = useState("Project");
  const [specs, setSpecs] = useState<SpecSummary[]>([]);
  const [doc, setDoc] = useState<SpecDocument | null>(null);
  const [report, setReport] = useState<Report | null>(null);
  const [view, setView] = useState<View>("document");
  const [saveState, setSaveState] = useState<SaveState>("idle");
  const [saveError, setSaveError] = useState<string | null>(null);
  const [running, setRunning] = useState(false);
  const [banner, setBanner] = useState<{ kind: "ok" | "bad"; text: string } | null>(null);
  const [focusReqId, setFocusReqId] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [armedDeleteSpec, setArmedDeleteSpec] = useState<string | null>(null);
  const [focusGroupId, setFocusGroupId] = useState<string | null>(null);
  const [selected, setSelected] = useState<{ kind: "group" | "requirement"; id: string } | null>(null);
  const [showAiSettings, setShowAiSettings] = useState(false);
  const [aiProvider, setAiProvider] = useState("opencode-cli");
  const [aiModel, setAiModel] = useState("");
  const [aiBaseUrl, setAiBaseUrl] = useState("");
  const [aiApiKey, setAiApiKey] = useState("");
  const [aiModels, setAiModels] = useState<string[]>([]);
  const [aiMsg, setAiMsg] = useState<string | null>(null);
  const [aiBusy, setAiBusy] = useState(false);
  const [startIdea, setStartIdea] = useState("");
  const [showAgentPrompt, setShowAgentPrompt] = useState(false);
  const [promptCopied, setPromptCopied] = useState(false);

  useEffect(() => {
    if (!showAgentPrompt) return;
    const onKey = (e: KeyboardEvent) => { if (e.key === "Escape") setShowAgentPrompt(false); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [showAgentPrompt]);

  function copyPrompt() {
    void navigator.clipboard?.writeText(KICKOFF_PROMPT).then(() => {
      setPromptCopied(true);
      window.setTimeout(() => setPromptCopied(false), 1800);
    }).catch(() => { /* clipboard unavailable — user can select the text manually */ });
  }
  const [theme, setTheme] = useState<string>(() => {
    try {
      return localStorage.getItem("specman-theme")
        ?? (window.matchMedia?.("(prefers-color-scheme: dark)").matches ? "dark" : "light");
    } catch { return "light"; }
  });

  useEffect(() => {
    document.documentElement.dataset.theme = theme;
    try { localStorage.setItem("specman-theme", theme); } catch { /* private mode */ }
  }, [theme]);

  const docRef = useRef<SpecDocument | null>(null);
  const saveTimer = useRef<number | undefined>(undefined);
  const savingRef = useRef(false);
  const dirtyRef = useRef(false);

  const refreshReport = useCallback(async () => {
    try { setReport(await api.report()); } catch { /* report is auxiliary */ }
  }, []);

  const refreshSpecs = useCallback(async () => {
    try { setSpecs(await api.listSpecs()); } catch { /* ignore */ }
  }, []);

  const loadSpec = useCallback(async (id: string) => {
    const loaded = await api.getSpec(id);
    docRef.current = loaded;
    dirtyRef.current = false;
    setDoc(loaded);
  }, []);

  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        const ws = await api.workspace();
        if (cancelled) return;
        setProjectName(ws.name);
        const list = await api.listSpecs();
        if (cancelled) return;
        setSpecs(list);
        const first = list[0];
        if (first) await loadSpec(first.id);
        await refreshReport();
      } catch (e) {
        if (!cancelled) setLoadError(e instanceof Error ? e.message : "Could not load workspace.");
      } finally {
        if (!cancelled) setLoading(false);
      }
    })();
    return () => { cancelled = true; };
  }, [loadSpec, refreshReport]);

  // Race-proof autosave:
  // - never overwrite newer local edits with a slower in-flight response,
  // - re-attempt automatically if edits arrived during a save or a save failed
  //   only when the user edits again / clicks Retry (no silent retry loop),
  // - flush via sendBeacon when the tab hides/closes so the last <700ms of work survives.
  // Monotonic per-save sequence (wall-clock seeded so it survives page reloads);
  // the server ignores any save that is not newer than the last one it applied.
  const seqRef = useRef(0);
  const nextSeq = useCallback(() => {
    seqRef.current = Math.max(Date.now(), seqRef.current + 1);
    return seqRef.current;
  }, []);

  const flushSave = useCallback(async () => {
    const current = docRef.current;
    if (!current || !dirtyRef.current || savingRef.current) return;
    savingRef.current = true;
    setSaveState("saving");
    let failed = false;
    try {
      const saved = await api.saveSpec(current, nextSeq());
      if (docRef.current === current) {
        // No edits arrived during the request: adopt the server's copy (new revision).
        docRef.current = saved;
        dirtyRef.current = false;
        setDoc(saved);
        setSaveState("saved");
        setSaveError(null);
      } else {
        // User kept typing during the save. Their newer document stays dirty and the
        // finally-block below re-saves it — never clobber it with this older response.
        setSaveState("saving");
      }
      void refreshReport();
      void refreshSpecs();
    } catch (e) {
      failed = true;
      setSaveState("error");
      setSaveError(e instanceof Error ? e.message : "Save failed.");
    } finally {
      savingRef.current = false;
      // Edits arrived during a successful save -> save again right away.
      // On failure: don't loop; the Retry button (and the next edit) re-attempts.
      if (dirtyRef.current && !failed) scheduleSave();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [refreshReport, refreshSpecs]);

  // Max-wait debounce: schedule once per burst — later keystrokes do NOT postpone it.
  // (Continuous typing must still trigger saves every ~700ms, not starve forever.)
  // flushSave reads the latest docRef at fire time, so nothing typed in between is missed.
  function scheduleSave() {
    if (saveTimer.current) return;
    saveTimer.current = window.setTimeout(() => {
      saveTimer.current = undefined;
      void flushSave();
    }, 700);
  }

  const beaconSave = useCallback(() => {
    const current = docRef.current;
    if (!current || !dirtyRef.current) return;
    const payload = JSON.stringify({
      title: current.title,
      description: current.description ?? "",
      nodes: current.nodes,
      clientSeq: nextSeq(),
      projectRules: current.projectRules ?? { runtimes: [], libraries: [], tools: [], skills: [], notes: "" },
    });
    navigator.sendBeacon(
      `/api/v1/specifications/${encodeURIComponent(current.id)}/save`,
      new Blob([payload], { type: "application/json" }),
    );
    dirtyRef.current = false;
  }, [nextSeq]);

  useEffect(() => {
    const onPageHide = () => { window.clearTimeout(saveTimer.current); saveTimer.current = undefined; beaconSave(); };
    const onVisibility = () => { if (document.visibilityState === "hidden") onPageHide(); };
    const onFocusOut = () => {
      if (!dirtyRef.current) return;
      window.clearTimeout(saveTimer.current);
      saveTimer.current = undefined;
      void flushSave();
    };
    window.addEventListener("pagehide", onPageHide);
    document.addEventListener("visibilitychange", onVisibility);
    window.addEventListener("focusout", onFocusOut);
    return () => {
      window.removeEventListener("pagehide", onPageHide);
      document.removeEventListener("visibilitychange", onVisibility);
      window.removeEventListener("focusout", onFocusOut);
    };
  }, [beaconSave, flushSave]);

  function handleChange(next: SpecDocument) {
    docRef.current = next;
    dirtyRef.current = true;
    setDoc(next);
    setSaveState("saving");
    scheduleSave();
  }

  async function handleConfirmManual(requirementId: string, confirmed: boolean) {
    if (!doc) return;
    try {
      const saved = await api.confirmManual(doc.id, requirementId, confirmed);
      docRef.current = saved;
      dirtyRef.current = false;
      setDoc(saved);
      setSaveState("saved");
      await refreshReport();
    } catch (e) {
      setBanner({ kind: "bad", text: e instanceof Error ? e.message : "Could not update manual confirmation." });
    }
  }

  async function loadAiSettings() {
    try {
      const s = await api.aiStatus();
      setAiProvider(s.provider);
      setAiModel(s.model ?? "");
      setAiBaseUrl(s.baseUrl ?? "");
      setAiModels(s.models);
      setAiMsg(s.message);
    } catch (e) {
      setAiMsg(e instanceof Error ? e.message : "Could not load AI settings.");
    }
  }

  async function saveAiSettings() {
    setAiBusy(true);
    setAiMsg(null);
    try {
      await api.saveAiConfig({
        enabled: true,
        provider: aiProvider,
        model: aiModel.trim() || null,
        baseUrl: aiBaseUrl.trim() || null,
        apiKeyEnv: null,
        apiKey: aiApiKey.trim() || null,
      });
      setAiApiKey("");
      const s = await api.aiStatus();
      setAiModels(s.models);
      setAiMsg(s.reachable
        ? `Connected ✓ — ${s.provider} can see ${s.models.length} model(s)${s.model ? `, using ${s.model}` : ""}.`
        : s.message);
    } catch (e) {
      setAiMsg(e instanceof Error ? e.message : "Could not save AI settings.");
    } finally {
      setAiBusy(false);
    }
  }

  async function startWithAi() {
    const idea = startIdea.trim();
    if (!idea) return;
    setBanner(null);
    try {
      const created = await api.createSpec(idea.slice(0, 60));
      await refreshSpecs();
      await loadSpec(created.id);
      setView("document");
      // Best-effort AI setup: fill project info + draft the first requirement for review.
      try {
        const rules = await api.aiSuggestProjectRules(created.id);
        applyRules(rules);
      } catch { /* user can fill project info by hand */ }
      try {
        const draft = await api.aiDraftRequirement(idea, created.id);
        if (draft.title) insertDraft(draft);
      } catch { /* user can write the first requirement by hand */ }
      setStartIdea("");
    } catch (e) {
      setBanner({ kind: "bad", text: e instanceof Error ? e.message : "Could not start your specification." });
    }
  }

  async function createSpec() {
    try {
      const created = await api.createSpec("Untitled specification");
      await refreshSpecs();
      setView("document");
      await loadSpec(created.id);
    } catch (e) {
      setBanner({ kind: "bad", text: e instanceof Error ? e.message : "Could not create specification." });
    }
  }

  async function deleteSpec(id: string) {
    if (armedDeleteSpec !== id) {
      setArmedDeleteSpec(id);
      setTimeout(() => setArmedDeleteSpec((cur) => (cur === id ? null : cur)), 2600);
      return;
    }
    setArmedDeleteSpec(null);
    await api.deleteSpec(id);
    const list = await api.listSpecs();
    setSpecs(list);
    if (doc?.id === id) {
      if (list[0]) await loadSpec(list[0].id);
      else { setDoc(null); docRef.current = null; }
    }
    await refreshReport();
  }

  async function runTests() {
    setRunning(true);
    setBanner(null);
    try {
      // Flush pending edits first so the run is against the current revision.
      if (dirtyRef.current) {
        window.clearTimeout(saveTimer.current);
        await flushSave();
      }
      const run = await api.runTests();
      await refreshReport();
      const regressions = report?.regressions.length ?? 0;
      const blocked = run.projects.filter((p) => p.status === "blocked").length;
      if (run.failedCount > 0 || blocked > 0 || run.results.length === 0 || run.outcome === "blocked") {
        setBanner({
          kind: "bad",
          text: `Run finished: ${run.passedCount} passed, ${run.failedCount} failed${blocked ? `, ${blocked} blocked project(s)` : ""}${regressions ? ` — ${regressions} regression(s) detected` : ""}. See the report for details.`,
        });
      } else {
        setBanner({ kind: "ok", text: `Run finished: ${run.passedCount} passed, 0 failed (${run.results.length} tests).` });
      }
    } catch (e) {
      setBanner({ kind: "bad", text: e instanceof Error ? e.message : "Test run failed to start." });
    } finally {
      setRunning(false);
    }
  }

  function applyCriteria(requirementId: string, descriptions: string[]) {
    const current = docRef.current;
    if (!current || descriptions.length === 0) return;
    const next = structuredClone(current) as SpecDocument;
    const findReq = (nodes: SpecDocument["nodes"]): SpecDocument["nodes"][number] | null => {
      for (const n of nodes) {
        if (n.type === "requirement" && n.id === requirementId) return n;
        if (n.type === "group") { const f = findReq(n.children); if (f) return f; }
      }
      return null;
    };
    const req = findReq(next.nodes);
    if (req?.type !== "requirement") return;
    for (const description of descriptions) {
      req.acceptanceCriteria.push({
        id: nextCriterionId(req.id, req.acceptanceCriteria.map((c) => c.id)),
        description,
      });
    }
    handleChange(next);
  }

  function applyRules(rules: ProjectRules) {
    const current = docRef.current;
    if (!current) return;
    const next = structuredClone(current) as SpecDocument;
    next.projectRules = rules;
    handleChange(next);
    setBanner({ kind: "ok", text: "Project rules updated — they autosave like everything else." });
  }

  function insertDraft(draft: AiDraftRequirement, groupId?: string) {
    const current = docRef.current;
    if (!current || !draft.title) return;
    const next = structuredClone(current) as SpecDocument;
    const reqId = nextRequirementId(next);
    const req: Extract<SpecDocument["nodes"][number], { type: "requirement" }> = {
      type: "requirement",
      id: reqId,
      title: draft.title,
      description: draft.description ?? "",
      verificationMode: "automated",
      acceptanceCriteria: [],
    };
    for (const description of draft.criteria)
      req.acceptanceCriteria.push({
        id: nextCriterionId(reqId, req.acceptanceCriteria.map((c) => c.id)),
        description,
      });
    const findGroup = (nodes: SpecDocument["nodes"]): Extract<SpecDocument["nodes"][number], { type: "group" }> | null => {
      for (const n of nodes) {
        if (n.type !== "group") continue;
        if (groupId && n.id === groupId) return n;
        const inner = findGroup(n.children);
        if (inner) return inner;
      }
      return null;
    };
    const targetGroup = (groupId ? findGroup(next.nodes) : null)
      ?? next.nodes.find((n) => n.type === "group");
    if (targetGroup?.type === "group") targetGroup.children.push(req);
    else next.nodes.push(req);
    handleChange(next);
    setBanner({ kind: "ok", text: `Inserted drafted requirement ${reqId}. It autosaves like any other edit.` });
  }

  function addRequirementToGroup(groupId: string) {
    const current = docRef.current;
    if (!current) return;
    const next = structuredClone(current) as SpecDocument;
    const reqId = nextRequirementId(next);
    const findGroup = (nodes: SpecDocument["nodes"]): Extract<SpecDocument["nodes"][number], { type: "group" }> | null => {
      for (const n of nodes) {
        if (n.type !== "group") continue;
        if (n.id === groupId) return n;
        const inner = findGroup(n.children);
        if (inner) return inner;
      }
      return null;
    };
    const group = findGroup(next.nodes);
    if (!group) return;
    group.children.push({
      type: "requirement", id: reqId, title: "", description: "",
      verificationMode: "automated", acceptanceCriteria: [],
    });
    handleChange(next);
    setSelected({ kind: "requirement", id: reqId });
    setFocusGroupId(null);
    setFocusReqId(reqId);
  }

  function openRequirement(specId: string, requirementId: string) {
    setView("document");
    if (doc?.id !== specId) {
      void loadSpec(specId).then(() => setFocusReqId(requirementId));
    } else {
      setFocusReqId(requirementId);
    }
  }

  if (loading) return <div className="empty-state"><h1>Specman</h1><p>Loading workspace…</p></div>;
  if (loadError) return <div className="empty-state"><h1>Could not load workspace</h1><p>{loadError}</p></div>;

  return (
    <div className="layout">
            <header className="topbar">
        <div className="wordmark"><span className="project-mark">S</span> Specman</div>
        <nav className="topbar-nav" aria-label="View">
          <button className={view === "document" ? "active" : ""} onClick={() => setView("document")} aria-pressed={view === "document"}>Document</button>
          <button className={view === "report" ? "active" : ""} onClick={() => { setView("report"); void refreshReport(); }} aria-pressed={view === "report"}>Report</button>
        </nav>
        <div className="topbar-spacer" />
        {saveState === "error" ? (
          <span className="save-state error" role="alert">
            Not saved yet{saveError ? `: ${saveError}` : ""}
            <button className="btn-ghost save-retry" onClick={() => void flushSave()}>Retry save</button>
          </span>
        ) : (
          <span className="save-state" role="status">
            {saveState === "saving" ? "Saving…"
              : saveState === "saved" && doc ? `Saved · revision ${doc.revision}`
              : ""}
          </span>
        )}
        <button
          className="theme-btn"
          onClick={() => setTheme((t) => (t === "dark" ? "light" : "dark"))}
          aria-label="Toggle dark mode" title="Toggle dark mode"
        >
          {theme === "dark" ? "☀" : "☾"}
        </button>
        <button
          className={`btn-ghost ${showAiSettings ? "active-toggle" : ""}`}
          onClick={() => { setShowAiSettings((v) => !v); if (!showAiSettings) void loadAiSettings(); }}
          aria-expanded={showAiSettings}
        >
          AI settings
        </button>
        <button className="btn-ghost" onClick={() => setShowAgentPrompt(true)}>
          Agent prompt
        </button>
        <button className="btn-primary" onClick={() => void runTests()} disabled={running}>
          {running ? "Running…" : "Run Tests"}
        </button>
      </header>

      {showAiSettings && (
        <section className="ai-settings-strip" aria-label="AI settings">
          <div className="ai-settings-grid">
            <div className="rules-field">
              <label htmlFor="ai-provider-select">AI service</label>
              <select id="ai-provider-select" className="mini ai-full" value={aiProvider}
                onChange={(e) => setAiProvider(e.target.value)}>
                {AI_PROVIDERS.map((p) => <option key={p.value} value={p.value}>{p.label}</option>)}
              </select>
            </div>
            <div className="rules-field">
              <label>Model</label>
              <ModelPicker value={aiModel} models={aiModels} onChange={setAiModel} />
              <span className="muted">
                {aiProvider === "opencode-go"
                  ? "Go catalogue only (e.g. kimi-k3). Free models like muse-ember-1.1-free belong to Zen/CLI — Specman retries those via Zen automatically."
                  : aiProvider === "opencode-zen"
                    ? "Zen includes free models (e.g. muse-ember-1.1-free) and paid ones."
                    : aiProvider === "opencode-cli"
                      ? "Leave blank to auto-pick a free model, or type provider/model e.g. opencode-go/kimi-k3."
                      : "Type the exact model id from your provider."}
                {aiModels.length === 0 && " No models loaded yet — click Save & test to fetch this provider's model list, or type the exact id."}
              </span>
            </div>
            {(aiProvider === "ollama" || aiProvider === "openai-compatible") && (
              <div className="rules-field">
                <label>Address</label>
                <input className="ai-input" value={aiBaseUrl} placeholder="http://localhost:11434"
                  aria-label="AI base URL" onChange={(e) => setAiBaseUrl(e.target.value)} />
              </div>
            )}
            {aiProvider !== "opencode-cli" && aiProvider !== "ollama" && (
              <div className="rules-field">
                <label>API key <span className="hint">(optional — saved on this computer only)</span></label>
                <input className="ai-input" type="password" value={aiApiKey} placeholder="Paste key, or leave blank to use env var"
                  aria-label="API key" autoComplete="off" onChange={(e) => setAiApiKey(e.target.value)} />
              </div>
            )}
          </div>
          <div className="ai-settings-actions">
            <button className="btn-primary" onClick={() => void saveAiSettings()} disabled={aiBusy}>
              {aiBusy ? "Checking…" : "Save & test"}
            </button>
            <button className="btn-ghost" onClick={() => setShowAiSettings(false)}>Close</button>
            {aiMsg && <span className="muted" role="status">{aiMsg}</span>}
          </div>
        </section>
      )}

      <div className="doc-chips" aria-label="Documents">
        {specs.map((s) => (
          <span key={s.id} className={`doc-chip ${doc?.id === s.id ? "active" : ""}`}>
            <button
              className="chip-main"
              onClick={() => { setView("document"); if (s.id !== doc?.id) void loadSpec(s.id); }}
            >
              {s.title}
            </button>
            <button
              className={`chip-x ${armedDeleteSpec === s.id ? "armed" : ""}`}
              title="Delete specification"
              aria-label={`Delete ${s.title}`}
              onClick={() => void deleteSpec(s.id)}
            >
              {armedDeleteSpec === s.id ? "sure?" : "×"}
            </button>
          </span>
        ))}
        <button className="doc-chip doc-chip-new" onClick={() => void createSpec()}>+ New document</button>
        <span className="muted" style={{ marginLeft: 6 }}>
          {projectName}{report ? ` · ${report.passed} of ${report.totalRequirements} requirements verified` : ""}
        </span>
      </div>

      <main className="main">

        {banner && (
          <div className={`banner ${banner.kind}`} role="alert" onClick={() => setBanner(null)} title="Dismiss">
            {banner.text}
          </div>
        )}

        <div className="scroll">
          {view === "report" ? (
            report ? (
              <ReportView report={report} onOpenRequirement={openRequirement} onRunTests={runTests} running={running} />
            ) : (
              <div className="empty-state"><p>Loading report…</p></div>
            )
          ) : doc ? (
            <Editor
              doc={doc}
              report={report}
              focusReqId={focusReqId}
              focusGroupId={focusGroupId}
              selectedId={selected?.id ?? null}
              onSelect={(kind, id) => setSelected({ kind, id })}
              onApplyCriteria={applyCriteria}
              onInsertDraft={insertDraft}
              onApplyRules={applyRules}
              onChange={handleChange}
              onConfirmManual={handleConfirmManual}
            />
          ) : (
            <div className="empty-state">
              <h1>What are you building?</h1>
              <p>Describe it in plain words. Specman will start your specification — and if AI is connected, it fills in the project info and drafts your first requirement for you to review.</p>
              <div className="start-form">
                <input
                  className="add-input"
                  value={startIdea}
                  placeholder="e.g. A programming language with a tokeniser, parser and interpreter"
                  aria-label="What are you building?"
                  onChange={(e) => setStartIdea(e.target.value)}
                  onKeyDown={(e) => { if (e.key === "Enter") void startWithAi(); }}
                />
                <button className="btn-primary" disabled={!startIdea.trim()} onClick={() => void startWithAi()}>
                  Start my specification
                </button>
              </div>
              <p><button className="btn-text" onClick={() => void createSpec()}>or start with a blank specification</button></p>
            </div>
          )}
        </div>
      </main>

      {showAgentPrompt && (
        <div className="modal-backdrop" onClick={() => setShowAgentPrompt(false)}>
          <div
            className="modal-card"
            role="dialog"
            aria-modal="true"
            aria-label="Agent kickoff prompt"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="modal-head">
              <h2>Use Specman with your AI harness</h2>
              <button className="icon-btn" onClick={() => setShowAgentPrompt(false)} aria-label="Close">✕</button>
            </div>
            <p className="muted">
              One-time wiring — tell your harness where to find Specman (OpenCode shown; any MCP client works the same way):
            </p>
            <pre className="ai-code modal-code">{OPENCODE_MCP_SNIPPET}</pre>
            <p className="muted" style={{ marginTop: 12 }}>
              Then paste this into OpenCode / Claude Code / Codex and replace the goal:
            </p>
            <pre className="ai-code modal-code modal-prompt">{KICKOFF_PROMPT}</pre>
            <div className="ai-actions" style={{ marginTop: 14 }}>
              <button className="btn-primary" onClick={copyPrompt}>
                {promptCopied ? "Copied ✓" : "Copy prompt"}
              </button>
              <button className="btn-ghost" onClick={() => setShowAgentPrompt(false)}>Close</button>
              <span className="muted">Esc or click outside to close. Canonical copy: `savo read specman workflow/paste-prompt.md`</span>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
