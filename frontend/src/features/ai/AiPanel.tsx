import { useCallback, useEffect, useState } from "react";
import type { AiDraftRequirement, AiStatus, SpecDocument } from "../../types";
import { api } from "../../api";

interface AiPanelProps {
  doc: SpecDocument;
  onClose: () => void;
  /** Add bullet-point criteria to a requirement (human-approved, autosaved by the caller). */
  onApplyCriteria: (requirementId: string, descriptions: string[]) => void;
  /** Insert a drafted requirement into the current specification's first group. */
  onInsertDraft: (draft: AiDraftRequirement) => void;
}

const PROVIDERS = [
  { value: "ollama", label: "Ollama (local)" },
  { value: "opencode-cli", label: "OpenCode CLI (your sign-in / Go)" },
  { value: "opencode-go", label: "OpenCode Go (API key)" },
  { value: "opencode-zen", label: "OpenCode Zen / Console (API key)" },
  { value: "openai", label: "OpenAI (API key)" },
  { value: "openai-compatible", label: "OpenAI-compatible (custom endpoint)" },
];

interface ChatEntry { role: "user" | "assistant"; content: string }

function flattenRequirements(doc: SpecDocument): { id: string; title: string }[] {
  const out: { id: string; title: string }[] = [];
  const walk = (nodes: SpecDocument["nodes"]) => {
    for (const n of nodes) {
      if (n.type === "requirement") out.push({ id: n.id, title: n.title || n.id });
      else walk(n.children);
    }
  };
  walk(doc.nodes);
  return out;
}

