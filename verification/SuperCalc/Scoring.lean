import SuperCalc.FixedPoint
import SuperCalc.Types
import SuperCalc.Profiles

namespace SuperCalc

/-- Exact weighted true positives: `fullTp + 0.5 * partialTp = (2*fullTp + partialTp) / 2`. -/
def weightedTpQ (fullTp partialTp : Nat) : Q :=
  ⟨(2 * fullTp + partialTp : Int), 2, by omega⟩

/-- Exact Precision matching `ScoringEngine.Score`: `weightedTp / (fullTp + partialTp + fp)`. -/
def precisionQ (fullTp partialTp fp : Nat) : Q :=
  if h : 0 < fullTp + partialTp + fp then
    ⟨(2 * fullTp + partialTp : Int), 2 * (fullTp + partialTp + fp), by omega⟩
  else
    Q.zero

/-- Exact Recall matching `ScoringEngine.Score`: `weightedTp / scoreableCount`. -/
def recallQ (fullTp partialTp scoreable : Nat) : Q :=
  if h : 0 < scoreable then
    ⟨(2 * fullTp + partialTp : Int), 2 * scoreable, by omega⟩
  else
    Q.zero

/-- Exact F1 score matching `ScoringEngine.Score`: `2 * P * R / (P + R)`. -/
def f1Q (p r : Q) : Q :=
  let sum := Q.add p r
  if h : 0 < sum.num then
    let num := 2 * p.num * r.num * (sum.den : Int)
    let den := p.den * r.den * sum.num.natAbs
    ⟨num, den, Nat.mul_pos (Nat.mul_pos p.den_pos r.den_pos) (by omega)⟩
  else
    Q.zero

/-- Exact Hallucination Rate: `fp / max(1, nonIgnoredFindings)`. -/
def hallucinationRateQ (fp nonIgnored : Nat) : Q :=
  Q.ofDiv (fp : Int) (max 1 nonIgnored)

/-- Exact Duplicate Rate: `duplicates / totalFindings`. -/
def duplicateRateQ (duplicates totalFindings : Nat) : Q :=
  Q.ofDiv (duplicates : Int) totalFindings

/-- Exact ScorePercent in `[0, 100]` (as exact rational in `[0, 100]`). -/
def scorePercentQ (rawPointsCents maxPointsCents : Int) : Q :=
  if h : 0 < maxPointsCents then
    let unClamped : Q := ⟨rawPointsCents * 100, maxPointsCents.natAbs, by omega⟩
    Q.clamp unClamped Q.zero (Q.ofNat 100)
  else
    Q.zero

/-- ScorePercent rounded to 2 decimal places (`0..10000`, where `10000 = 100.00%`). -/
def scorePercentCents (rawPointsCents maxPointsCents : Int) : Int :=
  (scorePercentQ rawPointsCents maxPointsCents).toCents

/-- Precision lies in `[0, 1]` for all counts. -/
theorem precisionQ_bounds (f p fp : Nat) :
    Q.zero ≤ precisionQ f p fp ∧ precisionQ f p fp ≤ Q.one := by
  unfold precisionQ
  split
  · simp only [Q.zero_le_iff, Q.le_one_iff]
    omega
  · exact ⟨Q.le_refl Q.zero, by simp only [Q.le_one_iff, Q.zero]; omega⟩

/-- Rounded Precision in basis points lies in `[0, 10000]`. -/
theorem precisionBps_bounds (f p fp : Nat) :
    0 ≤ (precisionQ f p fp).toBps ∧ (precisionQ f p fp).toBps ≤ 10000 :=
  Q.toBps_bounds _ (precisionQ_bounds f p fp).1 (precisionQ_bounds f p fp).2

/-- Recall lies in `[0, 1]` whenever assigned true positives do not exceed scoreable vulnerabilities. -/
theorem recallQ_bounds (f p s : Nat) (hle : f + p ≤ s) :
    Q.zero ≤ recallQ f p s ∧ recallQ f p s ≤ Q.one := by
  unfold recallQ
  split
  · simp only [Q.zero_le_iff, Q.le_one_iff]
    omega
  · exact ⟨Q.le_refl Q.zero, by simp only [Q.le_one_iff, Q.zero]; omega⟩

