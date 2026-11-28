import SuperCalc.Scoring

namespace SuperCalc

/--
Profile comparability tag matching `ScoringResult.IsAdjudicated` and
`ScoringProfiles.IsOfficialComparableIdentity`: an adjudicated result is never
directly comparable as an unmodified official profile run.
-/
structure ScoredProfileTag where
  profileName : String
  isAdjudicated : Bool
  deriving DecidableEq, Repr

def isOfficialComparableTag (tag : ScoredProfileTag) : Bool :=
  !tag.isAdjudicated && allOfficialProfiles.any (fun p => p.name == tag.profileName)

def markAdjudicatedTag (tag : ScoredProfileTag) : ScoredProfileTag :=
  { profileName :=
      if tag.profileName.endsWith "+adjudicated" then tag.profileName
      else tag.profileName ++ "+adjudicated"
    isAdjudicated := true }

/-- Any adjudicated run is never official-comparable. -/
theorem adjudicated_never_official_comparable (tag : ScoredProfileTag) :
    isOfficialComparableTag (markAdjudicatedTag tag) = false := by
  simp [isOfficialComparableTag, markAdjudicatedTag]

/--
Deduplicates true positives per vulnerability index (keeping the first winner in priority order
and demoting subsequent TPs for the same vulnerability to `Duplicate`).
Models `AdjudicationApplier.Recompute` lines 151-170.
-/
def dedupTruePositivesAux (dupPointsCents : Int) (seen : List Nat) :
    List FindingOutcome → List FindingOutcome
  | [] => []
  | o :: os =>
    match o.classification.isTruePositive, o.matchedVulnIdx with
    | true, some v =>
      if seen.contains v then
        { o with classification := .duplicate, pointsCents := dupPointsCents }
          :: dedupTruePositivesAux dupPointsCents seen os
      else
        o :: dedupTruePositivesAux dupPointsCents (v :: seen) os
    | _, _ =>
      o :: dedupTruePositivesAux dupPointsCents seen os

def dedupTruePositives (dupPointsCents : Int) (outcomes : List FindingOutcome) :
    List FindingOutcome :=
  dedupTruePositivesAux dupPointsCents [] outcomes

/-- Count of true-positive outcomes assigned to vulnerability `v`. -/
def tpCountForVuln (v : Nat) : List FindingOutcome → Nat
  | [] => 0
  | o :: os =>
    (if o.classification.isTruePositive && o.matchedVulnIdx == some v then 1 else 0) +
    tpCountForVuln v os

theorem dedup_preserves_length (dupPoints : Int) (seen : List Nat) (os : List FindingOutcome) :
    (dedupTruePositivesAux dupPoints seen os).length = os.length := by
  induction os generalizing seen with
  | nil => rfl
  | cons o os ih =>
    unfold dedupTruePositivesAux
    cases o.classification.isTruePositive
    · simp [ih]
    · cases o.matchedVulnIdx with
      | none => simp [ih]
      | some v =>
        dsimp only
        split <;> simp [ih]

theorem dedup_seen_zero_tp (dupPoints : Int) (v : Nat) (seen : List Nat)
    (hseen : v ∈ seen) (os : List FindingOutcome) :
    tpCountForVuln v (dedupTruePositivesAux dupPoints seen os) = 0 := by
  induction os generalizing seen with
  | nil => rfl
  | cons o os ih =>
    unfold dedupTruePositivesAux
    cases htp : o.classification.isTruePositive
    · simp only [tpCountForVuln, htp, Bool.false_and, Bool.false_eq_true, ↓reduceIte, Nat.zero_add]
      exact ih seen hseen
    · cases hm : o.matchedVulnIdx with
      | none =>
        have hnone : (none == some v) = false := rfl
        simp only [tpCountForVuln, hm, hnone, Bool.and_false, Bool.false_eq_true, ↓reduceIte, Nat.zero_add]
        exact ih seen hseen
      | some w =>
        by_cases hcont : seen.contains w = true
        · simp only [hcont, ↓reduceIte, tpCountForVuln, FindingClassification.isTruePositive,
                     Bool.false_and, Bool.false_eq_true, Nat.zero_add]
          exact ih seen hseen
        · have hne : w ≠ v := by
            intro heq
            subst heq
            have hc : seen.contains w = true := by simp [hseen]
            exact hcont hc
          have hbeq : (some w == some v) = false := by
            simp [hne]
          simp only [hcont, Bool.false_eq_true, ↓reduceIte, tpCountForVuln, htp, hm, hbeq,
                     Bool.and_false, Nat.zero_add]
          exact ih (w :: seen) (List.mem_cons_of_mem w hseen)

/-- After adjudication deduplication, each vulnerability receives at most one TP. -/
theorem dedup_at_most_one_tp_per_vuln (dupPoints : Int) (v : Nat) (os : List FindingOutcome) :
    tpCountForVuln v (dedupTruePositives dupPoints os) ≤ 1 := by
  unfold dedupTruePositives
  have hgen : ∀ seen, tpCountForVuln v (dedupTruePositivesAux dupPoints seen os) ≤ 1 := by
    induction os with
    | nil => intro _; exact Nat.zero_le 1
    | cons o os ih =>
      intro seen
      unfold dedupTruePositivesAux
      cases htp : o.classification.isTruePositive
      · simp only [tpCountForVuln, htp, Bool.false_and, Bool.false_eq_true, ↓reduceIte, Nat.zero_add]
        exact ih seen
      · cases hm : o.matchedVulnIdx with
        | none =>
          have hnone : (none == some v) = false := rfl
          simp only [tpCountForVuln, hm, hnone, Bool.and_false, Bool.false_eq_true, ↓reduceIte, Nat.zero_add]
          exact ih seen
        | some w =>
          by_cases hcont : seen.contains w = true
          · simp only [hcont, ↓reduceIte, tpCountForVuln, FindingClassification.isTruePositive,
                       Bool.false_and, Bool.false_eq_true, Nat.zero_add]
            exact ih seen
          · by_cases heq : w = v
            · subst heq
              have hrest := dedup_seen_zero_tp dupPoints w (w :: seen) List.mem_cons_self os
              simp only [hcont, Bool.false_eq_true, ↓reduceIte, tpCountForVuln, htp, hm,
                         beq_self_eq_true, Bool.and_true, hrest]
              omega
            · have hbeq : (some w == some v) = false := by simp [heq]
              simp only [hcont, Bool.false_eq_true, ↓reduceIte, tpCountForVuln, htp, hm, hbeq,
                         Bool.and_false, Nat.zero_add]
              exact ih (w :: seen)
  exact hgen []

/-- Adjudication recomputation uses the exact same `computeMetrics` specification as `ScoringEngine`. -/
def recomputeAdjudicatedMetrics (p : ScoringProfile) (scoreableCount : Nat)
    (outcomes : List FindingOutcome) : ScoringMetrics :=
  computeMetrics p scoreableCount (dedupTruePositives p.points.duplicate outcomes)

theorem adjudication_recompute_uses_same_metrics (p : ScoringProfile) (scoreableCount : Nat)
    (outcomes : List FindingOutcome) :
    recomputeAdjudicatedMetrics p scoreableCount outcomes =
      computeMetrics p scoreableCount (dedupTruePositives p.points.duplicate outcomes) :=
  rfl

end SuperCalc
