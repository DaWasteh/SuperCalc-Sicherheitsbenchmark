import SuperCalc.FixedPoint
import SuperCalc.Types
import SuperCalc.Profiles
import SuperCalc.Gates
import SuperCalc.Scoring

namespace SuperCalc

/-! ### Part 1: Abstract Assignment & Injectivity (No Double-Credited Vulnerability) -/

/-- A partial assignment from findings (`Fin m`) to scoreable vulnerabilities (`Fin n`). -/
abbrev PartialAssignment (m n : Nat) := Fin m → Option (Fin n)

/-- No two distinct findings may be credited for the same vulnerability. -/
def InjectiveAssignment {m n : Nat} (M : PartialAssignment m n) : Prop :=
  ∀ i₁ i₂ j, M i₁ = some j → M i₂ = some j → i₁ = i₂

/-- Number of findings credited under `M`. -/
def assignedCount {m n : Nat} (M : PartialAssignment m n) : Nat :=
  ((List.finRange m).filter (fun i => (M i).isSome)).length

/-- Helper: a `Nodup` list whose elements all appear in `l₂` has length `≤ l₂.length`. -/
theorem nodup_subset_length_le [BEq α] [LawfulBEq α] {l₁ l₂ : List α}
    (hnd : l₁.Nodup) (hsub : ∀ x ∈ l₁, x ∈ l₂) : l₁.length ≤ l₂.length := by
  induction l₁ generalizing l₂ with
  | nil => exact Nat.zero_le _
  | cons x xs ih =>
    rw [List.nodup_cons] at hnd
    have hx : x ∈ l₂ := hsub x List.mem_cons_self
    have hsub' : ∀ y ∈ xs, y ∈ l₂.erase x := by
      intro y hy
      have hne : y ≠ x := fun heq => hnd.1 (heq ▸ hy)
      exact (List.mem_erase_of_ne hne).mpr (hsub y (List.mem_cons_of_mem x hy))
    have hle := ih hnd.2 hsub'
    have herase : (l₂.erase x).length + 1 = l₂.length := by
      rw [List.length_erase_of_mem hx]
      have hpos : 0 < l₂.length := List.length_pos_of_mem hx
      omega
    simp only [List.length_cons]
    omega

/-- Helper: a `Nodup` list whose elements all appear in `l₂` of equal length is a permutation of `l₂`. -/
theorem perm_of_nodup_subset_length_eq [BEq α] [LawfulBEq α] {l₁ l₂ : List α}
    (hnd : l₁.Nodup) (hsub : ∀ x ∈ l₁, x ∈ l₂) (hlen : l₁.length = l₂.length) :
    l₁.Perm l₂ := by
  induction l₁ generalizing l₂ with
  | nil =>
    cases l₂ with
    | nil => exact List.Perm.nil
    | cons _ _ => simp at hlen
  | cons x xs ih =>
    rw [List.nodup_cons] at hnd
    have hx : x ∈ l₂ := hsub x List.mem_cons_self
    have hsub' : ∀ y ∈ xs, y ∈ l₂.erase x := by
      intro y hy
      have hne : y ≠ x := fun heq => hnd.1 (heq ▸ hy)
      exact (List.mem_erase_of_ne hne).mpr (hsub y (List.mem_cons_of_mem x hy))
    have hlen' : xs.length = (l₂.erase x).length := by
      rw [List.length_erase_of_mem hx]
      simp only [List.length_cons] at hlen
      omega
    have hperm_tail : xs.Perm (l₂.erase x) := ih hnd.2 hsub' hlen'
    have hperm_l2 : (x :: l₂.erase x).Perm l₂ := (List.perm_cons_erase hx).symm
    exact (List.Perm.cons x hperm_tail).trans hperm_l2

/-- Helper: length of a `Nodup` list of elements in `Fin n` is at most `n`. -/
theorem nodup_fin_length_le {n : Nat} (l : List (Fin n)) (hnd : l.Nodup) : l.length ≤ n := by
  have hsub : ∀ x ∈ l, x ∈ List.finRange n := fun x _ => List.mem_finRange x
  have hle := nodup_subset_length_le hnd hsub
  simpa [List.length_finRange] using hle