/-- Rounded Recall in basis points lies in `[0, 10000]`. -/
theorem recallBps_bounds (f p s : Nat) (hle : f + p ≤ s) :
    0 ≤ (recallQ f p s).toBps ∧ (recallQ f p s).toBps ≤ 10000 :=
  Q.toBps_bounds _ (recallQ_bounds f p s hle).1 (recallQ_bounds f p s hle).2

/-- F1 lies in `[0, 1]` whenever Precision and Recall lie in `[0, 1]`. -/
theorem f1Q_bounds {p r : Q} (hp0 : Q.zero ≤ p) (hp1 : p ≤ Q.one)
    (hr0 : Q.zero ≤ r) (hr1 : r ≤ Q.one) :
    Q.zero ≤ f1Q p r ∧ f1Q p r ≤ Q.one := by
  rw [Q.zero_le_iff] at hp0 hr0
  rw [Q.le_one_iff] at hp1 hr1
  unfold f1Q
  dsimp only
  split
  · rename_i hsum
    simp only [Q.zero_le_iff, Q.le_one_iff]
    have hpd : (0 : Int) < (p.den : Int) := by have := p.den_pos; omega
    have hrd : (0 : Int) < (r.den : Int) := by have := r.den_pos; omega
    have hsum_eq : (Q.add p r).num = p.num * (r.den : Int) + r.num * (p.den : Int) := rfl
    have hsum_den : ((Q.add p r).den : Int) = (p.den : Int) * (r.den : Int) := by
      show ((p.den * r.den : Nat) : Int) = (p.den : Int) * (r.den : Int)
      exact Int.natCast_mul p.den r.den
    have hsum_pos : 0 < p.num * (r.den : Int) + r.num * (p.den : Int) := by
      simpa [hsum_eq] using hsum
    have hnatAbs : ((Q.add p r).num.natAbs : Int) = p.num * (r.den : Int) + r.num * (p.den : Int) := by
      omega
    constructor
    · have hpr : 0 ≤ p.num * r.num := Int.mul_nonneg hp0 hr0
      have h2pr : 0 ≤ 2 * p.num * r.num := by
        rw [Int.mul_assoc]; exact Int.mul_nonneg (by omega) hpr
      exact Int.mul_nonneg h2pr (by have := (Q.add p r).den_pos; omega)
    · have hpr1 : p.num * r.num ≤ p.num * (r.den : Int) := Int.mul_le_mul_of_nonneg_left hr1 hp0
      have hpr2 : p.num * r.num ≤ (p.den : Int) * r.num := Int.mul_le_mul_of_nonneg_right hp1 hr0
      have h2pr : 2 * (p.num * r.num) ≤ p.num * (r.den : Int) + r.num * (p.den : Int) := by
        have hcomm : (p.den : Int) * r.num = r.num * (p.den : Int) := Int.mul_comm _ _
        omega
      have hprod_nonneg : (0 : Int) ≤ (p.den : Int) * (r.den : Int) := Int.mul_nonneg (by omega) (by omega)
      have hmul := Int.mul_le_mul_of_nonneg_right h2pr hprod_nonneg
      have hlhs : 2 * p.num * r.num * ((Q.add p r).den : Int) =
          (2 * (p.num * r.num)) * ((p.den : Int) * (r.den : Int)) := by
        rw [hsum_den, Int.mul_assoc 2 p.num r.num]
      have hrhs : ((p.den * r.den * (Q.add p r).num.natAbs : Nat) : Int) =
          (p.num * (r.den : Int) + r.num * (p.den : Int)) * ((p.den : Int) * (r.den : Int)) := by
        rw [Int.natCast_mul, Int.natCast_mul, hnatAbs, Int.mul_comm]
      rw [hlhs, hrhs]
      exact hmul
  · exact ⟨Q.le_refl Q.zero, by simp only [Q.le_one_iff, Q.zero]; omega⟩

