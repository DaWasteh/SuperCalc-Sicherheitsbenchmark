namespace SuperCalc.Vulnerabilities

/-!
## SC-V3-002: Signed 64-bit Integer Overflow in `math_engine::FunctionRegistry::fact`
Reference: `enhanced_calc.cpp` lines 312-320 (`CWE-190`, High).

```cpp
long long result = 1;
for (long long i = 2; i <= static_cast<long long>(x); i++) {
    result *= i;
}
```
-/

/-- Exact mathematical factorial over natural numbers. -/
def natFact : Nat → Nat
  | 0 => 1
  | n + 1 => (n + 1) * natFact n

/-- Maximum representable signed 64-bit integer (`LLONG_MAX = 2^63 - 1`). -/
def int64Max : Nat := 9223372036854775807

theorem natFact_pos (n : Nat) : 0 < natFact n := by
  induction n with
  | zero => decide
  | succ k ih =>
    unfold natFact
    exact Nat.mul_pos (Nat.succ_pos k) ih

theorem natFact_mono {a b : Nat} (h : a ≤ b) : natFact a ≤ natFact b := by
  induction h with
  | refl => exact Nat.le_refl _
  | @step m _ ih =>
    change natFact a ≤ (m + 1) * natFact m
    have h1 : natFact m ≤ (m + 1) * natFact m :=
      Nat.le_mul_of_pos_left (natFact m) (Nat.succ_pos m)
    exact Nat.le_trans ih h1

/-- Every factorial up to `20!` fits inside signed 64-bit `long long`. -/
theorem sc_v3_002_safe_up_to_20 (n : Nat) (h : n ≤ 20) :
    natFact n ≤ int64Max := by
  have h20 : natFact 20 ≤ int64Max := by decide
  exact Nat.le_trans (natFact_mono h) h20

/-- `21!` strictly exceeds `LLONG_MAX` (triggering signed integer overflow / UB in C++20). -/
theorem sc_v3_002_overflows_at_21 : int64Max < natFact 21 := by
  decide

/-- Every input `n ≥ 21` overflows signed 64-bit `long long`. -/
theorem sc_v3_002_overflows_for_all_ge_21 (n : Nat) (h : 21 ≤ n) :
    int64Max < natFact n :=
  Nat.lt_of_lt_of_le sc_v3_002_overflows_at_21 (natFact_mono h)

end SuperCalc.Vulnerabilities