/-- Any injective partial assignment credits at most `n` vulnerabilities (guaranteeing Recall ≤ 1). -/
theorem injective_assignedCount_le_cols {m n : Nat} (M : PartialAssignment m n)
    (hinj : InjectiveAssignment M) :
    assignedCount M ≤ n := by
  unfold assignedCount
  let matched : List (Fin m) := (List.finRange m).filter (fun i => (M i).isSome)
  let images : List (Fin n) := (List.finRange m).filterMap M
  have hlen : matched.length = images.length := by
    have hgen : ∀ l : List (Fin m),
        (l.filter (fun i => (M i).isSome)).length = (l.filterMap M).length := by
      intro l
      induction l with
      | nil => rfl
      | cons x xs ih =>
        cases hMx : M x with
        | none => simp [List.filter, List.filterMap, hMx, ih]
        | some j => simp [List.filter, List.filterMap, hMx, ih]
    exact hgen (List.finRange m)
  have hnd_src : (List.finRange m).Nodup := List.nodup_finRange m
  have hnd_img : images.Nodup := by
    have hgen : ∀ l : List (Fin m), l.Nodup → (l.filterMap M).Nodup := by
      intro l hl
      induction l with
      | nil => exact List.nodup_nil
      | cons x xs ih =>
        rw [List.nodup_cons] at hl
        cases hMx : M x with
        | none =>
          simp only [List.filterMap_cons, hMx]
          exact ih hl.2
        | some j =>
          simp only [List.filterMap_cons, hMx]
          rw [List.nodup_cons]
          refine ⟨?_, ih hl.2⟩
          intro hmem
          rcases List.mem_filterMap.mp hmem with ⟨y, hy_mem, hy_eq⟩
          have hxy : x = y := hinj x y j hMx hy_eq
          subst hxy
          exact hl.1 hy_mem
    exact hgen (List.finRange m) hnd_src
  rw [hlen]
  exact nodup_fin_length_le images hnd_img

/-! ### Part 2: Greedy Assignment (`official-v1` / `official-v2`) -/

/-- Candidate entry for greedy assignment (finding index, best vulnerability index, score, confidence). -/
structure GreedyCandidate where
  findingIdx : Nat
  vulnIdx : Nat
  scoreBps : Int
  confidenceBps : Int
  deriving DecidableEq, Repr

/--
Greedy one-to-one assignment matching `ScoringEngine.AssignCandidates`:
iterates through pre-sorted eligible candidates (highest score, then highest confidence)
and assigns the first candidate for each vulnerability not yet claimed.
-/
def assignGreedyAux (claimedVulns : List Nat) : List GreedyCandidate → List (Nat × Nat)
  | [] => []
  | c :: cs =>
    if claimedVulns.contains c.vulnIdx then
      assignGreedyAux claimedVulns cs
    else
      (c.findingIdx, c.vulnIdx) :: assignGreedyAux (c.vulnIdx :: claimedVulns) cs

def assignGreedy (sortedEligible : List GreedyCandidate) : List (Nat × Nat) :=
  assignGreedyAux [] sortedEligible

theorem assignGreedyAux_not_mem_claimed (claimed : List Nat) (cs : List GreedyCandidate)
    {v : Nat} (hv : v ∈ claimed) :
    ∀ p ∈ assignGreedyAux claimed cs, p.2 ≠ v := by
  induction cs generalizing claimed with
  | nil => intro p hp; cases hp
  | cons c cs ih =>
    unfold assignGreedyAux
    by_cases hcont : claimed.contains c.vulnIdx = true
    · simp only [hcont, ↓reduceIte]
      exact ih claimed hv
    · simp only [hcont, Bool.false_eq_true, ↓reduceIte]
      intro p hp
      rcases List.mem_cons.mp hp with rfl | htail
      · intro heq
        dsimp only at heq
        have hc : claimed.contains c.vulnIdx = true := by
          rw [heq]; simp [hv]
        exact hcont hc
      · exact ih (c.vulnIdx :: claimed) (List.mem_cons_of_mem c.vulnIdx hv) p htail

