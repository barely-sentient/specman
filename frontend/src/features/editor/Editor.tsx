import { useEffect, useMemo, useRef, useState } from "react";
import type {
  AiDraftRequirement, GroupNode, ProjectRules, Report, RequirementNode, SpecDocument, SpecNode,
} from "../../types";
import { EMPTY_RULES, STATE_LABELS } from "../../types";
import { RichText } from "../../shared/richText";
import { api } from "../../api";

interface EditorProps {
  doc: SpecDocument;
  report: Report | null;
  focusReqId: string | null;
  focusGroupId: string | null;
  selectedId: string | null;
  onSelect: (kind: "group" | "requirement", id: string) => void;
  onApplyCriteria: (requirementId: string, descriptions: string[]) => void;
  onInsertDraft: (draft: AiDraftRequirement, groupId?: string) => void;
  onApplyRules: (rules: ProjectRules) => void;
  onChange: (doc: SpecDocument) => void;
  onConfirmManual: (requirementId: string, confirmed: boolean) => Promise<void>;
}

export function StatePill({ state }: { state: string }) {
  return <span className={`pill ${state}`}><span className={`dot ${state}`} />{STATE_LABELS[state] ?? state}</span>;
}

/** Segmented verification bar for a module: green/red/amber slices by requirement state. */
function SegBar({ counts }: { counts: Record<string, number> }) {
  const entries = Object.entries(counts).filter(([, n]) => n > 0);
  const total = entries.reduce((a, [, n]) => a + n, 0);
  if (total === 0) return null;
  return (
    <div className="seg-bar" role="img" aria-label={`${counts.passed ?? 0} of ${total} requirements passed`}>
      {entries.map(([state, n]) => (
        <span key={state} className={`seg ${state}`} style={{ width: `${(100 * n) / total}%` }} />
      ))}
    </div>
  );
}

function allNodes(nodes: SpecNode[]): SpecNode[] {
  const out: SpecNode[] = [];
  for (const n of nodes) {
    out.push(n);
    if (n.type === "group") out.push(...allNodes(n.children));
  }
  return out;
}

const findNode = (list: SpecNode[], id: string): SpecNode | null =>
  allNodes(list).find((n) => n.id === id) ?? null;

function findParentList(list: SpecNode[], id: string): SpecNode[] | null {
  if (list.some((n) => n.id === id)) return list;
  for (const n of list) {
    if (n.type === "group") {
      const found = findParentList(n.children, id);
      if (found) return found;
    }
  }
  return null;
}

interface GroupRef { id: string; label: string }
function flattenGroups(list: SpecNode[], prefix = ""): GroupRef[] {
  const out: GroupRef[] = [];
  for (const n of list) {
    if (n.type === "group") {
      out.push({ id: n.id, label: `${prefix}${n.title || "Untitled group"}` });
      out.push(...flattenGroups(n.children, `${prefix}${n.title || "Untitled group"} / `));
    }
  }
  return out;
}

function prefixFor(specId: string): string {
  const words = specId.split("-").filter(Boolean);
  if (words.length === 0) return "SPEC";
  if (words.length === 1) return (words[0] ?? "SPEC").slice(0, 4).toUpperCase();
  return words.map((w) => (w[0] ?? "").toUpperCase()).join("");
}

function nextRequirementId(doc: SpecDocument): string {
  const prefix = prefixFor(doc.id);
  let max = 0;
  for (const n of allNodes(doc.nodes)) {
    if (n.type !== "requirement") continue;
    const m = new RegExp(`^${prefix}-(\\d+)$`, "i").exec(n.id);
    if (m) max = Math.max(max, parseInt(m[1] ?? "0", 10));
  }
  return `${prefix}-${String(max + 1).padStart(3, "0")}`;
}

function nextCriterionId(req: RequirementNode): string {
  const used = new Set(req.acceptanceCriteria.map((c) => c.id.slice(req.id.length + 1).toUpperCase()));
  for (let code = 65; code <= 90; code++) {
    const ch = String.fromCharCode(code);
    if (!used.has(ch)) return `${req.id}-${ch}`;
  }
  return `${req.id}-${req.acceptanceCriteria.length + 1}`;
}

function newGroupId(): string {
  return `grp-${Math.random().toString(16).slice(2, 10)}`;
}

function shortTestName(full: string): string {
  const parts = full.split(".");
  return parts.slice(-2).join(".");
}

/** Comma-separated list field with local draft state (commits on blur/Enter, so typing commas feels natural). */
function RulesListField({ label, hint, values, placeholder, onCommit }: {
  label: string;
  hint: string;
  values: string[];
  placeholder: string;
  onCommit: (values: string[]) => void;
}) {
  const [draft, setDraft] = useState<string | null>(null);
  const shown = draft ?? values.join(", ");
  const commit = () => {
    if (draft === null) return;
    onCommit(draft.split(",").map((s) => s.trim()).filter(Boolean));
    setDraft(null);
  };
  return (
    <div className="rules-field">
      <label>{label} <span className="hint">— {hint}</span></label>
      <input
        className="ai-input"
        value={shown}
        placeholder={placeholder}
        aria-label={label}
        onChange={(e) => setDraft(e.target.value)}
        onBlur={commit}
        onKeyDown={(e) => { if (e.key === "Enter") (e.target as HTMLInputElement).blur(); }}
      />
    </div>
  );
}

/**
 * Project info (level 1): what this project is built with.
 * Humans fill it in once; AI agents read it first before touching any requirement.
 */
