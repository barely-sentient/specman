import { useCallback, useEffect, useRef, useState } from "react";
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
  { value: "opencode-cli", label: "OpenCode CLI — sign in once, no API key" },
  { value: "ollama", label: "Ollama (on my computer)" },
  { value: "opencode-go", label: "OpenCode Go (API key)" },
  { value: "opencode-zen", label: "OpenCode Zen (API key)" },
  { value: "openai", label: "OpenAI (API key)" },
  { value: "openai-compatible", label: "Other AI service (custom address)" },
];

interface ChatEntry { role: "user" | "assistant"; content: string }

/**
 * Model picker combobox. Deliberately NOT a native <datalist>: Chromium anchors
 * datalist popups incorrectly inside scrolled/overflow containers (it can render
 * at the wrong side of the viewport). This custom list is positioned relative to
 * the input, so it always opens directly beneath it.
 */
function ModelCombo({ id, value, models, placeholder, onChange }: {
  id: string;
  value: string;
  models: string[];
  placeholder: string;
  onChange: (v: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const [highlight, setHighlight] = useState(0);
  const query = value.trim().toLowerCase();
  const filtered = query ? models.filter((m) => m.toLowerCase().includes(query)) : models;
  const showList = open && filtered.length > 0;

  function pick(m: string) {
    onChange(m);
    setOpen(false);
  }

  return (
    <div className="ai-combo">
      <input
        id={id}
        className="ai-input"
        value={value}
        placeholder={placeholder}
        role="combobox"
        aria-expanded={showList}
        aria-controls={`${id}-list`}
        autoComplete="off"
        onChange={(e) => { onChange(e.target.value); setOpen(true); setHighlight(0); }}
        onFocus={() => { setOpen(true); setHighlight(0); }}
        onBlur={() => setOpen(false)}
        onKeyDown={(e) => {
          if (e.key === "ArrowDown") { e.preventDefault(); setOpen(true); setHighlight((h) => Math.min(h + 1, filtered.length - 1)); }
          else if (e.key === "ArrowUp") { e.preventDefault(); setHighlight((h) => Math.max(h - 1, 0)); }
          else if (e.key === "Enter" && showList) { e.preventDefault(); const m = filtered[highlight]; if (m) pick(m); }
          else if (e.key === "Escape") setOpen(false);
        }}
      />
      <span className="ai-combo-caret" aria-hidden>▾</span>
      {showList && (
        <ul className="ai-combo-list" id={`${id}-list`} role="listbox">
          {filtered.map((m, i) => (
            <li key={m}>
              <button
                type="button"
                role="option"
                aria-selected={i === highlight}
                className={`ai-combo-item ${i === highlight ? "active" : ""}`}
                onMouseDown={(e) => { e.preventDefault(); pick(m); }}
                onMouseEnter={() => setHighlight(i)}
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
  const [loadingStatus, setLoadingStatus] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [waiting, setWaiting] = useState(false);
  const [signInMsg, setSignInMsg] = useState<string | null>(null);

  // Advanced (provider) settings state
  const [provider, setProvider] = useState("opencode-cli");
  const [model, setModel] = useState("");
  const [baseUrl, setBaseUrl] = useState("");
  const [models, setModels] = useState<string[]>([]);
  const [savingConfig, setSavingConfig] = useState(false);

  const [busy, setBusy] = useState<string | null>(null);
  const requirements = flattenRequirements(doc);
  const [targetReqId, setTargetReqId] = useState<string>(requirements[0]?.id ?? "");
  const [criteria, setCriteria] = useState<string[]>([]);
  const [draftPrompt, setDraftPrompt] = useState("");
  const [draft, setDraft] = useState<AiDraftRequirement | null>(null);
  const [testCode, setTestCode] = useState<string | null>(null);
  const [testSource, setTestSource] = useState<string | null>(null);
  const [explanation, setExplanation] = useState<string | null>(null);
  const [chat, setChat] = useState<ChatEntry[]>([]);
  const [chatInput, setChatInput] = useState("");
  const [copied, setCopied] = useState(false);
  const pollRef = useRef<number | undefined>(undefined);

  const connected = !!status?.reachable && !!status?.configured;

  const applyStatus = useCallback((s: AiStatus) => {
    setStatus(s);
    setProvider(s.provider);
    setModel(s.model ?? "");
    setBaseUrl(s.baseUrl ?? "");
    setModels(s.models);
  }, []);

  const loadStatus = useCallback(async (silent = false) => {
    if (!silent) setLoadingStatus(true);
    try {
      applyStatus(await api.aiStatus());
      setError(null);
      return true;
    } catch (e) {
      if (!silent) setError(e instanceof Error ? e.message : "Could not check the AI connection.");
      return false;
    } finally {
      if (!silent) setLoadingStatus(false);
    }
  }, [applyStatus]);

  useEffect(() => { void loadStatus(); }, [loadStatus]);

  useEffect(() => {
    if (!requirements.some((r) => r.id === targetReqId))
      setTargetReqId(requirements[0]?.id ?? "");
  }, [requirements, targetReqId]);

  // While waiting for sign-in: poll until the provider answers.
  useEffect(() => {
    if (!waiting) return;
    pollRef.current = window.setInterval(async () => {
      try {
        const s = await api.aiStatus();
        applyStatus(s);
        if (s.reachable && s.configured) setWaiting(false);
      } catch { /* keep waiting; user may still be approving */ }
    }, 3000);
    return () => window.clearInterval(pollRef.current);
  }, [waiting, applyStatus]);

  async function runBusy(key: string, fn: () => Promise<void>) {
    setBusy(key);
    setError(null);
    try { await fn(); }
    catch (e) { setError(e instanceof Error ? e.message : "Something went wrong. Please try again."); }
    finally { setBusy(null); }
  }

  async function connectOpenCode() {
    await runBusy("connect", async () => {
      if (status?.provider !== "opencode-cli") {
        await api.saveAiConfig({ enabled: true, provider: "opencode-cli", model: null, baseUrl: null, apiKeyEnv: null });
        setProvider("opencode-cli");
        setModel("");
      }
      const res = await api.opencodeSignin();
      setSignInMsg(res.instructions);
      setWaiting(true);
    });
  }

  async function saveConfig() {
    setSavingConfig(true);
    setError(null);
    try {
      await api.saveAiConfig({
        enabled: true, provider, model: model.trim() || null,
        baseUrl: baseUrl.trim() || null, apiKeyEnv: null,
      });
      await loadStatus();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not save settings.");
    } finally {
      setSavingConfig(false);
    }
  }

  const needsTarget = !targetReqId;

  return (
    <aside className="ai-panel" aria-label="AI assistant">
      <div className="ai-head">
        <h2>AI assistant</h2>
        <button className="icon-btn" onClick={onClose} aria-label="Close AI panel">✕</button>
      </div>

      {error && <div className="fail-detail" role="alert">{error}</div>}

      {loadingStatus && !status ? (
        <p className="muted">Checking your AI connection…</p>
      ) : (
        <>
          {!connected && (
            <section className="ai-connect" aria-label="Connect AI">
              <h3>Connect AI — about 30 seconds</h3>
              <p>
                Specman can use your OpenCode account to suggest checklist items and write tests for you.
                You'll sign in in your browser and click <b>Allow</b>. That's it.
              </p>
              <ol className="ai-steps">
                <li>Click the button below.</li>
                <li>Your browser opens OpenCode — sign in and click <b>Allow</b>.</li>
                <li>Come back here. This page notices on its own. <b>No keys to copy, ever</b> — and Specman never sees your password.</li>
              </ol>
              {signInMsg && <p className="muted ai-signin-msg">{signInMsg}</p>}
              {waiting ? (
                <div>
                  <p className="ai-waiting" role="status">Waiting for you to approve in the browser…</p>
                  <button className="btn-ghost" onClick={() => setWaiting(false)}>Cancel</button>
                </div>
              ) : (
                <button className="btn-primary ai-big" disabled={busy !== null} onClick={() => void connectOpenCode()}>
                  {busy === "connect" ? "Opening your browser…" : "Connect OpenCode"}
                </button>
              )}
              <p className="muted" style={{ marginTop: 10 }}>
                No OpenCode account? Free models work right away — or{" "}
                <button className="edit-link" onClick={() => { setProvider("ollama"); setShowAdvanced(true); }}>
                  use Ollama on my own computer
                </button>{" "}
                instead.
              </p>
            </section>
          )}

          {connected && (
            <>
              <p className="ai-status ok">✓ AI is connected — pick something below.</p>

              <section className="ai-section">
                <h3>Help with the specification</h3>
                <label className="field-label" htmlFor="ai-target">Requirement</label>
                <select id="ai-target" className="mini ai-full" value={targetReqId}
                  onChange={(e) => setTargetReqId(e.target.value)}>
                  {requirements.length === 0 && <option value="">(no requirements in this spec yet)</option>}
                  {requirements.map((r) => <option key={r.id} value={r.id}>{r.id} — {r.title}</option>)}
                </select>

                <div className="ai-actions">
                  <button className="btn-primary" disabled={needsTarget || busy !== null}
                    onClick={() => void runBusy("criteria", async () => {
                      const res = await api.aiSuggestCriteria(doc.id, targetReqId);
                      setCriteria(res.criteria);
                    })}>
                    {busy === "criteria" ? "Thinking…" : "Suggest checklist items"}
                  </button>
                </div>
                <p className="muted">Checklist items are reviewer's notes for "what must be true". Nothing is saved until you click Add.</p>

                {criteria.length > 0 && (
                  <div className="ai-results">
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

                <label className="field-label" htmlFor="ai-draft">New requirement idea</label>
                <textarea id="ai-draft" className="doc-input" rows={3} value={draftPrompt}
                  placeholder="In plain words, e.g. Users must be able to reset a forgotten password with a link that expires after 30 minutes"
                  onChange={(e) => setDraftPrompt(e.target.value)} />
                <div className="ai-actions">
                  <button className="btn-ghost" disabled={!draftPrompt.trim() || busy !== null}
                    onClick={() => void runBusy("draft", async () => {
                      setDraft(await api.aiDraftRequirement(draftPrompt.trim(), doc.id));
                    })}>
                    {busy === "draft" ? "Writing…" : "Draft it for me"}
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
                      Add to my specification
                    </button>
                  </div>
                )}
              </section>

              <section className="ai-section">
                <h3>Help with building it</h3>
                <div className="ai-actions">
                  <button className="btn-ghost" disabled={needsTarget || busy !== null}
                    onClick={() => void runBusy("tests", async () => {
                      const res = await api.aiSuggestTests(doc.id, targetReqId);
                      setTestCode(res.code);
                      setTestSource(res.source);
                    })}>
                    {busy === "tests" ? "Writing…" : "Write tests for this"}
                  </button>
                  <button className="btn-ghost" disabled={busy !== null}
                    onClick={() => void runBusy("explain", async () => {
                      const res = await api.aiExplainFailures();
                      setExplanation(res.explanation);
                    })}>
                    {busy === "explain" ? "Looking…" : "Explain what's broken"}
                  </button>
                </div>
                {testCode && (
                  <div className="ai-results">
                    <pre className="ai-code">{testCode}</pre>
                    <button className="btn-ghost" onClick={() => {
                      void navigator.clipboard?.writeText(testCode).then(() => {
                        setCopied(true);
                        setTimeout(() => setCopied(false), 1600);
                      });
                    }}>{copied ? "Copied ✓" : "Copy code"}</button>
                    {testSource === "template" && (
                      <p className="muted">These are starter stubs — fill in your own code where it says TODO.</p>
                    )}
                  </div>
                )}
                {explanation && (
                  <div className="ai-results"><p style={{ whiteSpace: "pre-wrap" }}>{explanation}</p></div>
                )}
              </section>

              <section className="ai-section">
                <h3>Ask a question</h3>
                <div className="ai-chat-log">
                  {chat.length === 0 && <p className="muted">For example: “What should I do next to prove USR-001 works?” The AI can see this specification and its test results.</p>}
                  {chat.map((m, i) => (
                    <div key={i} className={`ai-msg ${m.role}`}>
                      <b>{m.role === "user" ? "You" : "AI"}:</b> <span style={{ whiteSpace: "pre-wrap" }}>{m.content}</span>
                    </div>
                  ))}
                </div>
                <div className="ai-chat-row">
                  <input className="ai-input" value={chatInput} aria-label="Chat message"
                    placeholder="Type your question…"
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
                    }}
                    onChange={(e) => setChatInput(e.target.value)} />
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
            </>
          )}

          <div className="ai-advanced-toggle">
            <button className="edit-link" onClick={() => setShowAdvanced((v) => !v)} aria-expanded={showAdvanced}>
              {showAdvanced ? "Hide advanced settings" : "Advanced settings (providers & API keys)"}
            </button>
          </div>

          {showAdvanced && (
            <section className="ai-section" aria-label="Advanced AI settings">
              <h3>Advanced</h3>
              <p className="muted">
                Most people never need this. The Connect button above is the easy path.
                API keys are read from your computer's environment — never typed in here, never stored in the project.
              </p>
              <label className="field-label" htmlFor="ai-provider">AI service</label>
              <select id="ai-provider" className="mini ai-full" value={provider}
                onChange={(e) => setProvider(e.target.value)}>
                {PROVIDERS.map((p) => <option key={p.value} value={p.value}>{p.label}</option>)}
              </select>
              <label className="field-label" htmlFor="ai-model">Model</label>
              <ModelCombo
                id="ai-model"
                value={model}
                models={models}
                placeholder={provider === "opencode-cli" ? "provider/model (blank = your OpenCode default)" : "model name"}
                onChange={setModel}
              />
              {(provider === "ollama" || provider === "openai-compatible") && (
                <>
                  <label className="field-label" htmlFor="ai-base">Address</label>
                  <input id="ai-base" className="ai-input" value={baseUrl}
                    placeholder={provider === "ollama" ? "http://localhost:11434" : "https://your-endpoint/v1"}
                    onChange={(e) => setBaseUrl(e.target.value)} />
                </>
              )}
              <div style={{ display: "flex", gap: 8, marginTop: 10, flexWrap: "wrap" }}>
                <button className="btn-primary" onClick={() => void saveConfig()} disabled={savingConfig}>
                  {savingConfig ? "Saving…" : "Save & check"}
                </button>
                <button className="btn-ghost" onClick={() => void loadStatus()}>Refresh</button>
                {provider.startsWith("opencode") && (
                  <button className="btn-ghost" disabled={busy !== null}
                    onClick={() => void connectOpenCode()}>
                    {busy === "connect" ? "Opening…" : "Open OpenCode sign-in"}
                  </button>
                )}
              </div>
              {status?.guidance && <p className="muted" style={{ marginTop: 8 }}>{status.guidance}</p>}
            </section>
          )}
        </>
      )}
    </aside>
  );
}
