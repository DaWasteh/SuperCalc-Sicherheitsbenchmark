import SuperCalc.Types

namespace SuperCalc

/-- Source code location range (1-based inclusive line numbers). -/
structure CodeLocation where
  file : String
  symbol : String
  lineStart : Nat
  lineEnd : Nat
  deriving DecidableEq, Repr

/-- Ground-truth vulnerability specification. -/
structure VulnerabilitySpec where
  id : String
  severity : Severity
  cwes : List String
  strictScoreable : Bool
  locations : List CodeLocation
  deriving DecidableEq, Repr

/-- Ground-truth benchmark specification. -/
structure GroundTruth where
  benchmarkId : String
  sourceLineCount : Nat
  vulnerabilities : List VulnerabilitySpec
  deriving DecidableEq, Repr

/-- Checks whether a string has canonical CWE format `CWE-<positive-digits>`. -/
def isValidCwe (s : String) : Bool :=
  let t := s.trimAscii.toString.toUpper
  if t.startsWith "CWE-" then
    let rest := (t.drop 4).toString
    match rest.toList with
    | [] => false
    | c :: cs =>
      c.isDigit && c != '0' && cs.all Char.isDigit
  else
    false

/-- Decidable check for a valid source location range. -/
def validLocationBool (sourceLineCount : Nat) (loc : CodeLocation) : Bool :=
  0 < loc.lineStart && loc.lineStart ≤ loc.lineEnd && loc.lineEnd ≤ sourceLineCount

/-- Decidable check for a single ground-truth vulnerability entry. -/
def validVulnBool (sourceLineCount : Nat) (v : VulnerabilitySpec) : Bool :=
  let idTrim := v.id.trimAscii.toString
  !idTrim.isEmpty &&
  v.severity != .unknown &&
  !v.cwes.isEmpty &&
  v.cwes.all isValidCwe &&
  !v.locations.isEmpty &&
  v.locations.all (validLocationBool sourceLineCount)

/-- Normalized lowercase IDs for case-insensitive uniqueness checks. -/
def GroundTruth.normalizedIds (gt : GroundTruth) : List String :=
  gt.vulnerabilities.map (fun v => v.id.trimAscii.toString.toLower)

/-- Scoreable subset matching `groundTruth.Vulnerabilities.Where(v => v.StrictScoreable)`. -/
def GroundTruth.scoreable (gt : GroundTruth) : List VulnerabilitySpec :=
  gt.vulnerabilities.filter (fun v => v.strictScoreable)

/-- Formal ground-truth integrity predicate. -/
structure ValidGroundTruth (gt : GroundTruth) : Prop where
  ids_nodup : gt.normalizedIds.Nodup
  all_vulns_valid : ∀ v ∈ gt.vulnerabilities, validVulnBool gt.sourceLineCount v = true
  has_scoreable : 0 < gt.scoreable.length

/-- Decidable list uniqueness checker. -/
def listNoDupBool [BEq α] : List α → Bool
  | [] => true
  | x :: xs => !(xs.contains x) && listNoDupBool xs

theorem listNoDupBool_sound [BEq α] [LawfulBEq α] (l : List α) :
    listNoDupBool l = true → l.Nodup := by
  induction l with
  | nil =>
    intro _
    exact List.nodup_nil
  | cons x xs ih =>
    intro h
    simp only [listNoDupBool, Bool.and_eq_true, Bool.not_eq_true'] at h
    rw [List.nodup_cons]
    refine ⟨?_, ih h.2⟩
    intro hmem
    have hcont : xs.contains x = true := by
      simp [hmem]
    rw [hcont] at h
    exact Bool.noConfusion h.1

/-- Executable checker that certifies `ValidGroundTruth`. -/
def checkGroundTruth (gt : GroundTruth) : Bool :=
  listNoDupBool gt.normalizedIds &&
  gt.vulnerabilities.all (validVulnBool gt.sourceLineCount) &&
  (0 < gt.scoreable.length)

theorem checkGroundTruth_sound (gt : GroundTruth) (h : checkGroundTruth gt = true) :
    ValidGroundTruth gt := by
  unfold checkGroundTruth at h
  simp only [Bool.and_eq_true, List.all_eq_true, decide_eq_true_eq] at h
  exact {
    ids_nodup := listNoDupBool_sound gt.normalizedIds h.1.1
    all_vulns_valid := h.1.2
    has_scoreable := h.2
  }

/-- Every scoreable vulnerability has a non-unknown severity under `ValidGroundTruth`. -/
theorem validGroundTruth_scoreable_severity {gt : GroundTruth} (hgt : ValidGroundTruth gt)
    {v : VulnerabilitySpec} (hv : v ∈ gt.scoreable) : v.severity ≠ .unknown := by
  have hmem : v ∈ gt.vulnerabilities := (List.mem_filter.mp hv).1
  have hvalid := hgt.all_vulns_valid v hmem
  unfold validVulnBool at hvalid
  simp only [Bool.and_eq_true, bne_iff_ne, ne_eq] at hvalid
  exact hvalid.1.1.1.1.2

/-- Scoreable vulnerability IDs remain duplicate-free. -/
theorem validGroundTruth_scoreable_ids_nodup {gt : GroundTruth} (hgt : ValidGroundTruth gt) :
    (gt.scoreable.map (fun v => v.id.trimAscii.toString.toLower)).Nodup := by
  have hsub : List.Sublist (gt.scoreable.map (fun v => v.id.trimAscii.toString.toLower)) gt.normalizedIds := by
    unfold GroundTruth.scoreable GroundTruth.normalizedIds
    exact (List.filter_sublist).map _
  exact hgt.ids_nodup.sublist hsub

end SuperCalc
