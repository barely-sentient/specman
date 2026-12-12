import { useState } from "react";
import type { Report, RunRecord } from "../../types";
import { api } from "../../api";
import { StatePill } from "../editor/Editor";

interface ReportViewProps {
  report: Report;
  onOpenRequirement: (specId: string, requirementId: string) => void;
  onRunTests: () => Promise<void>;
  running: boolean;
}

function fmtDate(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

export function ReportView({ report, onOpenRequirement, onRunTests, running }: ReportViewProps) {
  const [selectedRun, setSelectedRun] = useState<RunRecord | null>(null);
  const [loadingRun, setLoadingRun] = useState<string | null>(null);
  const [runError, setRunError] = useState<string | null>(null);

  const reqTitle = new Map<string, string>();
  // Titles are not in the report payload; show ids (clicking opens the document at the requirement).

  async function openRun(id: string) {
    setLoadingRun(id);
    setRunError(null);
    try {
      setSelectedRun(await api.getRun(id));
    } catch (e) {
      setRunError(e instanceof Error ? e.message : "Could not load run.");
    } finally {
      setLoadingRun(null);
    }
  }

  return (
    <div className="page-plain report">
      <h1>Verification report</h1>
      <p className="sub">
        Tests are evidence, not guarantees: “Passed” means associated tests passed in the latest run.
        Untested and unrun requirements are reported as such — never as passing.
        Verification progress is separate from implementation progress.
      </p>

      <div style={{ display: "flex", gap: 10, marginBottom: 18 }}>
        <button className="btn-primary" onClick={() => void onRunTests()} disabled={running}>
          {running ? "Running tests…" : "▶ Run tests"}
        </button>
      </div>

      <div className="cards">
        <div className="card big"><div className="num">{report.verificationProgressPercent.toFixed(1)}%</div><div className="lbl">Verification progress ({report.passed}/{report.totalRequirements} requirements passed)</div></div>
        <div className="card"><div className="num">{report.coveragePercent.toFixed(1)}%</div><div className="lbl">Coverage — requirements with tests ({report.requirementsWithTests}/{report.totalRequirements})</div></div>
        <div className="card"><div className="num">{report.passed}</div><div className="lbl">Passed</div></div>
        <div className="card"><div className="num">{report.failed}</div><div className="lbl">Failed</div></div>
        <div className="card"><div className="num">{report.notCovered}</div><div className="lbl">Not covered (no tests)</div></div>
        <div className="card"><div className="num">{report.notRun}</div><div className="lbl">Not run</div></div>
        <div className="card"><div className="num">{report.blocked}</div><div className="lbl">Blocked</div></div>
        <div className="card"><div className="num">{report.manual}</div><div className="lbl">Manual verification</div></div>
        <div className="card"><div className="num">{report.totalSpecifications}</div><div className="lbl">Specifications · {report.totalGroups} groups · {report.totalAcceptanceCriteria} criteria</div></div>
      </div>

      {report.testProjects.length > 0 && (
        <p className="muted">Test projects: {report.testProjects.join(", ")}</p>
      )}

      {report.regressions.length > 0 && (
        <>
          <h2 className="section-title">⚠ Regressions since previous run</h2>
          <div className="regression-list">
            {report.regressions.map((r) => (
              <div className="reg-row" key={r.targetId}>
                <span className="dot failed" />
                <code>{r.targetId}</code>
                <span>passed → <b>failed</b></span>
                <span className="muted">run {r.currentRunId.slice(0, 8)} (was {r.previousRunId.slice(0, 8)})</span>
              </div>
            ))}
          </div>
        </>
      )}

      <h2 className="section-title">Requirements</h2>
      {report.requirements.length === 0 ? (
        <p className="muted">No requirements yet. Create one in the Document view.</p>
      ) : (
        report.requirements.map((r) => (
          <button
            className="req-table-row"
            key={r.requirementId}
            onClick={() => onOpenRequirement(r.specId, r.requirementId)}
            title={reqTitle.get(r.requirementId) ?? "Open in document"}
          >
            <span className="rid">{r.requirementId}</span>
            <span className="rtitle">{r.title || r.requirementId}</span>
            <span className="tcount">{r.testCount} test{r.testCount === 1 ? "" : "s"}</span>
            <StatePill state={r.state} />
          </button>
        ))
      )}

      <h2 className="section-title">Run history</h2>
      {runError && <p className="fail-detail">{runError}</p>}
      {report.runs.length === 0 ? (
        <p className="muted">No runs yet. Use “Run tests” to execute associated .NET tests.</p>
      ) : (
        report.runs.map((run) => (
          <div key={run.id}>
            <button className="run-card" onClick={() => void openRun(run.id)}>
              <span className="run-head">
                <StatePill state={run.outcome === "passed" ? "passed" : run.outcome === "blocked" ? "blocked" : "failed"} />
                <b>{fmtDate(run.startedAt)}</b>
                <span className="muted">{loadingRun === run.id ? "loading…" : ""}</span>
              </span>
              <span className="run-meta">
                {run.passed} passed · {run.failed} failed · {run.total} total
                {run.blockedProjects > 0 ? ` · ${run.blockedProjects} blocked project(s)` : ""}
                {run.regressions > 0 ? ` · ${run.regressions} regression(s)` : ""}
              </span>
            </button>
            {selectedRun?.id === run.id && (
              <div className="run-detail">
                {selectedRun.projects.filter((p) => p.status === "blocked").map((p) => (
                  <div key={p.projectPath}>
                    <p><b>Blocked:</b> <code>{p.projectPath}</code></p>
                    <div className="fail-detail">{p.error ?? "Test project did not run."}</div>
                  </div>
                ))}
                {selectedRun.results.filter((t) => t.outcome === "failed").length === 0 ? (
                  <p className="muted">No failed tests in this run.</p>
                ) : (
                  selectedRun.results.filter((t) => t.outcome === "failed").map((t) => (
                    <div key={t.testName}>
                      <div className="test-row"><span className="dot failed" /><code>{t.testName}</code></div>
                      {t.errorMessage && <div className="fail-detail">{t.errorMessage}</div>}
                    </div>
                  ))
                )}
                <p className="muted">Specification revisions: {Object.entries(selectedRun.specRevisions).map(([k, v]) => `${k} r${v}`).join(", ") || "—"}</p>
              </div>
            )}
          </div>
        ))
      )}
    </div>
  );
}
