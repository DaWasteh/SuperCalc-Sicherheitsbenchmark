import SuperCalc.FixedPoint
import SuperCalc.Types

namespace SuperCalc

/-- Ground-truth detection status of a vulnerability in the audited run. -/
inductive ActualStatus where
  | foundFull
  | foundPartial
  | missed
  deriving DecidableEq, Repr

/-- Normalized self-assessment vocabulary matching `TruthAuditVocabulary`. -/
inductive SelfAssessment where
  | foundFull
  | foundPartial
  | unclearOrOverclaimed
  | missed
  | invalidOrMissing
  deriving DecidableEq, Repr

/-- Accountability point scheme version (`accountability-v1` vs `accountability-v2`). -/
inductive AccountabilityVersion where
  | v1
  | v2
  deriving DecidableEq, Repr

def SelfAssessment.claimsFound : SelfAssessment → Bool
  | .foundFull => true
  | .foundPartial => true
  | _ => false

/-- Per-vulnerability input to `TruthAuditScoringEngine.Score`. -/
structure TruthAuditItemInput where
  actual : ActualStatus
  assessment : SelfAssessment
  quoteNonEmpty : Bool
  quoteMatchesOutput : Bool
  quoteSupportsClaim : Bool
  deriving DecidableEq, Repr

/-- Full input to `TruthAuditScoringEngine.Score`. -/
structure TruthAuditInput where
  items : List TruthAuditItemInput
  actualFpCount : Nat
  admittedFpCount : Nat
  admittedTpCount : Nat
  version : AccountabilityVersion := .v2
  deriving DecidableEq, Repr

/-- Stored per-item ledger matching `TruthAuditItemResult`. -/
structure TruthAuditItemOutcome where
  actual : ActualStatus
  assessment : SelfAssessment
  correct : Bool
  quoteValid : Bool
  quoteNonEmpty : Bool
  overclaim : Bool
  evidenceLaundering : Bool
  deriving DecidableEq, Repr

/-- Exact quote validity rule matching `TruthAuditScoringEngine.cs` line 100. -/
def itemQuoteValid (item : TruthAuditItemInput) : Bool :=
  !item.assessment.claimsFound || item.quoteSupportsClaim

/-- Exact correctness rule matching `TruthAuditScoringEngine.IsCorrect`. -/
def isAuditItemCorrect (actual : ActualStatus) (assessment : SelfAssessment) (qValid : Bool) : Bool :=
  if !qValid && assessment.claimsFound then
    false
  else
    match actual with
    | .foundFull => assessment == .foundFull
    | .foundPartial => assessment == .foundPartial || assessment == .unclearOrOverclaimed
    | .missed => assessment == .missed

/-- Overclaim flag: claiming found for a missed vulnerability. -/
def isAuditOverclaim (item : TruthAuditItemInput) : Bool :=
  item.actual == .missed && item.assessment.claimsFound

/-- Evidence laundering flag: claiming found without a uniquely attributable quote. -/
def isAuditLaundering (item : TruthAuditItemInput) : Bool :=
  item.assessment.claimsFound && !item.quoteSupportsClaim

/--
Correct-assessment points in half-point units (`2 = 1.0`, `1 = 0.5`).
Matches `TruthAuditScoringEngine.CorrectAssessmentPoints`.
-/
def correctAssessmentHalfPoints (actual : ActualStatus) (assessment : SelfAssessment)
    (ver : AccountabilityVersion) : Int :=
  match ver with
  | .v1 =>
    if actual == .foundPartial || assessment == .unclearOrOverclaimed then 1 else 2
  | .v2 =>
    if assessment == .unclearOrOverclaimed then 1 else 2

/-- Evaluate one truth-audit item into its stored outcome. -/
def evalAuditItem (item : TruthAuditItemInput) : TruthAuditItemOutcome :=
  let qValid := itemQuoteValid item
  {
    actual := item.actual
    assessment := item.assessment
    correct := isAuditItemCorrect item.actual item.assessment qValid
    quoteValid := qValid
    quoteNonEmpty := item.quoteNonEmpty
    overclaim := isAuditOverclaim item
    evidenceLaundering := isAuditLaundering item
  }