export function AiPanel({ doc, onClose, onApplyCriteria, onInsertDraft }: AiPanelProps) {
  const [status, setStatus] = useState<AiStatus | null>(null);
  const [provider, setProvider] = useState("ollama");
  const [model, setModel] = useState("");
  const [baseUrl, setBaseUrl] = useState("");
  const [models, setModels] = useState<string[]>([]);
  const [savingConfig, setSavingConfig] = useState(false);
  const [loadingStatus, setLoadingStatus] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const requirements = flattenRequirements(doc);
  const [targetReqId, setTargetReqId] = useState<string>(requirements[0]?.id ?? "");

  const [busy, setBusy] = useState<string | null>(null);
  const [criteria, setCriteria] = useState<string[]>([]);
  const [draftPrompt, setDraftPrompt] = useState("");
  const [draft, setDraft] = useState<AiDraftRequirement | null>(null);
  const [testCode, setTestCode] = useState<string | null>(null);
  const [testSource, setTestSource] = useState<string | null>(null);
  const [explanation, setExplanation] = useState<string | null>(null);
  const [chat, setChat] = useState<ChatEntry[]>([]);
  const [chatInput, setChatInput] = useState("");
  const [copied, setCopied] = useState(false);

  const loadStatus = useCallback(async () => {
    setLoadingStatus(true);
    try {
      const s = await api.aiStatus();
      setStatus(s);
      setProvider(s.provider);
      setModel(s.model ?? "");
      setBaseUrl(s.baseUrl ?? "");
      setModels(s.models);
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not load AI status.");
    } finally {
      setLoadingStatus(false);
    }
  }, []);

  useEffect(() => { void loadStatus(); }, [loadStatus]);

  useEffect(() => {
    if (!requirements.some((r) => r.id === targetReqId))
      setTargetReqId(requirements[0]?.id ?? "");
  }, [requirements, targetReqId]);

  async function saveConfig() {
    setSavingConfig(true);
    setError(null);
    try {
      await api.saveAiConfig({
        enabled: true,
        provider,
        model: model.trim() || null,
        baseUrl: baseUrl.trim() || null,
        apiKeyEnv: null,
      });
      await loadStatus();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not save AI configuration.");
    } finally {
      setSavingConfig(false);
    }
  }

  async function runBusy(key: string, fn: () => Promise<void>) {
    setBusy(key);
    setError(null);
    try { await fn(); }
    catch (e) { setError(e instanceof Error ? e.message : "AI request failed."); }
    finally { setBusy(null); }
  }

  const needsTarget = !targetReqId;

  return (
    <aside className="ai-panel" aria-label="AI assistant">
      <div className="ai-head">
        <h2>AI assistant</h2>
        <button className="icon-btn" onClick={onClose} aria-label="Close AI panel">✕</button>
      </div>

      <section className="ai-section">
        <h3>Provider</h3>
        {loadingStatus ? <p className="muted">Checking provider…</p> : (
          <>
            <p className={`ai-status ${status?.reachable ? "ok" : ""}`}>
              {status?.reachable ? "● " : "○ "}{status?.message ?? "Not checked"}
            </p>
            {!status?.reachable && status?.guidance && <p className="muted">{status.guidance}</p>}
            <label className="field-label" htmlFor="ai-provider">Provider</label>
            <select id="ai-provider" className="mini ai-full" value={provider}
              onChange={(e) => setProvider(e.target.value)}>
              {PROVIDERS.map((p) => <option key={p.value} value={p.value}>{p.label}</option>)}
            </select>
            <label className="field-label" htmlFor="ai-model">Model</label>
            <input id="ai-model" className="ai-input" value={model} list="ai-models"
              placeholder={provider === "opencode-cli" ? "provider/model (blank = your OpenCode default)" : "model name"}
              onChange={(e) => setModel(e.target.value)} />
            <datalist id="ai-models">
              {models.map((m) => <option key={m} value={m} />)}
            </datalist>
            {(provider === "ollama" || provider === "openai-compatible") && (
              <>
                <label className="field-label" htmlFor="ai-base">Base URL</label>
                <input id="ai-base" className="ai-input" value={baseUrl}
                  placeholder={provider === "ollama" ? "http://localhost:11434" : "https://your-endpoint/v1"}
                  onChange={(e) => setBaseUrl(e.target.value)} />
              </>
            )}
            <div style={{ display: "flex", gap: 8, marginTop: 10 }}>
              <button className="btn-primary" onClick={() => void saveConfig()} disabled={savingConfig}>
                {savingConfig ? "Saving…" : "Save & check"}
              </button>
              <button className="btn-ghost" onClick={() => void loadStatus()}>Refresh</button>
            </div>
            <p className="muted" style={{ marginTop: 8 }}>
              Keys are read from your environment (e.g. <code>OPENCODE_API_KEY</code>) — never stored in the project.
              Config lives in <code>.specman/ai.json</code>; env vars <code>SPECMAN_AI_*</code> override it.
            </p>
          </>
        )}
      </section>

      {error && <div className="fail-detail" role="alert">{error}</div>}

      <section className="ai-section">
        <h3>Specification help</h3>
        <label className="field-label" htmlFor="ai-target">Requirement</label>
        <select id="ai-target" className="mini ai-full" value={targetReqId}
          onChange={(e) => setTargetReqId(e.target.value)}>
          {requirements.length === 0 && <option value="">(no requirements in this spec)</option>}
          {requirements.map((r) => <option key={r.id} value={r.id}>{r.id} — {r.title}</option>)}
        </select>

        <div className="ai-actions">
          <button className="btn-ghost" disabled={needsTarget || busy !== null}
            onClick={() => void runBusy("criteria", async () => {
              const res = await api.aiSuggestCriteria(doc.id, targetReqId);
              setCriteria(res.criteria);
            })}>
            {busy === "criteria" ? "Thinking…" : "Suggest acceptance criteria"}
          </button>
        </div>

        {criteria.length > 0 && (
          <div className="ai-results">
            <p className="muted">Suggestions — nothing is saved until you add them:</p>
            {criteria.map((c, i) => (
              <div className="ai-suggestion" key={i}>
                <span>{c}</span>
                <button className="btn-ghost" onClick={() => {
                  onApplyCriteria(targetReqId, [c]);
                  setCriteria((prev) => prev.filter((_, j) => j !== i));
                }}>+ Add</button>
              </div>
            ))}
            <button className="btn-primary" onClick={() => {
              onApplyCriteria(targetReqId, criteria);
              setCriteria([]);
            }}>Add all</button>
          </div>
        )}

        <label className="field-label" htmlFor="ai-draft">Draft a requirement</label>
        <textarea id="ai-draft" className="doc-input" rows={3} value={draftPrompt}
          placeholder="e.g. Users must be able to reset a forgotten password via an emailed link that expires after 30 minutes"
          onChange={(e) => setDraftPrompt(e.target.value)} />
        <div className="ai-actions">
          <button className="btn-ghost" disabled={!draftPrompt.trim() || busy !== null}
            onClick={() => void runBusy("draft", async () => {
              setDraft(await api.aiDraftRequirement(draftPrompt.trim(), doc.id));
            })}>
            {busy === "draft" ? "Drafting…" : "Draft requirement"}
          </button>
        </div>
        {draft && (
          <div className="ai-results">
            <p><b>{draft.title}</b></p>
            {draft.description && <p className="muted">{draft.description}</p>}
            <ul className="ai-bullets">
              {draft.criteria.map((c, i) => <li key={i}>{c}</li>)}
            </ul>
            <button className="btn-primary" onClick={() => { onInsertDraft(draft); setDraft(null); setDraftPrompt(""); }}>
              Insert requirement
            </button>
          </div>
        )}
      </section>

      <section className="ai-section">
        <h3>Development help</h3>
        <div className="ai-actions">
          <button className="btn-ghost" disabled={needsTarget || busy !== null}
            onClick={() => void runBusy("tests", async () => {
              const res = await api.aiSuggestTests(doc.id, targetReqId);
              setTestCode(res.code);
              setTestSource(res.source);
            })}>
            {busy === "tests" ? "Generating…" : "Generate test code"}
          </button>
          <button className="btn-ghost" disabled={busy !== null}
            onClick={() => void runBusy("explain", async () => {
              const res = await api.aiExplainFailures();
              setExplanation(res.explanation);
            })}>
            {busy === "explain" ? "Analysing…" : "Explain latest failures"}
          </button>
        </div>
        {testCode && (
          <div className="ai-results">
            <p className="muted">
              Source: {testSource === "ai" ? "AI provider" : "deterministic template (no AI provider configured)"}
            </p>
            <pre className="ai-code">{testCode}</pre>
            <button className="btn-ghost" onClick={() => {
              void navigator.clipboard?.writeText(testCode).then(() => {
                setCopied(true);
                setTimeout(() => setCopied(false), 1600);
              });
            }}>{copied ? "Copied ✓" : "Copy code"}</button>
          </div>
        )}
        {explanation && (
          <div className="ai-results"><p style={{ whiteSpace: "pre-wrap" }}>{explanation}</p></div>
        )}
      </section>

      <section className="ai-section">
        <h3>Ask about this project</h3>
        <div className="ai-chat-log">
          {chat.length === 0 && <p className="muted">e.g. “What should I work on next to verify USR-001?” — the assistant sees your spec and verification state.</p>}
          {chat.map((m, i) => (
            <div key={i} className={`ai-msg ${m.role}`}>
              <b>{m.role === "user" ? "You" : "AI"}:</b> <span style={{ whiteSpace: "pre-wrap" }}>{m.content}</span>
            </div>
          ))}
        </div>
        <div className="ai-chat-row">
          <input className="ai-input" value={chatInput} aria-label="Chat message"
            placeholder="Ask the AI…"
            onChange={(e) => setChatInput(e.target.value)}
            onKeyDown={(e) => {
              if (e.key !== "Enter" || !chatInput.trim() || busy) return;
              const text = chatInput.trim();
              setChatInput("");
              void runBusy("chat", async () => {
                const history = [...chat, { role: "user" as const, content: text }];
                setChat(history);
                const res = await api.aiChat(history);
                setChat((prev) => [...prev, { role: "assistant", content: res.reply }]);
              });
            }} />
          <button className="btn-primary" disabled={!chatInput.trim() || busy !== null}
            onClick={() => {
              const text = chatInput.trim();
              setChatInput("");
              void runBusy("chat", async () => {
                const history = [...chat, { role: "user" as const, content: text }];
                setChat(history);
                const res = await api.aiChat(history);
                setChat((prev) => [...prev, { role: "assistant", content: res.reply }]);
              });
            }}>
            {busy === "chat" ? "…" : "Send"}
          </button>
        </div>
      </section>
    </aside>
  );
}