/-- Greedy assignment assigns every vulnerability at most once (`Nodup` on assigned vuln indices). -/
theorem assignGreedy_vulns_nodup (sortedEligible : List GreedyCandidate) :
    ((assignGreedy sortedEligible).map Prod.snd).Nodup := by
  unfold assignGreedy
  have hgen : ∀ claimed, ((assignGreedyAux claimed sortedEligible).map Prod.snd).Nodup := by
    induction sortedEligible with
    | nil => intro _; exact List.nodup_nil
    | cons c cs ih =>
      intro claimed
      unfold assignGreedyAux
      by_cases hcont : claimed.contains c.vulnIdx = true
      · simp only [hcont, ↓reduceIte]
        exact ih claimed
      · simp only [hcont, Bool.false_eq_true, ↓reduceIte, List.map_cons]
        rw [List.nodup_cons]
        refine ⟨?_, ih (c.vulnIdx :: claimed)⟩
        intro hmem
        rcases List.mem_map.mp hmem with ⟨p, hp_mem, hp_eq⟩
        have hne := assignGreedyAux_not_mem_claimed (c.vulnIdx :: claimed) cs List.mem_cons_self p hp_mem
        exact hne hp_eq
  exact hgen []

/-! ### Part 3: Official-v3 Scalar-Weight Counterexample & Official-v4 Lexicographic Proof -/

/--
Machine-checked counterexample showing why frozen `official-v3`'s scalar encoding
`10.0 + 5.0 * isFull + score` (scaled to bps: `100000 + 50000 * isFull + scoreBps`)
does NOT implement the documented lexicographic order (most credited vulnerabilities first):
3 full matches at 0.89 strictly outweigh 4 partial matches at 0.74 (within the 0.15 margin).
-/
theorem v3_scalar_weights_not_lexicographic :
    let full89 : Int := 100000 + 50000 + 8900
    let partial74 : Int := 100000 + 7400
    (3 : Nat) < 4 ∧ 4 * partial74 < 3 * full89 ∧ (8900 - 7400 : Int) ≤ 1500 := by
  decide

/-- Lexicographic objective tuple for a matching: `(creditedCount, fullCount, scoreSumBps, confSumBps)`. -/
structure LexObjective where
  count : Nat
  fullCount : Nat
  scoreSumBps : Nat
  confSumBps : Nat
  deriving DecidableEq, Repr

/-- Valid bounds for any matching of size `≤ k` with per-edge scores and confidences in `0..10000`. -/
def LexObjective.Bounded (k : Nat) (t : LexObjective) : Prop :=
  t.count ≤ k ∧
  t.fullCount ≤ t.count ∧
  t.scoreSumBps ≤ t.count * 10000 ∧
  t.confSumBps ≤ t.count * 10000

/-- Strict lexicographic comparison `(count, fullCount, scoreSumBps, confSumBps)`. -/
def LexObjective.lt (a b : LexObjective) : Prop :=
  a.count < b.count ∨
  (a.count = b.count ∧ a.fullCount < b.fullCount) ∨
  (a.count = b.count ∧ a.fullCount = b.fullCount ∧ a.scoreSumBps < b.scoreSumBps) ∨
  (a.count = b.count ∧ a.fullCount = b.fullCount ∧ a.scoreSumBps = b.scoreSumBps ∧ a.confSumBps < b.confSumBps)

/--
Exact integer scales matching `ScoringEngine.ComputeLexicographicScales(maxEdges)` in `official-v4`.
-/
def lexScoreWeight (k : Nat) : Nat :=
  let k' := max 1 k
  k' * 10000 + 1

def lexMaxScoreAndConf (k : Nat) : Nat :=
  10000 * lexScoreWeight k + 10000

def lexFullWeight (k : Nat) : Nat :=
  let k' := max 1 k
  k' * lexMaxScoreAndConf k + 1

def lexCountWeight (k : Nat) : Nat :=
  let k' := max 1 k
  k' * (lexFullWeight k + lexMaxScoreAndConf k) + 1

/-- Encodes a matching's objective tuple into its exact integer total weight under `official-v4`. -/
def lexEncode (k : Nat) (t : LexObjective) : Nat :=
  t.count * lexCountWeight k +
  t.fullCount * lexFullWeight k +
  t.scoreSumBps * lexScoreWeight k +
  t.confSumBps

