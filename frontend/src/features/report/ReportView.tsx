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

  const total = Math.max(report.totalRequirements, 1);
  const seg = (n: number) => `${(100 * n) / total}%`;

  return (
    <div className="page report">
      <div className="report-head">
        <div>
          <h1>Verification report</h1>
          <p className="sub">
            “Passed” means tagged tests passed in the latest run. Untested and unrun work is shown as-is — never as passing.
          </p>
        </div>
        <button className="btn-primary" onClick={() => void onRunTests()} disabled={running}>
          {running ? "Running…" : "Run Tests"}
        </button>
      </div>

      <div className="card report-summary">
        <div className="report-pct">{report.verificationProgressPercent.toFixed(1)}%</div>
        <div className="report-summary-main">
          <div className="seg-bar big" role="img" aria-label={`${report.passed} of ${report.totalRequirements} requirements passed`}>
            {report.passed > 0 && <span className="seg passed" style={{ width: seg(report.passed) }} />}
            {report.failed > 0 && <span className="seg failed" style={{ width: seg(report.failed) }} />}
            {report.blocked > 0 && <span className="seg blocked" style={{ width: seg(report.blocked) }} />}
            {report.manual > 0 && <span className="seg manual" style={{ width: seg(report.manual) }} />}
          </div>
          <p className="report-stats">
            {report.passed} passed · {report.failed} failed · {report.notCovered} not covered · {report.notRun} not run · {report.blocked} blocked · {report.manual} manual
          </p>
          <p className="muted" style={{ margin: "4px 0 0" }}>
            Coverage: {report.coveragePercent.toFixed(1)}% of requirements have tests ({report.requirementsWithTests}/{report.totalRequirements}) · {report.totalSpecifications} specification(s) · {report.totalGroups} groups · {report.totalAcceptanceCriteria} checklist items
          </p>
          {report.testProjects.length > 0 && (
            <p className="muted" style={{ margin: "2px 0 0" }}>Test projects: {report.testProjects.join(", ")}</p>
          )}
        </div>
      </div>

      {report.regressions.length > 0 && (
        <>
          <h2 className="section-title">Regressions since the previous run</h2>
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
        <div className="card report-list">
          {report.requirements.map((r) => (
            <button
              className="report-row"
              key={r.requirementId}
              onClick={() => onOpenRequirement(r.specId, r.requirementId)}
            >
              <span className={`dot ${r.state}`} style={{ marginTop: 7 }} />
              <span className="rid">{r.requirementId}</span>
              <span className="rtitle">{r.title || r.requirementId}</span>
              <span className="tcount">{r.testCount} test{r.testCount === 1 ? "" : "s"}</span>
              <StatePill state={r.state} />
            </button>
          ))}
        </div>
      )}

      <h2 className="section-title">Run history</h2>
      {runError && <div className="fail-detail" role="alert">{runError}</div>}
      {report.runs.length === 0 ? (
        <p className="muted">No runs yet. Press Run Tests to execute your tagged tests.</p>
      ) : (
        <div className="card report-list">
          {report.runs.map((run) => (
            <div key={run.id}>
              <button className="report-row" onClick={() => void openRun(run.id)}>
                <StatePill state={run.outcome === "passed" ? "passed" : run.outcome === "blocked" ? "blocked" : "failed"} />
                <span className="rtitle">
                  <b>{fmtDate(run.startedAt)}</b>
                  <span className="muted" style={{ display: "block", fontSize: 12.5 }}>
                    {run.passed} passed · {run.failed} failed · {run.total} total
                    {run.blockedProjects > 0 ? ` · ${run.blockedProjects} blocked project(s)` : ""}
                    {run.regressions > 0 ? ` · ${run.regressions} regression(s)` : ""}
                    {loadingRun === run.id ? " · loading…" : ""}
                  </span>
                </span>
              </button>
              {selectedRun?.id === run.id && (
                <div className="run-detail-inner">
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
          ))}
        </div>
      )}
    </div>
  );
}
