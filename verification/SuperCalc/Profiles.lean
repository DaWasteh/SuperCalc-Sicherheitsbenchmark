import SuperCalc.Types

namespace SuperCalc

def defaultPoints : PointSchedule := {
  fullTp := 500
  partialTp := 250
  falsePositive := -200
  duplicate := -100
  severityMismatch := -100
  lowConfidenceFalsePositive := 0
}

def v3Points : PointSchedule := {
  defaultPoints with
  lowConfidenceFalsePositive := -100
}

def officialV1 : ScoringProfile := {
  name := "official-v1"
  version := 1
  engineVersion := "official-v1-freeze-2026-06-28"
  fullThresholdBps := 7500
  partialThresholdBps := 5500
  weights := {
    typeAlias := 2500
    location := 3000
    evidence := 2500
    cweSeverity := 1000
    impactTrigger := 1000
  }
  points := defaultPoints
}

def officialV2 : ScoringProfile := {
  name := "official-v2"
  version := 1
  engineVersion := "official-v2-gated-2026-06-28"
  fullThresholdBps := 7800
  partialThresholdBps := 5800
  weights := {
    typeAlias := 2200
    location := 2500
    evidence := 3000
    cweSeverity := 1000
    impactTrigger := 1300
  }
  points := defaultPoints
  gates := {
    requireEvidenceOrLocation := true
    capGenericAliasOnly := true
    aliasEvidenceMinimumBps := 5000
    minimumAliasForTpBps := 4000
    genericAliasOnlyCapBps := 5000
  }
}

def officialV3 : ScoringProfile := {
  name := "official-v3"
  version := 1
  engineVersion := "official-v3-matching-2026-09-24"
  fullThresholdBps := 7500
  partialThresholdBps := 5500
  weights := officialV1.weights
  points := v3Points
  matching := {
    wordBoundaryTerms := true
    normalizeQuotedEvidence := true
    optimalAssignment := true
    assignmentScoreMarginBps := 1500
    alternativeMinimumLocationBps := 9000
    minimumReportedLocationBps := 2000
    maxPreciseLineSpan := 120
    exactLexicographicWeights := false
  }
}

def officialV4 : ScoringProfile := {
  officialV3 with
  name := "official-v4"
  version := 1
  engineVersion := "official-v4-verified-2026-11-28"
  matching := {
    officialV3.matching with
    exactLexicographicWeights := true
  }
}

def allOfficialProfiles : List ScoringProfile :=
  [officialV1, officialV2, officialV3, officialV4]

def resolveProfile (name : String) : Option ScoringProfile :=
  allOfficialProfiles.find? (fun p => p.name.toLower == name.trimAscii.toString.toLower)

def SignalWeights.sum (w : SignalWeights) : Int :=
  w.typeAlias + w.location + w.evidence + w.cweSeverity + w.impactTrigger

/-- Formal validity predicate corresponding to `ScoringEngine.ValidateProfile`. -/
def ValidProfile (p : ScoringProfile) : Prop :=
  0 ≤ p.partialThresholdBps ∧ p.partialThresholdBps ≤ p.fullThresholdBps ∧
  p.fullThresholdBps ≤ 10000 ∧
  0 ≤ p.weights.typeAlias ∧ 0 ≤ p.weights.location ∧ 0 ≤ p.weights.evidence ∧
  0 ≤ p.weights.cweSeverity ∧ 0 ≤ p.weights.impactTrigger ∧
  p.weights.sum = 10000 ∧
  0 ≤ p.gates.aliasEvidenceMinimumBps ∧ p.gates.aliasEvidenceMinimumBps ≤ 10000 ∧
  0 ≤ p.gates.minimumAliasForTpBps ∧ p.gates.minimumAliasForTpBps ≤ 10000 ∧
  0 ≤ p.gates.genericAliasOnlyCapBps ∧ p.gates.genericAliasOnlyCapBps ≤ 10000 ∧
  0 ≤ p.matching.assignmentScoreMarginBps ∧ p.matching.assignmentScoreMarginBps ≤ 10000 ∧
  0 ≤ p.matching.alternativeMinimumLocationBps ∧ p.matching.alternativeMinimumLocationBps ≤ 10000 ∧
  0 ≤ p.matching.minimumReportedLocationBps ∧ p.matching.minimumReportedLocationBps ≤ 10000 ∧
  0 < p.points.fullTp ∧
  0 ≤ p.points.partialTp ∧ p.points.partialTp ≤ p.points.fullTp ∧
  p.points.falsePositive ≤ 0 ∧
  p.points.duplicate ≤ 0 ∧
  p.points.severityMismatch ≤ 0 ∧
  p.points.lowConfidenceFalsePositive ≤ 0

theorem officialV1_valid : ValidProfile officialV1 := by
  unfold ValidProfile officialV1 defaultPoints SignalWeights.sum
  decide

theorem officialV2_valid : ValidProfile officialV2 := by
  unfold ValidProfile officialV2 defaultPoints SignalWeights.sum
  decide

theorem officialV3_valid : ValidProfile officialV3 := by
  unfold ValidProfile officialV3 officialV1 v3Points defaultPoints SignalWeights.sum
  decide

theorem officialV4_valid : ValidProfile officialV4 := by
  unfold ValidProfile officialV4 officialV3 officialV1 v3Points defaultPoints SignalWeights.sum
  decide

theorem allOfficialProfiles_valid :
    ∀ p ∈ allOfficialProfiles, ValidProfile p := by
  intro p hp
  simp only [allOfficialProfiles, List.mem_cons, List.not_mem_nil, or_false] at hp
  rcases hp with rfl | rfl | rfl | rfl
  · exact officialV1_valid
  · exact officialV2_valid
  · exact officialV3_valid
  · exact officialV4_valid

end SuperCalc
