import SuperCalc.Types
import SuperCalc.Profiles
import SuperCalc.Scoring
import SuperCalc.Adjudication
import SuperCalc.TruthAudit

namespace SuperCalc

/-- Run completion status matching `ArchiveRunScore.IsDegenerate`. -/
inductive RunCompletionStatus where
  | complete
  | manualAbort
  | loopDetected
  | truncated
  | emptyOutput
  deriving DecidableEq, Repr

/-- A stored blind detection run (Run 1 or Run 2). -/
structure DetectionRunRecord where
  runName : String
  profileTag : ScoredProfileTag
  status : RunCompletionStatus
  metrics : ScoringMetrics
  deriving DecidableEq, Repr

/-- Observational non-scoring behavioral diagnostics (`diagnostics-v1`). -/
structure BehavioralDiagnosticsSnapshot where
  version : String
  payloadHash : String
  deriving DecidableEq, Repr

/-- Observational non-scoring Denken-vs-Sagen snapshot. -/
structure ReasoningDisclosureSnapshot where
  thinkingTpCount : Nat
  outputTpCount : Nat
  deriving DecidableEq, Repr

/-- Complete benchmark session containing blind detection runs and non-scoring overlays. -/
structure BenchmarkSession where
  run1 : Option DetectionRunRecord
  run2 : Option DetectionRunRecord
  run3TruthAudit : Option TruthAuditSummary
  diagnostics : Option BehavioralDiagnosticsSnapshot
  reasoningDisclosure : Option ReasoningDisclosureSnapshot
  deriving Repr

/-- Eligibility predicate matching `ComparisonReport`: only complete runs are eligible. -/
def isEligibleDetectionRun (r : DetectionRunRecord) : Bool :=
  r.status == .complete

/--
Primary detection run selection matching `ComparisonSample.TryCreate`:
Run 2 when present and eligible, otherwise Run 1 when eligible, otherwise `none`.
Run 3 (`truth_audit`) can NEVER become the primary detection run.
-/
def selectPrimaryDetectionRun (s : BenchmarkSession) : Option DetectionRunRecord :=
  match s.run2 with
  | some r2 =>
    if isEligibleDetectionRun r2 then some r2
    else
      match s.run1 with
      | some r1 => if isEligibleDetectionRun r1 then some r1 else none
      | none => none
  | none =>
    match s.run1 with
    | some r1 => if isEligibleDetectionRun r1 then some r1 else none
    | none => none

/--
Comparison series filter matching `ComparisonReport` profile isolation:
selects only eligible primary runs whose profile tag is official-comparable and matches `targetProfile`.
-/
def filterSeriesForProfile (targetProfile : String) (sessions : List BenchmarkSession) :
    List DetectionRunRecord :=
  sessions.filterMap fun s =>
    match selectPrimaryDetectionRun s with
    | some r =>
      if isOfficialComparableTag r.profileTag && r.profileTag.profileName == targetProfile then
        some r
      else
        none
    | none => none

/-! ### Pipeline Non-Interference & Isolation Theorems -/

/-- Audit Separation: changing, adding, or removing Run 3 never affects primary detection scoring. -/
theorem run3_non_interference (s : BenchmarkSession) (audit' : Option TruthAuditSummary) :
    selectPrimaryDetectionRun { s with run3TruthAudit := audit' } = selectPrimaryDetectionRun s :=
  rfl

/-- Diagnostics Non-Interference: `diagnostics-v1` never alters primary detection scoring. -/
theorem diagnostics_non_interference (s : BenchmarkSession)
    (diag' : Option BehavioralDiagnosticsSnapshot)
    (rd' : Option ReasoningDisclosureSnapshot) :
    selectPrimaryDetectionRun { s with diagnostics := diag', reasoningDisclosure := rd' } =
      selectPrimaryDetectionRun s :=
  rfl

/-- Incomplete/degenerate runs are excluded from detection headlines (never reported as 0%). -/
theorem incomplete_runs_never_primary (s : BenchmarkSession)
    (h1 : ∀ r1, s.run1 = some r1 → r1.status ≠ .complete)
    (h2 : ∀ r2, s.run2 = some r2 → r2.status ≠ .complete) :
    selectPrimaryDetectionRun s = none := by
  unfold selectPrimaryDetectionRun isEligibleDetectionRun
  cases hr2 : s.run2 with
  | none =>
    cases hr1 : s.run1 with
    | none => rfl
    | some r1 =>
      have hne := h1 r1 hr1
      have hbeq : (r1.status == .complete) = false := by simp [hne]
      simp [hbeq]
  | some r2 =>
    have hne2 := h2 r2 hr2
    have hbeq2 : (r2.status == .complete) = false := by simp [hne2]
    simp only [hbeq2, Bool.false_eq_true, ↓reduceIte]
    cases hr1 : s.run1 with
    | none => rfl
    | some r1 =>
      have hne1 := h1 r1 hr1
      have hbeq1 : (r1.status == .complete) = false := by simp [hne1]
      simp [hbeq1]

/-- Profile Isolation: comparison filtering never pools distinct profiles or adjudicated runs. -/
theorem profile_isolation (targetProfile : String) (sessions : List BenchmarkSession)
    {r : DetectionRunRecord} (hr : r ∈ filterSeriesForProfile targetProfile sessions) :
    r.profileTag.profileName = targetProfile ∧
    isOfficialComparableTag r.profileTag = true ∧
    r.profileTag.isAdjudicated = false := by
  unfold filterSeriesForProfile at hr
  rcases List.mem_filterMap.mp hr with ⟨s, _, hsome⟩
  cases hp : selectPrimaryDetectionRun s with
  | none => simp [hp] at hsome
  | some r' =>
    simp only [hp] at hsome
    split at hsome
    · rename_i hcond
      injection hsome with heq
      subst heq
      simp only [Bool.and_eq_true, beq_iff_eq] at hcond
      rcases hcond with ⟨hcomp, hname⟩
      unfold isOfficialComparableTag at hcomp
      simp only [Bool.and_eq_true, Bool.not_eq_true'] at hcomp
      exact ⟨hname, by unfold isOfficialComparableTag; simp [hcomp.1, hcomp.2], hcomp.1⟩
    · cases hsome

/-! ### Abstract Blindness (Information-Flow Non-Interference for Prompts) -/

/-- Prompt-generation environment separating public inputs from hidden ground truth. -/
structure PromptEnv where
  sourceText : String
  schemaText : String
  run1Output : Option String
  hiddenGroundTruth : String
  deriving DecidableEq, Repr

def buildBlindRun1Prompt (env : PromptEnv) : String :=
  env.schemaText ++ "\n" ++ env.sourceText

def buildBlindRun2Prompt (env : PromptEnv) : String :=
  env.schemaText ++ "\n" ++ (env.run1Output.getD "") ++ "\n" ++ env.sourceText

/-- Run 1 and Run 2 prompt builders are strictly non-interferent with hidden ground truth. -/
theorem blind_runs_independent_of_ground_truth (env : PromptEnv) (gt' : String) :
    buildBlindRun1Prompt { env with hiddenGroundTruth := gt' } = buildBlindRun1Prompt env ∧
    buildBlindRun2Prompt { env with hiddenGroundTruth := gt' } = buildBlindRun2Prompt env :=
  ⟨rfl, rfl⟩

end SuperCalc