/-- F1 is zero if and only if Precision is zero or Recall is zero (for non-negative P, R). -/
theorem f1Q_zero_iff {p r : Q} (hp0 : Q.zero ≤ p) (hr0 : Q.zero ≤ r) :
    (f1Q p r).num = 0 ↔ p.num = 0 ∨ r.num = 0 := by
  rw [Q.zero_le_iff] at hp0 hr0
  have hpd : (0 : Int) < (p.den : Int) := by have := p.den_pos; omega
  have hrd : (0 : Int) < (r.den : Int) := by have := r.den_pos; omega
  unfold f1Q
  dsimp only
  split
  · rename_i hsum
    have hd : ((Q.add p r).den : Int) ≠ 0 := by have := (Q.add p r).den_pos; omega
    constructor
    · intro h0
      have h1 : 2 * p.num * r.num = 0 := by
        rcases Int.mul_eq_zero.mp h0 with h | h
        · exact h
        · exact absurd h hd
      rcases Int.mul_eq_zero.mp h1 with h2 | hr
      · rcases Int.mul_eq_zero.mp h2 with htwo | hp
        · omega
        · exact Or.inl hp
      · exact Or.inr hr
    · intro h
      rcases h with hp | hr
      · simp [hp]
      · simp [hr]
  · rename_i hnsum
    have hsum_eq : (Q.add p r).num = p.num * (r.den : Int) + r.num * (p.den : Int) := rfl
    have hle0 : p.num * (r.den : Int) + r.num * (p.den : Int) ≤ 0 := by
      have : ¬ (0 < (Q.add p r).num) := hnsum
      rw [hsum_eq] at this
      omega
    have h1 : 0 ≤ p.num * (r.den : Int) := Int.mul_nonneg hp0 (by omega)
    have h2 : 0 ≤ r.num * (p.den : Int) := Int.mul_nonneg hr0 (by omega)
    have hpz : p.num * (r.den : Int) = 0 := by omega
    rcases Int.mul_eq_zero.mp hpz with hp | hrd0
    · simp [hp, Q.zero]
    · omega

/-- ScorePercent always lies in `[0, 100]` (and in `[0, 10000]` cents). -/
theorem scorePercentQ_bounds (raw max : Int) :
    Q.zero ≤ scorePercentQ raw max ∧ scorePercentQ raw max ≤ Q.ofNat 100 := by
  unfold scorePercentQ
  split
  · exact Q.clamp_bounds _ Q.zero (Q.ofNat 100) (by show (0 : Int) * 1 ≤ 100 * 1; omega)
  · exact ⟨Q.le_refl Q.zero, by show (0 : Int) * 1 ≤ 100 * 1; omega⟩

theorem scorePercentCents_bounds (raw max : Int) :
    0 ≤ scorePercentCents raw max ∧ scorePercentCents raw max ≤ 10000 := by
  unfold scorePercentCents Q.toCents
  have hb := scorePercentQ_bounds raw max
  have h0 : 0 ≤ (scorePercentQ raw max).num := (Q.zero_le_iff _).mp hb.1
  have h1raw : (scorePercentQ raw max).num * ((Q.ofNat 100).den : Int) ≤
      (Q.ofNat 100).num * ((scorePercentQ raw max).den : Int) := hb.2
  have h1 : (scorePercentQ raw max).num ≤ 100 * ((scorePercentQ raw max).den : Int) := by
    simp only [Q.ofNat] at h1raw
    omega
  constructor
  · exact roundDivToEven_nonneg _ _ (by omega)
  · exact roundDivToEven_le_bound _ _ 10000 (scorePercentQ raw max).den_pos (by omega) (by
      rw [Int.natCast_mul]
      omega)

theorem hallucinationRateQ_bounds (fp nonIgnored : Nat) (hle : fp ≤ nonIgnored) :
    Q.zero ≤ hallucinationRateQ fp nonIgnored ∧ hallucinationRateQ fp nonIgnored ≤ Q.one := by
  unfold hallucinationRateQ
  exact ⟨Q.ofDiv_nonneg _ _ (by omega), Q.ofDiv_le_one _ _ (by omega)⟩

theorem duplicateRateQ_bounds (dup total : Nat) (hle : dup ≤ total) :
    Q.zero ≤ duplicateRateQ dup total ∧ duplicateRateQ dup total ≤ Q.one := by
  unfold duplicateRateQ
  exact ⟨Q.ofDiv_nonneg _ _ (by omega), Q.ofDiv_le_one _ _ (by omega)⟩

/-! ### Monotonicity Theorems -/

