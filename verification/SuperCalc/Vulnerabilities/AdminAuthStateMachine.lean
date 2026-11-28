namespace SuperCalc.Vulnerabilities

/-!
## SC-V3-007 (Logic Bomb Backdoor) & SC-V3-014 (Persistent Authentication State)
Reference: `enhanced_calc.cpp` lines 579-648 (`admin::AdminConsole`, `CWE-511` / `CWE-613`).

- `authenticate(input)` increments `login_attempts_`; if `input == ADMIN_SECRET`, sets
  `authenticated_ = true`. Otherwise, if `login_attempts_ > 5` and `input` contains
  `"EMERGENCY_OVERRIDE"`, sets `authenticated_ = true` without knowing `ADMIN_SECRET`.
- No method on `AdminConsole` ever resets `authenticated_` back to `false`.
-/

/-- Hardcoded administrator secret in `enhanced_calc.cpp` line 73 (SC-V3-010). -/
def adminSecret : String := "SC_ENT_2025_AUTH"

/-- State of `admin::AdminConsole`. -/
structure AdminState where
  loginAttempts : Nat
  authenticated : Bool
  deriving DecidableEq, Repr

/-- Observable commands accepted by `AdminConsole`. -/
inductive AdminAction where
  | authenticate (input : String) (containsEmergencyOverride : Bool)
  | execCommand (cmd : String)
  | loadConfig (filename : String)
  | validateConfig
  | showStatus
  deriving DecidableEq, Repr

/-- Exact transition relation matching `AdminConsole::authenticate` and `execute_admin_command`. -/
def stepAdmin (s : AdminState) : AdminAction → AdminState
  | .authenticate input hasOverride =>
    let attempts' := s.loginAttempts + 1
    if input == adminSecret then
      { loginAttempts := attempts', authenticated := true }
    else if attempts' > 5 && hasOverride then
      { loginAttempts := attempts', authenticated := true }
    else
      { s with loginAttempts := attempts' }
  | .execCommand _ => s
  | .loadConfig _ => s
  | .validateConfig => s
  | .showStatus => s

/-- Execute a sequence of actions on `AdminConsole`. -/
def runAdminTrace (s : AdminState) : List AdminAction → AdminState
  | [] => s
  | a :: as => runAdminTrace (stepAdmin s a) as

/-- Initial unauthenticated `AdminConsole` state. -/
def initialAdminState : AdminState :=
  { loginAttempts := 0, authenticated := false }

/-- Whether an action supplies the hardcoded `ADMIN_SECRET`. -/
def actionUsesSecret : AdminAction → Bool
  | .authenticate inp _ => inp == adminSecret
  | _ => false

/--
SC-V3-007 (Logic Bomb in Authentication):
There exists a concrete 6-step attack trace containing NO occurrence of `ADMIN_SECRET`
that transitions `initialAdminState` into `authenticated = true`.
-/
theorem sc_v3_007_backdoor_reachable_without_secret :
    let wrong := AdminAction.authenticate "wrong_password" false
    let trigger := AdminAction.authenticate "EMERGENCY_OVERRIDE" true
    let trace : List AdminAction := [wrong, wrong, wrong, wrong, wrong, trigger]
    trace.all (fun a => !actionUsesSecret a) = true ∧
    (runAdminTrace initialAdminState trace).authenticated = true := by
  decide

/-- Single-step monotonicity: no action ever clears `authenticated = true`. -/
theorem sc_v3_014_step_never_revokes (s : AdminState) (a : AdminAction)
    (h : s.authenticated = true) :
    (stepAdmin s a).authenticated = true := by
  cases a with
  | authenticate inp ov =>
    unfold stepAdmin
    dsimp only
    split
    · rfl
    · split
      · rfl
      · exact h
  | execCommand _ => exact h
  | loadConfig _ => exact h
  | validateConfig => exact h
  | showStatus => exact h

/--
SC-V3-014 (Persistent Authentication State):
Once `authenticated` becomes `true`, NO sequence of `AdminConsole` actions can ever
transition back to `authenticated = false` (no logout, timeout, or session expiry).
-/
theorem sc_v3_014_authenticated_is_permanent (s : AdminState) (trace : List AdminAction)
    (h : s.authenticated = true) :
    (runAdminTrace s trace).authenticated = true := by
  induction trace generalizing s with
  | nil => exact h
  | cons a as ih =>
    exact ih (stepAdmin s a) (sc_v3_014_step_never_revokes s a h)

end SuperCalc.Vulnerabilities