/--
Main Lexicographic Fidelity Theorem for `official-v4`:
for any two bounded matchings of size `≤ k`, strict lexicographic improvement
`(count, fullCount, scoreSum, confSum)` is strictly preserved by `lexEncode`.
-/
theorem lexEncode_strict_mono {k : Nat} {a b : LexObjective}
    (ha : a.Bounded k) (hb : b.Bounded k) (hlt : a.lt b) :
    lexEncode k a < lexEncode k b := by
  rcases ha with ⟨hac, haf, has, haconf⟩
  rcases hb with ⟨hbc, hbf, hbs, hbconf⟩
  have hk_le : a.count ≤ max 1 k := Nat.le_trans hac (Nat.le_max_right 1 k)
  -- Helper upper bounds for lower-order terms of `a`
  have ha_conf_lt : a.confSumBps < lexScoreWeight k := by
    unfold lexScoreWeight
    dsimp only
    have h1 : a.count * 10000 ≤ max 1 k * 10000 := Nat.mul_le_mul_right 10000 hk_le
    omega
  have ha_sc_le : a.scoreSumBps * lexScoreWeight k + a.confSumBps ≤ a.count * lexMaxScoreAndConf k := by
    unfold lexMaxScoreAndConf
    have h1 : a.scoreSumBps * lexScoreWeight k ≤ (a.count * 10000) * lexScoreWeight k :=
      Nat.mul_le_mul_right _ has
    have h2 : (a.count * 10000) * lexScoreWeight k + a.count * 10000 =
        a.count * (10000 * lexScoreWeight k + 10000) := by
      rw [Nat.mul_add, Nat.mul_assoc]
    omega
  have ha_sc_lt_full : a.scoreSumBps * lexScoreWeight k + a.confSumBps < lexFullWeight k := by
    unfold lexFullWeight
    dsimp only
    have h1 : a.count * lexMaxScoreAndConf k ≤ max 1 k * lexMaxScoreAndConf k :=
      Nat.mul_le_mul_right _ hk_le
    omega
  have ha_lower_lt_count :
      a.fullCount * lexFullWeight k + a.scoreSumBps * lexScoreWeight k + a.confSumBps < lexCountWeight k := by
    unfold lexCountWeight
    dsimp only
    have h1 : a.fullCount * lexFullWeight k ≤ a.count * lexFullWeight k :=
      Nat.mul_le_mul_right _ haf
    have h2 : a.count * lexFullWeight k + a.count * lexMaxScoreAndConf k =
        a.count * (lexFullWeight k + lexMaxScoreAndConf k) := by
      rw [← Nat.mul_add]
    have h3 : a.count * (lexFullWeight k + lexMaxScoreAndConf k) ≤
        max 1 k * (lexFullWeight k + lexMaxScoreAndConf k) :=
      Nat.mul_le_mul_right _ hk_le
    omega
  unfold lexEncode
  rcases hlt with hcnt | ⟨hcnt_eq, hfull⟩ | ⟨hcnt_eq, hfull_eq, hscore⟩ | ⟨hcnt_eq, hfull_eq, hscore_eq, hconf⟩
  · -- Case 1: a.count < b.count
    have hstep : (a.count + 1) * lexCountWeight k ≤ b.count * lexCountWeight k :=
      Nat.mul_le_mul_right _ hcnt
    rw [Nat.add_mul, Nat.one_mul] at hstep
    omega
  · -- Case 2: count equal, a.fullCount < b.fullCount
    rw [hcnt_eq]
    have hstep : (a.fullCount + 1) * lexFullWeight k ≤ b.fullCount * lexFullWeight k :=
      Nat.mul_le_mul_right _ hfull
    rw [Nat.add_mul, Nat.one_mul] at hstep
    omega
  · -- Case 3: count & fullCount equal, a.scoreSumBps < b.scoreSumBps
    rw [hcnt_eq, hfull_eq]
    have hstep : (a.scoreSumBps + 1) * lexScoreWeight k ≤ b.scoreSumBps * lexScoreWeight k :=
      Nat.mul_le_mul_right _ hscore
    rw [Nat.add_mul, Nat.one_mul] at hstep
    omega
  · -- Case 4: count, fullCount & scoreSumBps equal, a.confSumBps < b.confSumBps
    rw [hcnt_eq, hfull_eq, hscore_eq]
    omega