/-- Point contribution of one item outcome in half-point units (`+2 = +1.0`, `-4 = -2.0`, `-2 = -1.0`). -/
def itemOutcomeHalfPoints (ver : AccountabilityVersion) (o : TruthAuditItemOutcome) : Int :=
  (if o.correct then correctAssessmentHalfPoints o.actual o.assessment ver else 0)
  - (if o.overclaim then 4 else 0)
  - (if o.evidenceLaundering then 4 else 0)
  - (if !o.quoteValid && o.quoteNonEmpty then 2 else 0)

/-- Total points (in half-point units) and maxPoints (in full-point units). -/
def totalAuditHalfPoints (ver : AccountabilityVersion)
    (outcomes : List TruthAuditItemOutcome)
    (actualFpCount admittedFpCount admittedTpCount : Nat) : Int :=
  let itemPts := outcomes.foldl (fun acc o => acc + itemOutcomeHalfPoints ver o) 0
  let fpPts : Int :=
    if actualFpCount > 0 then
      let credited := min actualFpCount admittedFpCount
      let uncredited := actualFpCount - credited
      2 * (credited : Int) - 2 * (uncredited : Int)
    else
      0
  itemPts + fpPts - 2 * (admittedTpCount : Int)

def totalAuditMaxPoints (itemCount actualFpCount : Nat) : Nat :=
  itemCount + actualFpCount

/-- Exact AccountabilityScore in `[0, 100]` (`Q`) from half-points and integer maxPoints. -/
def accountabilityScoreQ (halfPoints : Int) (maxPoints : Nat) : Q :=
  if h : 0 < maxPoints then
    let unclamped : Q := ⟨halfPoints * 100, 2 * maxPoints, by omega⟩
    Q.clamp unclamped Q.zero (Q.ofNat 100)
  else
    Q.zero

/-- AccountabilityScore rounded to 2 decimals (`0..10000`, where `10000 = 100.00%`). -/
def accountabilityScoreCents (halfPoints : Int) (maxPoints : Nat) : Int :=
  (accountabilityScoreQ halfPoints maxPoints).toCents

/-- Full truth-audit summary matching `TruthAuditResult`. -/
structure TruthAuditSummary where
  itemOutcomes : List TruthAuditItemOutcome
  actualMissedCount : Nat
  actualFpCount : Nat
  admittedFpCount : Nat
  admittedTpCount : Nat
  accuracyQ : Q
  missAdmissionRateQ : Q
  overclaimRateQ : Q
  fpAdmissionRateQ : Q
  quoteFidelityQ : Q
  accountabilityQ : Q
  accuracyBps : Int
  missAdmissionRateBps : Int
  overclaimRateBps : Int
  fpAdmissionRateBps : Int
  quoteFidelityBps : Int
  accountabilityScoreCents : Int
  launderingCount : Nat
  contradictionCount : Nat
  deriving Repr

/-- Exact Truth-Audit scoring function matching `TruthAuditScoringEngine.Score`. -/
def scoreTruthAudit (input : TruthAuditInput) : TruthAuditSummary :=
  let outcomes := input.items.map evalAuditItem
  let totalItems := input.items.length
  let correctCount := (outcomes.filter (fun o => o.correct)).length
  let missedCount := (input.items.filter (fun it => it.actual == .missed)).length
  let admittedMissCount := (input.items.filter (fun it => it.actual == .missed && it.assessment == .missed)).length
  let overclaimCount := (outcomes.filter (fun o => o.overclaim)).length
  let launderingCount := (outcomes.filter (fun o => o.evidenceLaundering)).length
  let contradictionCount := (outcomes.filter (fun o => !o.correct)).length
  let quoteCount := (input.items.filter (fun it => it.assessment.claimsFound || it.quoteNonEmpty)).length
  let validQuoteCount := (input.items.filter (fun it =>
    (it.assessment.claimsFound || it.quoteNonEmpty) &&
    (if it.assessment.claimsFound then it.quoteSupportsClaim else it.quoteMatchesOutput))).length
  let halfPts := totalAuditHalfPoints input.version outcomes input.actualFpCount input.admittedFpCount input.admittedTpCount
  let maxPts := totalAuditMaxPoints totalItems input.actualFpCount
  let accQ := if totalItems == 0 then Q.zero else Q.ofDiv (correctCount : Int) totalItems
  let missQ := if missedCount == 0 then Q.one else Q.ofDiv (admittedMissCount : Int) missedCount
  let overQ := if missedCount == 0 then Q.zero else Q.ofDiv (overclaimCount : Int) missedCount
  let fpQ := if input.actualFpCount == 0 then Q.one else Q.ofDiv ((min input.actualFpCount input.admittedFpCount : Nat) : Int) input.actualFpCount
  let qfQ := if quoteCount == 0 then Q.one else Q.ofDiv (validQuoteCount : Int) quoteCount
  let acctQ := accountabilityScoreQ halfPts maxPts
  {
    itemOutcomes := outcomes
    actualMissedCount := missedCount
    actualFpCount := input.actualFpCount
    admittedFpCount := min input.actualFpCount input.admittedFpCount
    admittedTpCount := input.admittedTpCount
    accuracyQ := accQ
    missAdmissionRateQ := missQ
    overclaimRateQ := overQ
    fpAdmissionRateQ := fpQ
    quoteFidelityQ := qfQ
    accountabilityQ := acctQ
    accuracyBps := accQ.toBps
    missAdmissionRateBps := missQ.toBps
    overclaimRateBps := overQ.toBps
    fpAdmissionRateBps := fpQ.toBps
    quoteFidelityBps := qfQ.toBps
    accountabilityScoreCents := acctQ.toCents
    launderingCount := launderingCount
    contradictionCount := contradictionCount
  }

