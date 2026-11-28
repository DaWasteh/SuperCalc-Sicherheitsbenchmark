import SuperCalc.FixedPoint
import SuperCalc.Types
import SuperCalc.Profiles

namespace SuperCalc

/-- Predicate stating that all five signal values lie within `[0, 10000]` bps. -/
def ValidSignals (s : SignalValues) : Prop :=
  0 ≤ s.typeAliasBps ∧ s.typeAliasBps ≤ 10000 ∧
  0 ≤ s.locationBps ∧ s.locationBps ≤ 10000 ∧
  0 ≤ s.evidenceBps ∧ s.evidenceBps ≤ 10000 ∧
  0 ≤ s.cweSeverityBps ∧ s.cweSeverityBps ≤ 10000 ∧
  0 ≤ s.impactTriggerBps ∧ s.impactTriggerBps ≤ 10000

/--
Exact weighted signal sum scaled by `10^8` (product of bps weights and bps signals).
Dividing by `10000` with Banker's Rounding yields basis points (`0..10000`).
-/
def rawWeightedScoreScaled (p : ScoringProfile) (s : SignalValues) : Int :=
  p.weights.typeAlias * s.typeAliasBps +
  p.weights.location * s.locationBps +
  p.weights.evidence * s.evidenceBps +
  p.weights.cweSeverity * s.cweSeverityBps +
  p.weights.impactTrigger * s.impactTriggerBps

/-- Apply `official-v2` hard gates on a `10^8`-scaled score. -/
def applyProfileGatesScaled (p : ScoringProfile) (s : SignalValues) (scoreScaled : Int) : Int :=
  let blockCap := (p.partialThresholdBps - 1) * 10000
  let s1 :=
    if p.gates.requireEvidenceOrLocation && s.locationBps ≤ 0 && s.evidenceBps ≤ 0 then
      min scoreScaled blockCap
    else
      scoreScaled
  let s2 :=
    if p.gates.capGenericAliasOnly
        && s.typeAliasBps < p.gates.minimumAliasForTpBps
        && s.evidenceBps < p.gates.aliasEvidenceMinimumBps then
      min s1 blockCap
    else
      s1
  let s3 :=
    if p.gates.capGenericAliasOnly
        && 0 < s.typeAliasBps
        && s.locationBps ≤ 1500
        && s.evidenceBps ≤ 0 then
      min s2 (p.gates.genericAliasOnlyCapBps * 10000)
    else
      s2
  s3

/-- Apply `official-v3`/`official-v4` reported-location gate on a `10^8`-scaled score. -/
def applyLocationGateScaled (p : ScoringProfile) (s : SignalValues)
    (reportsLocation : Bool) (scoreScaled : Int) : Int :=
  if 0 < p.matching.minimumReportedLocationBps
      && reportsLocation
      && s.locationBps < p.matching.minimumReportedLocationBps then
    min scoreScaled ((p.partialThresholdBps - 1) * 10000)
  else
    scoreScaled

/-- Full candidate score in `10^8` scale after all profile gates. -/
def gatedScoreScaled (p : ScoringProfile) (s : SignalValues) (reportsLocation : Bool) : Int :=
  let raw := rawWeightedScoreScaled p s
  let afterV2 := applyProfileGatesScaled p s raw
  applyLocationGateScaled p s reportsLocation afterV2

/-- Rounded candidate match score in basis points (`0..10000`), matching `Math.Round(score, 4)`. -/
def finalCandidateScoreBps (p : ScoringProfile) (s : SignalValues) (reportsLocation : Bool) : Int :=
  roundDivToEven (gatedScoreScaled p s reportsLocation) 10000

