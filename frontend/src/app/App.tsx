import { useCallback, useEffect, useRef, useState } from "react";
import type { AiDraftRequirement, ProjectRules, Report, SpecDocument, SpecSummary } from "../types";
import { api } from "../api";
import { Editor } from "../features/editor/Editor";
import { ReportView } from "../features/report/ReportView";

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
        <button className="btn-primary" onClick={() => void runTests()} disabled={running}>
          {running ? "Running…" : "Run Tests"}
        </button>
      </header>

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
              <h1>No specifications yet</h1>
              <p>Create your first specification to start defining what this software must do.</p>
              <p><button className="btn-primary" onClick={() => void createSpec()}>+ New specification</button></p>
              <p className="muted">Tip: add <code>[SpecificationTest(&quot;USR-001-A&quot;)]</code> to your .NET tests, then press “Run tests”.</p>
            </div>
          )}
        </div>
      </main>
    </div>
  );
}