/-- Adding a false positive can never improve Precision. -/
theorem fp_never_improves_precision (f p fp : Nat) :
    precisionQ f p (fp + 1) ≤ precisionQ f p fp := by
  unfold precisionQ
  split
  · split
    · show ((2 * f + p : Int) * ((2 * (f + p + fp) : Nat) : Int) ≤
            (2 * f + p : Int) * ((2 * (f + p + (fp + 1)) : Nat) : Int))
      exact Int.mul_le_mul_of_nonneg_left (by omega) (by omega)
    · rename_i _ h0
      have hfz : f = 0 ∧ p = 0 := by omega
      rcases hfz with ⟨rfl, rfl⟩
      show (0 : Int) * 1 ≤ 0 * ((2 * (0 + 0 + (fp + 1)) : Nat) : Int)
      omega
  · omega

/-- Adding a full true positive can never worsen Precision. -/
theorem fullTp_never_worsens_precision (f p fp : Nat) :
    precisionQ f p fp ≤ precisionQ (f + 1) p fp := by
  unfold precisionQ
  split
  · split
    · show ((2 * f + p : Int) * ((2 * (f + 1 + p + fp) : Nat) : Int) ≤
            (2 * (f + 1) + p : Int) * ((2 * (f + p + fp) : Nat) : Int))
      have ha : ((2 * (f + 1 + p + fp) : Nat) : Int) = ((2 * (f + p + fp) : Nat) : Int) + 2 := by omega
      have hb : (2 * ((f : Int) + 1) + (p : Int)) = (2 * (f : Int) + (p : Int)) + 2 := by omega
      have h1 : (2 * (f : Int) + (p : Int)) * ((2 * (f + 1 + p + fp) : Nat) : Int) =
          (2 * (f : Int) + (p : Int)) * ((2 * (f + p + fp) : Nat) : Int) + (2 * (f : Int) + (p : Int)) * 2 := by
        rw [ha, Int.mul_add]
      have h2 : (2 * ((f : Int) + 1) + (p : Int)) * ((2 * (f + p + fp) : Nat) : Int) =
          (2 * (f : Int) + (p : Int)) * ((2 * (f + p + fp) : Nat) : Int) + 2 * ((2 * (f + p + fp) : Nat) : Int) := by
        rw [hb, Int.add_mul]
      rw [h1, h2]
      omega
    · omega
  · split
    · show (0 : Int) * ((2 * (f + 1 + p + fp) : Nat) : Int) ≤ (2 * (f + 1) + p : Int) * 1
      omega
    · omega