theorem rawWeightedScoreScaled_bounds {p : ScoringProfile} {s : SignalValues}
    (hp : ValidProfile p) (hs : ValidSignals s) :
    0 ≤ rawWeightedScoreScaled p s ∧ rawWeightedScoreScaled p s ≤ 10000 * 10000 := by
  rcases hp with ⟨_, _, _, hw1, hw2, hw3, hw4, hw5, hsum, _⟩
  rcases hs with ⟨hs1l, hs1u, hs2l, hs2u, hs3l, hs3u, hs4l, hs4u, hs5l, hs5u⟩
  unfold rawWeightedScoreScaled
  unfold SignalWeights.sum at hsum
  have h1l : 0 ≤ p.weights.typeAlias * s.typeAliasBps := Int.mul_nonneg hw1 hs1l
  have h2l : 0 ≤ p.weights.location * s.locationBps := Int.mul_nonneg hw2 hs2l
  have h3l : 0 ≤ p.weights.evidence * s.evidenceBps := Int.mul_nonneg hw3 hs3l
  have h4l : 0 ≤ p.weights.cweSeverity * s.cweSeverityBps := Int.mul_nonneg hw4 hs4l
  have h5l : 0 ≤ p.weights.impactTrigger * s.impactTriggerBps := Int.mul_nonneg hw5 hs5l
  have h1u : p.weights.typeAlias * s.typeAliasBps ≤ p.weights.typeAlias * 10000 :=
    Int.mul_le_mul_of_nonneg_left hs1u hw1
  have h2u : p.weights.location * s.locationBps ≤ p.weights.location * 10000 :=
    Int.mul_le_mul_of_nonneg_left hs2u hw2
  have h3u : p.weights.evidence * s.evidenceBps ≤ p.weights.evidence * 10000 :=
    Int.mul_le_mul_of_nonneg_left hs3u hw3
  have h4u : p.weights.cweSeverity * s.cweSeverityBps ≤ p.weights.cweSeverity * 10000 :=
    Int.mul_le_mul_of_nonneg_left hs4u hw4
  have h5u : p.weights.impactTrigger * s.impactTriggerBps ≤ p.weights.impactTrigger * 10000 :=
    Int.mul_le_mul_of_nonneg_left hs5u hw5
  omega

theorem applyProfileGatesScaled_le (p : ScoringProfile) (s : SignalValues) (x : Int) :
    applyProfileGatesScaled p s x ≤ x := by
  unfold applyProfileGatesScaled
  dsimp only
  split <;> split <;> split <;> omega

theorem applyLocationGateScaled_le (p : ScoringProfile) (s : SignalValues) (r : Bool) (x : Int) :
    applyLocationGateScaled p s r x ≤ x := by
  unfold applyLocationGateScaled
  split <;> omega

/-- No gate can ever increase a candidate's match score. -/
theorem gate_never_increases_score (p : ScoringProfile) (s : SignalValues) (r : Bool) :
    gatedScoreScaled p s r ≤ rawWeightedScoreScaled p s := by
  unfold gatedScoreScaled
  dsimp only
  have h1 := applyLocationGateScaled_le p s r (applyProfileGatesScaled p s (rawWeightedScoreScaled p s))
  have h2 := applyProfileGatesScaled_le p s (rawWeightedScoreScaled p s)
  omega

theorem gatedScoreScaled_nonneg {p : ScoringProfile} {s : SignalValues} (r : Bool)
    (hp : ValidProfile p) (hs : ValidSignals s) (hpt : 1 ≤ p.partialThresholdBps) :
    0 ≤ gatedScoreScaled p s r := by
  have hraw := (rawWeightedScoreScaled_bounds hp hs).1
  rcases hp with ⟨_, _, _, _, _, _, _, _, _, _, _, _, _, hcap0, _, _⟩
  unfold gatedScoreScaled applyLocationGateScaled applyProfileGatesScaled
  dsimp only
  split <;> split <;> split <;> split <;> omega

theorem finalCandidateScoreBps_bounds {p : ScoringProfile} {s : SignalValues} (r : Bool)
    (hp : ValidProfile p) (hs : ValidSignals s) (hpt : 1 ≤ p.partialThresholdBps) :
    0 ≤ finalCandidateScoreBps p s r ∧ finalCandidateScoreBps p s r ≤ 10000 := by
  unfold finalCandidateScoreBps
  have h0 := gatedScoreScaled_nonneg r hp hs hpt
  have hub1 := gate_never_increases_score p s r
  have hub2 := (rawWeightedScoreScaled_bounds hp hs).2
  constructor
  · exact roundDivToEven_nonneg _ _ h0
  · exact roundDivToEven_le_bound _ 10000 10000 (by omega) h0 (by
      show gatedScoreScaled p s r ≤ ((10000 * 10000 : Nat) : Int)
      omega)