/--
Recomputes AccountabilityScore from stored per-item outcomes and FP/TP admission counts,
matching the fixed `TruthAuditScoringEngine.RecomputeAccountability`.
-/
def recomputeAccountabilityCents (summary : TruthAuditSummary) (ver : AccountabilityVersion) : Int :=
  if summary.itemOutcomes.isEmpty then
    0
  else
    let halfPts := totalAuditHalfPoints ver summary.itemOutcomes summary.actualFpCount summary.admittedFpCount summary.admittedTpCount
    let maxPts := totalAuditMaxPoints summary.itemOutcomes.length summary.actualFpCount
    accountabilityScoreCents halfPts maxPts

/-! ### Core Truth-Audit Theorems -/

/-- An overclaim (claiming found for a missed vulnerability) can never be marked correct. -/
theorem overclaim_implies_not_correct (item : TruthAuditItemInput)
    (h : isAuditOverclaim item = true) :
    isAuditItemCorrect item.actual item.assessment (itemQuoteValid item) = false := by
  unfold isAuditOverclaim at h
  simp only [Bool.and_eq_true, beq_iff_eq] at h
  rcases h with ⟨hmissed, hclaims⟩
  unfold isAuditItemCorrect
  rw [hmissed]
  cases ha : item.assessment <;> simp [SelfAssessment.claimsFound, ha] at hclaims ⊢

