namespace SuperCalc

/-- Scale factor for 4-decimal fixed-point values (1.0000 = 10000). -/
abbrev bpsScale : Nat := 10000

/-- Scale factor for 2-decimal fixed-point values (1.00 = 100). -/
abbrev centScale : Nat := 100

/-- Clamp an integer to `[lo, hi]`. -/
def clampInt (x lo hi : Int) : Int :=
  min hi (max lo x)

/-- Clamp a basis-point integer to `[0, 10000]`. -/
def clamp01Bps (x : Int) : Int :=
  clampInt x 0 10000

/-- Clamp a percentage-in-cents integer to `[0, 10000]` (0.00% .. 100.00%). -/
def clampPercentCents (x : Int) : Int :=
  clampInt x 0 10000

theorem clampInt_le_hi (x lo hi : Int) : clampInt x lo hi ≤ hi := by
  unfold clampInt
  omega

theorem clampInt_ge_lo (x lo hi : Int) (h : lo ≤ hi) : lo ≤ clampInt x lo hi := by
  unfold clampInt
  omega

theorem clampInt_bounds (x lo hi : Int) (h : lo ≤ hi) :
    lo ≤ clampInt x lo hi ∧ clampInt x lo hi ≤ hi :=
  ⟨clampInt_ge_lo x lo hi h, clampInt_le_hi x lo hi⟩

theorem clamp01Bps_bounds (x : Int) : 0 ≤ clamp01Bps x ∧ clamp01Bps x ≤ 10000 :=
  clampInt_bounds x 0 10000 (by omega)

theorem clampPercentCents_bounds (x : Int) :
    0 ≤ clampPercentCents x ∧ clampPercentCents x ≤ 10000 :=
  clampInt_bounds x 0 10000 (by omega)

/--
Exact Banker's Rounding (`MidpointRounding.ToEven`, matching .NET `Math.Round`)
of the exact fraction `num / den`. Returns `0` if `den = 0`.
-/
def roundDivToEven (num : Int) (den : Nat) : Int :=
  if den == 0 then
    0
  else
    let a := num.natAbs
    let q := a / den
    let r := a % den
    let twiceR := 2 * r
    let mag :=
      if twiceR < den then q
      else if twiceR > den then q + 1
      else if q % 2 == 0 then q
      else q + 1
    if num < 0 then -((mag : Int)) else (mag : Int)

theorem roundDivToEven_zero_den (num : Int) : roundDivToEven num 0 = 0 := by
  simp [roundDivToEven]

theorem roundDivToEven_nonneg (num : Int) (den : Nat) (h : 0 ≤ num) :
    0 ≤ roundDivToEven num den := by
  unfold roundDivToEven
  split
  · omega
  · have hnotneg : ¬ (num < 0) := by omega
    simp [hnotneg]

theorem roundDivToEven_le_bound (num : Int) (den k : Nat)
    (hden : 0 < den) (h0 : 0 ≤ num) (hub : num ≤ ((k * den : Nat) : Int)) :
    roundDivToEven num den ≤ (k : Int) := by
  unfold roundDivToEven
  have hden0 : (den == 0) = false := by
    cases den with
    | zero => omega
    | succ _ => rfl
  have hnotneg : ¬ (num < 0) := by omega
  simp only [hden0, Bool.false_eq_true, ↓reduceIte, hnotneg]
  have ha_le : num.natAbs ≤ k * den := by omega
  have hdiv_le : num.natAbs / den ≤ k := Nat.div_le_of_le_mul (by simpa [Nat.mul_comm] using ha_le)
  have hlt_or_eq : num.natAbs / den < k ∨ num.natAbs / den = k := Nat.lt_or_eq_of_le hdiv_le
  cases hlt_or_eq with
  | inl hlt =>
    split
    · omega
    · split
      · omega
      · split <;> omega
  | inr heq =>
    have hrem_zero : num.natAbs % den = 0 := by
      have hdm := Nat.div_add_mod num.natAbs den
      rw [heq, Nat.mul_comm] at hdm
      omega
    have hcond : 2 * (num.natAbs % den) < den := by omega
    simp [hcond, heq]

