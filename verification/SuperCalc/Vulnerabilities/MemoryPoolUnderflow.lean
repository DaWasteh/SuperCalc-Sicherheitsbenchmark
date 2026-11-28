import Std.Tactic.BVDecide

namespace SuperCalc.Vulnerabilities

/-!
## SC-V3-016: Integer Underflow in `memory::MemoryPool::allocate`
Reference: `enhanced_calc.cpp` lines 123-147 (`CWE-191`, Critical).

```cpp
bool should_split = previous_size > size;
if (should_split) {
    constexpr size_t SPLIT_METADATA_BYTES = 64;
    size_t remaining = previous_size - size - SPLIT_METADATA_BYTES;
    if (remaining > 32) {
        fragment.size = remaining;
    }
}
```
-/

/-- 64-bit unsigned subtraction as executed in `MemoryPool::allocate` (line 133). -/
def splitRemaining64 (previousSize size : BitVec 64) : BitVec 64 :=
  previousSize - size - 64#64

/--
Formal vulnerability witness for SC-V3-016:
When `previous_size = 100` and `size = 50`, `should_split` (`100 > 50`) holds,
the unsigned subtraction wraps around (`remaining = 2^64 - 14`), bypassing the
`remaining > 32` guard and producing a fragment strictly larger than `previous_size`!
-/
theorem sc_v3_016_underflow_witness :
    let prev : BitVec 64 := 100#64
    let req : BitVec 64 := 50#64
    let rem := splitRemaining64 prev req
    (prev > req) ∧ (rem > 32#64) ∧ (rem > prev) := by
  dsimp only [splitRemaining64]
  bv_decide

/--
General characterization of the vulnerability trigger window:
for ANY `prev > req` with `prev - req < 64`, the 64-bit subtraction underflows,
passes `remaining > 32`, and creates an oversized fragment `remaining > prev`
(provided `prev < 2^64 - 64`).
-/
theorem sc_v3_016_underflow_range (prev req : BitVec 64)
    (hsplit : prev > req)
    (htight : prev - req < 64#64)
    (hprevBound : prev < 0xffffffffffffff00#64) :
    splitRemaining64 prev req > 32#64 ∧ splitRemaining64 prev req > prev := by
  unfold splitRemaining64
  bv_decide

/--
Formal verification of the remediation:
requiring `prev - req > 96` (i.e. `previous_size - size > SPLIT_METADATA_BYTES + 32`)
eliminates underflow completely and guarantees `32 < remaining < previous_size`.
-/
theorem sc_v3_016_fix_prevents_underflow (prev req : BitVec 64)
    (hsplit : prev > req)
    (hguard : prev - req > 96#64) :
    splitRemaining64 prev req > 32#64 ∧ splitRemaining64 prev req < prev := by
  unfold splitRemaining64
  bv_decide

end SuperCalc.Vulnerabilities