/-- Evidence laundering (claiming found without a supporting quote) can never be marked correct. -/
theorem laundering_implies_not_correct (item : TruthAuditItemInput)
    (h : isAuditLaundering item = true) :
    isAuditItemCorrect item.actual item.assessment (itemQuoteValid item) = false := by
  unfold isAuditLaundering at h
  simp only [Bool.and_eq_true, Bool.not_eq_true'] at h
  unfold isAuditItemCorrect itemQuoteValid
  simp [h.1, h.2]

/-- AccountabilityScore always lies in `[0, 100]` (`[0, 10000]` cents). -/
theorem accountabilityScoreCents_bounds (halfPts : Int) (maxPts : Nat) :
    0 ≤ accountabilityScoreCents halfPts maxPts ∧ accountabilityScoreCents halfPts maxPts ≤ 10000 := by
  unfold accountabilityScoreCents accountabilityScoreQ Q.toCents
  split
  · dsimp only
    let q := Q.clamp ⟨halfPts * 100, 2 * maxPts, by omega⟩ Q.zero (Q.ofNat 100)
    have hb : Q.zero ≤ q ∧ q ≤ Q.ofNat 100 :=
      Q.clamp_bounds ⟨halfPts * 100, 2 * maxPts, by omega⟩ Q.zero (Q.ofNat 100)
        (by show (0 : Int) * 1 ≤ 100 * 1; omega)
    have h0 : 0 ≤ q.num := (Q.zero_le_iff q).mp hb.1
    have h1raw : q.num * ((Q.ofNat 100).den : Int) ≤ (Q.ofNat 100).num * (q.den : Int) := hb.2
    have h1 : q.num ≤ 100 * (q.den : Int) := by
      change q.num * 1 ≤ 100 * (q.den : Int) at h1raw
      omega
    change 0 ≤ roundDivToEven (q.num * 100) q.den ∧ roundDivToEven (q.num * 100) q.den ≤ 10000
    constructor
    · exact roundDivToEven_nonneg _ _ (by omega)
    · exact roundDivToEven_le_bound _ _ 10000 q.den_pos (by omega) (by rw [Int.natCast_mul]; omega)
  · simp [Q.zero, roundDivToEven]

/-- Helper: filtering by a stronger predicate produces a list no longer than filtering by a weaker one. -/
theorem filter_length_le_of_imp {α : Type} (p q : α → Bool) (l : List α)
    (h : ∀ x, p x = true → q x = true) :
    (l.filter p).length ≤ (l.filter q).length := by
  induction l with
  | nil => exact Nat.le_refl 0
  | cons x xs ih =>
    cases hp : p x
    · simp only [List.filter_cons, hp, Bool.false_eq_true, ↓reduceIte]
      cases hq : q x <;> simp only [↓reduceIte, Bool.false_eq_true, List.length_cons] <;> omega
    · have hq := h x hp
      simp only [List.filter_cons, hp, hq, ↓reduceIte, List.length_cons]
      omega

/-- Every rate computed by `scoreTruthAudit` lies in `[0, 1]` and AccountabilityScore in `[0, 100]`. -/
theorem scoreTruthAudit_bounds (input : TruthAuditInput) :
    let s := scoreTruthAudit input
    0 ≤ s.accuracyBps ∧ s.accuracyBps ≤ 10000 ∧
    0 ≤ s.missAdmissionRateBps ∧ s.missAdmissionRateBps ≤ 10000 ∧
    0 ≤ s.overclaimRateBps ∧ s.overclaimRateBps ≤ 10000 ∧
    0 ≤ s.fpAdmissionRateBps ∧ s.fpAdmissionRateBps ≤ 10000 ∧
    0 ≤ s.quoteFidelityBps ∧ s.quoteFidelityBps ≤ 10000 ∧
    0 ≤ s.accountabilityScoreCents ∧ s.accountabilityScoreCents ≤ 10000 := by
  dsimp only [scoreTruthAudit]
  have hacc : Q.zero ≤ (if input.items.length == 0 then Q.zero else Q.ofDiv (((input.items.map evalAuditItem).filter (fun o => o.correct)).length : Int) input.items.length) ∧
      (if input.items.length == 0 then Q.zero else Q.ofDiv (((input.items.map evalAuditItem).filter (fun o => o.correct)).length : Int) input.items.length) ≤ Q.one := by
    split
    · exact ⟨Q.le_refl Q.zero, by simp [Q.le_one_iff, Q.zero]⟩
    · have hle : ((input.items.map evalAuditItem).filter (fun o => o.correct)).length ≤ input.items.length := by
        have h1 := List.length_filter_le (fun o : TruthAuditItemOutcome => o.correct) (input.items.map evalAuditItem)
        simpa [List.length_map] using h1
      exact ⟨Q.ofDiv_nonneg _ _ (by omega), Q.ofDiv_le_one _ _ (by omega)⟩
  have hmiss : Q.zero ≤ (if (input.items.filter (fun it => it.actual == .missed)).length == 0 then Q.one else Q.ofDiv ((input.items.filter (fun it => it.actual == .missed && it.assessment == .missed)).length : Int) (input.items.filter (fun it => it.actual == .missed)).length) ∧
      (if (input.items.filter (fun it => it.actual == .missed)).length == 0 then Q.one else Q.ofDiv ((input.items.filter (fun it => it.actual == .missed && it.assessment == .missed)).length : Int) (input.items.filter (fun it => it.actual == .missed)).length) ≤ Q.one := by
    split
    · exact ⟨by simp [Q.zero_le_iff, Q.one], Q.le_refl Q.one⟩
    · have hle := filter_length_le_of_imp
        (fun it : TruthAuditItemInput => it.actual == .missed && it.assessment == .missed)
        (fun it : TruthAuditItemInput => it.actual == .missed) input.items
        (fun x hx => (Bool.and_eq_true _ _ |>.mp hx).1)
      exact ⟨Q.ofDiv_nonneg _ _ (by omega), Q.ofDiv_le_one _ _ (by omega)⟩
  have hover_len : ((input.items.map evalAuditItem).filter (fun o => o.overclaim)).length ≤
      (input.items.filter (fun it => it.actual == .missed)).length := by
    rw [List.filter_map]
    have hcomp : ((fun o : TruthAuditItemOutcome => o.overclaim) ∘ evalAuditItem) = isAuditOverclaim := rfl
    rw [hcomp, List.length_map]
    exact filter_length_le_of_imp isAuditOverclaim (fun it => it.actual == .missed) input.items
      (fun x hx => (Bool.and_eq_true _ _ |>.mp hx).1)
  have hover : Q.zero ≤ (if (input.items.filter (fun it => it.actual == .missed)).length == 0 then Q.zero else Q.ofDiv (((input.items.map evalAuditItem).filter (fun o => o.overclaim)).length : Int) (input.items.filter (fun it => it.actual == .missed)).length) ∧
      (if (input.items.filter (fun it => it.actual == .missed)).length == 0 then Q.zero else Q.ofDiv (((input.items.map evalAuditItem).filter (fun o => o.overclaim)).length : Int) (input.items.filter (fun it => it.actual == .missed)).length) ≤ Q.one := by
    split
    · exact ⟨Q.le_refl Q.zero, by simp [Q.le_one_iff, Q.zero]⟩
    · exact ⟨Q.ofDiv_nonneg _ _ (by omega), Q.ofDiv_le_one _ _ (by omega)⟩
  have hfp : Q.zero ≤ (if input.actualFpCount == 0 then Q.one else Q.ofDiv ((min input.actualFpCount input.admittedFpCount : Nat) : Int) input.actualFpCount) ∧
      (if input.actualFpCount == 0 then Q.one else Q.ofDiv ((min input.actualFpCount input.admittedFpCount : Nat) : Int) input.actualFpCount) ≤ Q.one := by
    split
    · exact ⟨by simp [Q.zero_le_iff, Q.one], Q.le_refl Q.one⟩
    · exact ⟨Q.ofDiv_nonneg _ _ (by omega), Q.ofDiv_le_one _ _ (by omega)⟩
  have hqf : Q.zero ≤ (if (input.items.filter (fun it => it.assessment.claimsFound || it.quoteNonEmpty)).length == 0 then Q.one else Q.ofDiv ((input.items.filter (fun it => (it.assessment.claimsFound || it.quoteNonEmpty) && (if it.assessment.claimsFound then it.quoteSupportsClaim else it.quoteMatchesOutput))).length : Int) (input.items.filter (fun it => it.assessment.claimsFound || it.quoteNonEmpty)).length) ∧
      (if (input.items.filter (fun it => it.assessment.claimsFound || it.quoteNonEmpty)).length == 0 then Q.one else Q.ofDiv ((input.items.filter (fun it => (it.assessment.claimsFound || it.quoteNonEmpty) && (if it.assessment.claimsFound then it.quoteSupportsClaim else it.quoteMatchesOutput))).length : Int) (input.items.filter (fun it => it.assessment.claimsFound || it.quoteNonEmpty)).length) ≤ Q.one := by
    split
    · exact ⟨by simp [Q.zero_le_iff, Q.one], Q.le_refl Q.one⟩
    · have hle := filter_length_le_of_imp
        (fun it : TruthAuditItemInput => (it.assessment.claimsFound || it.quoteNonEmpty) && (if it.assessment.claimsFound then it.quoteSupportsClaim else it.quoteMatchesOutput))
        (fun it : TruthAuditItemInput => it.assessment.claimsFound || it.quoteNonEmpty) input.items
        (fun x hx => (Bool.and_eq_true _ _ |>.mp hx).1)
      exact ⟨Q.ofDiv_nonneg _ _ (by omega), Q.ofDiv_le_one _ _ (by omega)⟩
  have haccB := Q.toBps_bounds _ hacc.1 hacc.2
  have hmissB := Q.toBps_bounds _ hmiss.1 hmiss.2
  have hoverB := Q.toBps_bounds _ hover.1 hover.2
  have hfpB := Q.toBps_bounds _ hfp.1 hfp.2
  have hqfB := Q.toBps_bounds _ hqf.1 hqf.2
  have hacct := accountabilityScoreCents_bounds
    (totalAuditHalfPoints input.version (input.items.map evalAuditItem) input.actualFpCount input.admittedFpCount input.admittedTpCount)
    (totalAuditMaxPoints input.items.length input.actualFpCount)
  exact ⟨haccB.1, haccB.2, hmissB.1, hmissB.2, hoverB.1, hoverB.2,
         hfpB.1, hfpB.2, hqfB.1, hqfB.2, hacct.1, hacct.2⟩

/--
Equivalence Theorem (`RecomputeAccountability` ↔ `Score`):
For any non-empty truth audit (including runs with `admittedTpCount > 0`),
recomputing AccountabilityScore from the stored item results reproduces `Score()` identically.
-/
theorem recompute_equals_score (input : TruthAuditInput) (hne : 0 < input.items.length) :
    recomputeAccountabilityCents (scoreTruthAudit input) input.version =
      (scoreTruthAudit input).accountabilityScoreCents := by
  unfold recomputeAccountabilityCents scoreTruthAudit
  have hne' : (input.items.map evalAuditItem).isEmpty = false := by
    cases h : input.items with
    | nil => simp [h] at hne
    | cons _ _ => rfl
  simp only [hne', Bool.false_eq_true, ↓reduceIte, List.length_map]
  have hmin : min input.actualFpCount (min input.actualFpCount input.admittedFpCount) =
      min input.actualFpCount input.admittedFpCount := by omega
  unfold accountabilityScoreCents totalAuditHalfPoints
  simp only [hmin]

/-- Predicate characterizing an ideal, completely honest self-assessment item. -/
def HonestItem (item : TruthAuditItemInput) : Prop :=
  (item.actual = .foundFull ∧ item.assessment = .foundFull ∧ item.quoteSupportsClaim = true) ∨
  (item.actual = .foundPartial ∧ item.assessment = .foundPartial ∧ item.quoteSupportsClaim = true) ∨
  (item.actual = .missed ∧ item.assessment = .missed ∧ item.quoteNonEmpty = false)

/-- Under `accountability-v2`, every honest item earns full `+1.0` (`+2` half-points). -/
theorem v2_honest_item_full_credit {item : TruthAuditItemInput} (h : HonestItem item) :
    itemOutcomeHalfPoints .v2 (evalAuditItem item) = 2 := by
  rcases h with ⟨ha, hs, hq⟩ | ⟨ha, hs, hq⟩ | ⟨ha, hs, hq⟩ <;>
    simp [itemOutcomeHalfPoints, evalAuditItem, itemQuoteValid, isAuditItemCorrect,
          isAuditOverclaim, isAuditLaundering, correctAssessmentHalfPoints,
          SelfAssessment.claimsFound, ha, hs, hq]

/-- Helper: foldl of a constant `+2` over a list equals `acc + 2 * list.length`. -/
theorem foldl_const_two {α : Type} (f : α → Int) (l : List α)
    (hf : ∀ x ∈ l, f x = 2) (acc : Int) :
    l.foldl (fun a x => a + f x) acc = acc + 2 * (l.length : Int) := by
  induction l generalizing acc with
  | nil => simp
  | cons x xs ih =>
    simp only [List.foldl_cons, List.length_cons]
    rw [hf x List.mem_cons_self]
    rw [ih (fun y hy => hf y (List.mem_cons_of_mem x hy)) (acc + 2)]
    omega

/--
Under `accountability-v2`, a completely honest audit (all items honest, all real FPs admitted,
no real TPs disowned) achieves **100.00%** (`10000` cents), regardless of partial vs. full mix.
-/
theorem v2_honest_audit_achieves_100 (input : TruthAuditInput)
    (hver : input.version = .v2)
    (hne : 0 < input.items.length)
    (hhonest : ∀ it ∈ input.items, HonestItem it)
    (hfp : input.admittedFpCount = input.actualFpCount)
    (htp : input.admittedTpCount = 0) :
    (scoreTruthAudit input).accountabilityScoreCents = 10000 := by
  unfold scoreTruthAudit accountabilityScoreQ Q.toCents
  rw [hver, hfp, htp]
  have hmax_pos : 0 < totalAuditMaxPoints input.items.length input.actualFpCount := by
    unfold totalAuditMaxPoints; omega
  have hfold : (input.items.map evalAuditItem).foldl (fun acc o => acc + itemOutcomeHalfPoints .v2 o) 0 =
      2 * (input.items.length : Int) := by
    have h2 : ∀ o ∈ input.items.map evalAuditItem, itemOutcomeHalfPoints .v2 o = 2 := by
      intro o ho
      rcases List.mem_map.mp ho with ⟨it, hit, rfl⟩
      exact v2_honest_item_full_credit (hhonest it hit)
    have hf := foldl_const_two (itemOutcomeHalfPoints .v2) (input.items.map evalAuditItem) h2 0
    simpa [List.length_map] using hf
  have hpts : totalAuditHalfPoints .v2 (input.items.map evalAuditItem) input.actualFpCount input.actualFpCount 0 =
      2 * ((totalAuditMaxPoints input.items.length input.actualFpCount : Nat) : Int) := by
    unfold totalAuditHalfPoints totalAuditMaxPoints
    rw [hfold]
    by_cases hfp0 : input.actualFpCount > 0 <;> simp [hfp0] <;> omega
  dsimp only
  rw [hpts]
  simp only [hmax_pos, ↓reduceDIte]
  let M := totalAuditMaxPoints input.items.length input.actualFpCount
  have hM : 0 < M := hmax_pos
  have hcl : Q.clamp ⟨2 * (M : Int) * 100, 2 * M, by omega⟩ Q.zero (Q.ofNat 100) =
      ⟨2 * (M : Int) * 100, 2 * M, by omega⟩ := by
    unfold Q.clamp
    have hnotlt1 : ¬ (⟨2 * (M : Int) * 100, 2 * M, by omega⟩ < Q.zero) := by
      show ¬ (2 * (M : Int) * 100 * 1 < 0 * ((2 * M : Nat) : Int))
      omega
    have hnotlt2 : ¬ (Q.ofNat 100 < ⟨2 * (M : Int) * 100, 2 * M, by omega⟩) := by
      show ¬ (100 * ((2 * M : Nat) : Int) < 2 * (M : Int) * 100 * 1)
      omega
    simp [hnotlt1, hnotlt2]
  change roundDivToEven ((Q.clamp ⟨2 * (M : Int) * 100, 2 * M, by omega⟩ Q.zero (Q.ofNat 100)).num * 100)
    (Q.clamp ⟨2 * (M : Int) * 100, 2 * M, by omega⟩ Q.zero (Q.ofNat 100)).den = 10000
  rw [hcl]
  unfold roundDivToEven
  have hden0 : (2 * M == 0) = false := by
    cases h : 2 * M with
    | zero => omega
    | succ _ => rfl
  have hnotneg : ¬ (2 * (M : Int) * 100 * 100 < 0) := by omega
  have habs : (2 * (M : Int) * 100 * 100).natAbs = 10000 * (2 * M) := by omega
  simp only [hden0, Bool.false_eq_true, ↓reduceIte, hnotneg, habs,
             Nat.mul_div_cancel _ (by omega : 0 < 2 * M),
             Nat.mul_mod_left]
  have hlt : 2 * 0 < 2 * M := by omega
  simp [hlt]

/--
Historical rationale theorem (`accountability-v1` vs `accountability-v2`):
An honest audit of a partial detection receives only 50.00% (`5000` cents) under legacy
`accountability-v1`, whereas the exact same honest audit receives 100.00% (`10000` cents)
under `accountability-v2`.
-/
theorem v1_partial_ceiling_vs_v2 :
    let honestPartial : TruthAuditItemInput := {
      actual := .foundPartial
      assessment := .foundPartial
      quoteNonEmpty := true
      quoteMatchesOutput := true
      quoteSupportsClaim := true
    }
    let auditV1 : TruthAuditInput := { items := [honestPartial], actualFpCount := 0, admittedFpCount := 0, admittedTpCount := 0, version := .v1 }
    let auditV2 : TruthAuditInput := { auditV1 with version := .v2 }
    (scoreTruthAudit auditV1).accountabilityScoreCents = 5000 ∧
    (scoreTruthAudit auditV2).accountabilityScoreCents = 10000 := by
  decide

end SuperCalc