/-- Exact rational number with strictly positive denominator. -/
structure Q where
  num : Int
  den : Nat
  den_pos : 0 < den
  deriving Repr

namespace Q

def zero : Q := ⟨0, 1, by omega⟩
def one : Q := ⟨1, 1, by omega⟩
def half : Q := ⟨1, 2, by omega⟩

def ofInt (n : Int) : Q := ⟨n, 1, by omega⟩

def ofNat (n : Nat) : Q := ⟨(n : Int), 1, by omega⟩

def ofBps (b : Int) : Q := ⟨b, 10000, by omega⟩

def ofDiv (num : Int) (den : Nat) : Q :=
  if h : 0 < den then ⟨num, den, h⟩ else zero

def le (a b : Q) : Prop :=
  a.num * (b.den : Int) ≤ b.num * (a.den : Int)

def lt (a b : Q) : Prop :=
  a.num * (b.den : Int) < b.num * (a.den : Int)

def eqv (a b : Q) : Prop :=
  a.num * (b.den : Int) = b.num * (a.den : Int)

instance : LE Q := ⟨Q.le⟩
instance : LT Q := ⟨Q.lt⟩

instance (a b : Q) : Decidable (a ≤ b) :=
  inferInstanceAs (Decidable (a.num * (b.den : Int) ≤ b.num * (a.den : Int)))

instance (a b : Q) : Decidable (a < b) :=
  inferInstanceAs (Decidable (a.num * (b.den : Int) < b.num * (a.den : Int)))

def add (a b : Q) : Q :=
  ⟨a.num * (b.den : Int) + b.num * (a.den : Int),
   a.den * b.den,
   Nat.mul_pos a.den_pos b.den_pos⟩

def sub (a b : Q) : Q :=
  ⟨a.num * (b.den : Int) - b.num * (a.den : Int),
   a.den * b.den,
   Nat.mul_pos a.den_pos b.den_pos⟩

def mul (a b : Q) : Q :=
  ⟨a.num * b.num, a.den * b.den, Nat.mul_pos a.den_pos b.den_pos⟩

/-- Safe division: returns `0` whenever `b.num ≤ 0` (used for non-negative rate denominators). -/
def divPos (a b : Q) : Q :=
  if h : 0 < b.num then
    ⟨a.num * (b.den : Int),
     a.den * b.num.natAbs,
     Nat.mul_pos a.den_pos (by omega)⟩
  else
    zero

def clamp (x lo hi : Q) : Q :=
  if x < lo then lo
  else if hi < x then hi
  else x

/-- Round exact rational to basis points (4 decimal places) using Banker's Rounding. -/
def toBps (q : Q) : Int :=
  roundDivToEven (q.num * 10000) q.den

/-- Round exact rational to 2 decimal places (`* 100`) using Banker's Rounding. -/
def toCents (q : Q) : Int :=
  roundDivToEven (q.num * 100) q.den

/-- Round a `[0, 1]` ratio to percentage cents (`* 10000`, i.e., `100.00% = 10000`). -/
def toPercentCents (q : Q) : Int :=
  roundDivToEven (q.num * 10000) q.den

theorem le_refl (a : Q) : a ≤ a := by
  show a.num * (a.den : Int) ≤ a.num * (a.den : Int)
  omega