/-- Helper: if a `10^8`-scaled non-negative score is `≤ (t - 1) * 10000`, rounding keeps it `< t`. -/
private theorem round_below_threshold {x t : Int} (hx0 : 0 ≤ x) (ht : 1 ≤ t)
    (hcap : x ≤ (t - 1) * 10000) :
    roundDivToEven x 10000 < t := by
  have hk : roundDivToEven x 10000 ≤ ((t - 1).toNat : Int) :=
    roundDivToEven_le_bound x 10000 (t - 1).toNat (by omega) hx0 (by
      have : (((t - 1).toNat * 10000 : Nat) : Int) = (t - 1) * 10000 := by omega
      omega)
  omega

/-- `official-v2` gate: missing both location and evidence blocks any TP. -/
theorem v2_no_loc_no_ev_blocks_tp {p : ScoringProfile} {s : SignalValues} (r : Bool)
    (hp : ValidProfile p) (hs : ValidSignals s) (hpt : 1 ≤ p.partialThresholdBps)
    (hreq : p.gates.requireEvidenceOrLocation = true)
    (hloc : s.locationBps ≤ 0) (hev : s.evidenceBps ≤ 0) :
    finalCandidateScoreBps p s r < p.partialThresholdBps := by
  unfold finalCandidateScoreBps
  apply round_below_threshold (gatedScoreScaled_nonneg r hp hs hpt) hpt
  have hloc_le := applyLocationGateScaled_le p s r (applyProfileGatesScaled p s (rawWeightedScoreScaled p s))
  unfold gatedScoreScaled
  dsimp only
  have hv2_le : applyProfileGatesScaled p s (rawWeightedScoreScaled p s) ≤ (p.partialThresholdBps - 1) * 10000 := by
    unfold applyProfileGatesScaled
    have hcond : (p.gates.requireEvidenceOrLocation && decide (s.locationBps ≤ 0) && decide (s.evidenceBps ≤ 0)) = true := by
      simp [hreq, hloc, hev]
    simp only [hcond, ↓reduceIte]
    split <;> split <;> omega
  omega

/-- `official-v2` gate: weak alias combined with insufficient evidence blocks any TP. -/
theorem v2_weak_alias_and_evidence_blocks_tp {p : ScoringProfile} {s : SignalValues} (r : Bool)
    (hp : ValidProfile p) (hs : ValidSignals s) (hpt : 1 ≤ p.partialThresholdBps)
    (hcapOn : p.gates.capGenericAliasOnly = true)
    (halias : s.typeAliasBps < p.gates.minimumAliasForTpBps)
    (hev : s.evidenceBps < p.gates.aliasEvidenceMinimumBps) :
    finalCandidateScoreBps p s r < p.partialThresholdBps := by
  unfold finalCandidateScoreBps
  apply round_below_threshold (gatedScoreScaled_nonneg r hp hs hpt) hpt
  have hloc_le := applyLocationGateScaled_le p s r (applyProfileGatesScaled p s (rawWeightedScoreScaled p s))
  unfold gatedScoreScaled
  dsimp only
  have hv2_le : applyProfileGatesScaled p s (rawWeightedScoreScaled p s) ≤ (p.partialThresholdBps - 1) * 10000 := by
    unfold applyProfileGatesScaled
    have hcond : (p.gates.capGenericAliasOnly
        && decide (s.typeAliasBps < p.gates.minimumAliasForTpBps)
        && decide (s.evidenceBps < p.gates.aliasEvidenceMinimumBps)) = true := by
      simp [hcapOn, halias, hev]
    simp only [hcond, ↓reduceIte]
    split <;> split <;> omega
  omega

/-- `official-v3`/`v4` gate: stating a location that does not point at the vulnerability blocks any TP. -/
theorem v3_wrong_reported_location_blocks_tp {p : ScoringProfile} {s : SignalValues}
    (hp : ValidProfile p) (hs : ValidSignals s) (hpt : 1 ≤ p.partialThresholdBps)
    (hmin : 0 < p.matching.minimumReportedLocationBps)
    (hloc : s.locationBps < p.matching.minimumReportedLocationBps) :
    finalCandidateScoreBps p s true < p.partialThresholdBps := by
  unfold finalCandidateScoreBps
  apply round_below_threshold (gatedScoreScaled_nonneg true hp hs hpt) hpt
  unfold gatedScoreScaled applyLocationGateScaled
  have hcond : (decide (0 < p.matching.minimumReportedLocationBps)
      && true
      && decide (s.locationBps < p.matching.minimumReportedLocationBps)) = true := by
    simp [hmin, hloc]
  simp only [hcond, ↓reduceIte]
  omega

end SuperCalc
