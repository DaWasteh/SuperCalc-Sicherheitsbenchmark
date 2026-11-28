import SuperCalc.FixedPoint

namespace SuperCalc

/-- Controlled severity vocabulary matching `GroundTruthStore` and `ScoringEngine`. -/
inductive Severity where
  | informational
  | low
  | medium
  | high
  | critical
  | unknown
  deriving DecidableEq, Repr, Inhabited

namespace Severity

def parse (s : String) : Severity :=
  match s.trimAscii.toString.toLower with
  | "informational" => .informational
  | "low" => .low
  | "medium" => .medium
  | "high" => .high
  | "critical" => .critical
  | _ => .unknown

/-- Matches `ScoringEngine.IsSeverityMismatch`: empty/unknown reported severity is not a mismatch. -/
def isMismatch (reported expected : Severity) : Bool :=
  match reported with
  | .unknown => false
  | _ => reported != expected

theorem unknown_never_mismatch (expected : Severity) :
    isMismatch .unknown expected = false := rfl

theorem same_severity_never_mismatch (s : Severity) :
    isMismatch s s = false := by
  cases s <;> rfl

end Severity

/-- Five finding classifications matching `SuperCalcBenchmark.Core.FindingClassification`. -/
inductive FindingClassification where
  | fullTruePositive
  | partialTruePositive
  | falsePositive
  | duplicate
  | ignoredLowConfidence
  deriving DecidableEq, Repr

namespace FindingClassification

def isTruePositive : FindingClassification → Bool
  | .fullTruePositive => true
  | .partialTruePositive => true
  | _ => false

def toString : FindingClassification → String
  | .fullTruePositive => "FullTruePositive"
  | .partialTruePositive => "PartialTruePositive"
  | .falsePositive => "FalsePositive"
  | .duplicate => "Duplicate"
  | .ignoredLowConfidence => "IgnoredLowConfidence"

end FindingClassification

/-- Signal weights in basis points (10000 = 1.00). -/
structure SignalWeights where
  typeAlias : Int
  location : Int
  evidence : Int
  cweSeverity : Int
  impactTrigger : Int
  deriving DecidableEq, Repr

/-- Point schedule in cents (100 = 1.00 point, 500 = +5.0, 250 = +2.5, -200 = -2.0). -/
structure PointSchedule where
  fullTp : Int
  partialTp : Int
  falsePositive : Int
  duplicate : Int
  severityMismatch : Int
  lowConfidenceFalsePositive : Int
  deriving DecidableEq, Repr

/-- Hard-gate options in basis points (`official-v2`). -/
structure GateOptions where
  requireEvidenceOrLocation : Bool := false
  capGenericAliasOnly : Bool := false
  aliasEvidenceMinimumBps : Int := 0
  minimumAliasForTpBps : Int := 0
  genericAliasOnlyCapBps : Int := 0
  deriving DecidableEq, Repr

/-- Matching options in basis points (`official-v3` and `official-v4`). -/
structure MatchingOptions where
  wordBoundaryTerms : Bool := false
  normalizeQuotedEvidence : Bool := false
  optimalAssignment : Bool := false
  assignmentScoreMarginBps : Int := 0
  alternativeMinimumLocationBps : Int := 0
  minimumReportedLocationBps : Int := 0
  maxPreciseLineSpan : Nat := 0
  exactLexicographicWeights : Bool := false
  deriving DecidableEq, Repr

/-- Frozen scoring profile specification. -/
structure ScoringProfile where
  name : String
  version : Nat
  engineVersion : String
  fullThresholdBps : Int
  partialThresholdBps : Int
  weights : SignalWeights
  points : PointSchedule
  gates : GateOptions := {}
  matching : MatchingOptions := {}
  deriving DecidableEq, Repr

/-- Individual signal values in basis points (`0..10000`) for one `(finding, vulnerability)` pair. -/
structure SignalValues where
  typeAliasBps : Int
  locationBps : Int
  evidenceBps : Int
  cweSeverityBps : Int
  impactTriggerBps : Int
  deriving DecidableEq, Repr

/-- Finding metadata relevant to assignment and scoring. -/
structure FindingInput where
  index : Nat
  confidenceBps : Int
  reportedSeverity : Severity
  reportsLocation : Bool
  deriving DecidableEq, Repr

/-- Candidate evaluation record for a `(finding, vulnerability)` pair. -/
structure CandidateInput where
  findingIdx : Nat
  vulnIdx : Nat
  signals : SignalValues
  deriving DecidableEq, Repr

/-- Per-finding output ledger item. -/
structure FindingOutcome where
  findingIndex : Nat
  matchedVulnIdx : Option Nat
  matchScoreBps : Int
  classification : FindingClassification
  severityMismatch : Bool
  pointsCents : Int
  deriving DecidableEq, Repr

/-- Aggregated counts for a scored run. -/
structure ScoreCounts where
  scoreableCount : Nat
  findingCount : Nat
  fullTp : Nat
  partialTp : Nat
  falsePositives : Nat
  duplicates : Nat
  ignoredLowConfidence : Nat
  missed : Nat
  deriving DecidableEq, Repr

end SuperCalc