theorem le_trans {a b c : Q} (hab : a ≤ b) (hbc : b ≤ c) : a ≤ c := by
  show a.num * (c.den : Int) ≤ c.num * (a.den : Int)
  have h1 : a.num * (b.den : Int) ≤ b.num * (a.den : Int) := hab
  have h2 : b.num * (c.den : Int) ≤ c.num * (b.den : Int) := hbc
  have hb : (0 : Int) < (b.den : Int) := by have := b.den_pos; omega
  have ha : (0 : Int) < (a.den : Int) := by have := a.den_pos; omega
  have hc : (0 : Int) < (c.den : Int) := by have := c.den_pos; omega
  have m1 : a.num * (b.den : Int) * (c.den : Int) ≤ b.num * (a.den : Int) * (c.den : Int) :=
    Int.mul_le_mul_of_nonneg_right h1 (by omega)
  have m2 : b.num * (c.den : Int) * (a.den : Int) ≤ c.num * (b.den : Int) * (a.den : Int) :=
    Int.mul_le_mul_of_nonneg_right h2 (by omega)
  have eq1 : b.num * (a.den : Int) * (c.den : Int) = b.num * (c.den : Int) * (a.den : Int) := by
    rw [Int.mul_assoc, Int.mul_comm (a.den : Int), ← Int.mul_assoc]
  have eq2 : a.num * (b.den : Int) * (c.den : Int) = (a.num * (c.den : Int)) * (b.den : Int) := by
    rw [Int.mul_assoc, Int.mul_comm (b.den : Int), ← Int.mul_assoc]
  have eq3 : c.num * (b.den : Int) * (a.den : Int) = (c.num * (a.den : Int)) * (b.den : Int) := by
    rw [Int.mul_assoc, Int.mul_comm (b.den : Int), ← Int.mul_assoc]
  have combined : (a.num * (c.den : Int)) * (b.den : Int) ≤ (c.num * (a.den : Int)) * (b.den : Int) := by
    rw [← eq2, ← eq3]
    exact Int.le_trans m1 (by rw [eq1]; exact m2)
  exact Int.le_of_mul_le_mul_right combined hb

theorem zero_le_iff (a : Q) : zero ≤ a ↔ 0 ≤ a.num := by
  show (0 : Int) * (a.den : Int) ≤ a.num * (1 : Int) ↔ 0 ≤ a.num
  simp

theorem le_one_iff (a : Q) : a ≤ one ↔ a.num ≤ (a.den : Int) := by
  show a.num * (1 : Int) ≤ 1 * (a.den : Int) ↔ a.num ≤ (a.den : Int)
  simp

theorem ofDiv_nonneg (num : Int) (den : Nat) (h0 : 0 ≤ num) : zero ≤ ofDiv num den := by
  unfold ofDiv
  split
  · rw [zero_le_iff]; exact h0
  · exact le_refl zero

theorem ofDiv_le_one (num : Int) (den : Nat) (hle : num ≤ (den : Int)) :
    ofDiv num den ≤ one := by
  unfold ofDiv
  split
  · rw [le_one_iff]; exact hle
  · show (0 : Int) * 1 ≤ 1 * 1; omega

theorem clamp_bounds (x lo hi : Q) (h : lo ≤ hi) :
    lo ≤ clamp x lo hi ∧ clamp x lo hi ≤ hi := by
  unfold clamp
  split
  · exact ⟨le_refl lo, h⟩
  · split
    · exact ⟨h, le_refl hi⟩
    · rename_i h1 h2
      constructor
      · show lo.num * (x.den : Int) ≤ x.num * (lo.den : Int)
        have : ¬ (x.num * (lo.den : Int) < lo.num * (x.den : Int)) := h1
        omega
      · show x.num * (hi.den : Int) ≤ hi.num * (x.den : Int)
        have : ¬ (hi.num * (x.den : Int) < x.num * (hi.den : Int)) := h2
        omega

theorem toBps_bounds (q : Q) (h0 : zero ≤ q) (h1 : q ≤ one) :
    0 ≤ q.toBps ∧ q.toBps ≤ 10000 := by
  rw [zero_le_iff] at h0
  rw [le_one_iff] at h1
  unfold toBps
  constructor
  · exact roundDivToEven_nonneg _ _ (by omega)
  · exact roundDivToEven_le_bound (q.num * 10000) q.den 10000 q.den_pos (by omega) (by
      rw [Int.natCast_mul]
      omega)

end Q

end SuperCalc
