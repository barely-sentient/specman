import { useEffect, useMemo, useRef, useState } from "react";
import type {
  GroupNode, Report, RequirementNode, SpecDocument, SpecNode,
} from "../../types";
import { STATE_LABELS } from "../../types";
import { RichText, wrapSelection } from "../../shared/richText";

interface EditorProps {
  doc: SpecDocument;
  report: Report | null;
  focusReqId: string | null;
  onChange: (doc: SpecDocument) => void;
  onConfirmManual: (requirementId: string, confirmed: boolean) => Promise<void>;
}

export function StatePill({ state }: { state: string }) {
  return <span className={`pill ${state}`}><span className={`dot ${state}`} />{STATE_LABELS[state] ?? state}</span>;
}

function allNodes(nodes: SpecNode[]): SpecNode[] {
  const out: SpecNode[] = [];
  for (const n of nodes) {
    out.push(n);
    if (n.type === "group") out.push(...allNodes(n.children));
  }
  return out;
}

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

const findNode = (list: SpecNode[], id: string): SpecNode | null =>
  allNodes(list).find((n) => n.id === id) ?? null;

interface GroupRef { id: string; label: string }
function flattenGroups(list: SpecNode[], depth = 0, prefix = ""): GroupRef[] {
  const out: GroupRef[] = [];
  for (const n of list) {
    if (n.type === "group") {
      out.push({ id: n.id, label: `${prefix}${n.title || "Untitled group"}` });
      out.push(...flattenGroups(n.children, depth + 1, `${prefix}${n.title || "Untitled group"} / `));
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

export function Editor({ doc, report, focusReqId, onChange, onConfirmManual }: EditorProps) {
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const [editingDesc, setEditingDesc] = useState<string | null>(null);
  const [armedDelete, setArmedDelete] = useState<string | null>(null);
  const [confirming, setConfirming] = useState<string | null>(null);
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

  useEffect(() => {
    if (!focusReqId) return;
    setExpanded((prev) => new Set(prev).add(focusReqId));
    const t = setTimeout(() => {
      document.getElementById(`req-${CSS.escape(focusReqId)}`)
        ?.scrollIntoView({ behavior: "smooth", block: "center" });
    }, 60);
    return () => clearTimeout(t);
  }, [focusReqId]);

  function mutate(fn: (d: SpecDocument) => void) {
    const next = structuredClone(doc) as SpecDocument;
    fn(next);
    onChange(next);
  }

  /** After adding a node, put the caret straight into its title/text field so typing just works. */
  function focusSoon(selector: string) {
    window.setTimeout(() => {
      const el = document.querySelector<HTMLInputElement>(selector);
      el?.focus();
      el?.select();
    }, 60);
  }

  function subtreeCounts(group: GroupNode): { reqs: number; crits: number } {
    let reqs = 0; let crits = 0;
    for (const n of allNodes([group])) {
      if (n.type === "requirement") { reqs++; crits += n.acceptanceCriteria.length; }
    }
    return { reqs, crits };
  }

  function armDelete(id: string, action: () => void) {
    if (armedDelete === id) { setArmedDelete(null); action(); return; }
    setArmedDelete(id);
    window.clearTimeout(armTimer.current);
    armTimer.current = window.setTimeout(() => setArmedDelete(null), 2600);
  }

  function DeleteButton({ id, onDelete, label }: { id: string; onDelete: () => void; label: string }) {
    const armed = armedDelete === id;
    return (
      <button
        className={`icon-btn danger ${armed ? "armed" : ""}`}
        title={label}
        aria-label={label}
        onClick={() => armDelete(id, onDelete)}
      >
        {armed ? "sure?" : "✕"}
      </button>
    );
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

  function descriptionEditor(nodeId: string, value: string, onSave: (v: string) => void) {
    const editing = editingDesc === nodeId;
    if (!editing) {
      return value.trim() ? (
        <span>
          <RichText text={value} />
          <button className="edit-link" onClick={() => setEditingDesc(nodeId)}>edit</button>
        </span>
      ) : (
        <button className="edit-link" onClick={() => setEditingDesc(nodeId)}>Add description…</button>
      );
    }
    const textareaId = `desc-${nodeId}`;
    return (
      <span>
        <span className="format-bar" role="toolbar" aria-label="Text formatting">
          <button onClick={() => { const v = wrapSelection(textareaId, "**"); if (v !== null) onSave(v); }}><b>B</b></button>
          <button onClick={() => { const v = wrapSelection(textareaId, "*"); if (v !== null) onSave(v); }}><i>I</i></button>
          <button onClick={() => { const v = wrapSelection(textareaId, "`"); if (v !== null) onSave(v); }}><code>{"<>"}</code></button>
          <span className="hint">Basic formatting: **bold**, *italic*, `code`, lines starting with “- ” become bullets.</span>
        </span>
        <textarea
          id={textareaId}
          className="doc-input"
          rows={Math.min(10, Math.max(2, Math.ceil(value.length / 70) + 1))}
          value={value}
          placeholder="Write a description…"
          onChange={(e) => onSave(e.target.value)}
          autoFocus
        />
        <button className="btn-ghost" onClick={() => setEditingDesc(null)}>Done</button>
      </span>
    );
  }

  function renderRequirement(req: RequirementNode, depth: number) {
    const isOpen = expanded.has(req.id);
    const ver = verificationByReq.get(req.id);
    const groups = flattenGroups(doc.nodes);
    const toggle = () => setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(req.id)) next.delete(req.id); else next.add(req.id);
      return next;
    });

    return (
      <div className="req-block" key={req.id} id={`req-${req.id}`}>
        <div className="req-head">
          <button className="req-chevron" onClick={toggle} aria-expanded={isOpen} aria-label={isOpen ? "Collapse" : "Expand"}>
            {isOpen ? "▾" : "▸"}
          </button>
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
          <span className="hover-actions">
            <button className="icon-btn" title="Move up" onClick={() => mutate((d) => { const p = findParentList(d.nodes, req.id); if (p) moveInList(p, req.id, -1); })}>↑</button>
            <button className="icon-btn" title="Move down" onClick={() => mutate((d) => { const p = findParentList(d.nodes, req.id); if (p) moveInList(p, req.id, 1); })}>↓</button>
            <DeleteButton id={req.id} label="Delete requirement" onDelete={() =>
              mutate((d) => { removeFrom(d.nodes, req.id); })} />
          </span>
        </div>

        {!isOpen && req.description?.trim() ? (
          <div className="req-body"><RichText text={req.description} /></div>
        ) : null}

        {isOpen && (
          <div className="req-body">
            {descriptionEditor(req.id, req.description ?? "", (v) => mutate((d) => {
              const n = findNode(d.nodes, req.id);
              if (n?.type === "requirement") n.description = v;
            }))}

            <span className="field-label">Checklist items (acceptance criteria) — what must be true, one bullet at a time</span>
            {req.acceptanceCriteria.map((c) => {
              const target = ver?.targets.find((t) => t.targetId === c.id);
              return (
                <div className="criterion-row" key={c.id}>
                  <span className={`dot ${target?.state ?? "notCovered"}`} title={STATE_LABELS[target?.state ?? "notCovered"]} />
                  <span className="criterion-id">{c.id}</span>
                  <input
                    className="criterion-input"
                    value={c.description}
                    placeholder="What must be true for this to count as done?"
                    aria-label={`Criterion ${c.id}`}
                    onChange={(e) => mutate((d) => {
                      const r = findNode(d.nodes, req.id);
                      const crit = r?.type === "requirement" ? r.acceptanceCriteria.find((x) => x.id === c.id) : undefined;
                      if (crit) crit.description = e.target.value;
                    })}
                  />
                  <span className="hover-actions">
                    <button className="icon-btn" title="Move criterion up" onClick={() => mutate((d) => {
                      const r = findNode(d.nodes, req.id) as RequirementNode | null;
                      if (!r) return;
                      const i = r.acceptanceCriteria.findIndex((x) => x.id === c.id);
                      if (i > 0) { const [x] = r.acceptanceCriteria.splice(i, 1); if (x) r.acceptanceCriteria.splice(i - 1, 0, x); }
                    })}>↑</button>
                    <button className="icon-btn" title="Move criterion down" onClick={() => mutate((d) => {
                      const r = findNode(d.nodes, req.id) as RequirementNode | null;
                      if (!r) return;
                      const i = r.acceptanceCriteria.findIndex((x) => x.id === c.id);
                      if (i >= 0 && i < r.acceptanceCriteria.length - 1) { const [x] = r.acceptanceCriteria.splice(i, 1); if (x) r.acceptanceCriteria.splice(i + 1, 0, x); }
                    })}>↓</button>
                    <DeleteButton id={c.id} label="Delete criterion" onDelete={() => mutate((d) => {
                      const r = findNode(d.nodes, req.id);
                      if (r?.type === "requirement") r.acceptanceCriteria = r.acceptanceCriteria.filter((x) => x.id !== c.id);
                    })} />
                  </span>
                </div>
              );
            })}
            <div className="add-row">
              <button className="add-btn" onClick={() => {
                const newId = nextCriterionId(req);
                mutate((d) => {
                  const r = findNode(d.nodes, req.id);
                  if (r?.type === "requirement") r.acceptanceCriteria.push({ id: newId, description: "" });
                });
                focusSoon(`input[aria-label="Criterion ${CSS.escape(newId)}"]`);
              }}>+ Add checklist item</button>
            </div>

            <span className="field-label">Verification</span>
            <span style={{ display: "flex", gap: 8, alignItems: "center", flexWrap: "wrap" }}>
              <select
                className="mini"
                aria-label="Verification mode"
                value={req.verificationMode ?? "automated"}
                onChange={(e) => mutate((d) => {
                  const r = findNode(d.nodes, req.id);
                  if (r?.type === "requirement") r.verificationMode = e.target.value;
                })}
              >
                <option value="automated">Automated tests</option>
                <option value="manual">Manual verification</option>
              </select>
              {(req.verificationMode ?? "automated") === "manual" && (
                <span style={{ display: "inline-flex", gap: 8, alignItems: "center" }}>
                  {req.manualVerification?.confirmed ? (
                    <span className="muted">✓ Confirmed {req.manualVerification.confirmedAt ? new Date(req.manualVerification.confirmedAt).toLocaleString() : ""}</span>
                  ) : null}
                  <button
                    className="btn-ghost"
                    disabled={confirming === req.id}
                    onClick={() => {
                      setConfirming(req.id);
                      void onConfirmManual(req.id, !(req.manualVerification?.confirmed ?? false))
                        .finally(() => setConfirming(null));
                    }}
                  >
                    {req.manualVerification?.confirmed ? "Undo confirmation" : "Confirm manually verified"}
                  </button>
                </span>
              )}
              <label className="muted" style={{ display: "inline-flex", gap: 6, alignItems: "center" }}>
                Move to group:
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

            <div className="verification-box" aria-label="Associated tests">
              <h4>Tests ({ver?.testCount ?? 0})</h4>
              {(ver?.tests.length ?? 0) === 0 ? (
                <div className="muted">
                  No tests associated yet. Add{" "}
                  <code>[SpecificationTest(&quot;{req.acceptanceCriteria[0]?.id ?? req.id}&quot;)]</code>{" "}
                  to a test method or class, then run tests.
                </div>
              ) : (
                ver!.tests.map((t) => (
                  <div key={t.testName}>
                    <div className="test-row">
                      <span className={`dot ${t.outcome === "notRun" ? "notRun" : t.outcome}`} />
                      <span className="test-name" title={t.testName}><code>{shortTestName(t.testName)}</code></span>
                      <span className="muted">{t.outcome === "passed" && t.durationSeconds > 0 ? `${t.durationSeconds.toFixed(2)}s` : ""}</span>
                      <StatePill state={t.outcome === "notExecuted" ? "blocked" : t.outcome} />
                    </div>
                    {t.errorMessage && <div className="fail-detail">{t.errorMessage}{t.errorStackTrace ? `\n${t.errorStackTrace.trim()}` : ""}</div>}
                  </div>
                ))
              )}
              {(ver?.testCount ?? 0) > 0 && (
                <div className="muted" style={{ marginTop: 4 }}>
                  Associated targets: {[...new Set([req.id, ...req.acceptanceCriteria.map((c) => c.id)])]
                    .filter((id) => associationsByTarget.has(id))
                    .map((id) => `${id} (${associationsByTarget.get(id)?.length ?? 0})`).join(" · ") || "none scanned"}
                </div>
              )}
              {depth >= 0 && <div className="muted" style={{ display: "none" }}>{depth}</div>}
            </div>
          </div>
        )}
      </div>
    );
  }

  function renderNode(node: SpecNode, depth: number): React.ReactNode {
    if (node.type === "requirement") return renderRequirement(node, depth);
    const group = node as GroupNode;
    const counts = subtreeCounts(group);
    return (
      <div className="group-block" key={group.id}>
        <div className="group-head">
          <input
            id={`group-title-${group.id}`}
            className="group-title"
            data-depth={Math.min(depth, 3)}
            value={group.title}
            placeholder="Name this group — e.g. Registration"
            aria-label="Group title"
            onChange={(e) => mutate((d) => {
              const n = findNode(d.nodes, group.id);
              if (n) n.title = e.target.value;
            })}
          />
          <span className="group-counts">
            {counts.reqs} requirement{counts.reqs === 1 ? "" : "s"} · {counts.crits} checklist item{counts.crits === 1 ? "" : "s"}
          </span>
          <span className="hover-actions">
            <button className="icon-btn" title="Move group up" onClick={() => mutate((d) => { const p = findParentList(d.nodes, group.id); if (p) moveInList(p, group.id, -1); })}>↑</button>
            <button className="icon-btn" title="Move group down" onClick={() => mutate((d) => { const p = findParentList(d.nodes, group.id); if (p) moveInList(p, group.id, 1); })}>↓</button>
            <DeleteButton id={group.id} label="Delete group and contents" onDelete={() =>
              mutate((d) => { removeFrom(d.nodes, group.id); })} />
          </span>
        </div>
        <div className="group-desc">
          {descriptionEditor(group.id, group.description ?? "", (v) => mutate((d) => {
            const n = findNode(d.nodes, group.id);
            if (n?.type === "group") n.description = v;
          }))}
        </div>
        <div className="group-children">
          {group.children.length === 0 && (
            <p className="empty-hint">Nothing here yet. Add a requirement below — requirements are the things your software must do.</p>
          )}
          {group.children.map((child) => renderNode(child, depth + 1))}
          <div className="add-row">
            <button className="add-btn" onClick={() => {
              const id = nextRequirementId(doc);
              mutate((d) => {
                const g = findNode(d.nodes, group.id);
                if (g?.type === "group") g.children.push({
                  type: "requirement", id, title: "", description: "", verificationMode: "automated", acceptanceCriteria: [],
                });
              });
              setExpanded((prev) => new Set(prev).add(id));
              focusSoon(`input[aria-label="Requirement ${CSS.escape(id)} title"]`);
            }}>+ Add requirement</button>
            <button className="add-btn" onClick={() => {
              const id = newGroupId();
              mutate((d) => {
                const g = findNode(d.nodes, group.id);
                if (g?.type === "group") g.children.push({ type: "group", id, title: "", description: "", children: [] });
              });
              focusSoon(`#group-title-${CSS.escape(id)}`);
            }}>+ Add subgroup inside</button>
          </div>
        </div>
      </div>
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
        {descriptionEditor(`spec-${doc.id}`, doc.description ?? "", (v) => mutate((d) => { d.description = v; }))}
      </div>
      <div className="doc-legend" aria-label="How to read this document">
        <p><b>Group</b> = a section that organises things (like “Registration”). Groups aren’t tested themselves.</p>
        <p><b>Requirement</b> = something the software must do. It has a permanent ID, like <code>USR-001</code>.</p>
        <p><b>Checklist item</b> (acceptance criterion) = one provable bullet under a requirement, like <code>USR-001-A</code>. Each one gets its own tests.</p>
      </div>
      {doc.nodes.map((n) => renderNode(n, 0))}
      <div className="add-row" style={{ marginTop: 22 }}>
        <button className="add-btn" onClick={() => {
          const id = newGroupId();
          mutate((d) => {
            d.nodes.push({ type: "group", id, title: "", description: "", children: [] });
          });
          focusSoon(`#group-title-${CSS.escape(id)}`);
        }}>+ Add a group (new section)</button>
        <span className="muted">A specification is made of groups. Groups contain requirements.</span>
      </div>
    </div>
  );
}