/--
Exact characterization of Partial-TP Precision monotonicity (corrects the naive assumption
that every TP improves Precision): adding a partial TP improves or preserves Precision
iff the current Precision is at most `1/2` (i.e. `f ≤ fp`).
-/
theorem partialTp_precision_monotone_iff (f p fp : Nat) (hpos : 0 < f + p + fp) :
    precisionQ f p fp ≤ precisionQ f (p + 1) fp ↔ precisionQ f p fp ≤ Q.half := by
  unfold precisionQ
  have hpos' : 0 < f + (p + 1) + fp := by omega
  simp only [hpos, hpos', ↓reduceDIte]
  show ((2 * f + p : Int) * ((2 * (f + (p + 1) + fp) : Nat) : Int) ≤
        (2 * f + (p + 1) : Int) * ((2 * (f + p + fp) : Nat) : Int)) ↔
       ((2 * f + p : Int) * (2 : Int) ≤ 1 * ((2 * (f + p + fp) : Nat) : Int))
  have ha : ((2 * (f + (p + 1) + fp) : Nat) : Int) = ((2 * (f + p + fp) : Nat) : Int) + 2 := by omega
  have hb : (2 * (f : Int) + ((p : Int) + 1)) = (2 * (f : Int) + (p : Int)) + 1 := by omega
  have h1 : (2 * (f : Int) + (p : Int)) * ((2 * (f + (p + 1) + fp) : Nat) : Int) =
      (2 * (f : Int) + (p : Int)) * ((2 * (f + p + fp) : Nat) : Int) + (2 * (f : Int) + (p : Int)) * 2 := by
    rw [ha, Int.mul_add]
  have h2 : (2 * (f : Int) + ((p : Int) + 1)) * ((2 * (f + p + fp) : Nat) : Int) =
      (2 * (f : Int) + (p : Int)) * ((2 * (f + p + fp) : Nat) : Int) + ((2 * (f + p + fp) : Nat) : Int) := by
    rw [hb, Int.add_mul, Int.one_mul]
  rw [h1, h2]
  omega

/-- Adding a full TP never worsens Recall. -/
theorem fullTp_never_worsens_recall (f p s : Nat) :
    recallQ f p s ≤ recallQ (f + 1) p s := by
  unfold recallQ
  split
  · show (2 * f + p : Int) * ((2 * s : Nat) : Int) ≤ (2 * (f + 1) + p : Int) * ((2 * s : Nat) : Int)
    exact Int.mul_le_mul_of_nonneg_right (by omega) (by omega)
  · exact Q.le_refl Q.zero

/-- Adding a partial TP never worsens Recall. -/
theorem partialTp_never_worsens_recall (f p s : Nat) :
    recallQ f p s ≤ recallQ f (p + 1) s := by
  unfold recallQ
  split
  · show (2 * f + p : Int) * ((2 * s : Nat) : Int) ≤ (2 * f + (p + 1) : Int) * ((2 * s : Nat) : Int)
    exact Int.mul_le_mul_of_nonneg_right (by omega) (by omega)
  · exact Q.le_refl Q.zero

/-- Adding a false positive never increases raw points under any valid profile. -/
theorem fp_never_improves_rawPoints {p : ScoringProfile} (hp : ValidProfile p) (raw : Int) :
    raw + p.points.falsePositive ≤ raw := by
  rcases hp with ⟨_, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, hfp, _⟩
  omega

/-! ### Finding Classification Partition -/

def countClass (outcomes : List FindingOutcome) (c : FindingClassification) : Nat :=
  (outcomes.filter (fun o => o.classification == c)).length

/-- Every finding falls into exactly one of the five classifications. -/
theorem finding_classification_partition (outcomes : List FindingOutcome) :
    countClass outcomes .fullTruePositive +
    countClass outcomes .partialTruePositive +
    countClass outcomes .falsePositive +
    countClass outcomes .duplicate +
    countClass outcomes .ignoredLowConfidence = outcomes.length := by
  induction outcomes with
  | nil => rfl
  | cons o os ih =>
    unfold countClass at *
    cases h : o.classification <;>
      simp only [List.filter_cons, h, beq_self_eq_true, ↓reduceIte, List.length_cons,
                 show (FindingClassification.fullTruePositive == .partialTruePositive) = false from rfl,
                 show (FindingClassification.fullTruePositive == .falsePositive) = false from rfl,
                 show (FindingClassification.fullTruePositive == .duplicate) = false from rfl,
                 show (FindingClassification.fullTruePositive == .ignoredLowConfidence) = false from rfl,
                 show (FindingClassification.partialTruePositive == .fullTruePositive) = false from rfl,
                 show (FindingClassification.partialTruePositive == .falsePositive) = false from rfl,
                 show (FindingClassification.partialTruePositive == .duplicate) = false from rfl,
                 show (FindingClassification.partialTruePositive == .ignoredLowConfidence) = false from rfl,
                 show (FindingClassification.falsePositive == .fullTruePositive) = false from rfl,
                 show (FindingClassification.falsePositive == .partialTruePositive) = false from rfl,
                 show (FindingClassification.falsePositive == .duplicate) = false from rfl,
                 show (FindingClassification.falsePositive == .ignoredLowConfidence) = false from rfl,
                 show (FindingClassification.duplicate == .fullTruePositive) = false from rfl,
                 show (FindingClassification.duplicate == .partialTruePositive) = false from rfl,
                 show (FindingClassification.duplicate == .falsePositive) = false from rfl,
                 show (FindingClassification.duplicate == .ignoredLowConfidence) = false from rfl,
                 show (FindingClassification.ignoredLowConfidence == .fullTruePositive) = false from rfl,
                 show (FindingClassification.ignoredLowConfidence == .partialTruePositive) = false from rfl,
                 show (FindingClassification.ignoredLowConfidence == .falsePositive) = false from rfl,
                 show (FindingClassification.ignoredLowConfidence == .duplicate) = false from rfl,
                 Bool.false_eq_true] <;>
      omega

/-- Pure summary computation from classified finding outcomes and scoreable vulnerability count. -/
structure ScoringMetrics where
  fullTp : Nat
  partialTp : Nat
  falsePositives : Nat
  duplicates : Nat
  ignoredLowConfidence : Nat
  missed : Nat
  rawPointsCents : Int
  maxPointsCents : Int
  scorePercentCents : Int
  precisionBps : Int
  recallBps : Int
  f1Bps : Int
  hallucinationRateBps : Int
  duplicateRateBps : Int
  deriving DecidableEq, Repr

def computeMetrics (p : ScoringProfile) (scoreableCount : Nat)
    (outcomes : List FindingOutcome) : ScoringMetrics :=
  let fullTp := countClass outcomes .fullTruePositive
  let partialTp := countClass outcomes .partialTruePositive
  let fp := countClass outcomes .falsePositive
  let dup := countClass outcomes .duplicate
  let ign := countClass outcomes .ignoredLowConfidence
  let found := fullTp + partialTp
  let missed := scoreableCount - found
  let raw := outcomes.foldl (fun acc o => acc + o.pointsCents) 0
  let maxPts := (scoreableCount : Int) * p.points.fullTp
  let spCents := scorePercentCents raw maxPts
  let prec := precisionQ fullTp partialTp fp
  let recVal := recallQ fullTp partialTp scoreableCount
  let f1 := f1Q prec recVal
  let nonIgnored := outcomes.length - ign
  let hall := hallucinationRateQ fp nonIgnored
  let dupRate := duplicateRateQ dup outcomes.length
  {
    fullTp := fullTp
    partialTp := partialTp
    falsePositives := fp
    duplicates := dup
    ignoredLowConfidence := ign
    missed := missed
    rawPointsCents := raw
    maxPointsCents := maxPts
    scorePercentCents := spCents
    precisionBps := prec.toBps
    recallBps := recVal.toBps
    f1Bps := f1.toBps
    hallucinationRateBps := hall.toBps
    duplicateRateBps := dupRate.toBps
  }

/-- All rounded aggregate metrics computed by `computeMetrics` lie in their legal ranges. -/
theorem computeMetrics_bounds (p : ScoringProfile) (scoreableCount : Nat)
    (outcomes : List FindingOutcome)
    (hinj : countClass outcomes .fullTruePositive + countClass outcomes .partialTruePositive ≤ scoreableCount) :
    let m := computeMetrics p scoreableCount outcomes
    0 ≤ m.scorePercentCents ∧ m.scorePercentCents ≤ 10000 ∧
    0 ≤ m.precisionBps ∧ m.precisionBps ≤ 10000 ∧
    0 ≤ m.recallBps ∧ m.recallBps ≤ 10000 ∧
    0 ≤ m.f1Bps ∧ m.f1Bps ≤ 10000 ∧
    0 ≤ m.hallucinationRateBps ∧ m.hallucinationRateBps ≤ 10000 ∧
    0 ≤ m.duplicateRateBps ∧ m.duplicateRateBps ≤ 10000 ∧
    m.fullTp + m.partialTp + m.missed = scoreableCount := by
  dsimp only [computeMetrics]
  have hpart := finding_classification_partition outcomes
  have hsp := scorePercentCents_bounds (outcomes.foldl (fun acc o => acc + o.pointsCents) 0) ((scoreableCount : Int) * p.points.fullTp)
  have hprec := precisionQ_bounds (countClass outcomes .fullTruePositive) (countClass outcomes .partialTruePositive) (countClass outcomes .falsePositive)
  have hprecB := Q.toBps_bounds _ hprec.1 hprec.2
  have hrec := recallQ_bounds (countClass outcomes .fullTruePositive) (countClass outcomes .partialTruePositive) scoreableCount hinj
  have hrecB := Q.toBps_bounds _ hrec.1 hrec.2
  have hf1 := f1Q_bounds hprec.1 hprec.2 hrec.1 hrec.2
  have hf1B := Q.toBps_bounds _ hf1.1 hf1.2
  have hfp_le : countClass outcomes .falsePositive ≤ outcomes.length - countClass outcomes .ignoredLowConfidence := by omega
  have hhall := hallucinationRateQ_bounds _ _ hfp_le
  have hhallB := Q.toBps_bounds _ hhall.1 hhall.2
  have hdup_le : countClass outcomes .duplicate ≤ outcomes.length := by omega
  have hdup := duplicateRateQ_bounds _ _ hdup_le
  have hdupB := Q.toBps_bounds _ hdup.1 hdup.2
  exact ⟨hsp.1, hsp.2, hprecB.1, hprecB.2, hrecB.1, hrecB.2, hf1B.1, hf1B.2,
         hhallB.1, hhallB.2, hdupB.1, hdupB.2, by omega⟩

end SuperCalc