function ProjectInfo({ doc, onChange }: { doc: SpecDocument; onChange: (doc: SpecDocument) => void }) {
  const rules: ProjectRules = doc.projectRules ?? EMPTY_RULES;
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState<string | null>(null);
  const [suggestion, setSuggestion] = useState<ProjectRules | null>(null);

  function setRules(patch: Partial<ProjectRules>) {
    const next = structuredClone(doc) as SpecDocument;
    next.projectRules = { ...(next.projectRules ?? EMPTY_RULES), ...patch };
    onChange(next);
  }

  async function suggest() {
    setBusy(true);
    setErr(null);
    try {
      setSuggestion(await api.aiSuggestProjectRules(doc.id));
    } catch (e) {
      setErr(e instanceof Error ? e.message : "AI is not available right now. You can type these by hand.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className="rules-card" aria-label="About this project">
      <div className="rules-head">
        <h2>About this project</h2>
        <span className="muted">AI reads this first — one minute here saves a lot of explaining later.</span>
        <button className="btn-ghost rules-ai-btn" onClick={() => void suggest()} disabled={busy}>
          {busy ? "Asking AI…" : "Fill this in with AI"}
        </button>
      </div>
      <div className="rules-grid">
        <RulesListField label="Runtime" hint="what it runs on" values={rules.runtimes}
          placeholder="e.g. .NET 10, Node 20" onCommit={(v) => setRules({ runtimes: v })} />
        <RulesListField label="Tools" hint="what you build it with" values={rules.tools}
          placeholder="e.g. Docker, GitHub Actions" onCommit={(v) => setRules({ tools: v })} />
        <RulesListField label="Libraries" hint="separate with commas" values={rules.libraries}
          placeholder="e.g. Entity Framework Core, xUnit" onCommit={(v) => setRules({ libraries: v })} />
        <RulesListField label="Savo skills" hint="see savo skills fetch remote" values={rules.skills}
          placeholder="e.g. dotnet-http, ecma-vite-react" onCommit={(v) => setRules({ skills: v })} />
      </div>
      <div className="rules-field rules-notes">
        <label>Anything else AI should know first</label>
        <textarea
          className="doc-input"
          rows={2}
          value={rules.notes}
          placeholder="Conventions, things to avoid, tricky areas…"
          aria-label="Project notes"
          onChange={(e) => setRules({ notes: e.target.value })}
        />
      </div>
      {err && (
        <div role="alert">
          <p className="muted">{err}</p>
          <button className="btn-primary" onClick={() => {
            void api.opencodeSignin().then((r) => setErr(r.instructions)).catch(() => setErr("Could not open OpenCode sign-in. Run `opencode auth login` yourself, sign in, then try again."));
          }}>
            Connect OpenCode
          </button>
        </div>
      )}
      {suggestion && (
        <div className="ai-results" style={{ borderTop: "1px solid var(--line)", paddingTop: 10, marginTop: 12 }}>
          <p className="muted">AI suggests — nothing changes until you click Use:</p>
          {suggestion.runtimes.length > 0 && <p><b>Runtime:</b> {suggestion.runtimes.join(", ")}</p>}
          {suggestion.libraries.length > 0 && <p><b>Libraries:</b> {suggestion.libraries.join(", ")}</p>}
          {suggestion.tools.length > 0 && <p><b>Tools:</b> {suggestion.tools.join(", ")}</p>}
          {suggestion.skills.length > 0 && <p><b>Savo skills:</b> {suggestion.skills.join(", ")}</p>}
          {suggestion.notes && <p className="muted">{suggestion.notes}</p>}
          <div className="ai-actions">
            <button className="btn-primary" onClick={() => { setRules(suggestion); setSuggestion(null); }}>Use these</button>
            <button className="btn-ghost" onClick={() => setSuggestion(null)}>Discard</button>
          </div>
        </div>
      )}
    </section>
  );
}

/**
 * Inline AI help for one block (module / group / requirement).
 * Plain buttons; whatever the AI returns appears directly underneath,
 * where the user picks what to keep. No panels, no popovers.
 */
function InlineAi({ docId, kind, targetId, targetTitle, onApplyCriteria, onInsertDraft, onInsertGroup, onApplyText }: {
  docId: string;
  kind: "module" | "group" | "requirement";
  targetId: string;
  targetTitle: string;
  onApplyCriteria?: (descriptions: string[]) => void;
  onInsertDraft?: (draft: AiDraftRequirement) => void;
  onInsertGroup?: (title: string, description: string) => void;
  onApplyText?: (text: string) => void;
}) {
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [criteria, setCriteria] = useState<string[]>([]);
  const [drafts, setDrafts] = useState<AiDraftRequirement[]>([]);
  const [groups, setGroups] = useState<AiDraftRequirement[]>([]);
  const [textResult, setTextResult] = useState<string | null>(null);
  const [testCode, setTestCode] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  const [open, setOpen] = useState(false);
  const [connectMsg, setConnectMsg] = useState<string | null>(null);
  const [waitingConnect, setWaitingConnect] = useState(false);

  // After clicking Connect: poll until OpenCode answers, then clear the error.
  useEffect(() => {
    if (!waitingConnect) return;
    const t = window.setInterval(async () => {
      try {
        const s = await api.aiStatus();
        if (s.reachable && s.configured) {
          setWaitingConnect(false);
          setError(null);
          setConnectMsg("Connected ✓ — now click the AI button you wanted again.");
        }
      } catch { /* keep waiting; user may still be approving in the browser */ }
    }, 3000);
    return () => window.clearInterval(t);
  }, [waitingConnect]);

  async function connectOpenCode() {
    await run("connect", async () => {
      try { await api.saveAiConfig({ enabled: true, provider: "opencode-cli", model: null, baseUrl: null, apiKeyEnv: null }); } catch { /* inline AI may already be configured */ }
      const res = await api.opencodeSignin();
      setConnectMsg(res.instructions);
      setWaitingConnect(true);
    });
  }

  async function run(key: string, fn: () => Promise<void>) {
    setBusy(key);
    setError(null);
    try { await fn(); }
    catch (e) { setError(e instanceof Error ? e.message : "AI is not available right now."); }
    finally { setBusy(null); }
  }

  if (!open) {
    return (
      <div className="inline-ai">
        <button className="btn-ghost" onClick={() => setOpen(true)}>✦ AI</button>
      </div>
    );
  }

  return (
    <div className="inline-ai">
      <div className="inline-ai-actions">
        <span className="muted">✦ AI:</span>
        <button className="btn-text" onClick={() => setOpen(false)}>Hide</button>
        {kind === "module" && (
          <>
            <button className="btn-ghost" disabled={busy !== null} onClick={() => void run("groups", async () => {
              const res = await api.aiSuggestGroups(docId, targetId);
              setGroups(res.groups);
            })}>{busy === "groups" ? "Thinking…" : "Suggest groups inside"}</button>
            <button className="btn-ghost" disabled={busy !== null} onClick={() => void run("desc", async () => {
              const res = await api.aiSuggestText(
                `Write a 1-2 sentence description for the module "${targetTitle}" in this project. Plain language, no preamble.`, docId);
              setTextResult(res.text);
            })}>{busy === "desc" ? "Writing…" : "Write a description"}</button>
          </>
        )}
        {kind === "group" && (
          <>
            <button className="btn-ghost" disabled={busy !== null} onClick={() => void run("reqs", async () => {
              const res = await api.aiSuggestRequirements(docId, targetId);
              setDrafts(res.requirements);
            })}>{busy === "reqs" ? "Thinking…" : "Suggest requirements"}</button>
            <button className="btn-ghost" disabled={busy !== null} onClick={() => void run("desc", async () => {
              const res = await api.aiSuggestText(
                `Write a 1-2 sentence description for the group "${targetTitle}". Plain language, no preamble.`, docId);
              setTextResult(res.text);
            })}>{busy === "desc" ? "Writing…" : "Write a description"}</button>
          </>
        )}
        {kind === "requirement" && (
          <>
            <button className="btn-ghost" disabled={busy !== null} onClick={() => void run("crit", async () => {
              const res = await api.aiSuggestCriteria(docId, targetId);
              setCriteria(res.criteria);
            })}>{busy === "crit" ? "Thinking…" : "Suggest checklist items"}</button>
            <button className="btn-ghost" disabled={busy !== null} onClick={() => void run("tests", async () => {
              const res = await api.aiSuggestTests(docId, targetId);
              setTestCode(res.code);
            })}>{busy === "tests" ? "Writing…" : "Write the tests"}</button>
          </>
        )}
      </div>

      {error && (
        <div className="fail-detail" role="alert">
          {error}
          <div style={{ marginTop: 8 }}>
            <button className="btn-primary" disabled={busy !== null} onClick={() => void connectOpenCode()}>
              {waitingConnect ? "Waiting for you to approve in the browser…" : "Connect OpenCode"}
            </button>
          </div>
          {connectMsg && <p style={{ whiteSpace: "pre-wrap", marginTop: 8 }}>{connectMsg}</p>}
        </div>
      )}
      {!error && connectMsg && <p className="muted" style={{ whiteSpace: "pre-wrap" }}>{connectMsg}</p>}

      {textResult && onApplyText && (
        <div className="ai-results">
          <p style={{ whiteSpace: "pre-wrap" }}>{textResult}</p>
          <div className="ai-actions">
            <button className="btn-primary" onClick={() => { onApplyText(textResult); setTextResult(null); }}>Use this text</button>
            <button className="btn-ghost" onClick={() => setTextResult(null)}>Discard</button>
          </div>
        </div>
      )}

      {groups.map((g, i) => (
        <div className="ai-results" key={i} style={{ borderTop: "1px solid var(--line)", paddingTop: 8 }}>
          <p><b>{g.title}</b>{g.description ? <span className="muted"> — {g.description}</span> : null}</p>
          <button className="btn-ghost" onClick={() => {
            onInsertGroup?.(g.title, g.description);
            setGroups((prev) => prev.filter((_, j) => j !== i));
          }}>+ Add this group</button>
        </div>
      ))}

      {drafts.map((d, i) => (
        <div className="ai-results" key={i} style={{ borderTop: "1px solid var(--line)", paddingTop: 8 }}>
          <p><b>{d.title}</b></p>
          {d.description && <p className="muted">{d.description}</p>}
          <ul className="ai-bullets">{d.criteria.map((c, j) => <li key={j}>{c}</li>)}</ul>
          <button className="btn-ghost" onClick={() => {
            onInsertDraft?.(d);
            setDrafts((prev) => prev.filter((_, j) => j !== i));
          }}>+ Add this requirement</button>
        </div>
      ))}

      {criteria.length > 0 && (
        <div className="ai-results">
          <p className="muted">Nothing is saved until you click Add:</p>
          {criteria.map((c, i) => (
            <div className="ai-suggestion" key={i}>
              <span>{c}</span>
              <button className="btn-ghost" onClick={() => {
                onApplyCriteria?.([c]);
                setCriteria((prev) => prev.filter((_, j) => j !== i));
              }}>+ Add</button>
            </div>
          ))}
          <button className="btn-primary" onClick={() => { onApplyCriteria?.(criteria); setCriteria([]); }}>Add all</button>
        </div>
      )}

      {testCode && (
        <div className="ai-results">
          <pre className="ai-code">{testCode}</pre>
          <button className="btn-ghost" onClick={() => {
            void navigator.clipboard?.writeText(testCode).then(() => {
              setCopied(true);
              setTimeout(() => setCopied(false), 1600);
            });
          }}>{copied ? "Copied ✓" : "Copy code"}</button>
        </div>
      )}
    </div>
  );
}

export function Editor({ doc, report, focusReqId, focusGroupId, selectedId, onSelect, onApplyCriteria, onInsertDraft, onApplyRules, onChange, onConfirmManual }: EditorProps) {
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const [armedDelete, setArmedDelete] = useState<string | null>(null);
  const [confirming, setConfirming] = useState<string | null>(null);
  const [reqDrafts, setReqDrafts] = useState<Record<string, string>>({});
  const [groupNameDrafts, setGroupNameDrafts] = useState<Record<string, string>>({});
  const [groupDescDrafts, setGroupDescDrafts] = useState<Record<string, string>>({});
  const [critDrafts, setCritDrafts] = useState<Record<string, string>>({});
  // Progressive disclosure: empty things show almost nothing until asked.
  const [notesOpen, setNotesOpen] = useState<Set<string>>(new Set());
  const [addOpen, setAddOpen] = useState<Set<string>>(new Set());
  const [moreOpen, setMoreOpen] = useState<Set<string>>(new Set());

  function toggleSet(setter: React.Dispatch<React.SetStateAction<Set<string>>>, id: string) {
    setter((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id); else next.add(id);
      return next;
    });
  }

  /** A description/notes field that stays hidden (one quiet button) while empty and untouched. */
  function notesField(id: string, value: string, placeholder: string, aria: string, onSave: (v: string) => void) {
    if (!value && !notesOpen.has(id)) {
      return (
        <button className="btn-text" onClick={(e) => { e.stopPropagation(); toggleSet(setNotesOpen, id); focusSoon(`textarea[aria-label="${CSS.escape(aria)}"]`); }}>
          Add a note
        </button>
      );
    }
    return (
      <textarea
        className="req-textarea"
        rows={Math.min(8, Math.max(2, Math.ceil(value.length / 80) + 1))}
        value={value}
        placeholder={placeholder}
        aria-label={aria}
        onClick={(e) => e.stopPropagation()}
        onChange={(e) => onSave(e.target.value)}
      />
    );
  }
  const [newModuleName, setNewModuleName] = useState("");
  const [newModuleDesc, setNewModuleDesc] = useState("");
  const armTimer = useRef<number | undefined>(undefined);

  const verificationByReq = useMemo(() => {
    const map = new Map<string, NonNullable<Report>["requirements"][number]>();
    for (const r of report?.requirements ?? []) map.set(r.requirementId, r);
    return map;
  }, [report]);

  const associationsByTarget = useMemo(() => {
    const map = new Map<string, string[]>();
    for (const a of report?.associations ?? []) {
      const list = map.get(a.targetId) ?? [];
      list.push(a.testName);
      map.set(a.targetId, list);
    }
    return map;
  }, [report]);

  const componentIndex = useMemo(() => {
    const map = new Map<string, number>();
    let i = 0;
    for (const n of doc.nodes) if (n.type === "group") map.set(n.id, ++i);
    return map;
  }, [doc.nodes]);

  useEffect(() => {
    if (!focusReqId) return;
    setExpanded((prev) => new Set(prev).add(focusReqId));
    const t = setTimeout(() => {
      document.getElementById(`req-${CSS.escape(focusReqId)}`)
        ?.scrollIntoView({ behavior: "smooth", block: "center" });
    }, 60);
    return () => clearTimeout(t);
  }, [focusReqId]);

  useEffect(() => {
    if (!focusGroupId) return;
    const t = setTimeout(() => {
      const el = document.getElementById(`grp-${CSS.escape(focusGroupId)}`);
      el?.scrollIntoView({ behavior: "smooth", block: "center" });
      el?.classList.add("highlight");
      window.setTimeout(() => el?.classList.remove("highlight"), 1800);
    }, 60);
    return () => clearTimeout(t);
  }, [focusGroupId]);

  function mutate(fn: (d: SpecDocument) => void) {
    const next = structuredClone(doc) as SpecDocument;
    fn(next);
    onChange(next);
  }

  function focusSoon(selector: string) {
    window.setTimeout(() => {
      const el = document.querySelector<HTMLInputElement>(selector);
      el?.focus();
      el?.select();
    }, 60);
  }

  function scrollToId(id: string) {
    window.setTimeout(() => {
      document.getElementById(id)?.scrollIntoView({ behavior: "smooth", block: "center" });
    }, 80);
  }

  function armDelete(id: string, action: () => void) {
    if (armedDelete === id) { setArmedDelete(null); action(); return; }
    setArmedDelete(id);
    window.clearTimeout(armTimer.current);
    armTimer.current = window.setTimeout(() => setArmedDelete(null), 2600);
  }

  function moveInList(list: SpecNode[], id: string, dir: -1 | 1) {
    const i = list.findIndex((n) => n.id === id);
    const j = i + dir;
    if (i < 0 || j < 0 || j >= list.length) return;
    const a = list[i]; const b = list[j];
    if (a && b) { list[i] = b; list[j] = a; }
  }

  function removeFrom(list: SpecNode[], id: string): SpecNode | null {
    const i = list.findIndex((n) => n.id === id);
    if (i >= 0) return list.splice(i, 1)[0] ?? null;
    for (const n of list) {
      if (n.type === "group") {
        const removed = removeFrom(n.children, id);
        if (removed) return removed;
      }
    }
    return null;
  }

  function subtreeCounts(group: GroupNode): { reqs: number; crits: number } {
    let reqs = 0; let crits = 0;
    for (const n of allNodes([group])) {
      if (n.type === "requirement") { reqs++; crits += n.acceptanceCriteria.length; }
    }
    return { reqs, crits };
  }

  function stateCountsFor(group: GroupNode): Record<string, number> {
    const counts: Record<string, number> = {};
    for (const n of allNodes([group])) {
      if (n.type !== "requirement") continue;
      const s = verificationByReq.get(n.id)?.state ?? "notCovered";
      counts[s] = (counts[s] ?? 0) + 1;
    }
    return counts;
  }

  function addRequirement(groupId: string, title: string) {
    const trimmed = title.trim();
    if (!trimmed) return;
    const id = nextRequirementId(doc);
    mutate((d) => {
      const g = findNode(d.nodes, groupId);
      if (g?.type === "group") g.children.push({
        type: "requirement", id, title: trimmed, description: "", verificationMode: "automated", acceptanceCriteria: [],
      });
    });
    setReqDrafts((prev) => ({ ...prev, [groupId]: "" }));
    setExpanded((prev) => new Set(prev).add(id));
    onSelect("requirement", id);
    scrollToId(`req-${id}`);
  }

  function addChecklistItem(req: RequirementNode, text: string) {
    const trimmed = text.trim();
    if (!trimmed) return;
    const cid = nextCriterionId(req);
    mutate((d) => {
      const r = findNode(d.nodes, req.id);
      if (r?.type === "requirement") r.acceptanceCriteria.push({ id: cid, description: trimmed });
    });
    setCritDrafts((prev) => ({ ...prev, [req.id]: "" }));
    focusSoon(`input[placeholder^="New checklist item"]`);
  }

  function addGroupTo(parentId: string) {
    const name = (groupNameDrafts[parentId] ?? "").trim();
    if (!name) return;
    const id = newGroupId();
    const desc = (groupDescDrafts[parentId] ?? "").trim();
    mutate((d) => {
      const g = findNode(d.nodes, parentId);
      if (g?.type === "group") g.children.push({ type: "group", id, title: name, description: desc, children: [] });
    });
    setGroupNameDrafts((prev) => ({ ...prev, [parentId]: "" }));
    setGroupDescDrafts((prev) => ({ ...prev, [parentId]: "" }));
    onSelect("group", id);
    scrollToId(`grp-${id}`);
    focusSoon(`#group-title-${CSS.escape(id)}`);
  }

  function addModule() {
    const name = newModuleName.trim();
    if (!name) return;
    const id = newGroupId();
    const innerId = newGroupId();
    mutate((d) => {
      // Every module starts with one group inside it — requirements live in groups.
      d.nodes.push({
        type: "group", id, title: name, description: newModuleDesc.trim(),
        children: [{ type: "group", id: innerId, title: "", description: "", children: [] }],
      });
    });
    setNewModuleName("");
    setNewModuleDesc("");
    onSelect("group", id);
    scrollToId(`grp-${innerId}`);
    focusSoon(`#group-title-${CSS.escape(innerId)}`);
  }

  function renderRequirement(req: RequirementNode) {
    const isOpen = expanded.has(req.id);
    const ver = verificationByReq.get(req.id);
    const groups = flattenGroups(doc.nodes);
    const toggle = () => setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(req.id)) next.delete(req.id); else next.add(req.id);
      return next;
    });

    return (
      <div
        key={req.id}
        className={`req-card ${selectedId === req.id ? "selected" : ""}`}
        id={`req-${req.id}`}
        onClick={() => onSelect("requirement", req.id)}
      >
        <div className="req-head">
          <span className="req-id">{req.id}</span>
          <input
            className="req-title"
            value={req.title}
            placeholder="Requirement title"
            aria-label={`Requirement ${req.id} title`}
            onChange={(e) => mutate((d) => {
              const n = findNode(d.nodes, req.id);
              if (n) n.title = e.target.value;
            })}
          />
          {ver && <StatePill state={ver.state} />}
          <button className="btn-text" onClick={(e) => { e.stopPropagation(); toggle(); }} aria-expanded={isOpen}>
            {isOpen ? "Hide" : "Details"}
          </button>
        </div>

        {!isOpen && req.description?.trim() ? <RichText text={req.description} /> : null}

        {isOpen && (
          <div>
            <InlineAi
              docId={doc.id}
              kind="requirement"
              targetId={req.id}
              targetTitle={req.title || req.id}
              onApplyCriteria={(descs) => onApplyCriteria(req.id, descs)}
            />
            {notesField(req.id, req.description ?? "", "What exactly must the software do here? (optional)",
              `Requirement ${req.id} details`,
              (v) => mutate((d) => {
                const n = findNode(d.nodes, req.id);
                if (n?.type === "requirement") n.description = v;
              }))}

            <span className="field-label">Checklist — what must be true</span>
            {req.acceptanceCriteria.map((c) => {
              const target = ver?.targets.find((t) => t.targetId === c.id);
              return (
                <div className="crit-row" key={c.id}>
                  <span className={`dot ${target?.state ?? "notCovered"}`} title={STATE_LABELS[target?.state ?? "notCovered"]} />
                  <span className="crit-id">{c.id}</span>
                  <input
                    className="crit-input"
                    value={c.description}
                    placeholder="What must be true?"
                    aria-label={`Criterion ${c.id}`}
                    onChange={(e) => mutate((d) => {
                      const r = findNode(d.nodes, req.id);
                      const crit = r?.type === "requirement" ? r.acceptanceCriteria.find((x) => x.id === c.id) : undefined;
                      if (crit) crit.description = e.target.value;
                    })}
                  />
                  <button
                    className={`btn-text danger ${armedDelete === c.id ? "armed" : ""}`}
                    onClick={() => armDelete(c.id, () => mutate((d) => {
                      const r = findNode(d.nodes, req.id);
                      if (r?.type === "requirement") r.acceptanceCriteria = r.acceptanceCriteria.filter((x) => x.id !== c.id);
                    }))}
                  >
                    {armedDelete === c.id ? "Sure?" : "Delete"}
                  </button>
                </div>
              );
            })}
            {!addOpen.has(`crit:${req.id}`) ? (
              <div className="add-row">
                <button className="btn-text" onClick={() => toggleSet(setAddOpen, `crit:${req.id}`)}>+ Add checklist item</button>
              </div>
            ) : (
            <div className="add-row">
              <input
                className="add-input"
                value={critDrafts[req.id] ?? ""}
                placeholder="New checklist item — e.g. Empty email is rejected"
                aria-label={`New checklist item for ${req.id}`}
                onChange={(e) => setCritDrafts((prev) => ({ ...prev, [req.id]: e.target.value }))}
                onKeyDown={(e) => { if (e.key === "Enter") addChecklistItem(req, critDrafts[req.id] ?? ""); }}
              />
              <button className="add-btn-plain" disabled={!(critDrafts[req.id] ?? "").trim()}
                onClick={() => addChecklistItem(req, critDrafts[req.id] ?? "")}>
                Add
              </button>
              <button className="btn-text" onClick={() => toggleSet(setAddOpen, `crit:${req.id}`)}>Done</button>
            </div>
            )}

            {(ver?.testCount ?? 0) > 0 && (
            <div className="verification-box" aria-label="Associated tests">
              <h4>Tests ({ver?.testCount ?? 0})</h4>
              {(ver?.tests.length ?? 0) === 0 ? (
                <div className="muted">
                  No tests yet. In your test code add{" "}
                  <code>[SpecificationTest(&quot;{req.acceptanceCriteria[0]?.id ?? req.id}&quot;)]</code>, then press Run Tests.
                </div>
              ) : (
                ver!.tests.map((t) => (
                  <div key={t.testName}>
                    <div className="test-row">
                      <span className={`dot ${t.outcome === "notRun" ? "notRun" : t.outcome}`} />
                      <span className="test-name" title={t.testName}><code>{shortTestName(t.testName)}</code></span>
                      <StatePill state={t.outcome === "notExecuted" ? "blocked" : t.outcome} />
                    </div>
                    {t.errorMessage && <div className="fail-detail">{t.errorMessage}</div>}
                  </div>
                ))
              )}
            </div>
            )}

            {moreOpen.has(req.id) ? (
                <>
            <span style={{ display: "flex", gap: 14, alignItems: "center", flexWrap: "wrap", marginTop: 12 }}>
              <label className="muted" style={{ display: "inline-flex", gap: 6, alignItems: "center" }}>
                Checked by:
                <select
                  className="mini"
                  aria-label="Verification mode"
                  value={req.verificationMode ?? "automated"}
                  onChange={(e) => mutate((d) => {
                    const r = findNode(d.nodes, req.id);
                    if (r?.type === "requirement") r.verificationMode = e.target.value;
                  })}
                >
                  <option value="automated">Tests</option>
                  <option value="manual">A person</option>
                </select>
              </label>
              {(req.verificationMode ?? "automated") === "manual" && (
                <button
                  className="btn-ghost"
                  disabled={confirming === req.id}
                  onClick={() => {
                    setConfirming(req.id);
                    void onConfirmManual(req.id, !(req.manualVerification?.confirmed ?? false))
                      .finally(() => setConfirming(null));
                  }}
                >
                  {req.manualVerification?.confirmed
                    ? `Confirmed ${req.manualVerification.confirmedAt ? new Date(req.manualVerification.confirmedAt).toLocaleDateString() : ""} — undo`
                    : "I checked this — mark as verified"}
                </button>
              )}
              <label className="muted" style={{ display: "inline-flex", gap: 6, alignItems: "center" }}>
                Move to:
                <select
                  className="mini"
                  aria-label="Move requirement to group"
                  defaultValue=""
                  onChange={(e) => {
                    const targetGroupId = e.target.value;
                    if (!targetGroupId) return;
                    mutate((d) => {
                      const node = removeFrom(d.nodes, req.id);
                      const target = findNode(d.nodes, targetGroupId);
                      if (node && target?.type === "group") target.children.push(node);
                    });
                    e.target.value = "";
                  }}
                >
                  <option value="">—</option>
                  {groups.map((g) => <option key={g.id} value={g.id}>{g.label}</option>)}
                </select>
              </label>
            </span>

            <div className="verified-targets muted" style={{ marginTop: 8 }}>
              {(ver?.testCount ?? 0) > 0 && (
                <>Covered: {[...new Set([req.id, ...req.acceptanceCriteria.map((c) => c.id)])]
                  .filter((id) => associationsByTarget.has(id))
                  .map((id) => `${id} (${associationsByTarget.get(id)?.length ?? 0})`).join(" · ") || "none scanned yet"}</>
              )}
            </div>

            <div className="req-actions">
              <button className="btn-text" onClick={() => mutate((d) => { const p = findParentList(d.nodes, req.id); if (p) moveInList(p, req.id, -1); })}>Move up</button>
              <button className="btn-text" onClick={() => mutate((d) => { const p = findParentList(d.nodes, req.id); if (p) moveInList(p, req.id, 1); })}>Move down</button>
              <span className="spacer" />
              <button
                className={`btn-text danger ${armedDelete === req.id ? "armed" : ""}`}
                onClick={() => armDelete(req.id, () => mutate((d) => { removeFrom(d.nodes, req.id); }))}
              >
                {armedDelete === req.id ? "Click again to delete" : "Delete"}
              </button>
            </div>
                </>
              ) : (
                <button className="btn-text" onClick={() => toggleSet(setMoreOpen, req.id)}>More options</button>
              )
            }
          </div>
        )}
      </div>
    );
  }

  function renderNode(node: SpecNode, depth: number): React.ReactNode {
    if (node.type === "requirement") return renderRequirement(node);
    const group = node as GroupNode;
    const counts = subtreeCounts(group);
    const compIdx = componentIndex.get(group.id);
    const isModule = depth === 0;

    const addReqRow = !addOpen.has(`req:${group.id}`) ? (
      <div className="add-row">
        <button className="btn-text" onClick={() => { toggleSet(setAddOpen, `req:${group.id}`); focusSoon(`input[aria-label="New requirement in ${CSS.escape(group.title || "group")}"]`); }}>
          + Add requirement
        </button>
      </div>
    ) : (
      <div className="add-row">
        <input
          className="add-input"
          value={reqDrafts[group.id] ?? ""}
          placeholder={isModule ? "New requirement — e.g. Users can register" : "New requirement…"}
          aria-label={`New requirement in ${group.title || "group"}`}
          autoFocus
          onChange={(e) => setReqDrafts((prev) => ({ ...prev, [group.id]: e.target.value }))}
          onKeyDown={(e) => { if (e.key === "Enter") addRequirement(group.id, reqDrafts[group.id] ?? ""); }}
        />
        <button className="add-btn-plain" disabled={!(reqDrafts[group.id] ?? "").trim()}
          onClick={() => addRequirement(group.id, reqDrafts[group.id] ?? "")}>
          Add requirement
        </button>
        <button className="btn-text" onClick={() => toggleSet(setAddOpen, `req:${group.id}`)}>Done</button>
      </div>
    );

    const addDetailBtn = (
      <div className="add-row" style={{ marginTop: 8 }}>
        <button className="btn-text" onClick={() => {
          const id = newGroupId();
          mutate((d) => {
            const g = findNode(d.nodes, group.id);
            if (g?.type === "group") g.children.push({ type: "group", id, title: "", description: "", children: [] });
          });
          onSelect("group", id);
          focusSoon(`#group-title-${CSS.escape(id)}`);
        }}>
          + Add a detail section inside
        </button>
      </div>
    );

    if (isModule) {
      return (
        <section
          key={group.id}
          className={`module ${selectedId === group.id ? "selected" : ""}`}
          id={`grp-${group.id}`}
          onClick={() => onSelect("group", group.id)}
        >
          <div className="module-head">
            {compIdx !== undefined && <span className="module-num">{String(compIdx).padStart(2, "0")}</span>}
            <input
              id={`group-title-${group.id}`}
              className="module-title"
              value={group.title}
              placeholder="Name this module — e.g. Tokeniser"
              aria-label={`Module title`}
              onChange={(e) => mutate((d) => {
                const n = findNode(d.nodes, group.id);
                if (n) n.title = e.target.value;
              })}
            />
            {counts.reqs > 0 && (
              <span className="module-counts">{counts.reqs} requirement{counts.reqs === 1 ? "" : "s"}</span>
            )}
            <button
              className={`btn-text danger ${armedDelete === group.id ? "armed" : ""}`}
              onClick={(e) => { e.stopPropagation(); armDelete(group.id, () => mutate((d) => { removeFrom(d.nodes, group.id); })); }}
            >
              {armedDelete === group.id ? "Click again to delete module" : "Delete module"}
            </button>
          </div>
          <SegBar counts={stateCountsFor(group)} />
          <div className="module-notes">
            {notesField(group.id, group.description ?? "", "What is this part of the project? (optional)",
              `Module ${group.title} description`,
              (v) => mutate((d) => {
                const n = findNode(d.nodes, group.id);
                if (n?.type === "group") n.description = v;
              }))}
          </div>
          <div style={{ marginLeft: 34 }}>
            <InlineAi
              docId={doc.id}
              kind="module"
              targetId={group.id}
              targetTitle={group.title || "this module"}
              onInsertGroup={(title, description) => {
                const gid = newGroupId();
                mutate((d) => {
                  const g = findNode(d.nodes, group.id);
                  if (g?.type === "group") g.children.push({ type: "group", id: gid, title, description, children: [] });
                });
                onSelect("group", gid);
                scrollToId(`grp-${gid}`);
              }}
              onApplyText={(text) => mutate((d) => {
                const n = findNode(d.nodes, group.id);
                if (n?.type === "group") n.description = text;
              })}
            />
          </div>
          {group.children.filter((c) => c.type === "group").map((child) => renderNode(child, depth + 1))}
          {group.children.filter((c) => c.type === "requirement").length > 0 && (
            <>
              <span className="field-label" style={{ marginLeft: 34 }}>Requirements in this module</span>
              {group.children.filter((c) => c.type === "requirement").map((child) => renderNode(child, depth + 1))}
              {addReqRow}
            </>
          )}
          {!addOpen.has(`grp:${group.id}`) ? (
            <div className="add-row" style={{ marginLeft: 34 }}>
              <button className="btn-text" onClick={() => toggleSet(setAddOpen, `grp:${group.id}`)}>+ Add a group</button>
            </div>
          ) : (
          <div className="add-row" style={{ marginLeft: 34 }}>
            <input
              className="add-input"
              value={groupNameDrafts[group.id] ?? ""}
              placeholder="New group — e.g. Authentication"
              aria-label={`New group in ${group.title || "module"}`}
              autoFocus
              onChange={(e) => setGroupNameDrafts((prev) => ({ ...prev, [group.id]: e.target.value }))}
              onKeyDown={(e) => { if (e.key === "Enter") addGroupTo(group.id); }}
            />
            <input
              className="add-input"
              value={groupDescDrafts[group.id] ?? ""}
              placeholder="Short description (optional)"
              aria-label={`New group description in ${group.title || "module"}`}
              onChange={(e) => setGroupDescDrafts((prev) => ({ ...prev, [group.id]: e.target.value }))}
              onKeyDown={(e) => { if (e.key === "Enter") addGroupTo(group.id); }}
            />
            <button className="add-btn-plain" disabled={!(groupNameDrafts[group.id] ?? "").trim()}
              onClick={() => addGroupTo(group.id)}>
              Add group
            </button>
            <button className="btn-text" onClick={() => toggleSet(setAddOpen, `grp:${group.id}`)}>Done</button>
          </div>
          )}
        </section>
      );
    }

    return (
      <section
        key={group.id}
        className={`detail-block ${selectedId === group.id ? "selected" : ""}`}
        id={`grp-${group.id}`}
        onClick={() => onSelect("group", group.id)}
      >
        <div style={{ display: "flex", gap: 8, alignItems: "flex-start" }}>
          <input
            id={`group-title-${group.id}`}
            className="detail-title"
            style={{ flex: 1 }}
            value={group.title}
            placeholder="Section name — e.g. Known issues"
            aria-label="Detail section title"
            onChange={(e) => mutate((d) => {
              const n = findNode(d.nodes, group.id);
              if (n) n.title = e.target.value;
            })}
          />
          <button
            className={`btn-text danger ${armedDelete === group.id ? "armed" : ""}`}
            onClick={(e) => { e.stopPropagation(); armDelete(group.id, () => mutate((d) => { removeFrom(d.nodes, group.id); })); }}
          >
            {armedDelete === group.id ? "Click again to delete" : "Delete group"}
          </button>
        </div>
        <div className="detail-notes">
          {notesField(group.id, group.description ?? "", "Implementation notes, decisions, known issues… (optional)",
            `Section ${group.title} notes`,
            (v) => mutate((d) => {
              const n = findNode(d.nodes, group.id);
              if (n?.type === "group") n.description = v;
            }))}
        </div>
        <InlineAi
          docId={doc.id}
          kind="group"
          targetId={group.id}
          targetTitle={group.title || "this group"}
          onInsertDraft={(draft) => onInsertDraft(draft, group.id)}
          onApplyText={(text) => mutate((d) => {
            const n = findNode(d.nodes, group.id);
            if (n?.type === "group") n.description = text;
          })}
        />
        {group.children.map((child) => renderNode(child, depth + 1))}
        {addReqRow}
        {addDetailBtn}
      </section>
    );
  }

  return (
    <div className="page">
      <input
        className="doc-title"
        value={doc.title}
        placeholder="Untitled specification"
        aria-label="Specification title"
        onChange={(e) => mutate((d) => { d.title = e.target.value; })}
      />
      <div className="doc-desc">
        <textarea
          className="req-textarea"
          rows={Math.min(6, Math.max(1, Math.ceil((doc.description?.length ?? 0) / 90) + 1))}
          value={doc.description ?? ""}
          placeholder="One or two sentences: what is this project?"
          aria-label="Specification description"
          onChange={(e) => mutate((d) => { d.description = e.target.value; })}
        />
      </div>
      <p className="doc-hint">
        Modules are the main parts of your project. Inside a module, add a detail section for notes and known issues,
        and requirements for things that must be true. Every module, group and requirement has its own AI buttons — results appear right underneath, ready to add.
      </p>

      <ProjectInfo doc={doc} onChange={onChange} />

      {doc.nodes.map((n) => renderNode(n, 0))}

      <div className="new-module-box">
        <h3>Add a module</h3>
        <p>The main parts of your project — e.g. Tokeniser, Parser, Login, Payments.</p>
        <div className="new-module-row">
          <input
            className="add-input"
            value={newModuleName}
            placeholder="Module name — e.g. Tokeniser"
            aria-label="New module name"
            onChange={(e) => setNewModuleName(e.target.value)}
            onKeyDown={(e) => { if (e.key === "Enter") addModule(); }}
          />
          <input
            className="add-input"
            value={newModuleDesc}
            placeholder="Short description (optional)"
            aria-label="New module description"
            onChange={(e) => setNewModuleDesc(e.target.value)}
            onKeyDown={(e) => { if (e.key === "Enter") addModule(); }}
          />
          <button className="add-btn-plain" disabled={!newModuleName.trim()} onClick={addModule}>
            Add module
          </button>
        </div>
      </div>
    </div>
  );
}