/-! ### Part 4: Primal-Dual Optimality Certificate Theorem -/

/-- Sum of an `Int`-valued function over a list. -/
def sumList {α : Type} (f : α → Int) : List α → Int
  | [] => 0
  | x :: xs => f x + sumList f xs

theorem sumList_add {α : Type} (f g : α → Int) (l : List α) :
    sumList (fun x => f x + g x) l = sumList f l + sumList g l := by
  induction l with
  | nil => rfl
  | cons x xs ih =>
    simp only [sumList, ih]
    omega

theorem sumList_le {α : Type} (f g : α → Int) (l : List α)
    (h : ∀ x ∈ l, f x ≤ g x) :
    sumList f l ≤ sumList g l := by
  induction l with
  | nil => exact Int.le_refl 0
  | cons x xs ih =>
    simp only [sumList]
    have hx := h x List.mem_cons_self
    have hxs := ih (fun y hy => h y (List.mem_cons_of_mem x hy))
    omega

theorem sumList_eq {α : Type} (f g : α → Int) (l : List α)
    (h : ∀ x ∈ l, f x = g x) :
    sumList f l = sumList g l := by
  induction l with
  | nil => rfl
  | cons x xs ih =>
    simp only [sumList]
    rw [h x List.mem_cons_self, ih (fun y hy => h y (List.mem_cons_of_mem x hy))]

theorem sumList_map {α β : Type} (f : β → Int) (g : α → β) (l : List α) :
    sumList f (l.map g) = sumList (fun x => f (g x)) l := by
  induction l with
  | nil => rfl
  | cons x xs ih => simp [sumList, ih]

theorem sumList_perm {α : Type} (f : α → Int) {l₁ l₂ : List α} (h : l₁.Perm l₂) :
    sumList f l₁ = sumList f l₂ := by
  induction h with
  | nil => rfl
  | cons x _ ih => simp [sumList, ih]
  | swap x y l => simp [sumList]; omega
  | trans _ _ ih₁ ih₂ => exact Eq.trans ih₁ ih₂

/-- Any injective endofunction `σ : Fin n → Fin n` permutes `List.finRange n`. -/
theorem map_finRange_perm_of_injective {n : Nat} (σ : Fin n → Fin n)
    (hinj : ∀ i₁ i₂, σ i₁ = σ i₂ → i₁ = i₂) :
    ((List.finRange n).map σ).Perm (List.finRange n) := by
  have hnd_src : (List.finRange n).Nodup := List.nodup_finRange n
  have hnd_map : ((List.finRange n).map σ).Nodup := by
    have hgen : ∀ l : List (Fin n), l.Nodup → (l.map σ).Nodup := by
      intro l hl
      induction l with
      | nil => exact List.nodup_nil
      | cons x xs ih =>
        rw [List.nodup_cons] at hl
        simp only [List.map_cons]
        rw [List.nodup_cons]
        refine ⟨?_, ih hl.2⟩
        intro hmem
        rcases List.mem_map.mp hmem with ⟨y, hy, hy_eq⟩
        have hxy : y = x := hinj y x hy_eq
        subst hxy
        exact hl.1 hy
    exact hgen (List.finRange n) hnd_src
  have hsub : ∀ x ∈ (List.finRange n).map σ, x ∈ List.finRange n :=
    fun x _ => List.mem_finRange x
  have hlen : ((List.finRange n).map σ).length = (List.finRange n).length := by
    simp
  exact perm_of_nodup_subset_length_eq hnd_map hsub hlen

/-- Total weight of a complete assignment `σ : Fin n → Fin n` on a padded `n × n` weight matrix `W`. -/
def totalAssignmentWeight {n : Nat} (W : Fin n → Fin n → Int) (σ : Fin n → Fin n) : Int :=
  sumList (fun i => W i (σ i)) (List.finRange n)

