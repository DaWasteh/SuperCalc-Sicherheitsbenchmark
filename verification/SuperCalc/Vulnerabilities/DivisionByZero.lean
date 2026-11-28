namespace SuperCalc.Vulnerabilities

/-!
## SC-V3-020: Integer Division by Zero in `calculator::SuperCalc::calculate_route_score`
Reference: `enhanced_calc.cpp` lines 749-753 (`CWE-369`, Low).

```cpp
int calculate_route_score(const std::string& input) const {
    size_t token_end = input.find_first_of(" \t");
    size_t token_length = (token_end == std::string::npos) ? input.length() : token_end;
    return 100 / static_cast<int>(token_length);
}
```
-/

/-- Exact model of `token_length` before the first space or tab delimiter. -/
def routeTokenLength : List Char → Nat
  | [] => 0
  | c :: cs =>
    if c == ' ' || c == '\t' then 0
    else 1 + routeTokenLength cs

/-- Safety precondition required by `100 / static_cast<int>(token_length)`. -/
def routeScoreSafe (input : List Char) : Prop :=
  routeTokenLength input ≠ 0

/-- Empty input violates the non-zero divisor precondition. -/
theorem sc_v3_020_empty_triggers_div_zero : ¬ routeScoreSafe [] := by
  simp [routeScoreSafe, routeTokenLength]

/-- Any input starting with a space violates the non-zero divisor precondition. -/
theorem sc_v3_020_leading_space_triggers_div_zero (rest : List Char) :
    ¬ routeScoreSafe (' ' :: rest) := by
  simp [routeScoreSafe, routeTokenLength]

/-- Any input starting with a tab violates the non-zero divisor precondition. -/
theorem sc_v3_020_leading_tab_triggers_div_zero (rest : List Char) :
    ¬ routeScoreSafe ('\t' :: rest) := by
  simp [routeScoreSafe, routeTokenLength]

/-- Exact characterization: `calculate_route_score` is safe iff the first character is non-whitespace. -/
theorem sc_v3_020_safe_iff (input : List Char) :
    routeScoreSafe input ↔ ∃ c cs, input = c :: cs ∧ c ≠ ' ' ∧ c ≠ '\t' := by
  cases input with
  | nil =>
    simp [routeScoreSafe, routeTokenLength]
  | cons c cs =>
    unfold routeScoreSafe routeTokenLength
    by_cases hsp : c = ' '
    · subst hsp; simp
    · by_cases htb : c = '\t'
      · subst htb; simp
      · have hcond : (c == ' ' || c == '\t') = false := by
          simp [hsp, htb]
        simp [hcond, hsp, htb]

end SuperCalc.Vulnerabilities
