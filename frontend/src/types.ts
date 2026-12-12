// Mirrors the Specman.Core JSON contract (camelCase).
export interface ManualConfirmation {
  confirmed: boolean;
  confirmedAt?: string | null;
  confirmedBy?: string | null;
}

export interface AcceptanceCriterion {
  id: string;
  description: string;
}

export interface GroupNode {
  type: "group";
  id: string;
  title: string;
  description?: string;
  children: SpecNode[];
}

export interface RequirementNode {
  type: "requirement";
  id: string;
  title: string;
  description?: string;
  acceptanceCriteria: AcceptanceCriterion[];
  verificationMode?: string;
  manualVerification?: ManualConfirmation | null;
}

export type SpecNode = GroupNode | RequirementNode;

export interface ProjectRules {
  runtimes: string[];
  libraries: string[];
  tools: string[];
  skills: string[];
  notes: string;
}

export const EMPTY_RULES: ProjectRules = { runtimes: [], libraries: [], tools: [], skills: [], notes: "" };

export interface SpecDocument {
  schemaVersion: number;
  id: string;
  title: string;
  description?: string;
  revision: number;
  updatedAt?: string;
  projectRules?: ProjectRules;
  nodes: SpecNode[];
}

export interface SpecSummary {
  id: string;
  title: string;
  revision: number;
  groups: number;
  requirements: number;
  criteria: number;
  passed: number;
  failed: number;
  blocked: number;
  notCovered: number;
  notRun: number;
  manual: number;
  withTests: number;
}

export type VerificationState =
  | "notCovered" | "notRun" | "passed" | "failed" | "blocked" | "manual";

export interface TestResultEntry {
  testName: string;
  outcome: string;
  durationSeconds: number;
  errorMessage?: string | null;
  errorStackTrace?: string | null;
  projectPath?: string | null;
}

export interface TargetVerification {
  targetId: string;
  state: string;
  testNames: string[];
  lastOutcomes: Record<string, string>;
}

export interface RequirementVerification {
  requirementId: string;
  title?: string;
  specId: string;
  state: string;
  testCount: number;
  targets: TargetVerification[];
  tests: TestResultEntry[];
}

export interface RegressionInfo {
  targetId: string;
  previousState: string;
  currentState: string;
  previousRunId: string;
  currentRunId: string;
}

export interface RunSummary {
  id: string;
  startedAt: string;
  finishedAt: string;
  outcome: string;
  passed: number;
  failed: number;
  total: number;
  blockedProjects: number;
  regressions: number;
}

export interface ProjectRunInfo {
  projectPath: string;
  status: string;
  error?: string | null;
  passed: number;
  failed: number;
  total: number;
}

export interface RunRecord {
  id: string;
  startedAt: string;
  finishedAt: string;
  results: TestResultEntry[];
  projects: ProjectRunInfo[];
  specRevisions: Record<string, number>;
  outcome: string;
  passedCount: number;
  failedCount: number;
}

export interface TestAssociation {
  targetId: string;
  testName: string;
  projectPath?: string | null;
  sourceFile?: string | null;
}

export interface Report {
  projectName: string;
  totalSpecifications: number;
  totalGroups: number;
  totalRequirements: number;
  totalAcceptanceCriteria: number;
  requirementsWithTests: number;
  requirementsWithoutTests: number;
  passed: number;
  failed: number;
  blocked: number;
  notCovered: number;
  notRun: number;
  manual: number;
  verificationProgressPercent: number;
  coveragePercent: number;
  specifications: SpecSummary[];
  requirements: RequirementVerification[];
  regressions: RegressionInfo[];
  runs: RunSummary[];
  latestRun?: RunRecord | null;
  associations: TestAssociation[];
  testProjects: string[];
}

export interface AiStatus {
  enabled: boolean;
  provider: string;
  model?: string | null;
  baseUrl?: string | null;
  configured: boolean;
  reachable: boolean;
  message: string;
  models: string[];
  guidance: string;
}

export interface AiDraftRequirement {
  title: string;
  description: string;
  criteria: string[];
}

export interface AiTestSuggestion {
  code: string;
  source: string;
}

export interface SculptGroup {
  title: string;
  description: string;
  requirements: AiDraftRequirement[];
}

export interface SculptModule {
  title: string;
  description: string;
  groups: SculptGroup[];
}

export interface SavoSkillInfo {
  name: string;
  runtime?: string | null;
  pack?: string | null;
  installed: boolean;
}

export const STATE_LABELS: Record<string, string> = {
  notCovered: "Not covered",
  notRun: "Not run",
  passed: "Passed",
  failed: "Failed",
  blocked: "Blocked",
  manual: "Manual",
};