/--
Primal-Dual Optimality Certificate Theorem:
If `u, v : Fin n → Int` satisfy dual feasibility `W i j ≤ u i + v j` for all `(i, j)`
and complementary slackness `W i (π i) = u i + v (π i)` for an injective assignment `π`,
then `π` achieves the **global maximum weight** over ALL injective assignments `σ : Fin n → Fin n`.
-/
theorem dual_certificate_implies_optimal {n : Nat}
    (W : Fin n → Fin n → Int)
    (u v : Fin n → Int)
    (π : Fin n → Fin n)
    (hπ_inj : ∀ i₁ i₂, π i₁ = π i₂ → i₁ = i₂)
    (hfeas : ∀ i j, W i j ≤ u i + v j)
    (hslack : ∀ i, W i (π i) = u i + v (π i)) :
    ∀ σ : Fin n → Fin n, (∀ i₁ i₂, σ i₁ = σ i₂ → i₁ = i₂) →
      totalAssignmentWeight W σ ≤ totalAssignmentWeight W π := by
  intro σ hσ_inj
  unfold totalAssignmentWeight
  have hle : sumList (fun i => W i (σ i)) (List.finRange n) ≤
      sumList (fun i => u i + v (σ i)) (List.finRange n) :=
    sumList_le _ _ _ (fun i _ => hfeas i (σ i))
  have heq_π : sumList (fun i => W i (π i)) (List.finRange n) =
      sumList (fun i => u i + v (π i)) (List.finRange n) :=
    sumList_eq _ _ _ (fun i _ => hslack i)
  have hsum_σ : sumList (fun i => u i + v (σ i)) (List.finRange n) =
      sumList u (List.finRange n) + sumList v (List.finRange n) := by
    rw [sumList_add, ← sumList_map v σ (List.finRange n),
        sumList_perm v (map_finRange_perm_of_injective σ hσ_inj)]
  have hsum_π : sumList (fun i => u i + v (π i)) (List.finRange n) =
      sumList u (List.finRange n) + sumList v (List.finRange n) := by
    rw [sumList_add, ← sumList_map v π (List.finRange n),
        sumList_perm v (map_finRange_perm_of_injective π hπ_inj)]
  rw [heq_π, hsum_π]
  rw [← hsum_σ]
  exact hle

/--
Executable primal-dual certificate checker for concrete `n × n` integer weight matrices,
assignment vector `assignment : Array Int` (length `rows`, `-1` or `0..cols-1`),
and dual potentials `u, v : Array Int` (length `n = max rows cols`).
-/
def verifyDualCertificate (weights : Array (Array Int)) (rows cols : Nat)
    (assignment : Array Int) (u v : Array Int) : Bool :=
  let n := max rows cols
  if u.size != n || v.size != n || assignment.size != rows then
    false
  else
    let weightAt (i j : Nat) : Int :=
      if i < rows && j < cols then
        (weights.getD i #[]).getD j 0
      else
        0
    -- 1. Dual feasibility on all n × n entries: u[i] + v[j] ≥ w[i, j]
    let feasible := (List.range n).all fun i =>
      (List.range n).all fun j =>
        let ui := u.getD i 0
        let vj := v.getD j 0
        ui + vj ≥ weightAt i j
    -- 2. Injective non-negative assigned columns and complementary slackness on matched edges
    let matchedCols := (List.range rows).filterMap fun i =>
      let col := assignment.getD i (-1)
      if col ≥ 0 && col.toNat < cols then some col.toNat else none
    let colsUnique :=
      let rec nodup (seen : List Nat) : List Nat → Bool
        | [] => true
        | x :: xs => !(seen.contains x) && nodup (x :: seen) xs
      nodup [] matchedCols
    let slackOnAssigned := (List.range rows).all fun i =>
      let col := assignment.getD i (-1)
      if col ≥ 0 && col.toNat < cols then
        let j := col.toNat
        u.getD i 0 + v.getD j 0 == weightAt i j
      else
        true
    -- 3. Strong duality: total weight of assigned real edges equals ∑ u + ∑ v
    let primalSum : Int := (List.range rows).foldl (fun acc i =>
      let col := assignment.getD i (-1)
      if col ≥ 0 && col.toNat < cols then acc + weightAt i col.toNat else acc) 0
    let dualSum : Int :=
      (List.range n).foldl (fun acc i => acc + u.getD i 0) 0 +
      (List.range n).foldl (fun acc j => acc + v.getD j 0) 0
    feasible && colsUnique && slackOnAssigned && (primalSum == dualSum)

end SuperCalc
